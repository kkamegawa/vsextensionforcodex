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
