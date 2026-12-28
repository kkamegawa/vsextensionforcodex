using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private static Task LoadThreadSectionsForTestAsync(ChatViewModel viewModel)
    {
        var method = typeof(ChatViewModel).GetMethod("LoadThreadSectionsAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Could not find the history section loader.");
        return (Task)(method.Invoke(viewModel, null) ?? throw new InvalidOperationException("The history section loader returned no task."));
    }

    private static ThreadSectionsResult OwnedThreadSections(GetThreadListScopesRequest request, params ThreadSectionInfo[] sections)
        => new()
        {
            Sections = sections,
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
        };

    [TestMethod]
    public async Task HistorySections_CoalescesConcurrentLoadsForTheSameOwnerAndScope()
    {
        var bridge = new FakeWorkerBridge();
        var response = new TaskCompletionSource<ThreadSectionsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ListThreadSectionsHandler = (_, token) => response.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        ThreadSectionOption allSections = vm.ThreadSections.Single();
        Assert.AreEqual(string.Empty, allSections.Id);
        Assert.AreEqual(allSections.Id, vm.SelectedThreadSectionId);
        Task ready = bridge.PublishStateAsync(OwnerStatus("history-section-coalesce", 1, 1));
        await WaitUntilAsync(() => bridge.ListThreadSectionsCallCount == 1);

        Assert.AreSame(allSections, vm.ThreadSections.Single());
        Assert.AreEqual(allSections.Id, vm.SelectedThreadSectionId);
        Task first = LoadThreadSectionsForTestAsync(vm);
        Task second = LoadThreadSectionsForTestAsync(vm);
        Task third = LoadThreadSectionsForTestAsync(vm);

        Assert.AreEqual(1, bridge.ListThreadSectionsCallCount);
        response.SetResult(OwnedThreadSections(
            new GetThreadListScopesRequest
            {
                StatePartitionFingerprint = "history-section-coalesce",
                OwnerGeneration = 1,
                ConnectionGeneration = 1,
            },
            new ThreadSectionInfo { Id = "inbox", Name = "Inbox" }));
        await Task.WhenAll(ready, first, second, third);

        Assert.AreSame(allSections, vm.ThreadSections[0]);
        Assert.AreEqual(allSections.Id, vm.SelectedThreadSectionId);

        Assert.AreEqual("inbox", vm.ThreadSections[1].Id);
    }

    [TestMethod]
    public async Task HistorySections_DropsAResultInvalidatedWhileItWasLoading()
    {
        var bridge = new FakeWorkerBridge();
        var oldResponse = new TaskCompletionSource<ThreadSectionsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentResponse = new TaskCompletionSource<ThreadSectionsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new System.Collections.Concurrent.ConcurrentQueue<GetThreadListScopesRequest>();
        bridge.ListThreadSectionsHandler = (request, token) =>
        {
            requests.Enqueue(request);
            Task<ThreadSectionsResult> response = requests.Count == 1 ? oldResponse.Task : currentResponse.Task;
            return response.WaitAsync(TimeSpan.FromSeconds(10), token);
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        Task oldLoad = bridge.PublishStateAsync(OwnerStatus("history-section-invalidate", 1, 1));
        await WaitUntilAsync(() => bridge.ListThreadSectionsCallCount == 1);
        var invalidate = typeof(ChatViewModel).GetMethod("InvalidateHistorySectionCache", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Could not find the history section cache invalidation method.");
        invalidate.Invoke(vm, null);
        Task currentLoad = LoadThreadSectionsForTestAsync(vm);
        Assert.AreEqual(2, bridge.ListThreadSectionsCallCount);

        currentResponse.SetResult(OwnedThreadSections(
            new GetThreadListScopesRequest
            {
                StatePartitionFingerprint = "history-section-invalidate",
                OwnerGeneration = 1,
                ConnectionGeneration = 1,
            },
            new ThreadSectionInfo { Id = "current", Name = "Current" }));
        await currentLoad;
        oldResponse.SetResult(OwnedThreadSections(
            new GetThreadListScopesRequest
            {
                StatePartitionFingerprint = "history-section-invalidate",
                OwnerGeneration = 1,
                ConnectionGeneration = 1,
            },
            new ThreadSectionInfo { Id = "stale", Name = "Stale" }));
        await oldLoad;

        Assert.AreEqual("current", vm.ThreadSections[1].Id);
        Assert.IsFalse(vm.ThreadSections.Any(section => section.Id == "stale"));
    }

    [TestMethod]
    public async Task HistorySections_CachesForThirtySecondsAndPreservesSelectionWhenRefreshing()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var bridge = new FakeWorkerBridge
        {
            ThreadSectionsResult = new ThreadSectionsResult
            {
                Sections = [new ThreadSectionInfo { Id = "inbox", Name = "Inbox" }],
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            timeProvider: clock);
        await bridge.PublishStateAsync(OwnerStatus("history-section-cache", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await WaitUntilAsync(() => vm.ThreadSections.Any(section => section.Id == "inbox"));

        vm.SelectedThreadSectionId = "inbox";
        string? selectionSentToHost = null;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.SelectedThreadSectionId))
            {
                selectionSentToHost = vm.SelectedThreadSectionId;
            }
        };
        vm.SelectedThreadSectionId = null;
        Assert.AreEqual("inbox", selectionSentToHost, "Restore the selected ID in the host after transient deselection.");
        ThreadSectionOption originalOption = vm.ThreadSections.Single(section => section.Id == "inbox");
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await LoadThreadSectionsForTestAsync(vm);

        Assert.AreEqual(1, bridge.ListThreadSectionsCallCount);
        Assert.AreSame(originalOption, vm.ThreadSections.Single(section => section.Id == "inbox"));
        Assert.AreEqual("inbox", vm.SelectedThreadSectionId);

        clock.Advance(TimeSpan.FromSeconds(31));
        bridge.ThreadSectionsResult = new ThreadSectionsResult
        {
            Sections =
            [
                new ThreadSectionInfo { Id = "inbox", Name = "Renamed inbox" },
                new ThreadSectionInfo { Id = "done", Name = "Done" },
            ],
        };
        await LoadThreadSectionsForTestAsync(vm);

        Assert.AreEqual(2, bridge.ListThreadSectionsCallCount);
        Assert.AreEqual("inbox", vm.SelectedThreadSectionId);
        Assert.AreEqual("Renamed inbox", vm.ThreadSections.Single(section => section.Id == "inbox").Name);
        Assert.AreEqual("done", vm.ThreadSections[2].Id);

        clock.Advance(TimeSpan.FromSeconds(31));
        bridge.ThreadSectionsResult = new ThreadSectionsResult { Sections = [] };
        await LoadThreadSectionsForTestAsync(vm);
        Assert.AreEqual(string.Empty, vm.SelectedThreadSectionId, "A removed section must fall back to All sections.");
    }

    [TestMethod]
    public async Task HistorySections_AccountCompletionRefreshUsesPublishedWorkspaceSnapshot()
    {
        using var directory = new TemporaryHistoryDirectory();
        var ready = new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local },
        };
        var checkingResponse = new TaskCompletionSource<ThreadSectionsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signedInResponse = new TaskCompletionSource<ThreadSectionsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new System.Collections.Concurrent.ConcurrentQueue<GetThreadListScopesRequest>();
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(ready),
            AccountStatusResult = new AccountStatus { State = AccountState.Checking },
            ListThreadSectionsHandler = (request, token) =>
            {
                requests.Enqueue(request);
                Task<ThreadSectionsResult> response = requests.Count == 1 ? checkingResponse.Task : signedInResponse.Task;
                return response.WaitAsync(TimeSpan.FromSeconds(10), token);
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));

        await vm.ObserveWorkspaceAsync(new WorkspaceIdentity(directory.Root, directory.Root));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await WaitUntilAsync(() => bridge.ListThreadSectionsCallCount == 1);
        Task checkingLoad = LoadThreadSectionsForTestAsync(vm);

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SigningIn }, ready);
        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            RecoveryOwnerIdentity = "signed-in-owner",
            WorkspaceId = "signed-in-workspace",
        }, ready);
        await WaitUntilAsync(() => bridge.ListThreadSectionsCallCount == 2);

        Assert.IsTrue(vm.IsHistoryOpen);
        Assert.AreEqual(AccountState.SignedIn, vm.Account.State);
        Assert.AreEqual("signed-in-workspace", vm.Account.WorkspaceId);
        Task signedInLoad = LoadThreadSectionsForTestAsync(vm);
        Assert.AreEqual(2, bridge.ListThreadSectionsCallCount,
            "Reading the current workspace sections should join the account refresh instead of starting a third request.");
        GetThreadListScopesRequest[] capturedRequests = requests.ToArray();

        signedInResponse.SetResult(OwnedThreadSections(
            capturedRequests[1],
            new ThreadSectionInfo { Id = "signed-in", Name = "Signed-in workspace" }));
        await signedInLoad;
        checkingResponse.SetResult(OwnedThreadSections(
            capturedRequests[0],
            new ThreadSectionInfo { Id = "stale", Name = "Stale account" }));
        await checkingLoad;

        Assert.IsTrue(vm.ThreadSections.Any(section => section.Id == "signed-in"));
        Assert.IsFalse(vm.ThreadSections.Any(section => section.Id == "stale"));
    }
}
