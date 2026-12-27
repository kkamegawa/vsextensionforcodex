using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public void PermissionRecovery_ValidRefreshAfterMissingResumeCanBeReviewed()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "thread-a" };
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold(thread.Id);
        var initial = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "scope", Revision = 1, IsConfirmed = true };
        apply.Invoke(vm, [thread, initial, false, 0L]);
        apply.Invoke(vm, [thread, null, true, 0L]);
        Assert.IsFalse(thread.EffectiveApprovalState!.IsConfirmed);

        var refreshed = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "scope", Revision = 1, IsConfirmed = true };
        apply.Invoke(vm, [thread, refreshed, true, 0L]);
        Assert.AreSame(refreshed, thread.EffectiveApprovalState);
        Assert.IsTrue(recovery.IsHeld(thread.Id));
        Assert.IsTrue(recovery.UseReported(thread.Id, refreshed));
    }

    [TestMethod]
    public void PermissionRecovery_OrdinaryJoinWithoutPermissionEvidenceDoesNotCreateHold()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "thread-a" };
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(vm, [thread, null, true, 0L]);
        Assert.IsFalse(thread.EffectiveApprovalState!.IsConfirmed);
        Assert.IsFalse(GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!.IsHeld(thread.Id));
    }

    [TestMethod]
    public async Task PermissionRecovery_DelayedOldAccountCannotAuthorizeNewConnection()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, "workspace");
        WorkerStatus old = OwnerStatus("owner-a", 1, 4);
        await bridge.PublishStateAsync(old);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected, Target = old.Target });
        object? snapshot = GetPrivateField<object>(vm, "permissionRecoverySnapshot");
        Assert.IsNotNull(snapshot);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        Assert.AreSame(snapshot, GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-b" });
        Assert.AreSame(snapshot, GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
    }

    [TestMethod]
    public async Task PermissionRecovery_LateResumeCannotReplaceNewerPermissionEvidence()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var current = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "new", Revision = 8, IsConfirmed = true };
        var older = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "old", Revision = 7, IsConfirmed = true };
        apply.Invoke(vm, [thread, current, false, 0L]);
        apply.Invoke(vm, [thread, older, true, 0L]);
        Assert.AreSame(current, thread.EffectiveApprovalState);

        var conflicting = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "other", Revision = 8, IsConfirmed = true };
        apply.Invoke(vm, [thread, conflicting, true, 0L]);
        Assert.IsFalse(thread.EffectiveApprovalState!.IsConfirmed);
        Assert.IsTrue(GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!.IsHeld(thread.Id));

        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        var nextOwner = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "next", Revision = 1, IsConfirmed = true };
        apply.Invoke(vm, [thread, nextOwner, false, 0L]);
        Assert.AreSame(nextOwner, thread.EffectiveApprovalState);
    }

    [TestMethod]
    public async Task PermissionRecovery_AnnouncementAccountRefreshCannotOverrideNewerAccount()
    {
        var read = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the pending account response.
        var bridge = new FakeWorkerBridge { GetAccountStatusHandler = _ => read.Task };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });

        MethodInfo refresh = typeof(ChatViewModel).GetMethod("RefreshWorkspaceAnnouncementAccountAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task pending = (Task)refresh.Invoke(vm, null)!;
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        read.SetResult(new AccountStatus { State = AccountState.SignedIn });
#pragma warning disable VSTHRD003 // The test waits for the reflected operation.
        await pending;
#pragma warning restore VSTHRD003
        Assert.IsTrue(recovery.HasPendingChanges);
        Assert.IsNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
    }

    [TestMethod]
    public void PermissionRecovery_ConfirmedResumeResolvesUnversionedConflict()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "thread-a" };
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var first = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "first", IsConfirmed = true };
        var second = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "second", IsConfirmed = true };

        apply.Invoke(vm, [thread, first, false, 0L]);
        apply.Invoke(vm, [thread, second, false, 0L]);
        Assert.IsFalse(thread.EffectiveApprovalState!.IsConfirmed);
        apply.Invoke(vm, [thread, second, true, 0L]);
        Assert.AreSame(second, thread.EffectiveApprovalState);
        Assert.IsTrue(GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!.IsHeld(thread.Id));
    }

    [TestMethod]
    public void PermissionRecovery_UnversionedResumeCannotEraseVersionedEvidence()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "thread-a" };
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var current = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "current", Revision = 8, IsConfirmed = true };
        var unversioned = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "current", IsConfirmed = true };
        var older = new EffectiveApprovalState { ThreadId = thread.Id, ScopeFingerprint = "older", Revision = 7, IsConfirmed = true };

        apply.Invoke(vm, [thread, current, false, 0L]);
        apply.Invoke(vm, [thread, unversioned, true, 0L]);
        apply.Invoke(vm, [thread, older, false, 0L]);
        Assert.AreSame(current, thread.EffectiveApprovalState);
    }

    [TestMethod]
    public async Task PermissionRecovery_AccountBeforeReadyRestoresOnlyForCurrentConnection()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, "workspace");
        WorkerStatus old = OwnerStatus("owner-a", 1, 4);
        WorkerStatus next = OwnerStatus("owner-b", 2, 5);
        await bridge.PublishStateAsync(old);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected, Target = old.Target });
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Connecting, Target = next.Target });
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        var verification = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the account verification response.
        bridge.GetAccountStatusHandler = _ => verification.Task;
