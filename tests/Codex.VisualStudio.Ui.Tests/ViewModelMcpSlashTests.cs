using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private static McpServerStatusInfo LoginCandidate(string name, string? environment = null)
        => new()
        {
            Name = name,
            DisplayServerName = name,
            CanInsertServerName = true,
            HasRegistrationIdentity = true,
            EnvironmentId = environment,
            DisplayEnvironmentId = environment,
            IsRuntimeStatusConfirmed = true,
            RuntimeStatus = McpRuntimeStatus.AuthenticationRequired,
            AuthStatus = "oAuth",
        };

    [TestMethod]
    public void McpList_PartialInventoryReportsUncertaintyEvenWhenEmpty()
    {
        var empty = new McpServerListResult { IsPartial = true };
        string emptyText = ChatViewModel.FormatMcpServerList(empty);
        StringAssert.Contains(emptyText, "retrieval timed out");
        StringAssert.Contains(emptyText, "Refresh /mcp");
        Assert.IsFalse(emptyText.Contains("No MCP servers are configured.", StringComparison.Ordinal));

        var withServer = new McpServerListResult { IsPartial = true, Servers = [LoginCandidate("docs")] };
        string text = ChatViewModel.FormatMcpServerList(withServer);
        StringAssert.Contains(text, "Unconfirmed entries may change");
        StringAssert.Contains(text, "docs");
    }

    [TestMethod]
    public void McpList_NotificationOnlyRowsDoNotReportUnknownCounts()
    {
        var result = new McpServerListResult
        {
            IsPartial = true,
            Servers = [new McpServerStatusInfo
            {
                Name = "docs",
                HasInventoryDetails = false,
                HasRuntimeDetails = true,
                IsRuntimeStatusConfirmed = true,
                RuntimeStatus = McpRuntimeStatus.Failed,
            }],
        };

        string text = ChatViewModel.FormatMcpServerList(result);
        StringAssert.Contains(text, "- docs: runtime failed.");
        Assert.IsFalse(text.Contains("tools", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("resources", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("templates", StringComparison.Ordinal));
    }

    [TestMethod]
    public void McpList_ObservedAndSupersededRowsDoNotDisplayStaleInventory()
    {
        var result = new McpServerListResult
        {
            IsPartial = true,
            Servers =
            [
                new McpServerStatusInfo
                {
                    Name = "notification",
                    HasInventoryDetails = false,
                    RuntimeStatus = McpRuntimeStatus.Starting,
                },
                new McpServerStatusInfo
                {
                    Name = "superseded",
                    HasInventoryDetails = false,
                    AuthStatus = "oAuth",
                    ToolNames = ["old-tool"],
                    ResourceCount = 4,
                    RuntimeStatus = McpRuntimeStatus.Connected,
                },
                new McpServerStatusInfo { Name = "unknown", HasInventoryDetails = false },
            ],
        };

        string text = ChatViewModel.FormatMcpServerList(result);
        StringAssert.Contains(text, "- notification: runtime starting (observed, unconfirmed).");
        StringAssert.Contains(text, "- superseded: runtime connected (observed, unconfirmed).");
        StringAssert.Contains(text, "- unknown: status unknown.");
        Assert.IsFalse(text.Contains("old-tool", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("oAuth", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("resources", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(false, 2)]
    [DataRow(true, 2)]
    public async Task McpList_ChangingOwnerOrThreadDoesNotDisplayStaleNames(bool changeOwner, int outcome)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-old-owner"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-old" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<McpServerListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the pending inventory response.
        bridge.ListMcpServersHandler = (request, _) =>
        {
            if (!request.IsInventoryDisplay)
            {
                return Task.FromResult(new McpServerListResult());
            }

            Assert.AreEqual("thread-old", request.ThreadId);
            started.TrySetResult();
            return response.Task;
        };
#pragma warning restore VSTHRD003
        vm.ComposerText = "/mcp";
        Task send = InvokeComposerSendAsync(vm);
#pragma warning disable VSTHRD003 // The fake bridge signals the pending inventory request.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
#pragma warning restore VSTHRD003
        if (changeOwner)
        {
            await bridge.PublishStateAsync(ReadyOwnerStatus(2, "mcp-new-owner"));
        }
        else
        {
            vm.SelectedThread = new ThreadSummary { Id = "thread-new" };
        }

        if (outcome == 1)
        {
            response.TrySetException(new InvalidOperationException("Old inventory failed."));
        }
        else if (outcome == 2)
        {
            response.TrySetResult(new McpServerListResult { CredentialFailure = McpCredentialFailure.TimedOut });
        }
        else
        {
            response.TrySetResult(new McpServerListResult { Servers = [LoginCandidate("private-old-server")] });
        }

        await send;
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("private-old-server", StringComparison.Ordinal)));
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("The /mcp command failed", StringComparison.Ordinal)));
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("MCP credential preparation timed out", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(McpCredentialFailure.Failed, "MCP credentials could not be prepared")]
    [DataRow(McpCredentialFailure.TimedOut, "MCP credential preparation timed out")]
    public async Task McpList_CredentialFailureShowsSafeRecoveryGuidance(McpCredentialFailure failure, string expected)
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (request, _) =>
            {
                Assert.IsTrue(request.IsInventoryDisplay);
                return Task.FromResult(new McpServerListResult
                {
                    CredentialFailure = failure,
                    UnavailableReason = "private-credential-error",
                });
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-credential-owner"));
        vm.ComposerText = "/mcp";

        await InvokeComposerSendAsync(vm);

        string text = vm.Items.Last().Text;
        StringAssert.Contains(text, expected);
        StringAssert.Contains(text, "refresh /mcp");
        Assert.IsFalse(text.Contains("private-credential-error", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("No MCP servers are configured", StringComparison.Ordinal));
        Assert.AreEqual("/mcp", vm.ComposerText);
    }

    [TestMethod]
    public async Task McpLogin_PartialInventoryCannotAuthorizeSelection()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (request, _) =>
            {
                Assert.IsFalse(request.IsInventoryDisplay);
                return Task.FromResult(new McpServerListResult
                {
                    IsPartial = true,
                    Servers = [LoginCandidate("docs", "env-a")],
                });
            },
        };
        int starts = 0;
        bridge.StartMcpOAuthLoginHandler = (_, _) =>
        {
            starts++;
            return Task.FromResult(new McpOAuthLoginStatus());
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-partial-owner"));
        vm.ComposerText = "/mcp login docs";

        await InvokeComposerSendAsync(vm);

        Assert.AreEqual(0, starts);
        Assert.AreEqual("/mcp login docs", vm.ComposerText);
        StringAssert.Contains(vm.Items.Last().Text, "MCP server list retrieval timed out");
    }

    [TestMethod]
    public async Task McpLogin_ExplicitSelectionRevalidatesAndStartsWithoutOpeningBrowser()
    {
        var bridge = new FakeWorkerBridge();
        int starts = 0;
        int opens = 0;
        bridge.ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
        {
            Servers = [LoginCandidate("two words", "env-a")],
        });
        bridge.StartMcpOAuthLoginHandler = (request, _) =>
        {
            starts++;
            Assert.AreEqual("two words", request.ServerName);
            Assert.AreEqual("env-a", request.EnvironmentId);
            return Task.FromResult(new McpOAuthLoginStatus
            {
                OperationId = "operation",
                ServerName = request.ServerName,
                DisplayServerName = request.ServerName,
                HasRegistrationIdentity = true,
                EnvironmentId = request.EnvironmentId,
                State = InteractionAuthState.LoginPending,
                OpenAuthorizationActionId = "explicit-action",
            });
        };
        bridge.OpenAuthorizationUrlHandler = (_, _) =>
        {
            opens++;
            return Task.CompletedTask;
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-login-owner"));
        vm.ComposerText = "/mcp login \"two words\"";

        await InvokeComposerSendAsync(vm);

        Assert.AreEqual(1, starts);
        Assert.AreEqual(0, opens);
        Assert.AreEqual(string.Empty, vm.ComposerText);
        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded);
    }

    [TestMethod]
    public async Task McpLogin_PreservesHashPrefixedServerNameInComposerDraft()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [LoginCandidate("##docs", "env-hash")],
            }),
        };
        string? startedServerName = null;
        bridge.StartMcpOAuthLoginHandler = (request, _) =>
        {
            startedServerName = request.ServerName;
            return Task.FromResult(new McpOAuthLoginStatus
            {
                ServerName = request.ServerName,
                HasRegistrationIdentity = request.HasRegistrationIdentity,
                EnvironmentId = request.EnvironmentId,
                State = InteractionAuthState.LoginPending,
                OpenAuthorizationActionId = "hash-action",
            });
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-hash-owner"));
        vm.ComposerText = "/mcp login ##docs";

        await InvokeComposerSendAsync(vm);

        Assert.AreEqual("##docs", startedServerName);
    }

    [TestMethod]
    public async Task McpLogin_ExpandsDetailsBeforeRpcResponseArrives()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [LoginCandidate("docs", "env-a")],
            }),
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<McpOAuthLoginStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the pending RPC response.
        bridge.StartMcpOAuthLoginHandler = (_, _) =>
        {
            started.TrySetResult();
            return response.Task;
        };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-early-notification-owner"));
        vm.ComposerText = "/mcp login docs";

        Task send = InvokeComposerSendAsync(vm);
