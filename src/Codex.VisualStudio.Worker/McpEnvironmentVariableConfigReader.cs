using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Codex.VisualStudio.Worker;

/// <summary>
/// Resolves environment-variable references from Codex's effective MCP configuration before
/// the App Server starts. Candidate names come from config.toml table headers; the Codex CLI
/// resolves each candidate so trusted project and user configuration use Codex's own merge rules.
/// </summary>
internal static class McpEnvironmentVariableConfigReader
{
    private const int MaximumConfigFileLength = 1024 * 1024;
    private const int MaximumCandidateServerCount = 64;
    private const int MaximumServerNameLength = 128;
    private const int MaximumQueryOutputLength = 1024 * 1024;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(6);

    internal static async Task<McpEnvironmentVariableConfigSnapshot> ReadAsync(
        string codexPath,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(codexPath);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        return await ReadAsync(
            workingDirectory,
            GetConfigPaths,
            (serverName, token) => QueryServerAsync(codexPath, workingDirectory, serverName, token),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<McpEnvironmentVariableConfigSnapshot> ReadAsync(
        string workingDirectory,
        Func<string, IEnumerable<string>> getConfigPaths,
        Func<string, CancellationToken, Task<McpServerConfigQueryResult>> queryServerAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ArgumentNullException.ThrowIfNull(getConfigPaths);
        ArgumentNullException.ThrowIfNull(queryServerAsync);
        var candidateNames = new HashSet<string>(StringComparer.Ordinal);
        bool complete = true;
        try
        {
            foreach (string configPath in getConfigPaths(workingDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(configPath);
                    if (!file.Exists)
                    {
                        continue;
                    }

                    if (file.Length > MaximumConfigFileLength)
                    {
                        complete = false;
                        continue;
                    }

                    using var reader = new StreamReader(configPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    bool isMcpServerRootTable = false;
                    TomlValueContinuation valueContinuation = default;
                    while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        if (valueContinuation.IsActive)
                        {
                            if (!TryConsumeTomlValueLine(line.AsSpan(), ref valueContinuation))
                            {
                                complete = false;
                                valueContinuation = default;
                            }

                            continue;
                        }

                        if (TryGetMcpServerNameFromTableHeader(line, out string name, out bool isRootTable))
                        {
                            isMcpServerRootTable = isRootTable;
                            if (!isRootTable)
                            {
                                candidateNames.Add(name);
                            }
                        }
                        else if (IsTableHeaderLine(line))
                        {
                            if (isMcpServerRootTable && !IsValidTomlTableHeaderLine(line))
                            {
                                // Multiline arrays or strings can contain bracket-prefixed lines
                                // that are not valid table headers. Preserve an incomplete result
                                // instead of claiming all MCP references were found.
                                complete = false;
                            }

                            isMcpServerRootTable = false;
                            if (LooksLikeMcpTableHeader(line))
                            {
                                complete = false;
                            }
                        }
                        else if (TryGetMcpServerNameFromAssignment(
                            line,
                            isMcpServerRootTable,
                            out string assignmentName,
                            out bool unsupportedMcpSyntax))
                        {
                            candidateNames.Add(assignmentName);
                        }
                        else if (unsupportedMcpSyntax)
                        {
                            complete = false;
                        }

                        int assignmentIndex = FindUnquotedEquals(line.AsSpan());
                        if (assignmentIndex >= 0
                            && !TryConsumeTomlValueLine(line.AsSpan()[(assignmentIndex + 1)..], ref valueContinuation))
                        {
                            complete = false;
                            valueContinuation = default;
                        }

                        if (candidateNames.Count > MaximumCandidateServerCount)
                        {
                            complete = false;
                            break;
                        }
                    }

                    if (valueContinuation.IsActive)
                    {
                        complete = false;
                    }

                    if (candidateNames.Count > MaximumCandidateServerCount)
                    {
                        complete = false;
                        break;
                    }
                }
                catch (IOException)
                {
                    complete = false;
                }
                catch (UnauthorizedAccessException)
                {
                    complete = false;
                }
                catch (ArgumentException)
                {
                    complete = false;
                }
                catch (NotSupportedException)
                {
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            complete = false;
        }

        if (candidateNames.Count == 0)
        {
            return new McpEnvironmentVariableConfigSnapshot([], complete);
        }

        using var overallTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallTimeout.CancelAfter(OverallTimeout);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var concurrency = new SemaphoreSlim(initialCount: 4);
        Task<McpServerConfigQueryResult>[] queries = candidateNames
            .Take(MaximumCandidateServerCount)
            .Select(async name =>
            {
                await concurrency.WaitAsync(overallTimeout.Token).ConfigureAwait(false);
                try
                {
                    return await queryServerAsync(name, overallTimeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    concurrency.Release();
                }
            })
            .ToArray();

        McpServerConfigQueryResult[] results;
        try
        {
            results = await Task.WhenAll(queries).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            complete = false;
            results = queries
                .Where(static query => query.IsCompletedSuccessfully)
                .Select(static query => query.Result)
                .ToArray();
        }

        foreach (McpServerConfigQueryResult result in results)
        {
            if (!result.Succeeded)
            {
                complete = false;
                continue;
            }

            foreach (string name in result.EnvironmentVariableNames)
            {
                names.Add(name);
            }
        }

        return new McpEnvironmentVariableConfigSnapshot(names.ToArray(), complete);
    }

    private static IEnumerable<string> GetConfigPaths(string workingDirectory)
    {
        string? codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        yield return Path.Combine(codexHome, "config.toml");

        DirectoryInfo? directory = Directory.Exists(workingDirectory) ? new DirectoryInfo(workingDirectory) : null;
        int levels = 0;
        while (directory is not null && levels++ < 64)
        {
            yield return Path.Combine(directory.FullName, ".codex", "config.toml");
            directory = directory.Parent;
        }
    }

    private static bool TryGetMcpServerNameFromTableHeader(string line, out string serverName, out bool isRootTable)
    {
        serverName = string.Empty;
        isRootTable = false;
        ReadOnlySpan<char> header = line.AsSpan().Trim();
        if (header.Length < 3 || header[0] != '[' || header[1] == '[')
        {
            return false;
        }

        var keys = new List<string>(capacity: 3);
        int index = 1;
        while (index < header.Length)
        {
            SkipWhitespace(header, ref index);
            if (index >= header.Length || header[index] == ']')
            {
                break;
            }

            if (!TryReadKey(header, ref index, out string key))
            {
                return false;
            }

            keys.Add(key);
            SkipWhitespace(header, ref index);
            if (index < header.Length && header[index] == '.')
            {
                index++;
                continue;
            }

            if (index < header.Length && header[index] == ']')
            {
                break;
            }

            return false;
        }

        if (keys.Count == 0 || !string.Equals(keys[0], "mcp_servers", StringComparison.Ordinal))
        {
            return false;
        }

        if (keys.Count == 1)
        {
            isRootTable = true;
            return true;
        }

        if (!IsSafeServerName(keys[1]))
        {
            return false;
        }

        serverName = keys[1];
        return true;
    }

    private static bool TryGetMcpServerNameFromAssignment(
        string line,
        bool isMcpServerRootTable,
        out string serverName,
        out bool unsupportedMcpSyntax)
    {
        serverName = string.Empty;
        unsupportedMcpSyntax = false;
        ReadOnlySpan<char> assignment = line.AsSpan().Trim();
        if (assignment.IsEmpty || assignment[0] == '#')
        {
            return false;
        }

        int equalsIndex = FindUnquotedEquals(assignment);
        if (equalsIndex < 0)
        {
            return false;
        }

        var keys = new List<string>(capacity: 3);
        if (!TryParseKeyPath(assignment[..equalsIndex], keys))
        {
            unsupportedMcpSyntax = isMcpServerRootTable
                || assignment.StartsWith("mcp_servers", StringComparison.Ordinal);
            return false;
        }

        if (!isMcpServerRootTable
            && keys.Count > 0
            && string.Equals(keys[0], "mcp_servers", StringComparison.Ordinal))
        {
            if (keys.Count == 1)
            {
                // Inline mcp_servers tables are not enumerated yet. Surface the incomplete
                // read instead of silently reporting that no references were configured.
                unsupportedMcpSyntax = true;
                return false;
            }

            if (!IsSafeServerName(keys[1]))
            {
                unsupportedMcpSyntax = true;
                return false;
            }

            serverName = keys[1];
            return true;
        }

        if (!isMcpServerRootTable)
        {
            return false;
        }

        if (!IsSafeServerName(keys[0]))
        {
            unsupportedMcpSyntax = true;
            return false;
        }

        serverName = keys[0];
        return true;
    }

    private static bool TryParseKeyPath(ReadOnlySpan<char> keyText, List<string> keys)
    {
        int index = 0;
        while (index < keyText.Length)
        {
            SkipWhitespace(keyText, ref index);
            if (!TryReadKey(keyText, ref index, out string key))
            {
                return false;
            }

            keys.Add(key);
            SkipWhitespace(keyText, ref index);
            if (index == keyText.Length)
            {
                return true;
            }

            if (keyText[index] != '.')
            {
                return false;
            }

            index++;
        }

        return false;
    }

    private static int FindUnquotedEquals(ReadOnlySpan<char> text)
    {
        char quote = '\0';
        bool escaped = false;
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (quote == '"' && escaped)
            {
                escaped = false;
                continue;
            }

            if (quote == '"' && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character == '#')
            {
                return -1;
            }
            else if (character == '=')
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsTableHeaderLine(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().TrimStart();
        return text.Length > 0 && text[0] == '[';
    }

    private static bool IsValidTomlTableHeaderLine(string line)
    {
        ReadOnlySpan<char> header = line.AsSpan().Trim();
        int commentIndex = FindUnquotedComment(header);
        if (commentIndex >= 0)
        {
            header = header[..commentIndex].TrimEnd();
        }

        if (header.Length < 3 || header[0] != '[')
        {
            return false;
        }

        bool isArrayOfTables = header.Length > 1 && header[1] == '[';
        ReadOnlySpan<char> keyPath;
        if (isArrayOfTables)
        {
            if (header.Length < 5 || header[^2] != ']' || header[^1] != ']')
            {
                return false;
            }

            keyPath = header[2..^2];
        }
        else
        {
            if (header[^1] != ']')
            {
                return false;
            }

            keyPath = header[1..^1];
        }

        var keys = new List<string>(capacity: 3);
        return TryParseKeyPath(keyPath, keys) && keys.Count > 0;
    }

    private static bool TryConsumeTomlValueLine(ReadOnlySpan<char> text, ref TomlValueContinuation continuation)
    {
        char quote = '\0';
        bool escaped = false;
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (continuation.MultilineStringDelimiter != '\0')
            {
                char delimiter = continuation.MultilineStringDelimiter;
                if (delimiter == '"' && escaped)
                {
                    escaped = false;
                    continue;
                }

                if (delimiter == '"' && character == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (character == delimiter
                    && index + 2 < text.Length
                    && text[index + 1] == delimiter
                    && text[index + 2] == delimiter)
                {
                    continuation.MultilineStringDelimiter = '\0';
                    index += 2;
                }

                continue;
            }

            if (quote != '\0')
            {
                if (quote == '"' && escaped)
                {
                    escaped = false;
                    continue;
                }

                if (quote == '"' && character == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character == '#')
            {
                break;
            }

            if (character is '"' or '\'')
            {
                if (index + 2 < text.Length && text[index + 1] == character && text[index + 2] == character)
                {
                    continuation.MultilineStringDelimiter = character;
                    index += 2;
                }
                else
                {
                    quote = character;
                }

                continue;
            }

            switch (character)
            {
                case '[':
                    continuation.ArrayDepth++;
                    break;
                case ']':
                    if (continuation.ArrayDepth == 0)
                    {
                        return false;
                    }

                    continuation.ArrayDepth--;
                    break;
                case '{':
                    continuation.InlineTableDepth++;
                    break;
                case '}':
                    if (continuation.InlineTableDepth == 0)
                    {
                        return false;
                    }

                    continuation.InlineTableDepth--;
                    break;
            }
        }

        return quote == '\0';
    }

    private static int FindUnquotedComment(ReadOnlySpan<char> text)
    {
        char quote = '\0';
        bool escaped = false;
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (quote == '"' && escaped)
            {
                escaped = false;
                continue;
            }

            if (quote == '"' && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character == '#')
            {
                return index;
            }
        }

        return -1;
    }

    private static bool LooksLikeMcpTableHeader(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().TrimStart();
        return text.StartsWith("[mcp_servers", StringComparison.Ordinal)
            || text.StartsWith("[[mcp_servers", StringComparison.Ordinal);
    }

    private static bool TryReadKey(ReadOnlySpan<char> text, ref int index, out string key)
    {
        key = string.Empty;
        if (index >= text.Length)
        {
            return false;
        }

        char quote = text[index] is '"' or '\'' ? text[index++] : '\0';
        int start = index;
        if (quote == '\0')
        {
            while (index < text.Length && IsBareKeyCharacter(text[index]))
            {
                index++;
            }
        }
        else
        {
            while (index < text.Length && text[index] != quote)
            {
                // Codex server names use simple identifiers. Reject escapes and control
                // characters here; they cannot be passed safely to a command-script launcher.
                if (text[index] == '\\' || char.IsControl(text[index]))
                {
                    return false;
                }

                index++;
            }

            if (index >= text.Length)
            {
                return false;
            }

            quote = text[index++];
        }

        if (index == start)
        {
            return false;
        }

        key = text[start..(quote == '\0' ? index : index - 1)].ToString();
        return true;
    }

    private static bool IsBareKeyCharacter(char character)
        => character is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '_'
            or '-';

    private static bool IsSafeServerName(string name)
        => name.Length is > 0 and <= MaximumServerNameLength
            && name.All(static character => character is >= 'a' and <= 'z'
                or >= 'A' and <= 'Z'
                or >= '0' and <= '9'
                or '_'
                or '-'
                or '.');

    private static void SkipWhitespace(ReadOnlySpan<char> text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
    }

    private static async Task<McpServerConfigQueryResult> QueryServerAsync(
        string codexPath,
        string workingDirectory,
        string serverName,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QueryTimeout);
        Process? process = null;
        try
        {
            if (CodexProcessHost.IsCommandScript(codexPath) && codexPath.Contains('%'))
            {
                // cmd.exe expands percent-delimited names even inside quotes. Skip the
                // config query instead of allowing a path component to change at launch.
                return McpServerConfigQueryResult.Failed;
            }

            var startInfo = CreateQueryStartInfo(codexPath, workingDirectory, serverName);
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return McpServerConfigQueryResult.Failed;
            }

            process.StandardInput.Close();
            Task<BoundedOutput> outputTask = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            Task drainErrorTask = DrainAsync(process.StandardError, timeout.Token);
            Task waitTask = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(outputTask, waitTask).ConfigureAwait(false) == outputTask)
            {
                BoundedOutput earlyOutput = await outputTask.ConfigureAwait(false);
                if (earlyOutput.ExceededLimit)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    await drainErrorTask.ConfigureAwait(false);
                    return McpServerConfigQueryResult.Failed;
                }
            }

            await waitTask.ConfigureAwait(false);
            BoundedOutput boundedOutput = await outputTask.ConfigureAwait(false);
            await drainErrorTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                return McpServerConfigQueryResult.Failed;
            }

            return TryReadEnvironmentVariableNames(boundedOutput.Text, out IReadOnlyList<string> names)
                ? new McpServerConfigQueryResult(true, names)
                : McpServerConfigQueryResult.Failed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return McpServerConfigQueryResult.Failed;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return McpServerConfigQueryResult.Failed;
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (InvalidOperationException)
                {
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }

                process.Dispose();
            }
        }
    }

