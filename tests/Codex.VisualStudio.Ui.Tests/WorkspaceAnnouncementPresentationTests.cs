using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task WorkspaceAnnouncements_RetiredBridgeCannotReplaceCurrentWorkspaceNotice()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex announcement workspace switch {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string firstSolution = Path.Combine(directory, "first.slnx");
            string secondSolution = Path.Combine(directory, "second.slnx");
            await File.WriteAllTextAsync(firstSolution, "<Solution />");
            await File.WriteAllTextAsync(secondSolution, "<Solution />");

            WorkerStatus sharedOwner = ReadyOwnerStatus(7, "shared-announcement-owner");
            var retiredBridge = new FakeWorkerBridge();
            var currentBridge = new FakeWorkerBridge
            {
                ConnectHandler = () => Task.FromResult(sharedOwner),
                AccountStatusResult = new AccountStatus { State = AccountState.SignedIn },
                GetWorkspaceAnnouncementsHandler = (_, _) => Task.FromResult(Snapshot(1, "shared-scope", "current")),
            };
            using var viewModel = new ChatViewModel(
                retiredBridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()),
                bridgeFactory: () => currentBridge);

            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(firstSolution, directory));
            await retiredBridge.PublishStateAsync(sharedOwner);
            await retiredBridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "shared-scope", "retired"), sharedOwner);
            Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task> retiredCallback =
                retiredBridge.CaptureWorkspaceAnnouncementCallbacks().Single();

            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(secondSolution, directory));
            await currentBridge.PublishStateAsync(sharedOwner);
            await currentBridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, sharedOwner);
            await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "current");

            await retiredCallback(Notification(Snapshot(2, "shared-scope", "late retired notice"), sharedOwner));

            Assert.AreEqual("current", viewModel.WorkspaceAnnouncementTitle,
                "A delayed callback from the retired bridge must be rejected even when its generation identifiers match the current bridge.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_DismissesThroughServerAndSuppressesOlderReads()
    {
        var gateway = new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "gateway-scope",
            MessageId = "message-1",
            Message = "Gateway notice",
        };
        DismissGatewayWorkspaceAnnouncementRequest? dismissed = null;
        int gatewayReadCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                gatewayReadCount++;
                return Task.FromResult(gateway);
            },
            DismissGatewayAnnouncementHandler = (request, _) =>
            {
                dismissed = request;
                return Task.FromResult(true);
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement && viewModel.WorkspaceAnnouncementMessage == "Gateway notice");
        int readsBeforeTransition = gatewayReadCount;
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await Task.Delay(50);
        Assert.AreEqual(readsBeforeTransition, gatewayReadCount, "Busy-to-Ready should respect the one-minute read throttle.");
        string actionId = viewModel.WorkspaceAnnouncementActionId;
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(actionId);

        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        Assert.IsNotNull(dismissed);
        Assert.AreEqual("gateway-scope", dismissed.ScopeId);
        Assert.AreEqual("message-1", dismissed.MessageId);

        // A read that still contains the dismissed publication cannot bring it back.
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await Task.Delay(50);
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);

        gateway = new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "gateway-scope",
            MessageId = "message-2",
            Message = "New gateway notice",
        };
        await RefreshGatewayAnnouncementAsync(viewModel, force: true);
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementMessage == "New gateway notice");
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_HidesAfterThreeConsecutiveReadFailures()
    {
        int readCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                readCount++;
                if (readCount > 1)
                {
                    throw new InvalidOperationException("Gateway read failed.");
                }

                return Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot
                {
                    ScopeId = "scope",
                    MessageId = "message",
                    Message = "Gateway notice",
                });
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement);

        await RefreshGatewayAnnouncementAsync(viewModel, force: true);
        Assert.IsTrue(viewModel.HasWorkspaceAnnouncement);
        Assert.IsTrue(viewModel.IsWorkspaceAnnouncementStale);
        await RefreshGatewayAnnouncementAsync(viewModel, force: true);
        Assert.IsTrue(viewModel.HasWorkspaceAnnouncement);
        await RefreshGatewayAnnouncementAsync(viewModel, force: true);
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_ThrottlesPeriodicReadsWhenNotVisible()
    {
        int readCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                readCount++;
                return Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot());
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await Task.Delay(50);
        int initialReads = readCount;
        await RefreshGatewayAnnouncementAsync(viewModel, periodic: true);
        Assert.AreEqual(initialReads, readCount);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_PeriodicallyRecoversFromAnEmptyRead()
    {
        int readCount = 0;
        GatewayWorkspaceAnnouncementSnapshot snapshot = new();
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                readCount++;
                return Task.FromResult(snapshot);
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => readCount > 0);
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);

        snapshot = new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "scope",
            MessageId = "new-message",
            Message = "New gateway notice",
        };
        System.Reflection.FieldInfo lastReadAt = typeof(ChatViewModel).GetField(
            "gatewayAnnouncementLastReadAt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find the last gateway read timestamp.");
        lastReadAt.SetValue(viewModel, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5));
        await RefreshGatewayAnnouncementAsync(viewModel, periodic: true);

        Assert.AreEqual(2, readCount);
        Assert.AreEqual("New gateway notice", viewModel.WorkspaceAnnouncementMessage);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_SameOwnerInvalidationAllowsImmediateRefresh()
    {
        int readCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                readCount++;
                return Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot
                {
                    ScopeId = "scope",
                    MessageId = "message",
                    Message = "Gateway notice",
                });
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement);
        int previousReadCount = readCount;

        System.Reflection.MethodInfo invalidate = typeof(ChatViewModel).GetMethod(
            "InvalidateWorkspaceAnnouncements",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find the announcement invalidation method.");
        invalidate.Invoke(viewModel, null);
        await RefreshGatewayAnnouncementAsync(viewModel);

        Assert.AreEqual(previousReadCount + 1, readCount);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_HidesAfterFifteenMinutesOfReadFailures()
    {
        int readCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                readCount++;
                if (readCount > 1)
                {
                    throw new InvalidOperationException("Gateway read failed.");
                }

                return Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot
                {
                    ScopeId = "scope",
                    MessageId = "message",
                    Message = "Gateway notice",
                });
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement);
        await RefreshGatewayAnnouncementAsync(viewModel, force: true);

        System.Reflection.FieldInfo firstFailureAt = typeof(ChatViewModel).GetField(
            "gatewayAnnouncementFirstFailureAt",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find gateway failure timestamp.");
        firstFailureAt.SetValue(viewModel, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(15));
        await RefreshGatewayAnnouncementAsync(viewModel, force: true);
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_DoesNotApplyReadAfterWorkerBecomesUnusable()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<GatewayWorkspaceAnnouncementSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var bridge = new FakeWorkerBridge
        {
            #pragma warning disable VSTHRD003
            GetGatewayAnnouncementHandler = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                readStarted.TrySetResult();
                return releaseRead.Task;
            },
            #pragma warning restore VSTHRD003
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        #pragma warning disable VSTHRD003
        Task refresh = Task.Run(async () => await RefreshGatewayAnnouncementAsync(viewModel, force: true));
        #pragma warning restore VSTHRD003
        await Task.Delay(50);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Degraded });
        releaseRead.TrySetResult(new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "scope",
            MessageId = "message",
            Message = "A stale announcement",
        });
