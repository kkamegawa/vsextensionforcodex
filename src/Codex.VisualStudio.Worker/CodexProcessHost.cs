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
    // This explicit opt-in keeps MCP auth variables separate from arbitrary inherited secrets.
    internal const string McpEnvironmentVariableAllowListName = "CODEX_VS_MCP_ENV_ALLOWLIST";

    private const int MaximumMcpEnvironmentVariableAllowListLength = 2048;
    private const int MaximumMcpEnvironmentVariableCount = 32;
    private const int MaximumMcpEnvironmentVariableNameLength = 128;
    // These names can inject code or change the runtime used by App Server or its children.
    private static readonly HashSet<string> BlockedMcpEnvironmentVariableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BASH_ENV",
        "COMSPEC",
        "CODEX_HOME",
        "CODEX_VS_DIAGNOSTICS",
        "CODEX_VS_MCP_ENV_ALLOWLIST",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_ROOT",
        "DOTNET_SHARED_STORE",
        "DOTNET_STARTUP_HOOKS",
        "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "COR_ENABLE_PROFILING",
        "COR_PROFILER",
        "COR_PROFILER_PATH",
        "DYLD_FRAMEWORK_PATH",
        "DYLD_LIBRARY_PATH",
        "DYLD_INSERT_LIBRARIES",
        "DYLD_FALLBACK_FRAMEWORK_PATH",
        "DYLD_FALLBACK_LIBRARY_PATH",
        "ENV",
        "EDITOR",
        "CARGO_HOME",
        "CARGO_BUILD_RUSTC_WRAPPER",
        "CARGO_ENCODED_RUSTFLAGS",
        "CURL_CA_BUNDLE",
        "GOFLAGS",
        "GOPATH",
        "GOROOT",
        "GIT_CONFIG_COUNT",
        "GIT_CONFIG_GLOBAL",
        "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG_SYSTEM",
        "GIT_ASKPASS",
        "GIT_EXEC_PATH",
        "GIT_PROXY_COMMAND",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "GIT_TEMPLATE_DIR",
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GRADLE_OPTS",
        "MAVEN_OPTS",
        "OPENSSL_CONF",
        "OPENSSL_MODULES",
        "PHPRC",
        "JAVA_TOOL_OPTIONS",
        "JDK_JAVA_OPTIONS",
        "LD_AUDIT",
        "LD_DEBUG",
        "LD_LIBRARY_PATH",
        "LD_PRELOAD",
        "NODE_OPTIONS",
        "NODE_PATH",
        "NODE_TLS_REJECT_UNAUTHORIZED",
        "NPM_CONFIG_SCRIPT_SHELL",
        "NPM_CONFIG_PREFIX",
        "PATHEXT",
        "PAGER",
        "PERL5OPT",
        "PSModulePath",
        "PYTHONHOME",
        "PYTHONUSERBASE",
        "PYTHONPATH",
        "PYTHONSTARTUP",
        "RUBYLIB",
        "RUBYOPT",
        "RUSTC_BOOTSTRAP",
        "RUSTC_WRAPPER",
        "RUSTFLAGS",
        "SSLKEYLOGFILE",
        "SSL_CERT_DIR",
        "SSL_CERT_FILE",
        "SSH_ASKPASS",
        "XDG_CACHE_HOME",
        "XDG_CONFIG_HOME",
        "XDG_DATA_HOME",
        "_JAVA_OPTIONS",
    };
    private static readonly string[] BlockedMcpEnvironmentVariablePrefixes =
    [
        "GIT_CONFIG_KEY_",
        "GIT_CONFIG_VALUE_",
        "DYLD_FALLBACK_",
    ];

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
    private readonly EventDiagnosticsWriter? eventDiagnostics;
    private readonly BearerTokenFileReader tokenReader;
    private readonly RemoteStartupLimits limits;
    private readonly Action<Uri> openAuthorizationUrl;
    private readonly object managedStartupGate = new();
    private readonly SemaphoreSlim processLifecycleGate = new(1, 1);
    private readonly List<IDisposable> mcpEnvironmentSecretLeases = [];
    private Process? process;
    private Task? standardErrorReadTask;
    private int? processId;
    private ManagedStartupOAuthSession? managedStartupSession;
    private bool isDisposed;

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
        EventDiagnosticsWriter? eventDiagnostics = null,
        Action<Uri>? openAuthorizationUrl = null)
    {
        this.redactor = redactor;
        this.networking = networking;
        this.eventDiagnostics = eventDiagnostics;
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
        await processLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await StartCoreAsync(codexPath, workingDirectory, sandboxBackend, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            processLifecycleGate.Release();
        }
    }

    private async Task StartCoreAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken)
    {
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        CredentialFingerprint = null;
        string resolvedCodexPath = CodexExecutableResolver.Resolve(codexPath);

        ProcessStartInfo startInfo = CreateStartInfo(resolvedCodexPath, workingDirectory, sandboxBackend);
        var forwardedSecretValues = new List<string>();
        string? evaluationOverride = Environment.GetEnvironmentVariable(McpEnvironmentVariableAllowListName);
        McpEnvironmentVariableConfigSnapshot configSnapshot = evaluationOverride is null
            ? await McpEnvironmentVariableConfigReader.ReadAsync(
                resolvedCodexPath,
                startInfo.WorkingDirectory,
                cancellationToken).ConfigureAwait(false)
            : new McpEnvironmentVariableConfigSnapshot([], IsComplete: true);
        McpEnvironmentVariableForwardingStatus forwardingStatus = PopulateChildEnvironment(
            startInfo.Environment,
            evaluationOverride,
            configSnapshot,
            forwardedSecretValues);
        mcpEnvironmentSecretLeases.AddRange(RegisterMcpEnvironmentSecrets(redactor, forwardedSecretValues));
        eventDiagnostics?.Write("mcpServer/environment", GetMcpEnvironmentDiagnosticStage(forwardingStatus), "local");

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
            ReleaseMcpEnvironmentSecretLeases();
            WorkerDiagnostics.Write("codex app-server process start failed", ex);
            throw;
        }

        process = startedProcess;
        processId = startedProcess.Id;
        eventDiagnostics?.Write("appserver/connection", "local_process_started", "outbound");
        startedProcess.EnableRaisingEvents = true;
        startedProcess.Exited += OnExited;
        WorkerDiagnostics.Write($"codex app-server process started pid={processId}");
        standardErrorReadTask = Task.Run(() => ReadStandardErrorAsync(startedProcess), CancellationToken.None);
        Connection = new JsonLineRpcConnection(
            startedProcess.StandardOutput.BaseStream,
            startedProcess.StandardInput.BaseStream,
            eventDiagnostics: eventDiagnostics);
        try
        {
            await Connection.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                WorkerDiagnostics.Write("codex app-server failed-start cleanup failed", cleanupException);
            }

            throw;
        }

        eventDiagnostics?.Write("appserver/connection", "local_transport_started", "local");
    }

    internal static bool IsLegacyStartupVersion(string output)
    {
        const string prefix = "codex-cli ";
        string text = output.Trim();
        return text.StartsWith(prefix, StringComparison.Ordinal)
            && CodexCliVersion.TryParse(text[prefix.Length..], out CodexCliVersion? version)
            && version is { Major: 0, Minor: >= 170 and <= 173 };
    }

    private static async Task<bool> IsLegacyStartupCliAsync(string path, string workingDirectory, CancellationToken token)
    {
        ProcessStartInfo command = CreateCommandStartInfo(path, workingDirectory, ["--version"]);
        BoundedProcessResult result = await BoundedProcessRunner.RunAsync(
            command.FileName, command.ArgumentList.ToArray(), command.WorkingDirectory, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        return result.ExitCode == 0 && !result.TimedOut && IsLegacyStartupVersion(result.StandardOutput);
    }

    public async Task<bool> PrepareManagedStartupAsync(
        string codexPath,
        string workingDirectory,
        WindowsSandboxBackendPreference sandboxBackend,
        CancellationToken cancellationToken)
    {
        await processLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
            string resolvedCodexPath = CodexExecutableResolver.Resolve(codexPath);
            if (await IsLegacyStartupCliAsync(resolvedCodexPath, workingDirectory, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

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
        finally
        {
            processLifecycleGate.Release();
        }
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
        await processLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await StartRemoteCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            processLifecycleGate.Release();
        }
    }

    private async Task StartRemoteCoreAsync(RemoteConnectionRequest request, CancellationToken cancellationToken)
    {
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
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
            connection = new WebSocketJsonRpcConnection(
                endpoint.Endpoint,
                token,
                invoker,
                JsonLineRpcConnection.DefaultMaxLineBytes,
                eventDiagnostics);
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
            eventDiagnostics?.Write("appserver/connection", "remote_handshake_failed", "local", outcome: "failed");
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
        eventDiagnostics?.Write("appserver/connection", "remote_connected", "local", outcome: "success");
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
        await processLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            processLifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await DisposeManagedStartupSessionAsync().ConfigureAwait(false);
        if (Connection is not null)
        {
            eventDiagnostics?.Write("appserver/connection", "close_requested", "local");
            await Connection.DisposeAsync().ConfigureAwait(false);
            Connection = null;
            eventDiagnostics?.Write("appserver/connection", "closed", "local", outcome: "success");
        }

        // A remote stop closes only the Worker-owned socket; the external server keeps running.
        Interlocked.Exchange(ref ownedRemoteInvoker, null)?.Dispose();
        Interlocked.Exchange(ref remoteSecretLease, null)?.Dispose();
        CredentialFingerprint = null;

        Process? current = process;
        if (current is null)
        {
            ReleaseMcpEnvironmentSecretLeases();
            return;
        }

        current.Exited -= OnExited;
        if (!current.HasExited)
        {
            try
            {
                current.StandardInput.Close();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await current.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!current.HasExited)
                {
                    current.Kill(entireProcessTree: true);
                }

                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await current.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("The Codex process did not exit after it was terminated.");
                }
            }
        }

        Task? stderrTask = standardErrorReadTask;
        bool stderrDrained = true;
        if (stderrTask is not null)
        {
            try
            {
                await stderrTask.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                stderrDrained = false;
            }
            catch (Exception)
            {
                // A completed reader has stopped handling output, even if its stream failed.
            }

            standardErrorReadTask = null;
        }

        current.Dispose();
        process = null;
        processId = null;
        List<IDisposable> leases = TakeMcpEnvironmentSecretLeases();
        if (stderrTask is not null && !stderrDrained)
        {
            _ = ReleaseMcpEnvironmentSecretLeasesWhenOutputCompletes(stderrTask, leases);
        }
        else
        {
            DisposeMcpEnvironmentSecretLeases(leases);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await processLifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            isDisposed = true;
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            processLifecycleGate.Release();
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(isDisposed, this);

    // Rebuilds the child environment from a curated allow-list rather than
    // inheriting the full parent environment, so secrets are not leaked into
    // codex while still forwarding the proxy, TLS, and system variables it needs.
    internal static McpEnvironmentVariableForwardingStatus PopulateChildEnvironment(
        IDictionary<string, string?> target,
        string? evaluationOverride = null,
        McpEnvironmentVariableConfigSnapshot? configSnapshot = null,
        ICollection<string>? forwardedSecretValues = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Clear();
        foreach (string name in EnvironmentAllowList)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                target[name] = value;
            }
        }

        bool hasEvaluationOverride = evaluationOverride is not null;
        if (hasEvaluationOverride && evaluationOverride!.Length > MaximumMcpEnvironmentVariableAllowListLength)
        {
            return McpEnvironmentVariableForwardingStatus.InvalidAllowList;
        }

        string[] requestedNames = hasEvaluationOverride
            ? evaluationOverride!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : configSnapshot?.EnvironmentVariableNames.ToArray() ?? [];
        bool configReadIncomplete = !hasEvaluationOverride && configSnapshot is { IsComplete: false };
        if (requestedNames.Length == 0)
        {
            if (hasEvaluationOverride)
            {
                return McpEnvironmentVariableForwardingStatus.EmptyEvaluationOverride;
            }

            return configReadIncomplete
                ? McpEnvironmentVariableForwardingStatus.ConfigReadIncomplete
                : McpEnvironmentVariableForwardingStatus.NoConfigReferences;
        }

        var customNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int rejectedNames = 0;
        foreach (string name in requestedNames)
        {
            if (EnvironmentAllowList.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsSafeMcpEnvironmentVariableName(name))
            {
                rejectedNames++;
                continue;
            }

            customNames.Add(name);
            if (customNames.Count > MaximumMcpEnvironmentVariableCount)
            {
                customNames.Remove(name);
                rejectedNames++;
            }
        }

        if (customNames.Count == 0)
        {
            if (configReadIncomplete)
            {
                return McpEnvironmentVariableForwardingStatus.ConfigReadIncomplete;
            }

            return rejectedNames > 0
                ? McpEnvironmentVariableForwardingStatus.SomeNamesRejected
                : McpEnvironmentVariableForwardingStatus.NoCustomVariables;
        }

        int availableValues = 0;
        foreach (string name in customNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            target[name] = value;
            forwardedSecretValues?.Add(value);
            availableValues++;
        }

        if (configReadIncomplete)
        {
            return McpEnvironmentVariableForwardingStatus.ConfigReadIncomplete;
        }

        return (rejectedNames > 0, availableValues) switch
        {
            (true, 0) => McpEnvironmentVariableForwardingStatus.SomeNamesRejectedValuesUnavailable,
            (true, var count) when count == customNames.Count => McpEnvironmentVariableForwardingStatus.SomeNamesRejectedAllValuesForwarded,
            (true, _) => McpEnvironmentVariableForwardingStatus.SomeNamesRejectedSomeValuesForwarded,
            (false, 0) => McpEnvironmentVariableForwardingStatus.ValuesUnavailable,
            (false, var count) when count == customNames.Count => McpEnvironmentVariableForwardingStatus.AllValuesForwarded,
            _ => McpEnvironmentVariableForwardingStatus.SomeValuesForwarded,
        };
    }

    internal static IReadOnlyList<IDisposable> RegisterMcpEnvironmentSecrets(
        ISecretRedactor secretRedactor,
        IEnumerable<string> forwardedSecretValues)
    {
        ArgumentNullException.ThrowIfNull(secretRedactor);
        ArgumentNullException.ThrowIfNull(forwardedSecretValues);
        var leases = new List<IDisposable>();
        try
        {
            foreach (string secret in forwardedSecretValues.Where(static value => !string.IsNullOrEmpty(value))
                .Distinct(StringComparer.Ordinal))
            {
                leases.Add(secretRedactor.RegisterSecret(secret));
            }

            return leases;
        }
        catch
        {
            foreach (IDisposable lease in leases)
            {
                lease.Dispose();
            }

            throw;
        }
    }

    private void ReleaseMcpEnvironmentSecretLeases()
        => DisposeMcpEnvironmentSecretLeases(TakeMcpEnvironmentSecretLeases());

    private List<IDisposable> TakeMcpEnvironmentSecretLeases()
    {
        var leases = mcpEnvironmentSecretLeases.ToList();
        mcpEnvironmentSecretLeases.Clear();
        return leases;
    }

    private static void DisposeMcpEnvironmentSecretLeases(IReadOnlyList<IDisposable> leases)
    {
        for (int index = leases.Count - 1; index >= 0; index--)
        {
            leases[index].Dispose();
        }
    }

    internal static Task ReleaseMcpEnvironmentSecretLeasesWhenOutputCompletes(
        Task outputTask,
        IReadOnlyList<IDisposable> leases)
    {
        ArgumentNullException.ThrowIfNull(outputTask);
        ArgumentNullException.ThrowIfNull(leases);
        return outputTask.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                DisposeMcpEnvironmentSecretLeases((IReadOnlyList<IDisposable>)state!);
            },
            leases,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal static void PopulateMcpConfigReaderEnvironment(IDictionary<string, string?> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Clear();
        string[] allowedNames =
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
            "SystemRoot",
            "windir",
            "SystemDrive",
            "ComSpec",
            "PATHEXT",
            "PROCESSOR_ARCHITECTURE",
            "NUMBER_OF_PROCESSORS",
        ];

        foreach (string name in allowedNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                target[name] = value;
            }
        }
    }

    private static bool IsSafeMcpEnvironmentVariableName(string name)
    {
        if (name.Length is 0 or > MaximumMcpEnvironmentVariableNameLength
            || BlockedMcpEnvironmentVariableNames.Contains(name)
            || BlockedMcpEnvironmentVariablePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!(name[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_'))
        {
            return false;
        }

        return name.Skip(1).All(static character => character is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '_');
    }

    private static string GetMcpEnvironmentDiagnosticStage(McpEnvironmentVariableForwardingStatus status)
        => status switch
        {
            McpEnvironmentVariableForwardingStatus.NoConfigReferences => "child_environment_config_no_references",
            McpEnvironmentVariableForwardingStatus.ConfigReadIncomplete => "child_environment_config_read_incomplete",
            McpEnvironmentVariableForwardingStatus.EmptyEvaluationOverride => "child_environment_evaluation_override_empty",
            McpEnvironmentVariableForwardingStatus.InvalidAllowList => "child_environment_evaluation_override_invalid",
            McpEnvironmentVariableForwardingStatus.NoCustomVariables => "child_environment_config_no_custom_variables",
            McpEnvironmentVariableForwardingStatus.SomeNamesRejected => "child_environment_some_names_rejected",
            McpEnvironmentVariableForwardingStatus.SomeNamesRejectedValuesUnavailable => "child_environment_some_names_rejected_values_missing",
            McpEnvironmentVariableForwardingStatus.SomeNamesRejectedSomeValuesForwarded => "child_environment_some_names_rejected_values_partial",
            McpEnvironmentVariableForwardingStatus.SomeNamesRejectedAllValuesForwarded => "child_environment_some_names_rejected_values_forwarded",
            McpEnvironmentVariableForwardingStatus.ValuesUnavailable => "child_environment_values_missing",
            McpEnvironmentVariableForwardingStatus.SomeValuesForwarded => "child_environment_values_partial",
            McpEnvironmentVariableForwardingStatus.AllValuesForwarded => "child_environment_values_forwarded",
            _ => "child_environment_unknown",
        };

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
            StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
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

    private async Task ReadStandardErrorAsync(Process source)
    {
        while (true)
        {
            string? line = await source.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            try
            {
                StandardErrorReceived?.Invoke(this, redactor.Redact(line));
            }
            catch
            {
                // Keep draining output even if an observer fails, so secrets remain protected.
            }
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

internal enum McpEnvironmentVariableForwardingStatus
{
    NoConfigReferences,
    ConfigReadIncomplete,
    EmptyEvaluationOverride,
    InvalidAllowList,
    NoCustomVariables,
    SomeNamesRejected,
    SomeNamesRejectedValuesUnavailable,
    SomeNamesRejectedSomeValuesForwarded,
    SomeNamesRejectedAllValuesForwarded,
    ValuesUnavailable,
    SomeValuesForwarded,
    AllValuesForwarded,
}
