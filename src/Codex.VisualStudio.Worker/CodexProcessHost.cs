using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Authentication;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public interface ICodexProcessHost : IAsyncDisposable
{
    event EventHandler<string>? StandardErrorReceived;

    event EventHandler<int>? Exited;

    int? ProcessId { get; }

    // SHA-256 of the current remote bearer credential; it is Worker-only and never logged or
    // returned across the Extension boundary. Local process hosts have no credential fingerprint.
    string? CredentialFingerprint => null;

    IJsonRpcConnection? Connection { get; }

    Task StartAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken);

    Task<bool> PrepareManagedStartupAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken)
        => Task.FromResult(false);

    Task CompleteManagedStartupLoginAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    Task CancelManagedStartupLoginAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    Task StartRemoteAsync(RemoteConnectionRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException("This process host does not support remote connections.");

    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Explicit remote connection request. Holds metadata only; the token is read by the host
/// immediately before the handshake.
/// </summary>
public sealed record RemoteConnectionRequest(string Endpoint, string TokenFilePath);

/// <summary>
/// Stage caps for one explicit remote connection startup. Each stage also receives no more than
/// the remaining overall budget, which the caller enforces through its cancellation token.
/// </summary>
public sealed record RemoteStartupLimits(
    TimeSpan Overall,
    TimeSpan TokenRead,
    TimeSpan Handshake,
    TimeSpan Initialize,
    TimeSpan AccountRead)
{
    public static RemoteStartupLimits Default { get; } = new(
        TimeSpan.FromSeconds(45),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(15));
}

public sealed class CodexProcessHost : ICodexProcessHost
{
    private static readonly string[] EnvironmentAllowList =
    [
        "PATH",
        "USERPROFILE",
        "APPDATA",
        "LOCALAPPDATA",
        "TEMP",
        "TMP",
        "HOME",
        "CODEX_HOME",
        "CODEX_PATH",
        "OPENAI_API_KEY",

        // Proxy configuration. Without these, codex attempts a direct connection
        // and corporate DNS refuses to resolve chatgpt.com (WSANO_RECOVERY,
        // os error 11003). Windows environment lookups are case-insensitive, so
        // the upper-case names also match a user's lower-case http_proxy etc.
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",

        // Corporate TLS/CA bundles for proxies that perform TLS interception.
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "REQUESTS_CA_BUNDLE",
        "NODE_EXTRA_CA_CERTS",

        // Essential Windows system variables that native networking and TLS
        // (schannel) rely on once the inherited environment is cleared.
        "SystemRoot",
        "windir",
        "SystemDrive",
        "ComSpec",

        // PATHEXT lists the extensions Windows treats as executable (.EXE;.CMD;.BAT;...).
        // Without it, command resolution cannot find script-based launchers: when codex on
        // PATH is a shim (e.g. a mise shim that internally runs `mise x -- codex app-server`),
        // the inner lookup fails to resolve codex.cmd / the real binary and the launcher exits
        // with "cannot find binary path" (app-server exit code 1).
        "PATHEXT",
        "PROCESSOR_ARCHITECTURE",
        "NUMBER_OF_PROCESSORS",
    ];

    private readonly ISecretRedactor redactor;
    private readonly WorkerNetworking? networking;
    private readonly BearerTokenFileReader tokenReader;
    private readonly RemoteStartupLimits limits;
    private readonly Action<Uri> openAuthorizationUrl;
    private readonly object managedStartupGate = new();
    private Process? process;
    private int? processId;
    private ManagedStartupOAuthSession? managedStartupSession;

    // Owned per remote connection: the redaction lease for the token that authenticated it and,
    // for exact localhost, the pinned invoker. Both are released only after the connection (its
    // pumps, pending requests, and server-request handlers) has been disposed.
    private IDisposable? remoteSecretLease;
    private HttpMessageInvoker? ownedRemoteInvoker;
    public string? CredentialFingerprint { get; private set; }

    public CodexProcessHost(
        ISecretRedactor redactor,
        WorkerNetworking? networking = null,
        BearerTokenFileReader? tokenReader = null,
        RemoteStartupLimits? limits = null,
        Action<Uri>? openAuthorizationUrl = null)
    {
        this.redactor = redactor;
        this.networking = networking;
        this.tokenReader = tokenReader ?? new BearerTokenFileReader();
        this.limits = limits ?? RemoteStartupLimits.Default;
        this.openAuthorizationUrl = openAuthorizationUrl ?? OpenAuthorizationUrl;
    }

    public event EventHandler<string>? StandardErrorReceived;

    public event EventHandler<int>? Exited;

    public int? ProcessId => processId;

    public IJsonRpcConnection? Connection { get; private set; }

    public async Task StartAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        CredentialFingerprint = null;
        string resolvedCodexPath = CodexExecutableResolver.Resolve(codexPath);

        ProcessStartInfo startInfo = CreateStartInfo(resolvedCodexPath, workingDirectory, sandboxBackend);
        PopulateChildEnvironment(startInfo.Environment);

        var startedProcess = new Process { StartInfo = startInfo };
        WorkerDiagnostics.Write($"codex app-server process start requested sandboxBackend={sandboxBackend}");
        try
        {
            if (!startedProcess.Start())
            {
                throw new InvalidOperationException("Failed to start codex app-server.");
            }
        }
        catch (Exception ex)
        {
            startedProcess.Dispose();
            WorkerDiagnostics.Write("codex app-server process start failed", ex);
            throw;
        }

        process = startedProcess;
        processId = startedProcess.Id;
        startedProcess.EnableRaisingEvents = true;
        startedProcess.Exited += OnExited;
        WorkerDiagnostics.Write($"codex app-server process started pid={processId}");
        _ = Task.Run(() => ReadStandardErrorAsync(startedProcess, cancellationToken), CancellationToken.None);
        Connection = new JsonLineRpcConnection(startedProcess.StandardOutput.BaseStream, startedProcess.StandardInput.BaseStream);
        await Connection.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> PrepareManagedStartupAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        string resolvedCodexPath = CodexExecutableResolver.Resolve(codexPath);
        ProcessStartInfo startInfo = CreateCommandStartInfo(
            resolvedCodexPath,
            workingDirectory,
            ["app-server", "--startup-oauth"],
            sandboxBackend);
        PopulateChildEnvironment(startInfo.Environment);
        WorkerDiagnostics.Write("codex managed startup requirements check requested");
        ManagedStartupOAuthSession? startupSession = await ManagedStartupOAuthSession.TryStartIfRequiredAsync(
            startInfo,
            redactor,
            openAuthorizationUrl,
            cancellationToken).ConfigureAwait(false);
        lock (managedStartupGate)
        {
            managedStartupSession = startupSession;
        }

        return startupSession is not null;
    }

    public async Task CompleteManagedStartupLoginAsync(CancellationToken cancellationToken)
    {
        ManagedStartupOAuthSession session;
        lock (managedStartupGate)
        {
            session = managedStartupSession
                ?? throw new InvalidOperationException("No managed configuration sign-in is pending.");
        }

        try
        {
            await session.SignInAsync(cancellationToken).ConfigureAwait(false);
            WorkerDiagnostics.Write("codex managed startup requirements validated after sign-in");
        }
        finally
        {
            lock (managedStartupGate)
            {
                if (ReferenceEquals(managedStartupSession, session))
                {
                    managedStartupSession = null;
                }
            }

            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task CancelManagedStartupLoginAsync(CancellationToken cancellationToken)
    {
        ManagedStartupOAuthSession? session;
        lock (managedStartupGate)
        {
            session = managedStartupSession;
            managedStartupSession = null;
        }

        if (session is not null)
        {
            try
            {
                await session.CancelAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task StartRemoteAsync(RemoteConnectionRequest request, CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        WorkerNetworking network = networking
            ?? throw new InvalidOperationException("Remote connections require the Worker networking factory.");

        // Endpoint policy and exact-localhost DNS verification run before any token access.
        VerifiedRemoteEndpoint endpoint = await network.VerifyAsync(request.Endpoint, cancellationToken).ConfigureAwait(false);

        string token = await RunStageAsync(
            stage => tokenReader.ReadAsync(request.TokenFilePath, stage),
            limits.TokenRead,
            cancellationToken).ConfigureAwait(false);
        CredentialFingerprint = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))
            .ToLowerInvariant();
        IDisposable lease = redactor.RegisterSecret(token);
        (HttpMessageInvoker invoker, bool ownsInvoker) = network.SelectInvoker(endpoint);
        WebSocketJsonRpcConnection? connection = null;
        try
        {
            connection = new WebSocketJsonRpcConnection(endpoint.Endpoint, token, invoker);
            WebSocketJsonRpcConnection candidate = connection;
            await RunStageAsync(
                async stage =>
                {
                    await candidate.StartAsync(stage).ConfigureAwait(false);
                    return true;
                },
                limits.Handshake,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CredentialFingerprint = null;
            RemoteConnectionFailure failure = ex switch
            {
                RemoteConnectionException remote => remote.Failure,
                OperationCanceledException => RemoteConnectionFailure.None,
                _ => ClassifyHandshakeFailure(ex, connection?.HandshakeHttpStatus),
            };
            WorkerDiagnostics.Write($"remote handshake failed category={failure}", ex);

            // Retire the candidate before releasing its lease so no callback outlives the secret.
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            if (ownsInvoker)
            {
                invoker.Dispose();
            }

            lease.Dispose();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw ex as RemoteConnectionException ?? new RemoteConnectionException(failure);
        }

        Connection = connection;
        remoteSecretLease = lease;
        ownedRemoteInvoker = ownsInvoker ? invoker : null;
    }

    // Converts a stage timeout into a categorized Timeout while preserving the caller's own
    // cancellation (including the overall startup deadline) as cancellation.
    internal static async Task<T> RunStageAsync<T>(
        Func<CancellationToken, Task<T>> action,
        TimeSpan cap,
        CancellationToken cancellationToken)
    {
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stage.CancelAfter(cap);
        try
        {
            return await action(stage.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemoteConnectionException(RemoteConnectionFailure.Timeout);
        }
        catch (WebSocketException ex) when (cancellationToken.IsCancellationRequested)
        {
            // ConnectAsync can surface a parent cancellation (caller or overall startup deadline)
            // as WebSocketException; preserve it as cancellation instead of a network failure.
            throw new OperationCanceledException("The remote startup was canceled.", ex, cancellationToken);
        }
        catch (WebSocketException) when (stage.IsCancellationRequested)
        {
            throw new RemoteConnectionException(RemoteConnectionFailure.Timeout);
        }
    }

    internal static RemoteConnectionFailure ClassifyHandshakeFailure(Exception exception, int? handshakeStatus)
    {
        if (HttpStatusText.IsAuthenticationFailure(handshakeStatus))
        {
            return RemoteConnectionFailure.AuthenticationRejected;
        }

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return RemoteConnectionFailure.CertificateRejected;
            }
        }

        // The server was reached and answered the upgrade with another status (wrong routing
        // path, redirect, server error); that is not a DNS, proxy, or network failure.
        return handshakeStatus is not null
            ? RemoteConnectionFailure.UpgradeRejected
            : RemoteConnectionFailure.NetworkFailure;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await DisposeManagedStartupSessionAsync().ConfigureAwait(false);
        if (Connection is not null)
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            Connection = null;
        }

        // A remote stop closes only the Worker-owned socket; the external server keeps running.
        Interlocked.Exchange(ref ownedRemoteInvoker, null)?.Dispose();
        Interlocked.Exchange(ref remoteSecretLease, null)?.Dispose();
        CredentialFingerprint = null;

        Process? current = process;
        process = null;
        processId = null;
        if (current is null)
        {
            return;
        }

        current.Exited -= OnExited;
        if (!current.HasExited)
        {
            current.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await current.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                current.Kill(entireProcessTree: true);
            }
        }

        current.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // Rebuilds the child environment from a curated allow-list rather than
    // inheriting the full parent environment, so secrets are not leaked into
    // codex while still forwarding the proxy, TLS, and system variables it needs.
    internal static void PopulateChildEnvironment(IDictionary<string, string?> target)
    {
        target.Clear();
        foreach (string name in EnvironmentAllowList)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                target[name] = value;
            }
        }
    }

    // Fixed, allow-listed config overrides. Bare values parse as TOML strings, so no quoting is
    // needed on either the direct or the cmd.exe launch path.
    internal static IReadOnlyList<string> GetSandboxBackendArguments(WindowsSandboxBackendPreference sandboxBackend)
        => sandboxBackend switch
        {
            WindowsSandboxBackendPreference.PreferMxc => ["-c", "features.prefer_mxc=true"],
            WindowsSandboxBackendPreference.RequireMxc => ["-c", "windows.sandbox=mxc"],
            WindowsSandboxBackendPreference.DisableMxc => ["-c", "windows.allow_mxc=false"],
            _ => [],
        };

    internal static ProcessStartInfo CreateStartInfo(
        string resolvedCodexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend = WindowsSandboxBackendPreference.FollowCodexConfig)
        => CreateCommandStartInfo(resolvedCodexPath, workingDirectory, ["app-server"], sandboxBackend);

    internal static ProcessStartInfo CreateCommandStartInfo(
        string resolvedCodexPath,
        string workingDirectory,
        IReadOnlyList<string> commandArguments,
        WindowsSandboxBackendPreference sandboxBackend = WindowsSandboxBackendPreference.FollowCodexConfig)
    {
        IReadOnlyList<string> sandboxArguments = GetSandboxBackendArguments(sandboxBackend);
        string[] arguments = commandArguments.Concat(sandboxArguments).ToArray();
        bool isCommandScript = IsCommandScript(resolvedCodexPath);
        string effectiveWorkingDirectory = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = effectiveWorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        if (isCommandScript)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add($"\"\"{resolvedCodexPath}\" {string.Join(' ', arguments)}\"");

            // For script launchers (cmd/bat), force cmd.exe to run without creating
            // a visible console window. codex.exe direct launch keeps inherited hidden
            // console behavior to preserve child shell command execution semantics.
            startInfo.CreateNoWindow = true;
            WorkerDiagnostics.Write("codex launcher script detected; using hidden command interpreter startup");
        }
        else
        {
            startInfo.FileName = resolvedCodexPath;
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            // CREATE_NO_WINDOW leaves codex without any console, so when it spawns cmd.exe
            // to run shell commands, Windows allocates a new visible console window for each
            // one. Instead, let codex inherit this worker's (hidden) console - see
            // HiddenConsole and the worker startup in WorkerBridge - so its cmd.exe children
            // inherit that same hidden console and never pop up a window.
            startInfo.CreateNoWindow = false;
        }

        return startInfo;
    }

    internal static bool IsCommandScript(string path)
        => string.Equals(Path.GetExtension(path), ".cmd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetExtension(path), ".bat", StringComparison.OrdinalIgnoreCase);

    private async Task ReadStandardErrorAsync(Process source, CancellationToken cancellationToken)
    {
        try
        {
            while (!source.HasExited && !cancellationToken.IsCancellationRequested)
            {
                string? line = await source.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                StandardErrorReceived?.Invoke(this, redactor.Redact(line));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DisposeManagedStartupSessionAsync()
    {
        ManagedStartupOAuthSession? session;
        lock (managedStartupGate)
        {
            session = managedStartupSession;
            managedStartupSession = null;
        }

        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void OpenAuthorizationUrl(Uri uri)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    private void OnExited(object? sender, EventArgs e)
    {
        if (sender is Process source)
        {
            int exitCode;
            try
            {
                exitCode = source.ExitCode;
            }
            catch (InvalidOperationException)
            {
                exitCode = -1;
            }

            processId = null;
            Exited?.Invoke(this, exitCode);
        }
    }
}