#pragma warning disable VSTHRD003
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
#pragma warning restore VSTHRD003

        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(string.Empty, viewModel.WorkspaceAnnouncementMessage);
        Assert.IsTrue(reads >= 1);
    }
    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_FailedDismissalRemainsRetryable()
    {
        int dismissCount = 0;
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (_, _) => Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot
            {
                ScopeId = "gateway-scope",
                MessageId = "message-1",
                Message = "Gateway notice",
            }),
            DismissGatewayAnnouncementHandler = (_, _) =>
            {
                dismissCount++;
                return Task.FromResult(false);
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementMessage == "Gateway notice");

        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => dismissCount == 1 && viewModel.HasWorkspaceAnnouncement && viewModel.DismissWorkspaceAnnouncementCommand.CanExecute);

        Assert.IsTrue(viewModel.DismissWorkspaceAnnouncementCommand.CanExecute);
        Assert.AreEqual(1, dismissCount);

        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => dismissCount == 2 && viewModel.HasWorkspaceAnnouncement && viewModel.DismissWorkspaceAnnouncementCommand.CanExecute);
        Assert.AreEqual(2, dismissCount);
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_OwnerChangeIgnoresPreviousOwnersRead()
    {
        var oldRead = new TaskCompletionSource<GatewayWorkspaceAnnouncementSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRead = new TaskCompletionSource<GatewayWorkspaceAnnouncementSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            GetGatewayAnnouncementHandler = (request, _) => request.OwnerGeneration == 1
                ? StartReadAsync(oldReadStarted, oldRead.Task)
                : StartReadAsync(newReadStarted, newRead.Task),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus ownerA = OwnerStatus("gateway-owner-a", 1, 1);
        WorkerStatus ownerB = OwnerStatus("gateway-owner-b", 2, 2);

        await bridge.PublishStateAsync(ownerA);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, ownerA);
        await oldReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await bridge.PublishStateAsync(ownerB);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, ownerB);
        await newReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        newRead.SetResult(new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "scope-b",
            MessageId = "message-b",
            Message = "New owner notice",
        });
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementMessage == "New owner notice");

        oldRead.SetResult(new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = "scope-a",
            MessageId = "message-a",
            Message = "Old owner notice",
        });
        await Task.Delay(50);

        Assert.AreEqual("New owner notice", viewModel.WorkspaceAnnouncementMessage);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_DismissalSelectsNextItemAfterCurrent()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first", "second", "third"));

        viewModel.NextWorkspaceAnnouncementCommand.Execute(null);
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "second");
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);

        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "third");
        viewModel.NextWorkspaceAnnouncementCommand.Execute(null);
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "first");
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_SameRevisionSnapshotRestoresAfterEmptyWorkerRead()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "first");

        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => Task.FromResult(new ManagedWorkspaceAnnouncements());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);

        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => Task.FromResult(Snapshot(1, "scope", "first"));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "first");
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_WrapSanitizeAndPersistDismissals()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings());
        var bridge = new FakeWorkerBridge { UseLegacyApprovalFixture = false };
        using (var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings))
        {
            await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
            await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
            await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first", "second"));
            Assert.IsTrue(viewModel.HasMultipleWorkspaceAnnouncements);
            Assert.AreEqual("first", viewModel.WorkspaceAnnouncementTitle);
            Assert.IsFalse(viewModel.WorkspaceAnnouncementMessage.Contains('\u001b'));

            viewModel.NextWorkspaceAnnouncementCommand.Execute(null);
            await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "second");
            viewModel.NextWorkspaceAnnouncementCommand.Execute(null);
            await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "first");

            viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
            await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "second");
            Assert.AreEqual(1, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);
            Assert.AreEqual(64, settings.Settings.DismissedWorkspaceAnnouncementKeys[0].Length);
            Assert.IsFalse(settings.Settings.DismissedWorkspaceAnnouncementKeys[0].Contains("first", StringComparison.Ordinal));
        }

        var nextBridge = new FakeWorkerBridge { UseLegacyApprovalFixture = false };
        using var next = new ChatViewModel(nextBridge, autoConnect: false, settingsStore: settings);
        await nextBridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await nextBridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await nextBridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "new-scope", "first", "second"));
        Assert.AreEqual("second", next.WorkspaceAnnouncementTitle);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_RejectStaleDismissalAndOutOfOrderSnapshots()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings());
        var validation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls completion of the simulated RPC.
        var bridge = new FakeWorkerBridge { ValidateAnnouncementHandler = _ => validation.Task };
