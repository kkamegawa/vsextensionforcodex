using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ThreadApproval_LatePermissionRefreshCannotApplyAfterWorkspaceSwitch()
    {
        using var directory = new TemporaryHistoryDirectory();
        string firstSolution = Path.Combine(directory.Root, "first.slnx");
        string secondSolution = Path.Combine(directory.Root, "second.slnx");
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        int resumeCalls = 0;
        var first = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ReadyOwnerStatus(1, "first-workspace")),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ResumeThreadHandler = (request, _) =>
            {
                if (Interlocked.Increment(ref resumeCalls) == 1)
                {
                    return Task.FromResult(new ThreadSummary { Id = request.ThreadId });
                }

                refreshStarted.SetResult();
#pragma warning disable VSTHRD003 // Hold the simulated refresh response until the workspace changes.
                return releaseRefresh.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
#pragma warning restore VSTHRD003
            },
        };
        var replacement = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ReadyOwnerStatus(1, "second-workspace")),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
        };
        using var vm = new ChatViewModel(
            first,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => replacement);
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(firstSolution, directory.Root));
        var originalThread = new ThreadSummary { Id = "thread-a", Cwd = directory.Root };
        vm.SelectedThread = originalThread;
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined);

        EffectiveApprovalState? priorEvidence = originalThread.EffectiveApprovalState;
        Task pendingRefresh = RunCommandAsync(vm.RefreshPermissionRecoveryCommand);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(secondSolution, directory.Root))
            .WaitAsync(TimeSpan.FromSeconds(5));
        releaseRefresh.SetResult(new ThreadSummary
        {
            Id = originalThread.Id,
            EffectiveApprovalState = new EffectiveApprovalState
            {
                ThreadId = originalThread.Id,
                ScopeFingerprint = "old-workspace",
                IsConfirmed = true,
                Revision = 4,
                WorkspaceRoot = directory.Root,
                WritableRoots = [directory.Root],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "user",
                SandboxMode = "workspaceWrite",
            },
        });
        await pendingRefresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.IsThreadJoined);
        Assert.AreSame(priorEvidence, originalThread.EffectiveApprovalState);
        Assert.IsNull(replacement.LastResumeRequest);
    }

    [TestMethod]
    public async Task ThreadApproval_AskAndCustomSendTheirOwnPermissionTuples()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        int created = 0;
        bridge.StartThreadHandler = (_, _) => Task.FromResult(
            new ThreadSummary { Id = $"created-{Interlocked.Increment(ref created)}" });
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");

        vm.SelectedApprovalModeId = "ask";
        await AwaitApprovalOperationsAsync(vm);
        await SendMessageAsync(vm, "ask on original", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "user", "workspaceWrite");

        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("created-1", vm.SelectedThread?.Id);
        Assert.AreEqual("custom", vm.SelectedApprovalModeId);

        await SendMessageAsync(vm, "custom on new thread", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "created-1", null, null, null);

        vm.SelectedApprovalModeId = "ask";
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "ask on new thread", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "created-1", "on-request", "user", "workspaceWrite");

        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await RunCommandAsync(vm.CancelApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        Assert.AreEqual("created-1", vm.SelectedThread?.Id);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("auto_review")]
    public async Task ThreadApproval_CleanCustomPreservesServerDefaultReviewer(string reviewer)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary
            {
                Id = "created-custom",
                EffectiveApprovalState = new EffectiveApprovalState
                {
                    ThreadId = "created-custom",
                    ScopeFingerprint = "scope-custom",
                    IsConfirmed = true,
                    Revision = 1,
                    WorkspaceRoot = workspace.WorkspaceDirectory,
                    WritableRoots = [workspace.WorkspaceDirectory],
                    ApprovalPolicy = "on-request",
                    ApprovalsReviewer = reviewer,
                    SandboxMode = "workspaceWrite",
                },
            }),
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, defaultMode: "custom");
        await PublishApprovalOwnerAsync(bridge);

        await SendMessageAsync(vm, "use the clean server default", clearComposer: false);

        AssertApprovalTuple(bridge.LastStartTurnRequest, "created-custom", null, null, null);
        Assert.AreEqual("reviewer=" + reviewer, vm.EffectiveApprovalModeText.Split(", ")[1]);
        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed);
    }

    [TestMethod]
    public async Task ThreadApproval_OverrideDispatchInvalidatesReviewerUntilNewerEvidence()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 5,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        });

        var finishStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately keeps the start operation pending for this race test.
        bridge.StartTurnHandler = (_, _) => finishStart.Task;
        Task send = SendMessageAsync(vm, "set the Ask reviewer", clearComposer: false);
#pragma warning restore VSTHRD003
        await WaitForAsync(() => bridge.StartTurnCallCount == 1);

        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "user", "workspaceWrite");
        Assert.IsFalse(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed ?? true);
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText);

        long resumeFence = (long)typeof(ChatViewModel).GetMethod("CapturePermissionEvidenceResumeFence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, ["thread-a"])!;
        Assert.AreEqual(0L, resumeFence,
            "A resume started while approval changes are pending cannot carry a confirmation fence.");
        typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
            {
                ThreadId = "thread-a",
                ScopeFingerprint = "scope-a",
                IsConfirmed = true,
                Revision = 6,
                WorkspaceRoot = workspace.WorkspaceDirectory,
                WritableRoots = [workspace.WorkspaceDirectory],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "auto_review",
                SandboxMode = "workspaceWrite",
            }, true, resumeFence]);
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A resume that completes before turn/start cannot confirm the reviewer.");

        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 6,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        });
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A delayed higher revision cannot reconfirm the reviewer before the Worker boundary is known.");

        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            Revision = 7,
            IsDispatchFence = true,
        });
        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 7,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        });
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A confirmation at the dispatch boundary is stale as well.");

        finishStart.TrySetResult("turn-override");
#pragma warning disable VSTHRD003 // This is the send task under test, released by the fake Worker handler.
        await send;
