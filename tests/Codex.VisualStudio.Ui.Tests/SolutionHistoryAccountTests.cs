using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task SolutionHistoryReappliesFilterWhenAccountArrivesAfterFirstPage()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "example.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var ready = new WorkerStatus { State = WorkerConnectionState.Ready, Target = target };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
            ListThreadsHandler = (cursor, _) => Task.FromResult(cursor is null
                ? new ThreadPage { Threads = [new ThreadSummary { Id = "legacy" }], NextCursor = "more" }
                : new ThreadPage { Threads = [new ThreadSummary { Id = "saved" }] }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        viewModel.OriginStore.Remember("verified", target, "saved", solution);
        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        Assert.AreEqual(0, viewModel.Threads.Count);

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = "verified",
        }, ready);

        Assert.AreEqual("saved", viewModel.Threads.Single().Id);
        Assert.AreEqual("example.slnx", viewModel.ThreadRows.Single().OriginLabel);
    }

    [TestMethod]
    public async Task SolutionHistorySearchIntersectsOriginArchiveAndSection()
    {
        using var directory = new TemporaryHistoryDirectory();
        string solution = Path.Combine(directory.Root, "current.slnx");
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = request.Archived && request.SectionId == "selected"
                    ? [new ThreadSummary { Id = "match" }, new ThreadSummary { Id = "legacy" }] : [],
            }),
            SearchThreadsHandler = (_, _) => Task.FromResult(new ThreadSearchResult
            {
                Results = [
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "outside-section" } },
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "legacy" } },
                    new ThreadSearchHit { Thread = new ThreadSummary { Id = "match" } },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("owner", target, "match", solution);
        vm.OriginStore.Remember("owner", target, "outside-section", solution);
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory.Root));
        vm.ShowArchivedThreads = true;
        vm.SelectedThreadSectionId = "selected";
        vm.HistorySearchText = "needle";
        await RunCommandAsync(vm.SearchHistoryCommand);
        Assert.AreEqual("match", vm.Threads.Single().Id);
    }

    [TestMethod]
    public async Task SolutionHistoryKeepsNewThreadWithItsOriginalSolutionAcrossSwitches()
    {
        using var directory = new TemporaryHistoryDirectory();
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        FakeWorkerBridge CreateBridge() => new()
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [
                    new ThreadSummary { Id = "thread-1", Cwd = directory.Root },
                    new ThreadSummary { Id = "legacy", Cwd = directory.Root },
                ],
            }),
        };
        using var vm = new ChatViewModel(CreateBridge(), autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()), bridgeFactory: CreateBridge)
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        var sample = new WorkspaceIdentity(Path.Combine(directory.Root, "sample.slnx"), directory.Root);
        await vm.ObserveWorkspaceAsync(sample);
        await RunCommandAsync(vm.NewThreadCommand);
        Assert.AreEqual(sample.Path, new ThreadOriginStore(directory.Root).Find("owner", target, "thread-1"));
        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory.Root, "another.slnx"), directory.Root));
        Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, vm.SelectedThreadListScopeId);
        Assert.AreEqual(0, vm.Threads.Count);
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        Assert.AreEqual("sample.slnx", vm.ThreadRows.Single(row => row.Id == "thread-1").OriginLabel);
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == "legacy").HasOriginLabel);

        await vm.ObserveWorkspaceAsync(sample);
        Assert.AreEqual("thread-1", vm.Threads.Single().Id);
    }

    private sealed class TemporaryHistoryDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("codex-account-history-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