#pragma warning disable VSTHRD003 // The test waits for the controlled RPC to start.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded);
        response.TrySetResult(new McpOAuthLoginStatus
        {
            OperationId = "operation",
            ServerName = "docs",
            State = InteractionAuthState.LoginPending,
            OpenAuthorizationActionId = "action",
        });
#pragma warning disable VSTHRD003 // The test waits for the composer submission started above.
        await send.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
    }

    [TestMethod]
    public async Task McpLogin_AmbiguousNameOpensDetailsAndPreservesDraft()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [LoginCandidate("docs", "env-a"), LoginCandidate("docs", "env-b")],
            }),
        };
        int starts = 0;
        bridge.StartMcpOAuthLoginHandler = (_, _) =>
        {
            starts++;
            return Task.FromResult(new McpOAuthLoginStatus());
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-ambiguous-owner"));
        vm.ComposerText = "/mcp login docs";

        await InvokeComposerSendAsync(vm);

        Assert.AreEqual(0, starts);
        Assert.AreEqual("/mcp login docs", vm.ComposerText);
        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded);
        Assert.AreEqual(2, vm.InteractionAuthStatus!.McpServers.Count);
        Assert.IsTrue(vm.InteractionAuthStatus.McpServers.All(row => row.CanStartLogin));
        Assert.AreNotEqual(vm.InteractionAuthStatus.McpServers[0].RegistrationContext,
            vm.InteractionAuthStatus.McpServers[1].RegistrationContext);
    }

    [TestMethod]
    public async Task McpLogin_DuringTurnDoesNotQueryOrQueueAndStatusRemainsImmediate()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus status = ReadyOwnerStatus(1, "mcp-busy-owner");
        status.State = WorkerConnectionState.Busy;
        status.TurnId = "turn";
        await bridge.PublishStateAsync(status);
        vm.ComposerText = "/mcp login docs";

        await InvokeComposerSendAsync(vm);

        Assert.AreEqual("/mcp login docs", vm.ComposerText);
        Assert.AreEqual(0, bridge.ListMcpServersCallCount);
        vm.ComposerText = "/mcp ";
        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
        vm.ComposerText = "/mcp";
        await InvokeComposerSendAsync(vm);
        Assert.AreEqual(1, bridge.ListMcpServersCallCount);
        Assert.AreEqual(string.Empty, vm.ComposerText);
    }

    [TestMethod]
    public async Task McpCompletionEditsDraftWithoutStartingLogin()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [LoginCandidate("two words")],
            }),
        };
        int starts = 0;
        bridge.StartMcpOAuthLoginHandler = (_, _) =>
        {
            starts++;
            return Task.FromResult(new McpOAuthLoginStatus());
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-completion-owner"));
        vm.ComposerText = "/mcp login two";
        await WaitForAsync(() => vm.SlashCommands.Suggestions.Any(item => item.IsArgumentCompletion && item.CommandName == "two words"));
        SlashCommandSuggestionViewModel suggestion = vm.SlashCommands.Suggestions.Single(item => item.IsArgumentCompletion);

        await RunCommandAsync(suggestion.UseCommand);

        Assert.AreEqual("/mcp login \"two words\"", vm.ComposerText);
        Assert.AreEqual(0, starts);
        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
    }

    [TestMethod]
    public async Task McpLogin_LateResponseCannotRestoreAnExpiredAuthorizationAction()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [LoginCandidate("docs", "env-a")],
            }),
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<McpOAuthLoginStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the pending RPC response.
        bridge.StartMcpOAuthLoginHandler = (_, _) =>
        {
            started.TrySetResult();
            return response.Task;
        };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-late-owner"));
        vm.ComposerText = "/mcp login docs";
        Task send = InvokeComposerSendAsync(vm);
