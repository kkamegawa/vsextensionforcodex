using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Serialization;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using StreamJsonRpc;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class WorkerRpcServiceTests
{
    [TestMethod]
    public async Task LocalConnectWaitsForExplicitManagedStartupSignInBeforeStartingAppServer()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var host = new FakeProcessHost(connection);
        int prepareCalls = 0;
        host.OnPrepareManagedStartup = (_, _, _, _) => Task.FromResult(Interlocked.Increment(ref prepareCalls) == 1);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus waiting = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.ManagedStartupSignInRequired, waiting.State);
        Assert.IsTrue(waiting.RequiresManagedStartupSignIn);
        Assert.IsTrue(waiting.CanStartManagedStartupSignIn);
        Assert.AreEqual(0, host.ManagedStartupLoginCount);
        Assert.AreEqual(0, host.LocalSandboxBackends.Count);
        Assert.IsFalse(connection.Methods.Contains("initialize"));

        WorkerStatus connected = await worker.StartManagedStartupLoginAsync(CreateManagedStartupRequest(waiting), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, connected.State);
        Assert.AreEqual(1, host.ManagedStartupLoginCount);
        Assert.AreEqual(1, host.ManagedStartupPrepareCount,
            "The successful sign-in validates requirements for this connection only; it must not set a process-wide skip flag.");
        Assert.IsTrue(connection.Methods.Contains("initialize"));

        WorkerStatus reconnected = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, reconnected.State);
        Assert.AreEqual(2, host.ManagedStartupPrepareCount,
            "A later connection must run its own managed-startup preflight.");
    }

    [TestMethod]
    public async Task CancelManagedStartupSignInDoesNotInitializeTheAppServer()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection)
        {
            OnPrepareManagedStartup = (_, _, _, _) => Task.FromResult(true),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus waiting = await worker.ConnectAsync(Options(), CancellationToken.None);

        WorkerStatus canceled = await worker.CancelManagedStartupLoginAsync(CreateManagedStartupRequest(waiting), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, canceled.State);
        Assert.AreEqual(WorkerRecoveryFailureKind.Cancelled, canceled.RecoveryFailureKind);
        Assert.AreEqual(1, host.ManagedStartupCancelCount);
        Assert.IsFalse(connection.Methods.Contains("initialize"));
    }

    [TestMethod]
    public async Task CancelManagedStartupSignInCannotDegradeAReplacementConnection()
    {
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int prepareCalls = 0;
        var host = new FakeProcessHost(new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" })
                : JsonSerializer.SerializeToElement(new { }),
        })
        {
            OnPrepareManagedStartup = (_, _, _, _) => Task.FromResult(Interlocked.Increment(ref prepareCalls) == 1),
            OnManagedStartupCancel = async _ =>
            {
                cancelStarted.TrySetResult();
                await releaseCancel.Task;
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus waiting = await worker.ConnectAsync(Options(), CancellationToken.None);
        ManagedStartupRequest request = CreateManagedStartupRequest(waiting);

        Task<WorkerStatus> cancel = worker.CancelManagedStartupLoginAsync(request, CancellationToken.None);
        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        WorkerStatus replacement = await worker.ConnectAsync(Options(), CancellationToken.None);
        releaseCancel.TrySetResult();
        WorkerStatus canceled = await cancel.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(WorkerConnectionState.Ready, replacement.State);
        Assert.AreEqual(WorkerConnectionState.Ready, canceled.State,
            "A delayed result for the old owner must return the replacement status instead of publishing Degraded.");
        Assert.AreEqual(WorkerConnectionState.Ready, (await worker.GetStatusAsync(CancellationToken.None)).State);
        Assert.AreEqual(1, host.ManagedStartupCancelCount,
            "The cancel helper must be invoked exactly once for the pending startup operation.");
    }

    [TestMethod]
    public async Task ManagedStartupRejectsStaleOwnerTokensBeforeUsingHelper()
    {
        var host = new FakeProcessHost(new StubConnection())
        {
            OnPrepareManagedStartup = (_, _, _, _) => Task.FromResult(true),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus waiting = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(waiting.Target?.StatePartitionFingerprint),
            "The provisional local target must carry a partition fingerprint before the owner partition is finalized.");
        ManagedStartupRequest valid = CreateManagedStartupRequest(waiting);
        ManagedStartupRequest[] staleRequests =
        [
            new()
            {
                StatePartitionFingerprint = "stale-partition",
                OwnerGeneration = valid.OwnerGeneration,
                ConnectionGeneration = valid.ConnectionGeneration,
            },
            new()
            {
                StatePartitionFingerprint = valid.StatePartitionFingerprint,
                OwnerGeneration = valid.OwnerGeneration + 1,
                ConnectionGeneration = valid.ConnectionGeneration,
            },
            new()
            {
                StatePartitionFingerprint = valid.StatePartitionFingerprint,
                OwnerGeneration = valid.OwnerGeneration,
                ConnectionGeneration = valid.ConnectionGeneration + 1,
            },
            new()
            {
                StatePartitionFingerprint = string.Empty,
                OwnerGeneration = valid.OwnerGeneration,
                ConnectionGeneration = valid.ConnectionGeneration,
            },
        ];

        foreach (ManagedStartupRequest stale in staleRequests)
        {
            LocalRpcException startException = await Assert.ThrowsExactlyAsync<LocalRpcException>(
                () => worker.StartManagedStartupLoginAsync(stale, CancellationToken.None));
            LocalRpcException cancelException = await Assert.ThrowsExactlyAsync<LocalRpcException>(
                () => worker.CancelManagedStartupLoginAsync(stale, CancellationToken.None));

            Assert.AreEqual(WorkerErrorCodes.ConnectionOperationRejected, startException.ErrorCode);
            Assert.AreEqual(nameof(ConnectionOperationRejectionReason.StaleGeneration), startException.ErrorData);
            Assert.AreEqual(WorkerErrorCodes.ConnectionOperationRejected, cancelException.ErrorCode);
            Assert.AreEqual(nameof(ConnectionOperationRejectionReason.StaleGeneration), cancelException.ErrorData);
        }

        Assert.AreEqual(0, host.ManagedStartupLoginCount);
        Assert.AreEqual(0, host.ManagedStartupCancelCount);
        Assert.AreEqual(WorkerConnectionState.ManagedStartupSignInRequired, (await worker.GetStatusAsync(CancellationToken.None)).State);
    }

    [TestMethod]
    public async Task CallerCancellationLeavesManagedStartupOutOfSigningInState()
    {
        var loginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeProcessHost(new StubConnection())
        {
            OnPrepareManagedStartup = (_, _, _, _) => Task.FromResult(true),
            OnManagedStartupLogin = async cancellationToken =>
            {
                loginStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus waiting = await worker.ConnectAsync(Options(), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        Task<WorkerStatus> login = worker.StartManagedStartupLoginAsync(
            CreateManagedStartupRequest(waiting),
            cancellation.Token);
        await loginStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await login);
        WorkerStatus canceled = await worker.GetStatusAsync(CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, canceled.State);
        Assert.AreEqual(WorkerRecoveryFailureKind.Cancelled, canceled.RecoveryFailureKind);
        Assert.AreEqual(0, host.ManagedStartupCancelCount,
            "The canceled sign-in operation owns cleanup; a second unscoped host cancellation could affect a replacement helper.");
        Assert.IsFalse(canceled.IsManagedStartupSignInInProgress);
    }

    [TestMethod]
    public async Task StartTurn_PublishesBusyStatusCarryingTheTurnId()
    {
        // The interrupt button binds to IsTurnActive (Status.TurnId is not null). The worker must
        // publish a Busy status AFTER the turn id is known; otherwise the client only ever receives
        // Busy with TurnId = null and the interrupt button never appears while the turn runs.
        var connection = new StubConnection
        {
            Handler = method => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };

        // The worker owns disposal of the session, so it is not disposed separately here.
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        await using var client = new ClientChannel(worker);

        await worker.StartTurnAsync(Scoped(worker, new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }), CancellationToken.None);

        WorkerStatus published = await client.TurnIdSeen.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(WorkerConnectionState.Busy, published.State);
        Assert.AreEqual("turn-1", published.TurnId);
    }

    [TestMethod]
    public async Task StartThreadStatusPreservesProviderIdentityForStatusAndClones()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "thread/start" => JsonSerializer.SerializeToElement(new
                {
                    thread = new
                    {
                        id = "thread-azure",
                        modelProvider = new { id = "azure", name = "Azure OpenAI" },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);

        WorkerStatus status = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual("thread-azure", status.ThreadId);
        Assert.AreEqual("azure", status.ModelProviderId);
        Assert.AreEqual("Azure OpenAI", status.ModelProviderName);
        WorkerStatus clone = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual("azure", clone.ModelProviderId);
        Assert.AreEqual("Azure OpenAI", clone.ModelProviderName);
    }

    [TestMethod]
    [DataRow("codex-cli/0.168.0", "version 0.168.0")]
    [DataRow("codex-cli/0.168.0+build.7", "version 0.168.0+build.7")]
    [DataRow("codex-cli/0.168.9", "version 0.168.9")]
    [DataRow("codex-cli/0.166.0", "version 0.166.0")]
    [DataRow("unparseable", "an unknown version")]
    public async Task LocalConnectToAnUnsupportedServerStopsWithoutRetryAndReportsTheVersion(string userAgent, string detected)
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus status = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(WorkerRecoveryFailureKind.UnsupportedServerVersion, status.RecoveryFailureKind);
        StringAssert.Contains(status.Message, detected);
        StringAssert.Contains(status.Message, SupportedCodexVersions.Minimum);
        Assert.AreEqual(CodexFeatureTier.Unsupported, status.FeatureTier);
        Assert.IsNull(status.CodexVersion);
        Assert.IsTrue(host.Stops > 0, "The rejected local app-server is stopped.");
        CollectionAssert.DoesNotContain(connection.Methods, "account/read");
    }

    [TestMethod]
    [DataRow("0.170.0", CodexFeatureTier.Tier170, false)]
    [DataRow("0.170.1", CodexFeatureTier.Tier170, false)]
    [DataRow("0.171.0", CodexFeatureTier.Tier171, false)]
    [DataRow("0.171.1", CodexFeatureTier.Tier171, false)]
    [DataRow("0.172.0", CodexFeatureTier.Tier172, false)]
    [DataRow("0.173.0", CodexFeatureTier.Tier173, false)]
    [DataRow("0.174.0", CodexFeatureTier.Tier174, false)]
    [DataRow("0.175.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.176.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.180.0", CodexFeatureTier.Tier180, false)]
    public async Task LocalConnectPublishesTheFeatureTierWhenReady(string version, CodexFeatureTier expectedTier, bool newer)
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{version}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);

        WorkerStatus status = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, status.State);
        Assert.AreEqual(expectedTier, status.FeatureTier);
        Assert.AreEqual(newer, status.IsNewerThanVerifiedVersion);
    }

    [TestMethod]
    [DataRow("codex-cli/0.168.0", "version 0.168.0")]
    [DataRow("codex-cli/0.168.0+build.7", "version 0.168.0+build.7")]
    [DataRow("codex-cli/0.168.9", "version 0.168.9")]
    [DataRow("unparseable", "an unknown version")]
    public async Task RemoteConnectBelowMinimumOrWithUnknownVersionIsRejectedBeforeInitializedAndStopsTheConnection(string userAgent, string detected)
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(WorkerRecoveryFailureKind.UnsupportedServerVersion, status.RecoveryFailureKind);
        StringAssert.Contains(status.Message, detected);
        StringAssert.Contains(status.Message, SupportedCodexVersions.Minimum);
        Assert.AreEqual(CodexFeatureTier.Unsupported, status.FeatureTier);
        Assert.IsNull(status.CodexVersion);
        Assert.IsTrue(host.Stops > 0);
        Assert.AreEqual(0, host.ManagedStartupPrepareCount, "Remote endpoints own their startup and must not launch the local helper.");
        CollectionAssert.AreEqual(new[] { "initialize" }, connection.Methods.ToArray());
    }

    [TestMethod]
    public async Task LocalConnectCancellation_StaysCancellationAndStopsThePartialProcess()
    {
        // A recovery attempt deadline cancels the connect. It must surface as cancellation, not a
        // terminal Degraded status, so the coordinator can retry it as an unresponsive peer.
        using var cancellation = new CancellationTokenSource();
        var host = new FakeProcessHost(new StubConnection())
        {
            OnStartLocal = token =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => worker.ConnectAsync(Options(), cancellation.Token));

        WorkerStatus status = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(1, host.Stops);
        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(WorkerRecoveryFailureKind.Cancelled, status.RecoveryFailureKind);
    }

    [TestMethod]
    public async Task ListModels_DelegatesToSession()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { model = "gpt-5-codex", isDefault = true } },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };

        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        ListModelsResult result = await worker.ListModelsAsync(Scoped(worker, new ListModelsRequest()), CancellationToken.None);

        Assert.AreEqual(1, result.Models.Count);
        Assert.AreEqual("gpt-5-codex", result.Models[0].Id);
        Assert.AreEqual("gpt-5-codex", result.DefaultModel);
    }

    [TestMethod]
    public async Task SetDefaultModelProvider_ReportsExplicitRemoteWriteRejectionWithoutRetrying()
    {
        const string secret = "secret-provider-response";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.170.0" }),
                "modelProvider/list" => JsonSerializer.SerializeToElement(new
                {
                    defaultProviderId = "openai",
                    canChangeDefault = true,
                    data = new[]
                    {
                        new { id = "openai", name = "OpenAI", settings = new { type = "openai" } },
                        new { id = "azure", name = "Azure", settings = new { type = "custom" } },
                    },
                }),
                "config/value/write" => throw new JsonRpcRemoteException(-32000, $"Bearer {secret}"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        using IDisposable registeredSecret = redactor.RegisterSecret(secret);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.SetDefaultModelProviderAsync(
                Scoped(worker, new SetDefaultModelProviderRequest { ProviderId = "azure" }),
                CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationRejected, exception.ErrorCode);
        Assert.AreEqual("The app-server rejected the default model provider change.", exception.Message);
        Assert.IsFalse(exception.Message.Contains(secret, StringComparison.Ordinal));
        Assert.AreEqual(1, connection.Methods.Count(method => method == "config/value/write"));
        Assert.AreEqual(1, connection.Methods.Count(method => method == "modelProvider/list"));
    }

    [TestMethod]
    public async Task SetDefaultModelProvider_PreflightRejectionDoesNotDispatchMutation()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => JsonSerializer.SerializeToElement(new
                {
                    defaultProviderId = "openai",
                    canChangeDefault = false,
                    data = new[] { new { id = "openai", name = "OpenAI", settings = new { type = "openai" } } },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.SetDefaultModelProviderAsync(
                Scoped(worker, new SetDefaultModelProviderRequest { ProviderId = "openai" }),
                CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, exception.ErrorCode);
        Assert.IsFalse(connection.Methods.Contains("config/value/write", StringComparer.Ordinal));
        Assert.IsFalse(connection.Methods.Contains("modelProvider/default/set", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task ListModelProviders_ProjectsUnknownRemoteErrorsAsRedactedAndEndpointFree()
    {
        const string secret = "secret-provider-catalog-response";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    $"Provider discovery failed: Bearer {secret}\nendpoint_HTTPS://user:credential@example.invalid/v1?api_key={secret}\nwebsocket=wss://user:credential@socket.example.invalid/v2\nunix=unix:///var/run/codex.sock\nrelative=//gateway.example.invalid/v1\nhost=api.example.invalid/v1\nhostOnly=alt.corp.example.com\nterminalDot=alt.corp.example.com.\nupper=API.EXAMPLE.COM\ntwoLabel=example.com\nlocalName=myhost.local:4312\nlocal=localhost:4312\nipv4=203.0.113.7\nipv4Terminal=203.0.113.7.\nipv6=[::1]:4312\nipv6Bare=[2001:db8::1]\nipv6Unbracketed=2001:db8::1",
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        using IDisposable registeredSecret = redactor.RegisterSecret(secret);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, exception.ErrorCode);
        Assert.AreEqual("Provider discovery failed: Bearer [REDACTED]\nendpoint_[endpoint redacted]\nwebsocket=[endpoint redacted]\nunix=[endpoint redacted]\nrelative=[endpoint redacted]\nhost=[endpoint redacted]\nhostOnly=[endpoint redacted]\nterminalDot=[endpoint redacted].\nupper=[endpoint redacted]\ntwoLabel=[endpoint redacted]\nlocalName=[endpoint redacted]\nlocal=[endpoint redacted]\nipv4=[endpoint redacted]\nipv4Terminal=[endpoint redacted].\nipv6=[endpoint redacted]\nipv6Bare=[endpoint redacted]\nipv6Unbracketed=[endpoint redacted]", exception.Message);
        Assert.IsFalse(exception.Message.Contains(secret, StringComparison.Ordinal));
        Assert.IsFalse(exception.Message.Contains("example.invalid", StringComparison.Ordinal));
        Assert.IsNull(exception.ErrorData);
    }

    [TestMethod]
    [DataRow("g::1", "g[endpoint redacted]")]
    [DataRow("zab::1", "z[endpoint redacted]")]
    [DataRow("a//host", "a[endpoint redacted]")]
    [DataRow("[::1]localhost:4312,::1;//host", "[endpoint redacted][endpoint redacted],[endpoint redacted];[endpoint redacted]")]
    public async Task ListModelProviders_RedactsAdjacentAddressCandidates(string message, string expected)
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(-32000, message),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(expected, exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_RejectsOversizedRemoteErrorWithoutExposingDetails()
    {
        string message = "https://private.example.invalid/token " + new string('x', 16 * 1024);
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(-32000, message),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, exception.ErrorCode);
        Assert.AreEqual("The app-server returned an error whose details could not be safely processed.", exception.Message);
        Assert.IsNull(exception.ErrorData);
    }

    [TestMethod]
    public async Task ListModelProviders_PreservesNamespacesAndFileDiagnosticsWhileRedactingBareHost()
    {
        const string message = "file=Foo.Bar.Baz.cs:12,Program.cs:12,index.js:10,app.go:42,script.pl:12 array=args[0] [face] request.name,config.info,opts.local,Foo.Internal,Foo.Test,script.pl Version=1.0.0.0 ProductVersion=2.1.0.0 requires version 3.2.1.0 assembly 1.0.0.0 Culture=neutral,PublicKeyToken=abc,Version=4.3.2.1 ASP.NET,VB.Net,System.Net,Foo.Com,x.es,x.co,x.ar,Microsoft.Extensions.AI,Microsoft.Windows.SDK.NET,Foo.Bar.IO endpoint=API.EXAMPLE.COM.";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(
            "file=Foo.Bar.Baz.cs:12,Program.cs:12,index.js:10,app.go:42,script.pl:12 array=args[0] [face] request.name,config.info,opts.local,Foo.Internal,Foo.Test,script.pl Version=1.0.0.0 ProductVersion=2.1.0.0 requires version 3.2.1.0 assembly 1.0.0.0 Culture=neutral,PublicKeyToken=[REDACTED],Version=4.3.2.1 ASP.NET,VB.Net,System.Net,Foo.Com,x.es,x.co,x.ar,Microsoft.Extensions.AI,Microsoft.Windows.SDK.NET,Foo.Bar.IO endpoint=[endpoint redacted].",
            exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_PreservesRelativePathsAndFourPartVersions()
    {
        const string message = "sourcePath=Codex.VisualStudio.Worker/WorkerRpcService.cs relative=../Foo.Bar/baz.cs program=Program.cs:12 Version=1.0.0.0 ProductVersion=2.1.0.0 requires version 3.2.1.0 assembly 4.3.2.1 typeVersion=Microsoft.Foo 6.7.8.9 literalVersion=version 10.0.0.5 build=build 1.2.3.4 domainPath=example.com/v1 privatePath=api.foo.ai/v1 Culture=neutral,PublicKeyToken=abc,Version=5.6.7.8";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(
            "sourcePath=Codex.VisualStudio.Worker/WorkerRpcService.cs relative=../Foo.Bar/baz.cs program=Program.cs:12 Version=1.0.0.0 ProductVersion=2.1.0.0 requires version 3.2.1.0 assembly 4.3.2.1 typeVersion=Microsoft.Foo 6.7.8.9 literalVersion=version 10.0.0.5 build=build 1.2.3.4 domainPath=[endpoint redacted] privatePath=[endpoint redacted] Culture=neutral,PublicKeyToken=[REDACTED],Version=5.6.7.8",
            exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_RedactsBareTwoLabelHostsAndPreservesProperties()
    {
        const string message = "bare=contoso.com private=mycorp.io uppercase=API.EXAMPLE.COM namespace=Foo.Com property=request.name local=opts.local file=script.pl";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(
            "bare=[endpoint redacted] private=[endpoint redacted] uppercase=[endpoint redacted] namespace=Foo.Com property=request.name local=opts.local file=script.pl",
            exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_RedactsPrivateIpsAfterWeakVersionHints()
    {
        const string message = "build 10.0.0.5 System.Net 10.0.0.5 explicit Version=10.0.0.5 build 1.2.3.4";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(
            "build [endpoint redacted] System.Net [endpoint redacted] explicit Version=10.0.0.5 build 1.2.3.4",
            exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_RedactsEndpointPathsAndPreservesRelativePathsAndFileLines()
    {
        const string message = "ip=10.0.0.5/openapi.json local=localhost:8080/swagger.json domain=example.com/index.php private=api.foo.ai/v1/models.json pl=example.pl:8443 cc=api.example.cc:443 md=host.md:8080 source=script.pl:12 go=app.go:42 js=index.js:10 cs=Program.cs:12 highJs=index.js:1500 highPy=test_x.py:1500 lowPy=foo.bar.py:12 src=src/Codex.VisualStudio.Worker/Services bin=bin/Debug/net10.0/Foo bare=api.mycorp.io corp=db.corp.internal cluster=svc.cluster.local net=api.example.net refused=/10.0.0.5:8080";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual(
            "ip=[endpoint redacted] local=[endpoint redacted] domain=[endpoint redacted] private=[endpoint redacted] pl=[endpoint redacted] cc=[endpoint redacted] md=[endpoint redacted] source=script.pl:12 go=app.go:42 js=index.js:10 cs=Program.cs:12 highJs=index.js:1500 highPy=test_x.py:1500 lowPy=foo.bar.py:12 src=src/Codex.VisualStudio.Worker/Services bin=bin/Debug/net10.0/Foo bare=[endpoint redacted] corp=[endpoint redacted] cluster=[endpoint redacted] net=[endpoint redacted] refused=/[endpoint redacted]",
            exception.Message);
    }

    [TestMethod]
    public async Task ListModelProviders_RedactsUncEndpointWithoutTruncation()
    {
        const string message = "Provider endpoint unavailable: \\\\server.corp.example.com\\\\share";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(
                    -32000,
                    message,
                    JsonSerializer.SerializeToElement(new { type = "unknownProviderFailure" })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.ListModelProvidersAsync(
                Scoped(worker, new ListModelProvidersRequest()),
                CancellationToken.None));

        Assert.AreEqual("Provider endpoint unavailable: \\\\[endpoint redacted]", exception.Message);
    }

    [TestMethod]
    public async Task SetDefaultModelProvider_PreflightRemoteFailureIsGenericAndDoesNotWrite()
    {
        const string secret = "secret-preflight-response";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.174.0" }),
                "modelProvider/list" => throw new JsonRpcRemoteException(-32000, $"Bearer {secret}"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        using IDisposable registeredSecret = redactor.RegisterSecret(secret);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException exception = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.SetDefaultModelProviderAsync(
                Scoped(worker, new SetDefaultModelProviderRequest { ProviderId = "azure" }),
                CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, exception.ErrorCode);
        Assert.AreEqual("The default model provider could not be changed because preflight validation failed.", exception.Message);
        Assert.IsFalse(exception.Message.Contains(secret, StringComparison.Ordinal));
        Assert.IsFalse(connection.Methods.Any(method => method is "config/value/write" or "modelProvider/default/set"));
    }

    [TestMethod]
    public async Task HistoryPagesAreOwnerStampedAndResumeRequiresExplicitConfirmation()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "thread/list" => JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = (string?)null }),
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        ThreadPage page = await worker.ListThreadsAsync(Scoped(worker, new ListThreadsRequest()), CancellationToken.None);
        WorkerStatus status = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(status.Target!.OwnerGeneration, page.OwnerGeneration);
        Assert.AreEqual(status.Target.Generation, page.ConnectionGeneration);
        Assert.AreEqual(status.Target.StatePartitionFingerprint, page.StatePartitionFingerprint);

        ThreadMemoryResult memory = await worker.GetThreadMemoryAsync(
            Scoped(worker, new GetThreadMemoryRequest { ThreadId = "thread-1" }),
            CancellationToken.None);
        Assert.AreEqual(status.Target.OwnerGeneration, memory.OwnerGeneration);
        Assert.AreEqual(status.Target.Generation, memory.ConnectionGeneration);
        Assert.AreEqual(status.Target.StatePartitionFingerprint, memory.StatePartitionFingerprint);

        int resumeCallsBefore = connection.Methods.Count(method => method == "thread/resume");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.ResumeThreadAsync(
            Scoped(worker, new ResumeThreadRequest { ThreadId = "thread-1" }),
            CancellationToken.None));
        Assert.AreEqual(resumeCallsBefore, connection.Methods.Count(method => method == "thread/resume"));

        await worker.ResumeThreadAsync(
            Scoped(worker, new ResumeThreadRequest { ThreadId = "thread-1", UserConfirmed = true }),
            CancellationToken.None);
        Assert.AreEqual(resumeCallsBefore + 1, connection.Methods.Count(method => method == "thread/resume"));
    }

    [TestMethod]
    public async Task ThreadHistoryNotificationAfterFailedStartUsesWorkerConnectionGeneration()
    {
        int starts = 0;
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection)
        {
            OnStartLocal = _ => Interlocked.Increment(ref starts) == 1
                ? Task.FromException(new IOException("local process failed before session initialization"))
                : Task.CompletedTask,
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        await using var client = new ClientChannel(worker);

        WorkerStatus failed = await worker.ConnectAsync(Options(), CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Degraded, failed.State);

        WorkerStatus ready = await worker.ConnectAsync(Options(), CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, ready.State);
        Assert.IsTrue(ready.Target!.Generation > session.ConnectionGeneration);

        await connection.EmitNotificationAsync("thread/archived", new { threadId = "thread-after-retry" });
        WorkerNotification<ThreadHistoryChangedEvent> notification = await client.ThreadHistoryChangedSeen
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual("thread-after-retry", notification.Value.ThreadId);
        Assert.AreEqual(ready.Target.OwnerGeneration, notification.OwnerGeneration);
        Assert.AreEqual(ready.Target.StatePartitionFingerprint, notification.StatePartitionFingerprint);
        Assert.AreEqual(ready.Target.Generation, notification.ConnectionGeneration);
    }

    [TestMethod]
    public async Task OwnerScopedMutationCapturesSessionContextBeforeReconnectCanChangeTarget()
    {
        var reconnectReachedProcessStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var host = new FakeProcessHost(new StubConnection())
        {
            OnStartLocal = _ =>
            {
                if (Interlocked.Increment(ref starts) == 2)
                {
                    reconnectReachedProcessStart.TrySetResult();
                }

                return Task.CompletedTask;
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus original = await worker.ConnectAsync(Options(), CancellationToken.None);

        var operationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseOperation = new ManualResetEventSlim();
        WorkerStatus? statusAtSessionCapture = null;
        ThreadMutationRequest request = Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-owner-bound" });
        Task<ThreadMutationResult> mutationTask = Task.Run(() => worker.ExecuteOwnerScopedMutationAsync(
            request,
            () =>
            {
                operationEntered.TrySetResult();
                if (!releaseOperation.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("The test did not release the mutation operation.");
                }

                statusAtSessionCapture = worker.GetStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
                return Task.FromResult(new ThreadMutationResult());
            },
            CancellationToken.None));
        await operationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<WorkerStatus> reconnectTask = worker.ConnectAsync(Options(), CancellationToken.None);
        Assert.IsFalse(
            reconnectReachedProcessStart.Task.IsCompleted,
            "A reconnect must wait until the session operation has synchronously captured its connection context.");

        releaseOperation.Set();
        ThreadMutationResult result = await mutationTask.WaitAsync(TimeSpan.FromSeconds(5));
        WorkerStatus reconnected = await reconnectTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(original.Target!.Generation, statusAtSessionCapture!.Target!.Generation);
        Assert.AreEqual(original.Target.OwnerGeneration, result.OwnerGeneration);
        Assert.AreEqual(original.Target.Generation, result.ConnectionGeneration);
        Assert.AreNotEqual(reconnected.Target!.Generation, result.ConnectionGeneration);
    }

    [TestMethod]
    public async Task OwnerScopedMutationKeepsValidatedConnectionWhenReconnectOverlapsItsResponse()
    {
        var archiveDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishArchive = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldConnection = new StubConnection
        {
            AsyncHandler = async (method, _, _) =>
            {
                if (method == "thread/archive")
                {
                    archiveDispatched.TrySetResult();
                    return await finishArchive.Task;
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        var newConnection = new StubConnection();
        int starts = 0;
        var host = new FakeProcessHost(oldConnection);
        host.OnStartLocal = _ =>
        {
            if (Interlocked.Increment(ref starts) == 2)
            {
                host.ConnectionForTest = newConnection;
            }

            return Task.CompletedTask;
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus original = await worker.ConnectAsync(Options(), CancellationToken.None);

        Task<ThreadMutationResult> mutationTask = worker.ArchiveThreadAsync(
            Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-owner-bound" }),
            CancellationToken.None);
        await archiveDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));

        WorkerStatus reconnected = await worker.ConnectAsync(Options(), CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, reconnected.State);
        finishArchive.TrySetResult(JsonSerializer.SerializeToElement(new { }));
        ThreadMutationResult result = await mutationTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(result.OutcomeUnknown, "A result retired with the original connection cannot be reported as success.");
        Assert.AreEqual(original.Target!.OwnerGeneration, result.OwnerGeneration);
        Assert.AreEqual(original.Target.Generation, result.ConnectionGeneration);
        Assert.AreNotEqual(reconnected.Target!.Generation, result.ConnectionGeneration);
        Assert.IsTrue(oldConnection.Methods.Contains("thread/archive"));
        Assert.IsFalse(newConnection.Methods.Contains("thread/archive"), "The mutation must never be retargeted to the new connection.");
    }

    [TestMethod]
    public async Task ThreadMutation_MapsActualDeleteAndRevertPreDispatchRejectionsAndPreservesOwnerError()
    {
        var connection = new StubConnection();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException deleteRejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.DeleteThreadAsync(
            Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-delete-pre-dispatch" }),
            CancellationToken.None));
        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, deleteRejected.ErrorCode);
        Assert.IsFalse(connection.Methods.Contains("thread/delete", StringComparer.Ordinal));

        LocalRpcException revertRejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.RevertThreadAsync(
            Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-revert-pre-dispatch", UserConfirmed = true }),
            CancellationToken.None));
        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, revertRejected.ErrorCode);
        Assert.IsFalse(connection.Methods.Contains("thread/revert", StringComparer.Ordinal));

        LocalRpcException archiveRejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ArchiveThreadAsync(
            Scoped(worker, new ThreadMutationRequest { ThreadId = "   " }),
            CancellationToken.None));
        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, archiveRejected.ErrorCode);
        Assert.IsFalse(connection.Methods.Contains("thread/archive", StringComparer.Ordinal));
        ThreadMutationRequest staleOwner = Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-stale-owner" });
        staleOwner.OwnerGeneration++;
        LocalRpcException ownerRejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ArchiveThreadAsync(
            staleOwner,
            CancellationToken.None));
        Assert.AreEqual(WorkerErrorCodes.ConnectionOperationRejected, ownerRejected.ErrorCode);
        Assert.IsFalse(connection.Methods.Contains("thread/archive", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task ThreadMutation_MapsOnlyDedicatedPreDispatchFailureAndRedactsItsMessage()
    {
        const string secretValue = "thread-mutation-secret-value";
        var redactor = new SecretRedactor();
        using IDisposable secretLease = redactor.RegisterSecret(secretValue);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(new StubConnection()), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        ThreadMutationRequest request = Scoped(worker, new ThreadMutationRequest { ThreadId = "thread-redaction" });

        LocalRpcException rejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ExecuteOwnerScopedMutationAsync(
            request,
            () => Task.FromException<ThreadMutationResult>(new ThreadMutationPreDispatchRejectedException($"Policy rejected {secretValue}.", new InvalidOperationException("policy"))),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, rejected.ErrorCode);
        Assert.IsFalse(rejected.Message.Contains(secretValue, StringComparison.Ordinal));
        Assert.IsTrue(rejected.Message.Contains("[REDACTED]", StringComparison.Ordinal));

        ObjectDisposedException disposed = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => worker.ExecuteOwnerScopedMutationAsync(
            request,
            () => Task.FromException<ThreadMutationResult>(new ObjectDisposedException("thread mutation")),
            CancellationToken.None));
        Assert.AreEqual("thread mutation", disposed.ObjectName);

        InvalidOperationException unexpected = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.ExecuteOwnerScopedMutationAsync(
            request,
            () => Task.FromException<ThreadMutationResult>(new InvalidOperationException("unexpected mutation failure")),
            CancellationToken.None));
        Assert.AreEqual("unexpected mutation failure", unexpected.Message);
    }

    [TestMethod]
    public async Task StartTurn_RejectsStaleSkillWithTypedCodeBeforeSendingTurnStart()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException rejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.StartTurnAsync(
            Scoped(worker, new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "run selected skill",
                Skill = new SkillInvocationInfo
                {
                    Name = "stale-skill",
                    Scope = "repo",
                    Path = "/repo/.codex/skills/stale-skill/SKILL.md",
                },
            }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.SkillRejected, rejected.ErrorCode);
        Assert.IsTrue(connection.Methods.Contains("skills/list"));
        Assert.IsFalse(connection.Methods.Contains("turn/start"));
    }

    [TestMethod]
    public async Task StartTurn_ReclassifiesUpstreamErrorCodesThatOverlapLocalPreDispatchCodes()
    {
        var connection = new StubConnection
        {
            AsyncHandler = (method, _, _) => method == "turn/start"
                ? Task.FromException<JsonElement>(new RemoteInvocationException(
                    "remote attachment error",
                    WorkerErrorCodes.AttachmentRejected,
                    "RemoteError"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException error = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.StartTurnAsync(
            Scoped(worker, new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, error.ErrorCode);
        Assert.IsTrue(connection.Methods.Contains("turn/start"));
    }

    [TestMethod]
    public async Task StartTurn_MapsSkillPreflightRpcFailureToPreDispatchRejection()
    {
        var connection = new StubConnection
        {
            AsyncHandler = (method, _, _) => method == "skills/list"
                ? Task.FromException<JsonElement>(new RemoteInvocationException("skill catalog unavailable", -32000, "RemoteError"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException error = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.StartTurnAsync(
            Scoped(worker, new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "hello",
                Skill = new SkillInvocationInfo { Name = "skill", Scope = "repo", Path = "/repo/SKILL.md" },
            }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.PreDispatchRejected, error.ErrorCode);
        Assert.IsTrue(connection.Methods.Contains("skills/list"));
        Assert.IsFalse(connection.Methods.Contains("turn/start"));
    }

    [TestMethod]
    public async Task StartTurn_MapsCancellationInsideDispatchedRequestToUnknownOutcome()
    {
        var connection = new StubConnection
        {
            AsyncHandler = (method, _, _) => method == "turn/start"
                ? Task.FromException<JsonElement>(new OperationCanceledException("response wait cancelled"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException error = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.StartTurnAsync(
            Scoped(worker, new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, error.ErrorCode);
        Assert.IsTrue(connection.Methods.Contains("turn/start"));
    }

    [TestMethod]
    public async Task ReadRequests_FromAnotherOwner_AreRejectedBeforeReachingTheAppServer()
    {
        var connection = new StubConnection();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        int methodsBefore = connection.Methods.Count;

        ListModelsRequest stale = Scoped(worker, new ListModelsRequest());
        stale.OwnerGeneration++;

        LocalRpcException rejected = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            async () => await worker.ListModelsAsync(stale, CancellationToken.None));

        Assert.AreEqual(methodsBefore, connection.Methods.Count);
        Assert.IsNotNull(rejected);
    }

    [TestMethod]
    public async Task SavedAttachmentMutation_RejectsOldConnectionGenerationForSameOwner()
    {
        var connection = new StubConnection();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        WorkerStatus current = await worker.ConnectAsync(Options(), CancellationToken.None);

        var stale = new SavedAttachmentAddRequest
        {
            ThreadId = "thread-1",
            LocalPath = Path.Combine(Path.GetTempPath(), "not-read-before-owner-validation.txt"),
            MimeType = "text/plain",
            DisplayName = "notes.txt",
            StatePartitionFingerprint = current.Target!.StatePartitionFingerprint,
            OwnerGeneration = current.Target.OwnerGeneration,
            ConnectionGeneration = current.Target.Generation - 1,
        };
        int callsBefore = connection.Methods.Count;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await session.AddSavedAttachmentAsync(stale, CancellationToken.None));

        Assert.AreEqual(callsBefore, connection.Methods.Count);
        Assert.IsFalse(connection.Methods.Contains("thread/attachment/add", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task ShellMalformedAcknowledgementKeepsPendingLockAndDoesNotReplay()
    {
        string cwd = Options().WorkingDirectory;
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                "thread/read" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", cwd } }),
                "thread/shellCommand" => JsonSerializer.SerializeToElement(new { unexpected = "not an empty acknowledgement" }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);
        await connection.EmitNotificationAsync("thread/status/changed", new { threadId = "thread-1", status = new { type = "idle" } });

        ShellCommandPrepareResult firstPrepared = await worker.PrepareShellCommandAsync(
            Scoped(worker, new ShellCommandPrepareRequest { ThreadId = "thread-1", Command = "echo one" }),
            CancellationToken.None);
        Assert.IsTrue(firstPrepared.IsEligible, firstPrepared.RejectionReason);
        ShellCommandExecuteResult first = await worker.ExecuteShellCommandAsync(
            Scoped(worker, new ShellCommandExecuteRequest { Confirmation = firstPrepared.Confirmation!, UserConfirmed = true }),
            CancellationToken.None);
        Assert.AreEqual(ShellCommandOutcome.OutcomeUnknown, first.Outcome);

        ShellCommandPrepareResult secondPrepared = await worker.PrepareShellCommandAsync(
            Scoped(worker, new ShellCommandPrepareRequest { ThreadId = "thread-1", Command = "echo two" }),
            CancellationToken.None);
        Assert.IsTrue(secondPrepared.IsEligible, secondPrepared.RejectionReason);
        ShellCommandExecuteResult second = await worker.ExecuteShellCommandAsync(
            Scoped(worker, new ShellCommandExecuteRequest { Confirmation = secondPrepared.Confirmation!, UserConfirmed = true }),
            CancellationToken.None);

        Assert.AreEqual(ShellCommandOutcome.NotSent, second.Outcome);
        Assert.AreEqual(1, connection.Methods.Count(method => method == "thread/shellCommand"));
    }

    [TestMethod]
    public async Task WindowsSandboxStartedFalseIsDefinitiveAndCannotBeRetriedInGeneration()
    {
        int setupCalls = 0;
        var connection = new StubConnection
        {
            Handler = method =>
            {
                if (method == "initialize")
                {
                    return JsonSerializer.SerializeToElement(new { platformOs = "windows", platformFamily = "windows" });
                }

                if (method == "windowsSandbox/setupStart")
                {
                    setupCalls++;
                    return JsonSerializer.SerializeToElement(new { started = false });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        WindowsSandboxSetupStartRequest request = Scoped(worker, new WindowsSandboxSetupStartRequest
        {
            Mode = WindowsSandboxSetupMode.Unelevated,
            Cwd = Options().WorkingDirectory,
        });

        WindowsSandboxSetupStartResult first = await worker.StartWindowsSandboxSetupAsync(request, CancellationToken.None);
        WindowsSandboxSetupStartResult second = await worker.StartWindowsSandboxSetupAsync(
            Scoped(worker, new WindowsSandboxSetupStartRequest { Mode = WindowsSandboxSetupMode.Unelevated, Cwd = Options().WorkingDirectory }),
            CancellationToken.None);

        Assert.AreEqual(WindowsSandboxSetupState.Failed, first.State);
        Assert.AreEqual(false, first.Started);
        Assert.AreEqual(WindowsSandboxSetupState.Failed, second.State);
        Assert.AreEqual(1, setupCalls);
    }

    [TestMethod]
    public async Task SavedAttachmentRemoveRejectsInvalidIdentityButAllowsKnownAbsentRecord()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } })
                : method == "thread/attachment/list"
                    ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                    : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);
        int listCallsBefore = connection.Methods.Count(method => method == "thread/attachment/list");
        SavedAttachmentRemoveRequest malformed = Scoped(worker, new SavedAttachmentRemoveRequest
        {
            ThreadId = "thread-1",
            AttachmentType = SavedAttachmentPayloadRegistry.FileAttachmentType,
            IdentityKey = "not-a-valid-key",
            UserConfirmed = true,
        });

        SavedAttachmentMutationResult rejected = await worker.RemoveSavedAttachmentAsync(malformed, CancellationToken.None);
        SavedAttachmentMutationResult absent = await worker.RemoveSavedAttachmentAsync(
            Scoped(worker, new SavedAttachmentRemoveRequest
            {
                ThreadId = "thread-1",
                AttachmentType = SavedAttachmentPayloadRegistry.FileAttachmentType,
                IdentityKey = SavedAttachmentPayloadRegistry.CreateIdentityKey(ServerPath.Create("/workspace/missing.txt"), serverIsWindows: false),
                UserConfirmed = true,
            }),
            CancellationToken.None);

        Assert.AreEqual(AttachmentMutationOutcome.Rejected, rejected.Outcome);
        Assert.AreEqual(AttachmentMutationOutcome.AlreadyAbsent, absent.Outcome);
        Assert.AreEqual(listCallsBefore + 1, connection.Methods.Count(method => method == "thread/attachment/list"));
        Assert.IsFalse(connection.Methods.Contains("thread/attachment/remove", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task PendingTurnStart_DoesNotBlockOtherOwnerScopedRequests()
    {
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new StubConnection
        {
            AsyncHandler = async (method, timeout, cancellationToken) =>
            {
                if (method == "turn/start")
                {
                    turnSeen.TrySetResult();
                    await releaseTurn.Task;
                    return JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        Task<string> turn = worker.StartTurnAsync(
            Scoped(worker, new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }),
            CancellationToken.None);
        await turnSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // An approval answer is delivered through a separate owner-scoped call while the turn is
        // still waiting on the app-server; it must not queue behind the turn.
        Task resolve = worker.ResolveApprovalAsync(
            Scoped(worker, new ResolveApprovalRequest { RequestId = "unknown", Decision = ApprovalDecision.Decline }),
            CancellationToken.None);
        await resolve.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(turn.IsCompleted);

        releaseTurn.SetResult();
        Assert.AreEqual("turn-1", await turn.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task ListSkills_DelegatesToSession()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                new { name = "review-diff", description = "d", enabled = true, path = "/repo/.codex/skills/review-diff/SKILL.md", scope = "repo" },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };

        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        ListSkillsResult result = await worker.ListSkillsAsync(Scoped(worker, new ListSkillsRequest()), CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(1, result.Skills.Count);
        Assert.AreEqual("review-diff", result.Skills[0].Name);
    }

    [TestMethod]
    public async Task Connect_RejectsPreviousContractVersion()
    {
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var processHost = new FakeProcessHost();
        await using var worker = new WorkerRpcService(new SecretRedactor(), processHost, session);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => worker.ConnectAsync(new WorkerOptions { ContractVersion = ContractVersions.Current - 1 }, CancellationToken.None));

        Assert.AreEqual(0, processHost.RemoteStarts, "The contract version gate runs before starting a legacy worker.");
        Assert.AreEqual(0, processHost.LocalSandboxBackends.Count, "A legacy worker must not start with an incompatible contract.");
    }
    [TestMethod]
    public async Task ThreadClosedChangesStatusOnlyForTheActiveThread()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "thread-1", turn = new { id = "turn-1" } });
        WorkerStatus busy = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Busy, busy.State);

        await connection.EmitNotificationAsync("thread/closed", new { threadId = "thread-other" });

        WorkerStatus unrelated = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Busy, unrelated.State);
        Assert.AreEqual("thread-1", unrelated.ThreadId);
        Assert.AreEqual(busy.TurnId, unrelated.TurnId);

        await connection.EmitNotificationAsync("thread/closed", new { threadId = "thread-1" });

        WorkerStatus closed = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, closed.State);
        Assert.IsNull(closed.ThreadId);
        Assert.IsNull(closed.TurnId);
    }

    [TestMethod]
    public async Task ResumeThreadProjectsKnownProviderErrorAsBoundedStructuredData()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/resume" => throw new JsonRpcRemoteException(
                    -32000,
                    "provider rejected the saved model",
                    JsonSerializer.SerializeToElement(new
                    {
                        type = "modelProviderMismatch",
                        modelProvider = "must-not-cross-the-worker",
                        currentModelProvider = "openai",
                    })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var secret = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), secret);
        await using var worker = new WorkerRpcService(secret, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException failure = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ResumeThreadAsync(
            Scoped(worker, new ResumeThreadRequest { ThreadId = "thread-1", UserConfirmed = true }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, failure.ErrorCode);
        // A string crosses the Newtonsoft-based JsonRpc formatter intact; a JsonElement does not.
        Assert.AreEqual(ProviderErrorCodes.ModelProviderMismatch, failure.ErrorData);
    }

    [TestMethod]
    public async Task ResumeThreadSanitizesAndBoundsUnknownProviderErrorsAsOrdinaryFailures()
    {
        const string secret = "sk-proj-test-secret-value";
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/resume" => throw new JsonRpcRemoteException(
                    -32000,
                    "Unknown provider failure " + secret + " " + new string('x', 1000),
                    JsonSerializer.SerializeToElement(new { type = "providerSomethingNew", modelProvider = ProviderErrorCodes.ModelProviderMismatch, token = secret })),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var redactor = new SecretRedactor();
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await using var worker = new WorkerRpcService(redactor, new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException failure = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ResumeThreadAsync(
            Scoped(worker, new ResumeThreadRequest { ThreadId = "thread-1", UserConfirmed = true }),
            CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.UpstreamOperationFailed, failure.ErrorCode);
        Assert.IsTrue(failure.Message.Length <= 512);
        Assert.IsFalse(failure.Message.Contains(secret, StringComparison.Ordinal));
        Assert.IsNull(failure.ErrorData);
    }

    [TestMethod]
    public async Task CompactionCompletionRestoresReadyWhenNoTurnIsActive()
    {
        // thread/compact/start marks the worker Busy, but the app-server may report completion
        // only through the thread/compacted notification instead of turn/completed. The worker
        // must return to Ready so queued slash commands are not blocked forever.
        var connection = new StubConnection
        {
            Handler = method => method == "account/read"
                ? JsonSerializer.SerializeToElement(new { account = (object?)null })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(
            new SecretRedactor(),
            new FakeProcessHost(connection),
            session);

        await worker.ConnectAsync(Options(), CancellationToken.None);
        CompactThreadResult result = await worker.CompactThreadAsync(
            Scoped(worker, new CompactThreadRequest { ThreadId = "thread-1" }),
            CancellationToken.None);
        WorkerStatus during = await worker.GetStatusAsync(CancellationToken.None);

        await connection.EmitNotificationAsync(
            "thread/compacted",
            new { threadId = "thread-1", turnId = "turn-9" });
        WorkerStatus after = await worker.GetStatusAsync(CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(WorkerConnectionState.Busy, during.State);
        Assert.AreEqual(WorkerConnectionState.Ready, after.State);
    }

    [TestMethod]
    public async Task ConnectionStatusPropagatesVersionAndClearsItAfterInitializationFailure()
    {
        bool failInitialization = false;
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" when failInitialization => throw new InvalidOperationException("initialization failed"),
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/3.4.5" }),
                "account/read" => JsonSerializer.SerializeToElement(new { account = (object?)null }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(
            new SecretRedactor(),
            new FakeProcessHost(connection),
            session);

        WorkerStatus ready = await worker.ConnectAsync(Options(), CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, ready.State);
        Assert.AreEqual("3.4.5", ready.CodexVersion);

        failInitialization = true;
        WorkerStatus degraded = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, degraded.State);
        Assert.IsNull(degraded.CodexVersion);
        Assert.IsNull((await worker.GetStatusAsync(CancellationToken.None)).CodexVersion);
    }

    [TestMethod]
    public async Task ConnectedVersionSurvivesBusyApprovalAndReadyTransitions()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/4.5.6" }),
                "account/read" => JsonSerializer.SerializeToElement(new { account = (object?)null }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(
            new SecretRedactor(),
            new FakeProcessHost(connection),
            session);
        var approvalSeen = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ApprovalRequested += (request, _) =>
        {
            approvalSeen.TrySetResult(request);
            return Task.CompletedTask;
        };

        WorkerStatus initialReady = await worker.ConnectAsync(Options(), CancellationToken.None);
        await worker.CompactThreadAsync(
            Scoped(worker, new CompactThreadRequest { ThreadId = "thread-1" }),
            CancellationToken.None);
        WorkerStatus busy = await worker.GetStatusAsync(CancellationToken.None);

        Task<JsonElement> approvalTask = connection.EmitRequestAsync(
            "approval-1",
            "item/commandExecution/requestApproval",
            new
            {
                command = "dotnet build",
                cwd = Options().WorkingDirectory,
                threadId = "thread-1",
                turnId = "turn-1",
                itemId = "item-1",
                startedAtMs = 1L,
            });
        ApprovalRequest approval = await approvalSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        WorkerStatus waiting = await worker.GetStatusAsync(CancellationToken.None);

        await session.ResolveApprovalAsync(
            new ResolveApprovalRequest { RequestId = approval.RequestId, Decision = ApprovalDecision.Decline },
            CancellationToken.None);
        await approvalTask;
        await connection.EmitNotificationAsync(
            "thread/compacted",
            new { threadId = "thread-1", turnId = "turn-1" });
        WorkerStatus finalReady = await worker.GetStatusAsync(CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, initialReady.State);
        Assert.AreEqual("4.5.6", initialReady.CodexVersion);
        Assert.AreEqual(WorkerConnectionState.Busy, busy.State);
        Assert.AreEqual("4.5.6", busy.CodexVersion);
        Assert.AreEqual(WorkerConnectionState.WaitingForApproval, waiting.State);
        Assert.AreEqual("4.5.6", waiting.CodexVersion);
        Assert.AreEqual(WorkerConnectionState.Ready, finalReady.State);
        Assert.AreEqual("4.5.6", finalReady.CodexVersion);
    }

    [TestMethod]
    public async Task ThreadSettingsUpdatePublishesEffectiveApprovalStateAcrossWorkerContract()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-1" },
                    approvalPolicy = "on-request",
                    approvalsReviewer = "user",
                    sandbox = new { type = "workspaceWrite" },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);
        await worker.ConnectAsync(Options(), CancellationToken.None);
        await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);
        await using var client = new ClientChannel(worker);

        await connection.EmitNotificationAsync(
            "thread/settings/updated",
            new
            {
                threadId = "thread-1",
                threadSettings = new
                {
                    activePermissionProfile = new { id = "review" },
                    approvalPolicy = "on-request",
                    approvalsReviewer = "auto_review",
                    sandboxPolicy = new { type = "workspaceWrite" },
                },
            });

        WorkerStatus published = await client.EffectiveStateSeen.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("review", published.EffectiveApprovalState!.ActivePermissionProfile);
        Assert.AreEqual("on-request", published.EffectiveApprovalState.ApprovalPolicy);
        Assert.AreEqual("auto_review", published.EffectiveApprovalState.ApprovalsReviewer);
        Assert.AreEqual("workspaceWrite", published.EffectiveApprovalState.SandboxMode);
    }

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(true, null)]
    [DataRow(true, "canonical")]
    public async Task StartTurnRequest_V13PresencePairsSurviveRealRpcRoundTrip(bool hasValue, string? value)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        using var serverRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
            serverToClient.Writer, clientToServer.Reader, new SystemTextJsonFormatter()));
        using var clientRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
            clientToServer.Writer, serverToClient.Reader, new SystemTextJsonFormatter()));
        var echo = new ContractEcho();
        serverRpc.AddLocalRpcTarget(echo);
        serverRpc.StartListening();
        clientRpc.StartListening();

        var request = new StartTurnRequest
        {
            ThreadId = "thread-1",
            Text = "round trip",
            HasEffort = hasValue,
            Effort = value,
            HasServiceTier = hasValue,
            ServiceTier = value,
        };

        StartTurnRequest result = await clientRpc.InvokeWithParameterObjectAsync<StartTurnRequest>(
            "test/echoStartTurn",
            request,
            CancellationToken.None);

        Assert.AreEqual(hasValue, result.HasEffort);
        Assert.AreEqual(value, result.Effort);
        Assert.AreEqual(hasValue, result.HasServiceTier);
        Assert.AreEqual(value, result.ServiceTier);
        Assert.AreEqual(1, echo.CallCount);
    }

    [TestMethod]
    public async Task RemoteConnectionLossPublishesDegradedStatus()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus connected = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, connected.State);
        Assert.AreEqual(1, host.RemoteStarts);

        connection.EmitClosed(new IOException("socket reset"));

        WorkerStatus lost = await WaitForStatusAsync(worker, WorkerConnectionState.Degraded);
        StringAssert.Contains(lost.Message, "Reconnect");
    }

    [TestMethod]
    [DataRow("thread/start", "ERROR rmcp::transport::worker: error sending request for url (https://example.invalid/apps)")]
    [DataRow("turn/start", "WARN responses_websocket: failed to connect to websocket; falling back to HTTP")]
    [DataRow("thread/start", "ERROR rmcp::transport::worker: Transport channel closed, HTTP 403: <!DOCTYPE html><html>private-challenge-body</html>")]
    public async Task NetworkStderrDuringSendDoesNotInvalidateTheOwner(string phase, string stderr)
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus connected = await worker.ConnectAsync(Options(), CancellationToken.None);
        await using var client = new ClientChannel(worker);
        connection.AsyncHandler = async (method, _, cancellationToken) =>
        {
            if (method == phase)
            {
                host.EmitStandardError(stderr);
                await client.NetworkDiagnosticSeen.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            return method switch
            {
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            };
        };

        if (phase == "thread/start")
        {
            ThreadSummary thread = await worker.StartThreadAsync(Scoped(worker, new StartThreadRequest()), CancellationToken.None);
            Assert.AreEqual("thread-1", thread.Id);
        }
        else
        {
            string turn = await worker.StartTurnAsync(Scoped(worker, new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }), CancellationToken.None);
            Assert.AreEqual("turn-1", turn);
        }

        WorkerStatus current = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreNotEqual(WorkerConnectionState.Degraded, current.State);
        Assert.AreEqual(connected.Target!.OwnerGeneration, current.Target!.OwnerGeneration);
        Assert.AreEqual(connected.Target.Generation, current.Target.Generation);
        Assert.AreEqual(0, host.Stops);
        ConversationEvent[] errors = client.ConversationEvents.Where(item => item.Kind == ConversationEventKind.Error).ToArray();
        Assert.HasCount(1, errors, "Raw stderr must not be forwarded as a second transcript error.");
        Assert.IsFalse(errors.Any(item => item.Text?.Contains("private-challenge-body", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public async Task RemoteReconnectDoesNotReportIntentionalCloseAsConnectionLoss()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection) { OnStop = () => connection.EmitClosed() };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = RemoteOptions();
        WorkerStatus connected = await worker.ConnectAsync(options, CancellationToken.None);

        WorkerStatus reconnected = await worker.ReconnectAsync(ReconnectRequest(connected, options), CancellationToken.None);
        await Task.Delay(50);

        Assert.AreEqual(WorkerConnectionState.Ready, reconnected.State);
        Assert.AreEqual(WorkerConnectionState.Ready, (await worker.GetStatusAsync(CancellationToken.None)).State);
        Assert.AreEqual(2, host.RemoteStarts);
        Assert.AreEqual(connected.Target!.Generation + 1, reconnected.Target!.Generation);
    }

    [TestMethod]
    public async Task RemoteCloseDuringConnectIsPublishedAfterTheConnectCompletes()
    {
        var connection = new StubConnection();
        bool closed = false;
        connection.Handler = method =>
        {
            // Close while ConnectAsync holds the transition gate and already observes the socket.
            if (method == "account/read" && !closed)
            {
                closed = true;
                connection.EmitClosed(new IOException("socket reset"));
            }

            return JsonSerializer.SerializeToElement(new { });
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus result = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        // The close fails the startup account read, so the candidate is retired and the attempt
        // ends Degraded; no later loss publication can overwrite or duplicate it.
        Assert.AreEqual(WorkerConnectionState.Degraded, result.State);
        await Task.Delay(100);
        WorkerStatus lost = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Degraded, lost.State);
        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.AccountReadFailed), lost.Message);
        Assert.IsFalse(lost.Message.Contains("socket reset", StringComparison.Ordinal));
        Assert.IsTrue(host.Stops >= 1);
    }

    [TestMethod]
    [DataRow(null, "/srv/repo", DisplayName = "missing localRoot")]
    [DataRow("C:\\repo", null, DisplayName = "missing serverRoot")]
    public async Task RemoteConnectWithOneRootIsRejected(string? localRoot, string? serverRoot)
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = RemoteOptions();
        options.LocalRoot = localRoot;
        options.ServerRoot = serverRoot;

        // A single root is a malformed mapping for any transport and is rejected before connecting.
        InvalidOperationException ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => worker.ConnectAsync(options, CancellationToken.None));

        StringAssert.Contains(ex.Message, "localRoot and serverRoot");
        Assert.AreEqual(0, host.RemoteStarts);
    }

    [TestMethod]
    public async Task RemoteConnectWithoutRootsIsRejectedWithoutSendingLocalPaths()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = RemoteOptions();
        options.LocalRoot = null;
        options.ServerRoot = null;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => worker.ConnectAsync(options, CancellationToken.None));
        Assert.AreEqual(0, host.RemoteStarts);
    }

    [TestMethod]
    [DataRow("0.170.0", CodexFeatureTier.Tier170, false)]
    [DataRow("0.170.1", CodexFeatureTier.Tier170, false)]
    [DataRow("0.171.0", CodexFeatureTier.Tier171, false)]
    [DataRow("0.171.1", CodexFeatureTier.Tier171, false)]
    [DataRow("0.172.0", CodexFeatureTier.Tier172, false)]
    [DataRow("0.173.0", CodexFeatureTier.Tier173, false)]
    [DataRow("0.174.0", CodexFeatureTier.Tier174, false)]
    [DataRow("0.175.0-alpha.1", CodexFeatureTier.Tier174, false)]
    [DataRow("0.175.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.176.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.180.0", CodexFeatureTier.Tier180, false)]
    public async Task RemoteConnectWithBothRootsIsAccepted(string version, CodexFeatureTier expectedTier, bool newer)
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{version}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, status.State);
        Assert.AreEqual(1, host.RemoteStarts);
        Assert.AreEqual(expectedTier, status.FeatureTier);
        Assert.AreEqual(newer, status.IsNewerThanVerifiedVersion);
    }

    [TestMethod]
    [DataRow(WindowsSandboxBackendPreference.RequireMxc, true)]
    [DataRow(WindowsSandboxBackendPreference.FollowCodexConfig, false)]
    public async Task InitializeFailureNamesTheBackendOnlyForRequireMxc(WindowsSandboxBackendPreference backend, bool expectHint)
    {
        var connection = new StubConnection
        {
            Handler = method => method == "initialize"
                ? throw new InvalidOperationException("codex app-server failed.")
                : JsonSerializer.SerializeToElement(new { }),
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = Options();
        options.WindowsSandboxBackend = backend;

        WorkerStatus status = await worker.ConnectAsync(options, CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(expectHint, status.Message.Contains("Require MXC", StringComparison.Ordinal), status.Message);
    }

    [TestMethod]
    public async Task LocalRestartStartsWithTheRequestedSandboxBackend()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = Options();
        options.WindowsSandboxBackend = WindowsSandboxBackendPreference.RequireMxc;
        await worker.ConnectAsync(options, CancellationToken.None);

        await worker.RestartAsync(new LocalRestartRequest { WindowsSandboxBackend = WindowsSandboxBackendPreference.FollowCodexConfig }, CancellationToken.None);

        CollectionAssert.AreEqual(
            new[] { WindowsSandboxBackendPreference.RequireMxc, WindowsSandboxBackendPreference.FollowCodexConfig },
            host.LocalSandboxBackends);
    }

    [TestMethod]
    public async Task RemoteRestartIsRejectedBeforeAnythingIsStoppedOrSent()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        int sent = connection.Methods.Count;

        LocalRpcException ex = await Assert.ThrowsExactlyAsync<LocalRpcException>(
            () => worker.RestartAsync(new LocalRestartRequest(), CancellationToken.None));

        Assert.AreEqual(WorkerErrorCodes.ConnectionOperationRejected, ex.ErrorCode);
        Assert.AreEqual(nameof(ConnectionOperationRejectionReason.LocalProcessRequired), ex.ErrorData);
        Assert.AreEqual(0, host.Stops);
        Assert.AreEqual(1, host.RemoteStarts);
        Assert.AreEqual(sent, connection.Methods.Count);
        Assert.AreEqual(WorkerConnectionState.Ready, (await worker.GetStatusAsync(CancellationToken.None)).State);
    }

    [TestMethod]
    public async Task ReconnectOfALocalConnectionIsRejected()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus connected = await worker.ConnectAsync(Options(), CancellationToken.None);

        LocalRpcException ex = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ReconnectAsync(
            new RemoteReconnectRequest { ProfileName = "x", Fingerprint = "y", ExpectedGeneration = connected.Target!.Generation },
            CancellationToken.None));

        Assert.AreEqual(nameof(ConnectionOperationRejectionReason.RemoteConnectionRequired), ex.ErrorData);
        Assert.AreEqual(0, host.Stops);
    }

    [TestMethod]
    public async Task ReconnectRejectsChangedProfileAndStaleGenerationBeforeStopping()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = RemoteOptions();
        WorkerStatus connected = await worker.ConnectAsync(options, CancellationToken.None);
        RemoteReconnectRequest valid = ReconnectRequest(connected, options);

        foreach ((RemoteReconnectRequest request, ConnectionOperationRejectionReason expected) in new[]
        {
            (new RemoteReconnectRequest { ProfileName = valid.ProfileName, Fingerprint = "changed", ExpectedGeneration = valid.ExpectedGeneration }, ConnectionOperationRejectionReason.ProfileChanged),
            (new RemoteReconnectRequest { ProfileName = "Other", Fingerprint = valid.Fingerprint, ExpectedGeneration = valid.ExpectedGeneration }, ConnectionOperationRejectionReason.ProfileChanged),
            (new RemoteReconnectRequest { ProfileName = valid.ProfileName, Fingerprint = valid.Fingerprint, ExpectedGeneration = valid.ExpectedGeneration - 1 }, ConnectionOperationRejectionReason.StaleGeneration),
        })
        {
            LocalRpcException ex = await Assert.ThrowsExactlyAsync<LocalRpcException>(
                () => worker.ReconnectAsync(request, CancellationToken.None));
            Assert.AreEqual(WorkerErrorCodes.ConnectionOperationRejected, ex.ErrorCode);
            Assert.AreEqual(expected.ToString(), ex.ErrorData);
        }

        Assert.AreEqual(0, host.Stops);
        Assert.AreEqual(1, host.RemoteStarts);
    }

    [TestMethod]
    public async Task ReconnectWithoutAppliedProfileIdentityIsRejectedAsUnavailable()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerOptions options = RemoteOptions();
        options.RemoteProfileName = null;
        options.RemoteProfileFingerprint = null;
        WorkerStatus connected = await worker.ConnectAsync(options, CancellationToken.None);

        LocalRpcException ex = await Assert.ThrowsExactlyAsync<LocalRpcException>(() => worker.ReconnectAsync(
            new RemoteReconnectRequest { ProfileName = "Build box", Fingerprint = "f", ExpectedGeneration = connected.Target!.Generation },
            CancellationToken.None));

        Assert.AreEqual(nameof(ConnectionOperationRejectionReason.ProfileUnavailable), ex.ErrorData);
        Assert.AreEqual(0, host.Stops);
    }

    [TestMethod]
    public async Task TargetSnapshotReportsTheExperimentalApiNegotiatedForEachConnection()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerOptions experimental = Options();
        experimental.ExperimentalApi = true;
        WorkerStatus withExperimental = await worker.ConnectAsync(experimental, CancellationToken.None);
        WorkerStatus withoutExperimental = await worker.ConnectAsync(Options(), CancellationToken.None);

        Assert.IsTrue(withExperimental.Target!.ExperimentalApi);
        Assert.IsFalse(withoutExperimental.Target!.ExperimentalApi);
        Assert.IsTrue(withExperimental.Target.Clone().ExperimentalApi);
    }

    [TestMethod]
    public async Task StatusCarriesTargetSnapshotAndReportsAPidOnlyForAnOwnedLocalProcess()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        WorkerStatus local = await worker.ConnectAsync(Options(), CancellationToken.None);
        WorkerOptions options = RemoteOptions();
        WorkerStatus remote = await worker.ConnectAsync(options, CancellationToken.None);

        Assert.AreEqual(ConnectionTargetKind.Local, local.Target!.Kind);
        Assert.AreEqual(4242, local.ProcessId);
        Assert.AreEqual(ConnectionTargetKind.Remote, remote.Target!.Kind);
        Assert.AreEqual("Build box", remote.Target.DisplayName);
        Assert.AreEqual(options.RemoteProfileFingerprint, remote.Target.Fingerprint);
        Assert.AreEqual(local.Target.Generation + 1, remote.Target.Generation);
        Assert.IsNull(remote.ProcessId);
    }

    [TestMethod]
    public async Task ConnectingStatusReportsTheIntendedRemoteTarget()
    {
        var host = new FakeProcessHost(new StubConnection());
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        WorkerStatus? during = null;
        host.OnStartRemote = async (_, _) => during = await worker.GetStatusAsync(CancellationToken.None);

        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Connecting, during!.State);
        Assert.AreEqual(ConnectionTargetKind.Remote, during.Target!.Kind);
        Assert.AreEqual("Build box", during.Target.DisplayName);
    }

    [TestMethod]
    public async Task RemoteOwnerPartitionIsFinalizedBeforeInitializationNotifications()
    {
        var connection = new StubConnection();
        string? hostCredentialFingerprint = null;
        var host = new FakeProcessHost(connection)
        {
            OnStartRemote = (_, _) =>
            {
                // The remote transport learns the credential identity only after its handshake.
                hostCredentialFingerprint = "remote-credential-fingerprint";
                return Task.CompletedTask;
            },
        };
        host.GetCredentialFingerprint = () => hostCredentialFingerprint;
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        await using var client = new ClientChannel(worker);

        WorkerStatus ready = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        await client.ReadySeen.WaitAsync(TimeSpan.FromSeconds(5));

        WorkerStatus[] statuses = client.StateChanges;
        WorkerStatus[] connecting = statuses.Where(static status => status.State == WorkerConnectionState.Connecting).ToArray();
        Assert.IsTrue(connecting.Length >= 2, "The authenticated owner must be published as Connecting before initialization.");
        WorkerStatus provisional = connecting[0];
        WorkerStatus finalized = connecting[^1];
        Assert.IsTrue(finalized.Target!.OwnerGeneration > provisional.Target!.OwnerGeneration);
        Assert.AreNotEqual(provisional.Target.StatePartitionFingerprint, finalized.Target.StatePartitionFingerprint);
        Assert.AreEqual(finalized.Target.OwnerGeneration, ready.Target!.OwnerGeneration);
        Assert.AreEqual(finalized.Target.StatePartitionFingerprint, ready.Target.StatePartitionFingerprint);
        Assert.AreEqual(provisional.Target.Generation, finalized.Target.Generation);
        Assert.AreEqual(finalized.Target.Generation, ready.Target.Generation);

        WorkerNotification<AccountStatus> account = await client.AccountChangedSeen.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ready.Target.OwnerGeneration, account.OwnerGeneration);
        Assert.AreEqual(ready.Target.StatePartitionFingerprint, account.StatePartitionFingerprint);

        int callsBefore = connection.Methods.Count;
        await Assert.ThrowsExactlyAsync<LocalRpcException>(async () => await worker.ListModelsAsync(
            new ListModelsRequest
            {
                StatePartitionFingerprint = provisional.Target.StatePartitionFingerprint,
                OwnerGeneration = provisional.Target.OwnerGeneration,
                ConnectionGeneration = provisional.Target.Generation,
            },
            CancellationToken.None));
        Assert.AreEqual(callsBefore, connection.Methods.Count, "A request stamped with the provisional owner must be rejected before reaching the app-server.");
    }

    [TestMethod]
    public async Task RemoteHandshakeFailureKeepsTheProvisionalOwnerPartition()
    {
        var host = new FakeProcessHost(new StubConnection())
        {
            OnStartRemote = (_, _) => Task.FromException(new IOException("remote handshake failed")),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        await using var client = new ClientChannel(worker);

        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        WorkerStatus degraded = await WaitForStatusAsync(worker, WorkerConnectionState.Degraded);
        await client.DegradedSeen.WaitAsync(TimeSpan.FromSeconds(5));

        WorkerStatus connecting = client.StateChanges.First(static status => status.State == WorkerConnectionState.Connecting);
        Assert.AreEqual(connecting.Target!.OwnerGeneration, degraded.Target!.OwnerGeneration);
        Assert.AreEqual(connecting.Target.StatePartitionFingerprint, degraded.Target.StatePartitionFingerprint);
    }

    [TestMethod]
    public async Task RemoteInitializationFailureKeepsTheFinalizedOwnerPartition()
    {
        var connection = new StubConnection
        {
            AsyncHandler = (method, _, _) => method == "initialize"
                ? Task.FromException<JsonElement>(new IOException("initialization failed"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        string? hostCredentialFingerprint = null;
        var host = new FakeProcessHost(connection)
        {
            OnStartRemote = (_, _) =>
            {
                hostCredentialFingerprint = "remote-credential-fingerprint";
                return Task.CompletedTask;
            },
        };
        host.GetCredentialFingerprint = () => hostCredentialFingerprint;
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
        await using var client = new ClientChannel(worker);

        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        WorkerStatus degraded = await WaitForStatusAsync(worker, WorkerConnectionState.Degraded);
        await client.DegradedSeen.WaitAsync(TimeSpan.FromSeconds(5));

        WorkerStatus[] connecting = client.StateChanges.Where(static status => status.State == WorkerConnectionState.Connecting).ToArray();
        Assert.IsTrue(connecting.Length >= 2);
        Assert.IsTrue(connecting[^1].Target!.OwnerGeneration > connecting[0].Target!.OwnerGeneration);
        Assert.AreEqual(connecting[^1].Target!.OwnerGeneration, degraded.Target!.OwnerGeneration);
        Assert.AreEqual(connecting[^1].Target!.StatePartitionFingerprint, degraded.Target.StatePartitionFingerprint);
    }

    [TestMethod]
    public async Task RemoteStartupOverallDeadlineRetiresTheCandidateAsTimeout()
    {
        var host = new FakeProcessHost(new StubConnection())
        {
            OnStartRemote = (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var limits = RemoteStartupLimits.Default with { Overall = TimeSpan.FromMilliseconds(200) };
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, limits: limits);

        WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.Timeout), status.Message);
        Assert.IsTrue(host.Stops >= 1);
    }

    [TestMethod]
    public async Task RemoteStartupCallerCancellationIsPreservedAsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var host = new FakeProcessHost(new StubConnection())
        {
            OnStartRemote = async (_, cancellationToken) =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);

        await Assert.ThrowsAsync<OperationCanceledException>(() => worker.ConnectAsync(RemoteOptions(), cancellation.Token));

        WorkerStatus status = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.IsTrue(host.Stops >= 1);
    }

    [TestMethod]
    public async Task RemoteStartupStageCapIsReportedAsTimeout()
    {
        var host = new FakeProcessHost(new StubConnection
        {
            AsyncHandler = async (method, timeout, cancellationToken) =>
            {
                await Task.Delay(method == "initialize" ? Timeout.Infinite : 0, cancellationToken);
                return JsonSerializer.SerializeToElement(new { });
            },
        });
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var limits = RemoteStartupLimits.Default with { Initialize = TimeSpan.FromMilliseconds(150) };
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, limits: limits);

        WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(WorkerConnectionState.Degraded, status.State);
        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.Timeout), status.Message);
    }

    [TestMethod]
    public async Task InitializeFailureIsDistinctFromAccountReadFailure()
    {
        async Task<WorkerStatus> ConnectFailingOnAsync(string failingMethod)
        {
            var connection = new StubConnection
            {
                Handler = method => method == failingMethod
                    ? throw new JsonRpcConnectionClosedException("closed with Bearer secret-value-that-must-not-leak")
                    : JsonSerializer.SerializeToElement(new { }),
            };
            var host = new FakeProcessHost(connection);
            var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
            await using var worker = new WorkerRpcService(new SecretRedactor(), host, session);
            WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
            Assert.IsTrue(host.Stops >= 1, "The failed candidate must be retired.");
            return status;
        }

        WorkerStatus initialize = await ConnectFailingOnAsync("initialize");
        WorkerStatus account = await ConnectFailingOnAsync("account/read");

        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.InitializeFailed), initialize.Message);
        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.AccountReadFailed), account.Message);
        Assert.IsFalse(initialize.Message.Contains("secret-value", StringComparison.Ordinal));
        Assert.IsFalse(account.Message.Contains("secret-value", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task UnavailableAccountReadKeepsAnInitializedRemoteConnectionReady()
    {
        var connection = new StubConnection
        {
            Handler = method => method == "account/read"
                ? throw new JsonRpcRemoteException(-32603, "internal")
                : JsonSerializer.SerializeToElement(new { }),
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);

        WorkerStatus status = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        Assert.AreEqual(WorkerConnectionState.Ready, status.State);
        Assert.AreEqual(AccountState.Unavailable, (await worker.GetAccountStatusAsync(CancellationToken.None)).State);
    }

    [TestMethod]
    public async Task GetAccountStatusRpcSnapshotIncludesTheSecuritySetupNotice()
    {
        var connection = new StubConnection
        {
            Handler = method => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Minimum}" }),
                "account/read" => JsonSerializer.SerializeToElement(new
                {
                    account = new { type = "chatgpt", email = "owner@example.test", planType = "plus", workspaceName = "Workspace" },
                    userId = "user-1",
                    workspaceRouting = new { chatgptAccountId = "account-1" },
                }),
                "account/securitySetup/read" => JsonSerializer.SerializeToElement(new
                {
                    notice = new
                    {
                        accountId = "account-1",
                        userId = "user-1",
                        title = "Secure this account",
                        description = "Review your security settings.",
                        action = new { label = "Review security", url = "https://security.example.test/setup" },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);

        await worker.ConnectAsync(Options(), CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.WaitForAccountSecuritySetupReadCompletionAsync(timeout.Token);
        AccountStatus status = await worker.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedIn, status.State);
        Assert.AreEqual("Workspace", status.WorkspaceName);
        Assert.IsFalse(string.IsNullOrWhiteSpace(status.RecoveryOwnerIdentity));
        Assert.AreEqual("account-1", status.SecuritySetupNotice?.AccountId);
        Assert.AreEqual("user-1", status.SecuritySetupNotice?.UserId);
        Assert.AreEqual("Secure this account", status.SecuritySetupNotice?.Title);
        Assert.AreEqual("https://security.example.test/setup", status.SecuritySetupNotice?.ActionUrl);
    }

    [TestMethod]
    public async Task GetAccountStatusRpcDoesNotExposeADelayedNoticeAfterStatusBecomesUnavailable()
    {
        int accountReads = 0;
        var noticeReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var noticeResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new StubConnection
        {
            AsyncHandler = async (method, _, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Minimum}" }),
                "account/read" => Interlocked.Increment(ref accountReads) == 1
                    ? JsonSerializer.SerializeToElement(new
                    {
                        account = new { type = "chatgpt", email = "owner@example.test", planType = "plus", workspaceName = "Workspace" },
                        userId = "user-1",
                        workspaceRouting = new { chatgptAccountId = "account-1" },
                    })
                    : throw new IOException("temporary account read failure"),
                "account/securitySetup/read" => await WaitForNoticeAsync(),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        Task<JsonElement> WaitForNoticeAsync()
        {
            noticeReadStarted.TrySetResult();
            return noticeResponse.Task;
        }

        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        await using var worker = new WorkerRpcService(new SecretRedactor(), new FakeProcessHost(connection), session);

        var notifiedOwner = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AccountStatusChanged += (account, _) =>
        {
            if (account.State == AccountState.SignedIn)
            {
                notifiedOwner.TrySetResult(account.RecoveryOwnerIdentity);
            }

            return Task.CompletedTask;
        };

        await worker.ConnectAsync(Options(), CancellationToken.None);
        string? expectedOwner = await notifiedOwner.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AccountStatus signedIn = await worker.GetAccountStatusAsync(CancellationToken.None);
        await noticeReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AccountStatus unavailable = await session.GetAccountStatusAsync(CancellationToken.None);
        AccountStatus unavailableRpc = await worker.GetAccountStatusAsync(CancellationToken.None);
        noticeResponse.SetResult(JsonSerializer.SerializeToElement(new
        {
            notice = new
            {
                accountId = "account-1",
                userId = "user-1",
                title = "Secure this account",
                description = "Review your security settings.",
                action = new { label = "Review security", url = "https://security.example.test/setup" },
            },
        }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.WaitForAccountSecuritySetupReadCompletionAsync(timeout.Token);

        AccountStatus afterNotice = await worker.GetAccountStatusAsync(CancellationToken.None);
        Assert.AreEqual(AccountState.SignedIn, signedIn.State);
        Assert.AreEqual(AccountState.Unavailable, unavailable.State);
        Assert.IsFalse(string.IsNullOrWhiteSpace(expectedOwner));
        Assert.AreEqual(expectedOwner, signedIn.RecoveryOwnerIdentity, "The RPC snapshot must retain the notified permission owner.");
        Assert.IsNull(unavailableRpc.RecoveryOwnerIdentity, "An unavailable snapshot must not reuse the previous owner.");
        Assert.IsNull(afterNotice.RecoveryOwnerIdentity);
        Assert.IsNull(unavailable.SecuritySetupNotice);
        Assert.AreEqual(AccountState.Unavailable, unavailableRpc.State);
        Assert.IsNull(unavailableRpc.SecuritySetupNotice);
        Assert.AreEqual(AccountState.Unavailable, afterNotice.State);
        Assert.IsNull(afterNotice.SecuritySetupNotice, "An unavailable Worker RPC snapshot must not retain a delayed security notice.");
    }

    [TestMethod]
    public async Task WatchdogRetiresOnlyTheCapturedSocketAfterTwoSilentProbes()
    {
        bool silent = false;
        var connection = new StubConnection
        {
            AsyncHandler = async (method, timeout, cancellationToken) =>
            {
                if (silent && method == "account/read")
                {
                    await Task.Delay(timeout, cancellationToken);
                    throw new OperationCanceledException("request timeout");
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var timing = new RemoteWatchdogTiming(TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(80));
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, watchdogTiming: timing);
        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        int sentAtReady = connection.Methods.Count;
        silent = true;

        WorkerStatus degraded = await WaitForStatusAsync(worker, WorkerConnectionState.Degraded);

        Assert.AreEqual(RemoteConnectionException.Describe(RemoteConnectionFailure.PeerUnresponsive), degraded.Message);
        Assert.AreEqual(1, host.Stops);
        Assert.AreEqual(1, host.RemoteStarts, "The watchdog must never reconnect.");
        string[] probes = connection.Methods.Skip(sentAtReady).ToArray();
        Assert.AreEqual(2, probes.Length);
        Assert.IsTrue(probes.All(static method => method == "account/read"));
    }

    [TestMethod]
    public async Task WatchdogKeepsAConnectionWhosePeerAnswersOrStaysActive()
    {
        int probes = 0;
        var connection = new StubConnection();
        connection.AsyncHandler = async (method, timeout, cancellationToken) =>
        {
            if (method == "account/read" && Interlocked.Increment(ref probes) > 1)
            {
                // Odd probes: inbound traffic arrives while the probe is outstanding, then it times
                // out. Even probes: a successful SignedOut-shaped answer.
                if (probes % 2 == 1)
                {
                    connection.RecordInboundActivity();
                    await Task.Delay(timeout, cancellationToken);
                    throw new OperationCanceledException("request timeout");
                }

                return JsonSerializer.SerializeToElement(new { account = (object?)null, requiresOpenaiAuth = true });
            }

            return JsonSerializer.SerializeToElement(new { });
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var timing = new RemoteWatchdogTiming(TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(60));
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, watchdogTiming: timing);
        await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);

        await Task.Delay(700);

        Assert.IsTrue(Volatile.Read(ref probes) >= 4, "The watchdog should keep probing an idle connection.");
        Assert.AreEqual(WorkerConnectionState.Ready, (await worker.GetStatusAsync(CancellationToken.None)).State);
        Assert.AreEqual(0, host.Stops);
        Assert.IsTrue(connection.Methods.All(static method => method is "initialize" or "account/gatewayOAuth/read" or "account/read" or "configRequirements/read"));
    }

    [TestMethod]
    public async Task WatchdogOfASupersededGenerationCannotDegradeTheNewConnection()
    {
        bool silent = true;
        var connection = new StubConnection();
        bool connected = false;
        connection.AsyncHandler = async (method, timeout, cancellationToken) =>
        {
            if (connected && silent && method == "account/read")
            {
                await Task.Delay(timeout, cancellationToken);
                throw new OperationCanceledException("request timeout");
            }

            return JsonSerializer.SerializeToElement(new { });
        };
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var timing = new RemoteWatchdogTiming(TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(200));
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, watchdogTiming: timing);
        WorkerOptions options = RemoteOptions();
        WorkerStatus first = await worker.ConnectAsync(options, CancellationToken.None);
        connected = true;

        // Let the first generation's watchdog start its first silent probe, then reconnect.
        await Task.Delay(120);
        silent = false;
        connected = false;
        WorkerStatus second = await worker.ReconnectAsync(ReconnectRequest(first, options), CancellationToken.None);
        connected = true;
        await Task.Delay(600);

        WorkerStatus current = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(WorkerConnectionState.Ready, current.State);
        Assert.AreEqual(second.Target!.Generation, current.Target!.Generation);
    }

    [TestMethod]
    public async Task WatchdogMeasuresSilenceFromTheLastInboundMessage()
    {
        // Activity early in the first window must not push probing out to a second full window:
        // the first probe follows one idle window after that message, not two after start.
        var idleWindow = TimeSpan.FromMilliseconds(400);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var firstProbe = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new StubConnection
        {
            AsyncHandler = (method, timeout, cancellationToken) =>
            {
                firstProbe.TrySetResult(clock.Elapsed);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        using var watchdog = new RemoteIdleWatchdog(
            connection,
            connection,
            new RemoteWatchdogTiming(idleWindow, TimeSpan.FromMilliseconds(200)),
            TimeProvider.System,
            static (_, _) => Task.FromResult(false));
        watchdog.Start();

        await Task.Delay(50);
        TimeSpan activityAt = clock.Elapsed;
        connection.RecordInboundActivity();
        TimeSpan probeAt = await firstProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(probeAt - activityAt >= idleWindow - TimeSpan.FromMilliseconds(30), $"Probed after {probeAt - activityAt} of silence.");
        Assert.IsTrue(probeAt < idleWindow * 1.75, $"Probed {probeAt} after start; silence was not measured from the last message.");
    }

    [TestMethod]
    public async Task WatchdogKeepsWatchingWhenActivityArrivesBeforeRetirement()
    {
        // A message that arrives after both probes timed out (for example while the owner waits
        // for its transition gate) must keep the socket and restart the idle window.
        var connection = new StubConnection
        {
            AsyncHandler = async (method, timeout, cancellationToken) =>
            {
                await Task.Delay(timeout, cancellationToken);
                throw new OperationCanceledException("request timeout");
            },
        };
        var silentChecks = new List<bool>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new RemoteIdleWatchdog(
            connection,
            connection,
            new RemoteWatchdogTiming(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(30)),
            TimeProvider.System,
            (isStillSilent, _) =>
            {
                if (silentChecks.Count == 0)
                {
                    connection.RecordInboundActivity();
                    silentChecks.Add(isStillSilent());
                    return Task.FromResult(true);
                }

                silentChecks.Add(isStillSilent());
                stopped.TrySetResult();
                return Task.FromResult(false);
            });
        watchdog.Start();

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await watchdog.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { false, true }, silentChecks, "Activity before retirement must be seen; a later silent episode must not.");
        Assert.AreEqual(4, connection.Methods.Count, "Each episode sends exactly two probes.");
    }

    [TestMethod]
    public async Task DiagnoseNeverChangesConnectionStateOrSendsRpc()
    {
        var connection = new StubConnection();
        var host = new FakeProcessHost(connection);
        var session = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor());
        var diagnostics = new FakeDiagnostics();
        await using var worker = new WorkerRpcService(new SecretRedactor(), host, session, diagnostics);
        WorkerStatus before = await worker.ConnectAsync(RemoteOptions(), CancellationToken.None);
        int sent = connection.Methods.Count;

        ConnectionDiagnosticsResult result = await worker.DiagnoseConnectionAsync(
            new ConnectionDiagnosticsRequest { ProfileName = "Other", Endpoint = "wss://other.example.invalid" },
            CancellationToken.None);

        WorkerStatus after = await worker.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual("Other", result.ProfileName);
        Assert.AreEqual(1, diagnostics.Calls);
        Assert.AreEqual(before.State, after.State);
        Assert.AreEqual(before.Target!.Generation, after.Target!.Generation);
        Assert.AreEqual(sent, connection.Methods.Count);
        Assert.AreEqual(0, host.Stops);
        Assert.AreEqual(1, host.RemoteStarts);
    }

    private sealed class FakeDiagnostics : IRemoteConnectionDiagnostics
    {
        public int Calls { get; private set; }

        public Task<ConnectionDiagnosticsResult> DiagnoseAsync(ConnectionDiagnosticsRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ConnectionDiagnosticsResult
            {
                ProfileName = request.ProfileName,
                Health = new HealthProbeResult { State = HealthProbeState.Healthy, HttpStatus = 200 },
                Ready = new HealthProbeResult { State = HealthProbeState.Unhealthy, HttpStatus = 503 },
            });
        }
    }

    private static async Task<WorkerStatus> WaitForStatusAsync(
        WorkerRpcService worker,
        WorkerConnectionState state,
        string? messageFragment = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            WorkerStatus current = await worker.GetStatusAsync(CancellationToken.None);
            if (current.State == state
                && (messageFragment is null || current.Message.Contains(messageFragment, StringComparison.Ordinal)))
            {
                return current;
            }

            await Task.Delay(10, timeout.Token);
        }
    }

    private static WorkerOptions RemoteOptions()
    {
        var options = new WorkerOptions
        {
            WorkingDirectory = Path.GetTempPath(),
            ExtensionVersion = "test",
            RemoteEndpoint = "wss://app-server.example.invalid",
            RemoteTokenFilePath = Path.Combine(Path.GetTempPath(), "unused.token"),
            LocalRoot = Path.GetTempPath(),
            ServerRoot = "/srv/repo",
            RemoteProfileName = "Build box",
        };
        options.RemoteProfileFingerprint = Fingerprint(options);
        return options;
    }

    private static string Fingerprint(WorkerOptions options) => RemoteProfileFingerprint.Compute(
        options.RemoteProfileName,
        options.RemoteEndpoint,
        options.RemoteTokenFilePath,
        options.LocalRoot,
        options.ServerRoot,
        enabled: true);

    private static RemoteReconnectRequest ReconnectRequest(WorkerStatus status, WorkerOptions options) => new()
    {
        ProfileName = options.RemoteProfileName!,
        Fingerprint = options.RemoteProfileFingerprint!,
        ExpectedGeneration = status.Target!.Generation,
    };

    private static WorkerOptions Options() => new()
    {
        WorkingDirectory = Path.GetTempPath(),
        ExtensionVersion = "test",
    };

    private static ManagedStartupRequest CreateManagedStartupRequest(WorkerStatus status)
    {
        ConnectionTargetSnapshot target = status.Target
            ?? throw new InvalidOperationException("The connection target is missing.");
        return new ManagedStartupRequest
        {
            StatePartitionFingerprint = target.StatePartitionFingerprint,
            OwnerGeneration = target.OwnerGeneration,
            ConnectionGeneration = target.Generation,
        };
    }

    private static TRequest Scoped<TRequest>(WorkerRpcService worker, TRequest request)
        where TRequest : OwnerScopedRequest
    {
        WorkerStatus status = worker.GetStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
        request.StatePartitionFingerprint = status.Target!.StatePartitionFingerprint!;
        request.OwnerGeneration = status.Target.OwnerGeneration;
        request.ConnectionGeneration = status.Target.Generation;
        return request;
    }

    // Captures observer/stateChanged notifications published by the worker over a real StreamJsonRpc
    // duplex so the test asserts the actual client-facing contract, not just internal state.
    private sealed class ClientChannel : IAsyncDisposable
    {
        private readonly JsonRpc workerRpc;
        private readonly JsonRpc clientRpc;
        private readonly Observer observer = new();

        public ClientChannel(WorkerRpcService worker)
        {
            var clientToWorker = new Pipe();
            var workerToClient = new Pipe();

            workerRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
                workerToClient.Writer, clientToWorker.Reader, new SystemTextJsonFormatter()));
            clientRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
                clientToWorker.Writer, workerToClient.Reader, new SystemTextJsonFormatter()));
            clientRpc.AddLocalRpcTarget(observer);

            worker.AttachClient(workerRpc);
            workerRpc.StartListening();
            clientRpc.StartListening();
        }

        public Task<WorkerStatus> TurnIdSeen => observer.TurnIdSeen;

        public Task<WorkerStatus> EffectiveStateSeen => observer.EffectiveStateSeen;

        public Task<WorkerStatus> ReadySeen => observer.ReadySeen;

        public Task<WorkerStatus> DegradedSeen => observer.DegradedSeen;

        public Task NetworkDiagnosticSeen => observer.NetworkDiagnosticSeen;

        public Task<WorkerNotification<AccountStatus>> AccountChangedSeen => observer.AccountChangedSeen;

        public Task<WorkerNotification<ThreadHistoryChangedEvent>> ThreadHistoryChangedSeen => observer.ThreadHistoryChangedSeen;

        public WorkerStatus[] StateChanges => observer.StateChanges;

        public ConversationEvent[] ConversationEvents => observer.ConversationEvents;

        public ValueTask DisposeAsync()
        {
            workerRpc.Dispose();
            clientRpc.Dispose();
            return ValueTask.CompletedTask;
        }

        private sealed class Observer
        {
            private readonly Lock gate = new();
            private readonly List<WorkerStatus> stateChanges = [];
            private readonly List<ConversationEvent> conversationEvents = [];
            private readonly TaskCompletionSource<WorkerStatus> turnIdSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<WorkerStatus> effectiveStateSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<WorkerStatus> readySeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<WorkerStatus> degradedSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource networkDiagnosticSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<WorkerNotification<AccountStatus>> accountChangedSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<WorkerNotification<ThreadHistoryChangedEvent>> threadHistoryChangedSeen =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<WorkerStatus> TurnIdSeen => turnIdSeen.Task;

            public Task<WorkerStatus> EffectiveStateSeen => effectiveStateSeen.Task;

            public Task<WorkerStatus> ReadySeen => readySeen.Task;

            public Task<WorkerStatus> DegradedSeen => degradedSeen.Task;

            public Task NetworkDiagnosticSeen => networkDiagnosticSeen.Task;

            [JsonRpcMethod("observer/conversationEvent", UseSingleObjectParameterDeserialization = true)]
            public void OnConversationEvent(ConversationEventArgs args)
            {
                if (args.Notification?.Value is { } value)
                {
                    lock (gate)
                    {
                        conversationEvents.Add(value);
                    }
                }

                if (args.Notification?.Value.Text is CodexErrorClassifier.NetworkFailureMessage or CodexErrorClassifier.McpAccessDeniedMessage)
                {
                    networkDiagnosticSeen.TrySetResult();
                }
            }

            public Task<WorkerNotification<AccountStatus>> AccountChangedSeen => accountChangedSeen.Task;

            public Task<WorkerNotification<ThreadHistoryChangedEvent>> ThreadHistoryChangedSeen => threadHistoryChangedSeen.Task;

            public WorkerStatus[] StateChanges
            {
                get
                {
                    lock (gate)
                    {
                        return [.. stateChanges];
                    }
                }
            }

            public ConversationEvent[] ConversationEvents
            {
                get
                {
                    lock (gate)
                    {
                        return [.. conversationEvents];
                    }
                }
            }

            [JsonRpcMethod("observer/stateChanged", UseSingleObjectParameterDeserialization = true)]
            public void OnStateChanged(StateChangedArgs args)
            {
                WorkerStatus? value = args.Notification?.Value;
                if (value is null)
                {
                    return;
                }

                lock (gate)
                {
                    stateChanges.Add(value);
                }

                if (value.State == WorkerConnectionState.Ready)
                {
                    readySeen.TrySetResult(value);
                }

                if (value.State == WorkerConnectionState.Degraded)
                {
                    degradedSeen.TrySetResult(value);
                }

                if (value.TurnId is not null)
                {
                    turnIdSeen.TrySetResult(value);
                }

                if (value.EffectiveApprovalState is not null)
                {
                    effectiveStateSeen.TrySetResult(value);
                }
            }

            [JsonRpcMethod("observer/accountChanged", UseSingleObjectParameterDeserialization = true)]
            public void OnAccountChanged(AccountChangedArgs args)
            {
                if (args.Notification is not null)
                {
                    accountChangedSeen.TrySetResult(args.Notification);
                }
            }

            [JsonRpcMethod("observer/threadHistoryChanged", UseSingleObjectParameterDeserialization = true)]
            public void OnThreadHistoryChanged(ThreadHistoryChangedArgs args)
            {
                if (args.Notification is not null)
                {
                    threadHistoryChangedSeen.TrySetResult(args.Notification);
                }
            }
        }

        private sealed class StateChangedArgs
        {
            [JsonPropertyName("notification")]
            public WorkerNotification<WorkerStatus>? Notification { get; set; }
        }

        private sealed class AccountChangedArgs
        {
            [JsonPropertyName("notification")]
            public WorkerNotification<AccountStatus>? Notification { get; set; }
        }

        private sealed class ThreadHistoryChangedArgs
        {
            [JsonPropertyName("notification")]
            public WorkerNotification<ThreadHistoryChangedEvent>? Notification { get; set; }
        }

        private sealed class ConversationEventArgs
        {
            [JsonPropertyName("notification")]
            public WorkerNotification<ConversationEvent>? Notification { get; set; }
        }
    }

    private sealed class ContractEcho
    {
        public int CallCount { get; private set; }

        [JsonRpcMethod("test/echoStartTurn", UseSingleObjectParameterDeserialization = true)]
        public StartTurnRequest EchoStartTurn(StartTurnRequest request)
        {
            CallCount++;
            return request;
        }
    }

    private sealed class FakeProcessHost : ICodexProcessHost
    {
        private readonly IJsonRpcConnection? connection;
        private EventHandler<string>? standardErrorReceived;

        public FakeProcessHost(IJsonRpcConnection? connection = null)
        {
            this.connection = connection;
        }

        public event EventHandler<string>? StandardErrorReceived
        {
            add => standardErrorReceived += value;
            remove => standardErrorReceived -= value;
        }

        public event EventHandler<int>? Exited { add { } remove { } }

        public int? ProcessId => 4242;

        public IJsonRpcConnection? Connection => ConnectionForTest ?? connection;

        public IJsonRpcConnection? ConnectionForTest { get; set; }

        public string? CredentialFingerprint => GetCredentialFingerprint?.Invoke();

        public Func<string?>? GetCredentialFingerprint { get; set; }

        public int RemoteStarts { get; private set; }

        public int Stops { get; private set; }

        public int ManagedStartupLoginCount { get; private set; }

        public int ManagedStartupCancelCount { get; private set; }

        public int ManagedStartupPrepareCount { get; private set; }

        public Func<string, string, WindowsSandboxBackendPreference, CancellationToken, Task<bool>>? OnPrepareManagedStartup { get; set; }

        public Func<CancellationToken, Task>? OnManagedStartupLogin { get; set; }

        public Func<CancellationToken, Task>? OnManagedStartupCancel { get; set; }

        public Action? OnStop { get; init; }

        public void EmitStandardError(string text) => standardErrorReceived?.Invoke(this, text);

        public Func<RemoteConnectionRequest, CancellationToken, Task>? OnStartRemote { get; set; }

        public RemoteConnectionRequest? LastRemoteRequest { get; private set; }

        public Func<CancellationToken, Task>? OnStartLocal { get; set; }

        public Task<bool> PrepareManagedStartupAsync(
            string codexPath,
            string workingDirectory,
            WindowsSandboxBackendPreference sandboxBackend,
            CancellationToken cancellationToken)
        {
            ManagedStartupPrepareCount++;
            return OnPrepareManagedStartup?.Invoke(codexPath, workingDirectory, sandboxBackend, cancellationToken)
                ?? Task.FromResult(false);
        }

        public Task CompleteManagedStartupLoginAsync(CancellationToken cancellationToken)
        {
            ManagedStartupLoginCount++;
            return OnManagedStartupLogin?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public Task CancelManagedStartupLoginAsync(CancellationToken cancellationToken)
        {
            ManagedStartupCancelCount++;
            return OnManagedStartupCancel?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public List<WindowsSandboxBackendPreference> LocalSandboxBackends { get; } = [];

        public Task StartAsync(string codexPath, string workingDirectory, WindowsSandboxBackendPreference sandboxBackend, CancellationToken cancellationToken)
        {
            LocalSandboxBackends.Add(sandboxBackend);
            return OnStartLocal?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public Task StartRemoteAsync(RemoteConnectionRequest request, CancellationToken cancellationToken)
        {
            RemoteStarts++;
            LastRemoteRequest = request;
            return OnStartRemote?.Invoke(request, cancellationToken) ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stops++;
            OnStop?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubConnection : IJsonRpcConnection, IInboundActivitySource
    {
        private long activity;

        public event Func<JsonRpcMessage, CancellationToken, Task>? NotificationReceived;

        public event Func<JsonRpcMessage, CancellationToken, Task<JsonElement>>? RequestReceived;

        public event EventHandler<Exception?>? Closed;

        public Func<string, JsonElement> Handler { get; set; } = _ => JsonSerializer.SerializeToElement(new { });

        public JsonElement GatewayOAuthReadResponse { get; set; } = JsonSerializer.SerializeToElement(new
        {
            providerId = "test-provider",
            providerName = "Test provider",
            required = false,
            status = (string?)null,
        });

        // When set, replaces Handler and may hang until the per-request timeout elapses.
        public Func<string, TimeSpan, CancellationToken, Task<JsonElement>>? AsyncHandler { get; set; }

        public event EventHandler? InboundActivity;

        public long InboundActivitySequence => Interlocked.Read(ref activity);

        public List<string> Methods { get; } = [];

        public void RecordInboundActivity()
        {
            Interlocked.Increment(ref activity);
            InboundActivity?.Invoke(this, EventArgs.Empty);
        }

        public void EmitClosed(Exception? exception = null) => Closed?.Invoke(this, exception);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<JsonElement> SendRequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (Methods)
            {
                Methods.Add(method);
            }

            JsonElement result = method == "account/gatewayOAuth/read"
                ? GatewayOAuthReadResponse.Clone()
                : AsyncHandler is null
                    ? Handler(method)
                    : await AsyncHandler(method, timeout, cancellationToken);

            if (method == "initialize" && result.ValueKind == JsonValueKind.Object && !result.TryGetProperty("userAgent", out _))
            {
                // Handlers that do not model the server version get a supported target server.
                System.Text.Json.Nodes.JsonObject initialize = System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())!.AsObject();
                initialize["userAgent"] = $"codex-cli/{SupportedCodexVersions.Target}";
                result = JsonSerializer.SerializeToElement(initialize);
            }
            if (method == "model/list" && !result.TryGetProperty("data", out _))
            {
                result = JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { model = "gpt-5-codex", isDefault = true } },
                    nextCursor = (string?)null,
                });
            }
            if (method == "thread/read" && !result.TryGetProperty("thread", out _))
            {
                JsonElement request = JsonSerializer.SerializeToElement(parameters);
                result = JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = request.GetProperty("threadId").GetString(), model = "gpt-5-codex" },
                });
            }

            // A delivered response is inbound activity, as in the real transports.
            RecordInboundActivity();
            return result;
        }

        public Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task EmitNotificationAsync(string method, object parameters)
            => NotificationReceived?.Invoke(
                new JsonRpcMessage
                {
                    Method = method,
                    Params = JsonSerializer.SerializeToElement(parameters),
                },
                CancellationToken.None) ?? Task.CompletedTask;

        public Task<JsonElement> EmitRequestAsync(string id, string method, object parameters)
            => RequestReceived?.Invoke(
                new JsonRpcMessage
                {
                    Id = JsonSerializer.SerializeToElement(id),
                    Method = method,
                    Params = JsonSerializer.SerializeToElement(parameters),
                },
                CancellationToken.None)
                ?? Task.FromResult(JsonSerializer.SerializeToElement(new { }));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
