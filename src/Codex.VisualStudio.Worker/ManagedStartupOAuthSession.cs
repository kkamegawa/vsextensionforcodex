using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

internal sealed class ManagedStartupOAuthSession : IAsyncDisposable
{
    private const int MaximumMessageLength = 1024 * 1024;
    private static readonly TimeSpan StartupReadTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProcessStopTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan UnsupportedOptionExitTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Process process;
    private readonly ISecretRedactor redactor;
    private readonly Action<Uri> openAuthorizationUrl;
    private readonly BoundedLineReader standardOutput;
    private readonly BoundedLineReader standardError;
    private readonly SemaphoreSlim loginGate = new(1, 1);
    private readonly object writeGate = new();
    private readonly object diagnosticsGate = new();
    private readonly object stopGate = new();
    private readonly object disposeGate = new();
    private readonly StringBuilder standardErrorText = new();
    private readonly Task standardErrorDrain;
    private CancellationTokenSource? loginLifetime;
    private Task? stopTask;
    private Task? disposeTask;
    private int userCancelRequested;
    private int authorizationUrlOpened;
    private int disposed;

    private ManagedStartupOAuthSession(
        Process process,
        ISecretRedactor redactor,
        Action<Uri> openAuthorizationUrl)
    {
        this.process = process;
        this.redactor = redactor;
        this.openAuthorizationUrl = openAuthorizationUrl;
        standardOutput = new BoundedLineReader(process.StandardOutput);
        standardError = new BoundedLineReader(process.StandardError);
        standardErrorDrain = Task.Run(DrainStandardErrorAsync, CancellationToken.None);
    }

