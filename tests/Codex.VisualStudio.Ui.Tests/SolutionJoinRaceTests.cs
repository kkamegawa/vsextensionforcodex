using System.IO;
using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task CrossSolutionJoinRestoresQuestionsOnlyAfterConfirmingTheSelectedThread()
    {
        using var directory = new TemporaryHistoryDirectory();
        string sample = Path.Combine(directory.Root, "sample.slnx");
        string another = Path.Combine(directory.Root, "another.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("owner", target, "sample", sample);
        vm.OriginStore.Remember("owner", target, "another", another);
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(another, directory.Root));
        var previous = new ThreadSummary { Id = "sample", Cwd = directory.Root };
        vm.SelectedThread = previous;
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.HasOriginConfirmation);
        StringAssert.Contains(vm.OriginConfirmationText, "sample.slnx");
        StringAssert.Contains(vm.OriginConfirmationText, "another.slnx");
        string staleId = vm.OriginConfirmationId;
        await RunCommandAsync(vm.OriginCancelCommand, staleId);
        Assert.IsTrue(vm.IsHistoryOnly);
        Assert.IsFalse(vm.HasOriginConfirmation);
        Assert.IsFalse(vm.HasOriginBanner);

        vm.SelectedThread = new ThreadSummary { Id = "other", Cwd = Path.Combine(directory.Root, "other") };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.HasOriginConfirmation);
        await RunCommandAsync(vm.OriginJoinCommand, staleId);
        Assert.IsTrue(vm.HasOriginConfirmation);
        Assert.IsNull(bridge.LastResumeRequest);

        vm.SelectedThread = previous;
        Assert.IsFalse(vm.HasOriginConfirmation);
        await RunCommandAsync(vm.JoinThreadCommand);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question", previous.Id), vm.Status)])!;
        Assert.IsNull(vm.ActiveUserInput);
        Assert.IsNull(bridge.LastResumeRequest);
        await RunCommandAsync(vm.OriginJoinCommand, vm.OriginConfirmationId);
        Assert.AreEqual(previous.Id, bridge.LastResumedThreadId);
        Assert.AreEqual("question", vm.ActiveUserInput?.RequestId);
        Assert.IsTrue(vm.HasOriginBanner);
        Assert.AreEqual(sample, vm.OriginStore.Find("owner", target, previous.Id));

        vm.SelectedThread = new ThreadSummary { Id = "another", Cwd = directory.Root };
        Assert.IsFalse(vm.HasOriginBanner);
        Assert.IsNull(vm.ActiveUserInput);
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.AreEqual("another", bridge.LastResumedThreadId);
        vm.SelectedThread = new ThreadSummary { Id = "unknown", Cwd = directory.Root };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.AreEqual("unknown", bridge.LastResumedThreadId);

        vm.SelectedThread = previous;
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(vm.OriginNewCommand, vm.OriginConfirmationId);
        Assert.AreEqual("unknown", bridge.LastResumedThreadId);
        Assert.AreEqual("thread-1", vm.SelectedThread?.Id);
        Assert.AreEqual(another, vm.OriginStore.Find("owner", target, "thread-1"));
        Assert.IsFalse(vm.HasOriginBanner);
    }

    [TestMethod]
    public async Task OpenFolderConfirmsUnknownConversationsFromOtherDirectories()
    {
        using var directory = new TemporaryHistoryDirectory();
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(directory.Root, directory.Root));
        Assert.AreEqual(ChatViewModel.AllConversationsScopeId, vm.SelectedThreadListScopeId);
        vm.SelectedThread = new ThreadSummary { Id = "local", Cwd = directory.Root };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.AreEqual("local", bridge.LastResumedThreadId);
        Assert.IsFalse(vm.HasOriginBanner);

        vm.SelectedThread = new ThreadSummary { Id = "external", Cwd = Path.Combine(directory.Root, "other") };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.HasOriginConfirmation);
        StringAssert.Contains(vm.OriginConfirmationText, directory.Root);
        Assert.AreEqual("local", bridge.LastResumedThreadId);
        await RunCommandAsync(vm.OriginJoinCommand, vm.OriginConfirmationId);
        Assert.AreEqual("external", bridge.LastResumedThreadId);
        Assert.IsTrue(vm.HasOriginBanner);
    }

    [TestMethod]
    public async Task LateCrossSolutionResumeCannotJoinReplacementWorkspace()
    {
        using var directory = new TemporaryHistoryDirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ReadyOwnerStatus(1, "first-workspace")),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ResumeThreadHandler = (_, _) =>
            {
                started.SetResult();
#pragma warning disable VSTHRD003 // Hold the simulated worker response until the workspace changes.
                return release.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
#pragma warning restore VSTHRD003
            },
        };
        var replacement = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ReadyOwnerStatus(1, "second-workspace")),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
        };
        using var vm = new ChatViewModel(first, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()), bridgeFactory: () => replacement)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "first.slnx"), directory.Root));
        vm.SelectedThread = new ThreadSummary { Id = "outside", Cwd = Path.Combine(directory.Root, "other") };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.HasOriginConfirmation);
        Task pending = RunCommandAsync(vm.OriginJoinCommand, vm.OriginConfirmationId);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "second.slnx"), directory.Root))
            .WaitAsync(TimeSpan.FromSeconds(5));
        vm.SelectedThread = new ThreadSummary { Id = "outside", Cwd = directory.Root };
        release.SetResult(new ThreadSummary { Id = "outside" });
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.IsThreadJoined);
        Assert.IsFalse(vm.HasOriginBanner);
        Assert.IsFalse(vm.HasOriginConfirmation);
        Assert.IsNull(replacement.LastResumeRequest);
    }
}
