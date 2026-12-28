using System.Collections.Specialized;
using System.IO;
using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private static readonly string[] ExpectedReconciledHistoryRowIds = ["thread-b", "thread-a", "thread-c"];
    private static readonly NotifyCollectionChangedAction[] ExpectedHistorySourceDiffActions =
        [NotifyCollectionChangedAction.Move, NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Add];
    private static readonly NotifyCollectionChangedAction[] ExpectedHistoryRowDiffActions =
        [NotifyCollectionChangedAction.Move, NotifyCollectionChangedAction.Add];
    private static readonly NotifyCollectionChangedAction[] ExpectedHistoryRemovalActions =
        [NotifyCollectionChangedAction.Move, NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Remove];
    private static readonly string[] ExpectedHistoryPresentationChanges =
        [nameof(ThreadHistoryRowViewModel.Preview), nameof(ThreadHistoryRowViewModel.Cwd),
            nameof(ThreadHistoryRowViewModel.SearchSnippet), nameof(ThreadHistoryRowViewModel.SectionName),
            nameof(ThreadHistoryRowViewModel.AccessibilityName)];
    private static readonly string[] ExpectedHistoryTitleChanges =
        [nameof(ThreadHistoryRowViewModel.Preview), nameof(ThreadHistoryRowViewModel.AccessibilityName)];
    private static readonly string[] ExpectedUnreadStateChanges =
        [nameof(ThreadHistoryRowViewModel.IsUnread), nameof(ThreadHistoryRowViewModel.ReadStateBadgeText),
            nameof(ThreadHistoryRowViewModel.AccessibilityName)];

    [TestMethod]
    public void ThreadHistoryRow_UpdateThreadNotifiesOnlyChangedPresentationProperties()
    {
        var original = CreateHistorySummary("thread-a");
        var row = new ThreadHistoryRowViewModel(original);
        var changedProperties = new List<string?>();
        row.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        var identical = CreateHistorySummary("thread-a");
        row.UpdateThread(identical);

        Assert.AreSame(identical, row.Thread);
        Assert.AreEqual(0, changedProperties.Count,
            "A new summary instance with identical data does not notify Remote UI.");

        var changed = CreateHistorySummary("thread-a");
        changed.Name = "Renamed conversation";
        changed.Cwd = @"C:\workspace\other";
        changed.SectionName = "Updated section";
        changed.SearchSnippet = "Updated matching text";
        row.UpdateThread(changed);

        CollectionAssert.AreEqual(ExpectedHistoryPresentationChanges, changedProperties);
    }

    [TestMethod]
    public void ThreadHistoryRow_UpdateReadStateNotifiesOnlyWhenUnreadPresentationChanges()
    {
        var row = new ThreadHistoryRowViewModel(CreateHistorySummary("thread-a"));
        var changedProperties = new List<string?>();
        row.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        row.UpdateReadState(new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "read-1" });
        row.UpdateReadState(new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "read-2" });
        Assert.AreEqual(0, changedProperties.Count,
            "Read-state receipts that remain read do not change any visible row property.");

        row.UpdateReadState(new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "unread-1" });
        CollectionAssert.AreEqual(ExpectedUnreadStateChanges, changedProperties);

        changedProperties.Clear();
        row.UpdateReadState(new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadThreadStart, Revision = "unread-2" });
        Assert.AreEqual(0, changedProperties.Count,
            "A newer unread receipt does not notify properties whose displayed state remains unread.");

        row.UpdateReadState(null);
        CollectionAssert.AreEqual(ExpectedUnreadStateChanges, changedProperties);
        Assert.AreEqual(ThreadReadStateKind.Unavailable, row.ReadState.Kind);
    }

    [TestMethod]
    public void ChatViewModel_ReconcileHistoryRowsPreservesRowsAndEmitsOnlyCollectionDiffs()
    {
        using var viewModel = new ChatViewModel(
            new FakeWorkerBridge(),
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var originalA = CreateHistorySummary("thread-a");
        var originalB = CreateHistorySummary("thread-b");
        InvokeHistoryRowReconciliation(viewModel, [originalA, originalB]);
        ThreadHistoryRowViewModel rowA = viewModel.ThreadRows.Single(row => row.Id == "thread-a");
        ThreadHistoryRowViewModel rowB = viewModel.ThreadRows.Single(row => row.Id == "thread-b");
        var rowAChanges = new List<string?>();
        rowA.PropertyChanged += (_, args) => rowAChanges.Add(args.PropertyName);

        var threadCollectionChanges = new List<NotifyCollectionChangedAction>();
        var rowCollectionChanges = new List<NotifyCollectionChangedAction>();
        viewModel.Threads.CollectionChanged += (_, args) => threadCollectionChanges.Add(args.Action);
        viewModel.ThreadRows.CollectionChanged += (_, args) => rowCollectionChanges.Add(args.Action);

        var updatedA = CreateHistorySummary("thread-a");
        updatedA.Name = "Updated title";
        var addedC = CreateHistorySummary("thread-c");
        InvokeHistoryRowReconciliation(viewModel,
            [CreateHistorySummary("thread-b"), updatedA, addedC]);

        CollectionAssert.AreEqual(ExpectedReconciledHistoryRowIds,
            viewModel.ThreadRows.Select(row => row.Id).ToArray());
        Assert.AreSame(rowA, viewModel.ThreadRows.Single(row => row.Id == "thread-a"));
        Assert.AreSame(rowB, viewModel.ThreadRows.Single(row => row.Id == "thread-b"));
        ThreadHistoryRowViewModel rowC = viewModel.ThreadRows.Single(row => row.Id == "thread-c");
        CollectionAssert.AreEqual(ExpectedHistorySourceDiffActions, threadCollectionChanges);
        CollectionAssert.AreEqual(ExpectedHistoryRowDiffActions, rowCollectionChanges,
            "Replacing summary data for an existing ID updates the existing row in place.");
        CollectionAssert.AreEqual(ExpectedHistoryTitleChanges, rowAChanges);

        threadCollectionChanges.Clear();
        rowCollectionChanges.Clear();
        rowAChanges.Clear();
        InvokeHistoryRowReconciliation(viewModel,
            [CreateHistorySummary("thread-b"), CreateHistorySummary("thread-a", "Updated title"), CreateHistorySummary("thread-c")]);

        Assert.AreEqual(0, threadCollectionChanges.Count,
            "A refresh containing equivalent new summary objects does not replace source rows.");
        Assert.AreEqual(0, rowCollectionChanges.Count);
        Assert.AreEqual(0, rowAChanges.Count);
        Assert.AreSame(rowA, viewModel.ThreadRows.Single(row => row.Id == "thread-a"));

        threadCollectionChanges.Clear();
        rowCollectionChanges.Clear();
        InvokeHistoryRowReconciliation(viewModel, [CreateHistorySummary("thread-c")]);

        CollectionAssert.AreEqual(ExpectedHistoryRemovalActions, threadCollectionChanges);
        CollectionAssert.AreEqual(ExpectedHistoryRemovalActions, rowCollectionChanges);
        Assert.AreSame(rowC, viewModel.ThreadRows.Single());
        Assert.AreEqual("thread-c", viewModel.ThreadRows.Single().Id);
    }

    [TestMethod]
    public async Task ChatViewModel_ReconcileHistoryRowsPinsOnlySelectionInsideCurrentSolutionScope()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex history row pinning {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string solution = Path.Combine(directory, "current.slnx");
            string otherSolution = Path.Combine(directory, "other.slnx");
            const string ownerIdentity = "history-row-pinning-owner";
            var bridge = new FakeWorkerBridge
            {
                ConnectHandler = () => Task.FromResult(new WorkerStatus
                {
                    State = WorkerConnectionState.Ready,
                    Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local },
                }),
                AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = ownerIdentity },
            };
            using var viewModel = new ChatViewModel(
                bridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            viewModel.OriginStore = new ThreadOriginStore(Path.Combine(directory, "origins"));
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(solution, directory));
            Assert.AreEqual(ChatViewModel.CurrentSolutionScopeId, viewModel.SelectedThreadListScopeId);
            viewModel.OriginStore.Remember(ownerIdentity, viewModel.Status.Target, "current-thread", solution);
            viewModel.OriginStore.Remember(ownerIdentity, viewModel.Status.Target, "other-thread", otherSolution);

            var currentThread = CreateHistorySummary("current-thread");
            viewModel.SelectedThread = currentThread;
            InvokeHistoryRowReconciliation(viewModel, []);

            Assert.AreEqual(1, viewModel.Threads.Count);
            Assert.AreSame(currentThread, viewModel.Threads.Single());
            Assert.AreEqual("current-thread", viewModel.ThreadRows.Single().Id,
                "A selected current-solution conversation is pinned when it is absent from the refreshed page.");

            viewModel.SelectedThread = CreateHistorySummary("other-thread");
            InvokeHistoryRowReconciliation(viewModel, []);

            Assert.AreEqual(0, viewModel.Threads.Count);
            Assert.AreEqual(0, viewModel.ThreadRows.Count,
                "A selected conversation known to belong to another solution is not pinned into the current-solution list.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ThreadSummary CreateHistorySummary(string id, string name = "Conversation title")
        => new()
        {
            Id = id,
            Name = name,
            Preview = "Conversation preview",
            Cwd = @"C:\workspace\solution",
            SectionId = "section-id",
            SectionName = "Section",
            SearchSnippet = "Matching snippet",
            DisabledPluginIds = ["plugin-a"],
        };

    private static void InvokeHistoryRowReconciliation(ChatViewModel viewModel, IEnumerable<ThreadSummary> summaries)
    {
        MethodInfo method = typeof(ChatViewModel).GetMethod("ReconcileHistoryRows", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("History row reconciliation method was not found.");
        method.Invoke(viewModel, [summaries, false]);
    }
}