#pragma warning restore VSTHRD003
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "The successful turn/start response does not report effective permission state.");

        typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
            {
                ThreadId = "thread-a",
                ScopeFingerprint = "scope-a",
                IsConfirmed = true,
                Revision = 9,
                WorkspaceRoot = workspace.WorkspaceDirectory,
                WritableRoots = [workspace.WorkspaceDirectory],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "user",
                SandboxMode = "workspaceWrite",
            }, true, resumeFence]);
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A resume that began before the override finished cannot confirm it after its reply arrives.");

        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 8,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "user",
            SandboxMode = "workspaceWrite",
        });
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A higher-revision settings notification has no request correlation and cannot confirm the override.");

        bridge.ResumeThreadHandler = (request, _) => Task.FromResult(new ThreadSummary
        {
            Id = request.ThreadId,
            EffectiveApprovalState = new EffectiveApprovalState
            {
                ThreadId = request.ThreadId,
                ScopeFingerprint = "scope-a",
                IsConfirmed = true,
                Revision = 9,
                WorkspaceRoot = workspace.WorkspaceDirectory,
                WritableRoots = [workspace.WorkspaceDirectory],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "user",
                SandboxMode = "workspaceWrite",
            },
        });
        await RunCommandAsync(vm.RefreshPermissionRecoveryCommand);

        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed);
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");
    }

    [TestMethod]
    public async Task ThreadApproval_FreshResumeAfterPredispatchRejectionConfirmsWithoutWorkerFence()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await PublishEffectiveApprovalAsync(vm, bridge, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 5,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        });

        bridge.StartTurnException = new WorkerRpcUnavailableException();
        await SendMessageAsync(vm, "dispatch an override", clearComposer: false);
        Assert.AreEqual(1, bridge.StartTurnCallCount);
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText);
        var staleResume = new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 6,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        };
        typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, [vm.SelectedThread!, staleResume, true, 0L]);
        Assert.AreEqual(LocalizedStrings.Get("Approval.UnconfirmedByAppServer"), vm.EffectiveApprovalModeText,
            "A resume without a dispatch correlation cannot clear the invalidation.");

        bridge.ResumeThreadHandler = (request, _) => Task.FromResult(new ThreadSummary
        {
            Id = request.ThreadId,
            EffectiveApprovalState = new EffectiveApprovalState
            {
                ThreadId = request.ThreadId,
                ScopeFingerprint = "scope-a",
                IsConfirmed = true,
                Revision = 6,
                WorkspaceRoot = workspace.WorkspaceDirectory,
                WritableRoots = [workspace.WorkspaceDirectory],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "user",
                SandboxMode = "workspaceWrite",
            },
        });

        await RunCommandAsync(vm.RefreshPermissionRecoveryCommand);

        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed);
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");

        long correlatedResumeSequence = (long)typeof(ChatViewModel).GetMethod("CapturePermissionEvidenceResumeFence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, ["thread-a"])!;
        Assert.IsTrue(correlatedResumeSequence > 0,
            "A confirmed resume after dispatch keeps its correlation guard for delayed notifications.");

        System.Reflection.MethodInfo applyPermissionEvidence = typeof(ChatViewModel).GetMethod("ApplyPermissionEvidence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            Revision = 5,
            IsDispatchFence = true,
            WritableRoots = [],
        }, false, 0L]);
        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed);
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");

        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 4,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        }, false, 0L]);
        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed,
            "A lower-revision uncorrelated settings notification cannot replace confirmed resume evidence.");
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");

        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            Revision = 7,
            WorkspaceRoot = workspace.WorkspaceDirectory,
            WritableRoots = [workspace.WorkspaceDirectory],
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "auto_review",
            SandboxMode = "workspaceWrite",
        }, false, 0L]);
        Assert.IsFalse(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed ?? true,
            "An uncorrelated notification that conflicts with the resumed state requires a new resume.");

        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            Revision = 5,
            IsDispatchFence = true,
            WritableRoots = [],
        }, false, 0L]);
        Assert.IsFalse(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed ?? true,
            "An older Worker fence cannot restore confirmed evidence after a later conflict made state unknown.");

        bridge.ResumeThreadHandler = (request, _) => Task.FromResult(new ThreadSummary
        {
            Id = request.ThreadId,
            EffectiveApprovalState = new EffectiveApprovalState
            {
                ThreadId = request.ThreadId,
                ScopeFingerprint = "scope-a",
                IsConfirmed = true,
                Revision = 8,
                WorkspaceRoot = workspace.WorkspaceDirectory,
                WritableRoots = [workspace.WorkspaceDirectory],
                ApprovalPolicy = "on-request",
                ApprovalsReviewer = "user",
                SandboxMode = "workspaceWrite",
            },
        });
        await RunCommandAsync(vm.RefreshPermissionRecoveryCommand);
        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed);
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");

        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            Revision = 5,
            IsDispatchFence = true,
            WritableRoots = [],
        }, false, 0L]);
        Assert.IsTrue(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed,
            "A delayed dispatch fence with an older Worker revision cannot invalidate newer resume evidence.");
        StringAssert.Contains(vm.EffectiveApprovalModeText, "reviewer=user");

        typeof(ChatViewModel).GetMethod("InvalidatePermissionEvidenceForDispatch",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, [bridge.LastStartTurnRequest!]);
        long nextDispatchSequence = (long)typeof(ChatViewModel).GetMethod("CapturePermissionEvidenceResumeFence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(vm, ["thread-a"])!;
        Assert.IsTrue(nextDispatchSequence > 0 && nextDispatchSequence != correlatedResumeSequence,
            "A new dispatch replaces the prior resume guard with its own correlation sequence.");
        applyPermissionEvidence.Invoke(vm, [vm.SelectedThread!, new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            Revision = 5,
            IsDispatchFence = true,
            WritableRoots = [],
        }, false, 0L]);
        Assert.IsFalse(vm.SelectedThread?.EffectiveApprovalState?.IsConfirmed ?? true,
            "An older fence cannot restore the previous resume evidence over a newer dispatch.");
    }

    [TestMethod]
    public async Task ThreadApproval_SwitchingAndRestartRestoreOnlyTheOwningThread()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using (ChatViewModel vm = CreateApprovalViewModel(bridge, workspace))
        {
            await PublishApprovalOwnerAsync(bridge);
            await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            vm.SelectedApprovalModeId = "auto";
            await AwaitApprovalOperationsAsync(vm);
            await SendMessageAsync(vm, "first", clearComposer: false);
            AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");

            await SelectApprovalThreadAsync(vm, bridge, "thread-b");
            Assert.AreEqual("ask", vm.SelectedApprovalModeId);
            await SendMessageAsync(vm, "second", clearComposer: false);
            AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-b", "on-request", "user", "workspaceWrite");

            await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            Assert.AreEqual("auto", vm.SelectedApprovalModeId);
            await SendMessageAsync(vm, "third", clearComposer: false);
            AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
        }

        var restartedBridge = new FakeWorkerBridge();
        using ChatViewModel restarted = CreateApprovalViewModel(restartedBridge, workspace);
        await PublishApprovalOwnerAsync(restartedBridge, generation: 2);
        await SelectApprovalThreadAsync(restarted, restartedBridge, "thread-a");
        Assert.AreEqual("auto", restarted.SelectedApprovalModeId);
        await SendMessageAsync(restarted, "after restart", clearComposer: false);
        AssertApprovalTuple(restartedBridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
        await SelectApprovalThreadAsync(restarted, restartedBridge, "thread-b");
        Assert.AreEqual("ask", restarted.SelectedApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_FullRequiresConfirmationAfterReconnectAndCancelPreservesSavedSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using (ChatViewModel vm = CreateApprovalViewModel(bridge, workspace))
        {
            await PublishApprovalOwnerAsync(bridge);
            await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            vm.SelectedApprovalModeId = "auto";
            await AwaitApprovalOperationsAsync(vm);
            vm.SelectedApprovalModeId = "full";
            await AwaitApprovalOperationsAsync(vm);
            Assert.IsTrue(vm.HasApprovalModeConfirmation);
            Assert.AreEqual("auto", vm.SelectedApprovalModeId);
            await SendMessageAsync(vm, "pending full access", clearComposer: false);
            Assert.AreEqual(0, bridge.StartTurnCallCount);
            await RunCommandAsync(vm.CancelApprovalModeCommand);
            await AwaitApprovalOperationsAsync(vm);
            Assert.AreEqual("auto", vm.SelectedApprovalModeId);

            vm.SelectedApprovalModeId = "full";
            await AwaitApprovalOperationsAsync(vm);
            await RunCommandAsync(vm.ConfirmApprovalModeCommand);
            await AwaitApprovalOperationsAsync(vm);
            Assert.AreEqual("full", vm.SelectedApprovalModeId);
            await SendMessageAsync(vm, "full access", clearComposer: false);
            AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "never", "user", "dangerFullAccess");

            await SelectApprovalThreadAsync(vm, bridge, "thread-b");
            await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            Assert.AreEqual("full", vm.SelectedApprovalModeId);
            Assert.IsFalse(vm.HasApprovalModeConfirmation);
        }

        var reconnectedBridge = new FakeWorkerBridge();
        using (ChatViewModel reconnected = CreateApprovalViewModel(reconnectedBridge, workspace))
        {
            await PublishApprovalOwnerAsync(reconnectedBridge, generation: 2);
            await SelectApprovalThreadAsync(reconnected, reconnectedBridge, "thread-a");
            Assert.IsTrue(reconnected.HasApprovalModeConfirmation);
            await RunCommandAsync(reconnected.CancelApprovalModeCommand);
            Assert.IsFalse(reconnected.HasApprovalModeConfirmation);
            Assert.AreNotEqual("full", reconnected.SelectedApprovalModeId);
            await SendMessageAsync(reconnected, "cancelled full access", clearComposer: false);
            Assert.AreEqual(0, reconnectedBridge.StartTurnCallCount, "Cancel must not authorize a dangerous turn.");
        }

        var anotherBridge = new FakeWorkerBridge();
        using ChatViewModel another = CreateApprovalViewModel(anotherBridge, workspace);
        await PublishApprovalOwnerAsync(anotherBridge, generation: 3);
        await SelectApprovalThreadAsync(another, anotherBridge, "thread-a");
        Assert.IsTrue(another.HasApprovalModeConfirmation, "Cancelling must not overwrite the saved Full selection.");
    }

    [TestMethod]
    public async Task ThreadApproval_UnknownCustomRequiresNewThreadAndFailedCreationKeepsOriginalSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge { StartThreadException = new InvalidOperationException("Creation failed") };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "existing-thread");

        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("existing-thread", vm.SelectedThread?.Id);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
    }

    [TestMethod]
    public async Task ThreadApproval_LateCreationCannotChangeTheNewlySelectedThread()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var creation = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately delays the server response.
        var bridge = new FakeWorkerBridge { StartThreadHandler = (_, _) => creation.Task };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);

        Task confirm = RunCommandAsync(vm.ConfirmApprovalModeCommand);
        try
        {
            await WaitForAsync(() => bridge.StartThreadCallCount == 1);
            await SelectApprovalThreadAsync(vm, bridge, "thread-b");
        }
        finally
        {
            creation.TrySetResult(new ThreadSummary { Id = "late-created" });
        }
        await confirm.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual("thread-b", vm.SelectedThread?.Id);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        Assert.IsFalse(vm.HasApprovalModeConfirmation);
    }

    [TestMethod]
    public async Task ThreadApproval_OwnerAndRemoteTargetDoNotShareSelections()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);

        await PublishApprovalOwnerAsync(bridge, owner: "owner-b", generation: 2);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);

        await PublishApprovalOwnerAsync(bridge, generation: 3, remoteFingerprint: new string('a', 64));
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);

        await PublishApprovalOwnerAsync(bridge, generation: 4, remoteFingerprint: new string('b', 64));
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);

        await PublishApprovalOwnerAsync(bridge, generation: 5);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        Assert.AreEqual("auto", vm.SelectedApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_InheritedCustomDoesNotSendOnAnExistingThread()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, "custom");
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "existing-thread");

        await SendMessageAsync(vm, "do not send an unproven custom policy", clearComposer: false);

        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.IsNull(bridge.LastStartTurnRequest);
    }

    [TestMethod]
    public async Task ThreadApproval_RestoredCustomCannotAssumeAnExistingThreadIsClean()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "created-custom" }),
        };
        using (ChatViewModel vm = CreateApprovalViewModel(bridge, workspace))
        {
            await PublishApprovalOwnerAsync(bridge);
            await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            vm.SelectedApprovalModeId = "custom";
            await AwaitApprovalOperationsAsync(vm);
            await RunCommandAsync(vm.ConfirmApprovalModeCommand);
            await AwaitApprovalOperationsAsync(vm);
            Assert.AreEqual("created-custom", vm.SelectedThread?.Id);
            Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        }

        var restartedBridge = new FakeWorkerBridge();
        using ChatViewModel restarted = CreateApprovalViewModel(restartedBridge, workspace);
        await PublishApprovalOwnerAsync(restartedBridge, generation: 2);
        await SelectApprovalThreadAsync(restarted, restartedBridge, "created-custom");
        await SendMessageAsync(restarted, "cannot infer clean provenance", clearComposer: false);

        Assert.AreEqual(0, restartedBridge.StartTurnCallCount);
        Assert.IsNull(restartedBridge.LastStartTurnRequest);
    }

    [TestMethod]
    public async Task ThreadApproval_FirstSendCannotDispatchAfterSelectionChangesDuringCreation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var creation = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately delays the new-thread response.
        var bridge = new FakeWorkerBridge { StartThreadHandler = (_, _) => creation.Task };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);

        vm.ComposerText = "first message";
        Task send = SendMessageAsync(vm, "first message", clearComposer: true);
        try
        {
            await WaitForAsync(() => bridge.StartThreadCallCount == 1);
            await SelectApprovalThreadAsync(vm, bridge, "other-thread");
        }
        finally
        {
            creation.TrySetResult(new ThreadSummary { Id = "late-thread" });
        }

        await send.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("other-thread", vm.SelectedThread?.Id);
        Assert.AreEqual("first message", vm.ComposerText, "The unsent draft must remain available.");
        Assert.IsTrue(vm.Threads.Any(thread => thread.Id == "late-thread"), "The created thread remains available in history.");
        Assert.AreEqual(0, bridge.StartTurnCallCount, "The first message must not be sent to the new selection.");
    }

    [TestMethod]
    public async Task ThreadApproval_FirstSendCannotDispatchAfterPermissionSelectionChangesDuringCreation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var creation = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately delays the new-thread response.
        var bridge = new FakeWorkerBridge { StartThreadHandler = (_, _) => creation.Task };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);

        vm.ComposerText = "first message";
        Task send = SendMessageAsync(vm, "first message", clearComposer: true);
        try
        {
            await WaitForAsync(() => bridge.StartThreadCallCount == 1);
            vm.SelectedApprovalModeId = "auto";
            await AwaitApprovalOperationsAsync(vm);
        }
        finally
        {
            creation.TrySetResult(new ThreadSummary { Id = "permission-changed-thread" });
        }

        await send.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsNull(vm.SelectedThread,
            "A completed creation must not adopt a thread after the requested permission mode changed.");
        Assert.AreEqual("first message", vm.ComposerText, "The unsent draft must remain available.");
        Assert.IsTrue(vm.Threads.Any(thread => thread.Id == "permission-changed-thread"),
            "The created conversation remains available in history.");
        Assert.AreEqual(0, bridge.StartTurnCallCount,
            "The first message cannot dispatch with the permission mode selected after creation began.");
    }

    [TestMethod]
    public async Task ThreadApproval_PassiveSelectionRestoreDoesNotInvalidatePendingCreation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { DelayFirstLoad = true };
        var creation = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately delays the new-thread response.
        var bridge = new FakeWorkerBridge { StartThreadHandler = (_, _) => creation.Task };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        vm.SelectedThread = new ThreadSummary { Id = "restore-source-thread" };
        try
        {
            await WaitForAsync(() => store.LoadCalls == 1);
            Task create = RunCommandAsync(vm.NewThreadCommand);
            await WaitForAsync(() => bridge.StartThreadCallCount == 1);
            store.CompleteDelayedLoad(new ThreadApprovalSelectionResult("auto", ThreadApprovalSelectionStatus.Available));
            await AwaitApprovalOperationsAsync(vm);
            Assert.AreEqual("auto", vm.SelectedApprovalModeId,
                "The passive restore is applied while the source conversation is still selected.");
            creation.TrySetResult(new ThreadSummary { Id = "passive-restore-created-thread" });
            await create.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            creation.TrySetResult(new ThreadSummary { Id = "passive-restore-created-thread" });
            store.CompleteDelayedLoad(new ThreadApprovalSelectionResult("auto", ThreadApprovalSelectionStatus.Available));
        }

        Assert.AreEqual("passive-restore-created-thread", vm.SelectedThread?.Id,
            "A passive store restore cannot invalidate a new conversation that is already being created.");
        Assert.AreEqual("ask", vm.SelectedApprovalModeId,
            "Permission selection remains scoped to its source conversation; the new conversation starts with the default mode.");
    }

    [TestMethod]
    public async Task ThreadApproval_FirstSendOnNewThreadDoesNotLoadAnExistingSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { DelayFirstLoad = true };
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread" }),
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        try
        {
            await SendMessageAsync(vm, "first message", clearComposer: false).WaitAsync(TimeSpan.FromSeconds(5));
            await AwaitApprovalOperationsAsync(vm);
            Assert.AreEqual(0, store.LoadCalls, "A new thread must not wait for a saved selection.");
            AssertApprovalTuple(bridge.LastStartTurnRequest, "new-thread", "on-request", "user", "workspaceWrite");
        }
        finally
        {
            store.CompleteDelayedLoad(new ThreadApprovalSelectionResult(null, ThreadApprovalSelectionStatus.Missing));
        }
    }

    [TestMethod]
    public async Task ThreadApproval_ThreadlessFullIsConsumedOnlyBySuccessfulCreation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge { StartThreadException = new InvalidOperationException("Creation failed") };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        vm.SelectedApprovalModeId = "full";
        await AwaitApprovalOperationsAsync(vm);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("full", vm.SelectedApprovalModeId);

        await RunCommandAsync(vm.NewThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsNull(vm.SelectedThread);
        Assert.AreEqual("full", vm.SelectedApprovalModeId);

        bridge.StartThreadException = null;
        bridge.StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "full-thread" });
        await RunCommandAsync(vm.NewThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("full-thread", vm.SelectedThread?.Id);
        Assert.AreEqual("full", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "confirmed full", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "full-thread", "never", "user", "dangerFullAccess");

        vm.SelectedThread = null;
        await AwaitApprovalOperationsAsync(vm);
        bridge.StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "next-thread" });
        await RunCommandAsync(vm.NewThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("next-thread", vm.SelectedThread?.Id);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_OrdinaryNewThreadDoesNotReplaceChangedSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var creation = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake deliberately delays the server response.
        var bridge = new FakeWorkerBridge { StartThreadHandler = (_, _) => creation.Task };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");

        Task create = RunCommandAsync(vm.NewThreadCommand);
        try
        {
            await WaitForAsync(() => bridge.StartThreadCallCount == 1);
            await SelectApprovalThreadAsync(vm, bridge, "thread-b");
            vm.SelectedApprovalModeId = "auto";
            await AwaitApprovalOperationsAsync(vm);
        }
        finally
        {
            creation.TrySetResult(new ThreadSummary { Id = "late-thread" });
        }
        await create.WaitAsync(TimeSpan.FromSeconds(10));
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreEqual("thread-b", vm.SelectedThread?.Id);
        Assert.AreEqual("auto", vm.SelectedApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_ChatOverrideMakesCustomUnsafeForAgent()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-custom" }),
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        await RunCommandAsync(vm.NewThreadCommand);
        await AwaitApprovalOperationsAsync(vm);

        vm.SelectedMode = "Chat";
        await SendMessageAsync(vm, "chat", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "new-custom", "never", "user", "readOnly");
        int calls = bridge.StartTurnCallCount;

        vm.SelectedMode = "Agent";
        await AwaitApprovalOperationsAsync(vm);
        await SendMessageAsync(vm, "custom must use a clean thread", clearComposer: false);
        Assert.AreEqual(calls, bridge.StartTurnCallCount);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
    }

    [TestMethod]
    public async Task ThreadApproval_OverlappingProfileRefreshesPublishStableLatestSnapshots()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "initial", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await vm.PopulatePermissionProfilesAsync();

        var initialSnapshot = vm.ApprovalModes;
        string[] initialIds = initialSnapshot.Select(static mode => mode.Id).ToArray();
        Assert.IsTrue(initialIds.Contains("permission:initial"));

        var first = new TaskCompletionSource<ListPermissionProfilesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<ListPermissionProfilesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        int publications = 0;
        bridge.PermissionProfilesHandler = (_, _) =>
            Interlocked.Increment(ref requests) == 1 ? first.Task : second.Task;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.ApprovalModes))
            {
                Interlocked.Increment(ref publications);
            }
        };

        Task olderRefresh = vm.PopulatePermissionProfilesAsync();
        Task? newerRefresh = null;
        try
        {
            await WaitForAsync(() => Volatile.Read(ref requests) >= 1);
            newerRefresh = vm.PopulatePermissionProfilesAsync();
            await WaitForAsync(() => Volatile.Read(ref requests) >= 2);
            Assert.AreEqual(2, Volatile.Read(ref requests), "Both catalog requests must be in flight.");
            second.TrySetResult(new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "newer", Allowed = true }],
            });
            await newerRefresh.WaitAsync(TimeSpan.FromSeconds(10));
            var newerSnapshot = vm.ApprovalModes;
            Assert.AreNotSame(initialSnapshot, newerSnapshot);
            CollectionAssert.AreEqual(initialIds, initialSnapshot.Select(static mode => mode.Id).ToArray(),
                "A previously published snapshot must remain stable while the new catalog is applied.");
            Assert.IsTrue(newerSnapshot.Any(static mode => mode.Id == "permission:newer"));
            Assert.IsFalse(newerSnapshot.Any(static mode => mode.Id == "permission:initial"));
            Assert.IsTrue(Volatile.Read(ref publications) > 0, "The picker must be notified of the replacement snapshot.");

            first.TrySetResult(new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "older", Allowed = true }],
            });
            await olderRefresh.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(vm.ApprovalModes.Any(static mode => mode.Id == "permission:newer"),
                "An older response must not replace the newer catalog.");
            Assert.IsFalse(vm.ApprovalModes.Any(static mode => mode.Id == "permission:older"));
            Assert.IsTrue(newerSnapshot.Any(static mode => mode.Id == "permission:newer"));
        }
        finally
        {
            first.TrySetResult(new ListPermissionProfilesResult());
            second.TrySetResult(new ListPermissionProfilesResult());
            await Task.WhenAll(olderRefresh, newerRefresh ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    public async Task ThreadApproval_FailedNewerProfileRefreshDoesNotDiscardOlderSuccess()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await vm.PopulatePermissionProfilesAsync();

        var first = new TaskCompletionSource<ListPermissionProfilesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<ListPermissionProfilesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        bridge.PermissionProfilesHandler = (_, _) =>
            Interlocked.Increment(ref requests) == 1 ? first.Task : second.Task;

        Task olderRefresh = vm.PopulatePermissionProfilesAsync();
        Task? newerRefresh = null;
        try
        {
            await WaitForAsync(() => Volatile.Read(ref requests) >= 1);
            newerRefresh = vm.PopulatePermissionProfilesAsync();
            await WaitForAsync(() => Volatile.Read(ref requests) >= 2);
            second.TrySetException(new InvalidOperationException("Catalog unavailable."));
            await newerRefresh.WaitAsync(TimeSpan.FromSeconds(10));
            first.TrySetResult(new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "older-success", Allowed = true }],
            });
            await olderRefresh.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(vm.ApprovalModes.Any(static mode => mode.Id == "permission:older-success"),
                "A failed newer request must not suppress an older successful catalog.");
        }
        finally
        {
            first.TrySetResult(new ListPermissionProfilesResult());
            second.TrySetResult(new ListPermissionProfilesResult());
            await Task.WhenAll(olderRefresh, newerRefresh ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
    [TestMethod]
    public async Task ThreadApproval_ProfileSnapshotBindingEchoPreservesPendingConfirmation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await vm.PopulatePermissionProfilesAsync();
        vm.SelectedApprovalModeId = "permission:workspace-safe";
        await AwaitApprovalOperationsAsync(vm);
        vm.SelectedApprovalModeId = "full";
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        string confirmation = vm.ApprovalModeConfirmationText;
        var previousSnapshot = vm.ApprovalModes;
        int echoes = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.ApprovalModes))
            {
                // A two-way SelectedValue binding can clear and then echo the selected ID
                // while its ItemsSource is being replaced.
                string selected = vm.SelectedApprovalModeId;
                vm.SelectedApprovalModeId = null!;
                vm.SelectedApprovalModeId = string.Empty;
                vm.SelectedApprovalModeId = selected;
                Interlocked.Increment(ref echoes);
            }
        };

        bridge.PermissionProfilesResult = new ListPermissionProfilesResult
        {
            Profiles =
            [
                new PermissionProfileInfo { Id = "workspace-safe", Allowed = true },
                new PermissionProfileInfo { Id = "another", Allowed = true },
            ],
        };
        await vm.PopulatePermissionProfilesAsync();
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreNotSame(previousSnapshot, vm.ApprovalModes);
        Assert.IsTrue(Volatile.Read(ref echoes) > 0);
        Assert.AreEqual("permission:workspace-safe", vm.SelectedApprovalModeId);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.AreEqual(confirmation, vm.ApprovalModeConfirmationText);
        Assert.AreEqual("Full access", vm.DesiredApprovalModeText);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("full", vm.SelectedApprovalModeId);
        Assert.IsFalse(vm.HasApprovalModeConfirmation);
    }

    [TestMethod]
    public async Task ThreadApproval_DisconnectionReplacesTheProfileSnapshot()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await vm.PopulatePermissionProfilesAsync();
        var previousSnapshot = vm.ApprovalModes;
        Assert.IsTrue(previousSnapshot.Any(static mode => mode.Id == "permission:workspace-safe"));

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Disconnected,
            Target = vm.Status.Target?.Clone(),
        });
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreNotSame(previousSnapshot, vm.ApprovalModes);
        Assert.IsTrue(previousSnapshot.Any(static mode => mode.Id == "permission:workspace-safe"),
            "A published snapshot remains stable after the session resets.");
        Assert.IsFalse(vm.ApprovalModes.Any(static mode => mode.Source is "PermissionProfile" or "Loading"));
    }
    [TestMethod]
    public async Task ThreadApproval_RemovedProfileCannotSendAndDoesNotDiscardPendingFullConfirmation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await vm.PopulatePermissionProfilesAsync();
        vm.SelectedApprovalModeId = "permission:workspace-safe";
        await AwaitApprovalOperationsAsync(vm);
        await SendMessageAsync(vm, "profile", clearComposer: false);
        Assert.AreEqual("workspace-safe", bridge.LastStartTurnRequest?.Permissions);
        int calls = bridge.StartTurnCallCount;

        vm.SelectedApprovalModeId = "full";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        bridge.PermissionProfilesResult = new ListPermissionProfilesResult();
        await vm.PopulatePermissionProfilesAsync();
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await RunCommandAsync(vm.CancelApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreNotEqual("permission:workspace-safe", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "removed profile cannot be used", clearComposer: false);
        Assert.AreEqual(calls, bridge.StartTurnCallCount);
        vm.SelectedApprovalModeId = "ask";
        await AwaitApprovalOperationsAsync(vm);
        await SendMessageAsync(vm, "explicit replacement", clearComposer: false);
        Assert.AreEqual(calls + 1, bridge.StartTurnCallCount);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "user", "workspaceWrite");
    }

    [TestMethod]
    public async Task ThreadApproval_ReportedFullRequiresConfirmationWithoutChangingPicker()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        var effective = new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            ApprovalPolicy = "never",
            ApprovalsReviewer = "user",
            SandboxMode = "dangerFullAccess",
        };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-a",
            Target = vm.Status.Target?.Clone(),
            EffectiveApprovalState = effective,
        });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold("thread-a");

        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.IsFalse(recovery.UsesReported("thread-a", effective));
        await RunCommandAsync(vm.CancelApprovalModeCommand);
        Assert.IsFalse(recovery.UsesReported("thread-a", effective));

        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(recovery.UsesReported("thread-a", effective));
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "reported scope", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", null, null, null);
    }

    [TestMethod]
    public async Task ThreadApproval_PlanDispatchRejectsStaleThreadAndSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        vm.SelectedModel = "gpt-5";
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        var capture = typeof(ChatViewModel).GetMethod("CaptureThreadApprovalDispatch",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var canDispatch = typeof(ChatViewModel).GetMethod("CanDispatchThreadApproval",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        object fence = capture.Invoke(vm, ["thread-a"])!;
        Assert.IsNotNull(fence);
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(false, canDispatch.Invoke(vm, [fence]));

        Assert.IsFalse(await InvokeExecutePlanAsync(vm, "thread-b", "plan for another thread"));
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.IsTrue(await InvokeExecutePlanAsync(vm, "thread-a", "plan for current thread"));
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThreadApproval_DeleteCleanupRetriesOnlyForSameOwner(bool changeOwner)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { FailNextDelete = true };
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        Assert.AreEqual("auto", (await store.LoadAsync(key)).ApprovalModeId);
        await WaitForAsync(() => vm.CanDeleteSelectedThread);
        await RunCommandAsync(vm.DeleteThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(1, bridge.DeleteThreadCallCount);
        Assert.AreEqual(1, store.DeleteCalls);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await store.LoadAsync(key)).Status);

        await PublishApprovalOwnerAsync(bridge, owner: changeOwner ? "owner-b" : "owner-a", generation: changeOwner ? 2 : 1);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(changeOwner ? 1 : 2, store.DeleteCalls);
        Assert.AreEqual(changeOwner ? ThreadApprovalSelectionStatus.Available : ThreadApprovalSelectionStatus.Deleted,
            (await store.LoadAsync(key)).Status);
    }

    [TestMethod]
    public async Task ThreadApproval_DeletedRecordRejectsLaterSelectionAndSending()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new ThreadApprovalSelectionStore(workspace.StoreDirectory);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await store.SaveAsync(key, "auto")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.DeleteAsync(key)).Status);
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreNotEqual("auto", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "deleted selection must not be used", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.LoadAsync(key)).Status);
    }

    [TestMethod]
    public async Task ThreadApproval_ProfileRestoresAfterCatalogResolution()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new ThreadApprovalSelectionStore(workspace.StoreDirectory);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        await store.SaveAsync(key, "permission:workspace-safe");
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await vm.PopulatePermissionProfilesAsync();
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreEqual("permission:workspace-safe", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "resolved profile", clearComposer: false);
        Assert.AreEqual("workspace-safe", bridge.LastStartTurnRequest?.Permissions);
        Assert.IsNull(bridge.LastStartTurnRequest?.ApprovalPolicy);
    }

    [TestMethod]
    public async Task ThreadApproval_ProfileRefreshPreservesPendingCustomConfirmation()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "created-custom" }),
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "custom";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await vm.PopulatePermissionProfilesAsync();
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("created-custom", vm.SelectedThread?.Id);
        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_LateStoreReadCannotRestoreAStaleFullSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { DelayFirstLoad = true };
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        vm.SelectedThread = new ThreadSummary { Id = "thread-a" };
        try
        {
            await WaitForAsync(() => store.LoadCalls == 1);
            vm.SelectedThread = new ThreadSummary { Id = "thread-b" };
        }
        finally
        {
            store.CompleteDelayedLoad(new ThreadApprovalSelectionResult("full", ThreadApprovalSelectionStatus.Available));
        }
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreEqual("thread-b", vm.SelectedThread?.Id);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        Assert.IsFalse(vm.HasApprovalModeConfirmation);
    }

    [TestMethod]
    public async Task ThreadApproval_DoesNotDispatchBeforeOwnerVerificationAndRestoration()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new ThreadApprovalSelectionStore(workspace.StoreDirectory);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        await store.SaveAsync(key, "auto");
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await bridge.PublishStateAsync(OwnerStatus("partition-owner-a", 1, 1));
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");

        await SendMessageAsync(vm, "owner is not yet verified", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);

        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner-a" };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("auto", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "verified", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
    }

    [TestMethod]
    public async Task ThreadApproval_VerifiedCatalogRefreshAllowsFirstPlanSend()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);

        // A catalog read returns a separate account snapshot for the same verified owner.
        bridge.AccountStatusResult = new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = "owner-a",
        };
        await vm.RefreshReadyStateAsync(reloadThreads: false).WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedModel = "gpt-5";
        vm.PlanModeEnabled = true;
        Assert.IsTrue(vm.PlanModeEnabled);

        await SendMessageAsync(vm, "first plan", clearComposer: false).WaitAsync(TimeSpan.FromSeconds(10));
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(1, bridge.StartTurnCallCount);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-1", "on-request", "user", "workspaceWrite");
    }

    [TestMethod]
    public async Task ThreadApproval_SignedInBeforeConnectedRestoresTheOwnerSelection()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new ThreadApprovalSelectionStore(workspace.StoreDirectory);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        await store.SaveAsync(key, "auto");
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        WorkerStatus connecting = OwnerStatus("partition-owner-a", 1, 1);
        connecting.State = WorkerConnectionState.Connecting;
        await bridge.PublishStateAsync(connecting);
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner-a" };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult, connecting);
        await bridge.PublishStateAsync(OwnerStatus("partition-owner-a", 1, 1));
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");

        Assert.AreEqual("auto", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "after connection", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThreadApproval_OldCatalogCannotAuthorizeTheNewOwner(bool changeConnection)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new ThreadApprovalSelectionStore(workspace.StoreDirectory);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-b", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        await store.SaveAsync(key, "permission:workspace-safe");
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await vm.PopulatePermissionProfilesAsync();
        vm.SelectedApprovalModeId = "permission:workspace-safe";
        await AwaitApprovalOperationsAsync(vm);

        var catalog = new TaskCompletionSource<ListPermissionProfilesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // Delay the new owner's catalog response.
        bridge.PermissionProfilesHandler = (_, _) => catalog.Task;
#pragma warning restore VSTHRD003
        try
        {
            if (changeConnection)
            {
                await PublishApprovalOwnerAsync(bridge, owner: "owner-b", generation: 2);
                // A connection change clears the selected thread. Reopen the saved thread
                // before checking whether the old catalog can authorize its profile.
                await SelectApprovalThreadAsync(vm, bridge, "thread-a");
            }
            else
            {
                bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner-b" };
                await bridge.PublishAccountAsync(bridge.AccountStatusResult);
            }
            await AwaitApprovalOperationsAsync(vm);
            await SendMessageAsync(vm, "old catalog must not authorize this owner", clearComposer: false);
            Assert.AreEqual(0, bridge.StartTurnCallCount);
        }
        finally
        {
            catalog.TrySetResult(new ListPermissionProfilesResult());
        }

        await vm.PopulatePermissionProfilesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await AwaitApprovalOperationsAsync(vm);
        await SendMessageAsync(vm, "removed profile remains blocked", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
    }

    [TestMethod]
    public async Task ThreadApproval_ReportedPermissionsCanResolveAHoldWithAnUnavailablePicker()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, "permission:missing");
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        await vm.PopulatePermissionProfilesAsync();
        var effective = new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "user",
            SandboxMode = "workspaceWrite",
        };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-a",
            Target = vm.Status.Target?.Clone(),
            EffectiveApprovalState = effective,
        });
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold("thread-a");
        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(recovery.UsesReported("thread-a", effective));
        await SendMessageAsync(vm, "explicitly accepted reported scope", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", null, null, null);
    }

    [TestMethod]
    public async Task ThreadApproval_StaleCancelClearsConfirmationAndDrainsQueuedCommands()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "full";
        await AwaitApprovalOperationsAsync(vm);
        await RunComposerAsync(vm, "/review uncommitted");
        Assert.AreEqual(0, bridge.ReviewCallCount);

        // Simulate a selection generation changing before a delayed cancel arrives.
        var generation = typeof(ChatViewModel).GetField("selectedThreadGeneration",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        generation.SetValue(vm, (long)generation.GetValue(vm)! + 1);
        await RunCommandAsync(vm.CancelApprovalModeCommand);
        await WaitForAsync(() => bridge.ReviewCallCount == 1);
        Assert.IsFalse(vm.HasApprovalModeConfirmation);

        vm.SelectedApprovalModeId = "full";
        await AwaitApprovalOperationsAsync(vm);
        Assert.IsTrue(vm.HasApprovalModeConfirmation, "The same mode can be selected again after a stale cancel.");
        await RunCommandAsync(vm.CancelApprovalModeCommand);
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("auto", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "after cancellation", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", "on-request", "auto_review", "workspaceWrite");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThreadApproval_DelayedSaveCannotChangeAnotherThreadOrOwner(bool changeOwner)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { DelayFirstSave = true };
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        try
        {
            await WaitForAsync(() => store.SaveStarted);
            if (changeOwner)
            {
                await PublishApprovalOwnerAsync(bridge, owner: "owner-b", generation: 2);
            }
            vm.SelectedThread = new ThreadSummary { Id = "thread-b" };
        }
        finally
        {
            store.ReleaseSave();
        }
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreEqual("thread-b", vm.SelectedThread?.Id);
        Assert.AreEqual("ask", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "current thread", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-b", "on-request", "user", "workspaceWrite");
        ThreadApprovalSelectionKey original = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        ThreadApprovalSelectionResult result = await store.LoadAsync(original);
        Assert.AreEqual(changeOwner ? ThreadApprovalSelectionStatus.Missing : ThreadApprovalSelectionStatus.Available, result.Status);
        Assert.AreEqual(changeOwner ? null : "auto", result.ApprovalModeId);
    }

    [TestMethod]
    public async Task ThreadApproval_DeletionWinsAgainstAnAlreadyStartedSave()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { DelayFirstSave = true };
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        try
        {
            await WaitForAsync(() => store.SaveStarted);
            Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.DeleteUnderlyingAsync(key)).Status);
        }
        finally
        {
            store.ReleaseSave();
        }
        await AwaitApprovalOperationsAsync(vm);

        Assert.AreNotEqual("auto", vm.SelectedApprovalModeId);
        await SendMessageAsync(vm, "must not use the deleted selection", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.LoadAsync(key)).Status);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("")]
    [DataRow(" ")]
    public async Task ThreadApproval_ReportedFullWithoutScopeCannotBeAccepted(string scope)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        var effective = new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = scope == "missing" ? null : scope,
            IsConfirmed = true,
            ApprovalPolicy = "never",
            SandboxMode = "dangerFullAccess",
        };
        await PublishEffectiveApprovalAsync(vm, bridge, effective);
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold("thread-a");

        Assert.IsFalse(vm.UseReportedPermissionsCommand.CanExecute);
        Assert.IsFalse(recovery.UsesReported("thread-a", effective));
        await SendMessageAsync(vm, "unverified scope", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);

        effective.ScopeFingerprint = "verified-scope";
        await PublishEffectiveApprovalAsync(vm, bridge, effective);
        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        Assert.IsTrue(recovery.UsesReported("thread-a", effective));
    }

    [TestMethod]
    [DataRow(":danger-full-access")]
    [DataRow("danger-full-access")]
    public async Task ThreadApproval_ReportedDangerousProfileRequiresConfirmation(string profile)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        var effective = new EffectiveApprovalState
        {
            ThreadId = "thread-a",
            ScopeFingerprint = "scope-a",
            IsConfirmed = true,
            ActivePermissionProfile = profile,
        };
        await PublishEffectiveApprovalAsync(vm, bridge, effective);
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold("thread-a");

        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.IsFalse(recovery.UsesReported("thread-a", effective));
        await SendMessageAsync(vm, "unconfirmed dangerous profile", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        Assert.IsTrue(recovery.UsesReported("thread-a", effective));
        await SendMessageAsync(vm, "confirmed dangerous profile", clearComposer: false);
        AssertApprovalTuple(bridge.LastStartTurnRequest, "thread-a", null, null, null);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThreadApproval_ReportedFullCannotConfirmChangedScopeOrPolicy(bool changeScope)
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        var first = new EffectiveApprovalState
        {
            ThreadId = "thread-a", ScopeFingerprint = "scope-a", IsConfirmed = true, Revision = 1,
            SandboxMode = "dangerFullAccess", ApprovalPolicy = "never", ApprovalsReviewer = "user",
        };
        var changed = new EffectiveApprovalState
        {
            ThreadId = "thread-a", ScopeFingerprint = changeScope ? "scope-b" : "scope-a", IsConfirmed = true, Revision = 2,
            SandboxMode = "dangerFullAccess", ApprovalPolicy = changeScope ? "never" : "on-request", ApprovalsReviewer = "user",
        };
        await PublishEffectiveApprovalAsync(vm, bridge, first);
        var recovery = GetPrivateField<PermissionRecoveryState>(vm, "permissionRecovery")!;
        recovery.Hold("thread-a");
        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);

        await PublishEffectiveApprovalAsync(vm, bridge, changed);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        Assert.IsFalse(vm.HasApprovalModeConfirmation, "The old confirmation must be invalidated.");
        Assert.IsFalse(recovery.UsesReported("thread-a", changed));
        await SendMessageAsync(vm, "stale confirmation", clearComposer: false);
        Assert.AreEqual(0, bridge.StartTurnCallCount);

        await RunCommandAsync(vm.UseReportedPermissionsCommand);
        Assert.IsTrue(vm.HasApprovalModeConfirmation, "The changed permissions require fresh confirmation.");
        Assert.IsFalse(recovery.UsesReported("thread-a", changed));
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        Assert.IsFalse(vm.HasApprovalModeConfirmation);
        Assert.IsTrue(recovery.UsesReported("thread-a", changed));
    }

    [TestMethod]
    public async Task ThreadApproval_ConfirmedDeletionRetriesAfterSameOwnerReconnects()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory) { FailNextDelete = true };
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateApprovalViewModel(bridge, workspace, selectionStore: store);
        await PublishApprovalOwnerAsync(bridge);
        await SelectApprovalThreadAsync(vm, bridge, "thread-a");
        vm.SelectedApprovalModeId = "auto";
        await AwaitApprovalOperationsAsync(vm);
        await WaitForAsync(() => vm.CanDeleteSelectedThread);
        await RunCommandAsync(vm.DeleteThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(1, store.DeleteCalls);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Disconnected,
            Target = vm.Status.Target?.Clone(),
        });
        await PublishApprovalOwnerAsync(bridge, owner: "owner-a", generation: 2);
        await WaitForAsync(() => store.DeleteCalls == 2);
        await AwaitApprovalOperationsAsync(vm);
        ThreadApprovalSelectionKey key = ThreadApprovalSelectionKey.TryCreate(
            "owner-a", ConnectionTargetKind.Local, null, workspace.WorkspaceDirectory, "thread-a")!;
        Assert.AreEqual(2, store.DeleteCalls);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.LoadAsync(key)).Status);
    }

