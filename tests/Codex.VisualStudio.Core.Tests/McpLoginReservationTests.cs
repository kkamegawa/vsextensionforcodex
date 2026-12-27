using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task McpLoginRejectsDuplicateAndTurnWhileLoginIsStarting()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "mcpServer/oauth/login")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        Task<McpOAuthLoginStatus> login = service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartReviewAsync(
            InlineReviewRequest(), CancellationToken.None));

        response.TrySetResult(JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" }));
        McpOAuthLoginStatus result = await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(InteractionAuthState.LoginPending, result.State);
        Assert.IsNotNull(result.OpenAuthorizationActionId);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "turn/start"));
    }

    [TestMethod]
    public async Task McpLoginRejectsWhileTurnStartIsPendingAndWhileTurnIsActive()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "turn/start")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<string> turn = service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-2", Text = "second" }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "turn/start"));
        response.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }));
        await turn.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task CanceledDispatchedTurnBlocksMcpLoginUntilCompletionIsObserved()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, token) =>
            {
                if (method == "turn/start")
                {
                    started.TrySetResult();
                    return response.Task.WaitAsync(token);
                }

                return Task.FromResult(method == "mcpServer/oauth/login"
                    ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                    : McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<string> turn = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await turn);

        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "turn-1" } });
        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.LoginPending, result.State);
    }

    [TestMethod]
    public async Task CanceledTurnStartAfterCompletionDoesNotRestoreUnconfirmedState()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, token) =>
            {
                if (method == "turn/start")
                {
                    started.TrySetResult();
                    return response.Task.WaitAsync(token);
                }

                return Task.FromResult(method == "mcpServer/oauth/login"
                    ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                    : McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<string> turn = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "turn-1" } });
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await turn);

        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);

        Assert.AreEqual(InteractionAuthState.LoginPending, login.State);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task CanceledTurnStartIgnoresCompletionForPreviouslyKnownTurn()
    {
        int startCount = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, token) =>
            {
                if (method == "turn/start")
                {
                    if (Interlocked.Increment(ref startCount) == 1)
                    {
                        return Task.FromResult(JsonSerializer.SerializeToElement(new { turn = new { id = "old-turn" } }));
                    }

                    started.TrySetResult();
                    return response.Task.WaitAsync(token);
                }

                return Task.FromResult(method == "mcpServer/oauth/login"
                    ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                    : McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "previous" }, CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "thread-1", turn = new { id = "old-turn" } });
        using var cancellation = new CancellationTokenSource();
        Task<string> turn = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "old-turn" } });
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await turn);

        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "new-turn" } });
        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);

        Assert.AreEqual(InteractionAuthState.LoginPending, login.State);
    }

    [TestMethod]
    public async Task CanceledTurnStartDoesNotTreatPriorUnconfirmedCompletionAsCurrent()
    {
        int startCount = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, token) =>
            {
                if (method == "turn/start")
                {
                    if (Interlocked.Increment(ref startCount) == 1)
                    {
                        return Task.FromException<JsonElement>(new TaskCanceledException("first start timed out"));
                    }

                    started.TrySetResult();
                    return secondResponse.Task.WaitAsync(token);
                }

                return Task.FromResult(method == "mcpServer/oauth/login"
                    ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                    : McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await Assert.ThrowsExactlyAsync<TurnStartOutcomeUnknownException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "first" }, CancellationToken.None));

        using var cancellation = new CancellationTokenSource();
        Task<string> secondTurn = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "second" }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "first-turn" } });
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await secondTurn);

        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1", turn = new { id = "second-turn" } });
        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);

        Assert.AreEqual(InteractionAuthState.LoginPending, login.State);
    }

    [TestMethod]
    public async Task InteractionAuthSnapshotsHaveIncreasingRevisions()
    {
        await using var service = CreateService();
        await service.InitializeAsync(new RecordingConnection { Handler = (method, _) => McpLoginFixtureResponse(method) }, Options(), CancellationToken.None);
        InteractionAuthStatus first = await service.ReadGatewayOAuthAsync(CancellationToken.None);
        InteractionAuthStatus second = await service.ReadGatewayOAuthAsync(CancellationToken.None);
        Assert.IsTrue(first.SnapshotRevision > 0);
        Assert.IsTrue(second.SnapshotRevision > first.SnapshotRevision);
    }

    [TestMethod]
    public async Task RejectedTurnDoesNotLeaveUnconfirmedTurnBlockingMcpLogin()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method switch
            {
                "turn/start" => Task.FromException<JsonElement>(new JsonRpcRemoteException(-32603, "rejected")),
                "mcpServer/oauth/login" => Task.FromResult(JsonSerializer.SerializeToElement(
                    new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })),
                _ => Task.FromResult(McpLoginFixtureResponse(method)),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None));

        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.LoginPending, result.State);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task DismissedLoginDispatchStillBlocksTurnUntilRequestFinishes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "mcpServer/oauth/login")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<McpOAuthLoginStatus> login = service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        InteractionAuthStatus snapshot = await service.ReadGatewayOAuthAsync(CancellationToken.None);
        string operationId = snapshot.McpServers.Single(server => server.ServerName == "docs").OperationId!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(operationId));
        await service.DismissMcpOAuthLoginAsync(new DismissMcpOAuthLoginRequest { OperationId = operationId }, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None));
        response.TrySetResult(JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" }));
        McpOAuthLoginStatus result = await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(result.OpenAuthorizationActionId);
        Assert.AreNotEqual(InteractionAuthState.LoginPending, result.State);
    }

    [TestMethod]
    public async Task McpLoginReturnsStatusWhenPublicationFails()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "mcpServer/oauth/login"
                ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                : McpLoginFixtureResponse(method)),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        service.InteractionAuthStatusChanged += (_, _) => throw new InvalidOperationException("notification failed");
        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.LoginPending, result.State);
        Assert.IsNotNull(result.OpenAuthorizationActionId);
    }

    [TestMethod]
    public async Task McpLoginEarlyCompletionReturnsFinalStatusWhenPublicationFails()
    {
        var connection = new RecordingConnection();
        connection.AsyncHandler = async (method, _, _) =>
            {
                if (method == "mcpServer/oauth/login")
                {
                    await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
                    {
                        name = "docs", threadId = "thread-1", environmentId = "env-a", loginId = "login-a", success = false,
                    });
                    return JsonSerializer.SerializeToElement(new
                    {
                        loginId = "login-a", authorizationUrl = "https://login.example.test/a",
                    });
                }

                return McpLoginFixtureResponse(method);
            };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        service.InteractionAuthStatusChanged += (status, _) => status.McpServers.Any(server => server.State == InteractionAuthState.Failed)
            ? throw new InvalidOperationException("notification failed")
            : Task.CompletedTask;

        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);

        Assert.AreEqual(InteractionAuthState.Failed, result.State);
    }

    [TestMethod]
    public async Task McpLoginReportsUnknownOutcomeAfterTransportFailure()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "mcpServer/oauth/login"
                ? Task.FromException<JsonElement>(new IOException("response lost"))
                : Task.FromResult(McpLoginFixtureResponse(method)),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Unavailable, result.State);
        Assert.IsNull(result.OpenAuthorizationActionId);
        StringAssert.Contains(result.Message ?? string.Empty, "unknown");
    }

    [TestMethod]
    public async Task McpLoginPublishesFailureWhenAuthorizationUrlIsInvalid()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "mcpServer/oauth/login"
                ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "file:///invalid" })
                : McpLoginFixtureResponse(method)),
        };
        await using var service = CreateService();
        InteractionAuthStatus? published = null;
        service.InteractionAuthStatusChanged += (status, _) =>
        {
            published = status;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus result = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);

        Assert.AreEqual(InteractionAuthState.Failed, result.State);
        Assert.IsNull(result.OpenAuthorizationActionId);
        Assert.IsNotNull(published);
        McpServerAuthStatus failed = published.McpServers.Single(server => server.ServerName == "docs");
        Assert.AreEqual(InteractionAuthState.Failed, failed.State);
        Assert.IsNull(failed.OpenAuthorizationActionId);
    }

    [TestMethod]
    public async Task McpLoginExpiresAfterTenMinutesAndLateResponseCannotRestoreLink()
    {
        var clock = new ManualMcpTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "mcpServer/oauth/login")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        await using var service = new CodexSessionService(
            new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor(), null, null, clock);
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        Task<McpOAuthLoginStatus> login = service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMinutes(6));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(4));
        response.TrySetResult(JsonSerializer.SerializeToElement(new { loginId = "old", authorizationUrl = "https://login.example.test/old" }));
        McpOAuthLoginStatus expired = await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(InteractionAuthState.Unavailable, expired.State);
        Assert.IsNull(expired.OpenAuthorizationActionId);
        await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-1", loginId = "old", success = true,
        });
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task McpLoginCancelRevokesLinkAndRetryChecksStatusBeforeCallingCli()
    {
        string runtimeStatus = "authenticationRequired";
        int loginCount = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "mcpServerStatus/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { name = "docs", environmentId = "env-a", runtimeStatus, authStatus = "notLoggedIn" } },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
            AsyncHandler = (method, _, _) =>
            {
                if (method == "mcpServer/oauth/login")
                {
                    int attempt = Interlocked.Increment(ref loginCount);
                    if (attempt == 2)
                    {
                        throw new JsonRpcRemoteException(-32603, "OAuth listener address already in use");
                    }

                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        loginId = $"login-{attempt}", authorizationUrl = "https://login.example.test/a",
                    }));
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        // The asynchronous handler must also serve inventory requests.
        connection.AsyncHandler = (method, _, _) =>
        {
            if (method == "mcpServerStatus/list")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { name = "docs", environmentId = "env-a", runtimeStatus, authStatus = "notLoggedIn" } },
                    nextCursor = (string?)null,
                }));
            }

            if (method == "mcpServer/oauth/login")
            {
                int attempt = Interlocked.Increment(ref loginCount);
                if (attempt == 2)
                {
                    throw new JsonRpcRemoteException(-32603, "OAuth listener address already in use");
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    loginId = $"login-{attempt}", authorizationUrl = "https://login.example.test/a",
                }));
            }

            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        };
        await using var service = new CodexSessionService(
            new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor(), null, null, null, null, _ => { });
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        McpOAuthLoginStatus first = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        Assert.IsNotNull(first.OpenAuthorizationActionId);
        await service.DismissMcpOAuthLoginAsync(new DismissMcpOAuthLoginRequest { OperationId = first.OperationId }, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.OpenAuthorizationUrlAsync(
            new OpenAuthorizationUrlRequest { ActionId = first.OpenAuthorizationActionId! }, CancellationToken.None));

        runtimeStatus = "connected";
        McpOAuthLoginStatus connected = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Authenticated, connected.State);
        Assert.AreEqual(1, loginCount);

        runtimeStatus = "authenticationRequired";
        McpOAuthLoginStatus busy = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Failed, busy.State);
        StringAssert.Contains(busy.Message!, "listener is busy");
        Assert.AreEqual(2, loginCount);

        McpOAuthLoginStatus retry = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.LoginPending, retry.State);
        Assert.AreEqual(3, loginCount);
        await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-1", loginId = "login-1", success = true,
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await service.OpenAuthorizationUrlAsync(new OpenAuthorizationUrlRequest { ActionId = retry.OpenAuthorizationActionId! }, CancellationToken.None);
    }

    [TestMethod]
    public async Task McpLoginBlocksNewThreadReviewBeforeReviewDispatch()
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(
            connection, ReviewThreadResponse("thread-review"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.AsyncHandler = (method, parameters, _) =>
        {
            if (method == "mcpServer/oauth/login")
            {
                started.TrySetResult();
                return response.Task;
            }

            return Task.FromResult(method == "mcpServerStatus/list"
                ? McpLoginFixtureResponse(method) : connection.Handler(method, parameters));
        };
        Task<McpOAuthLoginStatus> login = service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-source", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        StartReviewResult review = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);
        Assert.AreNotEqual(ReviewStartOutcome.Started, review.Outcome);
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "review/start"));

        response.TrySetResult(JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" }));
        await login.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task McpLoginDoesNotDispatchToReconnectedOwnerAfterStatusRead()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "mcpServerStatus/list")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(McpLoginFixtureResponse(method));
            },
        };
        var current = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(previous, Options(), CancellationToken.None);
        Task<McpOAuthLoginStatus> login = service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.InitializeAsync(current, Options(), CancellationToken.None);
        response.TrySetResult(McpLoginFixtureResponse("mcpServerStatus/list"));
        await Assert.ThrowsExactlyAsync<JsonRpcConnectionClosedException>(() => login);
        Assert.IsFalse(previous.Requests.Any(item => item.Method == "mcpServer/oauth/login"));
        Assert.IsFalse(current.Requests.Any(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task McpLoginKeepsLinkAcrossStatusUpdatesAndAllowsBrowserRetry()
    {
        int opens = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "mcpServer/oauth/login"
                ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                : McpLoginFixtureResponse(method)),
        };
        await using var service = new CodexSessionService(
            new ApprovalPolicyEngine(new PathAccessPolicy()), new SecretRedactor(), null, null, null, null,
            _ => { if (Interlocked.Increment(ref opens) == 1) { throw new InvalidOperationException(); } });
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", threadId = "thread-1", environmentId = "env-a", status = "failed", failureReason = "reauthenticationRequired",
        });
        _ = await service.ListMcpServersAsync(new ListMcpServersRequest { ThreadId = "thread-1" }, CancellationToken.None);
        var open = new OpenAuthorizationUrlRequest { ActionId = login.OpenAuthorizationActionId! };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.OpenAuthorizationUrlAsync(open, CancellationToken.None));
        await service.OpenAuthorizationUrlAsync(open, CancellationToken.None);
        Assert.AreEqual(2, opens);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task McpLoginReusedWireIdCannotCompleteANewerOperation()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "mcpServer/oauth/login"
                ? JsonSerializer.SerializeToElement(new { loginId = "shared", authorizationUrl = "https://login.example.test/a" })
                : McpLoginFixtureResponse(method)),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", ThreadId = "thread-1", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        };
        McpOAuthLoginStatus first = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        await service.DismissMcpOAuthLoginAsync(new DismissMcpOAuthLoginRequest { OperationId = first.OperationId }, CancellationToken.None);
        McpOAuthLoginStatus second = await service.StartMcpOAuthLoginAsync(request, CancellationToken.None);
        await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
        {
            name = "docs", threadId = "thread-1", environmentId = "env-a", loginId = "shared", success = true,
        });
        Assert.IsNotNull(second.OpenAuthorizationActionId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartMcpOAuthLoginAsync(request, CancellationToken.None));
        await service.DismissMcpOAuthLoginAsync(new DismissMcpOAuthLoginRequest { OperationId = second.OperationId }, CancellationToken.None);
    }

    [TestMethod]
    public async Task McpLoginAcceptsThreadlessNotLoggedInWithoutRuntimeStatus()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method switch
            {
                "mcpServerStatus/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { name = "docs", environmentId = "env-a", authStatus = "notLoggedIn", runtimeStatus = (string?)null } },
                    nextCursor = (string?)null,
                }),
                "mcpServer/oauth/login" => JsonSerializer.SerializeToElement(new
                {
                    loginId = "login-a", authorizationUrl = "https://login.example.test/a",
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.LoginPending, login.State);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    [TestMethod]
    public async Task McpLoginThreadlessCompletionWithoutEnvironmentUsesUniqueOperation()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "mcpServer/oauth/login"
                ? JsonSerializer.SerializeToElement(new { loginId = "login-a", authorizationUrl = "https://login.example.test/a" })
                : McpLoginFixtureResponse(method)),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus login = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);

        await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
        {
            name = "docs", loginId = "login-a", success = true,
        });
        InteractionAuthStatus status = await service.ReadGatewayOAuthAsync(CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Authenticated, status.McpServers.Single(server => server.EnvironmentId == "env-a").State);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.OpenAuthorizationUrlAsync(
            new OpenAuthorizationUrlRequest { ActionId = login.OpenAuthorizationActionId! }, CancellationToken.None));
    }

    [TestMethod]
    public async Task McpLoginThreadlessAmbiguousCompletionReconcilesEachCredentialWithoutStartingServers()
    {
        string authA = "notLoggedIn";
        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, parameters, _) =>
            {
                if (method == "mcpServerStatus/list")
                {
                    string environment = JsonSerializer.SerializeToElement(parameters).GetProperty("environmentId").GetString()!;
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        data = new[] { new { name = "docs", environmentId = environment, authStatus = environment == "env-a" ? authA : "notLoggedIn" } },
                        nextCursor = (string?)null,
                    }));
                }

                return Task.FromResult(method == "mcpServer/oauth/login"
                    ? JsonSerializer.SerializeToElement(new { loginId = "shared", authorizationUrl = "https://login.example.test/a" })
                    : JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        service.InteractionAuthStatusChanged += (status, _) =>
        {
            if (status.McpServers.Any(server => server.EnvironmentId == "env-a" && server.State == InteractionAuthState.Authenticated))
            {
                authenticated.TrySetResult();
            }

            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        McpOAuthLoginStatus first = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        McpOAuthLoginStatus second = await service.StartMcpOAuthLoginAsync(new StartMcpOAuthLoginRequest
        {
            ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-b",
        }, CancellationToken.None);

        authA = "oAuth";
        await connection.EmitNotificationAsync("mcpServer/oauthLogin/completed", new
        {
            name = "docs", loginId = "shared", success = true,
        });
        await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        InteractionAuthStatus status = await service.ReadGatewayOAuthAsync(CancellationToken.None);
        Assert.AreEqual(InteractionAuthState.Authenticated, status.McpServers.Single(server => server.EnvironmentId == "env-a").State);
        Assert.AreEqual(second.OperationId, status.McpServers.Single(server => server.EnvironmentId == "env-b").OperationId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.OpenAuthorizationUrlAsync(
            new OpenAuthorizationUrlRequest { ActionId = first.OpenAuthorizationActionId! }, CancellationToken.None));
        Assert.AreEqual(2, connection.Requests.Count(item => item.Method == "mcpServer/oauth/login"));
    }

    private static JsonElement McpLoginFixtureResponse(string method)
        => method == "mcpServerStatus/list"
            ? JsonSerializer.SerializeToElement(new
            {
                data = new[] { new { name = "docs", environmentId = "env-a", authStatus = "notLoggedIn", runtimeStatus = "authenticationRequired" } },
                nextCursor = (string?)null,
            })
            : JsonSerializer.SerializeToElement(new { });

    private sealed class ManualMcpTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> timers = [];

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, now + dueTime);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            now += amount;
            foreach (ManualTimer timer in timers.ToArray())
            {
                timer.FireIfDue(now);
            }
        }

        private sealed class ManualTimer(ManualMcpTimeProvider clock, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            private DateTimeOffset dueAt = due;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed)
                {
                    return false;
                }

                dueAt = clock.now + dueTime;
                return true;
            }

            public void FireIfDue(DateTimeOffset current)
            {
                if (!disposed && current >= dueAt)
                {
                    disposed = true;
                    clock.timers.Remove(this);
                    callback(state);
                }
            }

            public void Dispose()
            {
                disposed = true;
                clock.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