#pragma warning restore VSTHRD003
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));

        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        ManagedWorkspaceAnnouncements changed = Snapshot(3, "scope", "replacement");
        changed.IsStale = true;
        await bridge.PublishWorkspaceAnnouncementsAsync(changed);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope", "obsolete"));
        validation.SetResult(true);
        await WaitForAnnouncementAsync(() => viewModel.DismissWorkspaceAnnouncementCommand.CanExecute);
        Assert.AreEqual("replacement", viewModel.WorkspaceAnnouncementTitle);
        Assert.IsTrue(viewModel.IsWorkspaceAnnouncementStale);
        Assert.AreEqual(0, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected });
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_StorageFailureKeepsDismissalForThisSession()
    {
        var settings = new FailingAnnouncementSettingsStore();
        var bridge = new FakeWorkerBridge { UseLegacyApprovalFixture = false };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(0, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);

        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope", "first"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        ManagedWorkspaceAnnouncements changed = Snapshot(3, "scope", "first");
        changed.Items[0].Message = "Changed content";
        await bridge.PublishWorkspaceAnnouncementsAsync(changed);
        Assert.IsTrue(viewModel.HasWorkspaceAnnouncement);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_RequireSignInAndRecoverTheSameScope()
    {
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);

        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope", "first"));
        Assert.IsTrue(viewModel.HasWorkspaceAnnouncement);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking });
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        var verified = new TaskCompletionSource<ManagedWorkspaceAnnouncements>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the simulated Worker response.
        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => verified.Task;