#pragma warning disable VSTHRD001 // This test creates and shuts down its own STA dispatcher.
    [TestMethod]
    public async Task ThreadApproval_StoreWorkDoesNotRunOnTheUiThread()
    {
        using var workspace = new ApprovalSelectionWorkspace();
        var loadThreadIds = new System.Collections.Concurrent.ConcurrentBag<int>();
        var store = new FailingApprovalSelectionStore(workspace.StoreDirectory)
        {
            OnLoad = () => loadThreadIds.Add(Environment.CurrentManagedThreadId),
        };
        var bridge = new FakeWorkerBridge();
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            System.Windows.Threading.Dispatcher dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            ready.TrySetResult(dispatcher);
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        System.Windows.Threading.Dispatcher? uiDispatcher = null;
        ChatViewModel? vm = null;
        Exception? cleanupFailure = null;
        try
        {
            uiDispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            vm = await uiDispatcher.InvokeAsync(() => CreateApprovalViewModel(bridge, workspace, selectionStore: store))
                .Task.WaitAsync(TimeSpan.FromSeconds(10));
            await uiDispatcher.InvokeAsync(() => PublishApprovalOwnerAsync(bridge)).Task.Unwrap()
                .WaitAsync(TimeSpan.FromSeconds(10));
            await uiDispatcher.InvokeAsync(() => { vm.SelectedThread = new ThreadSummary { Id = "thread-a" }; })
                .Task.WaitAsync(TimeSpan.FromSeconds(10));
            await AwaitApprovalOperationsAsync(vm);
            Assert.IsFalse(loadThreadIds.IsEmpty);
            Assert.IsTrue(loadThreadIds.All(id => id != uiThread.ManagedThreadId));
        }
        finally
        {
            try
            {
                if (uiDispatcher is not null && vm is not null)
                {
                    await uiDispatcher.InvokeAsync(vm.Dispose).Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
            try
            {
                uiDispatcher?.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Send);
                if (!await Task.Run(() => uiThread.Join(TimeSpan.FromSeconds(10))))
                {
                    cleanupFailure ??= new TimeoutException("The test dispatcher did not stop.");
                }
            }
            catch (Exception exception)
            {
                cleanupFailure ??= exception;
            }
        }

        Assert.IsNull(cleanupFailure, cleanupFailure?.ToString());
    }
#pragma warning restore VSTHRD001

    private static Task PublishEffectiveApprovalAsync(ChatViewModel vm, FakeWorkerBridge bridge, EffectiveApprovalState effective)
        => bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = effective.ThreadId,
            Target = vm.Status.Target?.Clone(),
            EffectiveApprovalState = effective,
        });
    private static async Task AwaitApprovalOperationsAsync(ChatViewModel vm)
        => await vm.WaitForThreadApprovalOperationsAsync().WaitAsync(TimeSpan.FromSeconds(10));

    private static ChatViewModel CreateApprovalViewModel(FakeWorkerBridge bridge, ApprovalSelectionWorkspace workspace, string defaultMode = "ask", IThreadApprovalSelectionStore? selectionStore = null)
    {
        bridge.UseLegacyApprovalFixture = false;
        var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = defaultMode }),
            threadApprovalSelectionStore: selectionStore ?? new ThreadApprovalSelectionStore(workspace.StoreDirectory),
            deleteThreadConfirmationPrompt: static (_, _) => Task.FromResult(true));
        SetWorkingDirectory(vm, workspace.WorkspaceDirectory);
        return vm;
    }

    private static async Task PublishApprovalOwnerAsync(
        FakeWorkerBridge bridge,
        string owner = "owner-a",
        long generation = 1,
        string? remoteFingerprint = null)
    {
        WorkerStatus status = OwnerStatus($"partition-{owner}", generation, generation);
        if (remoteFingerprint is not null)
        {
            status.Target!.Kind = ConnectionTargetKind.Remote;
            status.Target.Fingerprint = remoteFingerprint;
        }

        bridge.AccountStatusResult = new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = owner,
        };
        await bridge.PublishStateAsync(status);
        await bridge.PublishAccountAsync(bridge.AccountStatusResult, status);
    }

    private static async Task SelectApprovalThreadAsync(ChatViewModel vm, FakeWorkerBridge bridge, string threadId)
    {
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = threadId,
            Target = vm.Status.Target?.Clone(),
        });
        await AwaitApprovalOperationsAsync(vm);
        await EnsureExplicitJoinAsync(vm);
        await AwaitApprovalOperationsAsync(vm);
    }

    private static void AssertApprovalTuple(
        StartTurnRequest? request,
        string threadId,
        string? policy,
        string? reviewer,
        string? sandbox)
    {
        Assert.IsNotNull(request);
        Assert.AreEqual(threadId, request.ThreadId);
        Assert.AreEqual(policy, request.ApprovalPolicy);
        Assert.AreEqual(reviewer, request.ApprovalsReviewer);
        Assert.AreEqual(sandbox, request.SandboxMode);
        Assert.IsNull(request.Permissions);
    }

    private sealed class FailingApprovalSelectionStore(string root) : IThreadApprovalSelectionStore
    {
        private readonly ThreadApprovalSelectionStore inner = new(root);
        private int failNextDelete;
        private int deleteCalls;
        private int loadCalls;
        private int saveCalls;
        private readonly TaskCompletionSource<bool> releaseSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ThreadApprovalSelectionResult> delayedLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool FailNextDelete
        {
            init => failNextDelete = value ? 1 : 0;
        }

        public bool DelayFirstSave { get; init; }
        public bool SaveStarted => Volatile.Read(ref saveCalls) > 0;
        public void ReleaseSave() => releaseSave.TrySetResult(true);
        public Task<ThreadApprovalSelectionResult> DeleteUnderlyingAsync(ThreadApprovalSelectionKey key) => inner.DeleteAsync(key);
        public bool DelayFirstLoad { get; init; }
        public Action? OnLoad { get; init; }
        public int LoadCalls => Volatile.Read(ref loadCalls);
        public void CompleteDelayedLoad(ThreadApprovalSelectionResult result) => delayedLoad.TrySetResult(result);

        public int DeleteCalls => Volatile.Read(ref deleteCalls);

        public Task<ThreadApprovalSelectionResult> LoadAsync(ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default)
        {
            OnLoad?.Invoke();
            int call = Interlocked.Increment(ref loadCalls);
#pragma warning disable VSTHRD003 // The fake deliberately delays the first store read.
            return DelayFirstLoad && call == 1 ? delayedLoad.Task : inner.LoadAsync(key, cancellationToken);
#pragma warning restore VSTHRD003
        }

        public async Task<ThreadApprovalSelectionResult> SaveAsync(
            ThreadApprovalSelectionKey key, string approvalModeId, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref saveCalls);
            if (DelayFirstSave && call == 1)
            {
#pragma warning disable VSTHRD003 // The fake deliberately delays the first save.
                await releaseSave.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            return await inner.SaveAsync(key, approvalModeId, cancellationToken).ConfigureAwait(false);
        }

        public Task<ThreadApprovalSelectionResult> DeleteAsync(ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref deleteCalls);
            return Interlocked.Exchange(ref failNextDelete, 0) == 1
                ? Task.FromResult(new ThreadApprovalSelectionResult(null, ThreadApprovalSelectionStatus.StorageUnavailable))
                : inner.DeleteAsync(key, cancellationToken);
        }

        public void ClearSession() => inner.ClearSession();
    }

    private sealed class ApprovalSelectionWorkspace : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"codex-approval-tests-{Guid.NewGuid():N}");

        public ApprovalSelectionWorkspace()
        {
            Directory.CreateDirectory(WorkspaceDirectory);
        }

        public string WorkspaceDirectory => Path.Combine(root, "workspace");

        public string StoreDirectory => Path.Combine(root, "settings");

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
