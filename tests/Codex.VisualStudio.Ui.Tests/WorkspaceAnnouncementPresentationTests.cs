using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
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

            viewModel.DismissWorkspaceAnnouncementCommand.Execute(null);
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

        viewModel.DismissWorkspaceAnnouncementCommand.Execute(null);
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
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(null);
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
        viewModel.DismissWorkspaceAnnouncementCommand.Execute(null);
        await WaitForAnnouncementAsync(() => !viewModel.HasWorkspaceAnnouncement);
        Assert.AreEqual(1024, settings.Settings.DismissedWorkspaceAnnouncementKeys.Count);
        Assert.IsFalse(settings.Settings.DismissedWorkspaceAnnouncementKeys.Contains("0"));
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

    private static async Task WaitForAnnouncementAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(condition(), "The announcement presentation did not settle.");
    }
}