#pragma warning restore VSTHRD003
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        verified.SetResult(Snapshot(3, "scope", "first"));
        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Degraded });
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => viewModel.HasWorkspaceAnnouncement);

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedOut });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(4, "scope", "old"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        var newAccount = new TaskCompletionSource<ManagedWorkspaceAnnouncements>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the simulated Worker response.
        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => newAccount.Task;
#pragma warning restore VSTHRD003
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(4, "scope", "old"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        newAccount.SetResult(Snapshot(5, "new-scope", "new"));
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "new");
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(4, "scope", "old"));
        Assert.AreEqual("new", viewModel.WorkspaceAnnouncementTitle);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_OwnerChangeWaitsForTheNewAccount()
    {
        var accountRead = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the simulated Worker response.
        var bridge = new FakeWorkerBridge { GetAccountStatusHandler = _ => accountRead.Task };
#pragma warning restore VSTHRD003
        bridge.GetWorkspaceAnnouncementsHandler = (request, _) => Task.FromResult(
            request.OwnerGeneration == 2 ? Snapshot(1, "scope-b", "second") : Snapshot(1, "scope-a", "first"));
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus ownerA = OwnerStatus("announcement-owner-a", 1, 1);
        WorkerStatus ownerB = OwnerStatus("announcement-owner-b", 2, 2);
        await bridge.PublishStateAsync(ownerA);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope-a", "first"));
        Assert.IsTrue(viewModel.HasWorkspaceAnnouncement);

        await bridge.PublishStateAsync(ownerB);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope-b", "second"));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn }, ownerA);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope-b", "second"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);

        accountRead.SetResult(new AccountStatus { State = AccountState.SignedIn });
        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "second");
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope-a", "old"), ownerA);
        Assert.AreEqual("second", viewModel.WorkspaceAnnouncementTitle);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_EmptyReadCannotOverrideANewerNotification()
    {
        var bridge = new FakeWorkerBridge { UseLegacyApprovalFixture = false };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        var read = new TaskCompletionSource<ManagedWorkspaceAnnouncements>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls the simulated Worker response.
        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => read.Task;
#pragma warning restore VSTHRD003
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope", "second"));
        read.SetResult(new ManagedWorkspaceAnnouncements());
        await Task.Delay(50);
        Assert.AreEqual("second", viewModel.WorkspaceAnnouncementTitle);

        bridge.GetWorkspaceAnnouncementsHandler = (_, _) => Task.FromResult(new ManagedWorkspaceAnnouncements());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_PersistedDismissalsAreBounded()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings
        {
            DismissedWorkspaceAnnouncementKeys = Enumerable.Range(0, 1024).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList(),
        });
        var bridge = new FakeWorkerBridge { UseLegacyApprovalFixture = false };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(1024, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);
        Assert.IsFalse(settings.Settings.DismissedWorkspaceAnnouncementKeys.Contains("0"));
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_ConfirmedRemovalInvalidatesDismissal()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings());
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(1, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);

        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope"));
        Assert.AreEqual(0, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(3, "scope", "first"));
        Assert.AreEqual("first", viewModel.WorkspaceAnnouncementTitle);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_ScopeChangeKeepsPersistedDismissalsAcrossStaleSnapshots()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings());
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope-a", "first"));
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(viewModel.WorkspaceAnnouncementActionId);
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        string persistedKey = settings.Settings.DismissedWorkspaceAnnouncementKeys.Single();

        ManagedWorkspaceAnnouncements staleB = Snapshot(2, "scope-b", "second");
        staleB.IsStale = true;
        await bridge.PublishWorkspaceAnnouncementsAsync(staleB);
        Assert.AreEqual(persistedKey, settings.Settings.DismissedWorkspaceAnnouncementKeys.Single());
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(3, "scope-b", "second"));
        Assert.AreEqual(persistedKey, settings.Settings.DismissedWorkspaceAnnouncementKeys.Single());

        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(4, "scope-a", "first"));
        Assert.IsFalse(viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(persistedKey, settings.Settings.DismissedWorkspaceAnnouncementKeys.Single());
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_DismissalRejectsAnActionForAReplacedNotice()
    {
        int validations = 0;
        var bridge = new FakeWorkerBridge
        {
            ValidateAnnouncementHandler = _ =>
            {
                validations++;
                return Task.FromResult(true);
            },
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));
        string oldActionId = viewModel.WorkspaceAnnouncementActionId;
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(2, "scope", "replacement"));

        viewModel.DismissWorkspaceAnnouncementCommand.Execute(oldActionId);
        await Task.Delay(50);

        Assert.AreEqual(0, validations);
        Assert.AreEqual("replacement", viewModel.WorkspaceAnnouncementTitle);
    }

    [TestMethod]
    public async Task WorkspaceAnnouncements_ReconcilesNotificationsWithVerifiedSnapshot()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verified = new TaskCompletionSource<ManagedWorkspaceAnnouncements>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test controls completion of the simulated RPC.
        var bridge = new FakeWorkerBridge
        {
            GetWorkspaceAnnouncementsHandler = (_, _) =>
            {
                readStarted.TrySetResult();
                return verified.Task;
            },
        };
