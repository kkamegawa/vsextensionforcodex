using System.Text.Json;
using System.IO.Pipelines;
using StreamJsonRpc;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task OwnerScopedRequestPayloadsRoundTripThroughWorkerJsonRpcFormatter()
    {
        // Production WorkerBridge constructs JsonRpc(Stream), which uses the Newtonsoft-based
        // JsonMessageFormatter by default. Exercise the same formatter over in-memory pipes.
        var clientToWorker = new Pipe();
        var workerToClient = new Pipe();
        using var workerRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
            workerToClient.Writer, clientToWorker.Reader, new JsonMessageFormatter()));
        using var extensionRpc = new JsonRpc(new HeaderDelimitedMessageHandler(
            clientToWorker.Writer, workerToClient.Reader, new JsonMessageFormatter()));
        var echo = new ThreadRequestContractEcho();
        workerRpc.AddLocalRpcTarget(echo);
        workerRpc.StartListening();
        extensionRpc.StartListening();

        var mutation = new ThreadMutationRequest
        {
            ThreadId = "thread-round-trip",
            BeforeTurnId = "turn-round-trip",
            UserConfirmed = true,
            StatePartitionFingerprint = "partition-round-trip",
            OwnerGeneration = 31,
            ConnectionGeneration = 47,
        };
        ThreadMutationRequest restoredMutation = await extensionRpc.InvokeWithParameterObjectAsync<ThreadMutationRequest>(
            "test/echoThreadMutation", mutation, CancellationToken.None);
        Assert.AreEqual(mutation.ThreadId, restoredMutation.ThreadId);
        Assert.AreEqual(mutation.BeforeTurnId, restoredMutation.BeforeTurnId);
        Assert.IsTrue(restoredMutation.UserConfirmed);
        Assert.AreEqual(mutation.StatePartitionFingerprint, restoredMutation.StatePartitionFingerprint);
        Assert.AreEqual(mutation.OwnerGeneration, restoredMutation.OwnerGeneration);
        Assert.AreEqual(mutation.ConnectionGeneration, restoredMutation.ConnectionGeneration);

        var search = new ThreadSearchRequest
        {
            SearchTerm = "needle round trip",
            Archived = true,
            Cursor = "cursor-search-round-trip",
            RequestId = "9dd43d64f8fb4bf9bb8e1e5f07d8d511",
            StatePartitionFingerprint = "partition-search-round-trip",
            OwnerGeneration = 37,
            ConnectionGeneration = 53,
        };
        ThreadSearchRequest restoredSearch = await extensionRpc.InvokeWithParameterObjectAsync<ThreadSearchRequest>(
            "test/echoThreadSearch", search, CancellationToken.None);
        Assert.AreEqual(search.SearchTerm, restoredSearch.SearchTerm);
        Assert.IsTrue(restoredSearch.Archived);
        Assert.AreEqual(search.Cursor, restoredSearch.Cursor);
        Assert.AreEqual(search.RequestId, restoredSearch.RequestId);
        Assert.AreEqual(search.StatePartitionFingerprint, restoredSearch.StatePartitionFingerprint);
        Assert.AreEqual(search.OwnerGeneration, restoredSearch.OwnerGeneration);
        Assert.AreEqual(search.ConnectionGeneration, restoredSearch.ConnectionGeneration);

        var listThreads = new ListThreadsRequest
        {
            Cursor = "cursor-round-trip",
            Archived = true,
            IncludeAttachedThreads = true,
            SearchTerm = "search-round-trip",
            SectionId = "section-round-trip",
            WorkingDirectories = ["C:\\workspace-round-trip"],
            StatePartitionFingerprint = "partition-list-round-trip",
            OwnerGeneration = 41,
            ConnectionGeneration = 59,
        };
        ListThreadsRequest restoredListThreads = await extensionRpc.InvokeWithParameterObjectAsync<ListThreadsRequest>(
            "test/echoListThreads", listThreads, CancellationToken.None);
        Assert.AreEqual(listThreads.Cursor, restoredListThreads.Cursor);
        Assert.IsTrue(restoredListThreads.Archived);
        Assert.IsTrue(restoredListThreads.IncludeAttachedThreads);
        Assert.AreEqual(listThreads.SearchTerm, restoredListThreads.SearchTerm);
        Assert.AreEqual(listThreads.SectionId, restoredListThreads.SectionId);
        CollectionAssert.AreEqual(listThreads.WorkingDirectories!.ToArray(), restoredListThreads.WorkingDirectories!.ToArray());
        Assert.AreEqual(listThreads.StatePartitionFingerprint, restoredListThreads.StatePartitionFingerprint);
        Assert.AreEqual(listThreads.OwnerGeneration, restoredListThreads.OwnerGeneration);
        Assert.AreEqual(listThreads.ConnectionGeneration, restoredListThreads.ConnectionGeneration);

        var startTurn = new StartTurnRequest
        {
            ThreadId = "thread-turn-round-trip",
            Text = "turn payload survives",
            StatePartitionFingerprint = "partition-turn-round-trip",
            OwnerGeneration = 43,
            ConnectionGeneration = 61,
        };
        StartTurnRequest restoredStartTurn = await extensionRpc.InvokeWithParameterObjectAsync<StartTurnRequest>(
            "test/echoStartTurn", startTurn, CancellationToken.None);
        Assert.AreEqual(startTurn.ThreadId, restoredStartTurn.ThreadId);
        Assert.AreEqual(startTurn.Text, restoredStartTurn.Text);
        Assert.AreEqual(startTurn.StatePartitionFingerprint, restoredStartTurn.StatePartitionFingerprint);
        Assert.AreEqual(startTurn.OwnerGeneration, restoredStartTurn.OwnerGeneration);
        Assert.AreEqual(startTurn.ConnectionGeneration, restoredStartTurn.ConnectionGeneration);

        var steerTurn = new SteerTurnRequest
        {
            ThreadId = "thread-steer-round-trip",
            ExpectedTurnId = "turn-steer-round-trip",
            Text = "steer payload survives",
        };
        SteerTurnRequest restoredSteerTurn = await extensionRpc.InvokeWithParameterObjectAsync<SteerTurnRequest>(
            "test/echoSteerTurn", steerTurn, CancellationToken.None);
        Assert.AreEqual(steerTurn.ThreadId, restoredSteerTurn.ThreadId);
        Assert.AreEqual(steerTurn.ExpectedTurnId, restoredSteerTurn.ExpectedTurnId);
        Assert.AreEqual(steerTurn.Text, restoredSteerTurn.Text);

        var interruptTurn = new InterruptTurnRequest
        {
            ThreadId = "thread-interrupt-round-trip",
            TurnId = "turn-interrupt-round-trip",
        };
        InterruptTurnRequest restoredInterrupt = await extensionRpc.InvokeWithParameterObjectAsync<InterruptTurnRequest>(
            "test/echoInterruptTurn", interruptTurn, CancellationToken.None);
        Assert.AreEqual(interruptTurn.ThreadId, restoredInterrupt.ThreadId);
        Assert.AreEqual(interruptTurn.TurnId, restoredInterrupt.TurnId);

        var readState = new UpdateThreadReadStateRequest
        {
            ThreadId = "thread-read-state-round-trip",
            ExpectedRevision = "revision-round-trip",
            MarkRead = true,
        };
        UpdateThreadReadStateRequest restoredReadState = await extensionRpc.InvokeWithParameterObjectAsync<UpdateThreadReadStateRequest>(
            "test/echoReadState", readState, CancellationToken.None);
        Assert.AreEqual(readState.ThreadId, restoredReadState.ThreadId);
        Assert.AreEqual(readState.ExpectedRevision, restoredReadState.ExpectedRevision);
        Assert.IsTrue(restoredReadState.MarkRead);

        var fork = new ForkThreadRequest
        {
            ThreadId = "thread-fork-round-trip",
            CreateLinkedFork = true,
            ListLinkedForks = true,
            Cursor = "fork-cursor-round-trip",
        };
        ForkThreadRequest restoredFork = await extensionRpc.InvokeWithParameterObjectAsync<ForkThreadRequest>(
            "test/echoFork", fork, CancellationToken.None);
        Assert.AreEqual(fork.ThreadId, restoredFork.ThreadId);
        Assert.IsTrue(restoredFork.CreateLinkedFork);
        Assert.IsTrue(restoredFork.ListLinkedForks);
        Assert.AreEqual(fork.Cursor, restoredFork.Cursor);

        var switchWorkspace = new SwitchWorkspaceRequest
        {
            SessionId = "session-round-trip",
            AccountId = "account-round-trip",
            UserConfirmed = true,
        };
        SwitchWorkspaceRequest restoredWorkspace = await extensionRpc.InvokeWithParameterObjectAsync<SwitchWorkspaceRequest>(
            "test/echoWorkspaceSwitch", switchWorkspace, CancellationToken.None);
        Assert.AreEqual(switchWorkspace.SessionId, restoredWorkspace.SessionId);
        Assert.AreEqual(switchWorkspace.AccountId, restoredWorkspace.AccountId);
        Assert.IsTrue(restoredWorkspace.UserConfirmed);

        var listScopes = new GetThreadListScopesRequest
        {
            StatePartitionFingerprint = "partition-list-scopes-round-trip",
            OwnerGeneration = 67,
            ConnectionGeneration = 71,
        };
        GetThreadListScopesRequest restoredListScopes = await extensionRpc.InvokeWithParameterObjectAsync<GetThreadListScopesRequest>(
            "test/echoThreadListScopes", listScopes, CancellationToken.None);
        Assert.AreEqual(listScopes.StatePartitionFingerprint, restoredListScopes.StatePartitionFingerprint);
        Assert.AreEqual(listScopes.OwnerGeneration, restoredListScopes.OwnerGeneration);
        Assert.AreEqual(listScopes.ConnectionGeneration, restoredListScopes.ConnectionGeneration);
        Assert.AreEqual(10, echo.CallCount);

    }

    [TestMethod]
    public async Task ThreadListRequestsAttachedThreadsForCompleteForkDiscovery()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.171.0" }),
                "thread/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { id = "child", name = "Saved child conversation", preview = "Opening prompt", attachedToThreadId = "parent" },
                        new { id = "independent-fork", forkedFromId = "other-thread" },
                    },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadPage page = await service.ListThreadsAsync(
            cursor: null,
            workingDirectories: null,
            archived: false,
            searchTerm: null,
            sectionId: null,
            includeAttachedThreads: true,
            CancellationToken.None);

        Assert.IsTrue(ParametersFor(connection, "thread/list").GetProperty("includeAttachedThreads").GetBoolean());
        Assert.AreEqual("parent", page.Threads.Single(thread => thread.Id == "child").LinkedParentThreadId);
        Assert.AreEqual("Saved child conversation", page.Threads.Single(thread => thread.Id == "child").Name);
        Assert.IsNull(page.Threads.Single(thread => thread.Id == "independent-fork").Name);
        Assert.IsNull(page.Threads.Single(thread => thread.Id == "independent-fork").LinkedParentThreadId);
    }

    [TestMethod]
    public async Task ThreadListDoesNotSilentlyIgnoreUnsupportedAttachedThreadRequests()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.171.0" })
                : JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: false), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => service.ListThreadsAsync(
            cursor: null,
            workingDirectories: null,
            archived: false,
            searchTerm: null,
            sectionId: null,
            includeAttachedThreads: true,
            CancellationToken.None));

        Assert.IsFalse(connection.Requests.Any(static request => request.Method == "thread/list"),
            "A requested complete attached-thread scan must fail closed when the API flag cannot be sent.");
    }

    [TestMethod]
    public async Task ThreadArchiveDoesNotRequireDeleteConfirmationAndSendsMutationOnce()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadMutationResult result = await service.ArchiveThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1" }, CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/archive"), "A mutation is sent once and never retried.");
    }

    [TestMethod]
    public async Task ThreadDeleteAndRevertRequireConfirmationAndPolicyApproval()
    {
        var connection = new RecordingConnection();
        await using var service = new CodexSessionService(
            new DenyThreadMutationPolicy(), new SecretRedactor(), null, null, null, new NullSkillCatalogStore());
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = false }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", BeforeTurnId = "turn-1", UserConfirmed = false }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", BeforeTurnId = "turn-1", UserConfirmed = true }, CancellationToken.None));

        Assert.IsFalse(connection.Requests.Any(item => item.Method is "thread/delete" or "thread/revert"));

        var approvedConnection = new RecordingConnection();
        await using var approvedService = CreateService();
        await approvedService.InitializeAsync(approvedConnection, Options(), CancellationToken.None);
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => approvedService.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = false }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => approvedService.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", BeforeTurnId = "turn-1", UserConfirmed = false }, CancellationToken.None));
        Assert.IsFalse(approvedConnection.Requests.Any(item => item.Method is "thread/delete" or "thread/revert"));

        ThreadMutationResult delete = await approvedService.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None);
        ThreadMutationResult revert = await approvedService.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", BeforeTurnId = "turn-1", UserConfirmed = true }, CancellationToken.None);
        Assert.IsTrue(delete.Succeeded);
        Assert.IsTrue(revert.Succeeded);
        Assert.AreEqual(1, approvedConnection.Requests.Count(item => item.Method == "thread/delete"));
        Assert.AreEqual(1, approvedConnection.Requests.Count(item => item.Method == "thread/revert"));
    }

    [TestMethod]
    public async Task ThreadMutationReturnsUnknownWhenTransportFailsAfterDispatch()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "thread/delete"
                ? Task.FromException<JsonElement>(new JsonRpcConnectionClosedException("connection closed after dispatch"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadMutationResult result = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.IsTrue(result.OutcomeUnknown);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    [DataRow("disposed")]
    [DataRow("invalid-operation")]
    public async Task ThreadMutationReturnsUnknownWhenTransportThrowsAfterRecordingDispatch(string failureKind)
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "thread/delete"
                ? Task.FromException<JsonElement>(failureKind switch
                {
                    "disposed" => new ObjectDisposedException("recording-connection"),
                    "invalid-operation" => new InvalidOperationException("transport failed after dispatch"),
                    _ => throw new AssertFailedException($"Unexpected failure kind '{failureKind}'."),
                })
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadMutationResult result = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-recorded-dispatch", UserConfirmed = true }, CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.IsTrue(result.OutcomeUnknown);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task ThreadMutationPreflightFailureReleasesReservationForRetry()
    {
        int idleCheckCount = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "thread/turns/list"
                && Interlocked.Increment(ref idleCheckCount) == 1
                    ? Task.FromException<JsonElement>(new IOException("preflight transport failed"))
                    : Task.FromResult(method == "thread/turns/list"
                        ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                        : JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-retry", UserConfirmed = true }, CancellationToken.None));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/delete"));

        ThreadMutationResult retry = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-retry", UserConfirmed = true }, CancellationToken.None);

        Assert.IsTrue(retry.Succeeded);
        Assert.AreEqual(2, connection.Requests.Count(item => item.Method == "thread/turns/list"));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task RevertPreflightCancellationRemainsCancellationAndDoesNotDispatchMutation()
    {
        var preflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, cancellationToken) =>
            {
                if (method == "thread/turns/list")
                {
                    preflightStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        Task<ThreadMutationResult> revert = service.RevertThreadAsync(
            new ThreadMutationRequest
            {
                ThreadId = "thread-cancel-preflight",
                BeforeTurnId = "turn-1",
                UserConfirmed = true,
            }, cancellation.Token);
        await preflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await revert);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/turns/list"));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/revert"));
    }

    [TestMethod]
    public async Task ThreadArchiveAndUnarchiveDoNotRequireDeleteConfirmation()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadMutationResult archive = await service.ArchiveThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-archive" }, CancellationToken.None);
        ThreadMutationResult unarchive = await service.UnarchiveThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-archive" }, CancellationToken.None);

        Assert.IsTrue(archive.Succeeded);
        Assert.IsTrue(unarchive.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/archive"));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/unarchive"));
    }

    [TestMethod]
    public async Task ThreadMutationsAndSearchRequireReadyLocalGatewayCredential()
    {
        var connection = new RecordingConnection
        {
            GatewayOAuthReadResponse = JsonSerializer.SerializeToElement(new
            {
                providerId = "test-provider",
                providerName = "Test provider",
                required = true,
                status = "notReady",
            }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.ArchiveThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1" }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.UnarchiveThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1" }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.RevertThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", BeforeTurnId = "turn-1", UserConfirmed = true }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None));

        Assert.IsFalse(connection.Requests.Any(item => item.Method is
            "thread/archive" or "thread/unarchive" or "thread/delete" or "thread/revert" or "thread/search" or "thread/search/stream"));
    }

    [TestMethod]
    public async Task ThreadDeleteIsAllowedAfterProviderScopedGatewayOAuthReadSaysNotRequired()
    {
        var connection = new RecordingConnection();
        connection.GatewayOAuthReadHandler = (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            providerId = "test-provider",
            providerName = "Test provider",
            required = false,
            status = (string?)null,
        }));
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        _ = await service.ReadGatewayOAuthAsync("test-provider", CancellationToken.None);
        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-provider-delete", UserConfirmed = true },
            CancellationToken.None);

        Assert.IsTrue(deletion.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(static request => request.Method == "thread/delete"),
            "A successful provider-scoped read with required=false must allow the delete request to reach the app server.");
    }

    [TestMethod]
    public async Task ThreadDeleteIsBlockedWhenProviderScopedGatewayOAuthReadFails()
    {
        var connection = new RecordingConnection();
        connection.GatewayOAuthReadHandler = (parameters, _) =>
        {
            JsonElement request = JsonSerializer.SerializeToElement(parameters);
            bool isSelectedProvider = request.ValueKind == JsonValueKind.Object
                && request.TryGetProperty("modelProvider", out JsonElement provider)
                && provider.GetString() == "test-provider";
            return isSelectedProvider
                ? Task.FromException<JsonElement>(new JsonRpcRemoteException(-32000, "status read failed"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    providerId = "default-provider",
                    providerName = "Default provider",
                    required = false,
                    status = (string?)null,
                }));
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        InteractionAuthStatus status = await service.ReadGatewayOAuthAsync("test-provider", CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Unavailable, status.State);
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-provider-delete", UserConfirmed = true },
            CancellationToken.None));

        Assert.IsFalse(connection.Requests.Any(static request => request.Method == "thread/delete"),
            "A failed OAuth status read must keep the mutation from reaching the app server.");
    }

    [TestMethod]
    public async Task ThreadMutationBecomingStaleAfterDispatchReturnsUnknownOutcome()
    {
        var replacement = new RecordingConnection();
        CodexSessionService? service = null;
        var connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, _) =>
            {
                if (method == "thread/delete")
                {
                    await service!.InitializeAsync(replacement, Options(), CancellationToken.None);
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using (service = CreateService())
        {
            await service.InitializeAsync(connection, Options(), CancellationToken.None);

            ThreadMutationResult result = await service.DeleteThreadAsync(
                new ThreadMutationRequest { ThreadId = "thread-stale-delete", UserConfirmed = true }, CancellationToken.None);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.OutcomeUnknown);
        }
    }

    [TestMethod]
    public async Task ThreadHistoryNotificationSubscriberFailureDoesNotBlockOtherSubscribers()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        int successfulSubscriberCalls = 0;
        service.ThreadHistoryChanged += (_, _) => Task.FromException(new InvalidOperationException("test subscriber failure"));
        service.ThreadHistoryChanged += (_, _) =>
        {
            successfulSubscriberCalls++;
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("thread/deleted", new { threadId = "thread-notification" });

        Assert.AreEqual(1, successfulSubscriberCalls);
    }
    [TestMethod]
    public async Task ThreadDeleteIsBlockedWhileItsTurnIsRunning()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("thread-1", CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "thread-1", turn = new { id = "turn-1" } });

        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None));
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task LateTurnStartedAfterCompletionDoesNotKeepThreadBusy()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/turns/list" => JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var turn = new { threadId = "thread-late-start", turn = new { id = "turn-completed" } };

        await connection.EmitNotificationAsync("turn/started", turn);
        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-late-start", turn = new { id = "turn-completed" } });
        await connection.EmitNotificationAsync("turn/started", turn);

        ThreadMutationResult result = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-late-start", UserConfirmed = true }, CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task ThreadDeleteOnlyUsesTheTargetThreadTurnState()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "active-thread" } }),
                "thread/turns/list" => JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("active-thread", CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "active-thread", turn = new { id = "active-turn" } });

        ThreadMutationResult result = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "idle-thread", UserConfirmed = true }, CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/turns/list"));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task ThreadDeleteReservationPreventsStartingATurnOnTheSameThread()
    {
        var preflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, cancellationToken) =>
            {
                if (method == "thread/turns/list")
                {
                    preflightStarted.TrySetResult();
                    await releasePreflight.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    return JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<ThreadMutationResult> deletion = service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true }, CancellationToken.None);
        await preflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartTurnAsync(
            DefaultModeTurn("default"), CancellationToken.None));
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "turn/start"));

        releasePreflight.TrySetResult();
        ThreadMutationResult result = await deletion;
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task ThreadSearch171StreamsOnlyMatchingRequestPartialsAndReturnsAuthoritativeFinalPage()
    {
        const string requestId = "a8db303c852145c99822c70c8d5d10a1";
        RecordingConnection? connection = null;
        connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, _) =>
            {
                if (method == "thread/search/stream")
                {
                    await connection!.EmitNotificationAsync("thread/search/partial", new
                    {
                        requestId,
                        data = new[] { new { thread = new { id = "provisional" }, snippet = "provisional" } },
                    });
                    await connection.EmitNotificationAsync("thread/search/partial", new
                    {
                        requestId = "stale-search",
                        data = new[] { new { thread = new { id = "stale" }, snippet = "stale" } },
                    });
                    return JsonSerializer.SerializeToElement(new
                    {
                        data = new[] { new { thread = new { id = "authoritative" }, snippet = "final" } },
                        nextCursor = (string?)null,
                    });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        var partials = new List<ThreadSearchPartialEvent>();
        service.ThreadSearchPartial += (value, _) =>
        {
            partials.Add(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadSearchResult result = await service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = requestId }, CancellationToken.None);

        Assert.AreEqual(1, partials.Count);
        Assert.AreEqual(requestId, partials[0].RequestId);
        Assert.AreEqual("provisional", partials[0].Results.Single().Thread.Id);
        Assert.AreEqual("authoritative", result.Results.Single().Thread.Id);
        Assert.AreEqual("thread/search/stream", connection.Requests.Single(item => item.Method == "thread/search/stream").Method);
        Assert.AreEqual(requestId, connection.LastCorrelatedRequestId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "another", RequestId = requestId }, CancellationToken.None));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/search/stream"));
    }

    [TestMethod]
    public async Task ThreadSearchUsesStableSingleResponseMethodForCompatibleCli170()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method switch
            {
                "initialize" => Task.FromResult(JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.170.0" })),
                "thread/search" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new
                        {
                            thread = new
                            {
                                id = "stable-result",
                                attachedToThreadId = (string?)"parent-thread",
                                forkedFromId = (string?)null,
                                archived = true,
                            },
                            snippet = "stable",
                        },
                        new
                        {
                            thread = new
                            {
                                id = "legacy-fork-result",
                                attachedToThreadId = (string?)null,
                                forkedFromId = (string?)"legacy-parent-thread",
                                archived = false,
                            },
                            snippet = "legacy fork",
                        },
                    },
                    nextCursor = "search-next-page",
                })),
                _ => Task.FromResult(JsonSerializer.SerializeToElement(new { })),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadSearchResult result = await service.SearchThreadsAsync(
            new ThreadSearchRequest
            {
                SearchTerm = "needle",
                Archived = true,
                Cursor = "search-current-page",
                RequestId = Guid.NewGuid().ToString("N"),
            }, CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/search"));
        Assert.AreEqual(2, result.Results.Count);
        ThreadSearchHit stableResult = result.Results.Single(static hit => hit.Thread.Id == "stable-result");
        Assert.AreEqual("parent-thread", stableResult.Thread.LinkedParentThreadId);
        Assert.IsTrue(stableResult.Thread.Archived);
        ThreadSearchHit legacyForkResult = result.Results.Single(static hit => hit.Thread.Id == "legacy-fork-result");
        Assert.IsNull(legacyForkResult.Thread.LinkedParentThreadId,
            "Only attachedToThreadId represents a linked fork; forkedFromId is historical metadata.");
        Assert.AreEqual("search-next-page", result.NextCursor);
        JsonElement searchParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == "thread/search").Parameters);
        Assert.IsTrue(searchParameters.GetProperty("archived").GetBoolean());
        Assert.AreEqual("search-current-page", searchParameters.GetProperty("cursor").GetString());
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/search/stream"));
    }

    [TestMethod]
    public async Task ThreadSearchBoundsTheAuthoritativeResultPage()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                data = Enumerable.Range(0, 100)
                    .Select(index => new { thread = new { id = $"thread-{index}" }, snippet = "match" })
                    .ToArray(),
            })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadSearchResult result = await service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None);

        Assert.AreEqual(50, result.Results.Count);
    }

    [TestMethod]
    public async Task ThreadSearchCancellationSendsCorrelatedCancelOnTheSameConnection()
    {
        const string requestId = "9b67a9d0246640269cb701ec2d9a790c";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelTokenWasCanceled = true;
        RecordingConnection connection = null!;
        connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, token) =>
            {
                if (method == "thread/search/stream")
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                else if (method == "thread/search/stream/cancel")
                {
                    cancelTokenWasCanceled = token.IsCancellationRequested;
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<ThreadSearchResult> search = service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = requestId }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await search);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/search/stream"));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/search/stream/cancel"));
        Assert.IsFalse(cancelTokenWasCanceled, "The cancellation request must use an independent, non-canceled token.");
        Assert.AreEqual(requestId, JsonDocument.Parse(JsonSerializer.Serialize(connection.Requests.Single(item => item.Method == "thread/search/stream/cancel").Parameters)).RootElement.GetProperty("requestId").GetString());
    }

    [TestMethod]
    public async Task ThreadSearchDoesNotCancelStreamAfterRemoteFailure()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "thread/search/stream"
                ? throw new JsonRpcRemoteException(-32000, "search failed")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None));

        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/search/stream/cancel"));
    }
    [TestMethod]
    public async Task ThreadSearchTimeoutSendsCancelAndUnsubscribesPartials()
    {
        const string requestId = "8b00ec166b7f4becb9cfa11f75cc8aa7";
        RecordingConnection? connection = null;
        connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, _) =>
            {
                if (method == "thread/search/stream")
                {
                    await connection!.EmitNotificationAsync("thread/search/partial", new
                    {
                        requestId,
                        data = new[] { new { thread = new { id = "before-timeout" }, snippet = "partial" } },
                    });
                    throw new TimeoutException("The correlated search request timed out.");
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        int partialCount = 0;
        service.ThreadSearchPartial += (_, _) =>
        {
            partialCount++;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = requestId }, CancellationToken.None));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/search/stream/cancel"));
        Assert.AreEqual(1, partialCount, "The partial published before timeout should be delivered once.");
        await connection.EmitNotificationAsync("thread/search/partial", new
        {
            requestId,
            data = new[] { new { thread = new { id = "after-timeout" }, snippet = "late" } },
        });
        Assert.AreEqual(1, partialCount, "Timeout cleanup must detach the partial handler.");
    }
    [TestMethod]
    public async Task ThreadSearchReportsUnsupportedWhenExperimentalApiWasNotNegotiated()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: false), CancellationToken.None);

        ThreadSearchResult result = await service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.IsFalse(connection.Requests.Any(item => item.Method is "thread/search" or "thread/search/stream"));
    }

    [TestMethod]
    public async Task ThreadSearchReportsUnsupportedOnlyForMethodNotFound()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method is "thread/search" or "thread/search/stream"
                ? Task.FromException<JsonElement>(new JsonRpcRemoteException(-32601, "The requested search method is unavailable."))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadSearchResult result = await service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method is "thread/search" or "thread/search/stream"));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/search/stream/cancel"));
    }

    [TestMethod]
    public async Task ThreadSearchDoesNotTreatOtherRemoteErrorsAsUnsupported()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method is "thread/search" or "thread/search/stream"
                ? Task.FromException<JsonElement>(new JsonRpcRemoteException(-32602, "Invalid search request."))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "needle", RequestId = Guid.NewGuid().ToString("N") }, CancellationToken.None));
    }

    [TestMethod]
    public async Task ThreadSectionsArePagedAndSectionMetadataIsReadFromThread()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, parameters) => method switch
            {
                "threadSection/list" when JsonSerializer.SerializeToElement(parameters).GetProperty("cursor").ValueKind == JsonValueKind.Null
                    => JsonSerializer.SerializeToElement(new { data = new[] { new { id = "section-1", name = "Inbox" } }, nextCursor = "next" }),
                "threadSection/list" => JsonSerializer.SerializeToElement(new { data = new[] { new { id = "section-2", name = "Done" } }, nextCursor = (string?)null }),
                "thread/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = "thread-1", section = new { id = "section-1", name = "Inbox" } } },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSectionsResult sections = await service.ListThreadSectionsAsync(CancellationToken.None);
        ThreadPage page = await service.ListThreadsAsync(null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "section-1", "section-2" }, sections.Sections.Select(item => item.Id).ToArray());
        Assert.AreEqual(2, connection.Requests.Count(item => item.Method == "threadSection/list"));
        JsonElement secondPageParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Where(item => item.Method == "threadSection/list").ElementAt(1).Parameters);
        Assert.AreEqual("next", secondPageParameters.GetProperty("cursor").GetString());
        Assert.AreEqual("section-1", page.Threads.Single().SectionId);
        Assert.AreEqual("Inbox", page.Threads.Single().SectionName);
    }

    [TestMethod]
    public async Task ThreadSectionsRejectAnOversizedNextCursor()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "threadSection/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = Array.Empty<object>(),
                    nextCursor = new string('c', 4097),
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.ListThreadSectionsAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ThreadListRejectsOversizedSectionAndSearchParameters()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/list"
                ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = (string?)null })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ListThreadsAsync(
            null, null, false, new string('s', 513), null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ListThreadsAsync(
            null, null, false, null, new string('s', 257), CancellationToken.None));
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "thread/list"));
        await service.ListThreadsAsync(null, null, false, new string('s', 512), new string('s', 256), CancellationToken.None);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/list"));
    }

    [TestMethod]
    public async Task ThreadHistoryNotificationsBoundThreadAndSectionIds()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        ThreadHistoryChangedEvent? observed = null;
        service.ThreadHistoryChanged += (value, _) =>
        {
            observed = value;
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("thread/section/changed", new
        {
            threadId = new string('t', 257),
            sectionId = "section-1",
        });
        Assert.IsNull(observed);

        await connection.EmitNotificationAsync("thread/section/changed", new
        {
            threadId = "thread-1",
            sectionId = new string('s', 257),
        });
        Assert.AreEqual("thread-1", observed?.ThreadId);
        Assert.IsNull(observed?.SectionId);

        string maximumThreadId = new('t', 256);
        string maximumSectionId = new('s', 256);
        await connection.EmitNotificationAsync("thread/section/changed", new
        {
            threadId = maximumThreadId,
            sectionId = maximumSectionId,
        });
        Assert.AreEqual(maximumThreadId, observed?.ThreadId);
        Assert.AreEqual(maximumSectionId, observed?.SectionId);
    }
    [TestMethod]
    public async Task ThreadDeletePreservesSanitizedServerRejectionWithoutRetry()
    {
        string serverMessage = $"Delete blocked token=secret {new string('x', 1200)}";
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "thread/delete"
                ? Task.FromException<JsonElement>(new JsonRpcRemoteException(-32600, serverMessage))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadMutationResult result = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-parent", UserConfirmed = true }, CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(result.Message!.Contains("secret", StringComparison.Ordinal));
        StringAssert.Contains(result.Message, "Delete blocked");
        Assert.IsTrue(result.Message.Length <= 1024);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }
    private sealed class ThreadRequestContractEcho
    {
        public int CallCount { get; private set; }

        [JsonRpcMethod("test/echoThreadMutation", UseSingleObjectParameterDeserialization = true)]
        public ThreadMutationRequest EchoMutation(ThreadMutationRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoThreadSearch", UseSingleObjectParameterDeserialization = true)]
        public ThreadSearchRequest EchoSearch(ThreadSearchRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoListThreads", UseSingleObjectParameterDeserialization = true)]
        public ListThreadsRequest EchoListThreads(ListThreadsRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoStartTurn", UseSingleObjectParameterDeserialization = true)]
        public StartTurnRequest EchoStartTurn(StartTurnRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoSteerTurn", UseSingleObjectParameterDeserialization = true)]
        public SteerTurnRequest EchoSteerTurn(SteerTurnRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoInterruptTurn", UseSingleObjectParameterDeserialization = true)]
        public InterruptTurnRequest EchoInterruptTurn(InterruptTurnRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoReadState", UseSingleObjectParameterDeserialization = true)]
        public UpdateThreadReadStateRequest EchoReadState(UpdateThreadReadStateRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoFork", UseSingleObjectParameterDeserialization = true)]
        public ForkThreadRequest EchoFork(ForkThreadRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoWorkspaceSwitch", UseSingleObjectParameterDeserialization = true)]
        public SwitchWorkspaceRequest EchoWorkspaceSwitch(SwitchWorkspaceRequest request)
        {
            CallCount++;
            return request;
        }

        [JsonRpcMethod("test/echoThreadListScopes", UseSingleObjectParameterDeserialization = true)]
        public GetThreadListScopesRequest EchoThreadListScopes(GetThreadListScopesRequest request)
        {
            CallCount++;
            return request;
        }

    }
    private sealed class DenyThreadMutationPolicy : IApprovalPolicyEngine
    {
        public ApprovalPolicyResult EvaluateCommand(string? command, string? cwd, string workspaceRoot, string? networkHost, int? networkPort)
            => new(ApprovalRiskCategory.ReadOnly, "test-command", false, null);

        public ApprovalPolicyResult EvaluateFile(string? path, string workspaceRoot)
            => new(ApprovalRiskCategory.ReadOnly, "test-file", false, null);

        public ApprovalPolicyResult EvaluateThreadMutation(string? threadId, string? action)
            => new(ApprovalRiskCategory.Destructive, "denied-thread-mutation", true, "Thread mutation denied by test policy.");
    }
}
