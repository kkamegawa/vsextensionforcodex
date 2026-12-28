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
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        Assert.AreEqual(2, vm.Threads.Count);
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentSolutionScopeId;
        Assert.AreEqual("match", vm.Threads.Single().Id);
        Assert.AreEqual("needle", vm.HistorySearchText);
        Assert.IsTrue(vm.ShowArchivedThreads);
        Assert.AreEqual("selected", vm.SelectedThreadSectionId);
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
                ReadStatesAvailable = true,
                ReadStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal)
                {
                    ["thread-1"] = new() { Kind = ThreadReadStateKind.UnreadTurn, Revision = "unread" },
                },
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
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == "thread-1").IsUnread);

        await vm.ObserveWorkspaceAsync(sample);
        Assert.AreEqual("thread-1", vm.Threads.Single().Id);
        Assert.IsTrue(vm.ThreadRows.Single().IsUnread);
    }

    [TestMethod]
    public async Task SolutionScopeAndResetDismissFilteredPreviewBeforeRefreshCompletes()
    {
        using var directory = new TemporaryHistoryDirectory();
        var target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local };
        var solution = new WorkspaceIdentity(Path.Combine(directory.Root, "current.slnx"), directory.Root);
        var page = new ThreadPage
        {
            Threads = [
                new ThreadSummary { Id = "current", Cwd = directory.Root },
                new ThreadSummary { Id = "other", Cwd = Path.Combine(directory.Root, "elsewhere") },
            ],
        };
        bool failRefresh = false;
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready, Target = target }),
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "owner" },
            ListThreadsHandler = (_, _) => failRefresh
                ? Task.FromException<ThreadPage>(new IOException("History unavailable"))
                : Task.FromResult(page),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            OriginStore = new ThreadOriginStore(directory.Root),
        };
        vm.OriginStore.Remember("owner", target, "current", solution.Path);
        ThreadListScopeOption all = vm.ThreadListScopes.Single();
        await vm.ObserveWorkspaceAsync(solution);
        await RunCommandAsync(vm.ToggleHistoryCommand);
        ThreadListScopeOption current = vm.ThreadListScopes.Single(option => option.Id == ChatViewModel.CurrentSolutionScopeId);
        Assert.AreSame(current, vm.SelectedThreadListScope);
        Assert.AreSame(all, vm.ThreadListScopes.Single(option => option.Id == ChatViewModel.AllConversationsScopeId));
        foreach (bool reset in new[] { false, true })
        {
            vm.SelectedThreadListScope = all;
            ThreadHistoryRowViewModel stale = vm.ThreadRows.Single(row => row.Id == "other");
            vm.SelectedThreadRow = stale;
            vm.IsHistoryDetailsExpanded = true;
            Assert.IsTrue(vm.ShowHistoryDetails);
            await RunCommandAsync(vm.JoinThreadCommand);
            Assert.IsTrue(vm.HasOriginConfirmation);
            string prompt = vm.OriginConfirmationId;
            failRefresh = true;
            if (reset)
            {
                await RunCommandAsync(vm.ResetHistoryViewCommand);
            }
            else
            {
                vm.SelectedThreadListScope = current;
            }
            failRefresh = false;
            vm.SelectedThreadListScope = null;
            vm.SelectedThreadRow = stale;
            await RunCommandAsync(vm.OriginJoinCommand, prompt);
            Assert.AreSame(current, vm.SelectedThreadListScope);
            Assert.AreEqual("current", vm.ThreadRows.Single().Id);
            Assert.IsNull(vm.SelectedThread);
            Assert.IsNull(vm.SelectedThreadRow);
            Assert.IsFalse(vm.HasOriginConfirmation);
            Assert.IsFalse(vm.IsHistoryDetailsExpanded);
            Assert.IsFalse(vm.ShowHistoryDetails);
            Assert.IsNull(bridge.LastResumedThreadId);
        }

        vm.SelectedThreadListScope = all;
        vm.SelectedThreadRow = vm.ThreadRows.Single(row => row.Id == "other");
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(vm.OriginJoinCommand, vm.OriginConfirmationId);
        await RunCommandAsync(vm.ResetHistoryViewCommand);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.IsTrue(vm.HasOriginBanner);
        Assert.IsFalse(vm.ShowHistoryDetails);
        Assert.AreEqual("current", vm.ThreadRows.Single().Id);
        Assert.AreSame(current, vm.SelectedThreadListScope);
    }

    [TestMethod]
    public void RememberDoesNotCreateMissingLeafUnderRedirectedAncestor()
    {
        using var directory = new TemporaryHistoryDirectory();
        string target = Path.Combine(directory.Root, "outside");
        string link = Path.Combine(directory.Root, "redirected");
        Directory.CreateDirectory(target);
        CreateDirectoryLink(link, target);

        try
        {
            var store = new ThreadOriginStore(Path.Combine(link, "missing", "ThreadOrigins"));
            store.Remember("account-a", new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local }, "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));

            Assert.IsFalse(Directory.Exists(Path.Combine(target, "missing")),
                "A missing storage leaf must not be created through a redirected ancestor.");
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }
    }

    private sealed class TemporaryHistoryDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("codex-account-history-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