#pragma warning restore VSTHRD003
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(1, "scope", "first"));

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking });
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await bridge.PublishWorkspaceAnnouncementsAsync(Snapshot(3, "scope", "newer"));
        verified.SetResult(Snapshot(2, "scope", "older"));

        await WaitForAnnouncementAsync(() => viewModel.WorkspaceAnnouncementTitle == "newer");
        Assert.AreEqual("newer", viewModel.WorkspaceAnnouncementTitle);
    }

    private sealed class FailingAnnouncementSettingsStore : IExtensionSettingsStore
    {
        public ExtensionSettings Settings { get; } = new();
        public ExtensionSettings Load() => Settings;
        public void Save(ExtensionSettings settings) => throw new System.IO.IOException("Storage unavailable.");
    }

    private static ManagedWorkspaceAnnouncements Snapshot(long revision, string scope, params string[] titles)
        => new()
        {
            Revision = revision,
            ScopeId = scope,
            Items = titles.Select(title => new ManagedWorkspaceAnnouncement
            {
                ActionId = title,
                SessionDismissalKey = scope + title,
                DismissalKey = title,
                Title = title,
                Message = "\u001b[31mMessage " + title,
            }).ToList(),
        };

#pragma warning disable VSTHRD003 // The test controls when the simulated app-server response completes.
    private static async Task<GatewayWorkspaceAnnouncementSnapshot> StartReadAsync(
        TaskCompletionSource started,
        Task<GatewayWorkspaceAnnouncementSnapshot> response)
    {
        started.TrySetResult();
        return await response.ConfigureAwait(false);
    }
#pragma warning restore VSTHRD003

    private static async Task RefreshGatewayAnnouncementAsync(ChatViewModel viewModel, bool force = false, bool periodic = false)
    {
        System.Reflection.MethodInfo method = typeof(ChatViewModel).GetMethod(
            "RefreshGatewayWorkspaceAnnouncementAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find the gateway announcement refresh method.");
        await (Task)method.Invoke(viewModel, [force, periodic])!;
    }

    private static async Task WaitForAnnouncementAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(condition(), "The announcement presentation did not settle.");
    }
}