    public static async Task<ManagedStartupOAuthSession?> TryStartIfRequiredAsync(
        ProcessStartInfo startInfo,
        ISecretRedactor redactor,
        Action<Uri> openAuthorizationUrl,
        CancellationToken cancellationToken)
    {
        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The Codex startup authorization helper did not start.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        var session = new ManagedStartupOAuthSession(process, redactor, openAuthorizationUrl);
        try
        {
            await session.WriteRequestAsync(0, "configRequirements/read", cancellationToken).ConfigureAwait(false);
            JsonElement response = await session.ReadResponseAsync(0, StartupReadTimeout, cancellationToken).ConfigureAwait(false);
            if (TryGetConfigServerLoginError(response))
            {
                return session;
            }

            if (response.TryGetProperty("error", out JsonElement error))
            {
                if (IsUnsupportedRequirementsRead(error))
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    return null;
                }

                throw session.CreateStartupFailure(error);
            }

            if (!response.TryGetProperty("result", out JsonElement result)
                || result.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("The Codex startup authorization helper returned an invalid requirements response.");
            }

            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            bool unsupported = await session.IsUnsupportedStartupOAuthAsync(exception).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            if (unsupported)
            {
                return null;
            }

            throw;
        }
    }

    public async Task SignInAsync(CancellationToken cancellationToken)
    {
        await loginGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LoginTimeout);
        loginLifetime = timeout;
        try
        {
            await WriteRequestAsync(1, "account/gatewayOAuth/login", timeout.Token, new
            {
                target = new { kind = "configServer" },
            }).ConfigureAwait(false);

            while (true)
            {
                JsonElement message = await ReadMessageAsync(timeout.Token).ConfigureAwait(false);
                if (TryGetStartupOAuthNotification(message, out string? status, out string? authUrl))
                {
                    if (string.Equals(status, "failed", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The configuration service could not start browser sign-in.");
                    }

                    if (!string.Equals(status, "started", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!TryValidateAuthorizationUrl(authUrl, out Uri? uri))
                    {
                        throw new InvalidOperationException("The configuration server returned an invalid authorization URL.");
                    }

                    if (TryClaimAuthorizationUrl(ref authorizationUrlOpened))
                    {
                        openAuthorizationUrl(uri);
                    }

                    continue;
                }

                if (!IsResponseFor(message, 1))
                {
                    continue;
                }

                if (message.TryGetProperty("error", out JsonElement loginError))
                {
                    throw CreateStartupFailure(loginError);
                }

                if (!message.TryGetProperty("result", out JsonElement loginResult)
                    || loginResult.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("The configuration server sign-in returned an invalid response.");
                }

                break;
            }

            await WriteRequestAsync(3, "configRequirements/read", timeout.Token).ConfigureAwait(false);
            JsonElement validationResponse = await ReadResponseAsync(3, StartupReadTimeout, timeout.Token).ConfigureAwait(false);
            if (validationResponse.TryGetProperty("error", out JsonElement validationError))
            {
                throw CreateStartupFailure(validationError);
            }

            if (!validationResponse.TryGetProperty("result", out JsonElement validationResult)
                || validationResult.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("The configuration server requirements could not be validated after sign-in.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A canceled line read may still be pending at the stream level. Stopping the
            // managed-startup child below closes its pipes before this reader can be reused.
            await SendCancelAndStopAsync().ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref userCancelRequested) != 0)
            {
                await SendCancelAndStopAsync().ConfigureAwait(false);
                throw new ManagedStartupSignInCanceledException();
            }

            await SendCancelAndStopAsync().ConfigureAwait(false);
            throw new TimeoutException("Configuration server sign-in did not finish within five minutes.");
        }
        finally
        {
            loginLifetime = null;
            loginGate.Release();
        }
    }

    public async Task CancelAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            await StopProcessAsync().ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref userCancelRequested, 1);
        try
        {
            loginLifetime?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await SendCancelAndStopAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync()
    {
        lock (disposeGate)
        {
            disposeTask ??= DisposeCoreAsync();
            return new ValueTask(disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref disposed, 1);
        try
        {
            loginLifetime?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await StopProcessAsync().ConfigureAwait(false);
        await standardErrorDrain.ConfigureAwait(false);
    }

    internal static bool TryValidateAuthorizationUrl(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value)
            || value.Any(char.IsControl)
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(parsed.Host)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool TryClaimAuthorizationUrl(ref int opened)
        => Interlocked.Exchange(ref opened, 1) == 0;

    internal static bool TryGetConfigServerLoginError(JsonElement response)
    {
        return response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("error", out JsonElement error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("data", out JsonElement data)
            && data.ValueKind == JsonValueKind.Object
            && string.Equals(GetString(data, "reason"), "configServer", StringComparison.Ordinal)
            && string.Equals(GetString(data, "action"), "configServerLogin", StringComparison.Ordinal);
    }

    internal static bool TryGetStartupOAuthNotification(JsonElement message, out string? status, out string? authUrl)
    {
        status = null;
        authUrl = null;
        if (message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("method", out JsonElement method)
            || method.ValueKind != JsonValueKind.String
            || !string.Equals(method.GetString(), "account/gatewayOAuth/changed", StringComparison.Ordinal)
            || !message.TryGetProperty("params", out JsonElement parameters)
            || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("target", out JsonElement target)
            || target.ValueKind != JsonValueKind.Object
            || !string.Equals(GetString(target, "kind"), "configServer", StringComparison.Ordinal))
        {
            return false;
        }

        status = GetString(parameters, "status");
        authUrl = GetString(parameters, "authUrl");
        return status is not null;
    }

    private static bool IsResponseFor(JsonElement message, int id)
        => message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("id", out JsonElement responseId)
            && responseId.ValueKind == JsonValueKind.Number
            && responseId.TryGetInt32(out int actual)
            && actual == id;

    private static string? GetString(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private async Task<bool> IsUnsupportedStartupOAuthAsync(Exception exception)
    {
        if (exception is not EndOfStreamException
            && exception is not IOException
            && exception is not InvalidOperationException)
        {
            return false;
        }

        if (!process.HasExited)
        {
            using var exitDeadline = new CancellationTokenSource(UnsupportedOptionExitTimeout);
            try
            {
                await process.WaitForExitAsync(exitDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    return false;
                }
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        if (!process.HasExited)
        {
            return false;
        }

        await standardErrorDrain.ConfigureAwait(false);
        string diagnostics;
        lock (diagnosticsGate)
        {
            diagnostics = standardErrorText.ToString();
        }

        return HasUnsupportedStartupOAuthDiagnostic(diagnostics);
    }

    internal static bool HasUnsupportedStartupOAuthDiagnostic(string? diagnostics)
        => diagnostics is not null
            && diagnostics.Contains("--startup-oauth", StringComparison.OrdinalIgnoreCase)
            && (diagnostics.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)
                || diagnostics.Contains("unknown argument", StringComparison.OrdinalIgnoreCase)
                || diagnostics.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase)
                || diagnostics.Contains("unknown option", StringComparison.OrdinalIgnoreCase));

    private async Task DrainStandardErrorAsync()
    {
        try
        {
            while (await standardError.ReadLineAsync(512, throwIfTooLong: false, CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                lock (diagnosticsGate)
                {
                    if (standardErrorText.Length < 4096)
                    {
                        standardErrorText.AppendLine(line);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
        }
    }

    private static bool IsUnsupportedRequirementsRead(JsonElement error)
        => error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out JsonElement code)
            && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out int errorCode)
            && errorCode == -32601;

    private Task WriteRequestAsync(int id, string method, CancellationToken cancellationToken, object? parameters = null)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null)
        {
            request["params"] = parameters;
        }

        string json = JsonSerializer.Serialize(request);
        lock (writeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            process.StandardInput.WriteLine(json);
            process.StandardInput.Flush();
        }

        return Task.CompletedTask;
    }

    private async Task<JsonElement> ReadResponseAsync(int id, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                JsonElement message = await ReadMessageAsync(deadline.Token).ConfigureAwait(false);
                if (IsResponseFor(message, id))
                {
                    return message;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Codex startup authorization helper did not answer in time.");
        }
    }

    private async Task<JsonElement> ReadMessageAsync(CancellationToken cancellationToken)
    {
        string? line;
        try
        {
            line = await standardOutput.ReadLineAsync(MaximumMessageLength, throwIfTooLong: true, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException("The Codex startup authorization helper returned an oversized message.", exception);
        }

        if (line is null)
        {
            throw new EndOfStreamException("The Codex startup authorization helper closed its output.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The Codex startup authorization helper returned malformed JSON.", exception);
        }
    }

    private InvalidOperationException CreateStartupFailure(JsonElement error)
    {
        string? message = GetString(error, "message");
        string safeMessage = string.IsNullOrWhiteSpace(message)
            ? "The managed configuration could not be loaded."
            : redactor.Redact(message);
        if (safeMessage.Length > 512)
        {
            safeMessage = safeMessage[..512];
        }

        return new InvalidOperationException(safeMessage);
    }

    private async Task SendCancelAndStopAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                await WriteRequestAsync(2, "account/gatewayOAuth/cancel", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }

        await StopProcessAsync().ConfigureAwait(false);
    }

    private Task StopProcessAsync()
    {
        lock (stopGate)
        {
            stopTask ??= StopProcessCoreAsync();
            return stopTask;
        }
    }

    private async Task StopProcessCoreAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                using var timeout = new CancellationTokenSource(ProcessStopTimeout);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            process.Dispose();
        }
    }
}

internal sealed class BoundedLineReader
{
    private readonly TextReader reader;
    private readonly char[] buffer = new char[4096];
    private int bufferOffset;
    private int bufferLength;
    private bool endOfStream;
    private bool readWasAbandoned;

    public BoundedLineReader(TextReader reader)
    {
        this.reader = reader;
    }

    public async Task<string?> ReadLineAsync(int maximumLength, bool throwIfTooLong, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);

        if (readWasAbandoned)
        {
            throw new InvalidOperationException("The line reader cannot be reused after a canceled read.");
        }

        if (endOfStream)
        {
            return null;
        }

        var line = new StringBuilder(Math.Min(maximumLength, 256));
        bool tooLong = false;
        while (true)
        {
            if (bufferOffset >= bufferLength)
            {
                Task<int> read = reader.ReadAsync(buffer.AsMemory(), cancellationToken).AsTask();
                try
                {
                    bufferLength = await read.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Some TextReader implementations ignore cancellation. Retain an observer
                    // for the late read and make this buffer unusable before it can be modified.
                    readWasAbandoned = true;
                    _ = ObserveAbandonedReadAsync(read);
                    throw;
                }

                bufferOffset = 0;
                if (bufferLength == 0)
                {
                    endOfStream = true;
                    return line.Length == 0 && !tooLong ? null : line.ToString().TrimEnd('\r');
                }
            }

            char current = buffer[bufferOffset++];
            if (current == '\n')
            {
                if (tooLong && throwIfTooLong)
                {
                    throw new InvalidDataException("The input line exceeded its configured limit.");
                }

                return line.ToString().TrimEnd('\r');
            }

            if (line.Length < maximumLength)
            {
                line.Append(current);
            }
            else
            {
                tooLong = true;
                if (throwIfTooLong)
                {
                    throw new InvalidDataException("The input line exceeded its configured limit.");
                }
            }
        }
    }

    private static async Task ObserveAbandonedReadAsync(Task<int> read)
    {
        try
        {
            await read.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller terminates the child process after cancellation; the late pipe error is expected.
        }
    }
}

internal sealed class ManagedStartupSignInCanceledException : OperationCanceledException
{
    public ManagedStartupSignInCanceledException()
        : base("Configuration service sign-in was canceled.")
    {
    }
}