#pragma warning restore VSTHRD003
        Task ready = bridge.PublishStateAsync(next);
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        verification.SetResult(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-b" });
        await ready;
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        Assert.IsNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.IsTrue(recovery.IsHeld("thread-a"));
    }

    [TestMethod]
    public async Task PermissionRecovery_DiscardOnlyClearsHeldThreadQueuesAndEvidence()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected, Target = vm.Status.Target });

        var queues = GetPrivateField<SlashCommandCoordinator>(vm, "slashCommandCoordinator")!;
        var command = new SlashCommandInvocation(
            new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, false, true),
            "work", "/plan work");
        queues.Schedule(command, "thread-a", turnActive: true);
        queues.Schedule(command, "thread-b", turnActive: true);
        MethodInfo apply = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var other = new ThreadSummary { Id = "thread-b" };
        var evidence = new EffectiveApprovalState { ThreadId = other.Id, ScopeFingerprint = "scope-b", IsConfirmed = true };
        apply.Invoke(vm, [other, evidence, false, 0L]);

        MethodInfo discard = typeof(ChatViewModel).GetMethod("DiscardPermissionRecoveryAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)discard.Invoke(vm, null)!;
        Assert.AreEqual(0, queues.GetQueueCount("thread-a"));
        Assert.AreEqual(1, queues.GetQueueCount("thread-b"));
        Assert.AreSame(evidence, GetPrivateField<EffectiveApprovalState>(vm, "permissionEvidence"));
        Assert.IsNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
    }

    [TestMethod]
    public async Task PermissionRecovery_QueueOverflowRetainsSnapshotAndCanRetry()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, "workspace");
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });
        var queues = GetPrivateField<SlashCommandCoordinator>(vm, "slashCommandCoordinator")!;
        var command = new SlashCommandInvocation(
            new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, false, true),
            "work", "/plan work");
        queues.Schedule(command, "thread-a", turnActive: true);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        object? snapshot = GetPrivateField<object>(vm, "permissionRecoverySnapshot");
        Assert.IsNotNull(snapshot);
        for (int index = 0; index < SlashCommandCoordinator.MaximumQueuedCommands; index++)
        {
            queues.Schedule(command, "thread-a", turnActive: true);
        }

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        Assert.AreSame(snapshot, GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.IsTrue(vm.HasPermissionRecoveryHold);
        Assert.AreEqual(SlashCommandCoordinator.MaximumQueuedCommands, queues.GetQueueCount("thread-a"));

        Assert.IsTrue(queues.TryDequeue("thread-a", out _));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        Assert.IsNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.IsTrue(recovery.IsHeld("thread-a"));
        Assert.AreEqual(SlashCommandCoordinator.MaximumQueuedCommands, queues.GetQueueCount("thread-a"));
    }

    [TestMethod]
    public async Task PermissionRecovery_UnknownOwnerQuarantinesPendingChangesAndQueues()
    {
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, "workspace");
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });

        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });
        var queues = GetPrivateField<SlashCommandCoordinator>(vm, "slashCommandCoordinator")!;
        var command = new SlashCommandInvocation(
            new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, false, true),
            "work", "/plan work");
        queues.Schedule(command, "thread-a", turnActive: true);
        Assert.IsTrue(recovery.HasPendingChanges);

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        object? snapshot = GetPrivateField<object>(vm, "permissionRecoverySnapshot");
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(vm.HasPermissionRecoveryHold);
        Assert.AreEqual(0, queues.GetQueueCount("thread-a"));

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-b" });
        Assert.AreSame(snapshot, GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.AreEqual(0, queues.GetQueueCount("thread-a"));

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        Assert.IsNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.IsTrue(recovery.IsHeld("thread-a"));
        Assert.AreEqual(1, queues.GetQueueCount("thread-a"));
    }

    [TestMethod]
    public async Task PermissionRecovery_OwnerChangeCapturesPendingBeforeClearingState()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-a" });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Begin(Guid.NewGuid(), "thread-a", new StartTurnRequest
        {
            ThreadId = "thread-a",
            ApprovalPolicy = "on-request",
        }, new EffectiveApprovalState { ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true });

        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
        Assert.IsTrue(recovery.IsHeld("thread-a"));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "account-b" });
        Assert.IsNotNull(GetPrivateField<object>(vm, "permissionRecoverySnapshot"));
    }
}
