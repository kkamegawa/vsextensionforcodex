using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public void RecoveryOwnerIdentityRequiresWorkspaceAndDistinguishesWorkspaces()
    {
        JsonElement emailOnly = JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email = "user@example.test" } });
        Assert.IsNull(CodexSessionService.ComputeRecoveryOwnerIdentity(emailOnly));

        JsonElement first = JsonSerializer.SerializeToElement(new
        {
            account = new { type = "chatgpt", email = "user@example.test" },
            workspaceRouting = new { chatgptAccountId = "workspace-a" },
        });
        JsonElement second = JsonSerializer.SerializeToElement(new
        {
            account = new { type = "chatgpt", email = "user@example.test" },
            workspaceRouting = new { chatgptAccountId = "workspace-b" },
        });
        string? identity = CodexSessionService.ComputeRecoveryOwnerIdentity(first);
        Assert.IsNotNull(identity);
        Assert.AreNotEqual(identity, CodexSessionService.ComputeRecoveryOwnerIdentity(second));
    }

    [TestMethod]
    public async Task StableMcpRegistrationsKeepGlobalAndThreadScopesSeparate()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "mcpServerStatus/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { name = "docs", environmentId = "env-a" },
                        new { name = "docs", environmentId = "env-b" },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: false), CancellationToken.None);

        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", environmentId = "env-a", status = "failed",
        });
        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-a", status = "ready",
        });
        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-b", status = "starting",
        });

        foreach (var (threadId, expected) in new[]
        {
            ((string?)null, McpRuntimeStatus.Failed),
            ("thread-a", McpRuntimeStatus.Connected),
            ("thread-b", McpRuntimeStatus.Starting),
        })
        {
            McpServerListResult result = await service.ListMcpServersAsync(
                new ListMcpServersRequest { ThreadId = threadId }, CancellationToken.None);
            Assert.AreEqual(expected, result.Servers.Single(server => server.EnvironmentId == "env-a").RuntimeStatus);
            Assert.AreEqual(McpRuntimeStatus.NotStarted,
                result.Servers.Single(server => server.EnvironmentId == "env-b").RuntimeStatus);
        }

        _ = await service.ListMcpServersAsync(new ListMcpServersRequest
        {
            ThreadId = "thread-a", ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        JsonElement parameters = JsonSerializer.SerializeToElement(connection.Requests.Last(
            request => request.Method == "mcpServerStatus/list").Parameters, WireJsonOptions);
        Assert.AreEqual("env-a", parameters.GetProperty("environmentId").GetString());
        Assert.AreEqual("docs", parameters.GetProperty("serverName").GetString());
    }

    [TestMethod]
    public async Task FilteredMcpInventoryPreservesUnrelatedReturnedStatuses()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "mcpServerStatus/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { name = "docs", environmentId = "env-a", runtimeStatus = "authenticationRequired" },
                        new { name = "docs", environmentId = "env-b", runtimeStatus = "connected" },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        McpServerListResult result = await service.ListMcpServersAsync(new ListMcpServersRequest
        {
            ThreadId = "thread-a", ServerName = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a",
        }, CancellationToken.None);
        Assert.AreEqual(McpRuntimeStatus.AuthenticationRequired,
            result.Servers.Single(server => server.EnvironmentId == "env-a").RuntimeStatus);
        Assert.AreEqual(McpRuntimeStatus.Connected,
            result.Servers.Single(server => server.EnvironmentId == "env-b").RuntimeStatus);
    }

    [TestMethod]
    public async Task McpNotificationAfterFirstPageWinsAtFinalPublicationAndReconcilesOnce()
    {
        var secondPageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPage = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int listCalls = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method != "mcpServerStatus/list")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                }

                int call = Interlocked.Increment(ref listCalls);
                if (call == 1)
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        data = new[] { new { name = "docs", environmentId = "env-a", runtimeStatus = "failed" } },
                        nextCursor = "page-2",
                    }));
                }

                if (call == 2)
                {
                    secondPageStarted.TrySetResult();
                    return secondPage.Task;
                }

                followUpStarted.TrySetResult();
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { name = "docs", environmentId = "env-a", runtimeStatus = "connected" } },
                    nextCursor = (string?)null,
                }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<McpServerListResult> listing = service.ListMcpServersAsync(
            new ListMcpServersRequest { ThreadId = "thread-a" }, CancellationToken.None);
        await secondPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-a", status = "ready", durationMs = 123,
        });
        secondPage.TrySetResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = (string?)null }));
        McpServerStatusInfo server = (await listing.WaitAsync(TimeSpan.FromSeconds(5))).Servers.Single();
        Assert.AreEqual(McpRuntimeStatus.Connected, server.RuntimeStatus);
        Assert.AreEqual(123L, server.StartupDurationMs);
        await followUpStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(3, Volatile.Read(ref listCalls));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task McpReconciliationWithoutAuthoritativeStatusRemainsUncertain(bool fail)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uncertain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int listCalls = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method != "mcpServerStatus/list")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                }

                if (Interlocked.Increment(ref listCalls) == 1)
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return fail
                    ? Task.FromException<JsonElement>(new IOException("Status read failed."))
                    : Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        data = new[] { new { name = "docs", environmentId = "env-a" } },
                        nextCursor = (string?)null,
                    }));
            },
        };
        await using var service = CreateService();
        service.InteractionAuthStatusChanged += (status, _) =>
        {
            if (status.McpServers.Any(server => server.ServerName == "docs"
                && server.State == InteractionAuthState.Unavailable))
            {
                uncertain.TrySetResult();
            }

            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<McpServerListResult> listing = service.ListMcpServersAsync(
            new ListMcpServersRequest { ThreadId = "thread-a" }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs", environmentId = "env-a", threadId = "thread-a", status = "ready",
        });
        response.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            data = new[] { new { name = "docs", environmentId = "env-a", runtimeStatus = "failed" } },
            nextCursor = (string?)null,
        }));
        _ = await listing.WaitAsync(TimeSpan.FromSeconds(5));
        await uncertain.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, Volatile.Read(ref listCalls));
    }

    [TestMethod]
    public async Task PermissionSettingsUseServerPathsAndValidateGranularPolicy()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-a" },
                    cwd = "/srv/workspace",
                    approvalPolicy = new { granular = new { mcp_elicitations = true, rules = false, sandbox_approval = true } },
                    approvalsReviewer = "user",
                    sandbox = new
                    {
                        type = "workspaceWrite", writableRoots = new[] { "/srv/extra" },
                        networkAccess = false, excludeSlashTmp = true, excludeTmpdirEnvVar = false,
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(remote: true), CancellationToken.None);
        ThreadSummary resumed = await service.ResumeThreadAsync("thread-a", CancellationToken.None);
        EffectiveApprovalState permissions = resumed.EffectiveApprovalState!;
        Assert.IsTrue(permissions.IsConfirmed);
        Assert.AreEqual("thread-a", permissions.ThreadId);
        Assert.AreEqual("/srv/workspace", permissions.WorkspaceRoot);
        CollectionAssert.AreEqual(new[] { "/srv/extra" }, permissions.WritableRoots.ToArray());
        Assert.AreEqual("granular", permissions.ApprovalPolicy);
        StringAssert.Contains(permissions.ApprovalPolicyDetails!, "sandbox_approval=true");
        StringAssert.Contains(permissions.SandboxPolicyDetails!, "networkAccess=false");
        Assert.IsFalse(string.IsNullOrWhiteSpace(permissions.ScopeFingerprint));

        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-b",
            threadSettings = new
            {
                cwd = "/other/workspace", approvalPolicy = "never", approvalsReviewer = "user",
                sandboxPolicy = new { type = "dangerFullAccess" },
            },
        });
        Assert.AreSame(permissions, service.EffectiveApprovalState);

        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-a",
            threadSettings = new
            {
                cwd = "/srv/workspace", approvalPolicy = "on-request", approvalsReviewer = "user",
                sandboxPolicy = new { type = "workspaceWrite", writableRoots = new[] { "/srv/extra" } },
            },
        });
        Assert.IsFalse(service.EffectiveApprovalState!.IsConfirmed, "Incomplete sandbox details must keep input held.");

        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-a",
            threadSettings = new
            {
                cwd = "relative/path", approvalPolicy = "on-request", approvalsReviewer = "user",
                sandboxPolicy = new { type = "dangerFullAccess" },
            },
        });
        Assert.IsFalse(service.EffectiveApprovalState!.IsConfirmed, "Server paths must be absolute.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedOrCanceledResumeReleasesTheSelectionFence(bool canceled)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "thread/resume")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<ThreadSummary> resuming = service.ResumeThreadAsync("thread-a", CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (canceled)
        {
            response.TrySetCanceled();
        }
        else
        {
            response.TrySetException(new IOException("Resume failed."));
        }

        try
        {
            await resuming.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Fail("The resume must fail.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
        }

        const System.Reflection.BindingFlags instance = System.Reflection.BindingFlags.Instance;
        object context = typeof(CodexSessionService).GetField("connectionContext", instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;
        bool pending = (bool)context.GetType().GetField("ThreadSelectionPending", instance | System.Reflection.BindingFlags.Public)!
            .GetValue(context)!;
        Assert.IsFalse(pending);
    }

    [TestMethod]
    public async Task PermissionNotificationAfterResumeDispatchSupersedesItsResponse()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "thread/resume")
                {
                    started.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<ThreadSummary> resuming = service.ResumeThreadAsync("thread-a", CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-a",
            threadSettings = new
            {
                cwd = "/new-a", approvalPolicy = "never", approvalsReviewer = "user",
                sandboxPolicy = new { type = "dangerFullAccess" },
            },
        });
        response.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            thread = new { id = "thread-a" }, cwd = "/old-a", approvalPolicy = "on-request",
            approvalsReviewer = "user", sandbox = new { type = "dangerFullAccess" },
        }));
        ThreadSummary result = await resuming.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("/new-a", result.EffectiveApprovalState!.WorkspaceRoot);
        Assert.AreEqual("never", service.EffectiveApprovalState!.ApprovalPolicy);
    }

    [TestMethod]
    public async Task PermissionNotificationAfterResumeDispatchWinsAndOlderSelectionCannotReplaceNewer()
    {
        var resumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResume = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, parameters, _) =>
            {
                if (method != "thread/resume")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                }

                string? threadId = JsonSerializer.SerializeToElement(parameters, WireJsonOptions).GetProperty("threadId").GetString();
                if (threadId == "thread-a")
                {
                    resumeStarted.TrySetResult();
                    return firstResume.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = threadId }, cwd = "/b", approvalPolicy = "never", approvalsReviewer = "user",
                    sandbox = new { type = "dangerFullAccess" },
                }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Task<ThreadSummary> a = service.ResumeThreadAsync("thread-a", CancellationToken.None);
        await resumeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-a",
            threadSettings = new
            {
                cwd = "/new-a", approvalPolicy = "never", approvalsReviewer = "user",
                sandboxPolicy = new { type = "dangerFullAccess" },
            },
        });
        ThreadSummary b = await service.ResumeThreadAsync("thread-b", CancellationToken.None);
        firstResume.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            thread = new { id = "thread-a" }, cwd = "/old-a", approvalPolicy = "on-request",
            approvalsReviewer = "user", sandbox = new { type = "dangerFullAccess" },
        }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await a);
        Assert.AreEqual("thread-b", service.ActiveThreadId);
        Assert.AreSame(b.EffectiveApprovalState, service.EffectiveApprovalState);
    }
}
