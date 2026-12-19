using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task WorkspaceAnnouncements_WrapSanitizeAndPersistDismissals()
    {
        var settings = new MemorySettingsStore(new ExtensionSettings());
        var bridge = new FakeWorkerBridge();
        using (var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings))
        {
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

        var nextBridge = new FakeWorkerBridge();
        using var next = new ChatViewModel(nextBridge, autoConnect: false, settingsStore: settings);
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
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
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
