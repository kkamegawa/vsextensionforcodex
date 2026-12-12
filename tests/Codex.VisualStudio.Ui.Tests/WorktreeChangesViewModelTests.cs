using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ChatViewModel_WorktreeChangesCommandsNotifyRemoteUiOnConnectionChanges()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var commands = new[] { vm.ToggleWorktreeChangesCommand, vm.RefreshWorktreeChangesCommand };
        var notified = new HashSet<AsyncCommand>();
        foreach (var command in commands)
        {
            Assert.IsFalse(command.CanExecute);
            command.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AsyncCommand.CanExecute))
                {
                    notified.Add(command);
                }
            };
        }

        foreach (var state in new[] { WorkerConnectionState.Ready, WorkerConnectionState.Disconnected, WorkerConnectionState.Ready })
        {
            notified.Clear();
            await bridge.PublishStateAsync(new WorkerStatus { State = state });
            foreach (var command in commands)
            {
                Assert.IsTrue(notified.Contains(command), $"Missing CanExecute notification for {state}.");
                Assert.AreEqual(state == WorkerConnectionState.Ready, command.CanExecute);
            }
        }
    }

    [TestMethod]
    public async Task ChatViewModel_WorktreeChangesUsesSelectedThreadAndDisplaysItsDiff()
    {
        var bridge = new FakeWorkerBridge
        {
            WorktreeChangesHandler = (request, _) => Task.FromResult(request.RelativePath is null
                ? AvailableChanges("src/file.cs")
                : AvailableChanges("src/file.cs", "diff --git a/src/file.cs b/src/file.cs")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-active" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-active", Cwd = @"C:\repo\nested" };

        await RunCommandAsync(vm.ToggleWorktreeChangesCommand);
        await WaitForAsync(() => bridge.WorktreeChangesRequests.Count == 1 && !vm.WorktreeChanges.IsLoading);

        GetWorktreeChangesRequest listRequest = bridge.WorktreeChangesRequests.ToArray()[0];
        Assert.AreEqual("thread-active", listRequest.ThreadId);
        Assert.IsNull(listRequest.Category);
        Assert.IsNull(listRequest.RelativePath);
        Assert.IsTrue(vm.IsWorktreeChangesOpen);
        Assert.AreEqual(1, vm.WorktreeChanges.Unstaged.Count);

        await RunCommandAsync(vm.WorktreeChanges.Unstaged[0].SelectCommand);
        await WaitForAsync(() => bridge.WorktreeChangesRequests.Count == 2 && vm.WorktreeChanges.HasSelectedDiff);

        GetWorktreeChangesRequest diffRequest = bridge.WorktreeChangesRequests.ToArray()[1];
        Assert.AreEqual("thread-active", diffRequest.ThreadId);
        Assert.AreEqual(WorktreeChangeCategory.Unstaged, diffRequest.Category);
        Assert.AreEqual("src/file.cs", diffRequest.RelativePath);
        Assert.IsTrue(vm.WorktreeChanges.SelectedDiffText.Contains("diff --git", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_WorktreeChangesRejectsLateResultAfterThreadSwitch()
    {
        var releaseFirst = new TaskCompletionSource<WorktreeChangesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<WorktreeChangesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge();
        int requestCount = 0;
        bridge.WorktreeChangesHandler = (request, _) =>
        {
            int current = Interlocked.Increment(ref requestCount);
            return current == 1
                ? releaseFirst.Task
                : releaseSecond.Task;
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-old" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-old" };

        Task open = RunCommandAsync(vm.ToggleWorktreeChangesCommand);
        await WaitForAsync(() => bridge.WorktreeChangesRequests.Count == 1);
        vm.SelectedThread = new ThreadSummary { Id = "thread-new" };
        await WaitForAsync(() => bridge.WorktreeChangesRequests.Count == 2);
        Assert.AreEqual(0, vm.WorktreeChanges.Unstaged.Count, "The prior thread's files must be cleared while the new snapshot is loading.");

        releaseSecond.SetResult(AvailableChanges("new-thread.cs"));
        await WaitForAsync(() => vm.WorktreeChanges.Unstaged.Count == 1);
        Assert.AreEqual("new-thread.cs", vm.WorktreeChanges.Unstaged[0].RelativePath);

        releaseFirst.SetResult(AvailableChanges("old-thread.cs"));
        await open;
        Assert.AreEqual("thread-new", bridge.WorktreeChangesRequests.ToArray()[1].ThreadId);
        Assert.AreEqual("new-thread.cs", vm.WorktreeChanges.Unstaged[0].RelativePath);

    }

    [TestMethod]
    public void ChatViewModel_WorktreeChangesOlderCompletionDoesNotReleaseNewerRequest()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        Assert.IsTrue(vm.TryBeginWorktreeChangesRequest(out int olderGeneration, out CancellationTokenSource older));
        Assert.IsTrue(vm.TryBeginWorktreeChangesRequest(out int newerGeneration, out CancellationTokenSource newer));

        Assert.IsTrue(older.IsCancellationRequested);
        Assert.IsFalse(newer.IsCancellationRequested);
        Assert.IsTrue(newerGeneration > olderGeneration);

        vm.CompleteWorktreeChangesRequest(older);
        Assert.IsFalse(newer.IsCancellationRequested);

        vm.ResetWorktreeChanges();
        Assert.IsTrue(newer.IsCancellationRequested);
        vm.CompleteWorktreeChangesRequest(newer);
    }

    [TestMethod]
    public void ChatViewModel_WorktreeChangesDoesNotStartAfterDisposal()
    {
        var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        vm.Dispose();

        Assert.IsFalse(vm.TryBeginWorktreeChangesRequest(out _, out CancellationTokenSource cancellation));
        Assert.IsNull(cancellation);
    }

    private static WorktreeChangesResult AvailableChanges(string relativePath, string? diff = null)
        => new()
        {
            Availability = WorktreeChangesAvailability.Available,
            Changes =
            [
                new WorktreeChangeItem
                {
                    Category = WorktreeChangeCategory.Unstaged,
                    RelativePath = relativePath,
                    ChangeKind = "Modified",
                },
            ],
            SelectedRelativePath = diff is null ? null : relativePath,
            SelectedDiff = diff,
        };
}