#pragma warning disable VSTHRD003 // The test waits for the controlled RPC to start.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs", DisplayServerName = "docs", HasRegistrationIdentity = true,
                EnvironmentId = "env-a", State = InteractionAuthState.Authenticated,
                OpenAuthorizationActionId = "revoked-action",
            }],
        });
        response.TrySetResult(new McpOAuthLoginStatus
        {
            OperationId = "expired-operation", ServerName = "docs", DisplayServerName = "docs",
            HasRegistrationIdentity = true, EnvironmentId = "env-a",
            State = InteractionAuthState.LoginPending, OpenAuthorizationActionId = "revoked-action",
        });
#pragma warning disable VSTHRD003 // This task represents the composer submission started above.
        await send.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        McpServerAuthPresentationViewModel row = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.AreEqual(InteractionAuthState.Authenticated, row.State);
        Assert.IsFalse(row.CanDismiss);
        Assert.IsFalse(row.CanOpenAuthorization);
    }

    [TestMethod]
    public async Task McpLogin_ReconnectRebindsActionsToTheNewConnection()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "mcp-reconnect-owner"));
        static InteractionAuthStatus Status() => new()
        {
            IsLocal = true,
            IsSupported = true,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs", DisplayServerName = "docs", State = InteractionAuthState.ReauthenticationRequired,
            }],
        };
        await bridge.PublishInteractionAuthStatusAsync(Status());
        McpServerAuthPresentationViewModel old = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.IsTrue(old.LoginCommand.CanExecute);

        WorkerStatus reconnected = ReadyOwnerStatus(1, "mcp-reconnect-owner");
        reconnected.Target!.Generation = 2;
        await bridge.PublishStateAsync(reconnected);
        await bridge.PublishInteractionAuthStatusAsync(Status());

        McpServerAuthPresentationViewModel current = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.AreNotSame(old, current);
        Assert.IsFalse(old.LoginCommand.CanExecute);
        Assert.IsTrue(current.LoginCommand.CanExecute);
        int starts = 0;
        bridge.StartMcpOAuthLoginHandler = (request, _) =>
        {
            starts++;
            return Task.FromResult(new McpOAuthLoginStatus
            {
                OperationId = "new-operation", ServerName = request.ServerName,
                State = InteractionAuthState.LoginPending,
            });
        };
        await RunCommandAsync(current.LoginCommand);
        Assert.AreEqual(1, starts);
    }
}
