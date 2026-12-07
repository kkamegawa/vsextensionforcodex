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
    private static readonly SemaphoreSlim ConfigDiscoveryGate = new(1, 1);
    private static readonly SemaphoreSlim ConfigQueryGate = new(4, 4);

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
        CancellationToken cancellationToken,
        TimeSpan? overallTimeoutForTesting = null,
        SemaphoreSlim? configDiscoveryGateForTesting = null)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ArgumentNullException.ThrowIfNull(getConfigPaths);
        ArgumentNullException.ThrowIfNull(queryServerAsync);
        using var overallTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallTimeout.CancelAfter(overallTimeoutForTesting ?? OverallTimeout);
        CancellationToken deadlineToken = overallTimeout.Token;
        SemaphoreSlim discoveryGate = configDiscoveryGateForTesting ?? ConfigDiscoveryGate;

        bool acquiredDiscoveryGate;
        try
        {
            acquiredDiscoveryGate = await discoveryGate.WaitAsync(TimeSpan.Zero, deadlineToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new McpEnvironmentVariableConfigSnapshot([], IsComplete: false);
        }

        if (!acquiredDiscoveryGate)
        {
            return new McpEnvironmentVariableConfigSnapshot([], IsComplete: false);
        }

        Task<ConfigDiscoveryResult> discoveryTask = Task.Run(async () =>
        {
            try
            {
                return await DiscoverConfigNamesAsync(workingDirectory, getConfigPaths, deadlineToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                discoveryGate.Release();
            }
        }, CancellationToken.None);

        ConfigDiscoveryResult discovery;
        try
        {
            discovery = await discoveryTask.WaitAsync(deadlineToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(discoveryTask);
            return new McpEnvironmentVariableConfigSnapshot([], IsComplete: false);
        }
        catch (OperationCanceledException)
        {
            ObserveFaultedTask(discoveryTask);
            throw;
        }

        HashSet<string> candidateNames = discovery.ServerNames;
        bool complete = discovery.IsComplete;
        if (candidateNames.Count == 0)
        {
            return new McpEnvironmentVariableConfigSnapshot([], complete);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Task<McpServerConfigQueryResult>[] queries = candidateNames
            .Take(MaximumCandidateServerCount)
            .Select(name => Task.Run(async () =>
            {
                try
                {
                    await ConfigQueryGate.WaitAsync(deadlineToken).ConfigureAwait(false);
                    try
                    {
                        return await queryServerAsync(name, deadlineToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        ConfigQueryGate.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return McpServerConfigQueryResult.Failed;
                }
            }, CancellationToken.None))
            .ToArray();

        McpServerConfigQueryResult[] results;
        try
        {
            results = await Task.WhenAll(queries).WaitAsync(deadlineToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            complete = false;
            results = queries
                .Where(static query => query.IsCompletedSuccessfully)
                .Select(static query => query.Result)
                .ToArray();
            foreach (Task<McpServerConfigQueryResult> query in queries)
            {
                ObserveFaultedTask(query);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (Task<McpServerConfigQueryResult> query in queries)
            {
                ObserveFaultedTask(query);
            }

            throw;
        }

        foreach (McpServerConfigQueryResult result in results)
        {
            if (!result.Succeeded)
            {
                complete = false;
                continue;
            }

            if (!result.IsComplete)
            {
                complete = false;
            }

            foreach (string name in result.EnvironmentVariableNames)
            {
                names.Add(name);
            }
        }

        return new McpEnvironmentVariableConfigSnapshot(names.ToArray(), complete);
    }

    private static async Task<ConfigDiscoveryResult> DiscoverConfigNamesAsync(
        string workingDirectory,
        Func<string, IEnumerable<string>> getConfigPaths,
        CancellationToken cancellationToken)
    {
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
                            out IReadOnlyList<string> assignmentNames,
                            out bool unsupportedMcpSyntax))
                        {
                            foreach (string assignmentName in assignmentNames)
                            {
                                candidateNames.Add(assignmentName);
                            }

                            if (unsupportedMcpSyntax)
                            {
                                complete = false;
                            }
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

        return new ConfigDiscoveryResult(candidateNames, complete);
    }

    internal static IEnumerable<string> GetConfigPaths(string workingDirectory)
        => GetConfigPaths(
            workingDirectory,
            Environment.GetEnvironmentVariable("CODEX_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            includeSystemConfig: OperatingSystem.IsWindows());

    internal static IEnumerable<string> GetConfigPaths(
        string workingDirectory,
        string? codexHome,
        string userProfilePath,
        string commonApplicationDataPath,
        bool includeSystemConfig)
    {
        string effectiveWorkingDirectory = Path.GetFullPath(workingDirectory);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(userProfilePath, ".codex");
        }
        else if (!Path.IsPathRooted(codexHome))
        {
            codexHome = Path.GetFullPath(codexHome, effectiveWorkingDirectory);
        }

        string userConfigPath = Path.GetFullPath(Path.Combine(codexHome, "config.toml"));
        if (seen.Add(userConfigPath))
        {
            yield return userConfigPath;
        }

        if (includeSystemConfig && !string.IsNullOrWhiteSpace(commonApplicationDataPath))
        {
            string systemConfigPath = Path.Combine(commonApplicationDataPath, "OpenAI", "Codex", "config.toml");
            if (seen.Add(systemConfigPath))
            {
                yield return systemConfigPath;
            }
        }

        DirectoryInfo? directory = Directory.Exists(effectiveWorkingDirectory)
            ? new DirectoryInfo(effectiveWorkingDirectory)
            : null;
        int levels = 0;
        while (directory is not null && levels++ < 64)
        {
            string projectConfigPath = Path.Combine(directory.FullName, ".codex", "config.toml");
            if (seen.Add(projectConfigPath))
            {
                yield return projectConfigPath;
            }

            directory = directory.Parent;
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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
        out IReadOnlyList<string> serverNames,
        out bool unsupportedMcpSyntax)
    {
        serverNames = [];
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
                if (!TryGetInlineMcpServerNames(
                    assignment[(equalsIndex + 1)..],
                    out IReadOnlyList<string> inlineNames,
                    out bool containsUnsupportedNames))
                {
                    unsupportedMcpSyntax = true;
                    return false;
                }

                serverNames = inlineNames;
                unsupportedMcpSyntax = containsUnsupportedNames;
                return true;
            }

            if (!IsSafeServerName(keys[1]))
            {
                unsupportedMcpSyntax = true;
                return false;
            }

            serverNames = [keys[1]];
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

        serverNames = [keys[0]];
        return true;
    }

    private static bool TryGetInlineMcpServerNames(
        ReadOnlySpan<char> text,
        out IReadOnlyList<string> names,
        out bool containsUnsupportedNames)
    {
        var result = new List<string>();
        names = [];
        containsUnsupportedNames = false;
        int index = 0;
        SkipWhitespace(text, ref index);
        if (index >= text.Length || text[index++] != '{')
        {
            return false;
        }

        while (true)
        {
            SkipWhitespace(text, ref index);
            if (index >= text.Length)
            {
                return false;
            }

            if (text[index] == '}')
            {
                index++;
                SkipWhitespace(text, ref index);
                if (index < text.Length && text[index] != '#')
                {
                    return false;
                }

                names = result;
                return true;
            }

            if (!TryReadKey(text, ref index, out string name))
            {
                return false;
            }

            SkipWhitespace(text, ref index);
            if (index >= text.Length || text[index++] != '=')
            {
                return false;
            }

            int delimiterIndex = FindInlineValueDelimiter(text, index);
            if (delimiterIndex < 0)
            {
                return false;
            }

            if (IsSafeServerName(name))
            {
                result.Add(name);
            }
            else
            {
                containsUnsupportedNames = true;
            }

            index = delimiterIndex;
            if (text[index] == ',')
            {
                index++;
                continue;
            }

            if (text[index] == '}')
            {
                index++;
                SkipWhitespace(text, ref index);
                if (index < text.Length && text[index] != '#')
                {
                    return false;
                }

                names = result;
                return true;
            }

            return false;
        }
    }

    private static int FindInlineValueDelimiter(ReadOnlySpan<char> text, int startIndex)
    {
        char quote = '\0';
        char multilineStringDelimiter = '\0';
        bool escaped = false;
        int arrayDepth = 0;
        int inlineTableDepth = 0;
        for (int index = startIndex; index < text.Length; index++)
        {
            char character = text[index];
            if (multilineStringDelimiter != '\0')
            {
                if (multilineStringDelimiter == '"' && escaped)
                {
                    escaped = false;
                    continue;
                }

                if (multilineStringDelimiter == '"' && character == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (character == multilineStringDelimiter
                    && index + 2 < text.Length
                    && text[index + 1] == character
                    && text[index + 2] == character)
                {
                    multilineStringDelimiter = '\0';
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

            if (character is '"' or '\'')
            {
                if (index + 2 < text.Length && text[index + 1] == character && text[index + 2] == character)
                {
                    multilineStringDelimiter = character;
                    index += 2;
                }
                else
                {
                    quote = character;
                }

                continue;
            }

            if (character == '#')
            {
                return -1;
            }

            switch (character)
            {
                case '[':
                    arrayDepth++;
                    break;
                case ']':
                    if (arrayDepth == 0)
                    {
                        return -1;
                    }

                    arrayDepth--;
                    break;
                case '{':
                    inlineTableDepth++;
                    break;
                case '}':
                    if (inlineTableDepth == 0 && arrayDepth == 0)
                    {
                        return index;
                    }

                    if (inlineTableDepth == 0)
                    {
                        return -1;
                    }

                    inlineTableDepth--;
                    break;
                case ',' when inlineTableDepth == 0 && arrayDepth == 0:
                    return index;
            }
        }

        return -1;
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
                // Reject escaped and control characters so a candidate remains one safe CLI
                // argument for both direct executables and command-script launchers.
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
                or ':'
                or '@'
                or '/'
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
        Task<BoundedOutput>? outputTask = null;
        Task? drainErrorTask = null;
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
            outputTask = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            drainErrorTask = DrainAsync(process.StandardError, timeout.Token);
            Task waitTask = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(outputTask, waitTask).ConfigureAwait(false) == outputTask)
            {
                BoundedOutput earlyOutput = await outputTask.ConfigureAwait(false);
                if (earlyOutput.ExceededLimit)
                {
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

            return TryReadEnvironmentVariableNames(boundedOutput.Text, out IReadOnlyList<string> names, out bool resultIsComplete)
                ? new McpServerConfigQueryResult(true, names, resultIsComplete)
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
                await CleanupQueryProcessAsync(process).ConfigureAwait(false);
                await ObserveQueryOutputTaskAsync(outputTask).ConfigureAwait(false);
                await ObserveQueryOutputTaskAsync(drainErrorTask).ConfigureAwait(false);
                process.Dispose();
            }
        }
    }

    private static async Task CleanupQueryProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                TryKillQueryProcess(() => process.Kill(entireProcessTree: true));
            }
        }
        catch (Exception ex) when (IsExpectedQueryProcessCleanupException(ex))
        {
        }

        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            await process.WaitForExitAsync(cleanupTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsExpectedQueryProcessCleanupException(ex))
        {
        }
    }

    internal static bool TryKillQueryProcess(Action kill)
    {
        ArgumentNullException.ThrowIfNull(kill);
        try
        {
            kill();
            return true;
        }
        catch (Exception ex) when (IsExpectedQueryProcessCleanupException(ex))
        {
            return false;
        }
    }

    private static bool IsExpectedQueryProcessCleanupException(Exception exception)
        => exception is IOException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception
            or AggregateException
            or ObjectDisposedException
            or NotSupportedException;

    private static async Task ObserveQueryOutputTaskAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
        }
        catch (Exception ex) when (IsExpectedQueryProcessCleanupException(ex))
        {
        }
    }

    internal static ProcessStartInfo CreateQueryStartInfo(string codexPath, string workingDirectory, string serverName)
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
            StandardOutputEncoding = Encoding.UTF8,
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
        => TryReadEnvironmentVariableNames(json, out names, out _);

    internal static bool TryReadEnvironmentVariableNames(
        string json,
        out IReadOnlyList<string> names,
        out bool isComplete)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        names = [];
        isComplete = true;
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
            if (transport.TryGetProperty("http_headers_helper", out JsonElement helper)
                && helper.ValueKind == JsonValueKind.String
                && helper.GetString() is { Length: > 0 }
                && !transport.TryGetProperty("http_headers_helper_env_vars", out _))
            {
                // Older Codex CLI versions redact the helper command and omit the explicit
                // environment references, so it is not possible to safely infer what it reads.
                isComplete = false;
            }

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

    private sealed record ConfigDiscoveryResult(HashSet<string> ServerNames, bool IsComplete);

    internal sealed record McpServerConfigQueryResult(
        bool Succeeded,
        IReadOnlyList<string> EnvironmentVariableNames,
        bool IsComplete = true)
    {
        internal static McpServerConfigQueryResult Failed { get; } = new(false, [], IsComplete: false);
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