    private static ProcessStartInfo CreateQueryStartInfo(string codexPath, string workingDirectory, string serverName)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = Directory.Exists(workingDirectory)
                ? workingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (CodexProcessHost.IsCommandScript(codexPath))
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            // cmd.exe parses /c as a command string rather than a normal argv list.
            // Keep the documented outer-quote form intact instead of letting .NET
            // escape its embedded quotes as if cmd.exe used the C runtime parser.
            startInfo.Arguments = $"/d /s /c \"\"{codexPath}\" mcp get --json -- {serverName}\"";
        }
        else
        {
            startInfo.FileName = codexPath;
            startInfo.ArgumentList.Add("mcp");
            startInfo.ArgumentList.Add("get");
            startInfo.ArgumentList.Add("--json");
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(serverName);
        }

        startInfo.Environment.Clear();
        CodexProcessHost.PopulateMcpConfigReaderEnvironment(startInfo.Environment);
        return startInfo;
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[4096];
        while (await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
        {
        }
    }

    private static async Task<BoundedOutput> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        char[] buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return new BoundedOutput(output.ToString(), ExceededLimit: false);
            }

            if (output.Length + count > MaximumQueryOutputLength)
            {
                return new BoundedOutput(string.Empty, ExceededLimit: true);
            }

            output.Append(buffer, 0, count);
        }
    }

    internal static bool TryReadEnvironmentVariableNames(string json, out IReadOnlyList<string> names)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        names = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("enabled", out JsonElement enabled)
                || enabled.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("transport", out JsonElement transport)
                || transport.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            AddStringProperty(transport, "bearer_token_env_var", result);
            AddMapValues(transport, "env_http_headers", result);
            AddArrayNames(transport, "http_headers_helper_env_vars", result, onlyLocal: false);
            AddArrayNames(transport, "env_vars", result, onlyLocal: true);
            names = result.ToArray();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AddStringProperty(JsonElement parent, string propertyName, ISet<string> names)
    {
        if (parent.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            AddName(value.GetString(), names);
        }
    }

    private static void AddMapValues(JsonElement parent, string propertyName, ISet<string> names)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in values.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                AddName(property.Value.GetString(), names);
            }
        }
    }

    private static void AddArrayNames(JsonElement parent, string propertyName, ISet<string> names, bool onlyLocal)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement values) || values.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement value in values.EnumerateArray())
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                AddName(value.GetString(), names);
                continue;
            }

            if (value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty("name", out JsonElement nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (onlyLocal
                && value.TryGetProperty("source", out JsonElement source)
                && source.ValueKind == JsonValueKind.String
                && !string.Equals(source.GetString(), "local", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddName(nameElement.GetString(), names);
        }
    }

    private static void AddName(string? name, ISet<string> names)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            names.Add(name);
        }
    }

    internal sealed record McpServerConfigQueryResult(bool Succeeded, IReadOnlyList<string> EnvironmentVariableNames)
    {
        internal static McpServerConfigQueryResult Failed { get; } = new(false, []);
    }

    private struct TomlValueContinuation
    {
        internal int ArrayDepth;

        internal int InlineTableDepth;

        internal char MultilineStringDelimiter;

        internal readonly bool IsActive => ArrayDepth > 0 || InlineTableDepth > 0 || MultilineStringDelimiter != '\0';
    }

    private sealed record BoundedOutput(string Text, bool ExceededLimit);
}

internal sealed record McpEnvironmentVariableConfigSnapshot(
    IReadOnlyList<string> EnvironmentVariableNames,
    bool IsComplete);
