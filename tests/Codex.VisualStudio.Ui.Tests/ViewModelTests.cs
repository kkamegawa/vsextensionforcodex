using System.Collections.Specialized;
using System.Globalization;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Xml.Linq;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;
using Microsoft.VisualStudio.Extensibility.UI;
using AsyncCommand = Codex.VisualStudio.Extension.AsyncCommand;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed partial class ViewModelTests
{
    private static readonly string[] ExpectedThreadIdsAfterDuplicatePages = ["thread-a", "thread-b"];
    private static readonly string[] ExpectedRowIdsAfterSelectedThreadLeavesPage = ["thread-b", "thread-c"];

    [TestMethod]
    public async Task ChatViewModel_WorkspaceChangeInSameDirectoryStartsFreshConversationOnNewBridge()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace switch {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var initialBridge = new FakeWorkerBridge();
            var replacementBridge = new FakeWorkerBridge();
            int factoryCalls = 0;
            using var viewModel = new ChatViewModel(
                initialBridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()),
                bridgeFactory: () =>
                {
                    factoryCalls++;
                    return replacementBridge;
                });

            string firstSolution = Path.Combine(directory, "sample.slnx");
            string secondSolution = Path.Combine(directory, "another.slnx");
            await File.WriteAllTextAsync(firstSolution, "<Solution />");
            await File.WriteAllTextAsync(secondSolution, "<Solution />");
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(firstSolution, directory));
            Assert.AreEqual(1, initialBridge.ConnectCallCount);
            Assert.AreEqual(directory, GetWorkingDirectory(viewModel));

            var previousThread = new ThreadSummary { Id = "sample-thread", Preview = "sample solution context" };
            viewModel.Threads.Add(previousThread);
            viewModel.SelectedThread = previousThread;
            MarkSelectedThreadJoinedForFixture(viewModel);
            viewModel.Items.Add(new ChatItemViewModel("Codex", "sample solution result", ConversationEventKind.AgentMessageDelta));

            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(secondSolution, directory));

            Assert.AreEqual(1, factoryCalls, "A different solution in the same directory still starts a new workspace session.");
            Assert.AreEqual(1, replacementBridge.ConnectCallCount);
            Assert.AreEqual(directory, GetWorkingDirectory(viewModel));
            Assert.IsNull(viewModel.SelectedThread, "The previous solution's conversation must not carry over.");
            Assert.AreEqual(0, viewModel.Threads.Count);
            Assert.IsFalse(viewModel.Items.Any(static item => item.Text.Contains("sample solution result", StringComparison.Ordinal)));

            long beforeDuplicate = GetWorkspaceRevision(viewModel);
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(secondSolution, directory));
            Assert.AreEqual(beforeDuplicate, GetWorkspaceRevision(viewModel));
            Assert.AreEqual(1, factoryCalls, "Repeated notifications for the same solution must not rotate the session again.");
            Assert.AreEqual(1, replacementBridge.ConnectCallCount);

            await SendMessageAsync(viewModel, "inspect the active solution", clearComposer: false);
            Assert.AreEqual(1, replacementBridge.StartThreadCallCount, $"{viewModel.Status.State} thread={viewModel.SelectedThread?.Id} held={viewModel.HasPermissionRecoveryHold} {string.Join(" / ", viewModel.Items.Select(item => item.Text))}");
            Assert.IsNotNull(viewModel.SelectedThread);
            Assert.AreEqual("thread-1", viewModel.SelectedThread!.Id);
            Assert.IsNotNull(replacementBridge.LastStartTurnRequest?.IdeContext);
            CollectionAssert.Contains(replacementBridge.LastStartTurnRequest!.IdeContext!.ReferencedFilePaths.ToArray(), secondSolution);
            Assert.AreEqual(0, initialBridge.StartTurnCallCount, "The previous bridge must never receive a send after the workspace switch.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_StandaloneProjectChangeAcrossDirectoriesStartsFreshConversationWithProjectContext()
    {
        string firstDirectory = Path.Combine(Path.GetTempPath(), $"codex standalone project first {Guid.NewGuid():N}");
        string secondDirectory = Path.Combine(Path.GetTempPath(), $"codex standalone project second {Guid.NewGuid():N}");
        Directory.CreateDirectory(firstDirectory);
        Directory.CreateDirectory(secondDirectory);
        try
        {
            string firstProject = Path.Combine(firstDirectory, "sample.csproj");
            string secondProject = Path.Combine(secondDirectory, "another.csproj");
            await File.WriteAllTextAsync(firstProject, "<Project />");
            await File.WriteAllTextAsync(secondProject, "<Project />");

            var previousBridge = new FakeWorkerBridge();
            var replacementBridge = new FakeWorkerBridge();
            using var viewModel = new ChatViewModel(
                previousBridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()),
                bridgeFactory: () => replacementBridge);

            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(firstProject, firstDirectory));
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(secondProject, secondDirectory));

            Assert.AreEqual(1, replacementBridge.ConnectCallCount);
            Assert.AreEqual(secondDirectory, GetWorkingDirectory(viewModel));
            Assert.IsNull(viewModel.SelectedThread);

            await SendMessageAsync(viewModel, "inspect the open project", clearComposer: false);

            Assert.AreEqual(0, previousBridge.StartTurnCallCount, "The old project worker must not receive the new project query.");
            Assert.AreEqual(1, replacementBridge.StartThreadCallCount);
            Assert.AreEqual(1, replacementBridge.StartTurnCallCount);
            Assert.IsNotNull(replacementBridge.LastStartTurnRequest?.IdeContext);
            CollectionAssert.Contains(replacementBridge.LastStartTurnRequest!.IdeContext!.ReferencedFilePaths.ToArray(), secondProject);
        }
        finally
        {
            Directory.Delete(firstDirectory, recursive: true);
            Directory.Delete(secondDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ClosingAndReopeningSameWorkspaceStartsFreshSession()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace reopen {Guid.NewGuid():N}");
        string solution = Path.Combine(directory, "sample.slnx");
        var initialBridge = new FakeWorkerBridge();
        var replacementBridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(
            initialBridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => replacementBridge);

        var identity = new WorkspaceIdentity(solution, directory);
        await viewModel.ObserveWorkspaceAsync(identity);
        var previousThread = new ThreadSummary { Id = "sample-thread" };
        viewModel.Threads.Add(previousThread);
        viewModel.SelectedThread = previousThread;
        MarkSelectedThreadJoinedForFixture(viewModel);

        await viewModel.ObserveWorkspaceAsync(null);
        Assert.IsNull(viewModel.SelectedThread);
        Assert.AreEqual(0, viewModel.Threads.Count);
        Assert.IsNull(GetWorkingDirectory(viewModel));

        await viewModel.ObserveWorkspaceAsync(identity);

        Assert.AreEqual(1, replacementBridge.ConnectCallCount);
        Assert.AreEqual(directory, GetWorkingDirectory(viewModel));
        Assert.IsNull(viewModel.SelectedThread, "Reopening the same path after a close is a new conversation session.");
        Assert.AreEqual(0, viewModel.Threads.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleWorkspaceRevisionCannotReplaceCurrentWorkspace()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace revision {Guid.NewGuid():N}");
        var firstBridge = new FakeWorkerBridge();
        var currentBridge = new FakeWorkerBridge();
        int factoryCalls = 0;
        using var viewModel = new ChatViewModel(
            firstBridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () =>
            {
                factoryCalls++;
                return currentBridge;
            });

        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory, "sample.slnx"), directory));
        long staleRevision = GetWorkspaceRevision(viewModel);
        string currentSolution = Path.Combine(directory, "another.slnx");
        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(currentSolution, directory));

        await viewModel.ObserveWorkspaceAsync(
            new WorkspaceIdentity(Path.Combine(directory, "sample.slnx"), directory),
            staleRevision);

        Assert.AreEqual(1, factoryCalls);
        Assert.AreEqual(1, currentBridge.ConnectCallCount);
        Assert.AreEqual(directory, GetWorkingDirectory(viewModel));
        Assert.IsNull(viewModel.SelectedThread);
    }

    [TestMethod]
    public async Task ChatViewModel_WorkspaceChangeDuringPendingThreadStartDoesNotAdoptPreviousThread()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace pending send {Guid.NewGuid():N}");
        var initialBridge = new FakeWorkerBridge();
        var replacementBridge = new FakeWorkerBridge();
        var startRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldStart = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        initialBridge.StartThreadHandler = (_, _) =>
        {
            startRequested.TrySetResult();
#pragma warning disable VSTHRD003 // The test holds the simulated Worker response until the workspace changes.
            return releaseOldStart.Task;
#pragma warning restore VSTHRD003
        };

        using var viewModel = new ChatViewModel(
            initialBridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => replacementBridge);
        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(Path.Combine(directory, "sample.slnx"), directory));

        Task pendingSend = SendMessageAsync(viewModel, "query from sample.slnx", clearComposer: false);
        await startRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        string currentSolution = Path.Combine(directory, "another.slnx");
        await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(currentSolution, directory));
        Assert.AreEqual(1, replacementBridge.ConnectCallCount);
        Assert.AreEqual(directory, GetWorkingDirectory(viewModel));

        releaseOldStart.SetResult(new ThreadSummary { Id = "late-sample-thread", Preview = "old solution" });
        await pendingSend.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsNull(viewModel.SelectedThread, "A delayed start result from the prior workspace must not become selected.");
        Assert.IsFalse(viewModel.Threads.Any(static thread => thread.Id == "late-sample-thread"));

        await SendMessageAsync(viewModel, "query from another.slnx", clearComposer: false);
        Assert.AreEqual(1, replacementBridge.StartThreadCallCount);
        Assert.AreEqual("thread-1", viewModel.SelectedThread?.Id);
    }

    [TestMethod]
    public async Task ChatViewModel_IdenticalWorkspaceNotificationDuringPendingSwitchDoesNotInvalidateRevision()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace duplicate notification {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var initialBridge = new FakeWorkerBridge();
            var replacementBridge = new FakeWorkerBridge();
            var replacementConnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReplacementConnect = new TaskCompletionSource<WorkerStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            replacementBridge.ConnectHandler = () =>
            {
                replacementConnectStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test intentionally holds this simulated Worker connect until duplicate notifications are observed.
                return releaseReplacementConnect.Task;
#pragma warning restore VSTHRD003
            };

            int factoryCalls = 0;
            using var viewModel = new ChatViewModel(
                initialBridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()),
                bridgeFactory: () =>
                {
                    factoryCalls++;
                    return replacementBridge;
                });

            string firstSolution = Path.Combine(directory, "sample.slnx");
            string nextSolution = Path.Combine(directory, "another.slnx");
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(firstSolution, directory));

            Task workspaceSwitch = viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(nextSolution, directory));
            await replacementConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            long pendingRevision = GetWorkspaceRevision(viewModel);

            Task duplicateNotification = viewModel.ObserveWorkspaceAsync(
                new WorkspaceIdentity(nextSolution.ToUpperInvariant(), directory));
            long revisionAfterDuplicate = GetWorkspaceRevision(viewModel);

            releaseReplacementConnect.TrySetResult(OwnerStatus("workspace-duplicate-owner", 1, 1));
            await Task.WhenAll(workspaceSwitch, duplicateNotification).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(pendingRevision, revisionAfterDuplicate,
                "A case-insensitive repeat of the announced workspace while its connect is pending must coalesce.");
            Assert.AreEqual(1, factoryCalls,
                "A duplicate open event must not schedule a second bridge replacement after the first connect completes.");
            Assert.AreEqual(1, replacementBridge.ConnectCallCount);
            Assert.AreEqual(directory, GetWorkingDirectory(viewModel));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string? GetWorkingDirectory(ChatViewModel viewModel)
        => (string?)typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(viewModel);

    private static long GetWorkspaceRevision(ChatViewModel viewModel)
        => (long)(typeof(ChatViewModel).GetField("workspaceRevision", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(viewModel)
            ?? throw new InvalidOperationException("Could not find workspace revision."));

    private static readonly ApprovalDecision[] AcceptDeclineCancel =
        [ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel];

    private static readonly ApprovalDecision[] AcceptCancel =
        [ApprovalDecision.Accept, ApprovalDecision.Cancel];

    private static readonly ApprovalDecision[] AcceptDecline =
        [ApprovalDecision.Accept, ApprovalDecision.Decline];

    private static readonly ApprovalDecision[] NoDecisions = [];

    private static readonly string[] ExpectedModes = ["Agent", "Chat"];
    private static readonly string[] ExpectedApprovalModes = ["ask", "auto", "full", "custom"];
    private static readonly string[] ExpectedWorkerModels = ["gpt-5-codex", "gpt-5"];
    private static readonly string[] ExpectedModelsWithInjectedDefault = ["gpt-5.1-codex-max", "gpt-5-codex", "gpt-5"];
    private static readonly string[] ExpectedRefreshedModels = ["gpt-5.5", "gpt-5.4", "gpt-5.4-mini"];
    private static readonly string[] ExpectedReorderedModels = ["gpt-5", "gpt-5-codex", "gpt-5-mini"];
    private static readonly string[] ExpectedStatusHeaderColumnWidths = ["Auto", "*"];
    private static readonly string[] IndependentQuestionIds = ["ui-1", "ui-2"];
    private static readonly string[] ReplayedQuestionOrder = ["question-first", "question-second"];
    private static readonly string[] IndependentApprovalIds = ["req-1", "req-2", "req-3"];
    private static readonly string[] ExpectedCreativeOptionIds = ["creative-id"];
    private static readonly string[] ExpectedModeChoiceIds = ["mode-id"];

    [TestMethod]
    public async Task ChatViewModel_OwnerChangeClearsOwnerScopedPresentationState()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex owner {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string attachmentPath = Path.Combine(directory, "draft.txt");
        await File.WriteAllTextAsync(attachmentPath, "private draft");

        try
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));

            var thread = new ThreadSummary { Id = "thread-a", Preview = "Previous owner" };
            vm.Threads.Add(thread);
            vm.SelectedThread = thread;
            MarkSelectedThreadJoinedForFixture(vm);
            await Task.Delay(20);
            vm.Items.Add(new ChatItemViewModel("Codex", "Previous owner's history", ConversationEventKind.AgentMessageDelta));
            vm.ComposerText = "unsent owner draft";
            vm.Models.Add("owner-a-model");
            vm.SelectedModel = "owner-a-model";
            vm.PendingAttachments.Add(new AttachmentChipViewModel(
                attachmentPath,
                new SafeMarkdownService(),
                _ => Task.CompletedTask));
            vm.PendingSkills.Add(new PendingSkillViewModel(
                "owner-a-skill",
                "Repository",
                "Owner-specific skill",
                new SkillInvocationInfo { Name = "owner-a-skill", Scope = "repo", Path = "/srv/a/skill" },
                () => Task.CompletedTask,
                null,
                _ => Task.CompletedTask,
                new SafeMarkdownService()));
            vm.Usage.Update(new RateLimitsResult(), DateTimeOffset.UtcNow, new SafeMarkdownService());
            vm.IsHistoryOpen = true;

            MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
                "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)approvalRequested.Invoke(vm, [Notification(MakeApprovalRequest("owner-a-approval"), OwnerStatus("owner-a", 1, 4))])!;
            Assert.IsTrue(vm.HasActiveApproval);

            await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));

            Assert.IsNull(vm.SelectedThread);
            Assert.AreEqual(0, vm.Threads.Count);
            Assert.AreEqual(0, vm.Items.Count);
            Assert.AreEqual(string.Empty, vm.ComposerText);
            Assert.AreEqual(0, vm.PendingAttachments.Count);
            Assert.AreEqual(0, vm.PendingSkills.Count);
            Assert.IsFalse(vm.HasActiveApproval);
            Assert.AreEqual(string.Empty, vm.ApprovalQueueText);
            Assert.IsFalse(vm.IsHistoryOpen);
            Assert.IsFalse(vm.Usage.HasData);
            CollectionAssert.AreEqual(ExpectedWorkerModels, vm.Models.ToArray());
            Assert.AreEqual("gpt-5-codex", vm.SelectedModel);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static readonly string[] ExpectedWindowsSandboxBackendIds = ["follow", "preferMxc", "requireMxc", "disableMxc"];

    [TestMethod]
    public async Task TranscriptItems_MirrorCanonicalItemsAndKeepTheSyntheticHeaderOutOfStoredItems()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        ChatItemViewModel header = vm.TranscriptItems.Single();
        WindowsSandboxTranscriptHeaderPresentationViewModel headerPresentation = header.TranscriptHeaderPresentation!;
        var headerPresentationChanges = new List<string?>();
        headerPresentation.PropertyChanged += (_, e) => headerPresentationChanges.Add(e.PropertyName);
        var first = new ChatItemViewModel("You", "first", ConversationEventKind.ItemStarted);
        var second = new ChatItemViewModel("Codex", "second", ConversationEventKind.AgentMessageDelta);

        Assert.IsTrue(header.IsWindowsSandboxPanelHeader);
        Assert.AreSame(vm.WindowsSandboxBackends, headerPresentation.WindowsSandboxBackends);
        Assert.IsNotNull(typeof(ChatItemViewModel).GetProperty(nameof(header.TranscriptHeaderPresentation))!
            .GetCustomAttribute<DataMemberAttribute>());
        Assert.IsTrue(typeof(WindowsSandboxTranscriptHeaderPresentationViewModel).IsDefined(typeof(DataContractAttribute), inherit: false));
        Assert.IsNotNull(typeof(WindowsSandboxTranscriptHeaderPresentationViewModel)
            .GetProperty(nameof(headerPresentation.SelectedWindowsSandboxBackendId))!
            .GetCustomAttribute<DataMemberAttribute>());
        MethodInfo ownerPropertyChanged = typeof(ChatViewModel).GetMethod("OnPropertyChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ownerPropertyChanged.Invoke(vm, [string.Empty]);
        CollectionAssert.Contains(headerPresentationChanges, string.Empty,
            "An empty property name must forward the INotifyPropertyChanged all-properties notification.");
        headerPresentationChanges.Clear();
        Assert.AreEqual(0, vm.Items.Count);
        Assert.IsTrue(vm.IsThreadEmpty);
        Assert.IsNotNull(typeof(ChatViewModel).GetProperty(nameof(vm.TranscriptItems))!.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsNull(typeof(ChatViewModel).GetProperty(nameof(vm.Items))!.GetCustomAttribute<DataMemberAttribute>());

        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        Assert.IsTrue(vm.ShowWindowsSandboxPanel);
        CollectionAssert.Contains(headerPresentationChanges, nameof(headerPresentation.ShowWindowsSandboxPanel));
        vm.Items.Add(first);
        CollectionAssert.AreEqual(new[] { header, first }, vm.TranscriptItems.ToArray());
        vm.Items.Add(second);
        CollectionAssert.AreEqual(new[] { header, first, second }, vm.TranscriptItems.ToArray());
        Assert.IsFalse(vm.IsThreadEmpty);

        vm.Items.Move(1, 0);
        CollectionAssert.AreEqual(new[] { header, second, first }, vm.TranscriptItems.ToArray());

        var replacement = new ChatItemViewModel("Codex", "replacement", ConversationEventKind.AgentMessageDelta);
        vm.Items[0] = replacement;
        CollectionAssert.AreEqual(new[] { header, replacement, first }, vm.TranscriptItems.ToArray());

        vm.Items.RemoveAt(1);
        CollectionAssert.AreEqual(new[] { header, replacement }, vm.TranscriptItems.ToArray());

        MethodInfo setConnectedProfile = typeof(ChatViewModel).GetMethod("SetConnectedProfileName", BindingFlags.NonPublic | BindingFlags.Instance)!;
        setConnectedProfile.Invoke(vm, ["remote-profile"]);
        Assert.IsFalse(vm.ShowWindowsSandboxPanel);
        CollectionAssert.AreEqual(new[] { replacement }, vm.TranscriptItems.ToArray(),
            "The synthetic row must leave a non-empty transcript when local controls are unavailable.");
        setConnectedProfile.Invoke(vm, [null]);
        CollectionAssert.AreEqual(new[] { header, replacement }, vm.TranscriptItems.ToArray(),
            "The same stable header must return when local sandbox controls become visible.");

        vm.Items.Clear();
        CollectionAssert.AreEqual(new[] { header }, vm.TranscriptItems.ToArray());
        Assert.IsTrue(vm.IsThreadEmpty);
    }

    [TestMethod]
    public void TranscriptItems_MirrorRangeChangesAndRepairNonEmptyReset()
    {
        using var vm = new ChatViewModel(
            new FakeWorkerBridge(),
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var first = new ChatItemViewModel("You", "first", ConversationEventKind.ItemStarted);
        var second = new ChatItemViewModel("Codex", "second", ConversationEventKind.AgentMessageDelta);
        var third = new ChatItemViewModel("Codex", "third", ConversationEventKind.AgentMessageDelta);
        var fourth = new ChatItemViewModel("Codex", "fourth", ConversationEventKind.AgentMessageDelta);
        vm.Items.Add(first);
        vm.Items.Add(fourth);

        NotifyCollectionChangedEventHandler collectionHandler = CreateItemsCollectionHandler(vm);
        vm.Items.CollectionChanged -= collectionHandler;
        try
        {
            vm.Items.Insert(1, second);
            vm.Items.Insert(2, third);
        }
        finally
        {
            vm.Items.CollectionChanged += collectionHandler;
        }

        InvokeMirrorTranscriptItems(vm, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add,
            new ArrayList { second, third },
            1));
        CollectionAssert.AreEqual(new[] { first, second, third, fourth }, vm.TranscriptItems.ToArray());

        vm.Items.CollectionChanged -= collectionHandler;
        try
        {
            vm.Items.RemoveAt(1);
            vm.Items.RemoveAt(1);
        }
        finally
        {
            vm.Items.CollectionChanged += collectionHandler;
        }

        InvokeMirrorTranscriptItems(vm, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Remove,
            new ArrayList { second, third },
            1));
        CollectionAssert.AreEqual(new[] { first, fourth }, vm.TranscriptItems.ToArray());

        var stray = new ChatItemViewModel("Codex", "stale projection row", ConversationEventKind.AgentMessageDelta);
        vm.TranscriptItems.Insert(1, stray);
        InvokeMirrorTranscriptItems(vm, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        CollectionAssert.AreEqual(new[] { first, fourth }, vm.TranscriptItems.ToArray());
    }

    private static NotifyCollectionChangedEventHandler CreateItemsCollectionHandler(ChatViewModel vm)
    {
        MethodInfo handler = typeof(ChatViewModel).GetMethod("OnItemsCollectionChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return handler.CreateDelegate<NotifyCollectionChangedEventHandler>(vm);
    }

    private static void InvokeMirrorTranscriptItems(ChatViewModel vm, NotifyCollectionChangedEventArgs args)
    {
        MethodInfo mirror = typeof(ChatViewModel).GetMethod("MirrorTranscriptItems", BindingFlags.NonPublic | BindingFlags.Instance)!;
        mirror.Invoke(vm, [args]);
    }

    [TestMethod]
    public void WindowsSandboxBackendSelection_PersistsStableIdAndReportsPendingRestart()
    {
        var bridge = new FakeWorkerBridge();
        var store = new MemorySettingsStore(new ExtensionSettings());
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        CollectionAssert.AreEqual(ExpectedWindowsSandboxBackendIds, vm.WindowsSandboxBackends.Select(option => option.Id).ToArray());
        Assert.AreEqual("follow", vm.SelectedWindowsSandboxBackendId);
        Assert.IsFalse(vm.HasWindowsSandboxBackendPending, "Nothing is pending before a local start.");

        MethodInfo setConnected = typeof(ChatViewModel).GetMethod("SetConnectedSandboxBackend", BindingFlags.NonPublic | BindingFlags.Instance)!;
        setConnected.Invoke(vm, ["follow"]);
        vm.SelectedWindowsSandboxBackendId = "requireMxc";

        Assert.AreEqual("requireMxc", store.Settings.WindowsSandboxBackendId);
        StringAssert.Contains(vm.WindowsSandboxBackendHelpText, "Applies the next time the local app-server starts.");
        Assert.IsTrue(vm.HasWindowsSandboxBackendPending);
        StringAssert.Contains(vm.WindowsSandboxBackendPendingText, "\"Follow Codex configuration\"");

        vm.SelectedWindowsSandboxBackendId = "unknown-backend";
        Assert.AreEqual("requireMxc", store.Settings.WindowsSandboxBackendId, "Unknown IDs are ignored.");

        setConnected.Invoke(vm, [null]);
        Assert.IsFalse(vm.HasWindowsSandboxBackendPending, "Remote connections never apply the local backend.");
    }

    [TestMethod]
    public async Task WindowsSandboxStatus_ShowsWorkerDiagnosisAndSetupReadiness()
    {
        var bridge = new FakeWorkerBridge
        {
            WindowsSandboxReadinessHandler = (_, _) => Task.FromResult(new WindowsSandboxReadinessResult
            {
                IsWindows = true,
                IsLocalStdio = true,
                Status = "ready",
                AppliedBackendPreference = WindowsSandboxBackendPreference.PreferMxc,
                BackendNotice = "Managed policy allows MXC.",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        Assert.IsTrue(vm.ShowWindowsSandboxPanel);

        MethodInfo check = typeof(ChatViewModel).GetMethod("CheckWindowsSandboxReadinessAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)check.Invoke(vm, null)!;

        Assert.AreEqual("Managed policy allows MXC.", vm.WindowsSandboxBackendStatusText);
        Assert.AreEqual("Setup readiness: ready", vm.WindowsSandboxStatusText);
    }

    [TestMethod]
    public async Task WindowsSandboxPanel_StaysAvailableAfterAFailedLocalStart()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus degraded = OwnerStatus("owner-a", 1, 4);
        degraded.State = WorkerConnectionState.Degraded;
        await bridge.PublishStateAsync(degraded);

        Assert.IsTrue(vm.ShowWindowsSandboxPanel, "The backend can be changed after \"Require MXC\" prevented startup.");
        Assert.IsFalse(vm.ShowWindowsSandboxSetup, "Legacy setup needs a ready connection.");
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardsThreadPageCompletedForPreviousOwner()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));

        var response = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The Worker fake intentionally holds this request until the owner changes.
        bridge.ListThreadsHandler = (_, _) => response.Task;
#pragma warning restore VSTHRD003
        MethodInfo loadMore = typeof(ChatViewModel).GetMethod("LoadMoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task loading = (Task)loadMore.Invoke(vm, null)!;

        Task ownerChange = bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        response.SetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "old-owner-thread" }] });
#pragma warning disable VSTHRD003 // Both owner refresh and the stale page are held by the test-controlled response.
        await loading;
        await ownerChange;
#pragma warning restore VSTHRD003

        Assert.AreEqual(0, vm.Threads.Count);
    }

    [TestMethod]
    public async Task ThreadReadState_SelectionDoesNotMarkReadAndExplicitActionUsesRevision()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a", Preview = "Unread conversation" };

        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot
        {
            Kind = ThreadReadStateKind.UnreadTurn,
            Revision = "revision-1",
            TurnId = "turn-opaque",
        });
        await Task.Delay(20);

        Assert.AreEqual(0, bridge.UpdateThreadReadStateCallCount, "Selecting or loading a conversation must not mark it read.");
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == thread.Id).IsUnread);
        Assert.IsTrue(vm.MarkSelectedThreadReadCommand.CanExecute);
        Assert.IsFalse(vm.MarkSelectedThreadUnreadCommand.CanExecute);

        await RunCommandAsync(vm.MarkSelectedThreadReadCommand);

        Assert.AreEqual(1, bridge.UpdateThreadReadStateCallCount);
        Assert.AreEqual(thread.Id, bridge.LastUpdateThreadReadStateRequest!.ThreadId);
        Assert.AreEqual("revision-1", bridge.LastUpdateThreadReadStateRequest.ExpectedRevision);
        Assert.IsTrue(bridge.LastUpdateThreadReadStateRequest.MarkRead);
        Assert.AreEqual(ThreadReadStateKind.Read, vm.SelectedThreadReadState!.Kind);
        Assert.IsTrue(vm.MarkSelectedThreadUnreadCommand.CanExecute);
    }

    [TestMethod]
    public async Task ThreadReadState_ControlsAreRepublishedAfterTheUpdateLeavesFlight()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a", ModelProviderId = "azure" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" });

        // Remote UI reads a bound value when PropertyChanged is raised, so the last published value
        // is what the Visibility binding shows.
        bool? publishedUnreadVisibility = null;
        bool? publishedReadVisibility = null;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatViewModel.CanMarkSelectedThreadUnread))
            {
                publishedUnreadVisibility = vm.CanMarkSelectedThreadUnread;
            }
            else if (args.PropertyName == nameof(ChatViewModel.CanMarkSelectedThreadRead))
            {
                publishedReadVisibility = vm.CanMarkSelectedThreadRead;
            }
        };

        await RunCommandAsync(vm.MarkSelectedThreadReadCommand);

        Assert.IsTrue(publishedUnreadVisibility, "\"Mark as unread\" must be published as visible once the update completes.");
        Assert.IsFalse(publishedReadVisibility);
    }

    [TestMethod]
    public async Task ThreadReadState_OwnUpdateNotificationIsNotReportedAsConcurrentChange()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        var pendingUpdate = new TaskCompletionSource<UpdateThreadReadStateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake holds the response so the server notification can arrive first.
        bridge.UpdateThreadReadStateHandler = (_, _) => pendingUpdate.Task;
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a", ModelProviderId = "azure" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" });
        int readsBeforeUpdate = bridge.ReadThreadCallCount;
        var committed = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "revision-2" };

        Task update = RunCommandAsync(vm.MarkSelectedThreadReadCommand);
        await WaitForAsync(() => bridge.UpdateThreadReadStateCallCount == 1);
        await bridge.PublishThreadReadStateChangedAsync(new ThreadReadStateChangedEvent { ThreadId = thread.Id, State = committed });
        pendingUpdate.SetResult(new UpdateThreadReadStateResult { Succeeded = true, State = committed });
        await update;

        Assert.AreEqual(readsBeforeUpdate, bridge.ReadThreadCallCount, "The client's own committed receipt needs no reread.");
        Assert.AreEqual("Conversation marked as read.", vm.ThreadReadStateStatusText);

        // A notification that arrives after the response carries the same receipt.
        await bridge.PublishThreadReadStateChangedAsync(new ThreadReadStateChangedEvent { ThreadId = thread.Id, State = committed });

        Assert.AreEqual("Conversation marked as read.", vm.ThreadReadStateStatusText);
        Assert.AreEqual("revision-2", vm.SelectedThreadReadState!.Revision);
    }

    [TestMethod]
    public async Task ThreadReadState_UnknownUpdateOutcomeRereadsInsteadOfResending()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        bridge.UpdateThreadReadStateHandler = (_, _) => Task.FromResult(new UpdateThreadReadStateResult { OutcomeUnknown = true });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" });
        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId },
            ReadState = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "committed-revision" },
        });
        int readsBeforeUpdate = bridge.ReadThreadCallCount;

        await RunCommandAsync(vm.MarkSelectedThreadReadCommand);

        Assert.AreEqual(1, bridge.UpdateThreadReadStateCallCount, "An unknown outcome must not resend the update.");
        Assert.AreEqual(readsBeforeUpdate + 1, bridge.ReadThreadCallCount);
        Assert.AreEqual("committed-revision", vm.SelectedThreadReadState!.Revision);
        StringAssert.Contains(vm.ThreadReadStateStatusText, "could not be confirmed");
        Assert.IsTrue(vm.MarkSelectedThreadUnreadCommand.CanExecute);
    }

    [TestMethod]
    public async Task ThreadReadState_SelectionKeepsUnreadMarkerWhenHistoryReadFails()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" });
        bridge.ReadThreadHandler = (_, _) => throw new IOException("simulated history failure");

        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);

        Assert.IsTrue(vm.ThreadRows.Single().IsUnread, "Selecting a conversation must not hide its unread marker.");
        Assert.AreEqual("revision-1", vm.SelectedThreadReadState!.Revision);
    }

    [TestMethod]
    public async Task ThreadRows_MirrorListOrderWhenSelectedThreadLeavesTheFirstPage()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-a" }, new ThreadSummary { Id = "thread-b" }],
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        vm.SelectedThreadRow = vm.ThreadRows.First();
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, "thread-a", new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" });
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-b" }, new ThreadSummary { Id = "thread-c" }],
        });

        await InvokeThreadListMethodAsync(vm, "ReloadThreadsAsync");

        CollectionAssert.AreEqual(ExpectedRowIdsAfterSelectedThreadLeavesPage, vm.ThreadRows.Select(row => row.Id).ToArray());
        Assert.AreEqual("thread-a", vm.SelectedThread?.Id);
        Assert.AreEqual("revision-1", vm.SelectedThreadReadState?.Revision, "The selected row keeps its read state while off the loaded pages.");
    }

    [TestMethod]
    public async Task ThreadList_RetiredOwnerRequestNeitherBlocksNorStalesTheNewOwnerList()
    {
        var bridge = new FakeWorkerBridge();
        var oldOwnerPage = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        int callsBeforeSynchronization = bridge.ListThreadsCallCount;
#pragma warning disable VSTHRD003 // The fake holds the retired owner's synchronization until the new owner has loaded.
        bridge.ListThreadsHandler = (_, _) => oldOwnerPage.Task;
#pragma warning restore VSTHRD003
        Task oldSynchronization = (Task)typeof(ChatViewModel).GetMethod("SynchronizeRecoveredThreadListAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [CancellationToken.None])!;
        await WaitForAsync(() => bridge.ListThreadsCallCount == callsBeforeSynchronization + 1);

        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "new-owner-thread" }],
            NextCursor = "next-page",
        });
        Task ownerChange = bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        await WaitForAsync(() => vm.Status.Target?.OwnerGeneration == 2);
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        await ownerChange;

        Assert.AreEqual(callsBeforeSynchronization + 2, bridge.ListThreadsCallCount,
            "The retired synchronization and new-owner page use independent list requests.");
        Assert.AreEqual("new-owner-thread", vm.Threads.Single().Id);

        oldOwnerPage.SetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "old-owner-thread" }] });
        await oldSynchronization;

        Assert.AreEqual("new-owner-thread", vm.Threads.Single().Id);
        Assert.IsTrue(vm.LoadMoreCommand.CanExecute, "A superseded synchronization must not mark the new owner's list stale.");
        Assert.IsFalse(vm.RecoveryStatusText.Contains("could not be synchronized", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ThreadReadState_ListRowsDisplayUnreadStateAndKeepSelectionByIdAfterReload()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-a", Preview = "Updated title" }],
            ReadStatesAvailable = true,
            ReadStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal)
            {
                ["thread-a"] = new() { Kind = ThreadReadStateKind.UnreadTurn, Revision = "revision-1" },
            },
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        Task load = (Task)typeof(ChatViewModel).GetMethod("LoadMoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null)!;
        await load;

        ThreadHistoryRowViewModel row = vm.ThreadRows.Single();
        Assert.AreEqual("thread-a", row.Id);
        Assert.IsTrue(row.IsUnread);
        vm.SelectedThreadRow = row;

        Task reload = (Task)typeof(ChatViewModel).GetMethod("ReloadThreadsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null)!;
        await reload;

        Assert.AreEqual("thread-a", vm.SelectedThread?.Id);
        Assert.AreEqual("thread-a", vm.SelectedThreadRow?.Id);
        Assert.AreEqual("Updated title\n", vm.ThreadRows.Single().Preview);
        Assert.IsTrue(vm.ThreadRows.Single().IsUnread);
    }

    [TestMethod]
    public async Task ThreadReadState_ConflictRefreshesStateAndWaitsForAnotherUserAction()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        bridge.UpdateThreadReadStateHandler = (request, _) => Task.FromResult(new UpdateThreadReadStateResult
        {
            ThreadId = request.ThreadId,
            Conflict = true,
            State = new ThreadReadStateSnapshot
            {
                Kind = ThreadReadStateKind.UnreadThreadStart,
                Revision = "revision-2",
            },
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot
        {
            Kind = ThreadReadStateKind.UnreadTurn,
            Revision = "revision-1",
        });

        await RunCommandAsync(vm.MarkSelectedThreadReadCommand);

        Assert.AreEqual(1, bridge.UpdateThreadReadStateCallCount, "A conflict must not trigger an automatic retry.");
        Assert.AreEqual("revision-1", bridge.LastUpdateThreadReadStateRequest!.ExpectedRevision);
        Assert.AreEqual("revision-2", vm.SelectedThreadReadState!.Revision);
        StringAssert.Contains(vm.ThreadReadStateStatusText, "choose again");

        await RunCommandAsync(vm.MarkSelectedThreadReadCommand);

        Assert.AreEqual(2, bridge.UpdateThreadReadStateCallCount, "A new explicit click may use the refreshed revision.");
        Assert.AreEqual("revision-2", bridge.LastUpdateThreadReadStateRequest!.ExpectedRevision);
    }

    [TestMethod]
    public async Task ThreadReadState_SerializesSameThreadUpdatesAcrossReadAndUnreadCommands()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        var pendingUpdate = new TaskCompletionSource<UpdateThreadReadStateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int updateCount = 0;
#pragma warning disable VSTHRD003 // The fake holds the first read-state mutation until the notification race is exercised.
        bridge.UpdateThreadReadStateHandler = (request, _) => Interlocked.Increment(ref updateCount) == 1
            ? pendingUpdate.Task
            : Task.FromResult(new UpdateThreadReadStateResult
            {
                ThreadId = request.ThreadId,
                Succeeded = true,
                State = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadThreadStart, Revision = "revision-3" },
            });
#pragma warning restore VSTHRD003
        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId },
            ReadState = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "revision-2" },
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot
        {
            Kind = ThreadReadStateKind.UnreadTurn,
            Revision = "revision-1",
            TurnId = "turn-1",
        });
        int readsBeforeUpdate = bridge.ReadThreadCallCount;

        Task firstUpdate = RunCommandAsync(vm.MarkSelectedThreadReadCommand);
        await WaitForAsync(() => Volatile.Read(ref updateCount) == 1);
        await bridge.PublishThreadReadStateChangedAsync(new ThreadReadStateChangedEvent
        {
            ThreadId = thread.Id,
            State = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "revision-2" },
        });

        Assert.IsFalse(vm.MarkSelectedThreadUnreadCommand.CanExecute, "A state notification must not allow a second update while the first is pending.");
        await RunCommandAsync(vm.MarkSelectedThreadUnreadCommand);
        Assert.AreEqual(1, updateCount, "A second command for the same conversation must wait for another explicit action.");

        pendingUpdate.SetResult(new UpdateThreadReadStateResult
        {
            ThreadId = thread.Id,
            Succeeded = true,
            State = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "older-response" },
        });
        await firstUpdate;

        Assert.AreEqual(readsBeforeUpdate + 1, bridge.ReadThreadCallCount, "A successful update that races a notification must reread thread/read state.");
        Assert.AreEqual("revision-2", vm.SelectedThreadReadState!.Revision, "The newer notification wins over the delayed response.");
        Assert.IsTrue(vm.MarkSelectedThreadUnreadCommand.CanExecute);
        await RunCommandAsync(vm.MarkSelectedThreadUnreadCommand);

        Assert.AreEqual(2, updateCount);
        Assert.AreEqual("revision-2", bridge.LastUpdateThreadReadStateRequest!.ExpectedRevision);
        Assert.IsFalse(bridge.LastUpdateThreadReadStateRequest.MarkRead);
    }

    [TestMethod]
    public async Task ThreadReadState_NewConversationReadsInitialState()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId },
            ReadState = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadThreadStart, Revision = "revision-new" },
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual("thread-1", vm.SelectedThread!.Id);
        Assert.AreEqual(1, bridge.ReadThreadCallCount, "thread/start returns no read state, so the new row reads it once.");
        Assert.AreEqual(ThreadReadStateKind.UnreadThreadStart, vm.SelectedThreadReadState!.Kind);
        Assert.AreEqual("revision-new", vm.SelectedThreadReadState.Revision);
        Assert.IsTrue(vm.MarkSelectedThreadReadCommand.CanExecute);
    }

    [TestMethod]
    public async Task ThreadReadState_JoinedConversationRereadsStateAfterResume()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        int readNumber = 0;
        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId },
            ReadState = new ThreadReadStateSnapshot
            {
                Kind = ThreadReadStateKind.Read,
                Revision = $"revision-{Interlocked.Increment(ref readNumber)}",
            },
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a", ModelProviderId = "azure" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        Assert.AreEqual("revision-1", vm.SelectedThreadReadState!.Revision);

        await RunCommandAsync(vm.JoinThreadCommand);

        Assert.IsTrue(vm.IsThreadJoined);
        Assert.AreEqual("azure", bridge.LastResumeRequest?.ModelProviderId);
        Assert.AreEqual("revision-2", vm.SelectedThreadReadState!.Revision, "thread/resume returns no read state, so the row rereads it.");
    }

    [TestMethod]
    public async Task ThreadReadState_StableConnectionDoesNotReadStateAfterNewConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual("thread-1", vm.SelectedThread!.Id);
        Assert.AreEqual(0, bridge.ReadThreadCallCount);
    }

    [TestMethod]
    public async Task ThreadReadState_NotificationWinsOverOlderListSnapshot()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        var listPage = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
#pragma warning disable VSTHRD003 // The fake deliberately holds this list response until the test publishes a newer state.
        bridge.ListThreadsHandler = async (_, _) => await listPage.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot
        {
            Kind = ThreadReadStateKind.Read,
            Revision = "revision-1",
        });

        Task load = (Task)typeof(ChatViewModel).GetMethod("LoadMoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null)!;
        await bridge.PublishThreadReadStateChangedAsync(new ThreadReadStateChangedEvent
        {
            ThreadId = thread.Id,
            State = new ThreadReadStateSnapshot
            {
                Kind = ThreadReadStateKind.UnreadTurn,
                Revision = "revision-2",
                TurnId = "turn-2",
            },
        });
        listPage.SetResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = thread.Id }],
            ReadStatesAvailable = true,
            ReadStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal)
            {
                [thread.Id] = new() { Kind = ThreadReadStateKind.Read, Revision = "revision-1" },
            },
        });
        await load;

        Assert.AreEqual("revision-2", vm.ThreadRows.Single(row => row.Id == thread.Id).ReadState.Revision);
        Assert.IsTrue(vm.ThreadRows.Single(row => row.Id == thread.Id).IsUnread);
    }

    [TestMethod]
    public async Task ThreadList_WrongOwnerPageKeepsRowsAndCursor()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-a" }],
            NextCursor = "cursor-next",
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        ThreadSummary existing = vm.Threads.Single();

        bridge.PreserveThreadPageOwner = true;
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-b" }],
            NextCursor = "wrong-cursor",
            StatePartitionFingerprint = "different-owner",
        });
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");

        Assert.AreSame(existing, vm.Threads.Single());
        Assert.AreEqual("cursor-next", GetPrivateField<string?>(vm, "nextCursor"));
    }

    [TestMethod]
    public async Task ThreadList_FailedRefreshPreservesRowsSelectionAndCursor()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
        {
            Threads = [new ThreadSummary { Id = "thread-a", Preview = "Before refresh" }],
            NextCursor = "cursor-before-refresh",
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        ThreadSummary existing = vm.Threads.Single();
        vm.SelectedThread = existing;
        await WaitForHistoryLoadAsync(vm);
        bridge.ListThreadsHandler = (_, _) => throw new IOException("simulated refresh failure");

        await InvokeThreadListMethodAsync(vm, "ReloadThreadsAsync");

        Assert.AreSame(existing, vm.Threads.Single());
        Assert.AreEqual("thread-a", vm.SelectedThread?.Id);
        Assert.AreEqual("cursor-before-refresh", GetPrivateField<string?>(vm, "nextCursor"));
        StringAssert.Contains(vm.HistoryStatusText, "Existing conversations were kept");
    }

    [TestMethod]
    public async Task ThreadList_DeduplicatesPageIdsAndSuppressesConcurrentLoadMore()
    {
        var bridge = new FakeWorkerBridge();
        var firstPage = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        int callsBeforeFirstLoad = bridge.ListThreadsCallCount;
#pragma warning disable VSTHRD003 // The fake deliberately holds the first page while a duplicate request is suppressed.
        bridge.ListThreadsHandler = async (_, _) => await firstPage.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003

        Task firstLoad = InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        await Task.Delay(20);
        Task duplicateLoad = InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        await duplicateLoad;
        Assert.AreEqual(callsBeforeFirstLoad + 1, bridge.ListThreadsCallCount);
        firstPage.SetResult(new ThreadPage
        {
            Threads =
            [
                new ThreadSummary { Id = "thread-a" },
                new ThreadSummary { Id = "thread-a" },
            ],
            NextCursor = "cursor-next",
        });
        await firstLoad;

        bridge.ListThreadsHandler = (_, cursor) => Task.FromResult(new ThreadPage
        {
            Threads =
            [
                new ThreadSummary { Id = "thread-a" },
                new ThreadSummary { Id = "thread-b" },
                new ThreadSummary { Id = "thread-b" },
            ],
        });
        await InvokeThreadListMethodAsync(vm, "LoadMoreAsync");

        CollectionAssert.AreEqual(ExpectedThreadIdsAfterDuplicatePages, vm.Threads.Select(thread => thread.Id).ToArray());
    }

    [TestMethod]
    public async Task ThreadReadState_RequiresNegotiatedExperimentalApiAndValidRevision()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings
        {
            ExperimentalApiEnabled = true,
        }));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var thread = new ThreadSummary { Id = "thread-a" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForHistoryLoadAsync(vm);
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot
        {
            Kind = ThreadReadStateKind.Read,
            Revision = "revision-1",
        });

        Assert.IsFalse(vm.IsThreadReadStateAvailable, "A saved opt-in does not enable an API on a connection that did not negotiate it.");
        Assert.IsTrue(vm.ShowReadStateExperimentalNotice, "The history area should explain the experimental API requirement once.");
        Assert.IsFalse(vm.ShowSelectedThreadReadState, "Stable connections keep the selected-thread controls hidden.");
        Assert.IsFalse(vm.CanUpdateSelectedThreadReadState);
        Assert.IsFalse(vm.MarkSelectedThreadUnreadCommand.CanExecute);

        bridge.ExperimentalApi = true;
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        ApplyThreadReadState(vm, thread.Id, new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read });

        Assert.IsTrue(vm.IsThreadReadStateAvailable);
        Assert.IsFalse(vm.ShowReadStateExperimentalNotice);
        Assert.IsTrue(vm.ShowSelectedThreadReadState);
        Assert.IsFalse(vm.CanUpdateSelectedThreadReadState, "A valid state without an opaque revision is not actionable.");
    }

    [TestMethod]
    public async Task ThreadReadState_DiscardsLateReadWhenSelectionReturnsToSameThread()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        var firstRead = new TaskCompletionSource<ThreadReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int readNumber = 0;
        bridge.ReadThreadHandler = (request, _) => Interlocked.Increment(ref readNumber) == 1
            ? firstRead.Task
            : Task.FromResult(new ThreadReadResult
            {
                Thread = new ThreadSummary { Id = request.ThreadId },
                ReadState = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Read, Revision = "latest" },
            });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        var first = new ThreadSummary { Id = "thread-a" };
        var second = new ThreadSummary { Id = "thread-b" };
        vm.Threads.Add(first);
        vm.Threads.Add(second);
        vm.SelectedThread = first;
        vm.SelectedThread = second;
        vm.SelectedThread = first;
        for (int attempt = 0; attempt < 100 && readNumber < 3; attempt++)
        {
            await Task.Delay(10);
        }

        for (int attempt = 0; attempt < 100 && vm.SelectedThreadReadState?.Revision != "latest"; attempt++)
        {
            await Task.Delay(10);
        }

        firstRead.SetResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = first.Id },
            ReadState = new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.UnreadTurn, Revision = "stale" },
        });
        for (int attempt = 0; attempt < 100 && vm.ThreadReadStateStatusText.Contains("Loading", StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(first.Id, vm.SelectedThread?.Id);
        Assert.AreEqual("latest", vm.SelectedThreadReadState?.Revision);
        Assert.AreEqual(ThreadReadStateKind.Read, vm.SelectedThreadReadState?.Kind);
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardsLogoutCompletedForPreviousOwner()
    {
        var accountRead = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // Keep the replacement owner's account read pending during the logout race.
        var bridge = new FakeWorkerBridge { GetAccountStatusHandler = _ => accountRead.Task };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));

        var response = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The Worker fake intentionally holds this request until the owner changes.
        bridge.LogoutHandler = (_, _) => response.Task;
#pragma warning restore VSTHRD003
        MethodInfo signOut = typeof(ChatViewModel).GetMethod("SignOutAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task logout = (Task)signOut.Invoke(vm, null)!;
        for (int attempt = 0; attempt < 100 && bridge.LastLogoutRequest is null; attempt++)
        {
            await Task.Delay(10);
        }

        Assert.IsNotNull(bridge.LastLogoutRequest);
        Assert.AreEqual("owner-a", bridge.LastLogoutRequest!.StatePartitionFingerprint);
        Assert.AreEqual(1, bridge.LastLogoutRequest.OwnerGeneration);
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        response.SetResult(new AccountStatus { State = AccountState.SignedOut });
#pragma warning disable VSTHRD003 // The test is waiting for the reflected ViewModel operation started above.
        await logout;
#pragma warning restore VSTHRD003

        Assert.AreEqual(AccountState.Checking, vm.Account.State);
        accountRead.TrySetCanceled();
    }

    [TestMethod]
    public async Task ChatViewModel_AccountChangeReconnectClearsStateAndKeepsSignInAvailable()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        vm.Items.Add(new ChatItemViewModel("Codex", "Previous owner's history", ConversationEventKind.AgentMessageDelta));
        vm.ComposerText = "unsent owner draft";

        // The Worker retires owner A after the owner's own logout and connects owner B itself.
        WorkerStatus connecting = OwnerStatus("owner-b", 2, 5);
        connecting.State = WorkerConnectionState.Connecting;
        connecting.Message = "The account changed. Starting a new isolated session...";
        await bridge.PublishStateAsync(connecting);
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        int canExecuteNotifications = 0;
        vm.AccountCommand.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AsyncCommand.CanExecute))
            {
                canExecuteNotifications++;
            }
        };
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedOut });

        // Remote UI re-reads the button state only on PropertyChanged("CanExecute").
        Assert.IsTrue(canExecuteNotifications > 0);
        Assert.AreEqual(0, vm.Items.Count);
        Assert.AreEqual(string.Empty, vm.ComposerText);
        Assert.AreEqual(AccountState.SignedOut, vm.Account.State);
        Assert.IsTrue(vm.AccountCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardsSyntheticChoiceFromPreviousOwner()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        object oldOwner = CaptureOwnerSnapshot(vm);
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));

        MethodInfo resolve = typeof(ChatViewModel).GetMethod("ResolveSyntheticUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var answers = new Dictionary<string, UserInputAnswer>
        {
            ["choice"] = new() { Kind = UserInputAnswerKind.SelectedOptions, OptionIds = ["old-owner-id"] },
        };
        await (Task)resolve.Invoke(vm, [new UserInputRequest(), "synthetic-old", answers, UserInputAction.Submit, oldOwner, null])!;

        Assert.IsNull(bridge.LastStartTurnRequest);
        Assert.IsFalse(vm.HasActiveUserInput);
        Assert.AreEqual(string.Empty, vm.ComposerText);
    }

    [TestMethod]
    public async Task ChatViewModel_SelectingHistoryIsReadOnlyUntilExplicitJoin()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        var thread = new ThreadSummary { Id = "thread-history" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.HistoryStatusText.Contains("history", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(vm.IsHistoryOnly);
        Assert.IsNull(bridge.LastResumeRequest);
        Assert.IsTrue(vm.JoinThreadCommand.CanExecute, "Joining is available only as an explicit user action.");
        Assert.IsFalse(vm.SendCommand.CanExecute);

        await RunCommandAsync(vm.JoinThreadCommand);

        Assert.AreEqual("thread-history", bridge.LastResumeRequest!.ThreadId);
        Assert.IsTrue(bridge.LastResumeRequest.UserConfirmed);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.IsFalse(vm.IsHistoryOnly);
    }

    [TestMethod]
    public async Task ChatViewModel_OwnerChangeQuarantinesDraftAndRestoreRequiresJoinedThread()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        vm.ComposerText = "unsubmitted prompt";
        vm.PlanModeEnabled = true;

        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));

        Assert.AreEqual(string.Empty, vm.ComposerText);
        Assert.IsFalse(vm.PlanModeEnabled, "An owner change must clear the active mode before any draft is explicitly restored.");
        Assert.IsNotNull(vm.QuarantinedDraft);
        Assert.IsFalse(vm.RestoreQuarantinedDraftCommand.CanExecute);

        var thread = new ThreadSummary { Id = "new-owner-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.HistoryStatusText.Contains("history", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(vm.RestoreQuarantinedDraftCommand.CanExecute);

        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.RestoreQuarantinedDraftCommand.CanExecute);
        await RunCommandAsync(vm.RestoreQuarantinedDraftCommand);

        Assert.AreEqual("unsubmitted prompt", vm.ComposerText);
        Assert.IsTrue(vm.PlanModeEnabled, "Explicitly restoring the quarantined draft also restores its composer mode.");
        Assert.IsNull(vm.QuarantinedDraft);
        StringAssert.Contains(vm.RecoveryStatusText, "settings were unavailable");
    }

    [TestMethod]
    public async Task ChatViewModel_QuarantinedDraftRestoresDefaultPlanMode()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        vm.ComposerText = "draft with default mode";

        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        vm.PlanModeEnabled = true;

        var thread = new ThreadSummary { Id = "new-owner-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.HistoryStatusText.Contains("history", StringComparison.OrdinalIgnoreCase));
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(vm.RestoreQuarantinedDraftCommand);

        Assert.IsFalse(vm.PlanModeEnabled, "A restored default-mode draft must replace the target composer's current mode.");
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardQuarantinedDraftDoesNotPopulateComposer()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        vm.ComposerText = "do not send automatically";
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));

        await RunCommandAsync(vm.DiscardQuarantinedDraftCommand);

        Assert.IsNull(vm.QuarantinedDraft);
        Assert.AreEqual(string.Empty, vm.ComposerText);
        Assert.IsNull(bridge.LastStartTurnRequest);
    }

    [TestMethod]
    public async Task ChatViewModel_HistoryWindowOverflowMarksStaleAndKeepsVisibleBound()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadItemsHandler = (request, _) =>
        {
            int start = request.Cursor is null
                ? 0
                : int.TryParse(request.Cursor.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int cursorValue)
                    ? cursorValue
                    : throw new InvalidOperationException("The fake history cursor must be an integer.");
            int end = Math.Min(start + request.Limit, 1001);
            ThreadHistoryItem[] items = Enumerable.Range(start, end - start)
                .Select(index => new ThreadHistoryItem
                {
                    Id = $"history-{index}",
                    TurnId = "turn-history",
                    Type = "assistant_message",
                    Text = $"history row {index}",
                })
                .ToArray();
            string? nextCursor = end < 1001 ? end.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new ThreadItemsPage { Items = items, NextCursor = nextCursor });
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-history-bound" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.CanLoadOlderHistory);

        while (vm.CanLoadOlderHistory && !vm.IsHistoryStale)
        {
            await RunCommandAsync(vm.LoadOlderHistoryCommand);
        }

        Assert.IsTrue(vm.IsHistoryStale);
        Assert.IsTrue(vm.HasHistoryNotice);
        Assert.IsTrue(vm.HistoryStatusText.Contains("Refresh", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(vm.Items.Count <= 1000);
        Assert.IsTrue(vm.RefreshHistoryCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_HistoryPagesRenderChronologicallyAndNewThreadClearsCursor()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadItemsHandler = (request, _) => Task.FromResult(request.Cursor is null
            ? new ThreadItemsPage
            {
                Items = [HistoryItem("h3"), HistoryItem("h2")],
                NextCursor = "older",
            }
            : new ThreadItemsPage { Items = [HistoryItem("h1"), HistoryItem("h0")] });
        bridge.ListThreadTurnsHandler = (request, _) => Task.FromResult(request.Cursor is null
            ? new ThreadTurnsPage { Turns = [new ThreadTurnSummary { Id = "turn-3" }, new ThreadTurnSummary { Id = "turn-2" }], NextCursor = "older-turns" }
            : new ThreadTurnsPage { Turns = [new ThreadTurnSummary { Id = "turn-1" }, new ThreadTurnSummary { Id = "turn-0" }] });

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var oldThread = new ThreadSummary { Id = "old-thread" };
        vm.Threads.Add(oldThread);
        vm.SelectedThread = oldThread;
        await WaitForAsync(() => vm.CanLoadOlderHistory);

        CollectionAssert.AreEqual(new List<string> { "h2", "h3" }, HistoryItemIds(vm));
        ChatItemViewModel historicalAssistant = vm.Items.Single(item => item.ItemId == "h2");
        Assert.IsTrue(historicalAssistant.UsesBlockRendering);
        Assert.IsTrue(historicalAssistant.Blocks.Any(block => block.IsParagraph && block.Text == "h2"),
            "History assistant messages use the Markdown block renderer and must populate blocks when loaded.");
        CollectionAssert.AreEqual(new List<string> { "turn-2", "turn-3" }, vm.ThreadTurns.Select(static turn => turn.Id).ToList());
        await RunCommandAsync(vm.LoadOlderHistoryCommand);
        CollectionAssert.AreEqual(new List<string> { "h0", "h1", "h2", "h3" }, HistoryItemIds(vm));
        CollectionAssert.AreEqual(new List<string> { "turn-0", "turn-1", "turn-2", "turn-3" }, vm.ThreadTurns.Select(static turn => turn.Id).ToList());

        await RunCommandAsync(vm.NewThreadCommand);
        Assert.AreEqual("thread-1", vm.SelectedThread!.Id);
        Assert.IsFalse(vm.CanLoadOlderHistory, "A new conversation must not inherit the previous thread's cursor.");
    }

    [TestMethod]
    public async Task ChatViewModel_RestoredHistoryAppliesAgentMessageDisplayDecision()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
        {
            Items =
            [
                new ThreadHistoryItem
                {
                    Id = "hidden-answer",
                    TurnId = "turn-1",
                    Type = "agentMessage",
                    Text = "private historical answer",
                    AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                    {
                        Mode = AgentMessageDisplayMode.Hide,
                        DisplayText = "The answer was replaced with a support message.",
                    },
                    Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "private historical answer" }],
                },
                new ThreadHistoryItem
                {
                    Id = "invalid-answer",
                    TurnId = "turn-1",
                    Type = "agentMessage",
                    Text = "private invalid historical answer",
                    AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                    {
                        Mode = AgentMessageDisplayMode.Suppress,
                        DisplayText = "This response was hidden because its display instructions could not be verified.",
                    },
                },
                new ThreadHistoryItem
                {
                    Id = "null-display-answer",
                    TurnId = "turn-1",
                    Type = "agentMessage",
                    Text = "private historical body with missing display text",
                    AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                    {
                        Mode = AgentMessageDisplayMode.Hide,
                        DisplayText = null!,
                    },
                    Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "private historical body with missing display text" }],
                },
            ],
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = "thread-history" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.Items.Count == 3);

        const string hiddenLiveChoice = "Which private answer should be used?\n1. Reveal\n2. Hide";
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-history",
            TurnId = "turn-1",
            ItemId = "hidden-answer",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = hiddenLiveChoice,
            Truncated = true,
            OverflowFile = "restricted-history-overflow.txt",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-history",
            TurnId = "turn-1",
        });

        ChatItemViewModel hidden = vm.Items.Single(item => item.ItemId == "hidden-answer");
        Assert.IsTrue(hidden.Text.Contains("The answer was replaced with a support message.", StringComparison.Ordinal));
        Assert.IsFalse(hidden.Text.Contains("private historical answer", StringComparison.Ordinal));
        Assert.IsFalse(hidden.Text.Contains(hiddenLiveChoice, StringComparison.Ordinal));
        Assert.IsFalse(hidden.IsTruncated);
        Assert.IsNull(hidden.OverflowFile);
        Assert.IsNull(vm.ActiveUserInput, "A Show completion cannot undo the authoritative hidden history decision.");
        ChatItemViewModel invalid = vm.Items.Single(item => item.ItemId == "invalid-answer");
        Assert.IsTrue(invalid.Text.Contains("display instructions could not be verified", StringComparison.Ordinal));
        Assert.IsFalse(invalid.Text.Contains("private invalid historical answer", StringComparison.Ordinal));
        ChatItemViewModel nullDisplay = vm.Items.Single(item => item.ItemId == "null-display-answer");
        Assert.IsTrue(nullDisplay.Text.Contains("display instructions could not be verified", StringComparison.Ordinal));
        Assert.IsFalse(nullDisplay.Text.Contains("private historical body with missing display text", StringComparison.Ordinal));
        Assert.AreEqual(0, nullDisplay.ArtifactParts.Count, "A hidden history item must ignore parts that could contain its original body.");
    }

    [TestMethod]
    public void ChatBlockCodeFlag_NotifiesAccessibilityNameOnlyWhenChanged()
    {
        var block = new ChatBlockViewModel();
        var notifications = new List<string?>();
        block.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        Assert.IsFalse(block.IsCodeBlock);
        block.IsCodeBlock = false;
        Assert.AreEqual(0, notifications.Count);

        block.IsCodeBlock = true;
        block.IsCodeBlock = true;

        Assert.IsTrue(block.IsCodeBlock);
        CollectionAssert.AreEqual(
            new[] { nameof(ChatBlockViewModel.IsCodeBlock), nameof(ChatBlockViewModel.CodeBlockAutomationName) },
            notifications);
    }

    [TestMethod]
    public async Task ChatViewModel_HistoryRebuildsReasoningMarkdownBlocksAndExplainsMissingSummary()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
        {
            Items =
            [
                new ThreadHistoryItem
                {
                    Id = "reasoning-with-summary",
                    TurnId = "reasoning-turn",
                    Type = "reasoning_summary",
                    Text = "## Summary\n\nBecause the request needs analysis.",
                },
                new ThreadHistoryItem
                {
                    Id = "reasoning-without-summary",
                    TurnId = "reasoning-turn",
                    Type = "reasoning_summary",
                    Text = string.Empty,
                },
            ],
        });

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-reasoning-history" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.Items.Count == 2);

        ChatItemViewModel withSummary = vm.Items.Single(item => item.ItemId == "reasoning-with-summary");
        Assert.IsTrue(withSummary.UsesBlockRendering);
        Assert.IsTrue(withSummary.Blocks.Any(block => block.IsHeading && block.IsH2 && block.Text == "Summary"));
        Assert.IsTrue(withSummary.Blocks.Any(block => block.IsParagraph && block.Text == "Because the request needs analysis."));

        ChatItemViewModel withoutSummary = vm.Items.Single(item => item.ItemId == "reasoning-without-summary");
        Assert.AreEqual("No reasoning summary was saved for this item.", withoutSummary.Text);
        Assert.IsFalse(withoutSummary.IsCollapsed,
            "A missing-summary explanation must be visible without asking the user to expand an otherwise empty reasoning card.");
        Assert.IsTrue(withoutSummary.Blocks.Any(block => block.IsParagraph && block.Text == withoutSummary.Text));
    }

    [TestMethod]
    public async Task ChatViewModel_ReplaysLiveEventsBufferedDuringOlderPageLoad()
    {
        bool olderPageRequested = false;
        using var releaseOlder = new ManualResetEventSlim();
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (request, _) =>
            {
                if (request.Cursor is null)
                {
                    return Task.FromResult(new ThreadItemsPage { Items = [HistoryItem("newest")], NextCursor = "older" });
                }

                olderPageRequested = true;
                return Task.Run(() =>
                {
                    releaseOlder.Wait();
                    return new ThreadItemsPage { Items = [HistoryItem("older")] };
                });
            },
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = "thread-live-buffer" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.CanLoadOlderHistory);

        Task loadOlder = RunCommandAsync(vm.LoadOlderHistoryCommand);
        await WaitForAsync(() => olderPageRequested);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            ThreadId = thread.Id,
            TurnId = "turn-live",
            ItemId = "live-item",
            Kind = ConversationEventKind.AgentMessageDelta,
            IsAgentMessage = true,
            Text = "live update",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            ThreadId = thread.Id,
            TurnId = "turn-live",
            ItemId = "live-item",
            Kind = ConversationEventKind.ItemCompleted,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "live update",
        });
        releaseOlder.Set();
        await loadOlder;

        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == "live-item"));
        Assert.IsTrue(vm.Items.Any(item => item.ItemId == "live-item" && item.Text.Contains("live update", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessErrorEventIsShownInTranscript()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedThread = new ThreadSummary { Id = "thread-error-context" };

        MethodInfo method = typeof(ChatViewModel).GetMethod("OnConversationEventAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [Notification(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            Text = "The connection was interrupted.",
        })])!;

        Assert.IsTrue(vm.Items.Any(item => item.Kind == ConversationEventKind.Error
            && item.Text.Contains("connection was interrupted", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task ChatViewModel_ConnectionLossKeepsUnknownOutcomeNoticeAfterTranscriptReset()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var inFlight = new ChatItemViewModel("You", "request pending", ConversationEventKind.ItemStarted);
        vm.Items.Add(inFlight);
        FieldInfo mutationsField = typeof(ChatViewModel).GetField("inFlightMutations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var mutations = (Dictionary<Guid, ChatItemViewModel>)mutationsField.GetValue(vm)!;
        mutations.Add(Guid.NewGuid(), inFlight);

        MethodInfo method = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [bridge, WorkerRecoveryFailureKind.PeerUnresponsive])!;

        Assert.IsTrue(vm.Items.Any(item => item.Kind == ConversationEventKind.Error
            && item.Text.Contains("unknown delivery outcome", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task ChatViewModel_ConnectionLossKeepsPreviouslyUnknownOutcomeNotice()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var unresolved = new ChatItemViewModel("You", "earlier message", ConversationEventKind.ItemStarted);
        unresolved.MarkDeliveryUnknown();
        vm.Items.Add(unresolved);

        MethodInfo method = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [bridge, WorkerRecoveryFailureKind.PeerUnresponsive])!;

        Assert.IsTrue(vm.Items.Any(item => item.Kind == ConversationEventKind.Error
            && item.Text.Contains("1 unresolved operation", StringComparison.OrdinalIgnoreCase)
            && item.Text.Contains("unknown delivery outcome", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170DisconnectDropsBufferedAgentBodyAndRestoresFromHistory()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
        {
            Items =
            [
                new ThreadHistoryItem
                {
                    Id = "agent-pending",
                    TurnId = "turn-1",
                    Type = "agentMessage",
                    Text = "authoritative history answer",
                    AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                },
            ],
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "thread-reconnect",
            TurnId = "turn-1",
            ItemId = "agent-pending",
            IsAgentMessage = true,
            Text = "interrupted private body",
        });
        Assert.AreEqual(1, GetPrivateDictionaryCount(vm, "agentRawText"), "The private assistant delta should remain buffered until it is approved.");
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("interrupted private body", StringComparison.Ordinal)));

        MethodInfo lostMethod = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)lostMethod.Invoke(vm, [bridge, WorkerRecoveryFailureKind.PeerUnresponsive])!;
        Assert.AreEqual(0, GetPrivateDictionaryCount(vm, "agentRawText"), "Disconnect must discard the buffered private assistant text.");

        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("interrupted private body", StringComparison.Ordinal)));

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = "thread-reconnect" };
        if (!vm.Threads.Any(item => item.Id == thread.Id))
        {
            vm.Threads.Add(thread);
        }
        vm.SelectedThread = vm.Threads.Single(item => item.Id == thread.Id);
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == "agent-pending"));

        ChatItemViewModel restored = vm.Items.Single(item => item.ItemId == "agent-pending");
        Assert.IsTrue(restored.Text.Contains("authoritative history answer", StringComparison.Ordinal));
        Assert.IsFalse(restored.Text.Contains("interrupted private body", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_StreamingAgentCitationsRemainInertUntilCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        const string threadId = "thread-citation-live";

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = threadId,
            TurnId = "turn-citation-live",
            ItemId = "item-citation-live",
            IsAgentMessage = true,
            FileEnvironment = new MessageFileEnvironment
            {
                Cwd = "/srv/work/project",
                WorkspaceRoots = ["/srv/work"],
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = "turn-citation-live",
            ItemId = "item-citation-live",
            IsAgentMessage = true,
            Text = "See File.cs:12 for details.",
        });

        ChatItemViewModel streamingItem = vm.Items.Single(item => item.ItemId == "item-citation-live");
        Assert.AreEqual(0, streamingItem.Blocks.SelectMany(static block => block.Actions).Count());
    }

    private static ThreadHistoryItem HistoryItem(string id)
        => new() { Id = id, TurnId = $"turn-{id}", Type = "assistant_message", Text = id };

    private static string[] HistoryItemIds(ChatViewModel vm)
        => vm.Items.Where(static item => item.HistoryKey is not null).Select(static item => item.ItemId!).ToArray();

    [TestMethod]
    public async Task ChatViewModel_AttachmentMetadataCapIsVisible()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadAttachmentsHandler = (request, _) =>
        {
            int start = request.Cursor is null
                ? 0
                : int.TryParse(request.Cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int cursorValue)
                    ? cursorValue
                    : throw new InvalidOperationException("The fake attachment cursor must be an integer.");
            int end = Math.Min(start + request.Limit, 120);
            ThreadAttachmentMetadata[] attachments = Enumerable.Range(start, end - start)
                .Select(index => new ThreadAttachmentMetadata
                {
                    Id = $"attachment-{index}",
                    AttachmentType = "image",
                    IdentityKey = $"sha256:identity-{index}",
                })
                .ToArray();
            string? nextCursor = end < 120 ? end.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new ThreadAttachmentsPage { Attachments = attachments, NextCursor = nextCursor });
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-attachments" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;

        await WaitForAsync(() => vm.ThreadAttachments.Count == 100 && !string.IsNullOrWhiteSpace(vm.ThreadAttachmentsStatusText));

        Assert.IsTrue(vm.HasHistoryNotice);
        StringAssert.Contains(vm.ThreadAttachmentsStatusText, "first 100");
        Assert.AreEqual(100, vm.ThreadAttachments.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_AttachmentMembershipIsKeyedByTypeAndIdentity()
    {
        var bridge = new FakeWorkerBridge();
        bridge.ListThreadAttachmentsHandler = (_, _) => Task.FromResult(new ThreadAttachmentsPage
        {
            Attachments =
            [
                new ThreadAttachmentMetadata { Id = "attachment-old", AttachmentType = "image", IdentityKey = "sha256:same", CreatedAt = 1 },
                new ThreadAttachmentMetadata { Id = "attachment-other", AttachmentType = "image", IdentityKey = "sha256:other", CreatedAt = 1 },
                new ThreadAttachmentMetadata { Id = "attachment-new", AttachmentType = "image", IdentityKey = "sha256:same", CreatedAt = 2 },
            ],
        });

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-attachment-identity" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;

        await WaitForAsync(() => vm.ThreadAttachments.Count == 2);

        Assert.AreEqual(
            "attachment-new,attachment-other",
            string.Join(',', vm.ThreadAttachments.Select(static attachment => attachment.Id).Order(StringComparer.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_AttachmentRefreshesAreCoalescedAndNeverOverlap()
    {
        var bridge = new FakeWorkerBridge();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockScans = false;
        int blockedScans = 0;
        int inFlight = 0;
        int maxInFlight = 0;
        bridge.ListThreadAttachmentsHandler = async (_, _) =>
        {
            int current = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, current);
            try
            {
                if (Volatile.Read(ref blockScans))
                {
                    Interlocked.Increment(ref blockedScans);
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it below.
                    await release.Task;
#pragma warning restore VSTHRD003
                }

                return new ThreadAttachmentsPage
                {
                    Attachments = [new ThreadAttachmentMetadata { Id = "attachment-1", AttachmentType = "image", IdentityKey = "sha256:one", CreatedAt = 1 }],
                };
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-attachment-refresh" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.ThreadAttachments.Count == 1);

        Volatile.Write(ref blockScans, true);
        MethodInfo refresh = typeof(ChatViewModel).GetMethod("RefreshAttachmentsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task first = (Task)refresh.Invoke(vm, null)!;
        await WaitForAsync(() => Volatile.Read(ref blockedScans) == 1);
        await (Task)refresh.Invoke(vm, null)!;
        await (Task)refresh.Invoke(vm, null)!;
        Assert.IsFalse(first.IsCompleted);

        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(2, Volatile.Read(ref blockedScans));
        Assert.AreEqual(1, Volatile.Read(ref maxInFlight));
        Assert.AreEqual(1, vm.ThreadAttachments.Count);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int observed = Volatile.Read(ref target);
        while (value > observed)
        {
            int previous = Interlocked.CompareExchange(ref target, value, observed);
            if (previous == observed)
            {
                return;
            }

            observed = previous;
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ConnectionRejectionWithoutStageProofRemainsOutcomeUnknown()
    {
        var bridge = new FakeWorkerBridge
        {
            StartThreadException = new StreamJsonRpc.RemoteInvocationException(
                "The Worker rejected the connection operation.",
                WorkerErrorCodes.ConnectionOperationRejected,
                errorData: "StaleGeneration"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual(1, bridge.StartThreadCallCount);
        Assert.IsTrue(vm.Items.Any(static item => item.IsDeliveryUnknown));
        StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");
    }

    private static WorkerStatus OwnerStatus(string fingerprint, long ownerGeneration, long connectionGeneration)
        => new()
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot
            {
                Kind = ConnectionTargetKind.Local,
                Generation = connectionGeneration,
                StatePartitionFingerprint = fingerprint,
                OwnerGeneration = ownerGeneration,
            },
        };

    private static WorkerNotification<T> Notification<T>(T value, WorkerStatus? status = null)
        => new()
        {
            Value = value,
            StatePartitionFingerprint = status?.Target?.StatePartitionFingerprint,
            OwnerGeneration = status?.Target?.OwnerGeneration ?? 0,
            ConnectionGeneration = status?.Target?.Generation ?? 0,
        };

    private static WorkerStatus ReadyOwnerStatus(long ownerGeneration, string statePartitionFingerprint)
        => new()
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot
            {
                Kind = ConnectionTargetKind.Local,
                Generation = 1,
                OwnerGeneration = ownerGeneration,
                StatePartitionFingerprint = statePartitionFingerprint,
            },
        };

    private static object CaptureOwnerSnapshot(ChatViewModel viewModel)
        => typeof(ChatViewModel).GetMethod("CaptureOwnerSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(viewModel, null)!;

    private static void ApplyThreadReadState(ChatViewModel viewModel, string threadId, ThreadReadStateSnapshot state)
        => typeof(ChatViewModel).GetMethod("ApplyThreadReadState", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(viewModel, [threadId, state]);

    private static Task InvokeThreadListMethodAsync(ChatViewModel viewModel, string methodName)
        => (Task)typeof(ChatViewModel).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(viewModel, null)!;

    private static T? GetPrivateField<T>(ChatViewModel viewModel, string fieldName)
        => (T?)typeof(ChatViewModel).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(viewModel);

    private static async Task WaitForHistoryLoadAsync(ChatViewModel viewModel)
    {
        for (int attempt = 0; attempt < 100 && viewModel.HistoryStatusText == "Loading read-only history…"; attempt++)
        {
            await Task.Delay(10);
        }
    }

    [TestMethod]
    public async Task ApprovalViewModel_ResolvesOnlyOnce()
    {
        int calls = 0;
        var viewModel = new ApprovalViewModel(
            new ApprovalRequest
            {
                RequestId = "request-1",
                Risk = ApprovalRiskCategory.Destructive,
                DisplayText = "git reset --hard",
                AvailableDecisions = AcceptDeclineCancel,
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.CompletedTask;
            }, new SafeMarkdownService());

        viewModel.AcceptCommand.Execute(null);
        viewModel.DeclineCommand.Execute(null);
        await Task.Delay(100);

        Assert.AreEqual(1, calls);
        Assert.IsTrue(viewModel.IsResolved);
    }

    [TestMethod]
    public async Task UserInputViewModel_SingleSelect_SubmitsSelectedRawLabel()
    {
        string? capturedRequestId = null;
        IReadOnlyDictionary<string, UserInputAnswer>? capturedAnswers = null;
        UserInputAction? capturedAction = null;
        var request = new UserInputRequest
        {
            RequestId = "ui-1",
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "q1",
                    Header = "Direction",
                    Question = "Which style?",
                    Options =
                    [
                        new UserInputOption { OptionId = "sharp-id", Label = "Sharp", Description = "d1" },
                        new UserInputOption { OptionId = "creative-id", Label = "Creative", Description = "d2" },
                    ],
                },
            ],
        };
        var vm = new UserInputViewModel(
            request,
            (id, answers, action) =>
            {
                capturedRequestId = id;
                capturedAnswers = answers;
                capturedAction = action;
                return Task.CompletedTask;
            },
            new SafeMarkdownService());

        UserInputOptionViewModel first = vm.Questions[0].Options[0];
        UserInputOptionViewModel second = vm.Questions[0].Options[1];
        first.IsSelected = true;
        second.IsSelected = true; // selecting the second clears the first (single-select)

        Assert.IsFalse(first.IsSelected);
        Assert.IsTrue(second.IsSelected);

        vm.SubmitCommand.Execute(null);
        await Task.Delay(50);

        Assert.AreEqual("ui-1", capturedRequestId);
        Assert.IsNotNull(capturedAnswers);
        CollectionAssert.AreEqual(ExpectedCreativeOptionIds, capturedAnswers!["q1"].OptionIds.ToArray());
        Assert.AreEqual(UserInputAnswerKind.SelectedOptions, capturedAnswers["q1"].Kind);
        Assert.AreEqual(UserInputAction.Submit, capturedAction);
        Assert.IsTrue(vm.IsResolved);
    }

    [TestMethod]
    public async Task ChatViewModel_UserInputRequests_ShowIndependentCards()
    {
        using var vm = new ChatViewModel();
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo resolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("ui-1"))])!;
        Assert.IsTrue(vm.HasActiveUserInput);
        Assert.AreEqual("ui-1", vm.ActiveUserInput!.RequestId);
        Assert.AreEqual("1 question pending", vm.UserInputQueueText);

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("ui-2"))])!;
        Assert.AreEqual(2, vm.PendingInteractions.Count(card => card.UserInput is not null));
        CollectionAssert.AreEquivalent(IndependentQuestionIds, vm.PendingInteractions
            .Where(card => card.UserInput is not null).Select(card => card.UserInput!.RequestId).ToArray());

        await (Task)resolved.Invoke(vm, [Notification("ui-1")])!;
        Assert.AreEqual("ui-2", vm.ActiveUserInput!.RequestId);
        Assert.AreEqual(1, vm.PendingInteractions.Count(card => card.UserInput is not null));
        Assert.AreEqual("1 question pending", vm.UserInputQueueText);

        // Resolving the last clears the card; a duplicate resolve is a no-op.
        await (Task)resolved.Invoke(vm, [Notification("ui-2")])!;
        Assert.IsFalse(vm.HasActiveUserInput);
        await (Task)resolved.Invoke(vm, [Notification("ui-2")])!;
        Assert.IsFalse(vm.HasActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_QuestionCardsAreScopedByThreadAndKeepTheirAnswers()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var threadA = new ThreadSummary { Id = "thread-question-a" };
        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-a", threadA.Id), vm.Status)])!;
        UserInputViewModel questionA = vm.ActiveUserInput!;
        questionA.Questions[0].Options[0].IsSelected = true;

        vm.SelectedThread = new ThreadSummary { Id = "thread-question-b" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsNull(vm.ActiveUserInput);
        Assert.AreEqual(0, vm.PendingInteractions.Count(card => card.UserInput is not null));

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-b", "thread-question-b"), vm.Status)])!;
        UserInputViewModel questionB = vm.ActiveUserInput!;
        questionB.Questions[0].Options[0].IsSelected = true;
        Assert.AreEqual("question-b", questionB.RequestId);

        await RunCommandAsync(questionA.SubmitCommand);
        Assert.AreEqual(0, bridge.ResolveUserInputRequests.Count,
            "A hidden card cannot send its answer while another conversation is selected.");
        Assert.IsFalse(questionA.IsResolved);

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(questionA, vm.ActiveUserInput);
        Assert.IsTrue(questionA.Questions[0].Options[0].IsSelected,
            "Switching conversations preserves the user's in-progress answer.");
        await RunCommandAsync(questionA.SubmitCommand);

        Assert.AreEqual(1, bridge.ResolveUserInputRequests.Count);
        Assert.AreEqual("question-a", bridge.ResolveUserInputRequests[0].RequestId);
        Assert.IsTrue(questionA.IsResolved);
        Assert.IsFalse(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, questionB)));

        vm.SelectedThread = new ThreadSummary { Id = "thread-question-b" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(questionB, vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_ReadOnlyConversationHidesPendingCardsUntilJoinSucceeds()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "read-only-question-owner"));
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var threadA = new ThreadSummary { Id = "read-only-question-a" };
        var threadB = new ThreadSummary { Id = "read-only-question-b" };

        vm.SelectedThread = threadA;
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined);

        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("read-only-question-a-request", threadA.Id), vm.Status)])!;
        UserInputViewModel questionA = vm.ActiveUserInput!;
        questionA.Questions[0].Options[0].IsSelected = true;

        vm.SelectedThread = threadB;
        Assert.IsTrue(vm.IsHistoryOnly);
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "Selecting a read-only history row hides every pending card until the explicit join completes.");
        await RunCommandAsync(questionA.SubmitCommand);
        Assert.AreEqual(0, bridge.ResolveUserInputRequests.Count,
            "A stale command from the previously joined conversation cannot resolve its request.");

        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("read-only-question-b-request", threadB.Id), vm.Status)])!;
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "A new server request received while history is read-only stays hidden.");

        bridge.ResumeThreadHandler = (_, _) => Task.FromException<ThreadSummary>(new InvalidOperationException("resume denied"));
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsFalse(vm.IsThreadJoined, "A rejected resume keeps the selected conversation read-only.");
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "A failed join cannot reveal pending requests or re-enable their commands.");

        bridge.ResumeThreadHandler = null;
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined);
        UserInputViewModel questionB = vm.ActiveUserInput
            ?? throw new AssertFailedException("A request received while read-only should become available after joining its conversation.");
        Assert.AreEqual("read-only-question-b-request", questionB.RequestId);
        questionB.Questions[0].Options[0].IsSelected = true;

        vm.SelectedThread = threadA;
        Assert.IsTrue(vm.IsHistoryOnly);
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "Switching between joined conversations returns the newly selected thread to read-only until it is joined again.");
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.AreSame(questionA, vm.ActiveUserInput);
        Assert.IsTrue(questionA.Questions[0].Options[0].IsSelected,
            "The answer selected before switching conversations remains intact through a later join.");
        Assert.AreEqual(0, bridge.ResolveUserInputRequests.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_WaitingForApprovalAllowsJoiningOnlyTheActiveConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus waiting = OwnerStatus("waiting-question-owner", 1, 1);
        waiting.State = WorkerConnectionState.WaitingForApproval;
        waiting.ThreadId = "waiting-question-active";
        waiting.TurnId = "waiting-question-turn";
        await bridge.PublishStateAsync(waiting);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var activeThread = new ThreadSummary { Id = waiting.ThreadId };
        var otherThread = new ThreadSummary { Id = "waiting-question-other" };

        vm.SelectedThread = activeThread;
        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("waiting-question-request", activeThread.Id), vm.Status)])!;
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "A selected conversation remains read-only while its waiting turn has not been rejoined.");
        Assert.IsTrue(vm.JoinThreadCommand.CanExecute,
            "The selected conversation that owns the pending turn can be explicitly rejoined.");

        vm.SelectedThread = otherThread;
        Assert.IsFalse(vm.JoinThreadCommand.CanExecute,
            "Joining another conversation must not interrupt the active turn while it waits for approval.");
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsNull(bridge.LastResumeRequest,
            "A blocked join must not issue a resume request for a different conversation.");

        vm.SelectedThread = activeThread;
        Assert.IsTrue(vm.JoinThreadCommand.CanExecute);
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.AreEqual(activeThread.Id, bridge.LastResumedThreadId);
        Assert.AreEqual("waiting-question-request", vm.ActiveUserInput?.RequestId,
            "The pending same-thread request is restored after the waiting conversation rejoins.");
    }

    [TestMethod]
    public async Task ChatViewModel_LateJoinCompletionCannotJoinAfterSelectionGenerationChanges()
    {
        var resumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeResponse = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        int resumeCount = 0;
        var bridge = new FakeWorkerBridge
        {
#pragma warning disable VSTHRD003 // The test controls the resume response to exercise a selection race.
            ResumeThreadHandler = (request, _) =>
            {
                if (Interlocked.Increment(ref resumeCount) == 1)
                {
                    resumeStarted.SetResult();
                    return resumeResponse.Task;
                }

                return Task.FromResult(new ThreadSummary { Id = request.ThreadId });
            },
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "late-join-question-owner"));
        var threadA = new ThreadSummary { Id = "late-join-question-a" };
        var threadB = new ThreadSummary { Id = "late-join-question-b" };
        vm.SelectedThread = threadA;

        Task firstJoin = RunCommandAsync(vm.JoinThreadCommand);
        await resumeStarted.Task;
        vm.SelectedThread = threadB;
        vm.SelectedThread = threadA;
        resumeResponse.SetResult(new ThreadSummary { Id = threadA.Id });
        await firstJoin;

        Assert.IsFalse(vm.IsThreadJoined,
            "A resume started for an earlier selection cannot join a conversation after A→B→A changes its selection generation.");
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(vm.IsThreadJoined,
            "A fresh explicit join after the stale completion can still join the currently selected conversation.");
        Assert.AreEqual(2, resumeCount);
    }

    [TestMethod]
    public async Task ChatViewModel_ServerQuestionCardExpiresWhenItsConnectionIsReplaced()
    {
        const string fingerprint = "question-connection-owner";
        const long ownerGeneration = 1;
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus firstOwner = OwnerStatus(fingerprint, ownerGeneration, 1);
        firstOwner.ThreadId = "question-connection-thread";
        await bridge.PublishStateAsync(firstOwner);
        var thread = new ThreadSummary { Id = firstOwner.ThreadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("request-old-connection", thread.Id), firstOwner)])!;
        UserInputViewModel oldQuestion = vm.ActiveUserInput!;
        Assert.AreEqual(1L, oldQuestion.ConnectionGeneration);

        WorkerStatus replacementOwner = OwnerStatus(fingerprint, ownerGeneration, 2);
        replacementOwner.ThreadId = thread.Id;
        await bridge.PublishStateAsync(replacementOwner);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        Assert.IsNull(vm.ActiveUserInput, "A server request from a disconnected app-server cannot be submitted on the replacement connection.");
        Assert.IsTrue(oldQuestion.IsResolved);
        await RunCommandAsync(oldQuestion.SubmitCommand);
        Assert.AreEqual(0, bridge.ResolveUserInputRequests.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_QuestionCardsFollowStatusThreadWithoutSelectedThreadRow()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus owner = OwnerStatus("question-status-thread-owner", 1, 1);
        owner.State = WorkerConnectionState.WaitingForApproval;
        owner.ThreadId = "question-status-thread";
        owner.TurnId = "question-status-turn";
        await bridge.PublishStateAsync(owner);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("status-thread-question"), owner)])!;

        UserInputViewModel question = vm.ActiveUserInput
            ?? throw new AssertFailedException("The active status thread should own the server question while its history row is loading.");
        Assert.AreEqual("question-status-thread", question.ThreadId);
        Assert.IsNull(vm.SelectedThread);

        var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal)
        {
            ["q1"] = new() { Kind = UserInputAnswerKind.FreeText, Text = "Ready" },
        };
        await (Task)typeof(ChatViewModel).GetMethod(
            "ResolveUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [question.RequestId, answers, UserInputAction.Submit, CaptureOwnerSnapshot(vm), question.ThreadId, question])!;

        Assert.AreEqual(1, bridge.ResolveUserInputRequests.Count);
        Assert.IsTrue(vm.Items.Any(item => item.Role == "Decision" && item.Text == "Response submitted"));
        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_DuplicateQuestionNotificationDoesNotReplaceAnInFlightAnswer()
    {
        var resolveCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
#pragma warning disable VSTHRD003 // The test controls the in-flight server response to exercise duplicate delivery.
            ResolveUserInputHandler = (_, _) => resolveCompletion.Task,
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var thread = new ThreadSummary { Id = "question-duplicate-thread" };
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        UserInputRequest request = MakeUserInputRequest("question-duplicate", thread.Id);
        await (Task)requested.Invoke(vm, [Notification(request, vm.Status)])!;
        UserInputViewModel question = vm.ActiveUserInput!;
        question.Questions[0].Options[0].IsSelected = true;

        Task submission = RunCommandAsync(question.SubmitCommand);
        await WaitForAsync(() => bridge.ResolveUserInputRequests.Count == 1);
        await (Task)requested.Invoke(vm, [Notification(request, vm.Status)])!;

        Assert.AreEqual(1, vm.PendingInteractions.Count(card => card.UserInput is not null));
        Assert.IsTrue(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, question)));
        resolveCompletion.SetResult();
        await submission;
        Assert.AreEqual(1, bridge.ResolveUserInputRequests.Count);
        Assert.AreEqual(0, vm.PendingInteractions.Count(card => card.UserInput is not null));
    }

    [TestMethod]
    public async Task ChatViewModel_ReplayedQuestionRequestRetainsConversationOrder()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var sourceThread = new ThreadSummary { Id = "question-order-thread" };
        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-first", sourceThread.Id), vm.Status)])!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-second", sourceThread.Id), vm.Status)])!;

        vm.SelectedThread = new ThreadSummary { Id = "question-order-other-thread" };
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-other", "question-order-other-thread"), vm.Status)])!;
        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("question-first", sourceThread.Id), vm.Status)])!;

        CollectionAssert.AreEqual(
            ReplayedQuestionOrder,
            vm.PendingInteractions.Where(card => card.UserInput is not null).Select(card => card.RequestId).ToArray());
    }

    [TestMethod]
    public async Task ChatViewModel_ApprovalRequests_ShowIndependentCards()
    {
        using var vm = new ChatViewModel();
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo resolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)requested.Invoke(vm, [Notification(MakeApprovalRequest("req-1"))])!;
        Assert.IsTrue(vm.HasActiveApproval);
        Assert.AreEqual("req-1", vm.ActiveApproval!.RequestId);
        Assert.AreEqual("1 approval pending", vm.ApprovalQueueText);

        await (Task)requested.Invoke(vm, [Notification(MakeApprovalRequest("req-2"))])!;

        await (Task)requested.Invoke(vm, [Notification(MakeApprovalRequest("req-3"))])!;
        Assert.AreEqual(3, vm.PendingInteractions.Count(card => card.Approval is not null));
        CollectionAssert.AreEquivalent(IndependentApprovalIds, vm.PendingInteractions
            .Where(card => card.Approval is not null).Select(card => card.Approval!.RequestId).ToArray());

        await (Task)resolved.Invoke(vm, [Notification("req-1")])!;
        Assert.AreEqual("req-2", vm.ActiveApproval!.RequestId);
        Assert.AreEqual(2, vm.PendingInteractions.Count(card => card.Approval is not null));

        await (Task)resolved.Invoke(vm, [Notification("req-3")])!;
        Assert.AreEqual("req-2", vm.ActiveApproval!.RequestId);
        Assert.AreEqual("1 approval pending", vm.ApprovalQueueText);

        // Resolving the last clears the card; a duplicate resolve is a no-op.
        await (Task)resolved.Invoke(vm, [Notification("req-2")])!;
        Assert.IsFalse(vm.HasActiveApproval);
        await (Task)resolved.Invoke(vm, [Notification("req-2")])!;
        Assert.IsFalse(vm.HasActiveApproval);
    }

    [TestMethod]
    public async Task ChatViewModel_ConcurrentApprovalNotificationsDoNotSuppressAResponse()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "approval-enumeration-race-owner"));
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeApprovalRequest("approval-race-target"), vm.Status)])!;
        ApprovalViewModel approval = vm.ActiveApproval
            ?? throw new AssertFailedException("The initial approval request should create a card.");

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] incomingRequests = Enumerable.Range(0, 512)
            .Select(index => Task.Run(async () =>
            {
#pragma warning disable VSTHRD003 // This task is released by the test's concurrency barrier.
                await start.Task;
#pragma warning restore VSTHRD003
                await (Task)requested.Invoke(vm, [Notification(
                    MakeApprovalRequest($"approval-race-{index}"), vm.Status)])!;
            }))
            .ToArray();
        Task resolution = Task.Run(async () =>
        {
#pragma warning disable VSTHRD003 // This task is released by the test's concurrency barrier.
            await start.Task;
#pragma warning restore VSTHRD003
            await RunCommandAsync(approval.AcceptCommand);
        });
        start.SetResult();
        await Task.WhenAll(incomingRequests.Append(resolution));

        Assert.AreEqual(1, bridge.ResolveApprovalRequests.Count(request => request.RequestId == "approval-race-target"),
            "Concurrent card additions cannot invalidate the response's current-card snapshot.");
        Assert.IsTrue(approval.IsResolved);
    }

    [TestMethod]
    public async Task ChatViewModel_AllQuestionCardKindsAreScopedToTheirConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo permissionRequested = typeof(ChatViewModel).GetMethod(
            "OnPermissionRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationRequested = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo unsupportedReceived = typeof(ChatViewModel).GetMethod(
            "OnUnsupportedInteractionReceivedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var threadA = new ThreadSummary { Id = "interaction-thread-a" };
        var threadB = new ThreadSummary { Id = "interaction-thread-b" };

        async Task<InteractionCardViewModel[]> AddCardsAsync(ThreadSummary thread)
        {
            vm.SelectedThread = thread;
            MarkSelectedThreadJoinedForFixture(vm);
            ApprovalRequest approval = MakeApprovalRequest("shared-request-id");
            approval.ThreadId = thread.Id;
            await (Task)approvalRequested.Invoke(vm, [Notification(approval, vm.Status)])!;
            await (Task)userInputRequested.Invoke(vm, [Notification(MakeUserInputRequest("shared-request-id", thread.Id), vm.Status)])!;
            await (Task)permissionRequested.Invoke(vm, [Notification(new PermissionRequest
            {
                RequestId = "shared-request-id",
                ThreadId = thread.Id,
                RequestedPermissions = [new PermissionGrantOption { PermissionId = "read", Label = "Read" }],
            }, vm.Status)])!;
            await (Task)elicitationRequested.Invoke(vm, [Notification(new McpElicitationRequest
            {
                RequestId = "shared-request-id",
                ThreadId = thread.Id,
                ServerName = "forms",
                Kind = McpElicitationKind.Form,
                Message = "Provide values",
                Fields = [new McpElicitationField { Name = "value", Title = "Value", Type = McpElicitationFieldType.Text }],
            }, vm.Status)])!;
            await (Task)unsupportedReceived.Invoke(vm, [Notification(new UnsupportedInteractionNotice
            {
                ThreadId = thread.Id,
                Kind = UnsupportedInteractionKind.SecretInput,
                Message = "Secret input is unavailable.",
            }, vm.Status)])!;

            Assert.AreEqual(5, vm.PendingInteractions.Count);
            return vm.PendingInteractions.ToArray();
        }

        InteractionCardViewModel[] cardsA = await AddCardsAsync(threadA);
        Assert.AreEqual(1, cardsA.Count(card => card.Approval is not null));
        Assert.AreEqual(1, cardsA.Count(card => card.UserInput is not null));
        Assert.AreEqual(1, cardsA.Count(card => card.Permission is not null));
        Assert.AreEqual(1, cardsA.Count(card => card.Elicitation is not null));
        Assert.AreEqual(1, cardsA.Count(card => card.CanDismiss));

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "Changing conversations hides every pending interaction kind from the previous conversation.");
        Assert.IsTrue(cardsA.All(card => card.Approval?.IsResolved != true && card.UserInput?.IsResolved != true),
            "Cards hidden by conversation selection remain pending in their original conversation.");

        InteractionCardViewModel[] cardsB = await AddCardsAsync(threadB);
        Assert.IsFalse(cardsA.Intersect(cardsB).Any(),
            "Equal request ids from different conversations never replace one another.");
        Assert.AreEqual(5, vm.PendingInteractions.Count);

        MethodInfo permissionResolved = typeof(ChatViewModel).GetMethod(
            "OnPermissionResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationResolved = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        PermissionSelectionViewModel permissionA = cardsA.Single(card => card.Permission is not null).Permission!;
        PermissionSelectionViewModel permissionB = cardsB.Single(card => card.Permission is not null).Permission!;
        McpElicitationViewModel elicitationA = cardsA.Single(card => card.Elicitation is not null).Elicitation!;
        McpElicitationViewModel elicitationB = cardsB.Single(card => card.Elicitation is not null).Elicitation!;
        ApprovalViewModel approvalA = cardsA.Single(card => card.Approval is not null).Approval!;
        await RunCommandAsync(approvalA.AcceptCommand);
        await RunCommandAsync(permissionA.SubmitCommand);
        await RunCommandAsync(elicitationA.DeclineCommand);
        Assert.IsFalse(approvalA.IsResolved,
            "An approval card hidden by conversation selection restores its pending state without sending a response.");
        Assert.IsFalse(permissionA.IsResolved,
            "A permission card hidden by conversation selection restores its pending state without sending a response.");
        Assert.IsFalse(elicitationA.IsResolved,
            "An MCP card hidden by conversation selection restores its pending state without sending a response.");
        Assert.AreEqual(0, bridge.ResolvePermissionSelectionRequests.Count);
        Assert.AreEqual(0, bridge.ResolveMcpElicitationRequests.Count);
        Assert.AreEqual(0, bridge.ResolveApprovalRequests.Count);

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        await RunCommandAsync(permissionA.SubmitCommand);
        await RunCommandAsync(elicitationA.DeclineCommand);
        Assert.AreEqual(1, bridge.ResolvePermissionSelectionRequests.Count);
        Assert.AreEqual(1, bridge.ResolveMcpElicitationRequests.Count);
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);

        var permissionResolution = Notification("shared-request-id", vm.Status);
        permissionResolution.ThreadId = threadA.Id;
        await (Task)permissionResolved.Invoke(vm, [permissionResolution])!;
        var elicitationResolution = Notification("shared-request-id", vm.Status);
        elicitationResolution.ThreadId = threadA.Id;
        await (Task)elicitationResolved.Invoke(vm, [elicitationResolution])!;
        Assert.IsTrue(permissionA.IsResolved);
        Assert.IsTrue(elicitationA.IsResolved);
        Assert.IsFalse(permissionB.IsResolved,
            "A permission resolution for one conversation cannot remove a same-id card from another.");
        Assert.IsFalse(elicitationB.IsResolved,
            "An MCP resolution for one conversation cannot remove a same-id card from another.");

        await (Task)permissionResolved.Invoke(vm, [Notification("shared-request-id", vm.Status)])!;
        await (Task)elicitationResolved.Invoke(vm, [Notification("shared-request-id", vm.Status)])!;
        Assert.IsFalse(permissionB.IsResolved,
            "A threadless delayed permission echo cannot remove the only remaining same-id card after another thread answered locally.");
        Assert.IsFalse(elicitationB.IsResolved,
            "A threadless delayed MCP echo cannot remove the only remaining same-id card after another thread answered locally.");

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsTrue(cardsA.Where(card => card.Permission is null && card.Elicitation is null)
            .SequenceEqual(vm.PendingInteractions));
        Assert.IsTrue(cardsB.All(card => !vm.PendingInteractions.Contains(card)));
        Assert.IsTrue(cardsA.All(card => card.Approval?.IsResolved != true && card.UserInput?.IsResolved != true));
        Assert.IsFalse(vm.PendingInteractions.Any(card => card.Permission is not null || card.Elicitation is not null));
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessUnsupportedInteractionUsesActiveConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var threadA = new ThreadSummary { Id = "unsupported-active-thread" };
        var threadB = new ThreadSummary { Id = "unsupported-selected-thread" };
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "unsupported-owner"));
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadA.Id,
            TurnId = "unsupported-active-turn",
            Target = vm.Status.Target?.Clone(),
        });

        MethodInfo unsupportedReceived = typeof(ChatViewModel).GetMethod(
            "OnUnsupportedInteractionReceivedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)unsupportedReceived.Invoke(vm, [Notification(new UnsupportedInteractionNotice
        {
            Kind = UnsupportedInteractionKind.SecretInput,
            Message = "Secret input is unavailable.",
        }, vm.Status)])!;

        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "The active conversation's notice remains hidden while another conversation is selected.");
        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(1, vm.PendingInteractions.Count);
        Assert.AreEqual("Secret input request declined", vm.PendingInteractions.Single().Kind);
    }

    [TestMethod]
    public async Task ChatViewModel_QuestionCardsWithoutContextAreAdoptedThenScopedToConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "unassigned-interaction-owner"));
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo permissionRequested = typeof(ChatViewModel).GetMethod(
            "OnPermissionRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationRequested = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo unsupportedReceived = typeof(ChatViewModel).GetMethod(
            "OnUnsupportedInteractionReceivedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)approvalRequested.Invoke(vm, [Notification(MakeApprovalRequest("unassigned-approval"), vm.Status)])!;
        await (Task)userInputRequested.Invoke(vm, [Notification(MakeUserInputRequest("unassigned-question", null), vm.Status)])!;
        await (Task)permissionRequested.Invoke(vm, [Notification(new PermissionRequest
        {
            RequestId = "unassigned-permission",
            RequestedPermissions = [new PermissionGrantOption { PermissionId = "read", Label = "Read" }],
        }, vm.Status)])!;
        await (Task)elicitationRequested.Invoke(vm, [Notification(new McpElicitationRequest
        {
            RequestId = "unassigned-mcp",
            ServerName = "forms",
            Kind = McpElicitationKind.Form,
            Message = "Provide values",
            Fields = [new McpElicitationField { Name = "value", Title = "Value", Type = McpElicitationFieldType.Text }],
        }, vm.Status)])!;
        await (Task)unsupportedReceived.Invoke(vm, [Notification(new UnsupportedInteractionNotice
        {
            Kind = UnsupportedInteractionKind.SecretInput,
            Message = "Secret input is unavailable.",
        }, vm.Status)])!;

        Assert.AreEqual(5, vm.PendingInteractions.Count);
        InteractionCardViewModel approvalCard = vm.PendingInteractions.Single(card => card.Approval is not null);
        InteractionCardViewModel questionCard = vm.PendingInteractions.Single(card => card.UserInput is not null);
        InteractionCardViewModel permissionCard = vm.PendingInteractions.Single(card => card.Permission is not null);
        InteractionCardViewModel mcpCard = vm.PendingInteractions.Single(card => card.Elicitation is not null);
        InteractionCardViewModel noticeCard = vm.PendingInteractions.Single(card => card.CanDismiss);

        var createdThread = new ThreadSummary { Id = "conversation-adopting-threadless-interactions" };
        vm.Threads.Add(createdThread);
        vm.SelectedThread = createdThread;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(5, vm.PendingInteractions.Count,
            "Requests received before a conversation exists are adopted by the first selected conversation.");
        Assert.AreEqual(createdThread.Id, questionCard.UserInput?.ThreadId);

        var otherThread = new ThreadSummary { Id = "other-threadless-interactions" };
        vm.Threads.Add(otherThread);
        vm.SelectedThread = otherThread;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "Adopted requests are hidden after switching away from their owning conversation.");
        questionCard.UserInput!.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(approvalCard.Approval!.AcceptCommand);
        await RunCommandAsync(questionCard.UserInput.SubmitCommand);
        await RunCommandAsync(permissionCard.Permission!.SubmitCommand);
        await RunCommandAsync(mcpCard.Elicitation!.DeclineCommand);
        await RunCommandAsync(noticeCard.DismissCommand);
        Assert.AreEqual(0, bridge.ResolveApprovalRequests.Count,
            "An adopted approval cannot submit while its conversation is hidden.");
        Assert.AreEqual(0, bridge.ResolveUserInputRequests.Count,
            "An adopted question cannot submit while its conversation is hidden.");
        Assert.AreEqual(0, bridge.ResolvePermissionSelectionRequests.Count,
            "An adopted permission cannot submit while its conversation is hidden.");
        Assert.AreEqual(0, bridge.ResolveMcpElicitationRequests.Count,
            "An adopted MCP request cannot submit while its conversation is hidden.");
        vm.SelectedThread = createdThread;
        MarkSelectedThreadJoinedForFixture(vm);

        CollectionAssert.AreEquivalent(
            new[] { approvalCard, questionCard, permissionCard, mcpCard, noticeCard },
            vm.PendingInteractions.ToArray(),
            "Adopted requests remain available in their owning conversation.");

        await RunCommandAsync(approvalCard.Approval!.AcceptCommand);
        await RunCommandAsync(questionCard.UserInput.SubmitCommand);
        await RunCommandAsync(permissionCard.Permission!.SubmitCommand);
        await RunCommandAsync(mcpCard.Elicitation!.DeclineCommand);
        await RunCommandAsync(noticeCard.DismissCommand);

        Assert.AreEqual(1, bridge.ResolveApprovalRequests.Count);
        Assert.AreEqual(1, bridge.ResolveUserInputRequests.Count);
        Assert.AreEqual(1, bridge.ResolvePermissionSelectionRequests.Count);
        Assert.AreEqual(1, bridge.ResolveMcpElicitationRequests.Count);
        Assert.AreEqual(0, vm.PendingInteractions.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_NewConversationAdoptsThreadlessServerQuestions()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "first-conversation-question-owner"));
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("first-conversation-threadless-question", null), vm.Status)])!;
        UserInputViewModel question = vm.ActiveUserInput
            ?? throw new AssertFailedException("A threadless server question should be visible before the first conversation is created.");
        Assert.AreEqual(string.Empty, question.ThreadId);

        await RunCommandAsync(vm.NewThreadCommand);

        ThreadSummary createdThread = vm.SelectedThread
            ?? throw new AssertFailedException("New conversation should select its created thread.");
        Assert.AreSame(question, vm.ActiveUserInput,
            "The question received before the first conversation remains in the transcript after creation.");
        Assert.AreEqual(createdThread.Id, question.ThreadId,
            "Creation must adopt the threadless server question into the created conversation before projecting cards.");
    }

    [TestMethod]
    public async Task ChatViewModel_ApprovalResultUsesAdoptedConversationWhenResolveCompletes()
    {
        var resolveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolveResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
#pragma warning disable VSTHRD003 // The test controls the response task to exercise an adoption race.
            ResolveApprovalHandler = (_, _) =>
            {
                resolveStarted.SetResult();
                return resolveResponse.Task;
            },
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "adopted-approval-result-owner"));
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeApprovalRequest("adopted-approval-result"), vm.Status)])!;

        ApprovalViewModel approval = vm.ActiveApproval!;
        Task submission = RunCommandAsync(approval.AcceptCommand);
        await resolveStarted.Task;

        var thread = new ThreadSummary { Id = "adopted-approval-result-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        resolveResponse.SetResult();
        await submission;

        Assert.IsTrue(approval.IsResolved);
        Assert.IsTrue(vm.Items.Any(item => item.Role == "Decision" && item.Text.StartsWith("Accepted", StringComparison.Ordinal)),
            "The approval result is shown in the conversation that adopted the card while its resolve RPC was pending.");
    }

    [TestMethod]
    public async Task ChatViewModel_ReplayedRequestsCannotReplaceCardsWhileResolveIsPending()
    {
        var approvalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvalResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elicitationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elicitationResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
#pragma warning disable VSTHRD003 // The test controls response tasks to exercise duplicate notification races.
            ResolveApprovalHandler = (_, _) =>
            {
                approvalStarted.SetResult();
                return approvalResponse.Task;
            },
            ResolvePermissionSelectionHandler = (_, _) =>
            {
                permissionStarted.SetResult();
                return permissionResponse.Task;
            },
            ResolveMcpElicitationHandler = (_, _) =>
            {
                elicitationStarted.SetResult();
                return elicitationResponse.Task;
            },
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "duplicate-inflight-interaction-owner"));
        var thread = new ThreadSummary { Id = "duplicate-inflight-interaction-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo permissionRequested = typeof(ChatViewModel).GetMethod(
            "OnPermissionRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationRequested = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        ApprovalRequest approvalRequest = MakeApprovalRequest("duplicate-inflight-approval");
        approvalRequest.ThreadId = thread.Id;
        var permissionRequest = new PermissionRequest
        {
            RequestId = "duplicate-inflight-permission",
            ThreadId = thread.Id,
            RequestedPermissions = [new PermissionGrantOption { PermissionId = "read", Label = "Read" }],
        };
        var elicitationRequest = new McpElicitationRequest
        {
            RequestId = "duplicate-inflight-mcp",
            ThreadId = thread.Id,
            ServerName = "forms",
            Kind = McpElicitationKind.Form,
            Message = "Provide values",
            Fields = [new McpElicitationField { Name = "value", Title = "Value", Type = McpElicitationFieldType.Text }],
        };
        await (Task)approvalRequested.Invoke(vm, [Notification(approvalRequest, vm.Status)])!;
        await (Task)permissionRequested.Invoke(vm, [Notification(permissionRequest, vm.Status)])!;
        await (Task)elicitationRequested.Invoke(vm, [Notification(elicitationRequest, vm.Status)])!;

        InteractionCardViewModel[] originalCards = vm.PendingInteractions.ToArray();
        Task approvalSubmission = RunCommandAsync(originalCards.Single(card => card.Approval is not null).Approval!.AcceptCommand);
        Task permissionSubmission = RunCommandAsync(originalCards.Single(card => card.Permission is not null).Permission!.SubmitCommand);
        Task elicitationSubmission = RunCommandAsync(originalCards.Single(card => card.Elicitation is not null).Elicitation!.DeclineCommand);
        await Task.WhenAll(approvalStarted.Task, permissionStarted.Task, elicitationStarted.Task);

        await (Task)approvalRequested.Invoke(vm, [Notification(approvalRequest, vm.Status)])!;
        await (Task)permissionRequested.Invoke(vm, [Notification(permissionRequest, vm.Status)])!;
        await (Task)elicitationRequested.Invoke(vm, [Notification(elicitationRequest, vm.Status)])!;

        CollectionAssert.AreEquivalent(originalCards, vm.PendingInteractions.ToArray(),
            "A replayed request cannot replace an in-flight Approval, Permission, or MCP card with a second answerable card.");
        Assert.IsTrue(originalCards.Single(card => card.Approval is not null).Approval!.IsResolved);
        Assert.IsTrue(originalCards.Single(card => card.Permission is not null).Permission!.IsResolved);
        Assert.IsTrue(originalCards.Single(card => card.Elicitation is not null).Elicitation!.IsResolved);

        approvalResponse.SetResult();
        permissionResponse.SetResult();
        elicitationResponse.SetResult();
        await Task.WhenAll(approvalSubmission, permissionSubmission, elicitationSubmission);

        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "Successful completion removes the original in-flight cards after duplicate notifications are ignored.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadAwareResolutionRemovesCardsAdoptedFromUnassignedQueue()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "adopted-resolution-owner"));
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo permissionRequested = typeof(ChatViewModel).GetMethod(
            "OnPermissionRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo permissionResolved = typeof(ChatViewModel).GetMethod(
            "OnPermissionResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationRequested = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo elicitationResolved = typeof(ChatViewModel).GetMethod(
            "OnMcpElicitationResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)approvalRequested.Invoke(vm, [Notification(MakeApprovalRequest("adopted-approval"), vm.Status)])!;
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("adopted-question", null), vm.Status)])!;
        await (Task)permissionRequested.Invoke(vm, [Notification(new PermissionRequest
        {
            RequestId = "adopted-permission",
            RequestedPermissions = [new PermissionGrantOption { PermissionId = "read", Label = "Read" }],
        }, vm.Status)])!;
        await (Task)elicitationRequested.Invoke(vm, [Notification(new McpElicitationRequest
        {
            RequestId = "adopted-mcp",
            ServerName = "forms",
            Kind = McpElicitationKind.Form,
            Message = "Provide values",
            Fields = [new McpElicitationField { Name = "value", Title = "Value", Type = McpElicitationFieldType.Text }],
        }, vm.Status)])!;

        var adoptedThread = new ThreadSummary { Id = "adopted-conversation" };
        vm.Threads.Add(adoptedThread);
        vm.SelectedThread = adoptedThread;
        MarkSelectedThreadJoinedForFixture(vm);
        ApprovalViewModel approval = vm.PendingInteractions.Single(card => card.RequestId == "adopted-approval").Approval!;
        UserInputViewModel question = vm.PendingInteractions.Single(card => card.RequestId == "adopted-question").UserInput!;
        PermissionSelectionViewModel permission = vm.PendingInteractions.Single(card => card.RequestId == "adopted-permission").Permission!;
        McpElicitationViewModel elicitation = vm.PendingInteractions.Single(card => card.RequestId == "adopted-mcp").Elicitation!;

        var approvalResolution = Notification("adopted-approval", vm.Status);
        approvalResolution.ThreadId = "reported-source-thread";
        await (Task)approvalResolved.Invoke(vm, [approvalResolution])!;
        var questionResolution = Notification("adopted-question", vm.Status);
        questionResolution.ThreadId = "reported-source-thread";
        await (Task)userInputResolved.Invoke(vm, [questionResolution])!;
        var permissionResolution = Notification("adopted-permission", vm.Status);
        permissionResolution.ThreadId = "reported-source-thread";
        await (Task)permissionResolved.Invoke(vm, [permissionResolution])!;
        var elicitationResolution = Notification("adopted-mcp", vm.Status);
        elicitationResolution.ThreadId = "reported-source-thread";
        await (Task)elicitationResolved.Invoke(vm, [elicitationResolution])!;

        Assert.IsTrue(approval.IsResolved);
        Assert.IsTrue(question.IsResolved);
        Assert.IsTrue(permission.IsResolved);
        Assert.IsTrue(elicitation.IsResolved);
        Assert.AreEqual(0, vm.PendingInteractions.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_AdoptedQuestionKeepsResultWhenResolutionEchoArrivesBeforeRpcCompletion()
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
#pragma warning disable VSTHRD003 // The test controls the response task to exercise a delayed completion race.
            ResolveUserInputHandler = (_, _) =>
            {
                requestStarted.SetResult();
                return response.Task;
            },
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "adopted-question-race-owner"));
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo resolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("adopted-question-race", null), vm.Status)])!;
        UserInputViewModel question = vm.ActiveUserInput!;
        question.Questions[0].Options[0].IsSelected = true;

        Task submission = RunCommandAsync(question.SubmitCommand);
        await requestStarted.Task;
        var thread = new ThreadSummary { Id = "adopted-question-race-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        var resolution = Notification("adopted-question-race", vm.Status);
        resolution.ThreadId = "reported-source-thread";
        await (Task)resolved.Invoke(vm, [resolution])!;
        Assert.IsTrue(question.IsResolved);

        response.SetResult();
        await submission;
        Assert.IsTrue(vm.Items.Any(item => item.Role == "Decision" && item.Text == "Response submitted"),
            "The answer result is shown in the adopted conversation even when the resolved echo arrives before RPC completion.");
    }

    [TestMethod]
    public async Task ChatViewModel_KnownThreadCardRemainsVisibleWhenReadyStatusHasNoSelectedConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus ready = ReadyOwnerStatus(1, "ready-thread-card-owner");
        ready.ThreadId = "ready-status-thread";
        await bridge.PublishStateAsync(ready);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("ready-status-question", "ready-status-thread"), vm.Status)])!;

        Assert.IsNull(vm.SelectedThread);
        Assert.AreEqual("ready-status-question", vm.ActiveUserInput?.RequestId,
            "A card with a known thread id remains visible while Ready status still identifies that thread.");
        Assert.AreEqual("ready-status-thread", vm.ActiveUserInput?.ThreadId);
    }

    [TestMethod]
    public async Task ChatViewModel_AmbiguousResolvedIdsCannotRemoveAnotherConversationCard()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var threadA = new ThreadSummary { Id = "resolved-thread-a" };
        var threadB = new ThreadSummary { Id = "resolved-thread-b" };

        ApprovalRequest approvalA = MakeApprovalRequest("shared-approval");
        approvalA.ThreadId = threadA.Id;
        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)approvalRequested.Invoke(vm, [Notification(approvalA, vm.Status)])!;
        InteractionCardViewModel cardA = vm.PendingInteractions.Single(card => card.Approval is not null);

        ApprovalRequest approvalB = MakeApprovalRequest("shared-approval");
        approvalB.ThreadId = threadB.Id;
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)approvalRequested.Invoke(vm, [Notification(approvalB, vm.Status)])!;
        InteractionCardViewModel cardB = vm.PendingInteractions.Single(card => card.Approval is not null);

        await (Task)approvalResolved.Invoke(vm, [Notification("shared-approval", vm.Status)])!;
        Assert.IsFalse(cardA.Approval!.IsResolved);
        Assert.IsFalse(cardB.Approval!.IsResolved,
            "A request-id-only resolution cannot guess which of two conversation cards it belongs to.");

        var resolvedA = Notification("shared-approval", vm.Status);
        resolvedA.ThreadId = threadA.Id;
        await (Task)approvalResolved.Invoke(vm, [resolvedA])!;
        Assert.IsTrue(cardA.Approval.IsResolved);
        Assert.IsFalse(cardB.Approval.IsResolved,
            "A thread-scoped server resolution removes only the matching conversation card.");

        var threadC = new ThreadSummary { Id = "resolved-thread-c" };
        ApprovalRequest approvalC = MakeApprovalRequest("shared-approval");
        approvalC.ThreadId = threadC.Id;
        vm.SelectedThread = threadC;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)approvalRequested.Invoke(vm, [Notification(approvalC, vm.Status)])!;
        InteractionCardViewModel cardC = vm.PendingInteractions.Single(card => card.Approval is not null);

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await RunCommandAsync(cardB.Approval.AcceptCommand);
        Assert.IsTrue(cardB.Approval.IsResolved);
        Assert.IsFalse(cardC.Approval!.IsResolved);
        await (Task)approvalResolved.Invoke(vm, [Notification("shared-approval", vm.Status)])!;
        Assert.IsFalse(cardC.Approval.IsResolved,
            "A threadless delayed approval echo cannot remove the only remaining same-id card after another thread answered locally.");
        var lateResolvedB = Notification("shared-approval", vm.Status);
        lateResolvedB.ThreadId = threadB.Id;
        await (Task)approvalResolved.Invoke(vm, [lateResolvedB])!;
        Assert.IsFalse(cardC.Approval.IsResolved,
            "A late echo for a locally answered card cannot clear another conversation's same-id card.");

        vm.SelectedThread = threadC;
        MarkSelectedThreadJoinedForFixture(vm);
        await RunCommandAsync(cardC.Approval.AcceptCommand);
        Assert.IsTrue(cardC.Approval.IsResolved);

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(MakeUserInputRequest("shared-question", threadA.Id), vm.Status)])!;
        UserInputViewModel questionA = vm.ActiveUserInput!;
        questionA.Questions[0].Options[0].IsSelected = true;
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(MakeUserInputRequest("shared-question", threadB.Id), vm.Status)])!;
        UserInputViewModel questionB = vm.ActiveUserInput!;
        questionB.Questions[0].Options[0].IsSelected = true;

        await (Task)userInputResolved.Invoke(vm, [Notification("shared-question", vm.Status)])!;
        Assert.IsFalse(questionA.IsResolved);
        Assert.IsFalse(questionB.IsResolved,
            "A request-id-only question resolution cannot remove same-id cards in multiple conversations.");

        var resolvedQuestionA = Notification("shared-question", vm.Status);
        resolvedQuestionA.ThreadId = threadA.Id;
        await (Task)userInputResolved.Invoke(vm, [resolvedQuestionA])!;
        Assert.IsTrue(questionA.IsResolved);
        Assert.IsFalse(questionB.IsResolved,
            "A thread-scoped question resolution removes only the matching conversation card.");

        var questionCRequest = MakeUserInputRequest("shared-question", threadC.Id);
        vm.SelectedThread = threadC;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(questionCRequest, vm.Status)])!;
        UserInputViewModel questionC = vm.ActiveUserInput!;
        questionC.Questions[0].Options[0].IsSelected = true;

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(questionB, vm.ActiveUserInput);
        await RunCommandAsync(questionB.SubmitCommand);
        Assert.IsTrue(questionB.IsResolved);
        Assert.IsFalse(questionC.IsResolved);
        await (Task)userInputResolved.Invoke(vm, [Notification("shared-question", vm.Status)])!;
        Assert.IsFalse(questionC.IsResolved,
            "A threadless delayed question echo cannot remove the only remaining same-id card after another thread answered locally.");
        var lateQuestionResolvedB = Notification("shared-question", vm.Status);
        lateQuestionResolvedB.ThreadId = threadB.Id;
        await (Task)userInputResolved.Invoke(vm, [lateQuestionResolvedB])!;
        Assert.IsFalse(questionC.IsResolved,
            "A late echo for a submitted question cannot clear another conversation's same-id card.");

        vm.SelectedThread = threadC;
        MarkSelectedThreadJoinedForFixture(vm);
        await RunCommandAsync(questionC.SubmitCommand);
        Assert.IsTrue(questionC.IsResolved);
        Assert.AreEqual(2, bridge.ResolveUserInputRequests.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessResolvedEchoCannotRemoveRequestArrivingAfterPriorResolution()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var threadA = new ThreadSummary { Id = "late-echo-thread-a" };
        var threadB = new ThreadSummary { Id = "late-echo-thread-b" };

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        ApprovalRequest firstApproval = MakeApprovalRequest("late-echo-approval");
        firstApproval.ThreadId = threadA.Id;
        await (Task)approvalRequested.Invoke(vm, [Notification(firstApproval, vm.Status)])!;
        ApprovalViewModel resolvedApproval = vm.ActiveApproval!;
        await RunCommandAsync(resolvedApproval.AcceptCommand);
        Assert.IsTrue(resolvedApproval.IsResolved);

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        ApprovalRequest laterApproval = MakeApprovalRequest("late-echo-approval");
        laterApproval.ThreadId = threadB.Id;
        await (Task)approvalRequested.Invoke(vm, [Notification(laterApproval, vm.Status)])!;
        ApprovalViewModel pendingApproval = vm.ActiveApproval!;
        await (Task)approvalResolved.Invoke(vm, [Notification("late-echo-approval", vm.Status)])!;
        Assert.IsFalse(pendingApproval.IsResolved,
            "A late threadless resolution for a prior request cannot remove a same-id request that arrived afterward.");

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("late-echo-question", threadA.Id), vm.Status)])!;
        UserInputViewModel resolvedQuestion = vm.ActiveUserInput!;
        resolvedQuestion.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(resolvedQuestion.SubmitCommand);
        Assert.IsTrue(resolvedQuestion.IsResolved);

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("late-echo-question", threadB.Id), vm.Status)])!;
        UserInputViewModel pendingQuestion = vm.ActiveUserInput!;
        await (Task)userInputResolved.Invoke(vm, [Notification("late-echo-question", vm.Status)])!;
        Assert.IsFalse(pendingQuestion.IsResolved,
            "A late threadless question resolution cannot remove a same-id question that arrived afterward.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadAwareResolutionCanResolveUniqueUnassignedQuestionCard()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "unassigned-thread-aware-owner"));
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)approvalRequested.Invoke(vm, [Notification(MakeApprovalRequest("unassigned-resolved-approval"), vm.Status)])!;
        ApprovalViewModel approval = vm.ActiveApproval!;
        var approvalResolution = Notification("unassigned-resolved-approval", vm.Status);
        approvalResolution.ThreadId = "source-thread";
        await (Task)approvalResolved.Invoke(vm, [approvalResolution])!;
        Assert.IsTrue(approval.IsResolved,
            "A unique unassigned approval can be matched when the resolution carries its source thread.");

        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("unassigned-resolved-question", null), vm.Status)])!;
        UserInputViewModel question = vm.ActiveUserInput!;
        var questionResolution = Notification("unassigned-resolved-question", vm.Status);
        questionResolution.ThreadId = "source-thread";
        await (Task)userInputResolved.Invoke(vm, [questionResolution])!;
        Assert.IsTrue(question.IsResolved,
            "A unique unassigned question can be matched when the resolution carries its source thread.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadAwareLateEchoCannotFallbackToUnassignedSameIdCard()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "thread-aware-late-echo-owner"));
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var sourceThread = new ThreadSummary { Id = "thread-aware-source" };

        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);
        ApprovalRequest sourceApproval = MakeApprovalRequest("shared-unassigned-approval");
        sourceApproval.ThreadId = sourceThread.Id;
        await (Task)approvalRequested.Invoke(vm, [Notification(sourceApproval, vm.Status)])!;
        ApprovalViewModel resolvedApproval = vm.ActiveApproval!;
        await RunCommandAsync(resolvedApproval.AcceptCommand);

        vm.SelectedThread = null;
        await (Task)approvalRequested.Invoke(vm, [Notification(
            MakeApprovalRequest("shared-unassigned-approval"), vm.Status)])!;
        ApprovalViewModel unassignedApproval = vm.PendingInteractions.Single(card => card.Approval is not null).Approval!;
        var approvalEcho = Notification("shared-unassigned-approval", vm.Status);
        approvalEcho.ThreadId = sourceThread.Id;
        await (Task)approvalResolved.Invoke(vm, [approvalEcho])!;
        Assert.IsFalse(unassignedApproval.IsResolved,
            "A thread-aware echo for an earlier thread-scoped card cannot fall back to a later unassigned same-id card.");

        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("shared-unassigned-question", sourceThread.Id), vm.Status)])!;
        UserInputViewModel resolvedQuestion = vm.ActiveUserInput!;
        resolvedQuestion.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(resolvedQuestion.SubmitCommand);

        vm.SelectedThread = null;
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("shared-unassigned-question", null), vm.Status)])!;
        UserInputViewModel unassignedQuestion = vm.ActiveUserInput!;
        var questionEcho = Notification("shared-unassigned-question", vm.Status);
        questionEcho.ThreadId = sourceThread.Id;
        await (Task)userInputResolved.Invoke(vm, [questionEcho])!;
        Assert.IsFalse(unassignedQuestion.IsResolved,
            "A thread-aware echo for an earlier thread-scoped question cannot fall back to a later unassigned same-id card.");
    }

    [TestMethod]
    public async Task ChatViewModel_UnassignedAndSameThreadTombstonesBlockThreadAwareIdReuse()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "thread-aware-tombstone-owner"));
        MethodInfo approvalRequested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo approvalResolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputRequested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo userInputResolved = typeof(ChatViewModel).GetMethod(
            "OnUserInputResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var thread = new ThreadSummary { Id = "thread-aware-tombstone-thread" };
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        vm.SelectedThread = null;
        await (Task)approvalRequested.Invoke(vm, [Notification(MakeApprovalRequest("unassigned-approval-reuse"), vm.Status)])!;
        await RunCommandAsync(vm.ActiveApproval!.AcceptCommand);
        ApprovalRequest assignedApproval = MakeApprovalRequest("unassigned-approval-reuse");
        assignedApproval.ThreadId = thread.Id;
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)approvalRequested.Invoke(vm, [Notification(assignedApproval, vm.Status)])!;
        ApprovalViewModel assignedApprovalCard = vm.ActiveApproval!;
        var assignedApprovalEcho = Notification("unassigned-approval-reuse", vm.Status);
        assignedApprovalEcho.ThreadId = thread.Id;
        await (Task)approvalResolved.Invoke(vm, [assignedApprovalEcho])!;
        Assert.IsFalse(assignedApprovalCard.IsResolved,
            "A tombstone without source-thread information blocks a thread-aware echo from resolving a reused id.");

        ApprovalRequest firstSameThreadApproval = MakeApprovalRequest("same-thread-approval-reuse");
        firstSameThreadApproval.ThreadId = thread.Id;
        await (Task)approvalRequested.Invoke(vm, [Notification(firstSameThreadApproval, vm.Status)])!;
        ApprovalViewModel firstSameThreadApprovalCard = vm.PendingInteractions
            .Single(card => card.RequestId == "same-thread-approval-reuse").Approval!;
        await RunCommandAsync(firstSameThreadApprovalCard.AcceptCommand);
        ApprovalRequest laterSameThreadApproval = MakeApprovalRequest("same-thread-approval-reuse");
        laterSameThreadApproval.ThreadId = thread.Id;
        await (Task)approvalRequested.Invoke(vm, [Notification(laterSameThreadApproval, vm.Status)])!;
        ApprovalViewModel laterSameThreadApprovalCard = vm.PendingInteractions
            .Single(card => card.RequestId == "same-thread-approval-reuse").Approval!;
        var sameThreadApprovalEcho = Notification("same-thread-approval-reuse", vm.Status);
        sameThreadApprovalEcho.ThreadId = thread.Id;
        await (Task)approvalResolved.Invoke(vm, [sameThreadApprovalEcho])!;
        Assert.IsFalse(laterSameThreadApprovalCard.IsResolved,
            "A same-thread tombstone blocks a stale thread-aware echo from resolving a reused id.");

        vm.SelectedThread = null;
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("unassigned-question-reuse", null), vm.Status)])!;
        UserInputViewModel unassignedQuestion = vm.ActiveUserInput!;
        unassignedQuestion.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(unassignedQuestion.SubmitCommand);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("unassigned-question-reuse", thread.Id), vm.Status)])!;
        UserInputViewModel assignedQuestion = vm.PendingInteractions
            .Single(card => card.RequestId == "unassigned-question-reuse").UserInput!;
        var assignedQuestionEcho = Notification("unassigned-question-reuse", vm.Status);
        assignedQuestionEcho.ThreadId = thread.Id;
        await (Task)userInputResolved.Invoke(vm, [assignedQuestionEcho])!;
        Assert.IsFalse(assignedQuestion.IsResolved,
            "A threadless question tombstone blocks a thread-aware echo from resolving a reused id.");

        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("same-thread-question-reuse", thread.Id), vm.Status)])!;
        UserInputViewModel firstSameThreadCard = vm.PendingInteractions
            .Single(card => card.RequestId == "same-thread-question-reuse").UserInput!;
        firstSameThreadCard.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(firstSameThreadCard.SubmitCommand);
        await (Task)userInputRequested.Invoke(vm, [Notification(
            MakeUserInputRequest("same-thread-question-reuse", thread.Id), vm.Status)])!;
        UserInputViewModel laterSameThreadQuestion = vm.PendingInteractions
            .Single(card => card.RequestId == "same-thread-question-reuse").UserInput!;
        var sameThreadQuestionEcho = Notification("same-thread-question-reuse", vm.Status);
        sameThreadQuestionEcho.ThreadId = thread.Id;
        await (Task)userInputResolved.Invoke(vm, [sameThreadQuestionEcho])!;
        Assert.IsFalse(laterSameThreadQuestion.IsResolved,
            "A same-thread question tombstone blocks a stale echo from resolving a reused id.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessQuestionUsesKnownOrActiveConversationWithoutGuessingFromStaleStatus()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var threadA = new ThreadSummary { Id = "threadless-active-a" };
        var threadB = new ThreadSummary { Id = "threadless-selected-b" };
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "threadless-question-owner"));
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadA.Id,
            TurnId = "active-turn-a",
            Target = vm.Status.Target?.Clone(),
        });
        Assert.AreEqual(threadB.Id, vm.SelectedThread?.Id,
            "The active status update must not replace the conversation the user is viewing.");

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("active-threadless", null), vm.Status)])!;
        UserInputViewModel? visibleQuestion = vm.ActiveUserInput;
        Assert.IsNull(visibleQuestion,
            $"An active-threadless request should stay hidden while viewing {vm.SelectedThread?.Id}; card thread was {visibleQuestion?.ThreadId}, status thread was {vm.Status.ThreadId}.");

        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        UserInputViewModel activeQuestion = vm.ActiveUserInput!;
        Assert.AreEqual("active-threadless", activeQuestion.RequestId);

        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = threadA.Id,
            Target = vm.Status.Target?.Clone(),
        });
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("active-threadless", null), vm.Status)])!;
        Assert.IsNull(vm.ActiveUserInput,
            "A repeated threadless request id keeps its original conversation instead of creating a duplicate in the selected conversation.");

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("selected-threadless-idle", null), vm.Status)])!;
        Assert.AreEqual("selected-threadless-idle", vm.ActiveUserInput?.RequestId,
            "A new idle threadless request belongs to the selected conversation rather than a stale Ready status thread.");
        Assert.AreEqual(threadB.Id, vm.ActiveUserInput?.ThreadId);
        vm.SelectedThread = threadA;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual("active-threadless", vm.ActiveUserInput!.RequestId,
            "Replaying a threadless request id in another selected conversation keeps the original conversation card.");
    }

    [TestMethod]
    public async Task ChatViewModel_WaitingWithoutTurnIdUsesSelectedConversationForThreadlessQuestion()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "waiting-without-turn-question-owner"));
        var threadA = new ThreadSummary { Id = "waiting-without-turn-status-thread" };
        var threadB = new ThreadSummary { Id = "waiting-without-turn-selected-thread" };
        vm.SelectedThread = threadB;
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.WaitingForApproval,
            ThreadId = threadA.Id,
            TurnId = null,
            Target = vm.Status.Target?.Clone(),
        });

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(
            MakeUserInputRequest("waiting-without-turn-question", null), vm.Status)])!;

        Assert.AreEqual(threadB.Id, vm.ActiveUserInput?.ThreadId,
            "WaitingForApproval without a turn id is not enough to route a threadless request to a stale status thread.");
    }

    [TestMethod]
    public async Task McpElicitation_DefaultValuesArePrefilledButOnlySubmittedExplicitly()
    {
        McpElicitationRequest request = new()
        {
            RequestId = "mcp-1",
            ServerName = "forms",
            DisplayToolName = "read_file",
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = true,
            Kind = McpElicitationKind.Form,
            Message = "Provide values",
            Fields =
            [
                new McpElicitationField
                {
                    Name = "text",
                    Title = "Text",
                    Type = McpElicitationFieldType.Text,
                    Required = true,
                    MinLength = 4,
                    DefaultValue = new McpElicitationValue { StringValue = "**x**" },
                },
                new McpElicitationField
                {
                    Name = "empty",
                    Title = "Optional text",
                    Type = McpElicitationFieldType.Text,
                    DefaultValue = new McpElicitationValue { StringValue = string.Empty },
                },
                new McpElicitationField
                {
                    Name = "enabled",
                    Title = "Enabled",
                    Type = McpElicitationFieldType.Boolean,
                    DefaultValue = new McpElicitationValue { BooleanValue = false },
                },
                new McpElicitationField
                {
                    Name = "count",
                    Title = "Count",
                    Type = McpElicitationFieldType.Number,
                    DefaultValue = new McpElicitationValue { NumberValue = 0 },
                },
                new McpElicitationField
                {
                    Name = "mode",
                    Title = "Mode",
                    Type = McpElicitationFieldType.SingleSelect,
                    Required = true,
                    Choices = [new McpElicitationChoice { ChoiceId = "mode-id", Label = "Mode A" }],
                },
            ],
        };
        string? submittedId = null;
        IReadOnlyList<McpElicitationValue>? submittedValues = null;
        var vm = new McpElicitationViewModel(request, (id, _, values) =>
        {
            submittedId = id;
            submittedValues = values;
            return Task.CompletedTask;
        }, new SafeMarkdownService());

        Assert.AreEqual("read_file", vm.ToolName);
        Assert.AreEqual(3, vm.ToolAnnotations.Count);
        bool isJapanese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
        Assert.AreEqual(isJapanese ? "読み取り専用" : "Read-only", vm.ToolAnnotations[0].Label);
        Assert.AreEqual(isJapanese ? "冪等" : "Idempotent", vm.ToolAnnotations[1].Label);
        Assert.AreEqual(isJapanese ? "外部システムにアクセス" : "Accesses external systems", vm.ToolAnnotations[2].Label);

        Assert.IsFalse(vm.IsResolved);
        Assert.IsTrue(vm.CanAccept);
        Assert.AreEqual("**x**", vm.Fields[0].InputText);
        Assert.AreEqual(string.Empty, vm.Fields[1].InputText);
        Assert.IsFalse(vm.Fields[2].BooleanValue);
        Assert.AreEqual("0", vm.Fields[3].InputText);
        Assert.IsNull(submittedValues);

        await RunCommandAsync(vm.SubmitCommand);
        Assert.IsFalse(vm.IsResolved, "Required single-select fields need an explicit selection.");
        Assert.IsNull(submittedValues);
        vm.Fields[4].Choices[0].IsSelected = true;
        await RunCommandAsync(vm.SubmitCommand);

        Assert.AreEqual("mcp-1", submittedId);
        Assert.IsNotNull(submittedValues);
        Assert.AreEqual("**x**", submittedValues![0].StringValue);
        Assert.AreEqual(string.Empty, submittedValues[1].StringValue);
        Assert.AreEqual(false, submittedValues[2].BooleanValue);
        Assert.AreEqual(0d, submittedValues[3].NumberValue);
        CollectionAssert.AreEqual(ExpectedModeChoiceIds, submittedValues[4].ChoiceIds.ToArray());
        Assert.IsTrue(vm.IsResolved);
    }

    [TestMethod]
    public void McpElicitation_LabelsClosedDomainAsServerReported()
    {
        var vm = new McpElicitationViewModel(
            new McpElicitationRequest
            {
                RequestId = "mcp-closed",
                ServerName = "database",
                OpenWorldHint = false,
            },
            (_, _, _) => Task.CompletedTask,
            new SafeMarkdownService());

        bool isJapanese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
        Assert.AreEqual(isJapanese ? "サーバー申告の閉じた操作範囲" : "Declared closed interaction domain", vm.ToolAnnotations.Single().Label);
    }

    [TestMethod]
    public void McpElicitation_OmitsFalseDestructiveAndOtherReassuringHints()
    {
        var vm = new McpElicitationViewModel(
            new McpElicitationRequest
            {
                RequestId = "mcp-false-hints",
                ServerName = "database",
                ReadOnlyHint = false,
                DestructiveHint = false,
                IdempotentHint = false,
            },
            (_, _, _) => Task.CompletedTask,
            new SafeMarkdownService());

        Assert.AreEqual(0, vm.ToolAnnotations.Count);
    }

    [TestMethod]
    public async Task McpAuthPresentation_NotifiesDismissabilityAndRetiresStaleOperationIds()
    {
        string? dismissedOperationId = null;
        var vm = new McpServerAuthPresentationViewModel(
            new McpServerAuthStatus
            {
                ServerName = "server", ThreadId = "thread-original", IsRegistrationAmbiguous = true,
                State = InteractionAuthState.ReauthenticationRequired,
            },
            new SafeMarkdownService(),
            _ => Task.CompletedTask,
            operationId =>
            {
                dismissedOperationId = operationId;
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);
        var changedProperties = new List<string?>();
        vm.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        vm.Update(new McpOAuthLoginStatus
        {
            OperationId = "login-operation",
            ServerName = "server",
            State = InteractionAuthState.LoginPending,
        }, new SafeMarkdownService());

        Assert.IsTrue(vm.CanDismiss);
        Assert.AreEqual("thread-original", vm.ThreadId, "A login response without thread identity retains the request's pinned thread.");
        Assert.IsTrue(vm.IsRegistrationAmbiguous, "A login response cannot resolve or clear an existing ambiguity.");
        Assert.IsTrue(changedProperties.Contains(nameof(vm.CanDismiss), StringComparer.Ordinal));

        await RunCommandAsync(vm.DismissCommand);
        Assert.AreEqual("login-operation", dismissedOperationId);
        Assert.IsFalse(vm.CanDismiss, "Dismissing the local wait must retire the action without claiming server cancellation.");

        vm.Update(new McpOAuthLoginStatus
        {
            OperationId = "login-operation-2",
            ServerName = "server",
            State = InteractionAuthState.LoginPending,
        }, new SafeMarkdownService());
        Assert.IsTrue(vm.CanDismiss);

        changedProperties.Clear();
        vm.Update(new McpServerAuthStatus { ServerName = "server", State = InteractionAuthState.Authenticated }, new SafeMarkdownService());

        Assert.IsFalse(vm.CanDismiss);
        Assert.IsFalse(vm.DismissCommand.CanExecute);
        Assert.IsTrue(changedProperties.Contains(nameof(vm.CanDismiss), StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task McpAuthPresentation_PreservesLiveAuthorizationActionsAfterFailedStartResponse()
    {
        string? dismissedOperationId = null;
        string? openedActionId = null;
        var presentation = new McpServerAuthPresentationViewModel(
            new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.LoginPending },
            new SafeMarkdownService(),
            _ => Task.CompletedTask,
            operationId =>
            {
                dismissedOperationId = operationId;
                return Task.CompletedTask;
            },
            actionId =>
            {
                openedActionId = actionId;
                return Task.CompletedTask;
            });

        presentation.Update(new McpOAuthLoginStatus
        {
            OperationId = "live-operation",
            ServerName = "docs",
            State = InteractionAuthState.Failed,
            OpenAuthorizationActionId = "live-action",
        }, new SafeMarkdownService());

        Assert.IsTrue(presentation.CanDismiss);
        Assert.IsTrue(presentation.CanOpenAuthorization);
        await RunCommandAsync(presentation.OpenAuthorizationCommand);
        await RunCommandAsync(presentation.DismissCommand);
        Assert.AreEqual("live-action", openedActionId);
        Assert.AreEqual("live-operation", dismissedOperationId);
    }

    [TestMethod]
    public async Task McpAuthPresentation_KeepsSameNameRegistrationsDistinctAndRoutesSelectedScope()
    {
        McpServerAuthStatus? loginTarget = null;
        var presentation = new InteractionAuthStatusPresentationViewModel(
            new InteractionAuthStatus
            {
                McpServers =
                [
                    new McpServerAuthStatus
                    {
                        ServerName = "docs",
                        ThreadId = "thread-1",
                        HasRegistrationIdentity = true,
                        EnvironmentId = "env-a",
                        DisplayEnvironmentId = "env-a",
                        State = InteractionAuthState.ReauthenticationRequired,
                    },
                    new McpServerAuthStatus
                    {
                        ServerName = "docs",
                        ThreadId = "thread-1",
                        HasRegistrationIdentity = true,
                        EnvironmentId = "env-b",
                        DisplayEnvironmentId = "env-b",
                        State = InteractionAuthState.ReauthenticationRequired,
                    },
                ],
            },
            new SafeMarkdownService(),
            server =>
            {
                loginTarget = server;
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        Assert.AreEqual(2, presentation.McpServers.Count);
        Assert.AreEqual("env-a", presentation.McpServers[0].EnvironmentId);
        Assert.AreEqual("env-b", presentation.McpServers[1].EnvironmentId);
        Assert.AreEqual("docs (environment env-a)", presentation.McpServers[0].ServerName);
        Assert.AreEqual("docs (environment env-b)", presentation.McpServers[1].ServerName);
        await RunCommandAsync(presentation.McpServers[1].LoginCommand);
        Assert.AreEqual("docs", loginTarget?.ServerName);
        Assert.IsTrue(loginTarget?.HasRegistrationIdentity);
        Assert.AreEqual("env-b", loginTarget?.EnvironmentId);
        Assert.AreEqual("thread-1", loginTarget?.ThreadId);
        Assert.IsTrue(presentation.McpServers[1].MatchesServer(new McpServerAuthStatus
        {
            ServerName = "docs",
            HasRegistrationIdentity = true,
            EnvironmentId = "env-b",
            ThreadId = null,
        }, expectedThreadId: "thread-1"), "A response without threadId should match its selected-thread row by stable server identity.");

        var ambiguousPresentation = new InteractionAuthStatusPresentationViewModel(
            new InteractionAuthStatus
            {
                McpServers =
                [
                    new McpServerAuthStatus { ServerName = "docs", ThreadId = "thread-1", State = InteractionAuthState.ReauthenticationRequired },
                    new McpServerAuthStatus
                    {
                        ServerName = "docs",
                        ThreadId = "thread-1",
                        HasRegistrationIdentity = true,
                        EnvironmentId = "env-a",
                        State = InteractionAuthState.ReauthenticationRequired,
                    },
                ],
            },
            new SafeMarkdownService(),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);
        McpServerAuthPresentationViewModel[] sameNameRows = ambiguousPresentation.McpServers.ToArray();
        Assert.IsFalse(sameNameRows.Single(row => !row.HasRegistrationIdentity).LoginCommand.CanExecute,
            "Only the row without sufficient registration identity is disabled when same-name candidates coexist.");
        Assert.IsTrue(sameNameRows.Single(row => row.HasRegistrationIdentity).LoginCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_OnlyListsMcpInventoryWhenCapabilityIsEnabled()
    {
        foreach (bool identityEnabled in new[] { false, true })
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(bridge, autoConnect: false);
            await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-gate"));
            bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                McpEnvironmentIdentityEnabled = identityEnabled,
                McpServers = [new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired }],
            });

            await RunCommandAsync(vm.ReadGatewayOAuthCommand);

            Assert.AreEqual(identityEnabled ? 1 : 0, bridge.ListMcpServersCallCount,
                "Only the 0.171 negotiated identity feature may issue inventory hydration calls.");
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_DisablesOnlyRowsWithoutResolvedIdentity()
    {
        foreach (string scenario in new[] { "zero", "multiple", "failure", "unique-missing-identity" })
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(bridge, autoConnect: false);
            await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-hydration"));
            vm.SelectedThread = new ThreadSummary { Id = "thread-hydration" };
            bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                McpEnvironmentIdentityEnabled = true,
                McpServers =
                [
                    new McpServerAuthStatus { ServerName = "docs-private", DisplayServerName = "[REDACTED]", State = InteractionAuthState.ReauthenticationRequired },
                    new McpServerAuthStatus
                    {
                        ServerName = "safe-server",
                        DisplayServerName = "safe-server",
                        HasRegistrationIdentity = true,
                        EnvironmentId = "private-environment",
                        DisplayEnvironmentId = "safe-display-environment",
                        State = InteractionAuthState.ReauthenticationRequired,
                        OriginDisplay = "https://safe-origin.example.test",
                    },
                ],
            });
            bridge.ListMcpServersHandler = (_, _) => scenario switch
            {
                "zero" => Task.FromResult(new McpServerListResult()),
                "multiple" => Task.FromResult(new McpServerListResult
                {
                    Servers =
                    [
                        new McpServerStatusInfo { Name = "docs-private", HasRegistrationIdentity = true, EnvironmentId = "environment-a" },
                        new McpServerStatusInfo { Name = "docs-private", HasRegistrationIdentity = true, EnvironmentId = "environment-b" },
                    ],
                }),
                "unique-missing-identity" => Task.FromResult(new McpServerListResult
                {
                    Servers = [new McpServerStatusInfo { Name = "docs-private" }],
                }),
                _ => Task.FromException<McpServerListResult>(new InvalidOperationException("private diagnostic payload")),
            };
            StartMcpOAuthLoginRequest? uniqueLoginRequest = null;
            bridge.StartMcpOAuthLoginHandler = (request, _) =>
            {
                uniqueLoginRequest = request;
                return Task.FromResult(new McpOAuthLoginStatus
                {
                    OperationId = "unique-hydration-operation",
                    ServerName = request.ServerName,
                    DisplayServerName = "[REDACTED]",
                    ThreadId = request.ThreadId,
                    State = InteractionAuthState.LoginPending,
                });
            };

            var capturedDiagnostics = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using IDisposable diagnosticCapture = ExtensionDiagnostics.CaptureWrites(capturedDiagnostics.Enqueue);
            await RunCommandAsync(vm.ReadGatewayOAuthCommand);

            McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
            McpServerAuthPresentationViewModel unresolved = rows.Single(row => row.RawServerName == "docs-private");
            McpServerAuthPresentationViewModel resolved = rows.Single(row => row.RawServerName == "safe-server");
            Assert.AreEqual(scenario != "unique-missing-identity", unresolved.IsRegistrationAmbiguous, scenario);
            Assert.AreEqual(scenario == "unique-missing-identity", unresolved.LoginCommand.CanExecute, scenario);
            Assert.IsTrue(resolved.LoginCommand.CanExecute, "A separate registration with complete identity stays actionable.");
            foreach (McpServerAuthPresentationViewModel row in rows)
            {
                foreach (string visibleValue in new[] { row.ServerName, row.StatusText, row.OriginDisplay })
                {
                    Assert.IsFalse(visibleValue.Contains("docs-private", StringComparison.Ordinal));
                    Assert.IsFalse(visibleValue.Contains("private-environment", StringComparison.Ordinal));
                    Assert.IsFalse(visibleValue.Contains("environment-a", StringComparison.Ordinal));
                    Assert.IsFalse(visibleValue.Contains("environment-b", StringComparison.Ordinal));
                    Assert.IsFalse(visibleValue.Contains("private diagnostic payload", StringComparison.Ordinal));
                }
            }
            Assert.AreEqual(1, bridge.ListMcpServersCallCount, "Rows sharing a thread use one complete inventory read.");

            if (scenario == "unique-missing-identity")
            {
                // Issue #329 permits one complete-inventory name match without environmentId; the pinned thread is sent so Worker preflight can confirm uniqueness again.
                await RunCommandAsync(unresolved.LoginCommand);
                Assert.IsNotNull(uniqueLoginRequest);
                Assert.AreEqual("thread-hydration", uniqueLoginRequest!.ThreadId);
                Assert.IsFalse(uniqueLoginRequest.HasRegistrationIdentity);
            }

            string? expectedDiagnostic = scenario switch
            {
                "zero" => "MCP sign-in disabled because identity hydration found no matching registration.",
                "multiple" => "MCP sign-in disabled because identity hydration found multiple matching registrations.",
                "failure" => "MCP sign-in disabled because registration identity hydration failed.",
                _ => null,
            };
            if (expectedDiagnostic is not null)
            {
                string[] diagnosticLines = capturedDiagnostics.ToArray()
                    .Where(line => line.Contains(expectedDiagnostic, StringComparison.Ordinal))
                    .ToArray();
                Assert.IsTrue(diagnosticLines.Length > 0, "Identity hydration outcomes are emitted through the diagnostics path.");
            }
            else
            {
                Assert.IsFalse(capturedDiagnostics.Any(line => line.Contains("identity hydration found", StringComparison.Ordinal)),
                    "A unique inventory candidate without environmentId is issue-approved and must not be diagnosed as ambiguous.");
            }

            string[] allCapturedLines = capturedDiagnostics.ToArray();
            Assert.IsTrue(allCapturedLines.All(line => !line.Contains("docs-private", StringComparison.Ordinal)
                && !line.Contains("private-environment", StringComparison.Ordinal)
                && !line.Contains("environment-a", StringComparison.Ordinal)
                && !line.Contains("environment-b", StringComparison.Ordinal)
                && !line.Contains("private diagnostic payload", StringComparison.Ordinal)
                && !line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal)
                && !line.Contains(" at ", StringComparison.Ordinal)),
                "Every captured diagnostic line excludes identity values, exception details, and stack traces.");
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_CoalescesConcurrentInventoryHydration()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-concurrent-hydration"));
        int statusReadCount = 0;
        var bothStatusReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ReadGatewayOAuthHandler = (_, _) =>
        {
            if (Interlocked.Increment(ref statusReadCount) == 2)
            {
                bothStatusReads.TrySetResult();
            }

            return Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                McpEnvironmentIdentityEnabled = true,
                McpServers = [new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired }],
            });
        };
        var inventory = new TaskCompletionSource<McpServerListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventoryCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test-controlled inventory task is the RPC completion returned to the ViewModel.
        bridge.ListMcpServersHandler = (_, _) =>
        {
            inventoryCallStarted.TrySetResult();
            return inventory.Task;
        };
#pragma warning restore VSTHRD003

        MethodInfo readStatus = typeof(ChatViewModel).GetMethod("ReadGatewayOAuthAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task firstRead = (Task)readStatus.Invoke(vm, null)!;
#pragma warning disable VSTHRD003 // This signal is completed by the two status reads started by this test.
        await inventoryCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        // The first call is now blocked on its inventory task. Start the second only after that
        // join point, so it must observe the in-flight entry before the shared RPC is released.
        Task secondRead = (Task)readStatus.Invoke(vm, null)!;
#pragma warning disable VSTHRD003 // This signal is completed by the two status reads started by this test.
        await bothStatusReads.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        Assert.AreEqual(1, bridge.ListMcpServersCallCount, "Concurrent status reads for the same thread share one inventory request.");
        inventory.TrySetResult(new McpServerListResult
        {
            Servers = [new McpServerStatusInfo { Name = "docs", HasRegistrationIdentity = true, EnvironmentId = "docs-env" }],
        });
#pragma warning disable VSTHRD003 // These tasks were started directly through the private async method above.
        await Task.WhenAll(firstRead, secondRead).WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
        Assert.AreEqual(1, bridge.ListMcpServersCallCount, "Only one inventory request is issued after both coalesced reads complete.");
        Assert.IsTrue(vm.InteractionAuthStatus!.McpServers.Single().HasRegistrationIdentity);
    }

    [TestMethod]
    public async Task ChatViewModel_HydrationHandlesNewerMatchingSnapshotWithoutOverwritingChangedOperation()
    {
        foreach (bool operationChanged in new[] { false, true })
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(bridge, autoConnect: false);
            await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-hydration-order"));
            vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
            InteractionAuthStatus Snapshot(long revision, string operationId) => new()
            {
                SnapshotRevision = revision, IsLocal = true, IsSupported = true, McpEnvironmentIdentityEnabled = true,
                McpServers =
                [
                    new McpServerAuthStatus
                    {
                        ServerName = "docs", DisplayServerName = "docs", ThreadId = "thread-1",
                        OperationId = operationId, State = InteractionAuthState.LoginPending,
                    },
                ],
            };
            bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(Snapshot(10, "operation-a"));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inventory = new TaskCompletionSource<McpServerListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // This test controls completion of the inventory RPC.
            bridge.ListMcpServersHandler = (_, _) =>
            {
                started.TrySetResult();
                return inventory.Task;
            };
            MethodInfo readStatus = typeof(ChatViewModel).GetMethod("ReadGatewayOAuthAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Task read = (Task)readStatus.Invoke(vm, null)!;
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
            await bridge.PublishInteractionAuthStatusAsync(Snapshot(20, operationChanged ? "operation-b" : "operation-a"));
            inventory.TrySetResult(new McpServerListResult
            {
                Servers = [new McpServerStatusInfo { Name = "docs", HasRegistrationIdentity = true, EnvironmentId = "env-a" }],
            });
#pragma warning disable VSTHRD003 // This task is the private read invoked above.
            await read.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
            McpServerAuthPresentationViewModel row = vm.InteractionAuthStatus!.McpServers.Single();
            Assert.AreEqual(!operationChanged, row.HasRegistrationIdentity);
            Assert.AreEqual(InteractionAuthState.LoginPending, row.State);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_PinsHydratedThreadAndPreservesPendingAction()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-thread-hydration"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-original" };
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs", DisplayServerName = "docs", ThreadId = "thread-original",
                    HasRegistrationIdentity = true, EnvironmentId = "environment-original",
                    State = InteractionAuthState.ReauthenticationRequired,
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired,
                    OpenAuthorizationActionId = "hydration-action",
                },
            ],
        });
        var inventoryCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventory = new TaskCompletionSource<McpServerListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // This test-controlled task represents the pending inventory RPC.
        bridge.ListMcpServersHandler = (_, _) =>
        {
            inventoryCallStarted.TrySetResult();
            return inventory.Task;
        };
#pragma warning restore VSTHRD003
        StartMcpOAuthLoginRequest? loginRequest = null;
        string? openedHydratedAction = null;
        bridge.StartMcpOAuthLoginHandler = (request, _) =>
        {
            loginRequest = request;
            return Task.FromResult(new McpOAuthLoginStatus { State = InteractionAuthState.LoginPending });
        };
        bridge.OpenAuthorizationUrlHandler = (request, _) =>
        {
            openedHydratedAction = request.ActionId;
            return Task.CompletedTask;
        };

        MethodInfo readStatus = typeof(ChatViewModel).GetMethod("ReadGatewayOAuthAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task read = (Task)readStatus.Invoke(vm, null)!;
#pragma warning disable VSTHRD003 // This signal is completed when the test-controlled inventory request starts.
        await inventoryCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
        McpServerAuthPresentationViewModel resolvedRow = vm.InteractionAuthStatus!.McpServers
            .Single(row => row.HasRegistrationIdentity);
        vm.SelectedThread = new ThreadSummary { Id = "thread-after-switch" };
        inventory.TrySetResult(new McpServerListResult
        {
            Servers = [new McpServerStatusInfo { Name = "docs", HasRegistrationIdentity = true, EnvironmentId = "environment-original", DisplayEnvironmentId = "environment" }],
        });
#pragma warning disable VSTHRD003 // This task was started directly through the private async method above.
        await read.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        McpServerAuthPresentationViewModel row = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.AreSame(resolvedRow, row, "Hydration coalesces into the row already carrying this registration identity.");
        Assert.AreEqual("thread-original", row.ThreadId);
        Assert.AreEqual("environment-original", row.EnvironmentId);
        Assert.AreEqual(InteractionAuthState.ReauthenticationRequired, row.State);
        Assert.IsFalse(row.CanOpenAuthorization, "Actions for another conversation stay disabled.");
        Assert.IsFalse(row.LoginCommand.CanExecute);
        vm.SelectedThread = new ThreadSummary { Id = "thread-original" };
        Assert.IsTrue(row.CanOpenAuthorization, "Returning to the conversation restores its authorization action.");
        await RunCommandAsync(row.LoginCommand);
        Assert.IsNotNull(loginRequest);
        Assert.AreEqual("thread-original", loginRequest!.ThreadId, "Changing SelectedThread while hydration is pending must not retarget the action.");
        Assert.AreEqual("environment-original", loginRequest.EnvironmentId);
        await RunCommandAsync(row.OpenAuthorizationCommand);
        Assert.AreEqual("hydration-action", openedHydratedAction);
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessStatusUpdatePreservesHydratedPendingMcpRow()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-threadless-status-update"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-pinned" };
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired,
            }],
        });
        bridge.ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
        {
            Servers = [new McpServerStatusInfo
            {
                Name = "docs", HasRegistrationIdentity = true, EnvironmentId = "environment-a", DisplayEnvironmentId = "safe-env",
            }],
        });
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);

        McpServerAuthPresentationViewModel row = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.AreEqual("thread-pinned", row.ThreadId);
        bridge.StartMcpOAuthLoginHandler = (request, _) => Task.FromResult(new McpOAuthLoginStatus
        {
            OperationId = "threadless-status-operation",
            ServerName = request.ServerName,
            DisplayServerName = "docs",
            HasRegistrationIdentity = request.HasRegistrationIdentity,
            EnvironmentId = request.EnvironmentId,
            DisplayEnvironmentId = "safe-env",
            ThreadId = null,
            State = InteractionAuthState.LoginPending,
            Message = "Sign-in is pending.",
        });
        await RunCommandAsync(row.LoginCommand);
        Assert.IsTrue(row.CanDismiss);

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs", DisplayServerName = "docs", HasRegistrationIdentity = false,
                EnvironmentId = null, DisplayEnvironmentId = null, ThreadId = null,
                State = InteractionAuthState.LoginPending, Message = "Server startup is still pending.",
            }],
        });

        McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
        Assert.AreEqual(1, rows.Length, "A threadless update uniquely matches the one hydrated server/environment row.");
        Assert.AreSame(row, rows[0], "The existing row instance retains its local operation state.");
        Assert.AreEqual("thread-pinned", rows[0].ThreadId, "A missing threadId on a later status update cannot erase the hydrated thread scope.");
        Assert.IsTrue(rows[0].HasRegistrationIdentity, "A later identity-less status update must not erase the hydrated environment scope.");
        Assert.AreEqual("environment-a", rows[0].EnvironmentId);
        Assert.IsTrue(rows[0].CanDismiss, "A threadless status update must not drop the pending operation ID.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessAndIdentitylessStatusesKeepExactScopedRowsSeparate()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-scoped-status-separation"));

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = "thread-a", HasRegistrationIdentity = true,
                    EnvironmentId = "environment-a", State = InteractionAuthState.LoginPending,
                    OpenAuthorizationActionId = "scoped-action-a",
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = "thread-b", HasRegistrationIdentity = true,
                    EnvironmentId = "environment-a", State = InteractionAuthState.LoginPending,
                    OpenAuthorizationActionId = "scoped-action-b",
                },
            ],
        });

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = "thread-a", State = InteractionAuthState.Failed,
                    Message = "Unscoped startup failure.",
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = null, State = InteractionAuthState.Failed,
                    Message = "Threadless startup failure.",
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = "thread-a", HasRegistrationIdentity = true,
                    EnvironmentId = "environment-a", State = InteractionAuthState.LoginPending,
                    OpenAuthorizationActionId = "scoped-action-a",
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs", ThreadId = "thread-b", HasRegistrationIdentity = true,
                    EnvironmentId = "environment-a", State = InteractionAuthState.LoginPending,
                    OpenAuthorizationActionId = "scoped-action-b",
                },
            ],
        });

        McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
        McpServerAuthPresentationViewModel threadA = rows.Single(row => row.ThreadId == "thread-a" && row.HasRegistrationIdentity);
        McpServerAuthPresentationViewModel threadB = rows.Single(row => row.ThreadId == "thread-b" && row.HasRegistrationIdentity);
        Assert.IsFalse(threadA.CanOpenAuthorization);
        Assert.IsFalse(threadB.CanOpenAuthorization);
        vm.SelectedThread = new ThreadSummary { Id = "thread-a" };
        Assert.IsTrue(threadA.CanOpenAuthorization);
        Assert.IsFalse(threadB.CanOpenAuthorization);
        vm.SelectedThread = new ThreadSummary { Id = "thread-b" };
        Assert.IsFalse(threadA.CanOpenAuthorization);
        Assert.IsTrue(threadB.CanOpenAuthorization);
        Assert.AreEqual(InteractionAuthState.LoginPending, threadA.State);
        Assert.AreEqual(InteractionAuthState.LoginPending, threadB.State);
        Assert.IsTrue(rows.Any(row => !row.HasRegistrationIdentity && row.IsRegistrationAmbiguous && row.ThreadId == "thread-a"));
        Assert.IsTrue(rows.Any(row => !row.HasRegistrationIdentity && row.IsRegistrationAmbiguous && row.ThreadId is null));
    }

    [TestMethod]
    public async Task ChatViewModel_LegacyThreadlessUpdateDoesNotMarkRowsAmbiguous()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-legacy-threadless-update"));
        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = false,
            McpServers =
            [
                new McpServerAuthStatus { ServerName = "docs", ThreadId = "thread-a", State = InteractionAuthState.ReauthenticationRequired },
                new McpServerAuthStatus { ServerName = "docs", ThreadId = "thread-b", State = InteractionAuthState.ReauthenticationRequired },
            ],
        });

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = false,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs", ThreadId = null, State = InteractionAuthState.Failed,
            }],
        });

        McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
        Assert.AreEqual(2, rows.Length, "A legacy threadless status retains matching historical rows.");
        Assert.AreEqual("thread-a", rows.Single(row => row.ThreadId == "thread-a").ThreadId);
        Assert.AreEqual("thread-b", rows.Single(row => row.ThreadId == "thread-b").ThreadId);
        Assert.IsTrue(rows.All(row => row.State == InteractionAuthState.ReauthenticationRequired),
            "A threadless legacy update is not applied to a row from an unknown thread.");
        Assert.IsTrue(rows.All(row => !row.IsRegistrationAmbiguous && !row.CanStartLogin),
            "Legacy rows remain unambiguous while their conversations are not selected.");
        vm.SelectedThread = new ThreadSummary { Id = "thread-a" };
        Assert.IsTrue(rows.Single(row => row.ThreadId == "thread-a").CanStartLogin);
        Assert.IsFalse(rows.Single(row => row.ThreadId == "thread-b").CanStartLogin);
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_PreservesWorkerAmbiguityDuringHydration()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-worker-ambiguity"));
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers = [new McpServerAuthStatus
            {
                ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-worker",
                IsRegistrationAmbiguous = true, State = InteractionAuthState.ReauthenticationRequired,
            }],
        });
        bridge.ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
        {
            Servers = [new McpServerStatusInfo { Name = "docs-private", HasRegistrationIdentity = true, EnvironmentId = "environment-only" }],
        });

        await RunCommandAsync(vm.ReadGatewayOAuthCommand);

        McpServerAuthPresentationViewModel row = vm.InteractionAuthStatus!.McpServers.Single();
        Assert.IsTrue(row.IsRegistrationAmbiguous, "Hydration cannot clear an ambiguity explicitly supplied by the Worker.");
        Assert.IsFalse(row.LoginCommand.CanExecute);
        Assert.AreEqual(0, bridge.ListMcpServersCallCount, "An authoritative Worker ambiguity is retained without attempting to overwrite it with a UI name match.");
    }

    [TestMethod]
    public async Task ChatViewModel_StatusNotificationMarksDuplicateIdentitylessRowsAmbiguous()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-duplicate-mcp-notification"));

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-duplicate",
                    State = InteractionAuthState.ReauthenticationRequired,
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-duplicate",
                    State = InteractionAuthState.ReauthenticationRequired,
                },
            ],
        });

        McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
        Assert.AreEqual(1, rows.Length, "The presentation coalesces duplicate name/thread notifications into one visible action row.");
        Assert.IsTrue(rows[0].IsRegistrationAmbiguous,
            "SetInteractionAuthStatus notification updates must keep an identity-less same-name row ambiguous.");
        Assert.IsFalse(rows[0].LoginCommand.CanExecute,
            "A Worker status notification without a registration identity cannot enable a name-only action.");
    }

    [TestMethod]
    public async Task ChatViewModel_IgnoresStaleAuthSnapshotsWithoutDroppingNewMcpRows()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-snapshot-order"));
        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            SnapshotRevision = 10, IsLocal = true, IsSupported = true,
            State = InteractionAuthState.ReauthenticationRequired,
        });
        bridge.LoginGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            SnapshotRevision = 30, IsLocal = true, IsSupported = true,
            State = InteractionAuthState.LoginPending,
        });
        await RunCommandAsync(vm.LoginGatewayOAuthCommand);

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            SnapshotRevision = 25, IsLocal = true, IsSupported = true,
            State = InteractionAuthState.Failed,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs", DisplayServerName = "docs", HasRegistrationIdentity = true,
                    EnvironmentId = "env-a", State = InteractionAuthState.Authenticated,
                },
            ],
        });
        Assert.AreEqual(InteractionAuthState.LoginPending, vm.InteractionAuthStatus!.State);
        Assert.AreEqual(InteractionAuthState.Authenticated, vm.InteractionAuthStatus.McpServers.Single().State);

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            SnapshotRevision = 20, IsLocal = true, IsSupported = true,
            State = InteractionAuthState.Failed,
        });
        Assert.AreEqual(InteractionAuthState.LoginPending, vm.InteractionAuthStatus.State);
        Assert.AreEqual(InteractionAuthState.Authenticated, vm.InteractionAuthStatus.McpServers.Single().State);
    }

    [TestMethod]
    public async Task ChatViewModel_GatewayLoginResultPreservesExistingMcpIdentityAndAmbiguity()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-gateway-login-mcp-rows"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-original" };
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.ReauthenticationRequired,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-original",
                    HasRegistrationIdentity = true, EnvironmentId = "environment-private", DisplayEnvironmentId = "safe-env",
                    State = InteractionAuthState.ReauthenticationRequired,
                },
                new McpServerAuthStatus
                {
                    ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-original",
                    IsRegistrationAmbiguous = true, State = InteractionAuthState.ReauthenticationRequired,
                },
            ],
        });
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);
        McpServerAuthPresentationViewModel[] before = vm.InteractionAuthStatus!.McpServers.ToArray();
        bridge.StartMcpOAuthLoginHandler = (request, _) => Task.FromResult(new McpOAuthLoginStatus
        {
            OperationId = "mcp-operation-pending",
            ServerName = request.ServerName,
            DisplayServerName = "[REDACTED]",
            ThreadId = request.ThreadId,
            HasRegistrationIdentity = request.HasRegistrationIdentity,
            EnvironmentId = request.EnvironmentId,
            DisplayEnvironmentId = "safe-env",
            State = InteractionAuthState.LoginPending,
            Message = "MCP login is pending.",
        });
        await RunCommandAsync(before[0].LoginCommand);
        Assert.IsTrue(before[0].CanDismiss, "The active MCP operation should retain its dismiss action before a gateway refresh.");
        Assert.AreEqual(2, vm.InteractionAuthStatus!.McpServers.Count,
            "A login result must not coalesce an already ambiguous same-name row into a resolved environment row.");
        bridge.LoginGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.LoginPending,
            Message = "Gateway login pending",
        });

        await RunCommandAsync(vm.LoginGatewayOAuthCommand);

        McpServerAuthPresentationViewModel[] after = vm.InteractionAuthStatus!.McpServers.ToArray();
        Assert.AreEqual(2, after.Length);
        Assert.AreSame(before[0], after[0], "Gateway status refresh must update gateway fields without rebuilding MCP rows.");
        Assert.IsTrue(after[0].CanDismiss, "Gateway refresh must preserve the operation ID and dismiss action for LoginPending MCP rows.");
        Assert.AreEqual("thread-original", after[0].ThreadId);
        Assert.AreEqual("environment-private", after[0].EnvironmentId);
        Assert.IsTrue(after[0].HasRegistrationIdentity);
        Assert.IsFalse(after[0].IsRegistrationAmbiguous);
        Assert.AreEqual("thread-original", after[1].ThreadId);
        Assert.IsTrue(after[1].IsRegistrationAmbiguous);
        Assert.IsFalse(after[1].LoginCommand.CanExecute);
        Assert.AreEqual(before[0].EnvironmentId, after[0].EnvironmentId, "Gateway result must retain MCP routing state.");
        Assert.IsFalse(after.SelectMany(row => new[] { row.ServerName, row.StatusText, row.OriginDisplay })
            .Any(value => value.Contains("docs-private", StringComparison.Ordinal)
                || value.Contains("environment-private", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_ReadGatewayOAuth_DoesNotMarkResolvedSameNameRegistrationAmbiguous()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-same-name-hydration"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = true,
            McpServers =
            [
                new McpServerAuthStatus { ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-1", State = InteractionAuthState.ReauthenticationRequired },
                new McpServerAuthStatus
                {
                    ServerName = "docs-private", DisplayServerName = "[REDACTED]", ThreadId = "thread-1", HasRegistrationIdentity = true,
                    EnvironmentId = "private-env-a", DisplayEnvironmentId = "safe-a", State = InteractionAuthState.ReauthenticationRequired,
                },
            ],
        });
        bridge.ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
        {
            Servers =
            [
                new McpServerStatusInfo { Name = "docs-private", HasRegistrationIdentity = true, EnvironmentId = "private-env-a", DisplayEnvironmentId = "safe-a" },
                new McpServerStatusInfo { Name = "docs-private", HasRegistrationIdentity = true, EnvironmentId = "private-env-b", DisplayEnvironmentId = "safe-b" },
            ],
        });

        await RunCommandAsync(vm.ReadGatewayOAuthCommand);

        McpServerAuthPresentationViewModel[] rows = vm.InteractionAuthStatus!.McpServers.ToArray();
        McpServerAuthPresentationViewModel resolved = rows.Single(row => row.EnvironmentId == "private-env-a");
        McpServerAuthPresentationViewModel unresolved = rows.Single(row => !row.HasRegistrationIdentity);
        Assert.IsFalse(resolved.ServerName.Contains("docs-private", StringComparison.Ordinal));
        Assert.IsFalse(resolved.ServerName.Contains("private-env-a", StringComparison.Ordinal));
        Assert.IsTrue(resolved.ServerName.Contains("[REDACTED]", StringComparison.Ordinal));
        Assert.IsFalse(resolved.IsRegistrationAmbiguous, "Hydration of a same-name unresolved row must not disable an already-resolved environment row.");
        Assert.IsTrue(resolved.LoginCommand.CanExecute, "The selected conversation's resolved registration remains actionable.");
        Assert.IsTrue(unresolved.IsRegistrationAmbiguous);
        Assert.IsFalse(unresolved.LoginCommand.CanExecute);
        Assert.IsFalse(rows.SelectMany(row => new[] { row.ServerName, row.StatusText, row.OriginDisplay })
            .Any(value => value.Contains("docs-private", StringComparison.Ordinal)
                || value.Contains("private-env-a", StringComparison.Ordinal)
                || value.Contains("private-env-b", StringComparison.Ordinal)),
            "All visible row properties must omit both raw identities and diagnostic environment values.");
    }

    [TestMethod]
    public async Task ChatViewModel_LegacyLoginResponseAfterThreadSwitchUpdatesOnlyOriginalServerRow()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-legacy-thread-switch"));
        vm.SelectedThread = new ThreadSummary { Id = "thread-original" };
        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            McpEnvironmentIdentityEnabled = false,
            McpServers =
            [
                new McpServerAuthStatus { ServerName = "docs", DisplayServerName = "docs", ThreadId = "thread-original", State = InteractionAuthState.ReauthenticationRequired },
                new McpServerAuthStatus { ServerName = "docs", DisplayServerName = "docs", ThreadId = "thread-other", State = InteractionAuthState.ReauthenticationRequired },
            ],
        });
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);

        var started = new TaskCompletionSource<StartMcpOAuthLoginRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<McpOAuthLoginStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? openedActionId = null;
        bridge.OpenAuthorizationUrlHandler = (request, _) =>
        {
            openedActionId = request.ActionId;
            return Task.CompletedTask;
        };
#pragma warning disable VSTHRD003 // The test-controlled response represents the pending login RPC.
        bridge.StartMcpOAuthLoginHandler = (request, _) =>
        {
            started.TrySetResult(request);
            return response.Task;
        };
#pragma warning restore VSTHRD003
        McpServerAuthPresentationViewModel original = vm.InteractionAuthStatus!.McpServers.Single(row => row.ThreadId == "thread-original");
        Assert.IsTrue(original.LoginCommand.CanExecute, "The selected legacy authentication row should allow login.");
        Task login = RunCommandAsync(original.LoginCommand);
#pragma warning disable VSTHRD003 // This signal is completed by the pending login RPC started by the command.
        StartMcpOAuthLoginRequest request = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003
        Assert.AreEqual("thread-original", request.ThreadId);

        vm.SelectedThread = new ThreadSummary { Id = "thread-other" };
        response.TrySetResult(new McpOAuthLoginStatus
        {
            OperationId = "legacy-operation",
            ServerName = "docs",
            DisplayServerName = "docs",
            ThreadId = null,
            State = InteractionAuthState.LoginPending,
            OpenAuthorizationActionId = "legacy-action",
        });
#pragma warning disable VSTHRD003 // This task represents the login command started above.
        await login.WaitAsync(TimeSpan.FromSeconds(2));
#pragma warning restore VSTHRD003

        Assert.IsFalse(original.CanOpenAuthorization, "The original conversation is no longer selected.");
        vm.SelectedThread = new ThreadSummary { Id = "thread-original" };
        Assert.IsTrue(original.CanOpenAuthorization);
        await RunCommandAsync(original.OpenAuthorizationCommand);
        Assert.AreEqual("legacy-action", openedActionId, "The login result must pass the action ID installed by the VM to the worker bridge.");
        McpServerAuthPresentationViewModel other = vm.InteractionAuthStatus!.McpServers.Single(row => row.ThreadId == "thread-other");
        Assert.AreEqual(InteractionAuthState.ReauthenticationRequired, other.State);
        Assert.IsFalse(other.CanOpenAuthorization, "A legacy response without thread identity must not update another thread's same-name row.");
    }

    [TestMethod]
    public async Task ChatViewModel_AuthenticationDetails_CheckHideAndRecheckPreservesPendingActions()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus owner = ReadyOwnerStatus(1, "auth-owner-1");
        await bridge.PublishStateAsync(owner);

        bridge.ReadGatewayOAuthHandler = (_, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.Checking,
            Message = "Gateway check completed.",
            McpServers =
            [
                new McpServerAuthStatus
                {
                    ServerName = "docs",
                    State = InteractionAuthState.ReauthenticationRequired,
                    Message = "Sign in is required.",
                    OpenAuthorizationActionId = "auth-action-1",
                },
            ],
        });

        Assert.IsFalse(vm.IsInteractionAuthStatusExpanded, "Authentication details must start collapsed.");
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);

        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded);
        Assert.IsNotNull(vm.InteractionAuthStatus);
        Assert.AreEqual("docs", vm.InteractionAuthStatus!.McpServers.Single().ServerName);
        Assert.IsTrue(vm.InteractionAuthStatus.McpServers.Single().CanOpenAuthorization);

        // The MCP details toggle writes the expansion state through its two-way binding.
        vm.IsInteractionAuthStatusExpanded = false;
        Assert.IsTrue(vm.ReadGatewayOAuthCommand.CanExecute,
            "Check status must remain available when the details are hidden.");
        Assert.IsNotNull(vm.InteractionAuthStatus, "Hiding details must retain the authentication presentation.");
        Assert.IsTrue(vm.InteractionAuthStatus!.McpServers.Single().CanOpenAuthorization,
            "Hiding details must preserve pending authorization actions.");
        Assert.IsTrue(vm.InteractionAuthStatus.HasPendingMcpAuthAction,
            "The compact area must be able to signal the hidden MCP actions.");

        vm.IsInteractionAuthStatusExpanded = true;
        Assert.AreEqual(1, bridge.ReadGatewayOAuthCallCount, "Showing details through the toggle must not issue a read.");
        vm.IsInteractionAuthStatusExpanded = false;

        await RunCommandAsync(vm.ReadGatewayOAuthCommand);
        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded, "Check status must reopen the MCP details.");
        Assert.AreEqual(2, bridge.ReadGatewayOAuthCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_AuthenticationDetails_InFlightReadAndNotificationsDoNotUndoHide()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        WorkerStatus owner = ReadyOwnerStatus(1, "auth-owner-1");
        await bridge.PublishStateAsync(owner);
        var readCompletion = new TaskCompletionSource<InteractionAuthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake intentionally holds this Gateway read until the test hides the details.
        bridge.ReadGatewayOAuthHandler = (_, _) => readCompletion.Task;
#pragma warning restore VSTHRD003

        Task read = RunCommandAsync(vm.ReadGatewayOAuthCommand);
        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded, "An explicit Check status action expands immediately.");
        vm.IsInteractionAuthStatusExpanded = false;

        readCompletion.SetResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.Ready,
            Message = "Read completed after hide.",
        });
        await read;

        Assert.IsFalse(vm.IsInteractionAuthStatusExpanded, "A read response must not reopen details hidden while it was pending.");
        Assert.AreEqual("Read completed after hide.", vm.InteractionAuthStatus?.StatusText);

        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.ReauthenticationRequired,
            Message = "A background notification arrived.",
            McpServers =
            [new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired }],
        });

        Assert.IsFalse(vm.IsInteractionAuthStatusExpanded, "A current-owner notification must not undo Hide status.");
        Assert.AreEqual("A background notification arrived.", vm.InteractionAuthStatus?.StatusText);
        Assert.AreEqual("docs", vm.InteractionAuthStatus!.McpServers.Single().ServerName);
        Assert.IsTrue(vm.InteractionAuthStatus.HasPendingMcpAuthAction,
            "A notification that needs MCP sign-in must be signalled while the details stay hidden.");
    }

    [TestMethod]
    public async Task InteractionAuthPresentation_PendingMcpActionTracksServerUpdates()
    {
        var presentation = new InteractionAuthStatusPresentationViewModel(
            new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                State = InteractionAuthState.Ready,
                McpServers = [new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.Authenticated }],
            },
            new SafeMarkdownService(),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);
        var changedProperties = new List<string?>();
        presentation.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);
        Assert.IsFalse(presentation.HasPendingMcpAuthAction);

        McpServerAuthPresentationViewModel server = presentation.McpServers.Single();
        server.Update(new McpOAuthLoginStatus
        {
            OperationId = "login-operation",
            ServerName = "docs",
            State = InteractionAuthState.LoginPending,
        }, new SafeMarkdownService());
        Assert.IsTrue(presentation.HasPendingMcpAuthAction, "A per-server login update must refresh the compact signal.");
        Assert.IsTrue(changedProperties.Contains(nameof(presentation.HasPendingMcpAuthAction), StringComparer.Ordinal));

        await RunCommandAsync(server.DismissCommand);
        Assert.IsFalse(presentation.HasPendingMcpAuthAction, "Dismissing the last pending action must clear the compact signal.");

        presentation.Update(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.Ready,
            McpServers = [new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired }],
        });
        Assert.IsTrue(presentation.HasPendingMcpAuthAction);

        presentation.Update(new InteractionAuthStatus { IsLocal = true, IsSupported = true, State = InteractionAuthState.Ready });
        Assert.IsFalse(presentation.HasPendingMcpAuthAction, "Removing the server must clear the compact signal.");
        changedProperties.Clear();
        server.Update(new McpServerAuthStatus { ServerName = "docs", State = InteractionAuthState.ReauthenticationRequired }, new SafeMarkdownService());
        Assert.IsFalse(presentation.HasPendingMcpAuthAction, "A removed server must no longer drive the compact signal.");
        Assert.IsFalse(changedProperties.Contains(nameof(presentation.HasPendingMcpAuthAction), StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_AuthenticationDetails_OwnerResetCompactsAndRejectsStaleRead()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "auth-owner-1"));
        var readCompletion = new TaskCompletionSource<InteractionAuthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The fake intentionally holds this Gateway read until the owner changes.
        bridge.ReadGatewayOAuthHandler = (_, _) => readCompletion.Task;
#pragma warning restore VSTHRD003

        Task read = RunCommandAsync(vm.ReadGatewayOAuthCommand);
        Assert.IsTrue(vm.IsInteractionAuthStatusExpanded);

        await bridge.PublishStateAsync(ReadyOwnerStatus(2, "auth-owner-2"));
        Assert.IsFalse(vm.IsInteractionAuthStatusExpanded, "A new owner restores the compact presentation.");
        Assert.IsNull(vm.InteractionAuthStatus, "A new owner retires the previous owner's authentication state.");

        readCompletion.SetResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            State = InteractionAuthState.Ready,
            Message = "Stale owner response.",
        });
        await read;

        Assert.IsFalse(vm.IsInteractionAuthStatusExpanded);
        Assert.IsNull(vm.InteractionAuthStatus, "A stale read must not restore retired authentication state.");
    }

    [TestMethod]
    public void ChatToolWindowXaml_AuthenticationDetails_CanBeHiddenAndReopened()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement details = doc
            .Descendants(presentation + "ItemsControl")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding InteractionAuthStatus.McpServers}");
        XElement detailsScroll = details.Ancestors(presentation + "ScrollViewer").First();
        Assert.AreEqual("{Binding IsInteractionAuthStatusExpanded, Converter={StaticResource BoolToVis}}", detailsScroll.Attribute("Visibility")?.Value);

        XElement detailsToggle = doc
            .Descendants(presentation + "ToggleButton")
            .Single(element => element.Attribute("Content")?.Value == "MCP details");
        Assert.IsNull(detailsToggle.Attribute("Command"), "The two-way IsChecked binding is the single source of the expansion state.");
        Assert.AreEqual("{Binding IsInteractionAuthStatusExpanded, Mode=TwoWay}", detailsToggle.Attribute("IsChecked")?.Value);
        Assert.IsNull(detailsToggle.Attribute("Visibility"), "The details toggle must remain visible when collapsed.");
        Assert.AreEqual("Show or hide MCP server details", detailsToggle.Attribute("AutomationProperties.Name")?.Value);
        Assert.AreEqual("{StaticResource RoundToggleButtonStyle}", detailsToggle.Attribute("Style")?.Value);

        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement toggleStyle = doc
            .Descendants(presentation + "Style")
            .Single(element => element.Attribute(xaml + "Key")?.Value == "RoundToggleButtonStyle");
        Assert.AreEqual("{StaticResource RoundButtonStyle}", toggleStyle.Attribute("BasedOn")?.Value,
            "The toggle must share the round button template, including its disabled and hover states.");

        XElement pendingHint = doc
            .Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value?.StartsWith("MCP servers need attention", StringComparison.Ordinal) == true);
        string[] hintConditions = pendingHint
            .Descendants(presentation + "Condition")
            .Select(element => element.Attribute("Binding")?.Value + "=" + element.Attribute("Value")?.Value)
            .ToArray();
        Assert.AreEqual(2, hintConditions.Length, "The compact hint must appear only while pending MCP actions are hidden.");
        CollectionAssert.Contains(hintConditions, "{Binding InteractionAuthStatus.HasPendingMcpAuthAction}=True");
        CollectionAssert.Contains(hintConditions, "{Binding IsInteractionAuthStatusExpanded}=False");
        Assert.IsFalse(pendingHint.Ancestors().Contains(details), "The compact hint must stay outside the collapsible details.");

        XElement checkButton = doc.Descendants(presentation + "Button").Single(element =>
            element.Attribute("Content")?.Value == "Check status"
            && element.Attribute("Command")?.Value == "{Binding ReadGatewayOAuthCommand}");
        Assert.AreSame(detailsToggle.Parent, checkButton.Parent,
            "The stable details toggle and Check status must remain side by side.");
        Assert.IsFalse(
            checkButton.Ancestors().Any(element =>
                element.Attribute("Visibility")?.Value?.Contains("IsInteractionAuthStatusExpanded", StringComparison.Ordinal) == true),
            "Check status must not be hidden together with the collapsible MCP details.");
    }

    [TestMethod]
    public async Task UserInput_OtherAndCancelAreExplicitTypedResponses()
    {
        IReadOnlyDictionary<string, UserInputAnswer>? submittedAnswers = null;
        UserInputAction? submittedAction = null;
        var request = new UserInputRequest
        {
            RequestId = "question-other",
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "q1",
                    Header = "Choice",
                    Question = "Select a value",
                    IsOther = true,
                    Options = [new UserInputOption { OptionId = "known", Label = "Known choice" }],
                },
            ],
        };
        var vm = new UserInputViewModel(request, (_, answers, action) =>
        {
            submittedAnswers = answers;
            submittedAction = action;
            return Task.CompletedTask;
        }, new SafeMarkdownService());

        Assert.IsFalse(vm.CanSubmit);
        Assert.IsNull(submittedAnswers);
        vm.Questions[0].IsOtherSelected = true;
        vm.Questions[0].OtherText = "custom response";
        await RunCommandAsync(vm.SubmitCommand);

        Assert.AreEqual(UserInputAction.Submit, submittedAction);
        Assert.AreEqual(UserInputAnswerKind.Other, submittedAnswers!["q1"].Kind);
        Assert.AreEqual("custom response", submittedAnswers["q1"].Text);

        submittedAnswers = null;
        submittedAction = null;
        var cancelVm = new UserInputViewModel(request, (_, answers, action) =>
        {
            submittedAnswers = answers;
            submittedAction = action;
            return Task.CompletedTask;
        }, new SafeMarkdownService());
        await RunCommandAsync(cancelVm.CancelCommand);

        Assert.AreEqual(UserInputAction.Cancel, submittedAction);
        Assert.AreEqual(0, submittedAnswers!.Count);
        Assert.IsTrue(cancelVm.IsResolved);
    }

    private static ApprovalRequest MakeApprovalRequest(string requestId) => new()
    {
        RequestId = requestId,
        Risk = ApprovalRiskCategory.ReadOnly,
        DisplayText = "apply change",
        AvailableDecisions = AcceptDeclineCancel,
    };

    private static UserInputRequest MakeUserInputRequest(string requestId, string? threadId = null) => new()
    {
        RequestId = requestId,
        ThreadId = threadId ?? string.Empty,
        Questions =
        [
            new UserInputQuestion
            {
                Id = "q1",
                Header = "Direction",
                Question = "Which style?",
                Options = [new UserInputOption { Label = "Sharp", Description = "d1" }],
            },
        ],
    };

    [TestMethod]
    public void ChoicePromptParser_DetectsQuestionWithNumberedOptions()
    {
        string text = string.Join('\n',
            "次のどれで進めますか？",
            "1. **シャープな開発者ポートフォリオ**: 黒/白/赤",
            "2. クリエイティブ寄りポートフォリオ",
            "3. 企業/コンサル寄りポートフォリオ");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, request.Questions.Count);
        Assert.AreEqual(3, request.Questions[0].Options.Count);
        // Inline markdown is stripped from the echoed label.
        Assert.AreEqual("シャープな開発者ポートフォリオ: 黒/白/赤", request.Questions[0].Options[0].Label);
        Assert.IsTrue(request.Questions[0].Question.EndsWith('？'));
        Assert.IsTrue(request.RequestId.StartsWith("choice-", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ChoicePromptParser_DetectsJapaneseConfirmationQuestion()
    {
        string text = string.Join('\n',
            "既存プロジェクトに LICENSE がありませんでした。AGENTS.md の指示により、作業開始前に確認が必要です。",
            "MIT ライセンスで進めてよいですか？",
            "MIT 以外にする場合は、使用するライセンス名を指定してください。");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, request.Questions.Count);
        Assert.AreEqual("MIT ライセンスで進めてよいですか？", request.Questions[0].Question);
        Assert.AreEqual(2, request.Questions[0].Options.Count);
        Assert.AreEqual("Yes", request.Questions[0].Options[0].Label);
        Assert.AreEqual("No", request.Questions[0].Options[1].Label);
    }

    [TestMethod]
    [DataRow("Do you want me to continue?")]
    [DataRow("Do you want to apply the change?")]
    public void ChoicePromptParser_DetectsEnglishActionConfirmationQuestion(string text)
    {
        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, request.Questions.Count);
        Assert.AreEqual(text, request.Questions[0].Question);
        Assert.AreEqual(2, request.Questions[0].Options.Count);
        Assert.AreEqual("Yes", request.Questions[0].Options[0].Label);
        Assert.AreEqual("No", request.Questions[0].Options[1].Label);
    }

    [TestMethod]
    public void ChoicePromptParser_DetectsEmphasizedTerminalConfirmationQuestion()
    {
        string text = string.Join('\n',
            "依存制約が変わっていないことを再確認しました。更新済みの変更は保持し、ゴールを回答待ち（blocked）にしました。",
            string.Empty,
            "残りの最新版化には対象フレームワークの変更が必要です。ご提示のAGENTS.mdの範囲外変更の確認ルールに従い、**.NET 11 RC2への移行を進めてよいですか？**");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, request.Questions.Count);
        Assert.AreEqual("残りの最新版化には対象フレームワークの変更が必要です。ご提示のAGENTS.mdの範囲外変更の確認ルールに従い、.NET 11 RC2への移行を進めてよいですか？", request.Questions[0].Question);
        Assert.AreEqual("Yes", request.Questions[0].Options[0].Label);
        Assert.AreEqual("No", request.Questions[0].Options[1].Label);
    }

    [TestMethod]
    [DataRow("**Do you want me to continue?**", "Do you want me to continue?")]
    [DataRow("*Do you want me to continue?*", "Do you want me to continue?")]
    [DataRow("__Do you want me to continue?__", "Do you want me to continue?")]
    [DataRow("**この変更を進めてよいですか？**", "この変更を進めてよいですか？")]
    [DataRow("__この変更を進めてよいですか？__", "この変更を進めてよいですか？")]
    public void ChoicePromptParser_NormalizesEmphasisBeforeTerminalQuestionDetection(string rawQuestion, string expectedQuestion)
    {
        bool ok = ChoicePromptParser.TryParse(rawQuestion, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(expectedQuestion, request.Questions[0].Question);
        Assert.AreEqual(2, request.Questions[0].Options.Count);
    }

    [TestMethod]
    public void ChoicePromptParser_BareConfirmationInsideCodeFence_DoesNotTriggerConfirmationCard()
    {
        // Cleaning inline Markdown must not make a fenced code example match the confirmation fallback.
        string text = "```markdown\n**Do you want me to continue?**\n```";

        Assert.IsFalse(ChoicePromptParser.TryParse(text, out _));
    }

    [TestMethod]
    public void ChoicePromptParser_ProceedMentionOutsideQuestionLine_DoesNotTriggerConfirmationCard()
    {
        // "proceed" appears in an earlier sentence, but the actual question is open-ended (not
        // answerable with Yes/No). Only the extracted question line should be checked for
        // confirmation keywords, not the whole message.
        string text = string.Join('\n',
            "I'll proceed with the fix now that you've confirmed the plan.",
            "What time should the job run?");

        bool ok = ChoicePromptParser.TryParse(text, out _);

        Assert.IsFalse(ok);
    }

    [TestMethod]
    public void ChoicePromptParser_DoYouWantWithoutToClause_DoesNotTriggerConfirmationCard()
    {
        string text = string.Join('\n',
            "I can help with either approach.",
            "What do you want me to do?");

        bool ok = ChoicePromptParser.TryParse(text, out _);

        Assert.IsFalse(ok);
    }

    [TestMethod]
    public void ChoicePromptParser_DoYouWantMeToClause_TriggersConfirmationCard()
    {
        string text = "Do you want me to continue with this implementation?";

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(2, request.Questions[0].Options.Count);
        Assert.AreEqual("Yes", request.Questions[0].Options[0].Label);
        Assert.AreEqual("No", request.Questions[0].Options[1].Label);
    }

    [TestMethod]
    [DataRow("Here are the steps:\n1. Build\n2. Test\n3. Ship", DisplayName = "numbered list without a question")]
    [DataRow("Which one?\n1. Only one option", DisplayName = "question with a single option")]
    [DataRow("Just a sentence with no list?", DisplayName = "question without options")]
    [DataRow("What do you want me to do?", DisplayName = "open-ended do-you-want question")]
    [DataRow("Which option do you want me to use?", DisplayName = "embedded do-you-want question")]
    [DataRow("", DisplayName = "empty")]
    public void ChoicePromptParser_RejectsNonChoiceText(string text)
    {
        Assert.IsFalse(ChoicePromptParser.TryParse(text, out _));
    }

    [TestMethod]
    public void ChoicePromptParser_DetectsSeveralBulletedQuestions()
    {
        string text = string.Join('\n',
            "「黒」はどちらのイメージですか？（赤・青も明るい画面のアクセント色として選べます。）",
            "",
            "- 黒を基調にしたダークテーマ",
            "- 黒はアクセント色、背景は明るいまま",
            "",
            "選択したテーマは次回アクセス時にも維持しますか？",
            "",
            "- ブラウザーに保存して次回も維持（おすすめ）",
            "- 画面を開いている間だけ適用",
            "",
            "テーマ切替UIはどこに置きますか？",
            "",
            "- 全ページ共通のナビゲーション（おすすめ）",
            "- ホーム画面だけ");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(3, request.Questions.Count);
        Assert.AreEqual("「黒」はどちらのイメージですか？（赤・青も明るい画面のアクセント色として選べます。）", request.Questions[0].Question);
        Assert.AreEqual("黒はアクセント色、背景は明るいまま", request.Questions[0].Options[1].Label);
        Assert.AreEqual("選択したテーマは次回アクセス時にも維持しますか？", request.Questions[1].Question);
        Assert.AreEqual(2, request.Questions[1].Options.Count);
        Assert.AreEqual("全ページ共通のナビゲーション（おすすめ）", request.Questions[2].Options[0].Label);
        CollectionAssert.AllItemsAreUnique(request.Questions.Select(static question => question.Id).ToArray());
    }

    [TestMethod]
    public void ChoicePromptParser_DetectsNumberedQuestionsWithNestedOptions()
    {
        string text = string.Join('\n',
            "Before I start, please decide:",
            "1. **Which database should I use?**",
            "   - PostgreSQL",
            "   - SQLite",
            "2. Should the API require authentication?",
            "   1) Yes, with OAuth",
            "   2) No",
            "   3) Later");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(2, request.Questions.Count);
        Assert.AreEqual("Which database should I use?", request.Questions[0].Question);
        Assert.AreEqual("SQLite", request.Questions[0].Options[1].Label);
        Assert.AreEqual(3, request.Questions[1].Options.Count);
    }

    [TestMethod]
    public void ChoicePromptParser_IgnoresQuestionsWithoutTwoOptions()
    {
        string text = string.Join('\n',
            "Which color do you prefer?",
            "- Red",
            "- Blue",
            "Anything else to add?",
            "",
            "Which layout?",
            "- Grid");

        bool ok = ChoicePromptParser.TryParse(text, out UserInputRequest request);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, request.Questions.Count);
        Assert.AreEqual("choice", request.Questions[0].Id);
        Assert.AreEqual("Which color do you prefer?", request.Questions[0].Question);
    }

    [TestMethod]
    [DataRow("仕様を決めるため、次の3点を確認中です。\n\n- 黒は、画面全体を暗くするテーマか、明るい画面のアクセント色か\n- 選択をブラウザーに保存するか\n\n回答をもとに実装計画をまとめます。", DisplayName = "bullets after a statement")]
    [DataRow("Why did the build fail?\nThe test runner exited early.\n- Missing SDK\n- Wrong path", DisplayName = "prose between the question and the bullets")]
    public void ChoicePromptParser_RejectsBulletsNotDirectlyUnderAQuestion(string text)
    {
        Assert.IsFalse(ChoicePromptParser.TryParse(text, out _));
    }

    [TestMethod]
    public async Task ChatViewModel_MultiQuestionProsePrompt_SendsEachAnswerInOneReply()
    {
        var bridge = new FakeWorkerBridge();
        var sentTexts = new List<string>();
        bridge.StartTurnHandler = (request, _) =>
        {
            sentTexts.Add(request.Text);
            return Task.FromResult($"multi-question-turn-{sentTexts.Count}");
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-multi-question" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-multi-question" };
        await RunCommandAsync(vm.JoinThreadCommand);
        await AwaitApprovalOperationsAsync(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "thread-multi-question",
            TurnId = "agent-turn",
            ItemId = "agent-questions",
            Text = "Which theme?\n- Dark\n- Light\n\nWhere should the switch go?\n- Navigation bar\n- Home page only",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-multi-question",
            TurnId = "agent-turn",
            ItemId = "agent-questions",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Which theme?\n- Dark\n- Light\n\nWhere should the switch go?\n- Navigation bar\n- Home page only",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-multi-question",
            TurnId = "agent-turn",
        });

        UserInputViewModel card = vm.ActiveUserInput ?? throw new AssertFailedException("A multi-question card should be shown.");
        Assert.IsTrue(card.IsSynthetic);
        Assert.IsTrue(card.IsMultiStep);
        card.Questions[0].Options[0].IsSelected = true;
        card.Questions[1].Options[1].IsSelected = true;
        await RunCommandAsync(card.SubmitCommand);

        Assert.AreEqual(1, sentTexts.Count);
        Assert.AreEqual("Which theme?\n- Dark\n\nWhere should the switch go?\n- Home page only", sentTexts[0]);
        Assert.IsFalse(vm.HasActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_ProseQuestionsInEarlierTurnMessage_ShowCardWhenTurnEndsWithStatusText()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseAgentMessageAsync(vm, "agent-questions", "「黒」はどちらのイメージですか？（補足）\n\n- ダークテーマ\n- アクセント色\n\nテーマ切替UIはどこに置きますか？\n\n- 全ページ共通\n- ホーム画面だけ");
        await RaiseAgentMessageAsync(vm, "agent-status", "選択UIの場所と黒テーマの意味について回答を待っています。");
        await RaiseAgentMessageAsync(vm, "agent-final", "仕様を決めるため、次の2点を確認中です。\n\n- 黒の意味\n- 切替UIの場所\n\n回答をもとに実装計画をまとめます。");
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, TurnId = "test-turn" });

        UserInputViewModel card = vm.ActiveUserInput ?? throw new AssertFailedException("The earlier question message should produce a card.");
        Assert.IsTrue(card.IsSynthetic);
        Assert.AreEqual(2, card.Questions.Count);
        Assert.AreEqual("テーマ切替UIはどこに置きますか？", card.Questions[1].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_LastMessageChoiceWinsOverEarlierProseQuestions()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseAgentMessageAsync(vm, "agent-early", "Which database?\n- PostgreSQL\n- SQLite");
        await RaiseAgentMessageAsync(vm, "agent-last", "Which deployment target?\n1. Azure\n2. On-premises\n3. Both");
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, TurnId = "test-turn" });

        Assert.IsNotNull(vm.ActiveUserInput);
        Assert.AreEqual(1, vm.ActiveUserInput!.Questions.Count);
        Assert.AreEqual("Which deployment target?", vm.ActiveUserInput.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_EarlierConfirmationQuestionWithoutOptions_DoesNotShowCard()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseAgentMessageAsync(vm, "agent-early", "MIT ライセンスで進めてよいですか？");
        await RaiseAgentMessageAsync(vm, "agent-last", "MIT ライセンスで作成しました。");
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, TurnId = "test-turn" });

        Assert.IsFalse(vm.HasActiveUserInput, "A settled confirmation question in an earlier message must not produce a card.");
    }

    private static async Task RaiseAgentMessageAsync(ChatViewModel vm, string itemId, string text)
    {
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = text,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = text,
        });
    }

    [TestMethod]
    public void ChoicePromptParser_OptionQuestionsOnly_RejectsLooseNumberedListAfterQuestion()
    {
        string text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";

        Assert.IsTrue(ChoicePromptParser.TryParse(text, out _), "The last message keeps the loose numbered-list fallback.");
        Assert.IsFalse(ChoicePromptParser.TryParseOptionQuestions(text, out _), "Earlier messages require options directly under the question.");
    }

    [TestMethod]
    public async Task ChatViewModel_ProseQuestionsSixteenMessagesBeforeTheLast_StillShowCard()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseAgentMessageAsync(vm, "agent-question", "Which database?\n- PostgreSQL\n- SQLite");
        for (int i = 0; i < 15; i++)
        {
            await RaiseAgentMessageAsync(vm, $"agent-status-{i}", "Still waiting for your answer.");
        }

        await RaiseAgentMessageAsync(vm, "agent-final", "I will continue after your answer.");
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, TurnId = "test-turn" });

        Assert.IsNotNull(vm.ActiveUserInput, "The question is the sixteenth message before the last one.");
        Assert.AreEqual("Which database?", vm.ActiveUserInput!.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_ProseConfirmationPrompt_ShowsCardWithoutExperimentalApi()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        ExtensionSettings settings = GetSettings(vm);
        settings.ExperimentalApiEnabled = false;

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        string question = string.Join('\n',
                "既存プロジェクトに LICENSE がありませんでした。",
                "MIT ライセンスで進めてよいですか？",
                "MIT 以外にする場合は、使用するライセンス名を指定してください。");
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "license-question",
            IsAgentMessage = true,
            Text = question,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "license-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = question,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, TurnId = "test-turn" });

        Assert.IsTrue(vm.HasActiveUserInput);
        Assert.IsNotNull(vm.ActiveUserInput);
        Assert.IsTrue(vm.ActiveUserInput!.IsSynthetic);
        Assert.AreEqual(2, vm.ActiveUserInput.Questions[0].Options.Count);
        Assert.AreEqual("Yes", vm.ActiveUserInput.Questions[0].Options[0].DisplayLabel);
        Assert.AreEqual("No", vm.ActiveUserInput.Questions[0].Options[1].DisplayLabel);
    }

    [TestMethod]
    public async Task ChatViewModel_GoalBlockedMarkdownConfirmation_ShowsOneCardAndSendsOnlyAfterSubmit()
    {
        using GoalConfirmationFixture fixture = await CreateGoalConfirmationFixtureAsync();

        await fixture.PublishFinalQuestionAsync();
        Assert.IsFalse(fixture.ViewModel.HasActiveUserInput, "A Goal confirmation must wait until the turn completion event.");
        Assert.AreEqual(0, fixture.StartTurnCallCount, "Rendering the question must not submit an answer automatically.");

        await fixture.CompleteTurnAsync();

        Assert.IsNotNull(fixture.Card);
        Assert.IsTrue(fixture.Card!.IsSynthetic);
        Assert.AreEqual(1, fixture.ViewModel.PendingInteractions.Count(card => card.UserInput is not null));
        Assert.AreEqual("残りの最新版化には対象フレームワークの変更が必要です。ご提示のAGENTS.mdの範囲外変更の確認ルールに従い、.NET 11 RC2への移行を進めてよいですか？", fixture.Card.Questions[0].Question);
        Assert.AreEqual(2, fixture.Card.Questions[0].Options.Count);
        Assert.AreEqual("Yes", fixture.Card.Questions[0].Options[0].DisplayLabel);
        Assert.AreEqual("No", fixture.Card.Questions[0].Options[1].DisplayLabel);
        Assert.AreEqual(0, fixture.StartTurnCallCount, "Displaying the card must not send a response.");

        fixture.SelectYes();
        Assert.AreEqual(0, fixture.StartTurnCallCount, "Selecting an option alone must not send a response.");

        await fixture.SubmitAsync();

        Assert.AreEqual(1, fixture.StartTurnCallCount);
        Assert.AreEqual("Yes", fixture.LastStartTurnRequest!.Text);
        Assert.IsFalse(fixture.ViewModel.HasActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_GoalConfirmationFromPreviousOwner_CannotSubmitAfterOwnerChanges()
    {
        using GoalConfirmationFixture fixture = await CreateGoalConfirmationFixtureAsync();
        await fixture.PublishFinalQuestionAsync();
        await fixture.CompleteTurnAsync();
        Assert.IsNotNull(fixture.Card);
        fixture.SelectYes();

        await fixture.ChangeOwnerAsync();
        await fixture.SubmitAsync();

        Assert.AreEqual(0, fixture.StartTurnCallCount, "A card created by a previous owner must not send a response.");
    }

    // Shared with the visual regression harness so it can capture the same Goal flow before
    // TurnCompleted, after the card appears, and after the user explicitly submits Yes.
    private static async Task<GoalConfirmationFixture> CreateGoalConfirmationFixtureAsync()
    {
        const string threadId = "thread-goal-confirmation";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        var viewModel = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }));
        var thread = new ThreadSummary { Id = threadId };
        viewModel.Threads.Add(thread);
        WorkerStatus ready = OwnerStatus("goal-confirmation-owner", 1, 1);
        ready.ThreadId = threadId;
        await bridge.PublishStateAsync(ready);
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "goal-test-owner" };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        viewModel.SelectedThread = thread;
        await RunCommandAsync(viewModel.JoinThreadCommand);
        await AwaitApprovalOperationsAsync(viewModel);
        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent
        {
            ThreadId = threadId,
            Goal = ActiveGoal(threadId),
        });

        return new GoalConfirmationFixture(bridge, viewModel, threadId, "goal-confirmation-turn");
    }

    [TestMethod]
    public void SafeMarkdown_RemovesHtmlAnsiAndControlCharacters()
    {
        var service = new SafeMarkdownService();

        // Contains HTML tag, ANSI escape sequences, and a control character.
        string input = "<script>bad()</script> **safe** \x1b[31mred\x1b[0m \x00";
        string text = service.ToSafeText(input);

        Assert.IsFalse(text.Contains("<script>", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains('\x1b'));
        Assert.IsFalse(text.Contains('\x00'));
        Assert.IsTrue(text.Contains("safe", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_LiteralTextRemovesControlsWithoutChangingMarkdownOrHtmlCharacters()
    {
        string text = SafeMarkdownService.ToSafeLiteralText("**literal** <b>value</b>\x1b[31m\x00");

        Assert.AreEqual("**literal** <b>value</b>", text);
    }

    [TestMethod]
    public void SafeMarkdown_JapaneseSoftBreak_NoSpaceBetweenCharacters()
    {
        var service = new SafeMarkdownService();

        string text = service.ToSafeText("こんにちは\n今日は良い天気ですね");

        Assert.IsFalse(text.Contains("こんにちは 今日は", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_LatinSoftBreak_PreservesWordBoundary()
    {
        var service = new SafeMarkdownService();

        string text = service.ToSafeText("Hello\nworld");

        Assert.IsTrue(text.Contains("Hello", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("world", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_DoubleParagraphBreak_PreservesSeparation()
    {
        var service = new SafeMarkdownService();

        string text = service.ToSafeText("First paragraph\n\nSecond paragraph");

        Assert.IsTrue(text.Contains("First paragraph", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("Second paragraph", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains('\n'));
    }

    [TestMethod]
    public void SafeMarkdown_FencedCodeBlock_PreservesInternalNewlines()
    {
        var service = new SafeMarkdownService();

        string text = service.ToSafeText("Intro\n\n```\nfoo()\nbar()\n```\n\nOutro");

        Assert.IsTrue(text.Contains("foo()\nbar()", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_MixedCjkAndLatin_PreservesBoundarySpace()
    {
        var service = new SafeMarkdownService();

        string text = service.ToSafeText("API の 使い方");

        Assert.IsTrue(text.Contains("API の", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("の使い方", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_PreservesMarkdownStructure()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(string.Join('\n',
            "# Heading",
            "",
            "Intro **bold** text",
            "",
            "- First",
            "- Second",
            "",
            "```csharp",
            "Console.WriteLine(\"hi\");",
            "Next();",
            "```",
            "",
            "---"));

        Assert.IsTrue(blocks.Any(block => block.IsHeading && block.IsH1 && block.Text == "Heading"));
        Assert.IsTrue(blocks.Any(block => block.IsParagraph && block.Text == "Intro bold text"));
        Assert.AreEqual(2, blocks.Count(block => block.IsListItem));
        ChatBlockViewModel code = blocks.Single(block => block.IsCodeBlock);
        Assert.AreEqual("csharp", code.Language);
        Assert.IsTrue(code.Code.Contains("Console.WriteLine", StringComparison.Ordinal));
        Assert.IsTrue(code.Code.Contains('\n'));
        Assert.IsTrue(blocks.Any(block => block.IsSeparator));
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_RemovesHtmlAnsiAndControlCharacters()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks("<script>bad()</script> **safe** \x1b[31mred\x1b[0m \x00");

        string combined = string.Concat(blocks.Select(block => block.Text + block.Code));
        Assert.IsFalse(combined.Contains("<script>", StringComparison.Ordinal));
        Assert.IsFalse(combined.Contains('\x1b'));
        Assert.IsFalse(combined.Contains('\x00'));
        Assert.IsTrue(combined.Contains("safe", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_FencedCode_PreservesAngleBrackets()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks("```csharp\nList<int> values = [];\n```");

        ChatBlockViewModel code = blocks.Single(block => block.IsCodeBlock);
        Assert.AreEqual("List<int> values = [];", code.Code);
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_StripsHtmlTagsFromHeadingParagraphAndList()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(string.Join('\n',
            "# Heading <script>alert(1)</script>",
            "",
            "Paragraph with <b>bold</b> and <i>markup</i>",
            "",
            "- item <span>one</span>"));

        ChatBlockViewModel heading = blocks.Single(block => block.IsHeading);
        ChatBlockViewModel paragraph = blocks.Single(block => block.IsParagraph);
        ChatBlockViewModel listItem = blocks.Single(block => block.IsListItem);

        Assert.AreEqual("Heading alert(1)", heading.Text);
        Assert.AreEqual("Paragraph with bold and markup", paragraph.Text);
        Assert.AreEqual("• item one", listItem.Text);
        Assert.IsFalse(string.Concat(blocks.Select(block => block.Text)).Contains('<'));
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_FencedCodeLanguage_UsesOnlyFirstInfoToken()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks("```csharp hl_lines=\"1\"\nConsole.WriteLine(\"hi\");\n```");

        ChatBlockViewModel code = blocks.Single(block => block.IsCodeBlock);
        Assert.AreEqual("csharp", code.Language);
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_OrderedList_NumbersItems()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(string.Join('\n',
            "1. First step",
            "2. Second step",
            "3. Third step"));

        ChatBlockViewModel[] listItems = blocks.Where(block => block.IsListItem).ToArray();
        Assert.AreEqual(3, listItems.Length);
        Assert.AreEqual("1. First step", listItems[0].Text);
        Assert.AreEqual("2. Second step", listItems[1].Text);
        Assert.AreEqual("3. Third step", listItems[2].Text);
        Assert.IsFalse(listItems.Any(block => block.IsNestedListItem || block.IsDeeplyNestedListItem));
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_NestedList_SetsIndentFlags()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(string.Join('\n',
            "- Top",
            "  - Middle",
            "    - Deep"));

        ChatBlockViewModel top = blocks.Single(block => block.Text == "• Top");
        ChatBlockViewModel middle = blocks.Single(block => block.Text == "• Middle");
        ChatBlockViewModel deep = blocks.Single(block => block.Text == "• Deep");
        Assert.IsFalse(top.IsNestedListItem);
        Assert.IsFalse(top.IsDeeplyNestedListItem);
        Assert.IsTrue(middle.IsNestedListItem);
        Assert.IsFalse(middle.IsDeeplyNestedListItem);
        Assert.IsFalse(deep.IsNestedListItem);
        Assert.IsTrue(deep.IsDeeplyNestedListItem);
    }

    [TestMethod]
    public void SafeMarkdown_ToBlocks_OrderedList_HonorsStartNumber()
    {
        var service = new SafeMarkdownService();

        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(string.Join('\n',
            "4. Fourth",
            "5. Fifth"));

        ChatBlockViewModel[] listItems = blocks.Where(block => block.IsListItem).ToArray();
        Assert.AreEqual(2, listItems.Length);
        Assert.AreEqual("4. Fourth", listItems[0].Text);
        Assert.AreEqual("5. Fifth", listItems[1].Text);
    }

    [TestMethod]
    public void ApprovalViewModel_AvailableDecisions_ControlButtonVisibility()
    {
        var request = new ApprovalRequest
        {
            RequestId = "req-2",
            Risk = ApprovalRiskCategory.ReadOnly,
            DisplayText = "read file",
            AvailableDecisions = AcceptCancel,
        };
        var vm = new ApprovalViewModel(request, (_, _, _) => Task.CompletedTask, new SafeMarkdownService());

        Assert.IsTrue(vm.ShowAccept);
        Assert.IsFalse(vm.ShowAcceptForTurn);
        Assert.IsFalse(vm.ShowAcceptForThread);
        Assert.IsFalse(vm.ShowAcceptForSession);
        Assert.IsFalse(vm.ShowDecline);
        Assert.IsTrue(vm.ShowCancel);
    }

    [TestMethod]
    public void ApprovalViewModel_HumanCommandShowsOrganizationCheckpointAndOnlyOneTimeActions()
    {
        var request = new ApprovalRequest
        {
            RequestId = "human-approval",
            IsHumanCommand = true,
            DisplayText = "dotnet build",
            Reason = "Required by organization policy",
            AvailableDecisions = [ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel],
        };

        var vm = new ApprovalViewModel(request, (_, _, _) => Task.CompletedTask, new SafeMarkdownService());

        bool isJapanese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
        Assert.AreEqual(isJapanese ? "組織ポリシーによる承認が必要です" : "Approval required by your organization", vm.Title);
        Assert.AreEqual(isJapanese ? "承認" : "Approve", vm.ApproveLabel);
        Assert.IsTrue(vm.ShowAccept);
        Assert.IsFalse(vm.ShowAcceptForSession);
        Assert.IsFalse(vm.ShowAcceptForTurn);
        Assert.IsFalse(vm.ShowAcceptForThread);
        Assert.IsTrue(vm.ShowDecline);
        Assert.IsTrue(vm.ShowCancel);
    }

    [TestMethod]
    public void ApprovalViewModel_NetworkApproval_ParsesHostAndPort()
    {
        var request = new ApprovalRequest
        {
            RequestId = "req-3",
            Risk = ApprovalRiskCategory.Network,
            RiskKey = "network:api.example.com:443",
            DisplayText = "api.example.com",
            AvailableDecisions = AcceptDecline,
        };
        var vm = new ApprovalViewModel(request, (_, _, _) => Task.CompletedTask, new SafeMarkdownService());

        Assert.IsTrue(vm.IsNetworkApproval);
        Assert.AreEqual("api.example.com", vm.NetworkHost);
        Assert.AreEqual("443", vm.NetworkPort);
    }

    [TestMethod]
    public void ApprovalViewModel_PolicyBlocked_NoButtonsAvailable()
    {
        var request = new ApprovalRequest
        {
            RequestId = "req-4",
            Risk = ApprovalRiskCategory.Destructive,
            DisplayText = "rm -rf /",
            IsPolicyBlocked = true,
            PolicyBlockReason = "Destructive commands are blocked by policy.",
            AvailableDecisions = NoDecisions,
        };
        var vm = new ApprovalViewModel(request, (_, _, _) => Task.CompletedTask, new SafeMarkdownService());

        Assert.IsFalse(vm.ShowAccept);
        Assert.IsFalse(vm.ShowAcceptForSession);
        Assert.IsFalse(vm.ShowDecline);
        Assert.IsFalse(vm.ShowCancel);
        Assert.IsFalse(vm.CanResolve);
    }

    [TestMethod]
    public async Task ChatViewModel_ApprovalDecision_AppendsResultOnlyTranscriptLine()
    {
        // Copilot Chat parity (issue #25): after the user decides, the approval card goes away
        // (worker echo) and the transcript keeps a single sanitized result line.
        using var vm = new ChatViewModel();
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(new ApprovalRequest
        {
            RequestId = "req-decision",
            Risk = ApprovalRiskCategory.Destructive,
            DisplayText = "git reset --hard",
            AvailableDecisions = AcceptDeclineCancel,
        })])!;

        vm.AppendDecisionResultItem(vm.BuildDecisionSummary("req-decision", ApprovalDecision.Accept));

        ChatItemViewModel result = vm.Items.Single(item => item.Role == "Decision");
        Assert.AreEqual(ConversationEventKind.ItemCompleted, result.Kind);
        Assert.IsTrue(result.Text.Contains("Accepted", StringComparison.Ordinal));
        Assert.IsTrue(result.Text.Contains("git reset --hard", StringComparison.Ordinal));
        Assert.IsFalse(result.UsesBlockRendering);
    }

    [TestMethod]
    public void ChatViewModel_UnknownApprovalId_AppendsDecisionWithoutDisplayText()
    {
        using var vm = new ChatViewModel();

        vm.AppendDecisionResultItem(vm.BuildDecisionSummary("missing-request", ApprovalDecision.Decline));

        ChatItemViewModel result = vm.Items.Single(item => item.Role == "Decision");
        Assert.AreEqual("Declined", result.Text.Trim());
    }

    [TestMethod]
    public void ChatViewModel_UserInputResult_AppendsSanitizedSelection()
    {
        using var vm = new ChatViewModel();
        var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal)
        {
            ["q1"] = new() { Kind = UserInputAnswerKind.FreeText, Text = "<b>Sharp</b> \x1b[31mstyle\x1b[0m" },
        };

        vm.AppendUserInputResultItem(answers);

        ChatItemViewModel result = vm.Items.Single(item => item.Role == "Decision");
        Assert.AreEqual("Response submitted", result.Text);
    }

    [TestMethod]
    public void ChatViewModel_UserInputResult_NoSelection_AppendsNothing()
    {
        using var vm = new ChatViewModel();

        vm.AppendUserInputResultItem(new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal));

        Assert.AreEqual(0, vm.Items.Count);
    }

    [TestMethod]
    [DataRow(ApprovalDecision.Accept, "Accepted")]
    [DataRow(ApprovalDecision.AcceptForTurn, "Accepted for turn")]
    [DataRow(ApprovalDecision.AcceptForThread, "Accepted for thread")]
    [DataRow(ApprovalDecision.AcceptForSession, "Accepted for session")]
    [DataRow(ApprovalDecision.Decline, "Declined")]
    [DataRow(ApprovalDecision.Cancel, "Cancelled")]
    public void ChatViewModel_DescribeDecision_MapsEveryDecision(ApprovalDecision decision, string expected)
    {
        Assert.AreEqual(expected, ChatViewModel.DescribeDecision(decision));
    }

    [TestMethod]
    public async Task ChatViewModel_ApprovalRpcFailure_DoesNotAppendTranscriptLine()
    {
        var bridge = new FakeWorkerBridge { ResolveApprovalException = new InvalidOperationException("disconnected") };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(new ApprovalRequest
        {
            RequestId = "req-fail",
            Risk = ApprovalRiskCategory.Destructive,
            DisplayText = "git reset --hard",
            AvailableDecisions = AcceptDeclineCancel,
        })])!;

        MethodInfo resolve = typeof(ChatViewModel).GetMethod(
            "ResolveApprovalAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)resolve.Invoke(vm, ["req-fail", ApprovalDecision.Accept, null, CaptureOwnerSnapshot(vm)])!;

        Assert.IsFalse(vm.Items.Any(item => item.Role == "Decision"));
        Assert.IsTrue(vm.Items.Any(item => item.IsDeliveryUnknown));
        StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");
    }

    [TestMethod]
    public async Task ChatViewModel_UserInputDefiniteNotDispatchedFailureRestoresQuestionCard()
    {
        Exception[] definiteFailures =
        {
            new StreamJsonRpc.RemoteInvocationException(
                "Rejected before dispatch.", WorkerErrorCodes.PreDispatchRejected, errorData: null!),
            new WorkerRpcUnavailableException(),
        };
        foreach (Exception failure in definiteFailures)
        {
            var bridge = new FakeWorkerBridge { ResolveUserInputException = failure };
            using var vm = new ChatViewModel(bridge, autoConnect: false);
            MethodInfo requested = typeof(ChatViewModel).GetMethod(
                "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("req-pre-dispatch"))])!;
            UserInputViewModel question = vm.ActiveUserInput!;
            var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal)
            {
                ["q1"] = new() { Kind = UserInputAnswerKind.FreeText, Text = "Yes" },
            };

            await (Task)typeof(ChatViewModel).GetMethod(
                "ResolveUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(vm, ["req-pre-dispatch", answers, UserInputAction.Submit, CaptureOwnerSnapshot(vm), question.ThreadId, question])!;

            Assert.AreSame(question, vm.ActiveUserInput, "A definite pre-dispatch failure keeps the answer available for retry.");
            Assert.IsFalse(question.IsResolved);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ApprovalRpcSuccess_AppendsTranscriptLineAfterResolve()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(new ApprovalRequest
        {
            RequestId = "req-ok",
            Risk = ApprovalRiskCategory.Destructive,
            DisplayText = "git push --force",
            AvailableDecisions = AcceptDeclineCancel,
        })])!;

        MethodInfo resolve = typeof(ChatViewModel).GetMethod(
            "ResolveApprovalAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)resolve.Invoke(vm, ["req-ok", ApprovalDecision.Accept, null, CaptureOwnerSnapshot(vm)])!;

        ChatItemViewModel result = vm.Items.Single(item => item.Role == "Decision");
        Assert.IsTrue(result.Text.Contains("Accepted", StringComparison.Ordinal));
        Assert.IsTrue(result.Text.Contains("git push --force", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_UserInputRpcFailure_DoesNotAppendTranscriptLine()
    {
        var bridge = new FakeWorkerBridge { ResolveUserInputException = new InvalidOperationException("disconnected") };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("req-1"))])!;
        UserInputViewModel question = vm.ActiveUserInput!;

        var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal)
        {
            ["q1"] = new() { Kind = UserInputAnswerKind.FreeText, Text = "Yes" },
        };
        await (Task)typeof(ChatViewModel).GetMethod(
            "ResolveUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, ["req-1", answers, UserInputAction.Submit, CaptureOwnerSnapshot(vm), question.ThreadId, question])!;

        Assert.IsFalse(vm.Items.Any(item => item.Role == "Decision"));
        Assert.IsTrue(vm.Items.Any(item => item.IsDeliveryUnknown));
        StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");
        Assert.IsNull(vm.ActiveUserInput, "An unknown resolve must not leave a resubmittable server request card.");
        Assert.IsTrue(question.IsResolved);
    }

    [TestMethod]
    public async Task ChatViewModel_UserInputRpcSuccess_AppendsTranscriptLineAfterResolve()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("req-1"))])!;
        UserInputViewModel question = vm.ActiveUserInput!;

        var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal)
        {
            ["q1"] = new() { Kind = UserInputAnswerKind.FreeText, Text = "Yes" },
        };
        await (Task)typeof(ChatViewModel).GetMethod(
            "ResolveUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, ["req-1", answers, UserInputAction.Submit, CaptureOwnerSnapshot(vm), question.ThreadId, question])!;

        ChatItemViewModel result = vm.Items.Single(item => item.Role == "Decision");
        Assert.AreEqual("Response submitted", result.Text);
    }

    [TestMethod]
    public void ChatItemViewModel_ReasoningItem_StartsCollapsed()
    {
        var item = new ChatItemViewModel("Reasoning", "some reasoning text", ConversationEventKind.ReasoningSummaryDelta);

        Assert.IsTrue(item.IsCollapsed);
        Assert.IsTrue(item.IsReasoningItem);
        Assert.IsFalse(item.IsCommandItem);
        Assert.AreEqual("▶ Reasoning", item.CollapseButtonText);
    }

    [TestMethod]
    public async Task ChatItemViewModel_ToggleCollapse_ChangesState()
    {
        var item = new ChatItemViewModel("Reasoning", "text", ConversationEventKind.ReasoningSummaryDelta);
        Assert.IsTrue(item.IsCollapsed);

        item.ToggleCollapseCommand.Execute(null);
        await Task.Delay(50);

        Assert.IsFalse(item.IsCollapsed);
        Assert.AreEqual("▼ Reasoning", item.CollapseButtonText);
    }

    [TestMethod]
    public void ChatItemViewModel_ParsePlanSteps_ExtractsStepTitles()
    {
        string json = """{"steps":[{"title":"Step 1"},{"title":"Step 2"},{"title":"Step 3"}]}""";
        IReadOnlyList<string> steps = ChatItemViewModel.ParsePlanSteps(json);

        Assert.AreEqual(3, steps.Count);
        Assert.AreEqual("Step 1", steps[0]);
        Assert.AreEqual("Step 3", steps[2]);
    }

    [TestMethod]
    public void ChatItemViewModel_ParsePlanSteps_ReturnEmptyOnMalformed()
    {
        IReadOnlyList<string> steps = ChatItemViewModel.ParsePlanSteps("not-json");
        Assert.AreEqual(0, steps.Count);
    }

    [TestMethod]
    public void ChatItemViewModel_UpdatePlanSteps_PrefixesBullet()
    {
        var item = new ChatItemViewModel("Plan", string.Empty, ConversationEventKind.PlanUpdated);
        item.UpdatePlanSteps(["Do A", "Do B"]);

        Assert.AreEqual(2, item.PlanSteps.Count);
        Assert.IsTrue(item.PlanSteps[0].StartsWith('•'));
    }

    [TestMethod]
    public async Task ChatViewModel_PlanDeltaWithErrorReasonKeepsPlanContent()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanDelta,
            ItemId = "error-reason-plan-item",
            TurnId = "error-reason-plan-turn",
            ErrorReason = "rateLimitExceeded",
            PlanDelta = new TurnPlanDeltaEvent
            {
                ThreadId = "test-thread",
                TurnId = "error-reason-plan-turn",
                ItemId = "error-reason-plan-item",
                Text = "Draft plan",
            },
        });

        ChatItemViewModel plan = vm.Items.Single(item => item.ItemId == "error-reason-plan-item");
        Assert.AreEqual("Draft plan", plan.PlanDeltaText);
    }

    [TestMethod]
    public async Task ChatViewModel_FinalPlanReplacesProvisionalDeltaAndIgnoresLateDelta()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanDelta,
            ItemId = "plan-item",
            TurnId = "plan-turn",
            PlanDelta = new TurnPlanDeltaEvent
            {
                ThreadId = "test-thread",
                TurnId = "plan-turn",
                ItemId = "plan-item",
                Text = "Draft plan",
            },
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "plan-item",
            TurnId = "plan-turn",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "test-thread",
                TurnId = "plan-turn",
                IsComplete = true,
                Steps =
                [
                    new PlanStepInfo { StepId = "step-1", Text = "Final step", Status = "completed" },
                ],
            },
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanDelta,
            ItemId = "plan-item",
            TurnId = "plan-turn",
            PlanDelta = new TurnPlanDeltaEvent
            {
                ThreadId = "test-thread",
                TurnId = "plan-turn",
                ItemId = "plan-item",
                Text = "Late provisional text",
            },
        });

        ChatItemViewModel plan = vm.Items.Single(item => item.ItemId == "plan-item");
        Assert.IsTrue(plan.IsPlanComplete);
        Assert.AreEqual(string.Empty, plan.PlanDeltaText);
        Assert.AreEqual(1, plan.StructuredPlanSteps.Count);
        Assert.AreEqual("Final step", plan.StructuredPlanSteps[0].Text);
        Assert.AreEqual("completed", plan.StructuredPlanSteps[0].StatusText);
    }

    [TestMethod]
    public void ChatItemViewModel_CompletedPlanKeepsStepsAndShowsFinalText()
    {
        var markdown = new SafeMarkdownService();
        var item = new ChatItemViewModel("Plan", string.Empty, ConversationEventKind.PlanUpdated);
        item.SetPlanSnapshot(new TurnPlanSnapshot
        {
            ThreadId = "t", TurnId = "u",
            Steps = [new PlanStepInfo { StepId = "0", Text = "Step one", Status = "inProgress" }],
        }, markdown);

        item.SetPlanSnapshot(new TurnPlanSnapshot { ThreadId = "t", TurnId = "u", IsComplete = true }, markdown,
            finalText: "Final plan text");

        Assert.AreEqual(1, item.StructuredPlanSteps.Count);
        Assert.AreEqual("Final plan text", item.PlanDeltaText);
        Assert.IsTrue(item.IsPlanComplete);
    }

    [TestMethod]
    public async Task ChatViewModel_CompletedAgentTextIsNotRepeatedAsArtifactCard()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "agent-item",
            TurnId = "agent-turn",
            Text = "final answer",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "final answer" }],
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "agent-item");
        StringAssert.Contains(item.Text, "final answer");
        Assert.AreEqual(0, item.ArtifactParts.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_FallbackCompletionKeepsStreamedReasoningText()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "reasoning-item",
            TurnId = "reasoning-turn",
            Text = "streamed reasoning",
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "reasoning-item",
            TurnId = "reasoning-turn",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "The reasoning result is not supported for display." }],
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "reasoning-item");
        StringAssert.Contains(item.Text, "streamed reasoning");
        Assert.AreEqual(0, item.ArtifactParts.Count);
        Assert.IsTrue(item.IsHistoryCompleted);
    }

    [TestMethod]
    [DataRow(ConversationEventKind.Error)]
    [DataRow(ConversationEventKind.TurnCompleted)]
    public void ChatViewModel_ErrorReasonWithFallbackOnlyPartsBypassesArtifactHandling(ConversationEventKind kind)
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        var value = new ConversationEvent
        {
            Kind = kind,
            ItemId = "fallback-error-item",
            ErrorReason = "rateLimitExceeded",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "Unsupported diagnostic placeholder." }],
        };
        MethodInfo method = typeof(ChatViewModel).GetMethod("ApplyDailyUseEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;

        bool handledAsDailyUseArtifact = (bool)method.Invoke(vm, [value, Notification(value)])!;

        Assert.IsFalse(handledAsDailyUseArtifact, "Error details must continue to the conversation diagnostic path.");
        Assert.AreEqual(0, vm.Items.Count, "An error placeholder must not create a Result row.");
    }

    [TestMethod]
    public async Task ChatViewModel_FallbackCompletionWithErrorReasonCompletesStreamedItemAndKeepsArtifacts()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ThreadId = "fallback-error-thread",
            TurnId = "fallback-error-turn",
            ItemId = "fallback-error-streamed-item",
            Text = "streamed reasoning",
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "fallback-error-streamed-item");
        Assert.IsFalse(item.IsHistoryCompleted, "The streamed item should still be active before its fallback completion.");
        item.ArtifactParts.Add(new ArtifactPartPresentationViewModel(
            new ArtifactPart { Kind = ArtifactPartKind.File, DisplayName = "streamed-result.txt" },
            new SafeMarkdownService(),
            static (_, _) => Task.CompletedTask));

        var diagnosticLines = new List<string>();
        using (ExtensionDiagnostics.CaptureWrites(diagnosticLines.Add))
        {
            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = "fallback-error-thread",
                TurnId = "fallback-error-turn",
                ItemId = "fallback-error-streamed-item",
                ErrorReason = "rateLimitExceeded",
                Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "Unsupported completion details." }],
            });
        }

        Assert.IsTrue(diagnosticLines.Any(line =>
            line.Contains("[event] ItemCompleted", StringComparison.Ordinal)
            && line.Contains("reason=rateLimitExceeded", StringComparison.Ordinal)));
        Assert.IsTrue(item.IsHistoryCompleted);
        StringAssert.Contains(item.Text, "streamed reasoning");
        Assert.AreEqual(1, item.ArtifactParts.Count);
        Assert.AreEqual("streamed-result.txt", item.ArtifactParts[0].DisplayName);
    }

    [TestMethod]
    public async Task ChatViewModel_ErrorReasonWithMixedPartsRetainsSupportedArtifact()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "mixed-error-thread",
            TurnId = "mixed-error-turn",
            ItemId = "mixed-error-item",
            Text = "Visible result",
            ErrorReason = "rateLimitExceeded",
            Parts =
            [
                new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "Unsupported live item details." },
                new ArtifactPart
                {
                    Kind = ArtifactPartKind.File,
                    DisplayName = "result.txt",
                    ActionId = "open-result",
                    AllowedActions = [ArtifactActionKind.Open],
                },
            ],
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "mixed-error-item");
        Assert.AreEqual(1, item.ArtifactParts.Count);
        Assert.AreEqual("File", item.ArtifactParts[0].KindText);
        Assert.AreEqual("result.txt", item.ArtifactParts[0].DisplayName);
        StringAssert.Contains(item.Text, "Visible result");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChatViewModel_FallbackOnlyCompletionWithoutStreamedTextDoesNotCreateResultCard(bool agentMessage)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Tier170 });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            IsAgentMessage = agentMessage,
            ThreadId = "fallback-only-live-thread",
            TurnId = "fallback-only-live-turn",
            ItemId = "fallback-only-live-item",
            Parts = [new ArtifactPart
            {
                Kind = ArtifactPartKind.Fallback,
                Text = "The reasoning result is not supported for display.",
            }],
        });

        Assert.IsFalse(vm.Items.Any(item => item.ItemId == "fallback-only-live-item"),
            "A fallback-only completion without streamed text must not leave an empty row.");
    }

    [TestMethod]
    public async Task ChatViewModel_FallbackCompletionRemovesWhitespaceOnlyRow()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "empty-reasoning",
            Text = "   ",
        });
        Assert.IsTrue(vm.Items.Any(item => item.ItemId == "empty-reasoning"));
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "empty-reasoning",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback }],
        });
        Assert.IsFalse(vm.Items.Any(item => item.ItemId == "empty-reasoning"));
    }

    [TestMethod]
    public async Task ChatViewModel_FallbackHistoryCompletesStreamedRowWithoutReplacingText()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (request, _) => Task.FromResult(request.Cursor is null
                ? new ThreadItemsPage { Items = [HistoryItem("newest")], NextCursor = "older" }
                : new ThreadItemsPage
                {
                    Items = [new ThreadHistoryItem
                    {
                        Id = "streamed",
                        TurnId = "turn",
                        Type = "reasoning",
                        Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback }],
                    }],
                }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Tier170 });
        vm.SelectedThread = new ThreadSummary { Id = "fallback-merge" };
        await WaitForAsync(() => vm.CanLoadOlderHistory);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "streamed",
            TurnId = "turn",
            Text = "Visible reasoning",
        });

        await RunCommandAsync(vm.LoadOlderHistoryCommand);
        ChatItemViewModel row = vm.Items.Single(item => item.ItemId == "streamed");
        Assert.IsNotNull(row.HistoryKey);
        Assert.IsTrue(row.IsHistoryCompleted);
        StringAssert.Contains(row.Text, "Visible reasoning");
        Assert.AreEqual(0, row.ArtifactParts.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_LiveFallbackPartIsHiddenWhenSupportedArtifactIsPresent()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "mixed-live-thread",
            TurnId = "mixed-live-turn",
            ItemId = "mixed-live-item",
            Text = "Visible result",
            Parts =
            [
                new ArtifactPart
                {
                    Kind = ArtifactPartKind.Fallback,
                    Text = "Unsupported live item details.",
                },
                new ArtifactPart
                {
                    Kind = ArtifactPartKind.File,
                    DisplayName = "result.txt",
                    ActionId = "open-result",
                    AllowedActions = [ArtifactActionKind.Open],
                },
            ],
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "mixed-live-item");
        Assert.AreEqual(1, item.ArtifactParts.Count);
        StringAssert.Contains(item.Text, "Visible result");
        Assert.AreEqual("File", item.ArtifactParts[0].KindText);
        Assert.AreEqual("result.txt", item.ArtifactParts[0].DisplayName);
    }

    [TestMethod]
    public async Task ChatViewModel_HistoryFallbackOnlyRowIsOmittedAndSupportedArtifactRemains()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        Id = "fallback-only-history-item",
                        TurnId = "fallback-history-turn",
                        Type = "reasoning",
                        Parts = [new ArtifactPart
                        {
                            Kind = ArtifactPartKind.Fallback,
                            Text = "The reasoning result is not supported for display.",
                        }],
                    },
                    new ThreadHistoryItem
                    {
                        Id = "mixed-history-item",
                        TurnId = "fallback-history-turn",
                        Type = "artifact",
                        Text = "Saved result",
                        Parts =
                        [
                            new ArtifactPart
                            {
                                Kind = ArtifactPartKind.Fallback,
                                Text = "Unsupported historical item details.",
                            },
                            new ArtifactPart
                            {
                                Kind = ArtifactPartKind.Image,
                                DisplayName = "history-result.png",
                            },
                        ],
                    },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = "fallback-history-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == "mixed-history-item")
            && vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        Assert.IsFalse(vm.Items.Any(item => item.ItemId == "fallback-only-history-item"),
            "A fallback-only history entry without text must not leave an empty Result row.");
        ChatItemViewModel mixed = vm.Items.Single(item => item.ItemId == "mixed-history-item");
        Assert.AreEqual(1, mixed.ArtifactParts.Count);
        StringAssert.Contains(mixed.Text, "Saved result");
        Assert.AreEqual("Image", mixed.ArtifactParts[0].KindText);
        Assert.AreEqual("history-result.png", mixed.ArtifactParts[0].DisplayName);
    }

    [TestMethod]
    public void ChatItemViewModel_AppendPlanDeltaClipsAtUtf8LimitWithoutSplittingSurrogates()
    {
        var markdown = new SafeMarkdownService();
        var item = new ChatItemViewModel("Plan", string.Empty, ConversationEventKind.PlanUpdated);
        item.AppendPlanDelta("ab", 5, markdown);
        item.AppendPlanDelta("😀c", 5, markdown);

        Assert.AreEqual("ab", item.PlanDeltaText);
        Assert.IsTrue(item.PlanWasTruncated);

        item.AppendPlanDelta("é", 5, markdown);
        Assert.AreEqual("abé", item.PlanDeltaText);
    }

    [TestMethod]
    public async Task ChatViewModel_TypedArtifactCompletionCreatesAndReplacesOneItem()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        foreach (ConversationEventKind kind in new[] { ConversationEventKind.ItemStarted, ConversationEventKind.ItemCompleted })
        {
            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = kind, ItemId = "artifact-item", TurnId = "artifact-turn",
                Parts = [new ArtifactPart { Kind = ArtifactPartKind.File, DisplayName = "result.txt",
                    ActionId = "opaque-action", AllowedActions = [ArtifactActionKind.Open, ArtifactActionKind.Reveal] }],
            });
        }
        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "artifact-item");
        Assert.AreEqual(1, item.ArtifactParts.Count);
        Assert.IsTrue(item.ArtifactParts[0].CanOpen);
        Assert.IsFalse(item.ArtifactParts[0].CanPreview);
        Assert.IsTrue(item.IsHistoryCompleted);
    }

    [TestMethod]
    public void ChatViewModel_KnownSavedAttachmentUsesOwnerBoundFileActions()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        MethodInfo merge = typeof(ChatViewModel).GetMethod("MergeAttachment", BindingFlags.Instance | BindingFlags.NonPublic)!;
        merge.Invoke(vm, [new ThreadAttachmentMetadata
        {
            Id = "saved-file", AttachmentType = "relaycodex.file.v1", IdentityKey = "opaque-identity",
            IsKnownPayload = true, CanRemove = true, DisplayName = "result.png", MimeType = "image/png",
            ActionId = "opaque-preview", AllowedActions = [ArtifactActionKind.Preview, ArtifactActionKind.Open],
        }]);
        ThreadAttachmentPresentationViewModel saved = vm.ThreadAttachments.Single();
        Assert.IsNotNull(saved.FileActions);
        Assert.IsTrue(saved.FileActions.CanPreview);
        Assert.IsTrue(saved.FileActions.CanOpen);
        Assert.IsFalse(saved.FileActions.CanReveal);
        Assert.IsTrue(saved.CanRemove);
        Assert.IsFalse(saved.IsRemovalConfirmationOpen);
    }

    [TestMethod]
    public void ChatItemViewModel_CommandItem_KindFlags()
    {
        var item = new ChatItemViewModel("Command", "output", ConversationEventKind.CommandOutputDelta);

        Assert.IsTrue(item.IsCommandItem);
        Assert.IsFalse(item.IsReasoningItem);
        Assert.IsFalse(item.IsDiffItem);
        Assert.IsFalse(item.IsPlanItem);
        Assert.IsFalse(item.IsCollapsed);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("one line")]
    [DataRow("one\ntwo\nthree")]
    [DataRow("one\ntwo\nthree\n")]
    public void ChatItemViewModel_ShortCommandOutput_RemainsInline(string output)
    {
        var item = new ChatItemViewModel("Command", output, ConversationEventKind.CommandOutputDelta);

        Assert.IsFalse(item.IsCommandOutputCollapsible);
        Assert.IsFalse(item.IsCommandOutputExpanded);
        Assert.AreEqual(output, item.Text);
    }

    [TestMethod]
    public void ChatItemViewModel_FourCommandLines_StartCollapsedWithThreeLinePreview()
    {
        var item = new ChatItemViewModel(
            "Command",
            "one\r\ntwo\r\nthree\r\nfour",
            ConversationEventKind.CommandOutputDelta);

        Assert.IsTrue(item.IsCommandOutputCollapsible);
        Assert.IsFalse(item.IsCommandOutputExpanded);
        Assert.AreEqual("one\r\ntwo\r\nthree", item.Text);
        Assert.AreEqual("Show 1 more line", item.CommandOutputExpansionLabel);
        Assert.AreEqual(4, item.BufferedCommandLineCount);
    }

    [TestMethod]
    public void ChatItemViewModel_CommandCrLfSplitAcrossDeltas_CountsOneLineBreak()
    {
        var item = new ChatItemViewModel("Command", "one\r", ConversationEventKind.CommandOutputDelta);

        item.AppendCommandOutput("\ntwo\r\nthree\r\nfour");

        Assert.AreEqual(4, item.BufferedCommandLineCount);
        Assert.AreEqual("one\r\ntwo\r\nthree", item.Text);
        Assert.AreEqual("Show 1 more line", item.CommandOutputExpansionLabel);
    }

    [TestMethod]
    public void ChatItemViewModel_LongSingleCommandLine_UsesBoundedPreview()
    {
        string output = new('x', ChatItemViewModel.CommandPreviewCharacterLimit + 17);
        var item = new ChatItemViewModel("Command", output, ConversationEventKind.CommandOutputDelta);

        Assert.IsTrue(item.IsCommandOutputCollapsible);
        Assert.AreEqual(ChatItemViewModel.CommandPreviewCharacterLimit, item.Text.Length);
        Assert.AreEqual("Show remaining buffered command output", item.CommandOutputExpansionLabel);
    }

    [TestMethod]
    public void ChatItemViewModel_CommandPreview_DoesNotSplitCrLfAtCharacterLimit()
    {
        string output = new string('x', ChatItemViewModel.CommandPreviewCharacterLimit - 1) + "\r\nremaining";
        var item = new ChatItemViewModel("Command", output, ConversationEventKind.CommandOutputDelta);

        Assert.IsTrue(item.IsCommandOutputCollapsible);
        Assert.AreEqual(ChatItemViewModel.CommandPreviewCharacterLimit - 1, item.Text.Length);
        Assert.IsFalse(item.Text.EndsWith('\r'));
    }

    [TestMethod]
    public void ChatItemViewModel_ExpandedCommandOutput_ProjectsFullBufferAndCanCollapseAgain()
    {
        const string output = "one\ntwo\nthree\nfour";
        var item = new ChatItemViewModel("Command", output, ConversationEventKind.CommandOutputDelta);

        item.IsCommandOutputExpanded = true;
        Assert.AreEqual(output, item.Text);
        Assert.AreEqual("Hide command output", item.CommandOutputExpansionLabel);
        Assert.AreEqual("Collapse command output", item.CommandOutputAutomationName);
        Assert.AreEqual(string.Empty, item.TruncationNotice);

        item.IsCommandOutputExpanded = false;
        Assert.AreEqual("one\ntwo\nthree", item.Text);
        Assert.AreEqual("Expand command output", item.CommandOutputAutomationName);
    }

    [TestMethod]
    public void ChatItemViewModel_CollapsedCommandOutput_DoesNotRepublishFullTextForHiddenDeltas()
    {
        var item = new ChatItemViewModel(
            "Command",
            "one\ntwo\nthree\nfour",
            ConversationEventKind.CommandOutputDelta);
        int textNotifications = 0;
        item.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatItemViewModel.Text))
            {
                textNotifications++;
            }
        };

        item.AppendCommandOutput("\nfive");
        item.AppendCommandOutput("\nsix");

        Assert.AreEqual(0, textNotifications);
        Assert.AreEqual("one\ntwo\nthree", item.Text);
        Assert.AreEqual("Show 3 more lines", item.CommandOutputExpansionLabel);
        Assert.AreEqual(27, item.BufferedCommandCharacterCount);
    }

    [TestMethod]
    public void ChatItemViewModel_CommandBuffer_IsBoundedAndUsesTruncationSafeLabels()
    {
        string output = new('x', ChatItemViewModel.CommandBufferCharacterLimit + 1);
        var item = new ChatItemViewModel("Command", output, ConversationEventKind.CommandOutputDelta);

        Assert.AreEqual(ChatItemViewModel.CommandBufferCharacterLimit, item.BufferedCommandCharacterCount);
        Assert.IsTrue(item.IsTruncated);
        Assert.AreEqual("Show buffered command output (truncated)", item.CommandOutputExpansionLabel);
        Assert.AreEqual("Command output was truncated to the buffered limit.", item.TruncationNotice);

        item.IsCommandOutputExpanded = true;
        Assert.AreEqual("Hide buffered command output (truncated)", item.CommandOutputExpansionLabel);
        Assert.AreEqual(ChatItemViewModel.CommandBufferCharacterLimit, item.Text.Length);
    }

    [TestMethod]
    public void ChatItemViewModel_CommandBuffer_IsNotPartOfRemoteUiContract()
    {
        FieldInfo? buffer = typeof(ChatItemViewModel).GetField(
            "commandOutputBuffer",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.IsNotNull(buffer);
        Assert.IsNull(buffer!.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsNotNull(typeof(ChatItemViewModel).GetProperty(nameof(ChatItemViewModel.Text))!
            .GetCustomAttribute<DataMemberAttribute>());
    }

    [TestMethod]
    public async Task ChatViewModel_AgentMessageDelta_MultipleChunks_NoArtificialNewlines()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-1",
            Text = "作る前に Product Design の",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-1",
            Text = "確認が必要です。",
        });

        string text = SingleConversationItem(vm, "agent-1", ConversationEventKind.AgentMessageDelta).Text.TrimEnd('\r', '\n');
        Assert.IsFalse(text.Contains('\n'));
        Assert.IsFalse(text.Contains('\r'));
        Assert.IsTrue(text.Contains("Product Design の確認", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170BuffersAgentDeltasUntilDisplayDecisionAndSuppressesLateDeltas()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });

        await VerifyAsync("normal", null, "private answer body");
        await VerifyAsync("show", new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show }, "private answer body");
        await VerifyAsync("hide", new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide, DisplayText = "The answer was replaced with a support message." }, "The answer was replaced with a support message.");
        await VerifyAsync("block", new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Block, DisplayText = "The answer was blocked by moderation." }, "The answer was blocked by moderation.");
        await VerifyAsync("invalid", new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Suppress, DisplayText = "This response was hidden because its display instructions could not be verified." }, "This response was hidden because its display instructions could not be verified.");
        await VerifyAsync(
            "null-display",
            new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide, DisplayText = null! },
            "This response was hidden because its display instructions could not be verified.",
            [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "private answer body" }]);

        async Task VerifyAsync(string id, AgentMessageDisplayDecision? decision, string expected, IReadOnlyList<ArtifactPart>? parts = null)
        {
            const string original = "private answer body";
            const string pendingDelta = "unapproved partial body";
            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = ConversationEventKind.AgentMessageDelta,
                ThreadId = "test-thread",
                TurnId = "turn-1",
                ItemId = id,
                IsAgentMessage = true,
                Text = pendingDelta,
            });
            Assert.IsFalse(vm.Items.Any(item => item.ItemId == id), "A 0.170+ agent delta must not create a transcript row.");

            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = "test-thread",
                TurnId = "turn-1",
                ItemId = id,
                IsAgentMessage = true,
                Text = original,
                Truncated = true,
                OverflowFile = "restricted-answer-overflow.txt",
                AgentMessageDisplayDecision = decision,
                Parts = parts ?? Array.Empty<ArtifactPart>(),
            });

            ChatItemViewModel item = vm.Items.Single(entry => entry.ItemId == id);
            string projected = decision is null ? expected : decision.GetDisplayText(original) ?? string.Empty;
            string safeExpected = new SafeMarkdownService().ToSafeTextAndBlocks(projected).Text;
            Assert.IsTrue(item.Text.Contains(safeExpected, StringComparison.Ordinal),
                $"The approved display for '{id}' did not contain the sanitized expected text. Actual: '{item.Text}' Expected: '{safeExpected}'");
            if (decision is { Mode: not AgentMessageDisplayMode.Show })
            {
                Assert.IsFalse(item.Text.Contains(original, StringComparison.Ordinal));
                Assert.AreEqual(0, item.ArtifactParts.Count, "A hidden live item must ignore parts that could contain its original body.");
                Assert.IsFalse(item.IsTruncated, "A restricted answer must not expose a temporary-file continuation.");
                Assert.IsNull(item.OverflowFile, "A restricted answer must not retain its temporary file path.");
            }

            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = ConversationEventKind.AgentMessageDelta,
                ThreadId = "test-thread",
                TurnId = "turn-1",
                ItemId = id,
                IsAgentMessage = true,
                Text = "late unapproved tail",
            });
            Assert.IsFalse(item.Text.Contains("late unapproved tail", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170TurnCompletionDropsUncompletedAgentBodyBeforeChoiceDetection()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string unapprovedPrompt = "Which deployment target?\n1. Azure\n2. On-premises";

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "test-thread",
            TurnId = "turn-1",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "test-thread",
            TurnId = "turn-1",
            ItemId = "pending-agent",
            IsAgentMessage = true,
            Text = unapprovedPrompt,
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains(unapprovedPrompt, StringComparison.Ordinal)));

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-1",
        });

        Assert.IsNull(vm.ActiveUserInput, "An incomplete 0.170+ assistant item must not synthesize a user-input prompt.");
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains(unapprovedPrompt, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170DuplicateAgentCompletionKeepsApprovedChoicePrompt()
    {
        var bridge = new FakeWorkerBridge();
        bool includeHistoryItem = false;
        ThreadHistoryItem historyItem = new()
        {
            Id = "completed-question",
            TurnId = "turn-duplicate",
            Type = "agentMessage",
            Text = "historical answer",
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
        };
        bridge.ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
        {
            Items = includeHistoryItem ? [historyItem] : [],
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string prompt = "Which deployment target?\n1. Azure\n2. On-premises";
        const string pendingPrompt = "Which database?\n1. PostgreSQL\n2. SQLite";
        const string duplicatePrompt = "Which database?\n1. PostgreSQL\n2. SQLite";
        var thread = new ThreadSummary { Id = "test-thread" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "test-thread",
            TurnId = "turn-duplicate",
            ItemId = "completed-question",
            IsAgentMessage = true,
            Text = pendingPrompt,
        });

        includeHistoryItem = true;
        MethodInfo refreshMethod = typeof(ChatViewModel).GetMethod("RefreshSelectedHistoryAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)refreshMethod.Invoke(vm, null)!;
        Assert.IsTrue(vm.Items.Any(item => item.ItemId == "completed-question" && item.IsHistoryCompleted));

        var completed = new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-duplicate",
            ItemId = "completed-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        };

        await RaiseConversationEventAsync(vm, completed);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-duplicate",
            ItemId = "completed-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = duplicatePrompt,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-duplicate",
        });

        Assert.IsNotNull(vm.ActiveUserInput, "A duplicate completion must not erase the approved body needed for choice detection.");
        Assert.AreEqual(1, vm.ActiveUserInput!.Questions.Count, "A duplicate completion must not append a second approved body.");
        Assert.AreEqual("Which deployment target?", vm.ActiveUserInput!.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170HistoryAndLiveDisplayDecisionsUseTheMostRestrictiveResult()
    {
        const string threadId = "thread-display-conflict";
        const string turnId = "turn-display-conflict";
        const string hiddenHistoryBody = "Which deployment target?\n1. Azure\n2. On-premises";
        const string hiddenLiveBody = "private live answer with a choice?\n1. Secret\n2. Public";
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        Id = "history-show",
                        TurnId = turnId,
                        Type = "agentMessage",
                        Text = hiddenHistoryBody,
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                    },
                    new ThreadHistoryItem
                    {
                        Id = "history-hide",
                        TurnId = turnId,
                        Type = "agentMessage",
                        Text = hiddenHistoryBody,
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                        {
                            Mode = AgentMessageDisplayMode.Hide,
                            DisplayText = "The earlier history decision remains in force.",
                        },
                    },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.Items.Count(item => item.IsHistoryCompleted) == 2);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "history-show",
            IsAgentMessage = true,
            Text = hiddenHistoryBody,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "history-show",
            IsAgentMessage = true,
            Text = hiddenHistoryBody,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Block,
                DisplayText = "The live completion was blocked.",
            },
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = hiddenHistoryBody }],
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "history-hide",
            IsAgentMessage = true,
            Text = hiddenLiveBody,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            CompletionStatus = TurnCompletionStatus.Completed,
        });

        ChatItemViewModel first = vm.Items.Single(item => item.ItemId == "history-show");
        ChatItemViewModel second = vm.Items.Single(item => item.ItemId == "history-hide");
        Assert.AreEqual("The live completion was blocked.", first.Text);
        Assert.AreEqual(0, first.ArtifactParts.Count, "A restrictive live decision also removes previously visible parts.");
        Assert.IsFalse(first.Text.Contains(hiddenHistoryBody, StringComparison.Ordinal));
        Assert.AreEqual("The earlier history decision remains in force.", second.Text);
        Assert.IsFalse(second.Text.Contains(hiddenLiveBody, StringComparison.Ordinal));
        Assert.IsNull(vm.ActiveUserInput, "Neither conflicting hidden body may reach choice-prompt detection.");
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170RestrictiveHistoryRefreshClearsPreviouslyApprovedChoiceText()
    {
        const string threadId = "thread-history-restricts-live";
        const string turnId = "turn-history-restricts-live";
        const string itemId = "answer-history-restricts-live";
        const string body = "Which deployment target?\n1. Azure\n2. On-premises";
        const string replacement = "The refreshed history decision hides this answer.";
        bool returnRestrictedHistory = false;
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items = returnRestrictedHistory
                    ?
                    [
                        new ThreadHistoryItem
                        {
                            Id = itemId,
                            TurnId = turnId,
                            Type = "agentMessage",
                            Text = body,
                            Parts = [new ArtifactPart { Kind = ArtifactPartKind.File, DisplayName = "sensitive-output.txt" }],
                            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                            {
                                Mode = AgentMessageDisplayMode.Hide,
                                DisplayText = replacement,
                            },
                        },
                    ]
                    : [],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = body,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.File, DisplayName = "sensitive-output.txt" }],
        });
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == itemId && item.Text == body));
        Assert.AreEqual(1, vm.Items.Single(item => item.ItemId == itemId).ArtifactParts.Count);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        Assert.IsTrue(vm.ActiveUserInput?.IsSynthetic, "The approved live question should create its choice card before history refresh.");

        returnRestrictedHistory = true;
        MethodInfo refreshMethod = typeof(ChatViewModel).GetMethod("RefreshSelectedHistoryAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find RefreshSelectedHistoryAsync.");
        await (Task)refreshMethod.Invoke(vm, null)!;
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == itemId && item.Text == replacement));
        await WaitForAsync(() => vm.Items.Single(item => item.ItemId == itemId).ArtifactParts.Count == 0);
        Assert.IsNull(vm.ActiveUserInput, "A restrictive history refresh must remove the choice card created from its earlier live body.");
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170RememberedRestrictionAppliesAfterTranscriptTrimAndHistoryReload()
    {
        const string threadId = "thread-restricted-reload";
        const string turnId = "turn-restricted-reload";
        const string itemId = "answer-restricted-reload";
        const string body = "Which deployment target?\n1. Azure\n2. On-premises";
        const string replacement = "This answer remains hidden after the transcript reloads.";
        bool returnShowHistory = false;
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items = returnShowHistory
                    ?
                    [
                        new ThreadHistoryItem
                        {
                            Id = itemId,
                            TurnId = turnId,
                            Type = "agentMessage",
                            Text = body,
                            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                        },
                    ]
                    : [],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = body,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Hide,
                DisplayText = replacement,
            },
        });
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == itemId && item.Text == replacement));

        for (int index = 0; index < 1_001; index++)
        {
            vm.Items.Add(new ChatItemViewModel("Codex", "history filler", ConversationEventKind.AgentMessageDelta));
        }

        MethodInfo trimHistory = typeof(ChatViewModel).GetMethod("TrimHistoryWindow", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find TrimHistoryWindow.");
        trimHistory.Invoke(vm, null);
        Assert.IsFalse(vm.Items.Any(item => item.ItemId == itemId));

        returnShowHistory = true;
        MethodInfo refreshMethod = typeof(ChatViewModel).GetMethod("RefreshSelectedHistoryAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find RefreshSelectedHistoryAsync.");
        await (Task)refreshMethod.Invoke(vm, null)!;
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == itemId && item.Text == replacement));

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = body,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsFalse(vm.Items.Any(item => item.ItemId == itemId && item.Text == body));
        Assert.IsNull(vm.ActiveUserInput, "A remembered restrictive decision must survive transcript trimming and suppress choice detection.");
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170HistoryRestrictionWithMissingItemIdIsScopedToItsTurn()
    {
        const string threadId = "thread-overflowed-display-scope";
        const string privateBody = "private answer from malformed history";
        const string replacement = "This response was hidden because its display instructions could not be verified.";
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        TurnId = "missing-item-turn",
                        Type = "agentMessage",
                        Text = privateBody,
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                        {
                            Mode = AgentMessageDisplayMode.Hide,
                            DisplayText = replacement,
                        },
                    },
                    new ThreadHistoryItem
                    {
                        Id = "same-turn-answer",
                        TurnId = "missing-item-turn",
                        Type = "agentMessage",
                        Text = privateBody,
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                    },
                    new ThreadHistoryItem
                    {
                        Id = "unrelated-answer",
                        TurnId = "unrelated-turn",
                        Type = "agentMessage",
                        Text = "An unrelated public answer.",
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                    },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;

        await WaitForAsync(() => vm.Items.Count(item => item.IsHistoryCompleted) == 3);

        ChatItemViewModel missingItemId = vm.Items.Single(item => item.TurnId == "missing-item-turn" && string.IsNullOrEmpty(item.ItemId));
        Assert.AreEqual(replacement, missingItemId.Text);
        ChatItemViewModel sameTurn = vm.Items.Single(item => item.ItemId == "same-turn-answer");
        Assert.AreEqual(replacement, sameTurn.Text);
        Assert.IsFalse(sameTurn.Text.Contains(privateBody, StringComparison.Ordinal));
        Assert.AreEqual(AgentMessageDisplayMode.Hide, sameTurn.AgentDisplayDecision?.Mode);
        ChatItemViewModel unrelated = vm.Items.Single(item => item.ItemId == "unrelated-answer");
        Assert.AreEqual("An unrelated public answer.", unrelated.Text);
        Assert.AreEqual(AgentMessageDisplayMode.Show, unrelated.AgentDisplayDecision?.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170StaleBridgeConnectionLossPreservesCurrentPendingChoiceUntilCompletion()
    {
        const string threadId = "test-thread";
        const string turnId = "turn-stale-loss";
        const string itemId = "pending-choice";
        const string prompt = "Which deployment target?\n1. Azure\n2. On-premises";
        var currentBridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage()),
        };
        var staleBridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(currentBridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus status = OwnerStatus("stale-loss-owner", 1, 1);
        status.FeatureTier = CodexFeatureTier.Tier170;
        status.ThreadId = threadId;
        await currentBridge.PublishStateAsync(status);
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        await currentBridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = prompt,
        });
        FieldInfo pendingRawField = typeof(ChatViewModel).GetField("pendingAgentRawKeys", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Could not find pendingAgentRawKeys.");
        var pendingRawKeys = (HashSet<string>)pendingRawField.GetValue(vm)!;
        Assert.AreEqual(1, pendingRawKeys.Count, "The current bridge delta should be retained pending its display decision.");

        MethodInfo lostMethod = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find HandleConnectionLostAsync.");
        await (Task)lostMethod.Invoke(vm, [staleBridge, WorkerRecoveryFailureKind.AuthenticationRejected])!;

        Assert.AreEqual(1, pendingRawKeys.Count, "A stale bridge loss must not clear the active bridge's pending raw text.");
        await currentBridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await currentBridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsTrue(vm.ActiveUserInput?.IsSynthetic == true);
        Assert.AreEqual("Which deployment target?", vm.ActiveUserInput!.Questions[0].Question);
        Assert.AreEqual(1, vm.PendingInteractions.Count(card => card.UserInput is not null));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170DuplicateCompletionAfterConsumedTurnAndReconnectDoesNotRecreateSyntheticPrompt()
    {
        const string threadId = "test-thread";
        const string turnId = "turn-consumed-choice";
        const string itemId = "completed-choice";
        const string prompt = "Which deployment target?\n1. Azure\n2. On-premises";
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage()),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus initialStatus = OwnerStatus("choice-owner", 1, 1);
        initialStatus.FeatureTier = CodexFeatureTier.Tier170;
        initialStatus.ThreadId = threadId;
        await bridge.PublishStateAsync(initialStatus);
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        ConversationEvent completed = new()
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        };
        await bridge.PublishConversationEventAsync(completed);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            CompletionStatus = TurnCompletionStatus.Completed,
        });

        UserInputViewModel firstPrompt = vm.ActiveUserInput
            ?? throw new AssertFailedException("The approved completed choice should produce one synthetic prompt.");
        Assert.IsTrue(firstPrompt.IsSynthetic);
        Assert.AreEqual(1, vm.PendingInteractions.Count(card => card.UserInput is not null));

        WorkerStatus reconnectedStatus = OwnerStatus("choice-owner", 1, 2);
        reconnectedStatus.FeatureTier = CodexFeatureTier.Tier170;
        reconnectedStatus.ThreadId = threadId;
        await bridge.PublishStateAsync(reconnectedStatus);
        await bridge.PublishConversationEventAsync(completed);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        // A reconnect can clear the selected thread while the history list is rebuilding. The
        // conversation-owned prompt remains pending and reappears when that thread is selected.
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.ActiveUserInput?.RequestId == firstPrompt.RequestId);

        Assert.AreEqual(firstPrompt.RequestId, vm.ActiveUserInput?.RequestId,
            "A replayed completion after reconnect must not replace the source conversation's prompt.");
        Assert.AreEqual(1, vm.PendingInteractions.Count(card => card.UserInput is not null));
    }

    [TestMethod]
    public void ChatViewModel_ConsumedAgentTurnLedgerEvictsOldestTurnAtBound()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        Type viewModelType = typeof(ChatViewModel);
        MethodInfo markConsumed = viewModelType.GetMethod("MarkAgentRawTurnConsumed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find MarkAgentRawTurnConsumed.");
        MethodInfo isConsumed = viewModelType.GetMethod("IsAgentRawTurnConsumed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find IsAgentRawTurnConsumed.");
        FieldInfo maximumField = viewModelType.GetField("MaximumConsumedAgentRawTurnKeys", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Could not find MaximumConsumedAgentRawTurnKeys.");
        int maximum = (int)maximumField.GetRawConstantValue()!;
        var firstTurn = new ConversationEvent { ThreadId = "ledger-thread", TurnId = "ledger-turn-0" };
        ConversationEvent latestTurn = firstTurn;

        for (int index = 0; index <= maximum; index++)
        {
            latestTurn = new ConversationEvent
            {
                ThreadId = "ledger-thread",
                TurnId = $"ledger-turn-{index}",
            };
            markConsumed.Invoke(vm, [latestTurn]);
        }

        FieldInfo ledgerField = viewModelType.GetField("consumedAgentRawTurnKeys", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find consumedAgentRawTurnKeys.");
        var ledger = (HashSet<string>)ledgerField.GetValue(vm)!;
        Assert.AreEqual(maximum, ledger.Count, "The consumed-turn replay ledger must remain bounded.");
        Assert.IsFalse((bool)isConsumed.Invoke(vm, [firstTurn])!, "The oldest turn should be evicted once the bound is exceeded.");
        Assert.IsTrue((bool)isConsumed.Invoke(vm, [latestTurn])!, "The newest turn should remain protected from replay.");
    }

    [TestMethod]
    public void ChatViewModel_ConsumedAgentTurnLedgerRequiresThreadAndTurnIds()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        Type viewModelType = typeof(ChatViewModel);
        MethodInfo markConsumed = viewModelType.GetMethod("MarkAgentRawTurnConsumed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find MarkAgentRawTurnConsumed.");
        MethodInfo isConsumed = viewModelType.GetMethod("IsAgentRawTurnConsumed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find IsAgentRawTurnConsumed.");
        FieldInfo ledgerField = viewModelType.GetField("consumedAgentRawTurnKeys", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find consumedAgentRawTurnKeys.");
        var ledger = (HashSet<string>)ledgerField.GetValue(vm)!;

        markConsumed.Invoke(vm, [new ConversationEvent { ThreadId = null, TurnId = "same-turn" }]);
        markConsumed.Invoke(vm, [new ConversationEvent { ThreadId = "same-thread", TurnId = null }]);

        Assert.AreEqual(0, ledger.Count, "An incomplete identity must not create a shared or ambiguous replay key.");
        var identifiedTurn = new ConversationEvent { ThreadId = "same-thread", TurnId = "same-turn" };
        Assert.IsFalse((bool)isConsumed.Invoke(vm, [identifiedTurn])!, "Missing IDs must not suppress an identified turn.");
        markConsumed.Invoke(vm, [identifiedTurn]);
        Assert.IsTrue((bool)isConsumed.Invoke(vm, [identifiedTurn])!);
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170ItemCompletionAfterTurnCompletedDisplaysApprovedTextWithoutChoicePrompt()
    {
        const string threadId = "late-completion-thread";
        const string turnId = "late-completion-turn";
        const string itemId = "late-completion-answer";
        const string prompt = "Which deployment target?\n1. Azure\n2. On-premises";
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage()),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus status = OwnerStatus("late-completion-owner", 1, 1);
        status.FeatureTier = CodexFeatureTier.Tier170;
        status.ThreadId = threadId;
        await bridge.PublishStateAsync(status);
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        await WaitForAsync(() => vm.HistoryStatusText.StartsWith("Read-only history", StringComparison.Ordinal));

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == itemId);
        Assert.IsTrue(item.Text.Contains(prompt, StringComparison.Ordinal), "An approved late completion remains visible in the transcript.");
        Assert.IsNull(vm.ActiveUserInput, "A turn completion has already consumed the choice-detection window.");
        Assert.AreEqual(0, vm.PendingInteractions.Count(card => card.UserInput is not null));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170EmptyShowCompletionSuppressesLateAgentDelta()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string lateBody = "late assistant body after empty completion";

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-empty-completion",
            ItemId = "empty-agent",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = string.Empty,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "test-thread",
            TurnId = "turn-empty-completion",
            ItemId = "empty-agent",
            IsAgentMessage = true,
            Text = lateBody,
        });

        Assert.IsFalse(vm.Items.Any(item => item.ItemId == "empty-agent"), "An empty approved completion without parts must not create an empty Codex row.");
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains(lateBody, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170CompletionWithoutItemIdFailsClosed()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string uncorrelatablePrompt = "Which deployment target?\n1. Azure\n2. On-premises";

        foreach (string? itemId in new string?[] { null, string.Empty })
        {
            await RaiseConversationEventAsync(vm, new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = "test-thread",
                TurnId = "turn-no-item-id",
                ItemId = itemId,
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                Text = uncorrelatablePrompt,
            });
        }

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-no-item-id",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains(uncorrelatablePrompt, StringComparison.Ordinal)));
        Assert.IsNull(vm.ActiveUserInput, "A completion without a stable item ID cannot authorize a transcript row or synthetic prompt.");

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-no-item-id",
            ItemId = "correlated-agent",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "A separately correlated answer.",
        });

        Assert.IsTrue(vm.Items.Any(item => item.ItemId == "correlated-agent" && item.Text.Contains("separately correlated answer", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170TruncatedAnswerShowsDisplayLimitNotice()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "truncated-answer-thread",
            TurnId = "truncated-answer-turn",
            ItemId = "truncated-answer",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Visible answer prefix",
            Truncated = true,
        });

        ChatItemViewModel answer = vm.Items.Single(item => item.ItemId == "truncated-answer");
        Assert.IsTrue(answer.TruncationNotice.Contains("response exceeded the display size limit", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_BaselineTruncatedAnswerKeepsTemporaryFileNotice()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "baseline-truncated-answer-thread",
            TurnId = "baseline-truncated-answer-turn",
            ItemId = "baseline-truncated-answer",
            IsAgentMessage = true,
            Text = "Visible answer prefix",
            Truncated = true,
            OverflowFile = "answer-overflow.txt",
        });

        ChatItemViewModel answer = vm.Items.Single(item => item.ItemId == "baseline-truncated-answer");
        Assert.AreEqual("Output truncated; additional output is stored in a temporary file.", answer.TruncationNotice);
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170HiddenChoicePromptDoesNotCreateSyntheticInput()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string privatePrompt = "Which deployment target?\n1. Azure\n2. On-premises";

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "test-thread",
            TurnId = "turn-hidden-choice",
            ItemId = "hidden-choice",
            IsAgentMessage = true,
            Text = privatePrompt,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-hidden-choice",
            ItemId = "hidden-choice",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Hide,
                DisplayText = "The answer was replaced with a support message.",
            },
            Text = privatePrompt,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-hidden-choice",
            ItemId = "hidden-choice",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = privatePrompt,
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-hidden-choice",
        });

        Assert.IsNull(vm.ActiveUserInput, "A non-Show body must not produce a synthetic choice prompt.");
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains(privatePrompt, StringComparison.Ordinal)));
        Assert.IsTrue(vm.Items.Any(item => item.Text.Contains("replaced with a support message", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownFutureFeatureTierBuffersAgentDeltasUntilCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = (CodexFeatureTier)999,
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "future-thread",
            TurnId = "turn-1",
            ItemId = "future-agent",
            IsAgentMessage = true,
            Text = "unapproved future-tier delta",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("unapproved future-tier delta", StringComparison.Ordinal)));

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "future-thread",
            TurnId = "turn-1",
            ItemId = "future-agent",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "approved future-tier completion",
        });

        ChatItemViewModel item = vm.Items.Single(entry => entry.ItemId == "future-agent");
        Assert.IsTrue(item.Text.Contains("approved future-tier completion", StringComparison.Ordinal));
        Assert.IsFalse(item.Text.Contains("unapproved future-tier delta", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier170ShowAgentMessageWithPartsOnlyRendersParts()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        const string approvedText = "approved assistant content from a text part";

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "test-thread",
            TurnId = "turn-1",
            ItemId = "parts-only-agent",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = approvedText }],
        });

        ChatItemViewModel item = vm.Items.Single(entry => entry.ItemId == "parts-only-agent");
        Assert.IsTrue(string.IsNullOrEmpty(item.Text));
        Assert.AreEqual(1, item.ArtifactParts.Count);
        Assert.IsTrue(item.ArtifactParts[0].Text.Contains(approvedText, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_Tier169KeepsLiveAgentStreaming()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "test-thread",
            TurnId = "turn-1",
            ItemId = "baseline-agent",
            IsAgentMessage = true,
            Text = "visible before completion",
        });

        Assert.IsTrue(vm.Items.Single(item => item.ItemId == "baseline-agent").Text.Contains("visible before completion", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_AgentMessageDelta_FullTextRerendered_NotAppended()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-2",
            Text = "Hello ",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-2",
            Text = "world",
        });

        string text = SingleConversationItem(vm, "agent-2", ConversationEventKind.AgentMessageDelta).Text.TrimEnd('\r', '\n');
        Assert.AreEqual("Hello world", text);
    }

    [TestMethod]
    public async Task ChatViewModel_AgentMessageDelta_JapaneseFragments_NoInterCharacterSpace()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-3",
            Text = "こんにちは",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-3",
            Text = "今日は",
        });

        string text = SingleConversationItem(vm, "agent-3", ConversationEventKind.AgentMessageDelta).Text.TrimEnd('\r', '\n');
        Assert.IsTrue(text.Contains("こんにちは今日は", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("こんにちは\n今日は", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("こんにちは 今日は", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_AgentAndReasoningDeltas_WithSameItemId_DoNotShareAccumulator()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "shared-item",
            Text = "Answer ",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "shared-item",
            Text = "Thought ",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "shared-item",
            Text = "done",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "shared-item",
            Text = "complete",
        });

        string agentText = SingleConversationItem(vm, "shared-item", ConversationEventKind.AgentMessageDelta).Text.TrimEnd('\r', '\n');
        string reasoningText = SingleConversationItem(vm, "shared-item", ConversationEventKind.ReasoningSummaryDelta).Text.TrimEnd('\r', '\n');
        Assert.AreEqual("Answer done", agentText);
        Assert.AreEqual("Thought complete", reasoningText);
    }

    [TestMethod]
    public async Task ChatViewModel_AgentMessageDelta_PopulatesStructuredBlocks()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-blocks",
            Text = "# Title\n\nParagraph ",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-blocks",
            Text = "text\n\n```bash\necho hi\n```",
        });

        ChatItemViewModel item = SingleConversationItem(vm, "agent-blocks", ConversationEventKind.AgentMessageDelta);
        Assert.IsTrue(item.UsesBlockRendering);
        Assert.IsTrue(item.Blocks.Any(block => block.IsHeading && block.Text == "Title"));
        Assert.IsTrue(item.Blocks.Any(block => block.IsParagraph && block.Text == "Paragraph text"));
        ChatBlockViewModel code = item.Blocks.Single(block => block.IsCodeBlock);
        Assert.AreEqual("bash", code.Language);
        Assert.AreEqual("echo hi", code.Code);
        Assert.IsTrue(item.Text.Contains("Paragraph text", StringComparison.Ordinal));
        Assert.IsTrue(item.Text.Contains("echo hi", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_ReasoningSummaryDelta_PopulatesStructuredBlocksButStartsCollapsed()
    {
        using var vm = new ChatViewModel();

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ReasoningSummaryDelta,
            ItemId = "reasoning-blocks",
            Text = "## Why\n\nBecause.",
        });

        ChatItemViewModel item = SingleConversationItem(vm, "reasoning-blocks", ConversationEventKind.ReasoningSummaryDelta);
        Assert.IsTrue(item.UsesBlockRendering);
        Assert.IsTrue(item.IsCollapsed);
        Assert.IsTrue(item.Blocks.Any(block => block.IsHeading && block.IsH2 && block.Text == "Why"));
        Assert.IsTrue(item.Blocks.Any(block => block.IsParagraph && block.Text == "Because."));
    }

    [TestMethod]
    public async Task ChatViewModel_CommandOutputDelta_PreservesNewlines()
    {
        using var vm = new ChatViewModel();

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.CommandOutputDelta,
            ItemId = "command-1",
            Text = "line1\n",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.CommandOutputDelta,
            ItemId = "command-1",
            Text = "line2\n",
        });

        string text = SingleConversationItem(vm, "command-1", ConversationEventKind.CommandOutputDelta).Text;
        Assert.IsTrue(text.Contains('\n'));
        Assert.IsTrue(text.Contains("line1", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("line2", StringComparison.Ordinal));
        Assert.IsFalse(SingleConversationItem(vm, "command-1", ConversationEventKind.CommandOutputDelta).UsesBlockRendering);
        Assert.AreEqual(0, SingleConversationItem(vm, "command-1", ConversationEventKind.CommandOutputDelta).Blocks.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_CommandOutputMetadataOnlyDelta_PreservesTruncationState()
    {
        using var vm = new ChatViewModel();

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.CommandOutputDelta,
            ItemId = "command-overflow",
            Text = "visible output",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.CommandOutputDelta,
            ItemId = "command-overflow",
            Truncated = true,
            OverflowFile = "temporary-output.log",
        });

        ChatItemViewModel item = SingleConversationItem(
            vm,
            "command-overflow",
            ConversationEventKind.CommandOutputDelta);
        Assert.IsTrue(item.IsTruncated);
        Assert.IsTrue(item.IsCommandOutputCollapsible);
        Assert.AreEqual("Show buffered command output (truncated)", item.CommandOutputExpansionLabel);
        Assert.AreEqual("Output truncated; additional output is stored in a temporary file.", item.TruncationNotice);
    }

    [TestMethod]
    public async Task ChatViewModel_TurnStarted_ClearsItemRawText()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = CodexFeatureTier.Baseline });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-reset",
            Text = "First",
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ItemId = "agent-reset",
            Text = "Second",
        });

        string text = SingleConversationItem(vm, "agent-reset", ConversationEventKind.AgentMessageDelta).Text.TrimEnd('\r', '\n');
        Assert.AreEqual("Second", text);
    }

    [TestMethod]
    [DataRow(ConversationEventKind.AgentMessageDelta, true)]
    [DataRow(ConversationEventKind.ReasoningSummaryDelta, true)]
    [DataRow(ConversationEventKind.CommandOutputDelta, true)]
    [DataRow(ConversationEventKind.DiffUpdated, true)]
    [DataRow(ConversationEventKind.PlanUpdated, true)]
    [DataRow(ConversationEventKind.ItemStarted, false)]
    [DataRow(ConversationEventKind.ItemCompleted, false)]
    [DataRow(ConversationEventKind.TurnStarted, false)]
    [DataRow(ConversationEventKind.TurnCompleted, false)]
    [DataRow(ConversationEventKind.Error, false)]
    [DataRow(ConversationEventKind.Unknown, false)]
    public void ConversationEventPresentation_IsPanelContent_SeparatesUserFacingFromDiagnostic(
        ConversationEventKind kind, bool expected)
    {
        // Regression guard (issue #17): only user-facing Codex content reaches the panel; lifecycle,
        // protocol, error, and unknown events are diagnostic and must be routed to the Output channel.
        Assert.AreEqual(expected, ConversationEventPresentation.IsPanelContent(kind));
    }

    [TestMethod]
    public void ConversationEventPresentation_IsPanelContent_ExactlyFiveUserFacingKinds()
    {
        // If a new ConversationEventKind is added, force a deliberate panel/diagnostic decision
        // rather than silently inheriting the diagnostic default.
        int panelKinds = Enum.GetValues<ConversationEventKind>()
            .Count(ConversationEventPresentation.IsPanelContent);
        Assert.AreEqual(5, panelKinds);
    }

    [TestMethod]
    public void ConversationEventPresentation_FormatDiagnostic_Error_IsSingleLineWithText()
    {
        var value = new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            Text = "boom\r\nsecond line",
        };

        string line = ConversationEventPresentation.FormatDiagnostic(value);

        Assert.IsTrue(line.StartsWith("[codex-error]", StringComparison.Ordinal));
        Assert.IsTrue(line.Contains("boom", StringComparison.Ordinal));
        Assert.IsFalse(line.Contains('\n'), "A diagnostic must occupy a single Output line.");
        Assert.IsFalse(line.Contains('\r'), "A diagnostic must occupy a single Output line.");
    }

    [TestMethod]
    public void ConversationEventPresentation_FormatDiagnostic_Error_IncludesReasonWhenTextIsMissing()
    {
        string line = ConversationEventPresentation.FormatDiagnostic(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ErrorReason = "rateLimitExceeded",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "Unsupported diagnostic placeholder." }],
        });

        Assert.AreEqual("[codex-error] reason=rateLimitExceeded", line);
    }

    [TestMethod]
    public void ConversationEventPresentation_FormatDiagnostic_ErrorReasonIsSanitizedBeforeOutput()
    {
        string line = ConversationEventPresentation.FormatDiagnostic(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ErrorReason = "access_token=private-value",
        });

        string sanitized = ExtensionDiagnostics.Sanitize(line);

        Assert.IsFalse(sanitized.Contains("private-value", StringComparison.Ordinal));
        StringAssert.Contains(sanitized, "access_token=[REDACTED]");
    }

    [TestMethod]
    public void ConversationEventPresentation_FormatDiagnostic_Lifecycle_IncludesKindAndIds()
    {
        var value = new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "t1",
            TurnId = "u1",
            PayloadJson = """{"turn":"done"}""",
        };

        string line = ConversationEventPresentation.FormatDiagnostic(value);

        Assert.IsTrue(line.StartsWith("[event]", StringComparison.Ordinal));
        Assert.IsTrue(line.Contains("TurnCompleted", StringComparison.Ordinal));
        Assert.IsTrue(line.Contains("thread=t1", StringComparison.Ordinal));
        Assert.IsTrue(line.Contains("turn=u1", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ConversationEventPresentation_FormatDiagnostic_AssistantMessageNeverIncludesBodyOrPayload()
    {
        const string privateBody = "unapproved private answer";
        string line = ConversationEventPresentation.FormatDiagnostic(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "item-1",
            IsAgentMessage = true,
            Text = privateBody,
            PayloadJson = "{\"text\":\"unapproved private answer\"}",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = privateBody }],
        });

        Assert.IsTrue(line.Contains("item-1", StringComparison.Ordinal));
        Assert.IsFalse(line.Contains(privateBody, StringComparison.Ordinal));
    }

    [TestMethod]
    public void AccountPanelViewModel_MapsAccountStatesToDisplayText()
    {
        var viewModel = new AccountPanelViewModel();

        viewModel.Update(new AccountStatus { State = AccountState.SignedOut });
        Assert.AreEqual("Not signed in", viewModel.DisplayText);
        Assert.IsTrue(viewModel.ShowSignIn);
        Assert.IsTrue(viewModel.ShowAction);
        Assert.AreEqual("Sign in", viewModel.ActionText);

        viewModel.Update(new AccountStatus { State = AccountState.SigningIn });
        Assert.AreEqual("Signing in...", viewModel.DisplayText);
        Assert.IsFalse(viewModel.ShowSignIn);
        Assert.IsFalse(viewModel.ShowAction);

        viewModel.Update(new AccountStatus { State = AccountState.SignedIn, PlanType = "plus" });
        Assert.AreEqual("Signed in \u00b7 plus", viewModel.DisplayText);
        Assert.IsFalse(viewModel.ShowSignIn);
        Assert.IsTrue(viewModel.ShowAction);
        Assert.IsTrue(viewModel.IsSignedIn);
        Assert.AreEqual("Sign out", viewModel.ActionText);

        viewModel.Update(new AccountStatus { State = AccountState.Unavailable });
        Assert.AreEqual("Account status unavailable", viewModel.DisplayText);
        Assert.IsTrue(viewModel.ShowSignIn);
        Assert.IsTrue(viewModel.ShowAction);
        Assert.AreEqual("Sign in", viewModel.ActionText);

        viewModel.Update(new AccountStatus { State = AccountState.Unavailable, Message = "Could not open the default browser." });
        Assert.AreEqual("Account status unavailable \u00b7 Could not open the default browser.", viewModel.DisplayText);
    }

    [TestMethod]
    public void AccountPanelViewModel_DismissesReminderForTheSessionAndClearsItOnAccountChange()
    {
        var notice = new AccountSecuritySetupNotice
        {
            AccountId = "account-1",
            UserId = "user-1",
            Title = "Secure the account",
            Description = "Review the account settings.",
            ActionLabel = "Review",
            ActionUrl = "https://security.example.test/setup",
        };
        var viewModel = new AccountPanelViewModel();

        viewModel.Update(new AccountStatus { State = AccountState.SignedIn, SecuritySetupNotice = notice });
        Assert.IsTrue(viewModel.HasSecuritySetupNotice);
        Assert.IsTrue(viewModel.HasSecuritySetupAction);
        Assert.AreEqual(notice.Title, viewModel.SecuritySetupTitle);
        viewModel.DismissSecuritySetupNotice();
        Assert.IsFalse(viewModel.HasSecuritySetupNotice);

        viewModel.Update(new AccountStatus { State = AccountState.Checking });
        Assert.IsFalse(viewModel.HasSecuritySetupNotice);
        viewModel.Update(new AccountStatus { State = AccountState.SignedIn, SecuritySetupNotice = new AccountSecuritySetupNotice
        {
            AccountId = notice.AccountId,
            UserId = notice.UserId,
            Title = notice.Title,
            Description = notice.Description,
            ActionLabel = notice.ActionLabel,
            ActionUrl = notice.ActionUrl,
        } });
        Assert.IsFalse(viewModel.HasSecuritySetupNotice, "A routine account reread must preserve this session's dismissal.");

        viewModel.Update(new AccountStatus { State = AccountState.SignedIn, SecuritySetupNotice = new AccountSecuritySetupNotice
        {
            AccountId = "account-2",
            UserId = notice.UserId,
            Title = notice.Title,
            Description = notice.Description,
            ActionLabel = notice.ActionLabel,
            ActionUrl = notice.ActionUrl,
        } });
        Assert.IsTrue(viewModel.HasSecuritySetupNotice, "A different account must not inherit the previous account's dismissal, even when the notice text is unchanged.");
    }

    [TestMethod]
    [DataRow("javascript:alert(1)")]
    [DataRow("http://security.example.test/setup")]
    [DataRow("/relative/path")]
    [DataRow("")]
    [DataRow("file:///C:/private/setup.html")]
    [DataRow(" https://security.example.test/setup")]
    [DataRow("https:/security.example.test/setup")]
    [DataRow("https://user:secret@security.example.test/setup")]
    public void AccountPanelViewModel_HidesUnsafeSecurityAction(string actionUrl)
    {
        var viewModel = new AccountPanelViewModel();
        viewModel.Update(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-1",
                UserId = "user-1",
                Title = "Secure the account",
                Description = "Review the account settings.",
                ActionLabel = "Review",
                ActionUrl = actionUrl,
            },
        });

        Assert.IsTrue(viewModel.HasSecuritySetupNotice);
        Assert.IsFalse(viewModel.HasSecuritySetupAction);
        Assert.IsNull(viewModel.SecuritySetupActionUrl);
    }

    [TestMethod]
    [DataRow("https://security.example.test/setup", "https://security.example.test/setup")]
    [DataRow("HTTPS://security.example.test/setup#section", "https://security.example.test/setup#section")]
    public void AccountPanelViewModel_ShowsSecureHttpsActions(string actionUrl, string canonicalActionUrl)
    {
        var viewModel = new AccountPanelViewModel();
        viewModel.Update(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-1",
                UserId = "user-1",
                Title = "Secure the account",
                Description = "Review the account settings.",
                ActionLabel = "Review",
                ActionUrl = actionUrl,
            },
        });

        Assert.IsTrue(viewModel.HasSecuritySetupNotice);
        Assert.IsTrue(viewModel.HasSecuritySetupAction);
        Assert.AreEqual(canonicalActionUrl, viewModel.SecuritySetupActionUrl);
    }

    [TestMethod]
    public async Task ChatViewModel_SecurityNoticeDismissalRetainsWorkerIdentity()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        var notice = new AccountSecuritySetupNotice
        {
            AccountId = "account-1",
            UserId = "user-1",
            Title = "Secure \u001b[31maccount\u0000",
            Description = "Review \u0000the account settings.",
            ActionLabel = "Review\u001b[0m",
            ActionUrl = "https://security.example.test/setup",
        };

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = notice,
        });
        Assert.IsTrue(viewModel.HasAccountSecuritySetupNotice);
        Assert.IsTrue(viewModel.HasAccountSecuritySetupAction);
        Assert.AreEqual("Secure account", viewModel.AccountSecuritySetupTitle);
        Assert.AreEqual("Review the account settings.", viewModel.AccountSecuritySetupDescription);
        Assert.AreEqual("Review", viewModel.AccountSecuritySetupActionLabel);

        var propertyChanges = new List<string?>();
        viewModel.PropertyChanged += (_, eventArgs) => propertyChanges.Add(eventArgs.PropertyName);
        await RunCommandAsync(viewModel.DismissAccountSecuritySetupCommand);
        Assert.IsFalse(viewModel.HasAccountSecuritySetupNotice);
        CollectionAssert.Contains(propertyChanges, nameof(ChatViewModel.HasAccountSecuritySetupNotice));
        CollectionAssert.Contains(propertyChanges, nameof(ChatViewModel.HasAccountSecuritySetupAction));

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-2",
                UserId = "user-2",
                Title = notice.Title,
                Description = notice.Description,
                ActionLabel = notice.ActionLabel,
                ActionUrl = notice.ActionUrl,
            },
        });

        Assert.IsTrue(viewModel.HasAccountSecuritySetupNotice, "A different Worker account and user must not inherit a dismissed notice.");

        await RunCommandAsync(viewModel.DismissAccountSecuritySetupCommand);
        Assert.IsFalse(viewModel.HasAccountSecuritySetupNotice, "The second identity must be dismissed before changing only the user.");
        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-2",
                UserId = "user-3",
                Title = notice.Title,
                Description = notice.Description,
                ActionLabel = notice.ActionLabel,
                ActionUrl = notice.ActionUrl,
            },
        });

        Assert.IsTrue(viewModel.HasAccountSecuritySetupNotice, "A different Worker user in the same account must not inherit a dismissed notice.");

        await RunCommandAsync(viewModel.DismissAccountSecuritySetupCommand);
        Assert.IsFalse(viewModel.HasAccountSecuritySetupNotice, "The third identity must be dismissed before changing only the account.");
        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-3",
                UserId = "user-3",
                Title = notice.Title,
                Description = notice.Description,
                ActionLabel = notice.ActionLabel,
                ActionUrl = notice.ActionUrl,
            },
        });

        Assert.IsTrue(viewModel.HasAccountSecuritySetupNotice, "A different Worker account with the same user must not inherit a dismissed notice.");
    }

    [TestMethod]
    [DataRow("en-US", "Account security reminder", "Model", "Model selector", "The transcript is opening read-only.")]
    [DataRow("ja-JP", "アカウントのセキュリティに関する通知", "モデル", "モデル選択", "会話履歴は読み取り専用で開いています。")]
    public void LocalizedStrings_IncludeAccountAndProviderGuidance(string cultureName, string accountNoticeName, string modelTooltip, string modelAutomationName, string readOnlyGuidance)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            Assert.AreEqual(accountNoticeName, LocalizedStrings.Get("Account.SecurityNotice.AutomationName"));
            Assert.AreEqual(modelTooltip, LocalizedStrings.Get("Model.SelectorToolTip"));
            Assert.AreEqual(modelAutomationName, LocalizedStrings.Get("Model.SelectorAutomationName"));
            string guidance = LocalizedStrings.Format("Provider.ResumeError.ReadOnlyGuidance", "Provider error.");
            Assert.IsTrue(guidance.StartsWith("Provider error.", StringComparison.Ordinal));
            StringAssert.Contains(guidance, readOnlyGuidance);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [TestMethod]
    public void LocalizedStrings_IncludeDiagnosticsForEnglishAndJapanese()
    {
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        string[] diagnosticKeys =
        [
            "Account.SecurityNotice.Dismiss",
            "Diagnostics.ServerMessage",
            "Diagnostics.McpStartup.ReauthenticationRequired",
            "Diagnostics.McpStartup.Starting",
            "Diagnostics.McpStartup.Cancelled",
            "Diagnostics.McpStartup.Failed",
            "Diagnostics.TurnError.FlexUnavailable",
            "Diagnostics.TurnError.TooManyDenials",
            "Diagnostics.TurnError.PolicyCapacityUnavailable",
            "Diagnostics.TurnError.SessionBudgetExceeded",
            "Diagnostics.TurnError.InferenceHookDenied",
            "Diagnostics.TurnError.BioPolicy",
        ];

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            string[] english = diagnosticKeys.Select(LocalizedStrings.Get).ToArray();
            Assert.AreEqual("Content tokens: 0", LocalizedStrings.Format("Diagnostics.ContentTokenCount", 0));
            Assert.AreEqual("Server message: details", LocalizedStrings.Format("Diagnostics.ServerMessage", "details"));

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ja-JP");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            string[] japanese = diagnosticKeys.Select(LocalizedStrings.Get).ToArray();
            Assert.AreEqual("コンテンツトークン数: 0", LocalizedStrings.Format("Diagnostics.ContentTokenCount", 0));
            Assert.AreEqual("サーバーからのメッセージ: 詳細", LocalizedStrings.Format("Diagnostics.ServerMessage", "詳細"));

            for (int index = 0; index < diagnosticKeys.Length; index++)
            {
                Assert.AreNotEqual(diagnosticKeys[index], english[index], $"Missing English localization for {diagnosticKeys[index]}.");
                Assert.AreNotEqual(diagnosticKeys[index], japanese[index], $"Missing Japanese localization for {diagnosticKeys[index]}.");
                Assert.AreNotEqual(english[index], japanese[index], $"English and Japanese values should differ for {diagnosticKeys[index]}.");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [TestMethod]
    public void ChatToolWindowXaml_UsesTopLevelAccountBindings()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        string xaml = reader.ReadToEnd();

        Assert.IsTrue(xaml.Contains("{Binding AccountActionText}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding HasAccountSecuritySetupNotice,", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding HasAccountSecuritySetupAction, Converter={StaticResource BoolToVis}}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding AccountSecuritySetupAutomationName}", StringComparison.Ordinal));
        Assert.IsNotNull(typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.AccountSecuritySetupAutomationName))?.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsNotNull(typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.ModelSelectorAutomationName))?.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsTrue(xaml.Contains("<GroupBox AutomationProperties.Name=\"{Binding AccountSecuritySetupAutomationName}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("AutomationProperties.HelpText=\"{Binding AccountSecuritySetupDescription}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("AutomationProperties.LiveSetting=\"Polite\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("<WrapPanel Margin=\"0,6,0,0\" HorizontalAlignment=\"Right\">", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding AccountSecuritySetupDescription}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding OpenAccountSecuritySetupCommand}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding DismissAccountSecuritySetupCommand}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding ShowAccountAction,", StringComparison.Ordinal));
        Assert.IsNotNull(typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.CurrentModelProviderName))?.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsNotNull(typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.ShowCurrentModelProviderName))?.GetCustomAttribute<DataMemberAttribute>());
        Assert.IsTrue(xaml.Contains("{Binding StatusDetailText}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("ItemsSource=\"{Binding ServiceTiers}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("SelectedValue=\"{Binding SelectedServiceTierId, Mode=TwoWay}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("AutomationProperties.Name=\"Speed\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("ToolTip=\"{Binding ModelSelectorToolTip}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("AutomationProperties.Name=\"{Binding ModelSelectorAutomationName}\"", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("AutomationProperties.Name=\"Account security reminder\"", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("AutomationProperties.Name=\"Model\"", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("ToolTip=\"Model\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("ItemsSource=\"{Binding ReasoningEfforts}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("SelectedValue=\"{Binding SelectedReasoningEffortId, Mode=TwoWay}\"", StringComparison.Ordinal));
        XDocument document = XDocument.Parse(xaml);
        Assert.IsFalse(xaml.Contains("{Binding ModelProviderSelectionHelpText}", StringComparison.Ordinal), "New conversations no longer expose provider-selection guidance.");
        Assert.IsFalse(xaml.Contains("{Binding SelectedModelProviderId", StringComparison.Ordinal), "The composer has no provider selector.");
        Assert.IsFalse(xaml.Contains("{Binding SetDefaultModelProviderCommand}", StringComparison.Ordinal), "The composer cannot write the provider default.");
        Assert.IsFalse(xaml.Contains("{Binding ShowFixedModelProviderDefaultNotice", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("{Binding SelectedThreadProviderText}", StringComparison.Ordinal), "Saved conversation provider information is shown in the header.");
        Assert.IsTrue(xaml.Contains("{Binding CurrentModelProviderName}", StringComparison.Ordinal), "The header shows the active provider name.");
        Assert.IsTrue(xaml.Contains("{Binding ShowCurrentModelProviderName, Converter={StaticResource BoolToVis}}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding ModelProviderStatusText}", StringComparison.Ordinal), "Provider status guidance remains visible.");
        XElement? accountAction = document.Descendants().SingleOrDefault(element =>
            element.Name.LocalName == "Button"
            && element.Attribute("Content")?.Value == "{Binding AccountActionText}");
        XElement? providerLabel = document.Descendants().SingleOrDefault(element =>
            element.Name.LocalName == "TextBlock"
            && element.Attribute("Text")?.Value == "{Binding CurrentModelProviderName}"
            && element.Attribute("AutomationProperties.Name")?.Value == "{Binding CurrentModelProviderName}");
        Assert.IsNotNull(accountAction);
        Assert.IsNotNull(providerLabel);
        XElement? providerContainer = providerLabel.Parent;
        Assert.IsNotNull(providerContainer);
        Assert.AreSame(accountAction.Parent, providerContainer.Parent, "The provider label is adjacent to the account action in the wrapping header toolbar.");
        Assert.AreEqual("{Binding CurrentModelProviderName}", providerContainer.Attribute("ToolTip")?.Value);
        Assert.IsFalse(providerContainer.DescendantsAndSelf().Attributes().Any(attribute =>
            attribute.Name.LocalName is "Command" or "SelectedItem" or "SelectedValue"), "The provider display is read-only.");
        XElement? modelPicker = document.Descendants()
            .SingleOrDefault(element => element.Name.LocalName == "ComboBox"
                && (string?)element.Attribute("ItemsSource") == "{Binding Models}"
                && (string?)element.Attribute("SelectedItem") == "{Binding SelectedModel}");
        Assert.IsNotNull(modelPicker, "The model picker remains in the composer.");
        XElement? providerStatus = document.Descendants()
            .SingleOrDefault(element => element.Name.LocalName == "TextBlock"
                && (string?)element.Attribute("Text") == "{Binding ModelProviderStatusText}");
        Assert.IsNotNull(providerStatus, "The model-provider status TextBlock must be present.");
        Assert.AreEqual("166", (string?)providerStatus.Attribute("MaxWidth"));
        Assert.AreEqual("Wrap", (string?)providerStatus.Attribute("TextWrapping"));
        Assert.IsFalse(xaml.Contains("{Binding Account.", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(WorkerConnectionState.Ready)]
    [DataRow(WorkerConnectionState.Busy)]
    [DataRow(WorkerConnectionState.WaitingForApproval)]
    public async Task ChatViewModel_StatusHeader_ShowsSanitizedCodexVersion(WorkerConnectionState state)
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = state,
            Message = "  Connected\r\n\u001b[31msafely\u001b[0m.  ",
            CodexVersion = "  **0.42.0**\r\npreview\u0001  ",
        });

        Assert.AreEqual(state.ToString(), viewModel.StatusStateText);
        Assert.AreEqual("\u00b7 Codex 0.42.0 preview", viewModel.StatusVersionText);
        Assert.AreEqual($"{state}, Codex version 0.42.0 preview", viewModel.StatusAutomationName);
        Assert.AreEqual("Connected safely.", viewModel.StatusAutomationHelpText);
    }

    [TestMethod]
    [DataRow(WorkerConnectionState.Disconnected)]
    [DataRow(WorkerConnectionState.Connecting)]
    [DataRow(WorkerConnectionState.Degraded)]
    public async Task ChatViewModel_StatusHeader_HidesCodexVersionOutsideConnectedStates(WorkerConnectionState state)
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = state,
            CodexVersion = "0.42.0",
        });

        Assert.AreEqual(string.Empty, viewModel.StatusVersionText);
        Assert.AreEqual(state.ToString(), viewModel.StatusAutomationName);
    }

    [TestMethod]
    public async Task ChatViewModel_StatusHeader_HidesBlankCodexVersion()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            CodexVersion = " \r\n\t ",
        });

        Assert.AreEqual(string.Empty, viewModel.StatusVersionText);
        Assert.AreEqual("Ready", viewModel.StatusAutomationName);
        Assert.AreEqual("Codex connection status.", viewModel.StatusAutomationHelpText);
    }

    [TestMethod]
    public void ChatToolWindowXaml_StatusHeader_PreservesStateAndProvidesOneLiveRegion()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XName automationName = XName.Get("AutomationProperties.Name");
        XName automationHelpText = XName.Get("AutomationProperties.HelpText");
        XName automationLiveSetting = XName.Get("AutomationProperties.LiveSetting");

        XElement stateText = doc
            .Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding StatusStateText}");
        XElement versionText = doc
            .Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding StatusVersionText}");
        XElement header = stateText.Parent!;

        Assert.AreEqual("0", stateText.Attribute("Grid.Column")?.Value);
        Assert.AreEqual("1", versionText.Attribute("Grid.Column")?.Value);
        CollectionAssert.AreEqual(
            ExpectedStatusHeaderColumnWidths,
            header
                .Element(presentation + "Grid.ColumnDefinitions")!
                .Elements(presentation + "ColumnDefinition")
                .Select(column => column.Attribute("Width")?.Value)
                .ToArray());
        Assert.IsNull(stateText.Attribute("TextTrimming"), "The connection state must remain visible.");
        Assert.AreEqual("CharacterEllipsis", versionText.Attribute("TextTrimming")?.Value);
        Assert.AreEqual("{Binding StatusAutomationName}", stateText.Attribute(automationName)?.Value);
        Assert.AreEqual("{Binding StatusAutomationHelpText}", stateText.Attribute(automationHelpText)?.Value);
        Assert.AreEqual("Polite", stateText.Attribute(automationLiveSetting)?.Value);
        Assert.IsNull(versionText.Attribute(automationName));
        Assert.IsNull(versionText.Attribute(automationHelpText));
        Assert.IsNull(versionText.Attribute(automationLiveSetting));
        Assert.AreEqual(
            1,
            new[] { stateText, versionText }.Count(element => element.Attribute(automationLiveSetting)?.Value == "Polite"),
            "Only the state TextBlock may announce status-header changes.");
    }

    [TestMethod]
    public void ChatToolWindowXaml_UsesOnlyWpfAutomationProperties()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        var supportedProperties = typeof(System.Windows.Automation.AutomationProperties)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name.StartsWith("Set", StringComparison.Ordinal) && method.GetParameters().Length == 2)
            .Select(method => $"AutomationProperties.{method.Name[3..]}")
            .ToHashSet(StringComparer.Ordinal);

        string[] unsupportedProperties = doc
            .Descendants()
            .Attributes()
            .Select(attribute => attribute.Name.LocalName)
            .Where(name => name.StartsWith("AutomationProperties.", StringComparison.Ordinal))
            .Where(name => !supportedProperties.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(
            Array.Empty<string>(),
            unsupportedProperties,
            $"Remote UI XAML contains unsupported AutomationProperties members: {string.Join(", ", unsupportedProperties)}");
    }

    [TestMethod]
    public void ChatToolWindowXaml_ThreadHistoryShowsAccessibleReadStateActions()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement? rows = doc.Descendants(presentation + "ListBox")
            .SingleOrDefault(list => list.Attribute("ItemsSource")?.Value == "{Binding ThreadRows}");
        Assert.IsNotNull(rows, "The history list must bind row presentation models.");
        Assert.AreEqual("{Binding SelectedThreadRow, Mode=TwoWay}", rows!.Attribute("SelectedItem")?.Value);
        XElement? unread = rows.Descendants(presentation + "TextBlock")
            .SingleOrDefault(text => text.Attribute("Text")?.Value == "{Binding ReadStateBadgeText}");
        Assert.IsNotNull(unread, "Unread conversations need a visible row marker.");
        Assert.AreEqual("{Binding IsUnread, Converter={StaticResource BoolToVis}}", unread!.Attribute("Visibility")?.Value);
        Assert.AreEqual("Unread conversation", unread.Attribute(XName.Get("AutomationProperties.Name"))?.Value);

        XElement[] actions = doc.Descendants(presentation + "Button")
            .Where(button => button.Attribute("Content")?.Value is "Mark as read" or "Mark as unread")
            .ToArray();
        Assert.AreEqual(2, actions.Length);
        Assert.IsTrue(actions.All(button => button.Attribute(XName.Get("AutomationProperties.Name")) is not null));
        Assert.IsTrue(actions.All(button => button.Attribute(XName.Get("AutomationProperties.HelpText")) is not null));
        Assert.AreEqual("{Binding CanMarkSelectedThreadRead, Converter={StaticResource BoolToVis}}", actions.Single(button => button.Attribute("Content")?.Value == "Mark as read").Attribute("Visibility")?.Value);
        Assert.AreEqual("{Binding CanMarkSelectedThreadUnread, Converter={StaticResource BoolToVis}}", actions.Single(button => button.Attribute("Content")?.Value == "Mark as unread").Attribute("Visibility")?.Value);
    }

    [TestMethod]
    public void ChatToolWindowXaml_ComposerBindsCtrlEnterToSendCommand()
    {
        // Regression: the redesigned composer uses an icon Send button (not IsDefault), so the
        // only keyboard send affordance is a Ctrl+Enter KeyBinding, while plain Enter keeps
        // inserting a newline (AcceptsReturn="True"). KeyBinding honours SendCommand.CanExecute,
        // so it is a no-op on empty/disabled input. Lock the gesture wiring so it cannot
        // silently disappear again.
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        // Locate the composer specifically (the TextBox bound to ComposerText), so the
        // assertions can't be satisfied by some other TextBox/KeyBinding elsewhere.
        XElement? composer = doc
            .Descendants(presentation + "TextBox")
            .SingleOrDefault(tb => (tb.Attribute("Text")?.Value ?? string.Empty)
                .Contains("ComposerText", StringComparison.Ordinal));
        Assert.IsNotNull(composer, "Could not find the composer TextBox bound to ComposerText.");

        // Plain Enter must keep inserting a newline.
        Assert.AreEqual(
            "True",
            composer!.Attribute("AcceptsReturn")?.Value,
            "Composer TextBox must keep AcceptsReturn=\"True\" so plain Enter inserts a newline.");

        // Ctrl+Enter (scoped to the composer via TextBox.InputBindings) invokes SendKeyCommand,
        // which only sends and never triggers the Goal Stop primary action.
        // Attribute values are matched case-sensitively (XAML is case-sensitive).
        XElement? keyBinding = composer
            .Element(presentation + "TextBox.InputBindings")?
            .Elements(presentation + "KeyBinding")
            .SingleOrDefault(kb => kb.Attribute("Key")?.Value == "Return" && kb.Attribute("Modifiers")?.Value == "Control");
        Assert.IsNotNull(keyBinding, "Composer TextBox.InputBindings must contain a Ctrl+Enter (Key=Return, Modifiers=Control) KeyBinding.");
        Assert.AreEqual(
            "{Binding SendKeyCommand}",
            keyBinding!.Attribute("Command")?.Value,
            "The Ctrl+Enter KeyBinding must invoke SendKeyCommand.");
    }

    // Remote UI replicates only [DataMember] properties of [DataContract] types into the
    // VS-side data context proxy; a type without the attributes serializes as an empty
    // object and every binding to it fails silently (blank text, empty button content).
    private static readonly Type[] RemoteUiContextTypes =
        [
            typeof(ChatViewModel), typeof(ChatItemViewModel), typeof(ChatBlockViewModel), typeof(TranscriptSearchResultViewModel), typeof(ApprovalViewModel),
            typeof(InteractionCardViewModel), typeof(ApprovalChoiceViewModel), typeof(PermissionSelectionViewModel),
            typeof(PermissionGrantOptionViewModel), typeof(McpElicitationViewModel), typeof(McpElicitationFieldViewModel),
            typeof(McpToolAnnotationViewModel),
            typeof(McpElicitationChoiceViewModel), typeof(InteractionAuthStatusPresentationViewModel),
            typeof(McpServerAuthPresentationViewModel), typeof(UserInputViewModel), typeof(UserInputQuestionViewModel), typeof(UserInputOptionViewModel),
            typeof(SuggestionChip), typeof(SlashCommandPresentationViewModel),
            typeof(SlashCommandSuggestionViewModel), typeof(SlashCommandOptionViewModel),
            typeof(AttachmentChipViewModel), typeof(FileSuggestionPresentationViewModel),
            typeof(FileSuggestionViewModel), typeof(ReasoningEffortOption), typeof(ServiceTierOption), typeof(ModelProviderInfo),
            typeof(PendingSkillViewModel), typeof(UsagePresentation),
            typeof(WorkerStatus), typeof(ThreadSummary), typeof(ThreadAttachmentPresentationViewModel),
            typeof(ThreadHistoryRowViewModel),
            typeof(ShellCommandConfirmationPresentation), typeof(PlanStepPresentationViewModel),
            typeof(AppServerNoticePresentationViewModel), typeof(ArtifactPartPresentationViewModel),
            typeof(RemoteProfilesPresentationViewModel), typeof(RemoteProfileViewModel),
            typeof(ConnectionHealthPresentationViewModel), typeof(ConnectionTargetSnapshot),
            typeof(PresetSlotViewModel), typeof(LinkedForkConversationViewModel),
            typeof(AccountWorkspacePresentationViewModel),
            typeof(ThreadSectionOption),
        ];

    [TestMethod]
    public void ChatToolWindowXaml_RemoteProfileBindings_ResolveThroughDataMembers()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        string xaml = reader.ReadToEnd();

        // The profile editor must be reachable from the normal tool window: every path below
        // RemoteProfiles resolves segment by segment through [DataMember] properties.
        string[] required =
        [
            "RemoteProfiles.Profiles", "RemoteProfiles.SelectedProfile", "RemoteProfiles.AddCommand",
            "RemoteProfiles.RemoveCommand", "RemoteProfiles.SaveCommand", "RemoteProfiles.StatusText",
            "RemoteProfiles.SelectedProfile.Endpoint", "RemoteProfiles.SelectedProfile.LocalRoot",
            "RemoteProfiles.SelectedProfile.ServerRoot", "RemoteProfiles.SelectedProfile.TokenFilePath",
            "ApplyRemoteProfileCommand", "UseLocalAppServerCommand", "IsConnectionTargetOpen",
            "CheckProfileHealthCommand", "ConnectionHealth.StatusText", "ConnectionHealth.HasResult",
            "ConnectionHealth.CheckedProfileText", "ConnectionHealth.HealthText", "ConnectionHealth.ReadyText",
            "ConnectionHealth.RpcText", "ConnectionHealth.ScopeText", "RestartActionText", "RestartActionHelpText",
            "ConnectionTargetLabel",
        ];
        var bound = Regex.Matches(xaml, @"\{Binding\s+([A-Za-z_][\w.]*)")
            .Select(static match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string path in required)
        {
            Assert.IsTrue(bound.Contains(path), $"ChatToolWindowContent.xaml does not bind '{path}'.");
        }

        foreach (string path in bound.Where(static path => path.StartsWith("RemoteProfiles", StringComparison.Ordinal)
            || path.StartsWith("ConnectionHealth", StringComparison.Ordinal)))
        {
            Type current = typeof(ChatViewModel);
            foreach (string segment in path.Split('.'))
            {
                PropertyInfo? property = current.GetProperty(segment, BindingFlags.Instance | BindingFlags.Public);
                Assert.IsNotNull(property, $"'{path}': {current.Name}.{segment} does not exist.");
                Assert.IsNotNull(
                    property!.GetCustomAttribute<DataMemberAttribute>(),
                    $"'{path}': {current.Name}.{segment} is not a [DataMember].");
                current = property.PropertyType;
            }
        }
    }

    [TestMethod]
    public void RemoteUiContextTypes_AreDataContracts()
    {
        foreach (Type type in RemoteUiContextTypes)
        {
            Assert.IsNotNull(
                type.GetCustomAttribute<DataContractAttribute>(),
                $"{type.Name} is bound by ChatToolWindowContent.xaml and must be [DataContract] for Remote UI.");
        }
    }

    [TestMethod]
    public void ChatToolWindowXaml_InteractionCards_AreBoundedVirtualizedAndExplicit()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement? interactionCards = doc
            .Descendants(presentation + "ListBox")
            .SingleOrDefault(list => list.Attribute("ItemsSource")?.Value == "{Binding PendingInteractions}");
        Assert.IsNotNull(interactionCards, "Pending interactions must render as a dedicated ListBox.");
        Assert.AreEqual("300", interactionCards!.Attribute("MaxHeight")?.Value);
        string xaml = doc.ToString(SaveOptions.DisableFormatting);
        Assert.IsTrue(xaml.Contains("VirtualizingPanel.IsVirtualizing=\"True\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("VirtualizingPanel.VirtualizationMode=\"Recycling\"", StringComparison.Ordinal));

        string[] actionableBindings =
        [
            "{Binding Approval.DisplayText}", "{Binding SelectCommand}",
            "{Binding UserInput.SubmitCommand}", "{Binding UserInput.CancelCommand}",
            "{Binding Permission.SubmitCommand}", "{Binding Permission.DeclineCommand}",
            "{Binding Elicitation.SubmitCommand}", "{Binding Elicitation.DeclineCommand}",
        ];
        foreach (string binding in actionableBindings)
        {
            Assert.IsTrue(xaml.Contains(binding, StringComparison.Ordinal), $"Missing explicit interaction binding {binding}.");
        }
    }

    [TestMethod]
    public void ChatToolWindowXaml_EveryBindingRoot_IsSerializableDataMember()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        string xaml = reader.ReadToEnd();

        var dataMemberNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Type type in RemoteUiContextTypes)
        {
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.GetCustomAttribute<DataMemberAttribute>() is not null)
                    dataMemberNames.Add(property.Name);
            }
        }

        // First path segment of every data-context {Binding Foo...} expression. RelativeSource
        // bindings target WPF UI ancestors and are not serialized Remote UI context properties.
        foreach (Match match in Regex.Matches(xaml, @"\{Binding\s+([A-Za-z_]\w*)(?<options>[^}]*)"))
        {
            if (match.Groups["options"].Value.Contains("RelativeSource=", StringComparison.Ordinal)
                || match.Groups["options"].Value.Contains("ElementName=", StringComparison.Ordinal))
                continue;

            string root = match.Groups[1].Value;
            if (string.Equals(root, "ElementName", StringComparison.Ordinal))
                continue;
            Assert.IsTrue(
                dataMemberNames.Contains(root),
                $"XAML binds '{root}' but no Remote UI context type exposes it as a [DataMember] property.");
        }
    }

    [TestMethod]
    public void AsyncCommand_CanExecute_IsResolvableViaPublicReflection()
    {
        // NotificationsDispatcher.HandleNotifyPropertyChanged resolves the changed property
        // with sender.GetType().GetProperty(name) and THROWS when the lookup fails. An
        // explicit interface implementation of IAsyncCommand.CanExecute is invisible to that
        // lookup; the resulting ArgumentException froze the worker RPC dispatch loop.
        var command = new AsyncCommand(() => Task.CompletedTask);

        PropertyInfo? property = command.GetType().GetProperty("CanExecute");
        Assert.IsNotNull(property, "AsyncCommand.CanExecute must be a public property.");
        Assert.AreEqual(typeof(bool), property!.PropertyType);
        Assert.IsTrue((bool)property.GetValue(command)!);
    }

    [TestMethod]
    public async Task AsyncCommand_ICommandExecute_ForwardsParameter()
    {
        var completed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new AsyncCommand(parameter =>
        {
            completed.TrySetResult(parameter);
            return Task.CompletedTask;
        });

        ((ICommand)command).Execute("search query");

        Assert.AreEqual("search query", await completed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public void AsyncCommand_RaiseCanExecuteChanged_RaisesPropertyChangedForCanExecute()
    {
        bool gate = false;
        var command = new AsyncCommand(() => Task.CompletedTask, () => gate);
        string? raisedProperty = null;
        command.PropertyChanged += (_, e) => raisedProperty = e.PropertyName;

        gate = true;
        command.RaiseCanExecuteChanged();

        Assert.AreEqual("CanExecute", raisedProperty);
        Assert.IsTrue(command.CanExecute);
    }

    [TestMethod]
    public async Task SuggestionChip_UseCommand_InvokesCallbackWithText()
    {
        string? captured = null;
        var chip = new SuggestionChip("Write unit tests for this file", text =>
        {
            captured = text;
            return Task.CompletedTask;
        });

        chip.UseCommand.Execute(null);
        await Task.Delay(50);

        Assert.AreEqual("Write unit tests for this file", chip.Text);
        Assert.AreEqual("Write unit tests for this file", captured);
    }

    [TestMethod]
    public void ChatViewModel_NewInstance_SeedsWelcomeState()
    {
        // Construction fires a fire-and-forget ConnectAsync; the worker exe is absent from the
        // test output so it fails fast and is caught (no process, no hang). We only assert the
        // synchronously-seeded welcome-state members here.
        using var vm = new ChatViewModel();

        Assert.IsTrue(vm.IsThreadEmpty);
        Assert.IsTrue(vm.IsComposerEmpty);
        Assert.IsFalse(vm.IsHistoryOpen);
        Assert.AreEqual(3, vm.Suggestions.Count);
        Assert.IsTrue(vm.Models.Count > 0);
        Assert.AreEqual(vm.Models[0], vm.SelectedModel);
        CollectionAssert.AreEqual(ExpectedModes, vm.Modes);
        Assert.AreEqual("Agent", vm.SelectedMode);
    }

    [TestMethod]
    public async Task ChatViewModel_RefreshReadyState_LoadsModelsBeforeAccountUiNotificationCompletes()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "gpt-5-codex" },
                    new ModelInfo { Id = "gpt-5" },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var accountUpdateStarted = new ManualResetEventSlim();
        using var releaseAccountUpdate = new ManualResetEventSlim();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.AccountCommand.PropertyChanged += (_, args) =>
        {
            if (string.Equals(args.PropertyName, nameof(AsyncCommand.CanExecute), StringComparison.Ordinal))
            {
                accountUpdateStarted.Set();
                releaseAccountUpdate.Wait();
            }
        };

        Task refresh = Task.Run(() => vm.RefreshReadyStateAsync(reloadThreads: false));
        try
        {
            Assert.IsTrue(accountUpdateStarted.Wait(TimeSpan.FromSeconds(5)), "The account UI update did not start.");
            Assert.AreEqual(1, bridge.ModelListCallCount);
            CollectionAssert.AreEqual(ExpectedWorkerModels, vm.Models);
            Assert.AreEqual("gpt-5", vm.SelectedModel);
        }
        finally
        {
            releaseAccountUpdate.Set();
        }

        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task ChatViewModel_PopulateModels_UsesWorkerModelsAndDefault()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "gpt-5-codex" },
                    new ModelInfo { Id = "gpt-5" },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(ExpectedWorkerModels, vm.Models);
        Assert.AreEqual("gpt-5", vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_PopulateModels_AddsDefaultModelMissingFromPickerList()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "gpt-5-codex" },
                    new ModelInfo { Id = "gpt-5" },
                ],
                DefaultModel = "gpt-5.1-codex-max",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(ExpectedModelsWithInjectedDefault, vm.Models);
        Assert.AreEqual("gpt-5.1-codex-max", vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_HiddenDefaultModelExposesSanitizedReasoningOptions()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "gpt-5" }],
                DefaultModel = "hidden-default",
                DefaultModelInfo = new ModelInfo
                {
                    Id = "hidden-default",
                    DefaultReasoningEffort = "high",
                    SupportedReasoningEfforts =
                    [
                        new ReasoningEffortInfo
                        {
                            Id = "high",
                            Description = "**Deep**\u001b[31m <script>bad</script>",
                        },
                    ],
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();

        Assert.AreEqual("hidden-default", vm.SelectedModel);
        Assert.IsTrue(vm.HasReasoningEfforts);
        Assert.AreEqual("", vm.ReasoningEfforts[0].Id);
        Assert.AreEqual("Default", vm.ReasoningEfforts[0].DisplayText);
        Assert.AreEqual("high", vm.ReasoningEfforts[1].Id);
        Assert.AreEqual("High", vm.ReasoningEfforts[1].DisplayText);
        Assert.IsFalse(vm.ReasoningEfforts[1].Description.Contains('\u001b'));
        Assert.IsFalse(vm.ReasoningEfforts[1].Description.Contains("script", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task ChatViewModel_ReasoningFallbackDoesNotOverwritePersistedChoice()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ReasoningEffortId = "high" });
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("model-high", "high"), ModelWithReasoning("model-low", "low")],
                DefaultModel = "model-high",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        await vm.PopulateModelsAsync();

        Assert.AreEqual("high", vm.SelectedReasoningEffortId);
        vm.SelectedModel = "model-low";
        Assert.AreEqual(ReasoningEffortCatalog.DefaultId, vm.SelectedReasoningEffortId);
        Assert.AreEqual("high", store.Settings.ReasoningEffortId);
        vm.SelectedModel = "model-high";
        Assert.AreEqual("high", vm.SelectedReasoningEffortId);
    }

    [TestMethod]
    public async Task ChatViewModel_PersistentReasoningUsesCanonicalValueForDefaultAndPlanTurns()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true, ReasoningEffortId = "HIGH" });
        var bridge = new FakeWorkerBridge
        {
            ExperimentalApi = true,
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("gpt-5", "high")],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        await SendMessageAsync(vm, "default turn", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasEffort);
        Assert.AreEqual("high", bridge.LastStartTurnRequest.Effort);
        vm.ComposerText = "/plan plan turn";
        await InvokeComposerSendAsync(vm);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasEffort);
        Assert.AreEqual("high", bridge.LastStartTurnRequest.Effort);
        Assert.AreEqual("high", bridge.LastStartTurnRequest.CollaborationMode!.ReasoningEffort);
    }

    [TestMethod]
    public async Task ChatViewModel_ServiceTiersUseHiddenDefaultMetadataAndSanitizeCatalogText()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "visible" }],
                DefaultModel = "hidden-default",
                DefaultModelInfo = new ModelInfo
                {
                    Id = "hidden-default",
                    DefaultServiceTier = "<script>standard</script>",
                    ServiceTiers =
                    [
                        new ServiceTierInfo { Id = "standard", Name = "Standard", Description = "Normal queue" },
                        new ServiceTierInfo { Id = "FAST", Name = "<b>Fast</b>", Description = "<script>bad()</script> Low latency" },
                        new ServiceTierInfo { Id = "fast", Name = "Duplicate" },
                        new ServiceTierInfo { Id = "<script>ultra</script>" },
                    ],
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        string[] expectedIds = ["", "standard", "FAST", "<script>ultra</script>"];
        CollectionAssert.AreEqual(expectedIds, vm.ServiceTiers.Select(option => option.Id).ToArray());
        Assert.AreEqual("Fast", vm.ServiceTiers[2].DisplayText);
        Assert.IsFalse(vm.ServiceTiers[2].Description.Contains("<script>", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(vm.ServiceTiers[0].Description.Contains("<script>", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(vm.ServiceTiers[0].AutomationName.Contains("<script>", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(vm.ServiceTiers[3].DisplayText.Contains('<'));
        Assert.IsFalse(vm.ServiceTiers[3].AutomationName.Contains('<'));
    }

    [TestMethod]
    public async Task ChatViewModel_ServiceTierSelectionPreservesUnsupportedPersistedIdAcrossModels()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ServiceTierId = "FAST" });
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "fast-model", ServiceTiers = [new ServiceTierInfo { Id = "fast" }] },
                    new ModelInfo { Id = "standard-model", ServiceTiers = [new ServiceTierInfo { Id = "standard" }] },
                ],
                DefaultModel = "fast-model",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        await vm.PopulateModelsAsync();
        Assert.AreEqual("fast", vm.SelectedServiceTierId);

        vm.SelectedModel = "standard-model";
        Assert.AreEqual(ServiceTierCatalog.DefaultId, vm.SelectedServiceTierId);
        Assert.AreEqual("FAST", store.Settings.ServiceTierId);

        vm.SelectedModel = "fast-model";
        Assert.AreEqual("fast", vm.SelectedServiceTierId);
    }

    [TestMethod]
    public async Task ChatViewModel_PersistentServiceTierUsesCanonicalValueForNormalAndPlanTurns()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true, ServiceTierId = "FAST" });
        var bridge = new FakeWorkerBridge
        {
            ExperimentalApi = true,
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "gpt-5", ServiceTiers = [new ServiceTierInfo { Id = "fast" }] }],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        await SendMessageAsync(vm, "normal", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasServiceTier);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest.ServiceTier);

        vm.ComposerText = "/plan direct plan";
        await InvokeComposerSendAsync(vm);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasServiceTier);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest.ServiceTier);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_PopulateModels_KeepsFallbackSeedsWhenWorkerReturnsEmpty()
    {
        var bridge = new FakeWorkerBridge { ModelListResult = new ListModelsResult() };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        string[] originalModels = vm.Models.ToArray();
        string? originalSelection = vm.SelectedModel;

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(originalModels, vm.Models);
        Assert.AreEqual(originalSelection, vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_PopulateModels_RefreshNeverInvalidatesSelection()
    {
        // Remote UI mirrors every collection change to a VS-process proxy where the TwoWay
        // SelectedItem binding writes null back if the selection ever leaves the list. The
        // refresh must therefore never reset the list, and whenever an entry is removed the
        // current selection must already point at a surviving entry.
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "gpt-5.5" },
                    new ModelInfo { Id = "gpt-5.4" },
                    new ModelInfo { Id = "gpt-5.4-mini" },
                ],
                DefaultModel = "gpt-5.5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var violations = new List<string>();
        vm.Models.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                violations.Add("Reset raised");
            }
            else if (e.Action == NotifyCollectionChangedAction.Remove
                && (vm.SelectedModel is null || !vm.Models.Contains(vm.SelectedModel)))
            {
                violations.Add($"Selection '{vm.SelectedModel}' invalid after removing '{e.OldItems![0]}'");
            }
        };

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(ExpectedRefreshedModels, vm.Models);
        Assert.AreEqual("gpt-5.5", vm.SelectedModel);
        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void ChatViewModel_SelectedModel_IgnoresNullWriteBackWhileModelsExist()
    {
        // The VS-side ComboBox can write null back through the TwoWay binding while the list
        // is being refreshed; that late write-back must not blank a valid selection.
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        string? before = vm.SelectedModel;
        Assert.IsNotNull(before);

        vm.SelectedModel = null;

        Assert.AreEqual(before, vm.SelectedModel);
    }

    [TestMethod]
    public void ChatViewModel_SelectedModel_AllowsNullWhenCurrentSelectionAlreadyInvalid()
    {
        // If the current selection no longer exists in Models, a null is not a stale
        // write-back to guard against -- it's a legitimate clear, and must go through so the
        // VM does not get stuck holding a value the picker can no longer display.
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        vm.Models.Clear();
        Assert.IsFalse(vm.Models.Contains(vm.SelectedModel!));

        vm.SelectedModel = null;

        Assert.IsNull(vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_PopulateModels_ReordersExistingEntriesToMatchCatalogOrder()
    {
        // The merge must reorder entries that already exist in Models (not just insert new
        // ones), so the dropdown order tracks the app-server catalog order across refreshes.
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo { Id = "gpt-5-codex" },
                    new ModelInfo { Id = "gpt-5" },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        CollectionAssert.AreEqual(ExpectedWorkerModels, vm.Models);

        bridge.ModelListResult = new ListModelsResult
        {
            Models =
            [
                new ModelInfo { Id = "gpt-5" },
                new ModelInfo { Id = "gpt-5-codex" },
                new ModelInfo { Id = "gpt-5-mini" },
            ],
            DefaultModel = "gpt-5",
        };

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(ExpectedReorderedModels, vm.Models);
        Assert.AreEqual("gpt-5", vm.SelectedModel);
    }

    [TestMethod]
    [DataRow("Agent", null)]
    [DataRow("Chat", "never")]
    [DataRow("Unknown", null)]
    public void ChatViewModel_MapModeToApprovalPolicy_MapsSupportedModes(string mode, string? expected)
    {
        Assert.AreEqual(expected, ChatViewModel.MapModeToApprovalPolicy(mode));
    }

    [TestMethod]
    [DataRow("Agent", null)]
    [DataRow("Chat", "readOnly")]
    [DataRow("Unknown", null)]
    public void ChatViewModel_MapModeToSandbox_MapsSupportedModes(string mode, string? expected)
    {
        Assert.AreEqual(expected, ChatViewModel.MapModeToSandbox(mode));
    }

    [TestMethod]
    public async Task ChatViewModel_SendMessage_PassesSelectedModelAndModeToStartTurn()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1", ModelProviderId = "azure" };
        vm.SelectedModel = "gpt-5";
        vm.SelectedMode = "Chat";

        await SendMessageAsync(vm, "hello", clearComposer: false);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("thread-1", bridge.LastStartTurnRequest!.ThreadId);
        Assert.AreEqual("azure", bridge.LastStartTurnRequest.ModelProviderId);
        Assert.AreEqual("hello", bridge.LastStartTurnRequest.Text);
        Assert.AreEqual("gpt-5", bridge.LastStartTurnRequest.Model);
        Assert.AreEqual("never", bridge.LastStartTurnRequest.ApprovalPolicy);
        Assert.AreEqual("user", bridge.LastStartTurnRequest.ApprovalsReviewer);
        Assert.AreEqual("readOnly", bridge.LastStartTurnRequest.SandboxMode);
    }

    [TestMethod]
    public async Task ChatViewModel_SendMessage_UsesAgentPresetForAgentMode()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }))
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            SelectedModel = "gpt-5-codex",
            SelectedMode = "Agent",
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await AwaitApprovalOperationsAsync(vm);

        await SendMessageAsync(vm, "hello", clearComposer: false);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("thread-1", bridge.LastStartTurnRequest!.ThreadId);
        Assert.AreEqual("gpt-5-codex", bridge.LastStartTurnRequest.Model);
        Assert.AreEqual("on-request", bridge.LastStartTurnRequest.ApprovalPolicy);
        Assert.AreEqual("user", bridge.LastStartTurnRequest.ApprovalsReviewer);
        Assert.AreEqual("workspaceWrite", bridge.LastStartTurnRequest.SandboxMode);
    }

    [TestMethod]
    public void ChatViewModel_ApprovalModesUseStableIdsAndCustomDefault()
    {
        var store = new MemorySettingsStore(new ExtensionSettings());
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: store);

        CollectionAssert.AreEqual(
            ExpectedApprovalModes,
            vm.ApprovalModes.Select(static mode => mode.Id).ToArray());
        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        Assert.AreEqual("Custom (config.toml)", vm.DesiredApprovalModeText);
        Assert.IsNotNull(typeof(ApprovalModeOption).GetProperty(nameof(ApprovalModeOption.Id))!
            .GetCustomAttribute<DataMemberAttribute>());
        Assert.IsNotNull(typeof(ApprovalModeOption).GetProperty(nameof(ApprovalModeOption.Source))!
            .GetCustomAttribute<DataMemberAttribute>());
    }

    [TestMethod]
    public async Task ChatViewModel_EffectiveApprovalModePrefersCurrentServerStateAndUsesHistorySnapshot()
    {
        const string threadId = "thread-effective-approval";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary
            {
                Id = threadId,
                EffectiveApprovalState = new EffectiveApprovalState { ActivePermissionProfile = "cached-profile" },
            },
        };

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = threadId,
            EffectiveApprovalState = new EffectiveApprovalState { ActivePermissionProfile = "server-profile" },
        });

        Assert.AreEqual("Permission profile: server-profile", vm.EffectiveApprovalModeText);
        Assert.IsNull(typeof(ChatViewModel).GetMethod("GetSelectedEffectivePermissions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null), "A status value without its conversation ID is display-only and cannot authorize permission-sensitive actions.");

        vm.SelectedThread = new ThreadSummary
        {
            Id = "history-thread",
            EffectiveApprovalState = new EffectiveApprovalState { ActivePermissionProfile = "cached-history-profile" },
        };

        Assert.AreEqual("Permission profile: cached-history-profile", vm.EffectiveApprovalModeText);
    }

    [TestMethod]
    public async Task ChatViewModel_FullAccessRequiresConfirmationBeforePersistence()
    {
        var store = new MemorySettingsStore(new ExtensionSettings());
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: store);

        vm.SelectedApprovalModeId = "full";

        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        Assert.AreEqual("custom", store.Settings.ApprovalModeId);
        StringAssert.Contains(vm.ApprovalModeConfirmationText, "without any request reaching");

        vm.ConfirmApprovalModeCommand.Execute(null);
        await WaitForAsync(() => !vm.HasApprovalModeConfirmation);

        Assert.AreEqual("full", vm.SelectedApprovalModeId);
        Assert.AreEqual("custom", store.Settings.ApprovalModeId, "A threadless selection must not change the global default.");
    }

    [TestMethod]
    public void ChatViewModel_SavedFullAccessFallsBackUntilReconfirmed()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "full" });
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: store);

        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.AreEqual("Full access", vm.DesiredApprovalModeText);
    }

    [TestMethod]
    public async Task ChatViewModel_PermissionProfileUsesExclusiveTurnOverride()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "permission:workspace-safe" });
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles =
                [
                    new PermissionProfileInfo { Id = "workspace-safe", Description = "Workspace only", Allowed = true },
                    new PermissionProfileInfo { Id = "blocked", Allowed = false },
                ],
            },
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "thread-custom" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual(string.Empty, vm.SelectedApprovalModeId, "A selected thread cannot restore before account verification.");
        Assert.AreEqual("Loading", vm.ApprovalModes.Single(mode => mode.Id == "permission:workspace-safe").Source);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await vm.PopulatePermissionProfilesAsync();
        await AwaitApprovalOperationsAsync(vm);

        await SendMessageAsync(vm, "hello", clearComposer: false);

        Assert.AreEqual("permission:workspace-safe", vm.SelectedApprovalModeId);
        Assert.IsFalse(vm.ApprovalModes.Any(mode => mode.Id == "permission:blocked"));
        Assert.AreEqual("workspace-safe", bridge.LastStartTurnRequest!.Permissions);
        Assert.IsNull(bridge.LastStartTurnRequest.ApprovalPolicy);
        Assert.IsNull(bridge.LastStartTurnRequest.ApprovalsReviewer);
        Assert.IsNull(bridge.LastStartTurnRequest.SandboxMode);

        vm.SelectedApprovalModeId = "custom";
        Assert.IsTrue(vm.HasApprovalModeConfirmation);
        Assert.AreEqual("permission:workspace-safe", store.Settings.ApprovalModeId);
        await RunCommandAsync(vm.ConfirmApprovalModeCommand);
        await AwaitApprovalOperationsAsync(vm);
        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        Assert.AreEqual("thread-custom", vm.SelectedThread?.Id);
        Assert.AreEqual("permission:workspace-safe", store.Settings.ApprovalModeId,
            "Changing one thread must not change the global default.");
    }

    [TestMethod]
    public void ChatViewModel_WhitespacePermissionProfileIdFallsBackToCustom()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "permission: workspace-safe " });

        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: store);

        Assert.AreEqual("custom", vm.SelectedApprovalModeId);
        Assert.AreEqual("custom", store.Settings.ApprovalModeId);
        Assert.IsFalse(vm.ApprovalModes.Any(mode => mode.Id.StartsWith("permission:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_PermissionsErrorListsRuntimeProfileStableIds()
    {
        var bridge = new FakeWorkerBridge
        {
            PermissionProfilesResult = new ListPermissionProfilesResult
            {
                Profiles = [new PermissionProfileInfo { Id = "workspace-safe", Allowed = true }],
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await vm.PopulatePermissionProfilesAsync();

        MethodInfo executePermissions = typeof(ChatViewModel).GetMethod(
            "ExecutePermissionsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        bool succeeded = await (Task<bool>)executePermissions.Invoke(vm, ["unknown-mode"])!;

        Assert.IsFalse(succeeded);
        StringAssert.Contains(vm.Items.Last().Text, "permission:workspace-safe");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChatViewModel_StatusSlashCommand_OnlyDisplaysResultInConversation(bool useCommandChip)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);

        if (useCommandChip)
        {
            vm.SlashCommands.ShowSuggestions([new SlashCommandSuggestionDescriptor("/status", "Show status")]);
            await RunCommandAsync(vm.SlashCommands.AcceptSuggestionCommand);
            Assert.IsTrue(vm.SlashCommands.HasActiveCommand);
            await RunCommandAsync(vm.SlashCommands.ExecuteCommand);
            Assert.IsFalse(vm.SlashCommands.HasActiveCommand);
        }
        else
        {
            vm.ComposerText = "/status";
            await InvokeComposerSendAsync(vm);
        }

        ChatItemViewModel[] statusItems = vm.Items
            .Where(static item => item.Role == "Status" && item.Text.Contains("Connection: Ready", StringComparison.Ordinal))
            .ToArray();
        Assert.HasCount(1, statusItems);
        StringAssert.Contains(statusItems[0].Text, "Thread: thread-1");
        StringAssert.Contains(statusItems[0].Text, "Effective permissions:");
        StringAssert.Contains(statusItems[0].Text, "Next-turn sandbox:");
        Assert.AreEqual(LocalizedStrings.Get("SlashCommand.StatusDisplayed"), vm.SlashCommands.StatusAnnouncement);
        Assert.IsFalse(vm.SlashCommands.StatusAnnouncement.Contains("Connection:", StringComparison.Ordinal), "The full status belongs in the conversation.");
        Assert.AreEqual(string.Empty, vm.ComposerText);
    }

    [TestMethod]
    public async Task ChatViewModel_RepeatedStatusSlashCommand_ReannouncesTheShortStatus()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);

        // Execute directly to avoid suggestion selection changing the live-region text between calls.
        MethodInfo executeStatus = typeof(ChatViewModel).GetMethod(
            "ExecuteStatusAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ExecuteStatusAsync.");
        Assert.IsTrue(await (Task<bool>)executeStatus.Invoke(vm, ["thread-1"])!);

        var announcements = new List<string>();
        vm.SlashCommands.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SlashCommandPresentationViewModel.StatusAnnouncement))
            {
                announcements.Add(vm.SlashCommands.StatusAnnouncement);
            }
        };

        Assert.IsTrue(await (Task<bool>)executeStatus.Invoke(vm, ["thread-1"])!);

        Assert.IsTrue(announcements.Contains(string.Empty), "Clear the previous live-region value before announcing again.");
        Assert.AreEqual(LocalizedStrings.Get("SlashCommand.StatusDisplayed"), announcements.Last());
        Assert.HasCount(2, vm.Items.Where(static item => item.Role == "Status" && item.Text.Contains("Connection: Ready", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChatViewModel_PermissionsSlashCommand_StillAnnouncesItsStatus(bool useCommandChip)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);

        var announcements = new List<string>();
        vm.SlashCommands.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SlashCommandPresentationViewModel.StatusAnnouncement))
            {
                announcements.Add(vm.SlashCommands.StatusAnnouncement);
            }
        };

        if (useCommandChip)
        {
            vm.SlashCommands.ShowSuggestions([new SlashCommandSuggestionDescriptor("/permissions", "Show permissions")]);
            await RunCommandAsync(vm.SlashCommands.AcceptSuggestionCommand);
            await RunCommandAsync(vm.SlashCommands.ExecuteCommand);
            StringAssert.Contains(vm.SlashCommands.StatusAnnouncement, "Desired permissions:");
        }
        else
        {
            vm.ComposerText = "/permissions";
            await InvokeComposerSendAsync(vm);
        }

        Assert.IsTrue(announcements.Any(static message => message.Contains("Desired permissions:", StringComparison.Ordinal)));
        StringAssert.Contains(vm.Items.Last().Text, "Desired permissions:");
    }

    [TestMethod]
    public async Task ChatViewModel_StatusSlashCommand_DoesNotSteerActiveTurn()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitsResult = new RateLimitsResult
            {
                RateLimits = new RateLimitInfo
                {
                    Primary = new() { UsedPercent = 20, WindowDurationMinutes = 300 },
                    Secondary = new() { UsedPercent = 50, WindowDurationMinutes = 10_080 },
                    Credits = new() { HasCredits = true, Balance = "12.50" },
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            ComposerText = "/status",
        };
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);
        int rateLimitCallsBeforeStatus = bridge.RateLimitCallCount;
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        await InvokeComposerSendAsync(vm);

        Assert.IsNull(bridge.LastSteerTurnRequest);
        Assert.AreEqual(rateLimitCallsBeforeStatus + 1, bridge.RateLimitCallCount);
        StringAssert.Contains(vm.Items.Last().Text, "5-hour limit: 80% remaining");
        StringAssert.Contains(vm.Items.Last().Text, "Weekly limit: 50% remaining");
        StringAssert.Contains(vm.Items.Last().Text, "Credits: 12.50");
        Assert.AreEqual(string.Empty, vm.ComposerText);
    }

    [TestMethod]
    public async Task ChatViewModel_DoubleSlashSteersLiteralSlashPrompt()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            ComposerText = "//status",
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        await InvokeComposerSendAsync(vm);

        Assert.IsNotNull(bridge.LastSteerTurnRequest);
        Assert.AreEqual("/status", bridge.LastSteerTurnRequest!.Text);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanWithPrompt_StaysEnabledForFollowingTurns()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedModel = "gpt-5",
            ComposerText = "/plan design the change",
        };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
        });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };

        await InvokeComposerSendAsync(vm);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("design the change", bridge.LastStartTurnRequest!.Text);
        Assert.IsNotNull(bridge.LastStartTurnRequest.CollaborationMode);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest.CollaborationMode!.Mode);
        Assert.IsTrue(vm.PlanModeEnabled);
        await SendMessageAsync(vm, "continue planning", clearComposer: false);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanWithoutPrompt_StaysEnabledUntilExplicitlyDisabled()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            ComposerText = "/plan",
        };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
        });

        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "first", clearComposer: false);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.IsNotNull(bridge.LastStartTurnRequest!.CollaborationMode);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest.CollaborationMode!.Mode);
        Assert.IsTrue(vm.PlanModeEnabled);

        await SendMessageAsync(vm, "second", clearComposer: false);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);

        vm.PlanModeEnabled = false;
        await SendMessageAsync(vm, "third", clearComposer: false);

        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        await SendMessageAsync(vm, "fourth", clearComposer: false);
        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanMode_IsolatedBySelectedThread()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedThread = new ThreadSummary { Id = "thread-plan" };

        vm.PlanModeEnabled = true;
        vm.SelectedThread = new ThreadSummary { Id = "thread-default" };
        Assert.IsFalse(vm.PlanModeEnabled);

        vm.PlanModeEnabled = false;
        vm.SelectedThread = new ThreadSummary { Id = "thread-plan" };
        Assert.IsTrue(vm.PlanModeEnabled);

        vm.SelectedThread = new ThreadSummary { Id = "thread-default" };
        Assert.IsFalse(vm.PlanModeEnabled);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChatViewModel_TransientRecoveryRestoresPlanModeOnlyAfterReconnecting(bool reconnected)
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        vm.SelectedThread = new ThreadSummary { Id = "thread-plan" };
        vm.PlanModeEnabled = true;
        vm.SelectedThread = new ThreadSummary { Id = "thread-default" };
        Assert.IsFalse(vm.PlanModeEnabled);

        // Mirrors HandleConnectionLostAsync, then the replacement Worker reports a new owner
        // partition (every attempt gets one), which clears owner-scoped state.
        InvokePrivate(vm, "CapturePlanModeForRecovery");
        await bridge.PublishStateAsync(OwnerStatus("owner-a-recovered", 2, 5));
        Assert.IsFalse(vm.PlanModeEnabled);
        await InvokeFinishRecoveryAsync(vm, reconnected ? ConnectionRecoveryOutcome.Reconnected : ConnectionRecoveryOutcome.Stopped);

        vm.SelectedThread = new ThreadSummary { Id = "thread-plan" };
        Assert.AreEqual(
            reconnected,
            vm.PlanModeEnabled,
            "Plan selections survive a recovery that reconnects to the validated target, and only that.");
        vm.SelectedThread = new ThreadSummary { Id = "thread-default" };
        Assert.IsFalse(vm.PlanModeEnabled);
    }

    [TestMethod]
    public async Task ChatViewModel_TransientRecoveryAppliesReplacementWorkerWithLowerGenerations()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "gpt-6-luna" }],
                DefaultModel = "gpt-6-luna",
            },
        };
        WorkerStatus recovered = OwnerStatus("worker-b-owner", 2, 1);
        recovered.CodexVersion = SupportedCodexVersions.Target;
        var replacement = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(recovered),
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "gpt-6.1-sol" }, new ModelInfo { Id = "gpt-6-luna" }],
                DefaultModel = "gpt-6.1-sol",
            },
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "thread-recovered" }],
            }),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => replacement);
        SetWorkingDirectory(vm, Path.GetTempPath());

        // The retired Worker restarted its app-server before it exited, so its owner and connection
        // generations are higher than the ones a fresh replacement Worker process starts from.
        await bridge.PublishStateAsync(OwnerStatus("worker-a-owner", 4, 3));
        await vm.PopulateModelsAsync();
        Assert.AreEqual("gpt-6-luna", vm.SelectedModel);
        WorkerStatus degraded = OwnerStatus("worker-a-owner", 4, 3);
        degraded.State = WorkerConnectionState.Degraded;
        degraded.RecoveryFailureKind = WorkerRecoveryFailureKind.WorkerProcessExit;
        await bridge.PublishStateAsync(degraded);

        MethodInfo method = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [bridge, WorkerRecoveryFailureKind.WorkerProcessExit])!;

        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
        Assert.AreEqual("worker-b-owner", vm.Status.Target!.StatePartitionFingerprint);
        Assert.AreEqual(2, vm.Status.Target.OwnerGeneration);
        Assert.IsFalse(vm.IsRecovering);
        Assert.AreEqual("thread-recovered", vm.Threads.Single().Id);
        Assert.AreEqual(1, replacement.ModelListCallCount, "A replacement owner must load its own catalog before recovery completes.");
        string[] expectedModels = ["gpt-6.1-sol", "gpt-6-luna"];
        CollectionAssert.AreEqual(expectedModels, vm.Models.ToArray());
        Assert.AreEqual("gpt-6-luna", vm.SelectedModel, "Keep the draft's model when the replacement still offers it.");

        await RunCommandAsync(vm.NewThreadCommand);
        CollectionAssert.AreEqual(expectedModels, vm.Models.ToArray());
        Assert.AreEqual("gpt-6-luna", vm.SelectedModel);
        Assert.AreEqual(1, replacement.ModelListCallCount, "A new conversation preserves the initialized catalog.");

        // Later replacement notifications stay current instead of being dropped as stale.
        WorkerStatus busy = OwnerStatus("worker-b-owner", 2, 1);
        busy.State = WorkerConnectionState.Busy;
        await replacement.PublishStateAsync(busy);
        Assert.AreEqual(WorkerConnectionState.Busy, vm.Status.State);
    }

    [TestMethod]
    public async Task ChatViewModel_QueuedPlanWaitsForItsSelectedThread()
    {
        const string threadA = "thread-plan-queue";
        const string threadB = "thread-current";
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = threadB },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadB });
        await RunCommandAsync(vm.JoinThreadCommand);

        // A queued invocation must wait for its own thread to be selected and joined.
        bool started = await InvokeExecutePlanAsync(vm, threadA, "plan the queued change");
        Assert.IsFalse(started);
        Assert.IsNull(bridge.LastStartTurnRequest);
        Assert.IsFalse(vm.PlanModeEnabled, "The selected thread B composer must not inherit thread A's queued Plan mode.");

        vm.SelectedThread = new ThreadSummary { Id = threadA };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadA });
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsTrue(await InvokeExecutePlanAsync(vm, threadA, "plan the queued change"));
        Assert.AreEqual(threadA, bridge.LastStartTurnRequest!.ThreadId);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest.CollaborationMode!.Mode);
        await SendMessageAsync(vm, "continue A", clearComposer: false);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);

        vm.SelectedThread = new ThreadSummary { Id = threadB };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadB });
        await RunCommandAsync(vm.JoinThreadCommand);
        await SendMessageAsync(vm, "continue B", clearComposer: false);
        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanMode_ToggleDuringStartAppliesToNextTurnOnly()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.StartTurnHandler = async (_, _) =>
        {
            startEntered.TrySetResult();
            await WaitForAsync(() => releaseStart.Task.IsCompleted);
            return "turn-1";
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            PlanModeEnabled = true,
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        Task firstSend = SendMessageAsync(vm, "first", clearComposer: false);
        await WaitForAsync(() => startEntered.Task.IsCompleted);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        vm.PlanModeEnabled = false;
        releaseStart.SetResult("turn-1");
        await firstSend;

        bridge.StartTurnHandler = null;
        await SendMessageAsync(vm, "second", clearComposer: false);
        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanMode_RemainsEnabledWhenTurnStartFails()
    {
        var bridge = new FakeWorkerBridge { StartTurnException = new InvalidOperationException("simulated failure"), ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.PlanModeEnabled = true;

        await SendMessageAsync(vm, "fails", clearComposer: false);
        Assert.IsTrue(vm.PlanModeEnabled);

        bridge.StartTurnException = null;
        await SendMessageAsync(vm, "retries after review", clearComposer: false);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_QueuedReviewRunsAfterTurnCompletionWithoutSteer()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        vm.ComposerText = "/review uncommitted";
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        await InvokeComposerSendAsync(vm);
        Assert.AreEqual(0, bridge.ReviewCallCount);
        Assert.IsNull(bridge.LastSteerTurnRequest);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
        });
        await WaitForAsync(() => bridge.ReviewCallCount == 1);

        Assert.AreEqual(1, bridge.ReviewCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_QueuedNewThreadCustomReviewRunsAfterTurnCompletionAndJoinsNewConversation()
    {
        var bridge = new FakeWorkerBridge
        {
            StartReviewHandler = (request, _) =>
            {
                Assert.AreEqual(ReviewPlacement.NewThread, request.Placement);
                Assert.AreEqual(ReviewTargetKind.Custom, request.Target.Kind);
                Assert.AreEqual("check the queued review", request.Target.Value);
                return Task.FromResult(new StartReviewResult
                {
                    ReviewThreadId = "thread-review",
                    TurnId = "turn-review",
                    CreatedThread = new ThreadSummary
                    {
                        Id = "thread-review",
                        ModelProviderId = "azure",
                        ModelProviderName = "Azure",
                    },
                });
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.SelectedThread = new ThreadSummary
        {
            Id = "thread-1",
            ModelProviderId = "openai",
            ModelProviderName = "OpenAI",
        };
        var providerHeaderNotifications = new List<string?>();
        vm.PropertyChanged += (_, args) => providerHeaderNotifications.Add(args.PropertyName);
        vm.ComposerText = "/review --new-thread custom check the queued review";
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        await InvokeComposerSendAsync(vm);
        Assert.AreEqual(0, bridge.ReviewCallCount);
        Assert.IsNull(bridge.LastSteerTurnRequest);
        providerHeaderNotifications.Clear();

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
        });
        await WaitForAsync(() => bridge.ReviewCallCount == 1 && vm.SelectedThread?.Id == "thread-review");

        Assert.AreEqual(1, bridge.ReviewCallCount);
        Assert.IsTrue(vm.IsThreadJoined);
        Assert.IsTrue(vm.Threads.Any(thread => thread.Id == "thread-review"));
        Assert.AreEqual("Azure", vm.CurrentModelProviderName);
        CollectionAssert.Contains(providerHeaderNotifications, nameof(ChatViewModel.CurrentModelProviderName));
        CollectionAssert.Contains(providerHeaderNotifications, nameof(ChatViewModel.ShowCurrentModelProviderName));
    }

    [TestMethod]
    public async Task ChatViewModel_NextTurnSettings_ApplyOnlyToNextSuccessfulTurn()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "gpt-5",
                        SupportedReasoningEfforts = [new ReasoningEffortInfo { Id = "high" }],
                        ServiceTiers = [new ServiceTierInfo { Id = "fast" }],
                    },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);
        vm.ComposerText = "/reasoning high";
        await InvokeComposerSendAsync(vm);

        await SendMessageAsync(vm, "first", clearComposer: false);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest!.ServiceTier);
        Assert.AreEqual("high", bridge.LastStartTurnRequest.Effort);

        await SendMessageAsync(vm, "second", clearComposer: false);

        Assert.IsNull(bridge.LastStartTurnRequest!.ServiceTier);
        Assert.IsTrue(bridge.LastStartTurnRequest.HasServiceTier);
        Assert.IsNull(bridge.LastStartTurnRequest.Effort);

        await SendMessageAsync(vm, "third", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasServiceTier);
    }

    [TestMethod]
    public async Task ChatViewModel_FastOverrideSurvivesFailureAndRestoresPersistentTier()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ServiceTierId = "standard" });
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "gpt-5",
                        ServiceTiers = [new ServiceTierInfo { Id = "standard" }, new ServiceTierInfo { Id = "Fast" }],
                    },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveServiceTier = "standard",
        });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1", EffectiveServiceTier = "standard" };
        await RunCommandAsync(vm.JoinThreadCommand);
        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);

        bridge.StartTurnException = new InvalidOperationException("start failed");
        await SendMessageAsync(vm, "fails", clearComposer: false);
        Assert.IsTrue(vm.Items.Any(static item => item.IsDeliveryUnknown));
        Assert.AreEqual("Fast", bridge.LastStartTurnRequest!.ServiceTier);
        Assert.IsTrue(vm.HasPermissionRecoveryHold, "An unknown start requires explicit review.");
        int attempts = bridge.StartTurnCallCount;
        await SendMessageAsync(vm, "blocked until review", clearComposer: false);
        Assert.AreEqual(attempts, bridge.StartTurnCallCount);
        await RunCommandAsync(vm.DiscardPermissionRecoveryCommand);
        bridge.StartTurnException = null;
        await SendMessageAsync(vm, "fast succeeds", clearComposer: false);
        Assert.AreEqual(attempts + 1, bridge.StartTurnCallCount);
        Assert.AreEqual("Fast", bridge.LastStartTurnRequest!.ServiceTier);
        vm.ComposerText = "/status";
        await InvokeComposerSendAsync(vm);
        StringAssert.Contains(vm.Items[^1].Text, "Desired service tier: standard");
        StringAssert.Contains(vm.Items[^1].Text, "Effective service tier: standard");
        StringAssert.Contains(vm.Items[^1].Text, "Next-turn service tier: standard");
        await SendMessageAsync(vm, "restore", clearComposer: false);
        Assert.AreEqual("standard", bridge.LastStartTurnRequest!.ServiceTier);
        await SendMessageAsync(vm, "stable", clearComposer: false);
        Assert.AreEqual("standard", bridge.LastStartTurnRequest!.ServiceTier);
    }

    [TestMethod]
    public async Task ChatViewModel_FastOverrideIsIsolatedByThread()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ServiceTierId = "standard" });
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "gpt-5",
                        ServiceTiers = [new ServiceTierInfo { Id = "standard" }, new ServiceTierInfo { Id = "fast" }],
                    },
                ],
                DefaultModel = "gpt-5",
            },
        };
        var thread1 = new ThreadSummary { Id = "thread-1", EffectiveServiceTier = "standard" };
        var thread2 = new ThreadSummary { Id = "thread-2", EffectiveServiceTier = "standard" };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store) { SelectedThread = thread1 };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);

        vm.SelectedThread = thread2;
        await SendMessageAsync(vm, "thread two", clearComposer: false);
        Assert.AreEqual("standard", bridge.LastStartTurnRequest!.ServiceTier);
        vm.SelectedThread = thread1;
        await SendMessageAsync(vm, "thread one", clearComposer: false);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest!.ServiceTier);
    }

    [TestMethod]
    public async Task ChatViewModel_RepeatedFastOverridePreservesInheritedRestoreTarget()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "gpt-5",
                        ServiceTiers = [new ServiceTierInfo { Id = "standard" }, new ServiceTierInfo { Id = "fast" }],
                    },
                ],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1", EffectiveServiceTier = "standard" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveServiceTier = "standard",
        });

        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "first fast", clearComposer: false);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest!.ServiceTier);

        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "second fast", clearComposer: false);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest!.ServiceTier);

        await SendMessageAsync(vm, "restore", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasServiceTier);
        Assert.AreEqual("standard", bridge.LastStartTurnRequest.ServiceTier);

        await SendMessageAsync(vm, "inherit", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasServiceTier);
    }

    [TestMethod]
    public async Task ChatViewModel_FastOverrideAndRestoreWaitForSupportedModel()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "tier-model",
                        ServiceTiers = [new ServiceTierInfo { Id = "standard" }, new ServiceTierInfo { Id = "fast" }],
                    },
                    new ModelInfo { Id = "plain-model" },
                ],
                DefaultModel = "tier-model",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1", EffectiveServiceTier = "standard" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveServiceTier = "standard",
        });

        vm.ComposerText = "/fast";
        await InvokeComposerSendAsync(vm);
        vm.SelectedModel = "plain-model";
        await SendMessageAsync(vm, "unsupported fast", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasServiceTier);

        vm.SelectedModel = "tier-model";
        await SendMessageAsync(vm, "supported fast", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasServiceTier);
        Assert.AreEqual("fast", bridge.LastStartTurnRequest.ServiceTier);

        vm.SelectedModel = "plain-model";
        await SendMessageAsync(vm, "unsupported restore", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasServiceTier);

        vm.SelectedModel = "tier-model";
        await SendMessageAsync(vm, "supported restore", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasServiceTier);
        Assert.AreEqual("standard", bridge.LastStartTurnRequest.ServiceTier);
    }

    [TestMethod]
    public async Task ChatViewModel_ReasoningSlashIsCanonicalThreadScopedAndRestoresStickySetting()
    {
        var store = new MemorySettingsStore(new ExtensionSettings());
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("gpt-5", "medium", "high")],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveReasoningEffort = "medium",
        });

        vm.ComposerText = "/reasoning HIGH";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "override", clearComposer: false);
        Assert.AreEqual("high", bridge.LastStartTurnRequest!.Effort);
        vm.ComposerText = "/status";
        await InvokeComposerSendAsync(vm);
        StringAssert.Contains(vm.Items[^1].Text, "Next-turn reasoning effort: medium");
        await SendMessageAsync(vm, "restore", clearComposer: false);
        Assert.AreEqual("medium", bridge.LastStartTurnRequest!.Effort);
        await SendMessageAsync(vm, "inherit", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasEffort);
    }

    [TestMethod]
    public async Task ChatViewModel_ReplacingReasoningOverridePreservesPersistentRestoreTarget()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ReasoningEffortId = "high" });
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("gpt-5", "low", "medium", "high", "xhigh")],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveReasoningEffort = "medium",
        });

        vm.ComposerText = "/reasoning xhigh";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "first", clearComposer: false);
        vm.ComposerText = "/reasoning low";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "replacement", clearComposer: false);
        Assert.AreEqual("low", bridge.LastStartTurnRequest!.Effort);
        await SendMessageAsync(vm, "restore", clearComposer: false);
        Assert.AreEqual("high", bridge.LastStartTurnRequest!.Effort);
    }

    [TestMethod]
    public async Task ChatViewModel_ReplacingReasoningOverridePreservesOriginalEffectiveRestore()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("gpt-5", "low", "medium", "high")],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveReasoningEffort = "medium",
        });
        vm.ComposerText = "/reasoning high";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "high", clearComposer: false);
        vm.ComposerText = "/reasoning low";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "low", clearComposer: false);
        Assert.AreEqual("low", bridge.LastStartTurnRequest!.Effort);
        await SendMessageAsync(vm, "restore", clearComposer: false);
        Assert.AreEqual("medium", bridge.LastStartTurnRequest!.Effort);
    }

    [TestMethod]
    public async Task ChatViewModel_ReasoningOverrideAndRestoreWaitForSupportedModel()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models =
                [
                    ModelWithReasoning("reasoning-model", "medium", "high"),
                    new ModelInfo { Id = "plain-model" },
                ],
                DefaultModel = "reasoning-model",
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-1", EffectiveReasoningEffort = "medium" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            EffectiveReasoningEffort = "medium",
        });

        vm.ComposerText = "/reasoning high";
        await InvokeComposerSendAsync(vm);
        vm.SelectedModel = "plain-model";
        await SendMessageAsync(vm, "unsupported override", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasEffort);

        vm.SelectedModel = "reasoning-model";
        await SendMessageAsync(vm, "supported override", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasEffort);
        Assert.AreEqual("high", bridge.LastStartTurnRequest.Effort);

        vm.SelectedModel = "plain-model";
        await SendMessageAsync(vm, "unsupported restore", clearComposer: false);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasEffort);

        vm.SelectedModel = "reasoning-model";
        await SendMessageAsync(vm, "supported restore", clearComposer: false);
        Assert.IsTrue(bridge.LastStartTurnRequest!.HasEffort);
        Assert.AreEqual("medium", bridge.LastStartTurnRequest.Effort);
    }

    [TestMethod]
    public async Task ChatViewModel_StatusReportsUnsupportedPersistedReasoningId()
    {
        var store = new MemorySettingsStore(new ExtensionSettings { ReasoningEffortId = "organization-tier" });
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
            ComposerText = "/status",
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await InvokeComposerSendAsync(vm);
        StringAssert.Contains(vm.Items[^1].Text, "Desired reasoning effort: organization-tier");
        StringAssert.Contains(vm.Items[^1].Text, "Next-turn reasoning effort: (config.toml)");
    }

    [TestMethod]
    public async Task ChatViewModel_FailedTurnDoesNotConsumeReasoningSlashOverride()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelListResult = new ListModelsResult
            {
                Models = [ModelWithReasoning("gpt-5", "high")],
                DefaultModel = "gpt-5",
            },
            StartTurnException = new InvalidOperationException("start failed"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.ComposerText = "/reasoning high";
        await InvokeComposerSendAsync(vm);
        await SendMessageAsync(vm, "fails", clearComposer: false);
        Assert.IsTrue(vm.Items.Any(static item => item.IsDeliveryUnknown));
        bridge.StartTurnException = null;
        await SendMessageAsync(vm, "succeeds", clearComposer: false);
        Assert.AreEqual("high", bridge.LastStartTurnRequest!.Effort);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanModeUnavailableWithoutExperimentalApi()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        vm.PlanModeEnabled = true;
        Assert.IsFalse(vm.IsPlanModeAvailable);
        Assert.IsFalse(vm.PlanModeEnabled, "Plan mode cannot be active without the experimental collaborationMode field.");
        StringAssert.Contains(vm.PlanModeHelpText, "Experimental API");

        bool started = await InvokeExecutePlanAsync(vm, "thread-1", "plan the change");
        Assert.IsFalse(started);
        Assert.IsNull(bridge.LastStartTurnRequest, "/plan must not start a turn the app-server would reject.");

        await SendMessageAsync(vm, "ordinary turn", clearComposer: false);
        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.IsNull(bridge.LastStartTurnRequest!.CollaborationMode, "A non-experimental connection must omit collaborationMode.");

        vm.ExperimentalApiEnabled = true;
        Assert.IsFalse(vm.IsPlanModeAvailable, "The saved setting applies only after reconnecting.");
        StringAssert.Contains(vm.PlanModeHelpText, "after reconnecting");

        bridge.ExperimentalApi = true;
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        Assert.IsTrue(vm.IsPlanModeAvailable);
        Assert.IsTrue(vm.PlanModeEnabled, "The stored selection reappears once the connection supports Plan mode.");
    }

    [TestMethod]
    public async Task ChatViewModel_ExperimentalConnectionKeepsExplicitDefaultAfterSettingIsTurnedOff()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.PlanModeEnabled = true;
        await SendMessageAsync(vm, "plan first", clearComposer: false);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);

        // The setting changes only the next connect; the live connection still negotiated
        // experimentalApi, so Plan stays usable and disabling it must still send default.
        vm.ExperimentalApiEnabled = false;
        Assert.IsTrue(vm.IsPlanModeAvailable);
        vm.PlanModeEnabled = false;
        await SendMessageAsync(vm, "implement now", clearComposer: false);

        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
    }

    [TestMethod]
    public async Task ChatViewModel_MissingModelWithRequiredCollaborationModeKeepsComposerAndSendsNothing()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);
        // A failed or empty model catalog leaves no selection; the picker setter ignores a null
        // write-back while a valid entry is selected, so clear the backing field directly.
        typeof(ChatViewModel).GetField("selectedModel", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, null);
        vm.ComposerText = "keep this draft";

        await SendMessageAsync(vm, "keep this draft", clearComposer: true);

        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.IsFalse(vm.Items.Any(item => item.Role == "You"), "No optimistic user row may be left behind.");
        Assert.IsTrue(vm.Items.Any(item => item.Text.Contains("Select a model", StringComparison.Ordinal)));
        Assert.AreEqual("keep this draft", vm.ComposerText);
    }

    [TestMethod]
    public async Task ChatViewModel_PlanModeAloneDoesNotQuarantineADraft()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));
        vm.PlanModeEnabled = true;

        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));

        Assert.IsNull(vm.QuarantinedDraft, "A setting with an empty composer is not draft content.");
        Assert.IsFalse(vm.PlanModeEnabled);
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadTakesOverThreadlessPlanSelection()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.PlanModeEnabled = true;

        await SendMessageAsync(vm, "start planning", clearComposer: false);

        Assert.IsNotNull(vm.SelectedThread);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        vm.PlanModeEnabled = false;
        InvokePrivate(vm, "CapturePlanModeForRecovery");
        await bridge.PublishStateAsync(OwnerStatus("owner-recovered", 2, 5));
        await InvokeFinishRecoveryAsync(vm, ConnectionRecoveryOutcome.Reconnected);
        Assert.IsNull(vm.SelectedThread);
        Assert.IsFalse(vm.PlanModeEnabled, "The threadless selection moved to the created conversation and must not reappear.");
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadClearsPreviousThreadSlashStatus()
    {
        const string previousThreadId = "previous-goal-thread";
        const string newThreadId = "new-goal-thread";
        var bridge = new FakeWorkerBridge();
        bridge.StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = newThreadId });
        var newGoalRead = new TaskCompletionSource<ThreadGoalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.GetThreadGoalHandler = (request, _) =>
        {
            if (string.Equals(request.ThreadId, newThreadId, StringComparison.Ordinal))
            {
                newGoalRead.TrySetResult(request);
            }

            return Task.FromResult(new ThreadGoalResult
            {
                Goal = new ThreadGoalInfo
                {
                    ThreadId = request.ThreadId,
                    Objective = string.Equals(request.ThreadId, previousThreadId, StringComparison.Ordinal)
                        ? "previous objective"
                        : "new objective",
                    Status = ThreadGoalStatus.Paused,
                    TokensUsed = string.Equals(request.ThreadId, previousThreadId, StringComparison.Ordinal) ? 56830 : 42,
                },
            });
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, previousThreadId);
        await WaitForAsync(() => vm.SelectedThreadGoal?.ThreadId == previousThreadId);
        vm.SlashCommands.ShowStatus("Goal: previous objective\r\nStatus: Paused\r\nTokens used: 56830");

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual(newThreadId, vm.SelectedThread?.Id);
        Assert.IsFalse(vm.SlashCommands.HasStatusAnnouncement,
            "A previous thread's /goal get result must not remain in the new conversation's composer.");
        ThreadGoalRequest goalRead = await newGoalRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(newThreadId, goalRead.ThreadId, "Goal state must be loaded for the newly created thread.");
        await WaitForAsync(() => vm.SelectedThreadGoal?.ThreadId == newThreadId);
        Assert.AreEqual("new objective", vm.SelectedThreadGoal!.Objective,
            "The new conversation must display its own goal, never the previous thread's goal.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessGoalGetKeepsItsNewThreadResultVisible()
    {
        const string newThreadId = "threadless-goal-result";
        var bridge = new FakeWorkerBridge();
        bridge.StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = newThreadId });
        var getRequest = new TaskCompletionSource<ThreadGoalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.GetThreadGoalHandler = (request, _) =>
        {
            getRequest.TrySetResult(request);
            return Task.FromResult(new ThreadGoalResult
            {
                Goal = new ThreadGoalInfo
                {
                    ThreadId = newThreadId,
                    Objective = "new thread objective",
                    Status = ThreadGoalStatus.Paused,
                    TokensUsed = 42,
                },
            });
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.ComposerText = "/goal";

        SlashCommandSuggestionViewModel goalCommand = vm.SlashCommands.Suggestions.Single(suggestion => suggestion.CommandName == "/goal");
        await RunCommandAsync(goalCommand.UseCommand);
        SlashCommandOptionViewModel getOption = vm.SlashCommands.Options.Single(option => option.Value == "get");
        await RunCommandAsync(getOption.UseCommand);
        const string previousStatus = "Goal: previous objective\r\nStatus: Paused\r\nTokens used: 56830";
        vm.SlashCommands.ShowStatus(previousStatus);

        await RunCommandAsync(vm.SlashCommands.ExecuteCommand);

        ThreadGoalRequest request = await getRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(newThreadId, request.ThreadId);
        Assert.IsTrue(vm.SlashCommands.StatusAnnouncement.Contains("new thread objective", StringComparison.Ordinal));
        Assert.AreNotEqual(previousStatus, vm.SlashCommands.StatusAnnouncement,
            "The new command result must replace stale status cleared when the thread was created.");
        Assert.AreEqual(1, vm.Items.Count(item => item.Kind == ConversationEventKind.ItemCompleted
            && item.Text.Contains("new thread objective", StringComparison.Ordinal)),
            "The command result should add exactly one status card.");
    }

    [TestMethod]
    public async Task ChatViewModel_SelectedThreadChangeClearsSlashStatus()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, "previous-status-thread");
        vm.SlashCommands.ShowStatus("Goal: previous objective\r\nStatus: Paused\r\nTokens used: 56830");

        vm.SelectedThread = new ThreadSummary { Id = "selected-status-thread" };

        Assert.IsFalse(vm.SlashCommands.HasStatusAnnouncement,
            "A slash-command result belongs to the thread where it ran and should clear when selection changes.");
    }

    [TestMethod]
    public async Task ChatViewModel_SelectingTheSameThreadPreservesSlashStatus()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, "same-status-thread");
        const string status = "Status from the current thread";
        vm.SlashCommands.ShowStatus(status);
        ThreadSummary selectedThread = vm.SelectedThread
            ?? throw new InvalidOperationException("The fixture must select a thread.");

        vm.SelectedThread = selectedThread;

        Assert.AreEqual(status, vm.SlashCommands.StatusAnnouncement,
            "Selecting the already selected thread is not a context switch.");
    }

    [TestMethod]
    public async Task ChatViewModel_StaleGoalGetDoesNotPublishAfterThreadSwitch()
    {
        const string previousThreadId = "delayed-goal-thread";
        const string selectedThreadId = "replacement-goal-thread";
        var pendingCommandGoalRead = new TaskCompletionSource<ThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandGoalReadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int deferNextOldThreadGoalRead = 0;
        var bridge = new FakeWorkerBridge
        {
            GetThreadGoalHandler = (request, _) =>
            {
                if (!string.Equals(request.ThreadId, previousThreadId, StringComparison.Ordinal))
                {
                    return Task.FromResult(new ThreadGoalResult());
                }

                if (Interlocked.Exchange(ref deferNextOldThreadGoalRead, 0) == 1)
                {
                    commandGoalReadStarted.TrySetResult(true);
#pragma warning disable VSTHRD003 // The fake deliberately holds the command RPC until the thread switch is exercised.
                    return pendingCommandGoalRead.Task;
#pragma warning restore VSTHRD003
                }

                return Task.FromResult(new ThreadGoalResult
                {
                    Goal = new ThreadGoalInfo
                    {
                        ThreadId = previousThreadId,
                        Objective = "previous objective",
                        Status = ThreadGoalStatus.Paused,
                    },
                });
            },
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, previousThreadId);
        await WaitForAsync(() => vm.SelectedThreadGoal?.ThreadId == previousThreadId);

        vm.ComposerText = "/goal";
        SlashCommandSuggestionViewModel goalCommand = vm.SlashCommands.Suggestions.Single(suggestion => suggestion.CommandName == "/goal");
        await RunCommandAsync(goalCommand.UseCommand);
        SlashCommandOptionViewModel getOption = vm.SlashCommands.Options.Single(option => option.Value == "get");
        await RunCommandAsync(getOption.UseCommand);
        Interlocked.Exchange(ref deferNextOldThreadGoalRead, 1);
        Task commandExecution = RunCommandAsync(vm.SlashCommands.ExecuteCommand);
        await commandGoalReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.SelectedThread = new ThreadSummary { Id = selectedThreadId };
        Assert.IsFalse(vm.SlashCommands.HasStatusAnnouncement,
            "Switching threads clears the status while the old goal request is still pending.");

        pendingCommandGoalRead.SetResult(new ThreadGoalResult
        {
            Goal = new ThreadGoalInfo
            {
                ThreadId = previousThreadId,
                Objective = "old objective must stay hidden",
                Status = ThreadGoalStatus.Paused,
            },
        });
#pragma warning disable VSTHRD003 // Await the /goal get command started above after releasing its test-controlled RPC.
        await commandExecution;
#pragma warning restore VSTHRD003

        Assert.IsFalse(vm.SlashCommands.StatusAnnouncement.Contains("old objective must stay hidden", StringComparison.Ordinal));
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("old objective must stay hidden", StringComparison.Ordinal)),
            "A stale /goal get response must not add a status card to the newly selected thread.");
        Assert.IsNull(vm.SelectedThreadGoal,
            "A stale /goal get response must not replace the newly selected thread's cleared goal projection.");
    }

    [TestMethod]
    public async Task ChatViewModel_StaleUnsupportedGoalGetDoesNotPublishAfterThreadSwitch()
    {
        const string previousThreadId = "delayed-unsupported-goal-thread";
        const string selectedThreadId = "replacement-unsupported-goal-thread";
        var pendingCommandGoalRead = new TaskCompletionSource<ThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandGoalReadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int deferNextGoalRead = 0;
        var bridge = new FakeWorkerBridge
        {
            GetThreadGoalHandler = (request, _) =>
            {
                if (!string.Equals(request.ThreadId, previousThreadId, StringComparison.Ordinal))
                {
                    return Task.FromResult(new ThreadGoalResult { IsSupported = true });
                }

                if (Interlocked.Exchange(ref deferNextGoalRead, 0) == 1)
                {
                    commandGoalReadStarted.TrySetResult(true);
#pragma warning disable VSTHRD003 // The fake deliberately holds the command RPC until the thread switch is exercised.
                    return pendingCommandGoalRead.Task;
#pragma warning restore VSTHRD003
                }

                return Task.FromResult(new ThreadGoalResult
                {
                    IsSupported = true,
                    Goal = new ThreadGoalInfo
                    {
                        ThreadId = previousThreadId,
                        Objective = "previous objective",
                        Status = ThreadGoalStatus.Paused,
                    },
                });
            },
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, previousThreadId);
        await WaitForAsync(() => vm.SelectedThreadGoal?.ThreadId == previousThreadId);

        vm.ComposerText = "/goal";
        SlashCommandSuggestionViewModel goalCommand = vm.SlashCommands.Suggestions.Single(suggestion => suggestion.CommandName == "/goal");
        await RunCommandAsync(goalCommand.UseCommand);
        SlashCommandOptionViewModel getOption = vm.SlashCommands.Options.Single(option => option.Value == "get");
        await RunCommandAsync(getOption.UseCommand);
        Interlocked.Exchange(ref deferNextGoalRead, 1);
        Task commandExecution = RunCommandAsync(vm.SlashCommands.ExecuteCommand);
        await commandGoalReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.SlashCommands.ShowStatus("Status from the previous thread");
        vm.SelectedThread = new ThreadSummary { Id = selectedThreadId };
        Assert.IsFalse(vm.SlashCommands.HasStatusAnnouncement);

        pendingCommandGoalRead.SetResult(new ThreadGoalResult
        {
            IsSupported = false,
            UnavailableReason = "The previous thread does not support goals.",
        });
#pragma warning disable VSTHRD003 // Await the command started above after releasing its test-controlled RPC.
        await commandExecution;
#pragma warning restore VSTHRD003

        Assert.IsFalse(vm.SlashCommands.StatusAnnouncement.Contains("does not support goals", StringComparison.Ordinal));
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("does not support goals", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessPlanCommandEnablesTheThreadlessComposer()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        bool succeeded = await InvokeExecutePlanAsync(vm, null, string.Empty);

        Assert.IsTrue(succeeded);
        Assert.IsTrue(vm.PlanModeEnabled, "Argumentless /plan without a conversation must check the threadless composer.");
        await SendMessageAsync(vm, "start planning", clearComposer: false);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        Assert.IsTrue(vm.PlanModeEnabled, "The selection moves to the created conversation.");
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferUsesTheModeTheTurnStartedWith()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        // Unchecking while the Plan turn runs affects only later turns.
        vm.PlanModeEnabled = false;
        await CompletePlanTurnAsync(vm, "- Step");

        Assert.IsNotNull(vm.ActiveUserInput, "The completed turn was a Plan turn, so it still offers implementation.");
    }

    [TestMethod]
    public async Task ChatViewModel_ProposedPlanRendersAsMarkdownAndOffersImplementation()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanDelta,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "turn-1-plan",
            PlanDelta = new TurnPlanDeltaEvent { ThreadId = "thread-1", TurnId = "turn-1", ItemId = "turn-1-plan", Text = "## Plan\n\n- Add" },
        });
        ChatItemViewModel plan = vm.Items.Single(item => item.ItemId == "turn-1-plan");
        Assert.IsTrue(plan.IsProposedPlan);
        Assert.IsTrue(plan.UsesBlockRendering);
        Assert.IsFalse(plan.ShowPlanDeltaText, "Markdown blocks replace the raw provisional text.");
        Assert.AreEqual("Proposed plan", plan.DisplayRole);
        Assert.IsTrue(plan.Blocks.Count >= 2);

        await CompletePlanTurnAsync(vm, "## Plan\n\n- Add the file\n- Link it from README");
        Assert.IsTrue(plan.IsPlanComplete);
        Assert.IsTrue(plan.IsProposedPlan);

        UserInputViewModel offer = vm.ActiveUserInput!;
        Assert.IsNotNull(offer);
        Assert.AreEqual("Implement this plan?", offer.Questions[0].Header);
        Assert.AreEqual("Yes, implement this plan", offer.Questions[0].Options[0].DisplayLabel);
        Assert.AreEqual("No, stay in Plan mode", offer.Questions[0].Options[1].DisplayLabel);

        offer.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(offer.SubmitCommand);
        await WaitForAsync(() => bridge.LastStartTurnRequest?.Text == ChatViewModel.ImplementPlanPrompt);

        Assert.AreEqual("default", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        Assert.IsFalse(vm.PlanModeEnabled);
        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadSelectionScopesQuestionsAndRestoresSourceCards()
    {
        var bridge = new FakeWorkerBridge
        {
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "thread-new" }),
        };
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("source-question", "thread-1"), vm.Status)])!;
        UserInputViewModel sourceQuestion = vm.PendingInteractions
            .Single(card => card.UserInput?.RequestId is "source-question" or "review-source-question").UserInput!;
        UserInputViewModel planOffer = vm.PendingInteractions.Single(card => card.UserInput?.IsSynthetic == true).UserInput!;
        ThreadSummary sourceThread = vm.SelectedThread!;

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual("thread-new", vm.SelectedThread?.Id);
        Assert.IsNull(vm.ActiveUserInput);
        Assert.AreEqual(0, vm.PendingInteractions.Count(card => card.UserInput is not null),
            "Questions from another conversation must not remain visible in the new thread.");

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("new-thread-question", "thread-new"), vm.Status)])!;
        UserInputViewModel newThreadQuestion = vm.ActiveUserInput!;
        Assert.AreEqual("new-thread-question", newThreadQuestion.RequestId);

        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);

        Assert.IsTrue(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, planOffer)));
        Assert.IsTrue(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, sourceQuestion)));
        Assert.IsFalse(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, newThreadQuestion)));
        Assert.AreSame(planOffer, vm.ActiveUserInput, "Returning to the source conversation restores its pending Plan offer.");
    }

    [TestMethod]
    public async Task ChatViewModel_NewReviewThreadSelectionScopesQuestionsAndRestoresSourceCards()
    {
        var bridge = new FakeWorkerBridge
        {
            StartReviewHandler = (_, _) => Task.FromResult(new StartReviewResult
            {
                ReviewThreadId = "thread-review",
                TurnId = "turn-review",
                CreatedThread = new ThreadSummary { Id = "thread-review" },
            }),
        };
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");

        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("review-source-question", "thread-1"), vm.Status)])!;
        UserInputViewModel sourceQuestion = vm.PendingInteractions
            .Single(card => card.UserInput?.RequestId is "source-question" or "review-source-question").UserInput!;
        UserInputViewModel planOffer = vm.PendingInteractions.Single(card => card.UserInput?.IsSynthetic == true).UserInput!;
        ThreadSummary sourceThread = vm.SelectedThread!;

        vm.ComposerText = "/review --new-thread";
        await InvokeComposerSendAsync(vm);
        await WaitForAsync(() => vm.SelectedThread?.Id == "thread-review");

        Assert.IsNull(vm.ActiveUserInput);
        Assert.AreEqual(0, vm.PendingInteractions.Count(card => card.UserInput is not null));

        await (Task)requested.Invoke(vm, [Notification(MakeUserInputRequest("review-thread-question", "thread-review"), vm.Status)])!;
        UserInputViewModel reviewQuestion = vm.ActiveUserInput!;
        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);

        Assert.IsFalse(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, planOffer)),
            "A new source turn expires its old Plan offer.");
        Assert.IsTrue(planOffer.IsResolved);
        Assert.IsTrue(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, sourceQuestion)));
        Assert.IsFalse(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, reviewQuestion)));
    }

    [TestMethod]
    public async Task ChatViewModel_PlanOfferIsHiddenAndRestoredWithItsConversation()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");
        UserInputViewModel offer = vm.ActiveUserInput!;
        ThreadSummary sourceThread = vm.SelectedThread!;

        vm.SelectedThread = new ThreadSummary { Id = "thread-other" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsNull(vm.ActiveUserInput);
        Assert.IsFalse(vm.PendingInteractions.Any(card => ReferenceEquals(card.UserInput, offer)));
        offer.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(offer.SubmitCommand);
        Assert.AreEqual(1, bridge.StartTurnCallCount, "A hidden question cannot resolve while another conversation is selected.");
        Assert.IsFalse(offer.IsResolved);

        vm.SelectedThread = sourceThread;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(offer, vm.ActiveUserInput);
        Assert.IsFalse(offer.IsResolved);
        Assert.AreEqual(1, bridge.StartTurnCallCount,
            "Switching back restores the pending offer without sending it automatically.");
    }
    [TestMethod]
    public async Task ChatViewModel_PlanImplementationAndStructuredQuestionKeepCurrentTurnInterruptible()
    {
        var bridge = new FakeWorkerBridge();
        int startNumber = 0;
        bridge.StartTurnHandler = (_, _) => Task.FromResult(
            Interlocked.Increment(ref startNumber) == 1 ? "plan-turn" : "implementation-turn");
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await CompletePlanTurnAsync(vm, "- Step", "plan-turn");
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        UserInputViewModel implementOffer = vm.ActiveUserInput!;
        implementOffer.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(implementOffer.SubmitCommand);
        await WaitForAsync(() => bridge.LastStartTurnRequest?.Text == ChatViewModel.ImplementPlanPrompt);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "implementation-turn",
        });
        Assert.IsTrue(vm.InterruptCommand.CanExecute, "The implementation turn is locally started and active.");

        var request = new UserInputRequest
        {
            RequestId = "implementation-question",
            ThreadId = "thread-1",
            TurnId = "implementation-turn",
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "continue",
                    Header = "Next step",
                    Question = "Continue?",
                    Options = [new UserInputOption { OptionId = "yes", Label = "Yes" }],
                },
            ],
        };
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnUserInputRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)requested.Invoke(vm, [Notification(request, vm.Status)])!;
        UserInputViewModel question = vm.ActiveUserInput!;
        question.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(question.SubmitCommand);

        Assert.IsTrue(vm.InterruptCommand.CanExecute, "Resolving a structured question does not replace the active implementation turn.");
        Assert.AreEqual(2, bridge.StartTurnCallCount, "Resolving structured input must not start another turn.");

        await RunCommandAsync(vm.InterruptCommand);
        Assert.IsNotNull(bridge.LastInterruptTurnRequest, "The Interrupt command should dispatch a request.");
        InterruptTurnRequest interrupt = bridge.LastInterruptTurnRequest!;
        Assert.AreEqual("thread-1", interrupt.ThreadId);
        Assert.AreEqual("implementation-turn", interrupt.TurnId);
        Assert.AreEqual(vm.Status.Target?.StatePartitionFingerprint, interrupt.StatePartitionFingerprint);
        Assert.AreEqual(vm.Status.Target?.OwnerGeneration ?? 0, interrupt.OwnerGeneration);
        Assert.AreEqual(vm.Status.Target?.Generation ?? 0, interrupt.ConnectionGeneration);
    }

    [TestMethod]
    public async Task ChatViewModel_SyntheticQuestionAnswerStartsAnInterruptibleFollowUpTurn()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        int turnNumber = 0;
        bridge.StartTurnHandler = (_, _) => Task.FromResult($"synthetic-turn-{Interlocked.Increment(ref turnNumber)}");
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-synthetic" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-synthetic" };
        await RunCommandAsync(vm.JoinThreadCommand);
        vm.PlanModeEnabled = true;
        await SendMessageAsync(vm, "start implementation", clearComposer: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-synthetic",
            TurnId = "synthetic-turn-1",
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "thread-synthetic",
            TurnId = "synthetic-turn-1",
            ItemId = "agent-question",
            IsAgentMessage = true,
            Text = "Do you want me to continue with the implementation?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-synthetic",
            TurnId = "synthetic-turn-1",
            ItemId = "agent-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Do you want me to continue with the implementation?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-synthetic",
            TurnId = "synthetic-turn-1",
        });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-synthetic" });
        Assert.IsNotNull(vm.ActiveUserInput);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "The prose question is shown after the first turn has completed.");

        UserInputViewModel question = vm.ActiveUserInput!;
        question.Questions[0].Options[0].IsSelected = true;
        await RunCommandAsync(question.SubmitCommand);
        Assert.AreEqual(2, bridge.StartTurnCallCount, "Answering a completed Plan turn starts an interruptible follow-up turn.");
        Assert.IsTrue(vm.PlanModeEnabled, "Answering a prose choice must preserve the source thread mode.");
        Assert.AreEqual("plan", bridge.LastStartTurnRequest?.CollaborationMode?.Mode);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-synthetic",
            TurnId = "synthetic-turn-2",
        });

        Assert.IsTrue(vm.InterruptCommand.CanExecute, "The answer starts a new locally acknowledged turn that can be interrupted.");
    }

    [TestMethod]
    public async Task ChatViewModel_SyntheticQuestionAnswerSteersItsActiveConversationTurn()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-synthetic-active" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-synthetic-active" };
        await RunCommandAsync(vm.JoinThreadCommand);
        vm.PlanModeEnabled = true;
        await SendMessageAsync(vm, "start implementation", clearComposer: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-synthetic-active",
            TurnId = "synthetic-active-turn",
        });
        const string prompt = "Do you want me to continue?\n1. Yes\n2. No";
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = "thread-synthetic-active",
            TurnId = "synthetic-active-turn",
            ItemId = "agent-active-question",
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-synthetic-active",
            TurnId = "synthetic-active-turn",
            ItemId = "agent-active-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        // The app-server can report turn completion before its Ready status update arrives.
        // The card should still follow the current conversation turn semantics during that window.
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-synthetic-active",
            TurnId = "synthetic-active-turn",
        });

        UserInputViewModel question = vm.ActiveUserInput
            ?? throw new AssertFailedException("The active turn's prose choice should produce a question card.");
        question.Questions[0].Options[0].IsSelected = true;
        bridge.SteerTurnException = new StreamJsonRpc.RemoteInvocationException(
            "The message was rejected before dispatch.", WorkerErrorCodes.PreDispatchRejected, errorData: null!);
        await RunCommandAsync(question.SubmitCommand);
        Assert.AreSame(question, vm.ActiveUserInput, "A definite steer rejection restores the conversation's question card.");
        Assert.IsFalse(question.IsResolved);

        bridge.SteerTurnException = null;
        await RunCommandAsync(question.SubmitCommand);

        Assert.AreEqual(1, bridge.StartTurnCallCount, "Answering a prose question during a turn should not start a second turn.");
        Assert.IsNotNull(bridge.LastSteerTurnRequest);
        Assert.AreEqual("synthetic-active-turn", bridge.LastSteerTurnRequest!.ExpectedTurnId);
        Assert.IsTrue(vm.PlanModeEnabled, "Steering a prose answer preserves the thread's Plan mode.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessSyntheticQuestionRebindsAfterThreadCreation()
    {
        const string createdThreadId = "threadless-question-answer";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        bridge.StartThreadHandler = (_, _) =>
        {
            vm.SelectedThread = new ThreadSummary { Id = "unrelated-thread" };
            return Task.FromResult(new ThreadSummary { Id = createdThreadId });
        };
        UserInputViewModel? question = null;
        object owner = CaptureOwnerSnapshot(vm);
        var request = new UserInputRequest
        {
            RequestId = "threadless-prose-question",
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "choice",
                    Header = "Continue?",
                    Options = [new UserInputOption { OptionId = "yes", Label = "Yes" }],
                },
            ],
        };
        MethodInfo resolve = typeof(ChatViewModel).GetMethod(
            "ResolveSyntheticUserInputAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        question = new UserInputViewModel(
            request,
            (requestId, answers, action) => (Task)resolve.Invoke(vm,
                [request, requestId, answers, action, owner, question])!,
            new SafeMarkdownService(),
            string.Empty)
        {
            IsSynthetic = true,
        };
        typeof(ChatViewModel).GetMethod("EnqueueUserInput", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [owner, question]);
        question.Questions[0].Options[0].IsSelected = true;

        await RunCommandAsync(question.SubmitCommand);

        Assert.AreEqual("unrelated-thread", vm.SelectedThread?.Id);
        Assert.IsNull(vm.ActiveUserInput, "The threadless card must not move to the unrelated conversation selected during dispatch.");
        Assert.AreEqual(createdThreadId, question.ThreadId);
        Assert.IsFalse(question.IsResolved);
        Assert.AreEqual(0, bridge.StartTurnCallCount, "The stale thread creation is rejected before any answer turn is dispatched.");

        vm.SelectedThread = vm.Threads.Single(thread => thread.Id == createdThreadId);
        Assert.IsNull(vm.ActiveUserInput);
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.AreSame(question, vm.ActiveUserInput,
            "A definite failure after creating the answer's thread keeps the card available on that new thread.");
        await RunCommandAsync(question.SubmitCommand);

        Assert.AreEqual(1, bridge.StartTurnCallCount, "Only the retry in the actually created thread starts a turn.");
        Assert.AreEqual(createdThreadId, bridge.LastStartTurnRequest?.ThreadId);
        Assert.AreEqual("yes", bridge.LastStartTurnRequest?.Text);
        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_SyntheticQuestionRemovalUsesCardIdentityAfterReconnect()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "synthetic-reconnect-owner"));
        var thread = new ThreadSummary { Id = "synthetic-reconnect-thread" };
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        var request = new UserInputRequest
        {
            RequestId = "synthetic-reconnect-question",
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "choice",
                    Header = "Continue?",
                    Options = [new UserInputOption { OptionId = "yes", Label = "Yes" }],
                },
            ],
        };
        var question = new UserInputViewModel(
            request,
            (_, _, _) => Task.CompletedTask,
            new SafeMarkdownService(),
            thread.Id)
        {
            IsSynthetic = true,
        };
        MethodInfo enqueue = typeof(ChatViewModel).GetMethod(
            "EnqueueUserInput", BindingFlags.NonPublic | BindingFlags.Instance)!;
        enqueue.Invoke(vm, [CaptureOwnerSnapshot(vm), question]);
        Assert.AreSame(question, vm.ActiveUserInput);

        WorkerStatus reconnected = ReadyOwnerStatus(1, "synthetic-reconnect-owner");
        reconnected.Target!.Generation = 2;
        await bridge.PublishStateAsync(reconnected);
        vm.SelectedThread = new ThreadSummary { Id = "different-after-reconnect" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsNull(vm.ActiveUserInput,
            "The reconnect-retained synthetic card stays hidden while a different conversation is selected.");
        Assert.AreEqual(0, vm.PendingInteractions.Count);

        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(question, vm.ActiveUserInput,
            "A synthetic question remains with its conversation after reconnect and is restored when that conversation is selected.");

        MethodInfo remove = typeof(ChatViewModel).GetMethod(
            "RemoveUserInput", BindingFlags.NonPublic | BindingFlags.Instance)!;
        remove.Invoke(vm, [question]);

        Assert.IsNull(vm.ActiveUserInput,
            "Removing the exact synthetic card must work even when it has no connection-generation stamp.");
        Assert.IsTrue(question.IsResolved);
    }

    [TestMethod]
    public async Task ChatViewModel_DirectPlanPromptStartsAnInterruptibleLocalTurn()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-direct-plan" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-direct-plan" };
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => Task.FromResult("direct-plan-turn");

        Assert.IsTrue(await InvokeExecutePlanAsync(vm, "thread-direct-plan", "design the change"));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-direct-plan",
            TurnId = "direct-plan-turn",
        });

        Assert.IsTrue(vm.InterruptCommand.CanExecute, "A direct /plan prompt starts a local turn and should be interruptible.");
    }

    [TestMethod]
    public async Task ChatViewModel_DirectPlanPromptWithLostStartResponseAdoptsTheStartedTurn()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-direct-plan-lost" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-direct-plan-lost" };
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => throw new InvalidOperationException("The start response was lost after dispatch.");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => InvokeExecutePlanAsync(vm, "thread-direct-plan-lost", "design the change"));
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "thread-direct-plan-lost",
            TurnId = "direct-plan-lost-turn",
        });
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-direct-plan-lost",
            TurnId = "direct-plan-lost-turn",
        });

        Assert.IsTrue(vm.InterruptCommand.CanExecute, "A direct /plan start with a lost response is identified by turn/started.");
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferWaitsForTurnCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await RaiseConversationEventAsync(vm, CompletedPlanItem("- Step"));

        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_StayInPlanModeDismissesOfferWithoutStartingATurn()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");
        UserInputViewModel offer = vm.ActiveUserInput!;
        int startedTurns = bridge.StartTurnCallCount;

        offer.Questions[0].Options[1].IsSelected = true;
        await RunCommandAsync(offer.SubmitCommand);

        Assert.AreEqual(startedTurns, bridge.StartTurnCallCount);
        Assert.IsTrue(vm.PlanModeEnabled);
        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferIsRemovedWhenStartOutcomeIsUnknown()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");
        UserInputViewModel offer = vm.ActiveUserInput!;
        bridge.StartTurnException = new OperationCanceledException("The connection was cancelled after dispatch began.");
        offer.Questions[0].Options[0].IsSelected = true;

        await RunCommandAsync(offer.SubmitCommand);

        Assert.IsNull(vm.ActiveUserInput, "An uncertain implementation request cannot be submitted twice.");
        Assert.IsTrue(offer.IsResolved);
        Assert.IsTrue(vm.Items.Any(item => item.IsDeliveryUnknown));
        Assert.IsTrue(vm.HasPermissionRecoveryHold);
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferIsConversationScopedAndExpiresOnNextSourceTurn()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");
        UserInputViewModel offer = vm.ActiveUserInput!;

        vm.SelectedThread = new ThreadSummary { Id = "thread-2" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsNull(vm.ActiveUserInput);
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(offer, vm.ActiveUserInput, "Changing the selected conversation only hides the offer.");

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "thread-1",
            TurnId = "next-source-turn",
        });

        Assert.IsNull(vm.ActiveUserInput, "A new turn in the offer's source conversation expires it.");
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferExpiresWhenTurnStartedOmitsThreadId()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await CompletePlanTurnAsync(vm, "- Step");
        Assert.IsNotNull(vm.ActiveUserInput);
        UserInputViewModel offer = vm.ActiveUserInput!;

        vm.SelectedThread = new ThreadSummary { Id = "unrelated-thread" };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "unrelated-thread",
            TurnId = "different-turn",
        });

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            TurnId = "turn-without-thread-id",
        });
        Assert.IsNull(vm.ActiveUserInput);
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(offer, vm.ActiveUserInput,
            "A threadless event must not expire an offer for a different status thread and turn.");

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-without-thread-id",
        });
        Assert.AreSame(offer, vm.ActiveUserInput,
            "A matching status snapshot alone must not resolve the offer before its TurnStarted event arrives.");
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            TurnId = "turn-without-thread-id",
        });

        Assert.IsNull(vm.ActiveUserInput, "A threadless TurnStarted event expires the offer when status confirms its exact thread and turn.");
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultModeTurnDoesNotOfferImplementation()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge, planTurn: false);

        await CompletePlanTurnAsync(vm, "- Step");

        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task UserInputViewModel_AnswersQuestionsOneAtATimeAndSubmitsAllTogether()
    {
        IReadOnlyDictionary<string, UserInputAnswer>? submitted = null;
        var request = new UserInputRequest
        {
            RequestId = "request-1",
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "spec",
                    Header = "echo spec",
                    Question = "Which format?",
                    IsOther = true,
                    Options = [new UserInputOption { OptionId = "raw", Label = "Raw body" }, new UserInputOption { OptionId = "json", Label = "JSON only" }],
                },
                new UserInputQuestion { Id = "name", Header = "Name", Question = "Project name?" },
                new UserInputQuestion
                {
                    Id = "license",
                    Header = "License",
                    Question = "Which license?",
                    Options = [new UserInputOption { OptionId = "mit", Label = "MIT" }, new UserInputOption { OptionId = "other", Label = "Other" }],
                },
            ],
        };
        var input = new UserInputViewModel(
            request,
            (_, answers, _) =>
            {
                submitted = answers;
                return Task.CompletedTask;
            },
            new SafeMarkdownService());

        Assert.IsTrue(input.IsMultiStep);
        Assert.AreEqual("Question 1 of 3", input.StepText);
        Assert.AreEqual(1, input.CurrentQuestions.Count);
        Assert.AreSame(input.Questions[0], input.CurrentQuestions[0]);
        Assert.IsFalse(input.IsLastStep);
        Assert.IsNull(input.ValidationText, "Intermediate steps do not report unanswered later questions.");
        Assert.IsFalse(input.BackCommand.CanExecute);
        Assert.IsFalse(input.NextCommand.CanExecute, "A blocking request needs an answer before moving on.");

        input.Questions[0].IsOtherSelected = true;
        input.Questions[0].OtherText = "Echo as text";
        Assert.IsTrue(input.NextCommand.CanExecute);
        await RunCommandAsync(input.NextCommand);
        Assert.AreEqual("Question 2 of 3", input.StepText);
        Assert.AreSame(input.Questions[1], input.CurrentQuestions[0]);
        Assert.IsTrue(input.BackCommand.CanExecute);

        await RunCommandAsync(input.BackCommand);
        Assert.AreEqual("Question 1 of 3", input.StepText);
        Assert.AreEqual("Echo as text", input.Questions[0].OtherText, "Answers survive navigation.");
        await RunCommandAsync(input.NextCommand);

        input.Questions[1].FreeText = "echo-api";
        await RunCommandAsync(input.NextCommand);
        Assert.IsTrue(input.IsLastStep);
        Assert.IsFalse(input.ShowNext);
        Assert.IsFalse(input.SubmitCommand.CanExecute);

        input.Questions[2].Options[0].IsSelected = true;
        await RunCommandAsync(input.SubmitCommand);

        Assert.IsNotNull(submitted);
        Assert.AreEqual(3, submitted!.Count);
        Assert.AreEqual(UserInputAnswerKind.Other, submitted["spec"].Kind);
        Assert.AreEqual("echo-api", submitted["name"].Text);
        Assert.AreEqual("mit", submitted["license"].OptionIds.Single());
    }

    [TestMethod]
    public void UserInputViewModel_SingleQuestionShowsSubmitWithoutStepper()
    {
        var input = new UserInputViewModel(
            new UserInputRequest
            {
                RequestId = "request-1",
                IsBlocking = true,
                Questions = [new UserInputQuestion { Id = "q", Header = "Q", Question = "Answer?" }],
            },
            (_, _, _) => Task.CompletedTask,
            new SafeMarkdownService());

        Assert.IsFalse(input.IsMultiStep);
        Assert.IsTrue(input.IsLastStep);
        Assert.IsFalse(input.ShowNext);
        Assert.AreEqual("Answer each question before submitting.", input.ValidationText);
    }

    // Starts turn-1 in the requested mode, as the offer depends on the mode the turn started with.
    private static async Task<ChatViewModel> CreatePlanThreadAsync(FakeWorkerBridge bridge, bool planTurn = true)
    {
        bridge.ExperimentalApi = true;
        var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await RunCommandAsync(vm.JoinThreadCommand);
        vm.PlanModeEnabled = planTurn;
        await SendMessageAsync(vm, "plan the change", clearComposer: false);
        return vm;
    }

    private static ConversationEvent CompletedPlanItem(string text, string turnId = "turn-1") => new()
    {
        Kind = ConversationEventKind.ItemCompleted,
        ThreadId = "thread-1",
        TurnId = turnId,
        ItemId = $"{turnId}-plan",
        Text = text,
        Plan = new TurnPlanSnapshot { ThreadId = "thread-1", TurnId = turnId, IsComplete = true },
    };

    private static async Task CompletePlanTurnAsync(ChatViewModel vm, string text, string turnId = "turn-1")
    {
        await RaiseConversationEventAsync(vm, CompletedPlanItem(text, turnId));
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted, ThreadId = "thread-1", TurnId = turnId });
    }

    [TestMethod]
    public async Task ChatViewModel_PlanWithPrompt_LeavesPlanModeEnabled()
    {
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: ExperimentalSettingsStore())
        {
            SelectedThread = new ThreadSummary { Id = "thread-1" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });

        vm.ComposerText = "/plan";
        await InvokeComposerSendAsync(vm);
        vm.ComposerText = "/plan design the change";
        await InvokeComposerSendAsync(vm);

        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);

        await SendMessageAsync(vm, "after the plan turn", clearComposer: false);

        Assert.AreEqual("plan", bridge.LastStartTurnRequest!.CollaborationMode!.Mode);
        Assert.IsTrue(vm.PlanModeEnabled);
    }

    [TestMethod]
    public async Task ChatViewModel_QueueContinuesDrainingAfterFailedCommand()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        vm.SelectedModel = "gpt-5-codex";
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        // Feedback fails on drain (no extensibility to confirm the prompt); /model must still run.
        vm.ComposerText = "/feedback the composer lost my draft";
        await InvokeComposerSendAsync(vm);
        vm.ComposerText = "/model gpt-5";
        await InvokeComposerSendAsync(vm);
        Assert.AreEqual("gpt-5-codex", vm.SelectedModel);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await WaitForAsync(() => vm.SelectedModel == "gpt-5");

        Assert.AreEqual("gpt-5", vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_SessionQueuedCommandRunsAfterTurnCompletes()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedModel = "gpt-5-codex",
        };
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            TurnId = "turn-1",
        });

        // No selected thread and no status thread id: the command lands in the session queue.
        vm.ComposerText = "/model gpt-5";
        await InvokeComposerSendAsync(vm);
        Assert.AreEqual("gpt-5-codex", vm.SelectedModel);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAsync(() => vm.SelectedModel == "gpt-5");

        Assert.AreEqual("gpt-5", vm.SelectedModel);
    }

    [TestMethod]
    public async Task ChatViewModel_SelectedThreadQueueDrainsWhenOtherThreadTurnCompletes()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-2" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        vm.ComposerText = "/review uncommitted";
        await InvokeComposerSendAsync(vm);
        Assert.AreEqual(0, bridge.ReviewCallCount);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        await WaitForAsync(() => bridge.ReviewCallCount == 1);

        Assert.AreEqual(1, bridge.ReviewCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_QueuedThreadMutationWaitsForExplicitJoinAfterHistorySelection()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var original = new ThreadSummary { Id = "thread-queued" };
        var history = new ThreadSummary { Id = "thread-history-only" };
        vm.Threads.Add(original);
        vm.Threads.Add(history);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = original.Id });
        vm.SelectedThread = original;
        await RunCommandAsync(vm.JoinThreadCommand);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = original.Id,
            TurnId = "turn-queued",
        });
        vm.ComposerText = "/review uncommitted";
        await InvokeComposerSendAsync(vm);
        Assert.AreEqual(0, bridge.ReviewCallCount);

        vm.SelectedThread = history;
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = original.Id });
        Assert.AreEqual(0, bridge.ReviewCallCount, "A queued thread mutation must not execute while history is selected read-only.");

        vm.SelectedThread = original;
        await RunCommandAsync(vm.JoinThreadCommand);
        await WaitForAsync(() => bridge.ReviewCallCount == 1);

        Assert.AreEqual(1, bridge.ReviewCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_ForkSelectsReadOnlyHistoryUntilExplicitJoin()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        Id = "fork-hidden-answer",
                        TurnId = "turn-fork",
                        Type = "agentMessage",
                        Text = "private fork history answer",
                        AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                        {
                            Mode = AgentMessageDisplayMode.Hide,
                            DisplayText = "The answer was replaced with a support message.",
                        },
                    },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "thread-1",
            FeatureTier = CodexFeatureTier.Tier170,
        });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };

        vm.ComposerText = "/fork";
        await InvokeComposerSendAsync(vm);

        Assert.AreEqual("thread-fork", vm.SelectedThread!.Id);
        Assert.AreEqual("thread-1", bridge.LastResumedThreadId, "Fork selection must not implicitly resume the new thread.");
        Assert.IsTrue(vm.IsHistoryOnly);
        await WaitForAsync(() => vm.Items.Any(item => item.ItemId == "fork-hidden-answer"));
        ChatItemViewModel forkedHistory = vm.Items.Single(item => item.ItemId == "fork-hidden-answer");
        Assert.IsTrue(forkedHistory.Text.Contains("support message", StringComparison.Ordinal));
        Assert.IsFalse(forkedHistory.Text.Contains("private fork history answer", StringComparison.Ordinal));

        await RunCommandAsync(vm.JoinThreadCommand);

        Assert.AreEqual("thread-fork", bridge.LastResumedThreadId);
        Assert.IsFalse(vm.IsHistoryOnly);
    }

    [TestMethod]
    [DataRow(ProviderErrorCodes.ModelProviderNotConfigured, "Provider.ResumeError.NotConfigured")]
    [DataRow(ProviderErrorCodes.ModelProviderMismatch, "Provider.ResumeError.Mismatch")]
    public async Task ChatViewModel_ProviderResumeRejectionLoadsHistoryAndKeepsRecoveryControlsAvailable(
        string providerError,
        string expectedStatus)
    {
        System.Globalization.CultureInfo originalUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            string localizedExpectedStatus = LocalizedStrings.Get(expectedStatus);
            Assert.AreNotEqual(expectedStatus, localizedExpectedStatus, "Provider recovery status must resolve from a localized resource.");
            Assert.AreNotEqual(
                LocalizedStrings.Get("Provider.ResumeError.NotConfigured"),
                LocalizedStrings.Get("Provider.ResumeError.Mismatch"),
                "Not-configured and provider-mismatch states need distinct guidance.");
            const string threadId = "thread-provider";
            var bridge = new FakeWorkerBridge
            {
                ResumeThreadHandler = (_, _) => Task.FromException<ThreadSummary>(
                    new StreamJsonRpc.RemoteInvocationException(
                        "provider rejected this conversation",
                        WorkerErrorCodes.UpstreamOperationFailed,
                        providerError)),
                ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
                {
                    Items =
                    [
                        new ThreadHistoryItem
                        {
                            Id = "resume-hidden-answer",
                            TurnId = "turn-provider",
                            Type = "agentMessage",
                            Text = "private resumed history answer",
                            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                            {
                                Mode = AgentMessageDisplayMode.Block,
                                DisplayText = "The answer was blocked by moderation.",
                            },
                        },
                    ],
                }),
            };
            using var vm = new ChatViewModel(bridge, autoConnect: false);
            await bridge.PublishStateAsync(new WorkerStatus
            {
                State = WorkerConnectionState.Ready,
                ThreadId = threadId,
                FeatureTier = CodexFeatureTier.Tier170,
            });
            vm.SelectedThread = new ThreadSummary { Id = threadId };
            int historyReadsBeforeJoin = bridge.ReadThreadCallCount;

            await RunCommandAsync(vm.JoinThreadCommand);

            Assert.IsTrue(vm.IsHistoryOnly);
            Assert.IsTrue(bridge.ReadThreadCallCount > historyReadsBeforeJoin, "Provider rejection should open the transcript through thread/read.");
            await WaitForAsync(() => vm.Items.Any(item => item.ItemId == "resume-hidden-answer"));
            ChatItemViewModel resumedHistory = vm.Items.Single(item => item.ItemId == "resume-hidden-answer");
            Assert.IsTrue(resumedHistory.Text.Contains("blocked by moderation", StringComparison.Ordinal));
            Assert.IsFalse(resumedHistory.Text.Contains("private resumed history answer", StringComparison.Ordinal));
            StringAssert.Contains(vm.HistoryStatusText, localizedExpectedStatus);
            StringAssert.Contains(vm.HistoryStatusText, "/goal pause");

            await bridge.PublishStateAsync(new WorkerStatus
            {
                State = WorkerConnectionState.Busy,
                ThreadId = threadId,
                TurnId = "turn-provider",
            });
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.TurnStarted,
                ThreadId = threadId,
                TurnId = "turn-provider",
            });
            Assert.IsTrue(vm.InterruptCommand.CanExecute, "An active provider-rejected turn remains interruptible.");

            bridge.CurrentThreadGoal = new ThreadGoalInfo
            {
                ThreadId = threadId,
                Objective = "Recover provider configuration",
                Status = ThreadGoalStatus.Active,
            };
            vm.ComposerText = "ordinary prompt";
            Assert.IsFalse(vm.SendCommand.CanExecute, "Model input stays blocked in read-only history.");

            vm.ComposerText = "/goal pause";
            Assert.IsTrue(vm.SendCommand.CanExecute, "Goal pause stays reachable from the composer.");
            await RunCommandAsync(vm.SendCommand);
            Assert.AreEqual(ThreadGoalStatus.Paused, bridge.CurrentThreadGoal?.Status);

            vm.ComposerText = "/goal clear";
            Assert.IsTrue(vm.SendCommand.CanExecute, "Goal clear stays reachable from the composer.");
            await RunCommandAsync(vm.SendCommand);
            Assert.IsNull(bridge.CurrentThreadGoal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [TestMethod]
    public async Task ChatViewModel_TurnErrorReasonShowsOneRowForLiveEventsAndReplay()
    {
        const string threadId = "thread-capacity";
        const string errorText = "Policy-restricted model capacity is temporarily unavailable. Try again later.";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        await RunCommandAsync(vm.JoinThreadCommand);

        foreach (ConversationEventKind kind in new[] { ConversationEventKind.Error, ConversationEventKind.TurnCompleted })
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = kind,
                ThreadId = threadId,
                TurnId = "turn-capacity",
                ErrorReason = "policyCapacityUnavailable",
                Text = kind == ConversationEventKind.Error ? errorText : "Generic failure",
            });
        }

        Assert.AreEqual(1, vm.Items.Count(item => item.Kind == ConversationEventKind.Error && item.Text == errorText));
    }

    [TestMethod]
    public async Task ChatViewModel_RetryingTurnErrorStaysActiveAndReconcilesInOneRow()
    {
        const string threadId = "thread-retrying-error";
        const string turnId = "turn-retrying-error";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId, TurnId = turnId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ThreadId = threadId,
            TurnId = turnId,
            ErrorReason = "rateLimitExceeded",
            WillRetry = true,
            Text = "The service rate limit was reached.\nThe app-server is retrying this turn.",
        });

        ChatItemViewModel retryItem = vm.Items.Single(item => item.ItemId == "turn-error-turn-retrying-error");
        Assert.IsTrue(retryItem.IsRetryingTurnError);
        Assert.IsTrue(vm.IsTurnActive, "An error notification with willRetry must not end the active turn.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            CompletionStatus = TurnCompletionStatus.Completed,
        });

        Assert.AreEqual(LocalizedStrings.Get("Diagnostics.TurnError.RetrySucceeded"), retryItem.Text);
        Assert.IsFalse(retryItem.IsRetryingTurnError);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        Assert.IsFalse(vm.IsTurnActive);

        const string terminalText = "The project spend limit was reached. No retry was started.";
        foreach (ConversationEventKind kind in new[] { ConversationEventKind.Error, ConversationEventKind.TurnCompleted })
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = kind,
                ThreadId = threadId,
                TurnId = turnId,
                ErrorReason = "projectSpendLimitExceeded",
                Text = terminalText,
            });
        }

        Assert.AreEqual(1, vm.Items.Count(item => item.ItemId == "turn-error-turn-retrying-error"));
        Assert.AreEqual(terminalText, retryItem.Text);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ThreadId = threadId,
            TurnId = "turn-retrying-failed",
            ErrorReason = "rateLimitExceeded",
            WillRetry = true,
            Text = "A retry is in progress.",
        });
        ChatItemViewModel failedRetryItem = vm.Items.Single(item => item.ItemId == "turn-error-turn-retrying-failed");
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "turn-retrying-failed",
            CompletionStatus = TurnCompletionStatus.Failed,
            ErrorReason = "projectSpendLimitExceeded",
            Text = terminalText,
        });

        Assert.AreEqual(
            $"{terminalText}\r\n{LocalizedStrings.Get("Diagnostics.TurnError.RetryEnded")}",
            failedRetryItem.Text);
        Assert.IsFalse(failedRetryItem.IsRetryingTurnError);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ThreadId = threadId,
            TurnId = "retry-unknown-terminal",
            WillRetry = true,
            Text = "A retry is in progress.",
        });
        ChatItemViewModel unknownRetryItem = vm.Items.Single(item => item.ItemId == "turn-error-retry-unknown-terminal");
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "retry-unknown-terminal",
            CompletionStatus = TurnCompletionStatus.Failed,
            Text = LocalizedStrings.Get("Diagnostics.TurnError.Unknown"),
        });
        Assert.IsFalse(unknownRetryItem.IsRetryingTurnError);
        Assert.AreEqual(
            $"{LocalizedStrings.Get("Diagnostics.TurnError.Unknown")}\r\n{LocalizedStrings.Get("Diagnostics.TurnError.RetryEnded")}",
            unknownRetryItem.Text);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ThreadId = threadId,
            TurnId = "interrupted",
            WillRetry = true,
            Text = "Detailed failure.\n" + LocalizedStrings.Get("Diagnostics.TurnError.Retrying"),
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "interrupted",
            CompletionStatus = TurnCompletionStatus.Interrupted,
        });
        ChatItemViewModel interrupted = vm.Items.Single(item => item.ItemId == "turn-error-interrupted");
        Assert.IsFalse(interrupted.IsRetryingTurnError);
        Assert.AreEqual(
            $"Detailed failure.\r\n{LocalizedStrings.Get("Diagnostics.TurnError.RetryEnded")}",
            interrupted.Text);
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadClosedMakesJoinedConversationExplicitlyResumable()
    {
        const string threadId = "thread-unloaded";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsFalse(vm.IsHistoryOnly);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ThreadClosed,
            ThreadId = threadId,
        });

        Assert.IsTrue(vm.IsHistoryOnly);
        StringAssert.Contains(vm.HistoryStatusText, "available to join again");
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.AreEqual(threadId, bridge.LastResumedThreadId);
        Assert.IsFalse(vm.IsHistoryOnly);
    }

    [TestMethod]
    public async Task ChatViewModel_ModelCommandMatchesCatalogCaseInsensitively()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedModel = "gpt-5-codex",
        };

        vm.ComposerText = "/model GPT-5";
        await InvokeComposerSendAsync(vm);

        Assert.AreEqual("gpt-5", vm.SelectedModel);
    }

    [TestMethod]
    [DataRow("my-app", "my_app")]
    [DataRow("123", "_123")]
    [DataRow("---", "App")]
    [DataRow("valid_Name9", "valid_Name9")]
    public void ProjectScaffolder_GetProjectName_ReturnsIdentifierLikeName(string folderName, string expected)
    {
        MethodInfo? getProjectName = typeof(ProjectScaffolder).GetMethod(
            "GetProjectName",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.IsNotNull(getProjectName);
        string rootDirectory = Path.Combine(Path.GetTempPath(), folderName);
        Assert.AreEqual(expected, getProjectName.Invoke(null, [rootDirectory]));
    }

    [TestMethod]
    public void ChatViewModel_IsThreadEmpty_TracksItems()
    {
        using var vm = new ChatViewModel();
        Assert.IsTrue(vm.IsThreadEmpty);

        vm.Items.Add(new ChatItemViewModel("You", "hello", ConversationEventKind.ItemStarted));
        Assert.IsFalse(vm.IsThreadEmpty);

        vm.Items.Clear();
        Assert.IsTrue(vm.IsThreadEmpty);
    }

    [TestMethod]
    public async Task ChatViewModel_ToggleHistoryCommand_TogglesIsHistoryOpen()
    {
        using var vm = new ChatViewModel();
        Assert.IsFalse(vm.IsHistoryOpen);

        vm.ToggleHistoryCommand.Execute(null);
        await Task.Delay(50);
        Assert.IsTrue(vm.IsHistoryOpen);

        vm.ToggleHistoryCommand.Execute(null);
        await Task.Delay(50);
        Assert.IsFalse(vm.IsHistoryOpen);
    }

    [TestMethod]
    public async Task ChatViewModel_UsageFetchesOncePerConnectionGeneration()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitsResult = UsageResult(20),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(1, bridge.RateLimitCallCount);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        vm.Usage.SetLoading(true);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy, ModelProviderId = "codex" });
        Assert.IsTrue(vm.Usage.IsLoading, "Replaying cached usage for a provider status change must not finish an in-flight refresh.");
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(1, bridge.RateLimitCallCount);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected });
        Assert.IsFalse(vm.Usage.HasData);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(2, bridge.RateLimitCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_ReasoningSummaryRemainsVisibleWhileBusyAndRestoresFailedSave()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            CodexVersion = SupportedCodexVersions.Tier174,
        });

        Assert.IsTrue(vm.IsReasoningSummaryAvailable);
        Assert.IsTrue(vm.IsReasoningSummaryEditable);
        vm.SelectedReasoningSummaryId = "detailed";
        await WaitForAsync(() => vm.ReasoningSummaryStatusText == LocalizedStrings.Get("ReasoningSummary.Status.SaveFailed"));
        Assert.AreEqual("auto", vm.SelectedReasoningSummaryId, "A failed save must restore the last server-confirmed selection.");

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            CodexVersion = SupportedCodexVersions.Tier174,
        });
        Assert.IsTrue(vm.IsReasoningSummaryAvailable, "The selector must remain visible during an active turn.");
        Assert.IsFalse(vm.IsReasoningSummaryEditable, "Changing a setting must be disabled during an active turn.");
    }

    [TestMethod]
    public async Task ChatViewModel_ManagedStartupCommandsTrackStatusAndShowErrors()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.IsFalse(vm.ManagedStartupSignInCommand.CanExecute);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.ManagedStartupSignInRequired,
            RequiresManagedStartupSignIn = true,
            CanStartManagedStartupSignIn = true,
        });
        Assert.IsTrue(vm.ManagedStartupSignInCommand.CanExecute);
        Assert.IsTrue(vm.ManagedStartupCancelCommand.CanExecute);
        vm.ManagedStartupSignInCommand.Execute(null);
        await WaitForAsync(() => vm.HasManagedStartupError);

        Assert.IsFalse(vm.ManagedStartupErrorText.Contains('<'));
        Assert.IsFalse(vm.ManagedStartupErrorText.Contains('>'));
    }

    [TestMethod]
    public async Task ChatViewModel_ManagedStartupSuccessFinalizesThePendingConnection()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-managed-startup-root");
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromResult(new WorkerStatus
            {
                State = WorkerConnectionState.ManagedStartupSignInRequired,
                RequiresManagedStartupSignIn = true,
                CanStartManagedStartupSignIn = true,
            }),
            StartManagedStartupLoginHandler = (_, _) => Task.FromResult(new WorkerStatus
            {
                State = WorkerConnectionState.Ready,
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        Assert.IsFalse(await ConnectDirectlyAsync(vm, root));
        Assert.AreEqual(WorkerConnectionState.ManagedStartupSignInRequired, vm.Status.State);

        await RunCommandAsync(vm.ManagedStartupSignInCommand);

        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
        Assert.AreEqual(root, typeof(ChatViewModel).GetField("workingDirectory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm));
        Assert.IsTrue(bridge.ModelListCallCount > 0, "The successful login must load the model catalog.");
        Assert.IsTrue(bridge.ListThreadsCallCount > 0, "The successful login must reload conversation history.");
    }

    [TestMethod]
    public async Task ChatViewModel_TurnCompleted_ForcesUsageRefreshWithinTtl()
    {
        DateTimeOffset now = new(2026, 8, 12, 1, 0, 30, TimeSpan.Zero);
        var timeProvider = new ManualTimeProvider(now);
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false, timeProvider: timeProvider);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        string initialUpdatedText = vm.Usage.UpdatedText;
        Assert.AreEqual(1, bridge.RateLimitCallCount);
        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText);

        bridge.RateLimitsResult = UsageResult(60);
        timeProvider.Advance(TimeSpan.FromSeconds(40));
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });

        Assert.AreEqual(2, bridge.RateLimitCallCount);
        Assert.AreEqual("40% remaining", vm.Usage.ToolbarText);
        Assert.AreNotEqual(initialUpdatedText, vm.Usage.UpdatedText);
    }

    [TestMethod]
    public async Task ChatViewModel_TurnCompleted_DoesNotRefreshWhenUsageUnavailable()
    {
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected });
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        Assert.AreEqual(1, bridge.RateLimitCallCount);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(2, bridge.RateLimitCallCount);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedOut });
        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        Assert.AreEqual(2, bridge.RateLimitCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_TurnCompleted_RefreshFailureShowsUnavailableAndRetries()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = call => call switch
            {
                1 => Task.FromResult(UsageResult(20)),
                2 => Task.FromException<RateLimitsResult>(new InvalidOperationException("transient")),
                _ => Task.FromResult(UsageResult(60)),
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        Assert.AreEqual(2, bridge.RateLimitCallCount);
        Assert.AreEqual("Usage", vm.Usage.ToolbarText);
        Assert.AreEqual("Usage is unavailable.", vm.Usage.StatusText);

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        Assert.AreEqual(3, bridge.RateLimitCallCount);
        Assert.AreEqual("40% remaining", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public async Task ChatViewModel_ContextCompacted_ForcesUsageRefreshWithinTtl()
    {
        DateTimeOffset now = new(2026, 8, 12, 1, 0, 30, TimeSpan.Zero);
        var timeProvider = new ManualTimeProvider(now);
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false, timeProvider: timeProvider);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        string initialUpdatedText = vm.Usage.UpdatedText;
        Assert.AreEqual(1, bridge.RateLimitCallCount);
        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText);

        bridge.RateLimitsResult = UsageResult(60);
        timeProvider.Advance(TimeSpan.FromSeconds(40));
        await RaiseContextCompactedAsync(vm, new ContextCompactionEvent { IsCompleted = true });

        Assert.AreEqual(2, bridge.RateLimitCallCount);
        Assert.AreEqual("40% remaining", vm.Usage.ToolbarText);
        Assert.AreNotEqual(initialUpdatedText, vm.Usage.UpdatedText);
    }

    [TestMethod]
    public async Task ChatViewModel_ContextCompacted_InProgressDoesNotRefreshUsage()
    {
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(1, bridge.RateLimitCallCount);

        bridge.RateLimitsResult = UsageResult(60);
        await RaiseContextCompactedAsync(vm, new ContextCompactionEvent { IsCompleted = false });

        Assert.AreEqual(1, bridge.RateLimitCallCount);
        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public async Task ChatViewModel_UsagePopupRefreshesOnlyAfterTtl()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false, timeProvider: timeProvider);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await vm.RefreshUsageAsync(force: false);
        Assert.AreEqual(1, bridge.RateLimitCallCount);
        timeProvider.Advance(TimeSpan.FromSeconds(61));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual(1, bridge.RateLimitCallCount, "Busy-to-Ready must not refresh usage even after the popup TTL.");
        await vm.RefreshUsageAsync(force: false);
        Assert.AreEqual(2, bridge.RateLimitCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_UsagePushWinsAgainstOlderReadResponse()
    {
        using var releaseRead = new SemaphoreSlim(0, 1);
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = async _ =>
            {
                await releaseRead.WaitAsync();
                return UsageResult(10);
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });

        Task ready = Task.Run(() => bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready }));
        await WaitForAsync(() => bridge.RateLimitCallCount == 1);
        await bridge.PublishRateLimitsAsync(UsageResult(70));
        releaseRead.Release();
        await ready;

        Assert.AreEqual("30% remaining", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public async Task ChatViewModel_UsagePushMergesByProviderLimitId()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitsResult = new RateLimitsResult
            {
                IsSupported = true,
                RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                {
                    ["codex"] = new() { LimitId = "codex", Primary = new() { UsedPercent = 10 } },
                    ["azure"] = new() { LimitId = "azure", Primary = new() { UsedPercent = 40 } },
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.Threads.Add(new ThreadSummary { Id = "thread-azure-usage", ModelProviderId = "azure" });
        vm.SelectedThread = vm.Threads.Single();
        await vm.RefreshUsageAsync(force: true);
        Assert.AreEqual("60% remaining", vm.Usage.ToolbarText);

        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            IsSupported = true,
            RateLimits = new RateLimitInfo { LimitId = "codex", Primary = new() { UsedPercent = 90 } },
        });
        Assert.AreEqual("60% remaining", vm.Usage.ToolbarText, "A Codex push must not replace the Azure snapshot or display Codex limits.");

        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            IsSupported = true,
            RateLimits = new RateLimitInfo { LimitId = "azure", Primary = new() { UsedPercent = 70 } },
        });
        Assert.AreEqual("30% remaining", vm.Usage.ToolbarText, "A provider push must update only the matching snapshot.");
    }

    [TestMethod]
    public async Task ChatViewModel_UnidentifiedCodexUsagePushReplacesCachedCodexLimit()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitsResult = new RateLimitsResult
            {
                IsSupported = true,
                RateLimits = new RateLimitInfo { LimitId = "codex", Primary = new() { UsedPercent = 20 } },
                RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                {
                    ["codex"] = new() { LimitId = "codex", Primary = new() { UsedPercent = 20 } },
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var thread = new ThreadSummary { Id = "thread-codex-usage", ModelProviderId = "codex", ModelProviderName = "Codex" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await vm.RefreshUsageAsync(force: true);

        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText);

        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            IsSupported = true,
            RateLimits = new RateLimitInfo { Primary = new() { UsedPercent = 70 } },
        });

        Assert.AreEqual("30% remaining", vm.Usage.ToolbarText,
            "A push without limitId must replace the cached Codex entry instead of leaving the older value visible.");
    }

    [TestMethod]
    public async Task ChatViewModel_UnidentifiedUsagePushDoesNotReplaceNonCodexLimit()
    {
        var bridge = new FakeWorkerBridge
        {
            RateLimitsResult = new RateLimitsResult
            {
                IsSupported = true,
                RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                {
                    ["azure"] = new() { LimitId = "azure", Primary = new() { UsedPercent = 20 } },
                },
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.Threads.Add(new ThreadSummary { Id = "thread-azure-usage", ModelProviderId = "azure", ModelProviderName = "Azure" });
        vm.SelectedThread = vm.Threads.Single();
        await vm.RefreshUsageAsync(force: true);

        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText);

        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            IsSupported = true,
            RateLimits = new RateLimitInfo { Primary = new() { UsedPercent = 70 } },
        });

        Assert.AreEqual("80% remaining", vm.Usage.ToolbarText,
            "A providerless push must not replace an active non-Codex provider snapshot.");
    }

    [TestMethod]
    public async Task ChatViewModel_RateLimitsAreThreadScopedAndOldThreadResponseIsRejected()
    {
        using var releaseRead = new SemaphoreSlim(0, 1);
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = async call =>
            {
                if (call == 1)
                {
                    await releaseRead.WaitAsync();
                    return UsageResult(10);
                }

                return UsageResult(60);
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        Task ready = Task.Run(() => bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready }));
        await WaitForAsync(() => bridge.RateLimitCallCount == 1);

        vm.SelectedThread = new ThreadSummary { Id = "thread-new", ModelProviderId = "codex", ModelProviderName = "Codex" };
        releaseRead.Release();
        await ready;

        Assert.IsFalse(vm.Usage.HasData, "The first thread's delayed response cannot populate the selected thread.");
        await vm.RefreshUsageAsync(force: true);

        Assert.AreEqual("thread-new", bridge.RateLimitRequests.Last().ThreadId);
        Assert.AreEqual("codex", bridge.RateLimitRequests.Last().ModelProviderId);
        Assert.AreEqual("40% remaining", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public async Task ChatViewModel_RateLimitsResponseForOldProviderIsRejected()
    {
        using var releaseRead = new SemaphoreSlim(0, 1);
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = async call =>
            {
                if (call == 1)
                {
                    await releaseRead.WaitAsync();
                    return UsageResult(10);
                }

                return UsageResult(60);
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.SelectedThread = new ThreadSummary { Id = "thread-provider", ModelProviderId = "codex", ModelProviderName = "Codex" };
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        Task ready = Task.Run(() => bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready }));
        await WaitForAsync(() => bridge.RateLimitCallCount == 1);

        vm.SelectedThread = new ThreadSummary { Id = "thread-provider", ModelProviderId = "bedrock", ModelProviderName = "Bedrock" };
        releaseRead.Release();
        await ready;

        Assert.IsFalse(vm.Usage.HasData, "The old provider's delayed response cannot populate the new selection.");
        await vm.RefreshUsageAsync(force: true);
        Assert.AreEqual("Bedrock", vm.Usage.ProviderText);
        Assert.IsFalse(vm.Usage.HasData, "The selected provider must not fall back to the Codex limits in the result.");
    }

    [TestMethod]
    public async Task ChatViewModel_PartialRateLimitPushPreservesOtherWindowsAndValidReset()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.ModelProviders.Add(new ModelProviderInfo { Id = "azure", Name = "Azure" });
        vm.SelectedModelProviderId = "azure";
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new()
                {
                    LimitId = "azure",
                    Primary = new() { UsedPercent = 10, ResetsAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds(), WindowDurationMinutes = 300 },
                    Secondary = new() { UsedPercent = 25, ResetsAt = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds(), WindowDurationMinutes = 10_080 },
                },
            },
        });
        await bridge.PublishRateLimitsAsync(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new() { LimitId = "azure", Primary = new() { UsedPercent = 20 } },
            },
        });

        StringAssert.StartsWith(vm.Usage.PrimaryText, "5-hour limit: 80% remaining");
        Assert.IsTrue(vm.Usage.PrimaryText.Contains("Resets", StringComparison.Ordinal));
        Assert.IsTrue(vm.Usage.SecondaryText.StartsWith("Weekly limit: 75% remaining", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_OldGenerationPushCannotOverwriteReconnect()
    {
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        long oldGeneration = GetPrivateLong(vm, "usageConnectionGeneration");
        await bridge.PublishRateLimitsAsync(UsageResult(40));
        long oldPushVersion = GetPrivateLong(vm, "rateLimitPushVersion");

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Disconnected });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await bridge.PublishRateLimitsAsync(UsageResult(70));
        long currentPushVersion = GetPrivateLong(vm, "rateLimitPushVersion");

        Assert.IsTrue(currentPushVersion > oldPushVersion, "The push version must remain monotonic across reconnects.");
        ApplyRateLimitsPush(vm, UsageResult(5), oldGeneration, currentPushVersion);
        Assert.AreEqual("30% remaining", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public async Task ChatViewModel_UsageRefreshFailureShowsUnavailableAndCanRetry()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = call => call switch
            {
                1 => Task.FromResult(new RateLimitsResult
                {
                    RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                    {
                        ["azure"] = new()
                        {
                            LimitId = "azure",
                            Primary = new() { UsedPercent = 20, WindowDurationMinutes = 300 },
                            Secondary = new() { UsedPercent = 30, WindowDurationMinutes = 10_080 },
                        },
                    },
                }),
                2 => Task.FromException<RateLimitsResult>(new InvalidOperationException("transient")),
                _ => Task.FromResult(new RateLimitsResult
                {
                    RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                    {
                        ["azure"] = new()
                        {
                            LimitId = "azure",
                            Primary = new() { UsedPercent = 60, WindowDurationMinutes = 300 },
                        },
                    },
                }),
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, timeProvider: timeProvider);
        vm.ModelProviders.Add(new ModelProviderInfo { Id = "azure", Name = "Azure" });
        vm.ModelProviders.Add(new ModelProviderInfo { Id = "bedrock", Name = "Bedrock" });
        vm.SelectedModelProviderId = "azure";
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        timeProvider.Advance(TimeSpan.FromSeconds(61));
        await vm.RefreshUsageAsync(force: false);
        Assert.AreEqual("Usage", vm.Usage.ToolbarText);
        Assert.AreEqual("Usage is unavailable.", vm.Usage.StatusText);
        Assert.IsFalse(vm.Usage.HasData, "Stale limits must be hidden while a refresh fails.");
        Assert.AreEqual(2, bridge.RateLimitCallCount);

        await vm.RefreshUsageAsync(force: false);
        Assert.AreEqual("40% remaining", vm.Usage.ToolbarText);
        Assert.IsFalse(vm.Usage.HasSecondary, "A complete read replaces windows that the server no longer reports.");
        Assert.AreEqual(3, bridge.RateLimitCallCount, "A failed refresh must remain immediately retryable.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-bedrock", ModelProviderId = "bedrock", ModelProviderName = "Bedrock" };
        Assert.IsFalse(vm.Usage.HasData, "Changing providers must clear the previous provider's cached limits.");
    }

    [TestMethod]
    public async Task ChatViewModel_UsageLifecycleAndFlyoutsAreMutuallyExclusive()
    {
        var bridge = new FakeWorkerBridge { RateLimitsResult = UsageResult(20) };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.IsHistoryOpen = true;
        vm.IsUsageOpen = true;
        Assert.IsFalse(vm.IsHistoryOpen);
        Assert.IsTrue(vm.IsUsageOpen);

        long signedInGeneration = GetPrivateLong(vm, "usageConnectionGeneration");
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedOut });
        Assert.IsFalse(vm.IsUsageAvailable);
        Assert.IsFalse(vm.IsUsageOpen);
        Assert.IsFalse(vm.Usage.HasData);
        Assert.IsTrue(GetPrivateLong(vm, "usageConnectionGeneration") > signedInGeneration);
    }

    [TestMethod]
    public async Task ChatViewModel_DisposeInvalidatesUsageAndRejectsInFlightRead()
    {
        using var releaseRead = new SemaphoreSlim(0, 1);
        var bridge = new FakeWorkerBridge
        {
            RateLimitHandler = call => call == 1
                ? Task.FromResult(UsageResult(20))
                : WaitForReadReleaseAsync(releaseRead),
        };
        var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.IsUsageOpen = true;
        Task refresh = vm.RefreshUsageAsync(force: true);
        await WaitForAsync(() => bridge.RateLimitCallCount == 2);

        vm.Dispose();
        releaseRead.Release();
        await refresh;

        Assert.IsFalse(vm.IsUsageOpen);
        Assert.IsFalse(vm.Usage.HasData);
        Assert.AreEqual("Usage", vm.Usage.ToolbarText);
    }

    [TestMethod]
    public void ChatViewModel_TypingComposerText_DoesNotEchoComposerTextPropertyChanged()
    {
        // Regression: the binding-driven (user-typing) setter must NOT raise PropertyChanged for
        // ComposerText. In Remote UI that notification is echoed back to the TextBox across the
        // process boundary and resets the caret to position 0 on every keystroke. IsComposerEmpty
        // must still update so the "Ask Codex" placeholder hides.
        using var vm = new ChatViewModel();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.ComposerText = "hello";

        Assert.AreEqual("hello", vm.ComposerText);
        Assert.IsFalse(
            raised.Contains("ComposerText"),
            "Typing must not echo ComposerText PropertyChanged (would reset the caret in Remote UI).");
        Assert.IsTrue(raised.Contains("IsComposerEmpty"), "Placeholder visibility must still update.");
        Assert.IsFalse(vm.IsComposerEmpty);
    }

    [TestMethod]
    public void ChatViewModel_LeadingSlash_OpensUnifiedSlashSuggestions()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        vm.ComposerText = "/";

        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);
        Assert.HasCount(9, vm.SlashCommands.Suggestions.Where(static item => item.IsSelectable && !item.IsSkill));
        Assert.IsTrue(vm.SlashCommands.Suggestions.Any(static item => !item.IsSelectable && item.CommandName == "Skills"));
        Assert.AreEqual("/compact", vm.SlashCommands.SelectedSuggestion?.CommandName);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(20)]
    [DataRow(21)]
    [DataRow(200)]
    [DataRow(201)]
    public async Task ChatViewModel_SlashMenuShowsEverySkillReturnedByWorker(int skillCount)
    {
        var bridge = new FakeWorkerBridge
        {
            SkillsResult = CreateSkillsResult(skillCount, generation: 1),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        vm.ComposerText = "/";
        await WaitForAsync(() => skillCount == 0
            ? vm.SlashCommands.Suggestions.Any(item => item.CommandName == "No matching skills")
            : vm.SlashCommands.Suggestions.Count(static item => item.IsSkill) == skillCount);

        Assert.HasCount(skillCount, vm.SlashCommands.Suggestions.Where(static item => item.IsSkill));
        Assert.IsFalse(vm.SlashCommands.Suggestions.Any(item => item.CommandName == "More skills available"));
        Assert.AreEqual(
            skillCount == 0,
            vm.SlashCommands.Suggestions.Any(item => item.CommandName == "No matching skills"));
    }

    [TestMethod]
    public async Task ChatViewModel_TruncatedWorkerCatalogShowsAllReturnedSkillsAndOnlyWorkerStatusRow()
    {
        var bridge = new FakeWorkerBridge
        {
            SkillsResult = CreateSkillsResult(21, generation: 4, isTruncated: true),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        vm.ComposerText = "/";
        await WaitForAsync(() => vm.SlashCommands.Suggestions.Count(static item => item.IsSkill) == 21);

        Assert.IsTrue(vm.SlashCommands.Suggestions.Any(item => item.CommandName == "Skill catalog incomplete"));
        Assert.IsFalse(vm.SlashCommands.Suggestions.Any(item => item.CommandName == "More skills available"));
    }

    [TestMethod]
    public async Task ChatViewModel_StaleSkillsRemainVisibleUntilNewGenerationReplacesThem()
    {
        var bridge = new FakeWorkerBridge
        {
            SkillsResult = CreateSkillsResult(1, generation: 1, isStale: true, namePrefix: "cached"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        vm.ComposerText = "/";
        await WaitForAsync(() => vm.SlashCommands.Suggestions.Any(item => item.CommandName == "/cached-000")
            && vm.SlashCommands.Suggestions.Any(item => item.CommandName == "Cached skill catalog"));
        SlashCommandSuggestionViewModel cached = vm.SlashCommands.Suggestions.Single(item => item.CommandName == "/cached-000");
        Assert.IsFalse(cached.IsAvailable);
        Assert.IsFalse(cached.IsSelectable);
        StringAssert.Contains(cached.ScopeLabel, "Cached");
        Assert.AreEqual(1, bridge.SkillsListCallCount, "The UI must not duplicate the Worker's background refresh.");

        bridge.SkillsResult = CreateSkillsResult(1, generation: 2, namePrefix: "fresh");
        await bridge.PublishSkillsChangedAsync(new SkillsChangedEvent { Generation = 2 });
        await WaitForAsync(() => vm.SlashCommands.Suggestions.Any(item => item.CommandName == "/fresh-000"));

        Assert.IsFalse(vm.SlashCommands.Suggestions.Any(item => item.CommandName == "/cached-000"));
        Assert.IsFalse(vm.SlashCommands.Suggestions.Any(item => item.CommandName == "Cached skill catalog"));
    }

    [TestMethod]
    public async Task ChatViewModel_RebuildReplacesSkillSelectionSnapshot()
    {
        var bridge = new FakeWorkerBridge
        {
            SkillsResult = CreateSkillsResult(21, generation: 3),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.ComposerText = "/";
        await WaitForAsync(() => vm.SlashCommands.Suggestions.Count(static item => item.IsSkill) == 21);
        SlashCommandSuggestionViewModel staleSuggestion = vm.SlashCommands.Suggestions.First(static item => item.IsSkill);

        vm.ComposerText = "/skill-019";

        Assert.AreEqual(1, GetPrivateDictionaryCount(vm, "skillSelections"));
        await bridge.PublishSkillsChangedAsync(new SkillsChangedEvent { Generation = 4 });
        await WaitForAsync(() => GetPrivateDictionaryCount(vm, "skillSelections") == 0);
        staleSuggestion.UseCommand.Execute(null);
        await WaitForAsync(() => vm.SlashCommands.StatusAnnouncement.Contains("no longer available", StringComparison.Ordinal));
        Assert.IsFalse(vm.HasPendingSkill);
    }

    [TestMethod]
    public async Task ChatViewModel_AttachAndStartTurn_CopiesAndClearsAttachments()
    {
        string filePath = Path.GetTempFileName();
        try
        {
            var bridge = new FakeWorkerBridge();
            var picker = new FakeFilePickerService([filePath, filePath]);
            using var vm = new ChatViewModel(
                bridge,
                autoConnect: false,
                filePickerService: picker,
                protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]));
            await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
            vm.SelectedThread = new ThreadSummary { Id = "thread-1" };

            vm.AttachCommand.Execute(null);
            await WaitForAsync(() => vm.PendingAttachments.Count == 1);

            await SendMessageAsync(vm, "inspect this", clearComposer: true);

            Assert.IsNotNull(bridge.LastStartTurnRequest);
            Assert.HasCount(1, bridge.LastStartTurnRequest!.Attachments);
            Assert.AreEqual(Path.GetFullPath(filePath), bridge.LastStartTurnRequest.Attachments[0].Path);
            Assert.AreEqual("mention", bridge.LastStartTurnRequest.Attachments[0].Kind);
            Assert.IsFalse(vm.HasPendingAttachments);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_StartTurnFailure_ShowsReasonAndPreservesAttachments()
    {
        string filePath = Path.GetTempFileName();
        try
        {
            // The Worker rejects an attachment a remote app-server cannot read before the turn
            // starts. The reason must reach the transcript instead of only diagnostics, and the
            // attachment chip must stay so the user can fix it.
            var bridge = new FakeWorkerBridge
            {
                StartTurnException = new StreamJsonRpc.RemoteInvocationException(
                    "The attachment 'spec.md' is outside the remote profile's local root.",
                    WorkerErrorCodes.AttachmentRejected,
                    errorData: null),
            };
            using var vm = new ChatViewModel(
                bridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }),
                filePickerService: new FakeFilePickerService([filePath]),
                protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]));
            await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
            vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
            vm.AttachCommand.Execute(null);
            await WaitForAsync(() => vm.HasPendingAttachments);

            await SendMessageAsync(vm, "inspect this", clearComposer: true);

            Assert.IsTrue(vm.HasPendingAttachments);
            Assert.IsTrue(vm.Items.Any(item =>
                item.Kind == ConversationEventKind.Error
                && item.Text.Contains("outside the remote profile's local root", StringComparison.Ordinal)));

            // Any other failure after dispatch may occur after server acceptance. Keep the input
            // available and mark the optimistic transcript row as an unresolved delivery outcome.
            bridge.StartTurnException = new InvalidOperationException("failed");
            vm.ComposerText = "inspect this";
            await SendMessageAsync(vm, "inspect this", clearComposer: true);
            Assert.IsTrue(vm.HasPendingAttachments);
            Assert.AreEqual("inspect this", vm.ComposerText);
            ChatItemViewModel unknown = vm.Items.Last(item => item.Role == "You");
            Assert.IsTrue(unknown.IsDeliveryUnknown);
            StringAssert.Contains(unknown.DeliveryStatusText, "not retried");

            Assert.IsTrue(vm.HasPermissionRecoveryHold, "An uncertain start must be reviewed before another send.");
            await RunCommandAsync(vm.DiscardPermissionRecoveryCommand);
            bridge.StartTurnException = new StreamJsonRpc.RemoteInvocationException(
                "The app-server returned an error while starting the turn.",
                WorkerErrorCodes.UpstreamOperationFailed,
                errorData: null);
            vm.ComposerText = "inspect this after an RPC error";
            int callsBeforeRpcError = bridge.StartTurnCallCount;
            await SendMessageAsync(vm, "inspect this after an RPC error", clearComposer: true);
            ChatItemViewModel rpcError = vm.Items.Last(item => item.Role == "You");
            Assert.IsTrue(rpcError.IsDeliveryUnknown, "A generic remote error response does not prove that no side effect occurred.");
            Assert.AreEqual(callsBeforeRpcError + 1, bridge.StartTurnCallCount, "The uncertain operation is not automatically replayed.");
            StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_StartTurnPreDispatchRejectionIsDefiniteButCancellationIsUnknown()
    {
        var bridge = new FakeWorkerBridge
        {
            StartTurnException = new StreamJsonRpc.RemoteInvocationException(
                "The request belongs to an inactive connection.",
                WorkerErrorCodes.ConnectionOperationRejected,
                errorData: "StaleGeneration"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedThread = new ThreadSummary { Id = "thread-pre-dispatch" };

        await SendMessageAsync(vm, "rejected before dispatch", clearComposer: true);
        Assert.IsFalse(vm.Items.Any(static item => item.IsDeliveryUnknown));
        Assert.IsFalse(vm.Items.Any(static item => item.Role == "You"));

        bridge.StartTurnException = new OperationCanceledException("The operation was cancelled after dispatch began.");
        await SendMessageAsync(vm, "cancelled after dispatch", clearComposer: true);
        Assert.IsTrue(vm.Items.Any(static item => item.IsDeliveryUnknown), "A post-dispatch cancellation has an unknown delivery outcome.");
        Assert.IsTrue(vm.Items.Any(static item => item.Role == "You"));
        Assert.IsTrue(vm.HasPermissionRecoveryHold);
    }

    [TestMethod]
    public async Task ChatViewModel_SteerTurn_PreservesAttachmentsForNextStart()
    {
        string filePath = Path.GetTempFileName();
        try
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(
                bridge,
                autoConnect: false,
                filePickerService: new FakeFilePickerService([filePath]),
                protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]));
            vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
            await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
            await RunCommandAsync(vm.JoinThreadCommand);
            await bridge.PublishStateAsync(new WorkerStatus
            {
                State = WorkerConnectionState.Busy,
                ThreadId = "thread-1",
                TurnId = "turn-active",
            });
            vm.AttachCommand.Execute(null);
            await WaitForAsync(() => vm.HasPendingAttachments);

            await SendMessageAsync(vm, "one more detail", clearComposer: true);

            Assert.IsNotNull(bridge.LastSteerTurnRequest);
            Assert.IsTrue(vm.HasPendingAttachments);
            Assert.IsNull(bridge.LastStartTurnRequest);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_FileSuggestion_ReplacesFinalTokenAndAddsChip()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string filePath = Path.Combine(directory, "Program.cs");
        await File.WriteAllTextAsync(filePath, "class Program { }");
        try
        {
            var search = new FakeWorkspaceFileSearchService(
                [new WorkspaceFileSearchResult(filePath, "src/Program.cs")]);
            using var vm = new ChatViewModel(
                new FakeWorkerBridge(),
                autoConnect: false,
                workspaceFileSearchService: search,
                protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]));
            SetWorkingDirectory(vm, directory);

            vm.ComposerText = "review #prog";
            await WaitForAsync(() => vm.FileSuggestions.IsSuggestionOpen);
            vm.FileSuggestions.AcceptSuggestionCommand.Execute(null);
            await WaitForAsync(() => vm.PendingAttachments.Count == 1);

            Assert.AreEqual("review #Program.cs ", vm.ComposerText);
            Assert.AreEqual(filePath, vm.PendingAttachments[0].FullPath);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultWorkspaceSearchUsesInjectedTimeProviderForCacheExpiry()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string programPath = Path.Combine(directory, "Program.cs");
        string readmePath = Path.Combine(directory, "README.md");
        await File.WriteAllTextAsync(programPath, "class Program { }");
        try
        {
            var timeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            using var vm = new ChatViewModel(
                new FakeWorkerBridge(),
                autoConnect: false,
                protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]),
                timeProvider: timeProvider);
            SetWorkingDirectory(vm, directory);

            vm.ComposerText = "review #program";
            await WaitForAsync(() => vm.FileSuggestions.Suggestions.Any(suggestion => suggestion.FullPath == programPath));

            await File.WriteAllTextAsync(readmePath, "notes");
            timeProvider.Advance(TimeSpan.FromSeconds(31));
            vm.ComposerText = "review #readme";
            await WaitForAsync(() => vm.FileSuggestions.Suggestions.Any(suggestion => suggestion.FullPath == readmePath));

            Assert.AreEqual(readmePath, vm.FileSuggestions.Suggestions.Single().FullPath);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardsFileSuggestionsCompletedForPreviousOwner()
    {
        var response = new TaskCompletionSource<IReadOnlyList<WorkspaceFileSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new FakeWorkspaceFileSearchService([]);
#pragma warning disable VSTHRD003 // The fake intentionally delays search completion across an owner switch.
        search.SearchHandler = (_, _, _) => response.Task;
#pragma warning restore VSTHRD003
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            workspaceFileSearchService: search,
            protectedDirectoryPolicy: new ProtectedDirectoryPolicy([]));
        SetWorkingDirectory(vm, Path.GetTempPath());
        var oldFile = new WorkspaceFileSearchResult(Path.Combine(Path.GetTempPath(), "old-owner.cs"), "old-owner.cs");
        await bridge.PublishStateAsync(OwnerStatus("owner-a", 1, 4));

        vm.ComposerText = "#old";
        await WaitForAsync(() => search.CallCount == 1);
        await bridge.PublishStateAsync(OwnerStatus("owner-b", 2, 5));
        response.SetResult([oldFile]);
        await Task.Delay(200);

        Assert.IsFalse(vm.FileSuggestions.IsSuggestionOpen);
        Assert.AreEqual(0, vm.FileSuggestions.Suggestions.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_DoubleHash_SendsLiteralHashWithoutOpeningFileSuggestions()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        vm.ComposerText = "review ##Program.cs";

        await InvokeComposerSendAsync(vm);

        Assert.IsFalse(vm.FileSuggestions.IsSuggestionOpen);
        Assert.IsNotNull(bridge.LastStartTurnRequest);
        Assert.AreEqual("review #Program.cs", bridge.LastStartTurnRequest!.Text);
    }

    [TestMethod]
    public void ChatViewModel_Dispose_StartsWorkerBridgeCleanupOnce()
    {
        var bridge = new FakeWorkerBridge();
        var vm = new ChatViewModel(bridge, autoConnect: false);

        vm.Dispose();
        vm.Dispose();

        Assert.AreEqual(1, bridge.DisposeCallCount);
    }

    [TestMethod]
    public void ChatViewModel_SlashCommandPrefix_FiltersReasoningAndReview()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);

        vm.ComposerText = "/re";

        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);
        var builtIns = vm.SlashCommands.Suggestions.Where(static item => item.IsSelectable && !item.IsSkill).ToArray();
        Assert.HasCount(3, builtIns);
        Assert.AreEqual("/reasoning", builtIns[0].CommandName);
        Assert.AreEqual("/review", builtIns[1].CommandName);
        Assert.AreEqual("/presets", builtIns[2].CommandName, "Substring matches rank after prefix matches.");
    }

    [TestMethod]
    public void ChatViewModel_GoalArgumentCompletion_HasOneShowOption()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false)
        {
            ComposerText = "/goal ",
        };

        SlashCommandSuggestionViewModel[] showOptions = vm.SlashCommands.Suggestions
            .Where(static item => item.IsArgumentCompletion && item.Description == "Show the current goal.")
            .ToArray();
        Assert.HasCount(1, showOptions);
        Assert.AreEqual("get", showOptions[0].CommandName);
    }

    [TestMethod]
    [DataRow("/goal", "pa", "pause")]
    [DataRow("/review", "cus", "custom")]
    [DataRow("/review --new-thread", "cus", "custom")]
    [DataRow("/review  --NEW-THREAD\t", "ba", "base")]
    [DataRow("/approve", "au", "auto")]
    public async Task ChatViewModel_SlashCommandArgumentCompletion_ReplacesOnlyTheTargetArgument(
        string command,
        string prefix,
        string completionValue)
    {
        string original = $"{command} {prefix} preserve the rest of this objective";
        string completed = $"{command} {completionValue} preserve the rest of this objective";
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false)
        {
            ComposerText = original,
        };

        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);
        SlashCommandSuggestionViewModel completion = vm.SlashCommands.Suggestions.Single(
            suggestion => suggestion.CommandName == completionValue);

        completion.UseCommand.Execute(null);
        await WaitForAsync(() => vm.ComposerText == completed);

        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
        Assert.AreEqual(completed, vm.ComposerText);
    }

    [TestMethod]
    [DataRow("/goal explain the tests")]
    [DataRow("/review review the patch")]
    public void ChatViewModel_FreeTextArgumentsDoNotAnnounceMissingChoices(string text)
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false) { ComposerText = text };
        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
        Assert.AreNotEqual(LocalizedStrings.Get("SlashCommand.ArgumentNoMatches"), vm.SlashCommands.StatusAnnouncement);
    }

    [TestMethod]
    public void ChatViewModel_SlashCommandArgumentCompletion_AnnouncesWhenNoOptionsMatch()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false)
        {
            ComposerText = "/approve xyz",
        };

        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
        Assert.IsTrue(vm.SlashCommands.HasStatusAnnouncement);
        Assert.AreEqual(
            LocalizedStrings.Get("SlashCommand.ArgumentNoMatches"),
            vm.SlashCommands.StatusAnnouncement);
    }

    [TestMethod]
    public async Task ChatViewModel_SlashCommandArgumentCompletion_IgnoresStaleSelection()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false)
        {
            ComposerText = "/goal pa preserve objective",
        };
        SlashCommandSuggestionViewModel staleCompletion = vm.SlashCommands.Suggestions.Single(
            static suggestion => suggestion.CommandName == "pause");

        vm.ComposerText = "/goal re preserve objective";
        staleCompletion.UseCommand.Execute(null);
        await WaitForAsync(() => vm.SlashCommands.StatusAnnouncement == LocalizedStrings.Get("SlashCommand.ArgumentChanged"));

        Assert.AreEqual("/goal re preserve objective", vm.ComposerText);
        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);
        Assert.IsTrue(vm.SlashCommands.Suggestions.Any(static suggestion => suggestion.CommandName == "resume"));
    }

    [TestMethod]
    public void ChatViewModel_ComposerPreservesMultilinePasteWithoutStartingTurn()
    {
        const string pastedText = "Review the changes:\r\n  first item\r\n    nested item\r\n\tfinal item";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            ComposerText = pastedText,
        };

        Assert.AreEqual(pastedText, vm.ComposerText, "Pasted line breaks and indentation must be retained exactly.");
        Assert.AreEqual(0, bridge.StartTurnCallCount, "Pasting text must not submit the conversation.");

        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream);
        XDocument document = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XElement composer = document.Descendants(presentation + "TextBox")
            .Single(value => (value.Attribute("Text")?.Value ?? string.Empty).Contains("ComposerText", StringComparison.Ordinal));
        Assert.AreEqual("True", composer.Attribute("AcceptsReturn")?.Value);
        Assert.IsTrue(composer.Element(presentation + "TextBox.InputBindings")?.Elements(presentation + "KeyBinding")
            .Any(value => value.Attribute("Key")?.Value == "Return"
                && value.Attribute("Modifiers")?.Value == "Control"
                && value.Attribute("Command")?.Value == "{Binding SendKeyCommand}") == true);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("hello")]
    [DataRow("hello /status")]
    [DataRow("//")]
    public void ChatViewModel_NonCommandComposerText_ClosesSlashCommandSuggestions(string text)
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false)
        {
            ComposerText = "/",
        };
        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);

        vm.ComposerText = text;

        Assert.IsFalse(vm.SlashCommands.IsSuggestionOpen);
        Assert.IsNull(vm.SlashCommands.SelectedSuggestion);
        Assert.IsFalse(vm.SlashCommands.HasStatusAnnouncement);
    }

    [TestMethod]
    public void ChatViewModel_LeadingSlash_RaisesNestedPresentationNotifications()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        var slashPropertyChanges = new List<string?>();
        var suggestionCollectionChanges = new List<NotifyCollectionChangedAction>();
        vm.SlashCommands.PropertyChanged += (_, eventArgs) =>
        {
            slashPropertyChanges.Add(eventArgs.PropertyName);
        };
        vm.SlashCommands.Suggestions.CollectionChanged += (_, eventArgs) =>
        {
            suggestionCollectionChanges.Add(eventArgs.Action);
        };

        vm.ComposerText = "/";

        CollectionAssert.Contains(
            slashPropertyChanges,
            nameof(SlashCommandPresentationViewModel.SelectedSuggestion));
        CollectionAssert.Contains(
            slashPropertyChanges,
            nameof(SlashCommandPresentationViewModel.IsSuggestionOpen));
        Assert.AreEqual(NotifyCollectionChangedAction.Reset, suggestionCollectionChanges[0]);
        Assert.IsTrue(
            suggestionCollectionChanges.Count(static action => action == NotifyCollectionChangedAction.Add) >= 8);
        Assert.IsTrue(vm.SlashCommands.IsSuggestionOpen);
        Assert.HasCount(9, vm.SlashCommands.Suggestions.Where(static item => item.IsSelectable && !item.IsSkill));
    }

    [TestMethod]
    public async Task ChatViewModel_SuggestionChip_RaisesComposerTextPropertyChanged()
    {
        // The programmatic path (suggestion chip / clear-after-send) DOES notify ComposerText so
        // the TextBox reflects the new value; the caret-reset concern does not apply off the
        // typing path.
        using var vm = new ChatViewModel();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Suggestions[0].UseCommand.Execute(null);
        await Task.Delay(50);

        Assert.AreEqual(vm.Suggestions[0].Text, vm.ComposerText);
        Assert.IsTrue(
            raised.Contains("ComposerText"),
            "Programmatic composer updates must notify so the TextBox reflects the new value.");
    }

    [TestMethod]
    public void DataMemberCommands_ImplementIAsyncCommand()
    {
        // Remote UI rejects plain ICommand values at serialization time
        // ("ICommand is not supported, please implement IAsyncCommand instead").
        foreach (Type type in RemoteUiContextTypes)
        {
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.GetCustomAttribute<DataMemberAttribute>() is null)
                    continue;
                if (!typeof(ICommand).IsAssignableFrom(property.PropertyType))
                    continue;

                Assert.IsTrue(
                    typeof(IAsyncCommand).IsAssignableFrom(property.PropertyType),
                    $"{type.Name}.{property.Name} is a serialized command and must implement IAsyncCommand for Remote UI.");
            }
        }
    }

    private static async Task SendMessageAsync(ChatViewModel viewModel, string text, bool clearComposer)
    {
        await EnsureExplicitJoinAsync(viewModel);
        MethodInfo method = typeof(ChatViewModel).GetMethod(
            "SendMessageAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find SendMessageAsync.");

        await (Task)method.Invoke(viewModel, [text, clearComposer, null])!;
    }

    private static async Task InvokeComposerSendAsync(ChatViewModel viewModel)
    {
        await EnsureExplicitJoinAsync(viewModel);
        MethodInfo method = typeof(ChatViewModel).GetMethod(
            "SendAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find SendAsync.");

        await (Task)method.Invoke(viewModel, null)!;
    }

    private static void InvokePrivate(ChatViewModel viewModel, string methodName)
        => (typeof(ChatViewModel).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find {methodName}.")).Invoke(viewModel, null);

    private static Task InvokeFinishRecoveryAsync(ChatViewModel viewModel, ConnectionRecoveryOutcome outcome)
    {
        MethodInfo method = typeof(ChatViewModel).GetMethod("FinishRecoveryAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find FinishRecoveryAsync.");
        return (Task)method.Invoke(viewModel, [new ConnectionRecoveryResult(outcome, 1, WorkerRecoveryFailureKind.None)])!;
    }

    private static SlashCommandInvocation CreateTestPlanInvocation(string prompt)
    {
        if (!new SlashCommandCatalog().TryFind("plan", out SlashCommandDefinition? definition) || definition is null)
        {
            throw new InvalidOperationException("The Plan slash command definition is unavailable.");
        }

        return new SlashCommandInvocation(definition, prompt, $"/plan {prompt}");
    }

    private static async Task<bool> InvokeExecutePlanAsync(ChatViewModel viewModel, string? threadId, string prompt)
    {
        await PrepareLegacyThreadApprovalAsync(viewModel);
        MethodInfo method = typeof(ChatViewModel).GetMethod("ExecutePlanAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ExecutePlanAsync.");
        FieldInfo fence = typeof(ChatViewModel).GetField("goalStopFenceVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find goalStopFenceVersion.");
        Task<bool> execution = (Task<bool>)method.Invoke(viewModel, [threadId, CreateTestPlanInvocation(prompt), (long)fence.GetValue(viewModel)!])!;
        return await execution.ConfigureAwait(false);
    }

    private static async Task PrepareLegacyThreadApprovalAsync(ChatViewModel viewModel)
    {
        if (GetPrivateField<IWorkerBridge>(viewModel, "bridge") is not FakeWorkerBridge { UseLegacyApprovalFixture: true } bridge
            || viewModel.Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        {
            return;
        }

        if (!bridge.HasPublishedAccount)
        {
            var account = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "legacy-test-owner" };
            bridge.AccountStatusResult = account;
            await bridge.PublishAccountAsync(account);
        }

        await AwaitApprovalOperationsAsync(viewModel);
        // Older tests exercise unrelated behavior. Choose a safe explicit preset for an existing
        // thread instead of assuming that an inherited Custom selection is safe to dispatch.
        if (viewModel.SelectedThread is not null && viewModel.SelectedApprovalModeId == "custom"
            && viewModel.IsApprovalModeEnabled)
        {
            viewModel.SelectedApprovalModeId = "ask";
            await AwaitApprovalOperationsAsync(viewModel);
        }
    }

    private static async Task EnsureExplicitJoinAsync(ChatViewModel viewModel)
    {
        await PrepareLegacyThreadApprovalAsync(viewModel);
        if (viewModel.SelectedThread is not null
            && !viewModel.IsThreadJoined
            && viewModel.Status.State == WorkerConnectionState.Ready
            && viewModel.JoinThreadCommand.CanExecute)
        {
            await RunCommandAsync(viewModel.JoinThreadCommand);
            if (GetPrivateField<IWorkerBridge>(viewModel, "bridge") is FakeWorkerBridge { UseLegacyApprovalFixture: true })
            {
                await AwaitApprovalOperationsAsync(viewModel);
            }
        }
    }

    private static long GetPrivateLong(ChatViewModel viewModel, string fieldName)
    {
        FieldInfo field = typeof(ChatViewModel).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find {fieldName}.");
        return (long)field.GetValue(viewModel)!;
    }

    private static int GetPrivateDictionaryCount(ChatViewModel viewModel, string fieldName)
    {
        FieldInfo? field = typeof(ChatViewModel).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        object value = field.GetValue(viewModel)!;
        return (int)value.GetType().GetProperty("Count")!.GetValue(value)!;
    }

    private static ListSkillsResult CreateSkillsResult(
        int count,
        long generation,
        bool isStale = false,
        bool isTruncated = false,
        string namePrefix = "skill")
        => new()
        {
            Generation = generation,
            IsStale = isStale,
            IsTruncated = isTruncated,
            Skills = Enumerable.Range(0, count)
                .Select(index => new SkillInfo
                {
                    Name = $"{namePrefix}-{index:000}",
                    Description = $"Description {index}",
                    Scope = "repo",
                    Path = $@"C:\skills\{namePrefix}-{index:000}\SKILL.md",
                    Enabled = index % 5 != 0,
                })
                .ToArray(),
        };

    private static void ApplyRateLimitsPush(
        ChatViewModel viewModel,
        RateLimitsResult result,
        long generation,
        long pushVersion)
    {
        MethodInfo method = typeof(ChatViewModel).GetMethod(
            "ApplyRateLimitsPush",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ApplyRateLimitsPush.");
        method.Invoke(viewModel, [result, generation, pushVersion]);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("Timed out waiting for the view model state to update.");
            }

            await Task.Delay(10);
        }
    }

    private static RateLimitsResult UsageResult(int usedPercent)
        => new()
        {
            RateLimits = new RateLimitInfo
            {
                LimitId = "codex",
                Primary = new RateLimitWindowInfo
                {
                    UsedPercent = usedPercent,
                    WindowDurationMinutes = 300,
                },
            },
        };

    private static async Task<RateLimitsResult> WaitForReadReleaseAsync(SemaphoreSlim releaseRead)
    {
        await releaseRead.WaitAsync();
        return UsageResult(5);
    }

    private static Task RaiseConversationEventAsync(ChatViewModel viewModel, ConversationEvent value)
    {
        if (viewModel.SelectedThread is null)
        {
            // Simulate a live conversation without starting an asynchronous history read.
            // Preserve any explicit read-only selection made by the test.
            FieldInfo selectedThread = typeof(ChatViewModel).GetField("selectedThread", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Could not find selectedThread.");
            selectedThread.SetValue(viewModel, new ThreadSummary { Id = value.ThreadId ?? "test-thread" });
            MarkSelectedThreadJoinedForFixture(viewModel);
        }

        if (string.IsNullOrEmpty(value.ThreadId))
        {
            value.ThreadId = viewModel.SelectedThread!.Id;
        }

        if (!string.IsNullOrWhiteSpace(value.ItemId) && string.IsNullOrWhiteSpace(value.TurnId))
        {
            value.TurnId = "test-turn";
        }

        MethodInfo method = typeof(ChatViewModel).GetMethod(
            "OnConversationEventAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find OnConversationEventAsync.");

        return (Task)method.Invoke(viewModel, [Notification(value)])!;
    }

    private static Task RaiseContextCompactedAsync(ChatViewModel viewModel, ContextCompactionEvent value)
    {
        MethodInfo method = typeof(ChatViewModel).GetMethod(
            "OnContextCompactedAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find OnContextCompactedAsync.");

        return (Task)method.Invoke(viewModel, [Notification(value)])!;
    }

    private static ExtensionSettings GetSettings(ChatViewModel viewModel)
    {
        FieldInfo field = typeof(ChatViewModel).GetField(
            "settings",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find settings.");

        return (ExtensionSettings)field.GetValue(viewModel)!;
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteConnectionLoss_EnablesConnectAndRestart()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.IsFalse(vm.ConnectCommand.CanExecute);
        Assert.IsFalse(vm.RestartCommand.CanExecute);
        var raised = new List<string>();
        vm.ConnectCommand.PropertyChanged += (_, _) => raised.Add("connect");
        vm.RestartCommand.PropertyChanged += (_, _) => raised.Add("restart");

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Degraded,
            Message = "The remote codex app-server connection closed. Reconnect to continue.",
        });

        Assert.IsTrue(vm.IsDegraded);
        Assert.IsTrue(vm.ConnectCommand.CanExecute);
        Assert.IsTrue(vm.RestartCommand.CanExecute);
        CollectionAssert.Contains(raised, "connect");
        CollectionAssert.Contains(raised, "restart");
    }

    [TestMethod]
    public async Task ChatViewModel_ApplySavedRemoteProfile_ReconnectsAndShowsTarget()
    {
        var bridge = new FakeWorkerBridge();
        var store = new MemorySettingsStore(new ExtensionSettings());
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        SetWorkingDirectory(vm, Path.GetTempPath());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.AreEqual("Local", vm.ConnectionTargetText);

        vm.RemoteProfiles.AddCommand.Execute(null);
        RemoteProfileViewModel profile = vm.RemoteProfiles.SelectedProfile!;
        profile.Name = "Build box";
        profile.Endpoint = "wss://build.example.invalid";
        profile.TokenFilePath = @"C:\tokens\codex.token";
        profile.LocalRoot = @"C:\repo";
        profile.ServerRoot = "/srv/repo";
        profile.IsEnabled = true;

        // Unsaved edits are never applied.
        await RunCommandAsync(vm.ApplyRemoteProfileCommand);
        Assert.AreEqual(0, bridge.ConnectCallCount);
        Assert.AreEqual("Save the profile before connecting with it.", vm.RemoteProfiles.StatusText);

        vm.RemoteProfiles.SaveCommand.Execute(null);
        await RunCommandAsync(vm.ApplyRemoteProfileCommand);

        Assert.AreEqual(1, bridge.ConnectCallCount);
        Assert.AreEqual("Build box", store.Settings.SelectedRemoteProfileName);
        Assert.AreEqual("Build box", vm.ConnectionTargetText);
        Assert.AreEqual("Connected with remote profile 'Build box'.", vm.RemoteProfiles.StatusText);

        await RunCommandAsync(vm.UseLocalAppServerCommand);

        Assert.AreEqual(2, bridge.ConnectCallCount);
        Assert.IsNull(store.Settings.SelectedRemoteProfileName);
        Assert.AreEqual("Local", vm.ConnectionTargetText);
        Assert.AreEqual(1, store.Settings.RemoteProfiles.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteCredentialFinalization_AcceptsReadyAndRejectsRetiredOwner()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(SavedRemoteProfile())));
        SetWorkingDirectory(vm, Path.GetTempPath());
        WorkerStatus RemoteStatus(WorkerConnectionState state, string partition, long ownerGeneration)
            => new()
            {
                State = state,
                Target = new ConnectionTargetSnapshot
                {
                    Kind = ConnectionTargetKind.Remote,
                    DisplayName = "Build box",
                    Generation = 1,
                    OwnerGeneration = ownerGeneration,
                    StatePartitionFingerprint = partition,
                },
            };
        WorkerStatus provisional = RemoteStatus(WorkerConnectionState.Connecting, "provisional", 1);
        WorkerStatus finalized = RemoteStatus(WorkerConnectionState.Connecting, "credential-bound", 2);
        WorkerStatus ready = RemoteStatus(WorkerConnectionState.Ready, "credential-bound", 2);
        bridge.ConnectHandler = async () =>
        {
            await bridge.PublishStateAsync(provisional);
            await bridge.PublishStateAsync(finalized);
            await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
            Assert.AreEqual(AccountState.SignedIn, vm.Account.State, "Account events must be accepted before Ready.");
            await bridge.PublishStateAsync(ready);
            return ready;
        };

        await RunCommandAsync(vm.ApplyRemoteProfileCommand);

        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
        Assert.AreEqual(2L, vm.Status.Target?.OwnerGeneration);
        Assert.AreEqual(1L, vm.Status.Target?.Generation);
        Assert.AreEqual("Build box", vm.ConnectionTargetText);
        Assert.AreEqual("Connected with remote profile 'Build box'.", vm.RemoteProfiles.StatusText);
        Assert.IsTrue(vm.UseLocalAppServerCommand.CanExecute);
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedOut }, provisional);
        await bridge.PublishStateAsync(provisional);
        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
        Assert.AreEqual(AccountState.SignedIn, vm.Account.State);
        await bridge.PublishStateAsync(RemoteStatus(WorkerConnectionState.Degraded, "different-credential", 2));
        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State, "A different partition at the same generation remains invalid.");
        Assert.AreEqual("credential-bound", vm.Status.Target?.StatePartitionFingerprint);
    }

    [TestMethod]
    public async Task ChatViewModel_ConnectionTargetLabel_SaysConnectedOnlyForLiveStates()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        foreach ((WorkerConnectionState state, string expected) in new[]
        {
            (WorkerConnectionState.Ready, "Connected to:"),
            (WorkerConnectionState.Degraded, "Target:"),
            (WorkerConnectionState.Busy, "Connected to:"),
            (WorkerConnectionState.Disconnected, "Target:"),
            (WorkerConnectionState.WaitingForApproval, "Connected to:"),
            (WorkerConnectionState.Connecting, "Target:"),
        })
        {
            raised.Clear();
            await bridge.PublishStateAsync(new WorkerStatus { State = state });
            Assert.AreEqual(expected, vm.ConnectionTargetLabel, state.ToString());
            CollectionAssert.Contains(raised, nameof(ChatViewModel.ConnectionTargetLabel), state.ToString());
        }
    }

    [TestMethod]
    public async Task ChatViewModel_FailedRemoteConnect_OffersReconnectThatRerunsTheSavedProfileConnect()
    {
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromException<WorkerStatus>(new InvalidOperationException("worker unavailable")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(SavedRemoteProfile())));
        SetWorkingDirectory(vm, Path.GetTempPath());

        Assert.IsFalse(await ConnectDirectlyAsync(vm, Path.GetTempPath()));

        Assert.AreEqual(WorkerConnectionState.Degraded, vm.Status.State);
        Assert.AreEqual(ConnectionTargetKind.Remote, vm.Status.Target?.Kind);
        Assert.AreEqual("Build box", vm.Status.Target?.DisplayName);
        Assert.AreEqual(0, vm.Status.Target?.Generation);
        Assert.AreEqual("Reconnect remote app-server", vm.RestartActionText);
        Assert.AreEqual(vm.Status.Message, vm.StatusDetailText, "A failed connection never shows the account placeholder.");
        Assert.IsFalse(vm.IsRecovering, "A non-transient first-start failure does not retry automatically.");

        bridge.ConnectHandler = null;
        await RunCommandAsync(vm.RestartCommand);

        Assert.AreEqual(0, bridge.RestartCallCount, "A remote target must never trigger a local restart.");
        Assert.AreEqual(0, bridge.ReconnectRequests.Count, "No generation snapshot exists to reconnect.");
        Assert.AreEqual(2, bridge.ConnectCallCount, "Recovery reruns the saved-profile connect.");
        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
    }

    [TestMethod]
    public async Task ChatViewModel_FirstWorkerStartTimeout_RecoversWithoutDraftIsolationOrConversationSelection()
    {
        var bridge = new FakeWorkerBridge
        {
            ConnectHandler = () => Task.FromException<WorkerStatus>(new TimeoutException("The operation has timed out.")),
        };
        var replacement = new FakeWorkerBridge
        {
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "thread-first" }],
            }),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()),
            bridgeFactory: () => replacement);

        // No working directory is recorded yet, as on a real cold start.
        vm.ComposerText = "typed before the Worker started";

        Assert.IsFalse(await ConnectDirectlyAsync(vm, Path.GetTempPath()));
        await WaitForAsync(() => vm.Status.State == WorkerConnectionState.Ready
            && !vm.IsRecovering
            && string.IsNullOrEmpty(vm.RecoveryStatusText));

        Assert.AreEqual(1, replacement.ConnectCallCount, "The first recovery attempt runs without a delay.");
        Assert.AreEqual("thread-first", vm.Threads.Single().Id);
        Assert.IsNull(vm.QuarantinedDraft, "No previous owner exists, so the composer is not isolated.");
        Assert.AreEqual("typed before the Worker started", vm.ComposerText);
        Assert.AreEqual(string.Empty, vm.RecoveryStatusText, "A first connection has no conversation to choose again.");
        Assert.AreNotEqual("Checking account...", vm.StatusDetailText);
    }

    [TestMethod]
    public async Task ChatViewModel_ProfileActionQueuedBehindAConnect_StillDispatchesItsConnect()
    {
        var release = new TaskCompletionSource<WorkerStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge();
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it below.
        bridge.ConnectHandler = () => release.Task;
#pragma warning restore VSTHRD003
        var store = new MemorySettingsStore(SettingsWith(SavedRemoteProfile()));
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        SetWorkingDirectory(vm, Path.GetTempPath());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        Task<bool> first = ConnectDirectlyAsync(vm, Path.GetTempPath());
        Task useLocal = RunCommandAsync(vm.UseLocalAppServerCommand);
        bridge.ConnectHandler = null;
        release.SetResult(new WorkerStatus { State = WorkerConnectionState.Ready });
        await first;
        await useLocal;

        Assert.AreEqual(2, bridge.ConnectCallCount, "The queued switch to local must dispatch its own connect.");
        Assert.IsNull(store.Settings.SelectedRemoteProfileName);
        Assert.AreEqual("Local", vm.ConnectionTargetText);
        Assert.AreEqual("Connected to the local codex app-server.", vm.RemoteProfiles.StatusText);
    }

    private static Task<bool> ConnectDirectlyAsync(ChatViewModel viewModel, string directory)
    {
        MethodInfo method = typeof(ChatViewModel).GetMethod("ConnectWithDirectoryAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ConnectWithDirectoryAsync.");
        return (Task<bool>)method.Invoke(viewModel, [directory, false, false])!;
    }

    [TestMethod]
    public async Task ChatViewModel_ApplyRemoteProfile_ConnectsTheRowItWasInvokedFor()
    {
        RemoteConnectionProfile first = SavedRemoteProfile();
        ExtensionSettings settings = SettingsWith(first);
        settings.RemoteProfiles.Add(new RemoteConnectionProfile
        {
            Name = "Second",
            Endpoint = "wss://second.example.invalid",
            TokenFilePath = @"C:\tokens\second.token",
            LocalRoot = @"C:\second",
            ServerRoot = "/second",
            Enabled = true,
        });
        var store = new MemorySettingsStore(settings);
        var bridge = new FakeWorkerBridge();
        string? selectionAtConnect = null;
        bridge.OnConnect = () => selectionAtConnect = store.Settings.SelectedRemoteProfileName;
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: store);
        SetWorkingDirectory(vm, Path.GetTempPath());
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        // Apply waits behind another operation; the user then selects a different row.
        var gateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task gateHolder = vm.RemoteProfiles.OperationGate.ExecuteAsync(async () =>
        {
            gateEntered.SetResult(true);
            // This test releases the barrier from a separate task; the callback has no UI-affine work.
#pragma warning disable VSTHRD003
            await releaseGate.Task;
#pragma warning restore VSTHRD003
        });
        var gateHolderCompletion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = gateHolder.ContinueWith(
            completed => gateHolderCompletion.TrySetResult(
                completed.IsFaulted ? completed.Exception!.GetBaseException()
                : completed.IsCanceled ? new TaskCanceledException(completed)
                : null),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await gateEntered.Task;
        Task apply = RunCommandAsync(vm.ApplyRemoteProfileCommand);
        vm.RemoteProfiles.SelectedProfile = vm.RemoteProfiles.Profiles[1];
        releaseGate.SetResult(true);
        Exception? gateHolderFailure = await gateHolderCompletion.Task;
        Assert.IsNull(gateHolderFailure);
        await apply;

        Assert.AreEqual(1, bridge.ConnectCallCount);
        Assert.AreEqual("Build box", selectionAtConnect, "The bridge must read the invoked profile, not the newer selection.");
        Assert.AreEqual("Build box", vm.ConnectionTargetText);
        Assert.AreEqual("Connected with remote profile 'Build box'.", vm.RemoteProfiles.StatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_ApplyRemoteProfile_IsDisabledDuringTurn()
    {
        var bridge = new FakeWorkerBridge();
        var settings = new ExtensionSettings
        {
            SelectedRemoteProfileName = "Build box",
            RemoteProfiles =
            [
                new RemoteConnectionProfile
                {
                    Name = "Build box",
                    Endpoint = "wss://build.example.invalid",
                    TokenFilePath = @"C:\tokens\codex.token",
                    LocalRoot = @"C:\repo",
                    ServerRoot = "/srv/repo",
                    Enabled = true,
                },
            ],
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(settings));
        Assert.AreEqual("Build box", vm.ConnectionTargetText);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy, ThreadId = "t", TurnId = "turn" });
        Assert.IsFalse(vm.ApplyRemoteProfileCommand.CanExecute);
        Assert.IsFalse(vm.UseLocalAppServerCommand.CanExecute);

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "t" });
        Assert.IsTrue(vm.ApplyRemoteProfileCommand.CanExecute);
        Assert.IsTrue(vm.UseLocalAppServerCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_InterruptCommand_FollowsActiveTurnInEveryTurnState()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        // Remote UI refreshes a button only when its command raises CanExecute; the value alone
        // is never polled. Every status change must therefore raise the turn and account commands.
        var raised = 0;
        var accountRaised = 0;
        vm.InterruptCommand.PropertyChanged += (_, _) => raised++;
        vm.AccountCommand.PropertyChanged += (_, _) => accountRaised++;

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "t" });
        var thread = new ThreadSummary { Id = "t" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);
        Assert.IsFalse(vm.IsTurnActive);
        Assert.IsFalse(vm.InterruptCommand.CanExecute);

        // A turn observed from another client cannot be interrupted.
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy, ThreadId = "t", TurnId = "external-turn" });
        Assert.IsFalse(vm.InterruptCommand.CanExecute);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "t" });
        vm.ComposerText = "Start an owned turn";
        await RunCommandAsync(vm.SendCommand);
        Assert.AreEqual(1, bridge.StartTurnCallCount);
        // The acknowledged locally started turn remains interruptible while waiting for approval.
        foreach (WorkerConnectionState state in new[] { WorkerConnectionState.Busy, WorkerConnectionState.WaitingForApproval })
        {
            await bridge.PublishStateAsync(new WorkerStatus { State = state, ThreadId = "t", TurnId = "turn-1" });
            Assert.IsTrue(vm.IsTurnActive, state.ToString());
            Assert.IsTrue(vm.InterruptCommand.CanExecute, state.ToString());
        }

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "t" });
        Assert.IsFalse(vm.InterruptCommand.CanExecute);
        Assert.IsTrue(raised >= 4, $"InterruptCommand raised CanExecute {raised} time(s).");
        Assert.IsTrue(accountRaised >= 4, $"AccountCommand raised CanExecute {accountRaised} time(s).");
    }

    [TestMethod]
    public async Task ChatViewModel_InterruptOwnershipSurvivesTransientStatusAndRetiresOnExactCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-interrupt" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-interrupt" };
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => Task.FromResult("locally-started-turn");

        await SendMessageAsync(vm, "start implementation", clearComposer: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-interrupt",
            TurnId = "locally-started-turn",
        });
        Assert.IsTrue(vm.InterruptCommand.CanExecute);

        // A delayed prior-turn status must not erase ownership of the acknowledged active turn.
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-interrupt" });
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "An idle status has no interruptible current turn.");
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-interrupt",
            TurnId = "locally-started-turn",
        });
        Assert.IsTrue(vm.InterruptCommand.CanExecute, "The local-start marker should survive a transient null TurnId.");

        // A stale status for another turn also cannot erase the acknowledged marker.
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-interrupt",
            TurnId = "stale-turn",
        });
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "A different current turn must remain ineligible.");
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-interrupt",
            TurnId = "locally-started-turn",
        });
        Assert.IsTrue(vm.InterruptCommand.CanExecute, "A later current status for the acknowledged turn should recover eligibility.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-interrupt",
            TurnId = "locally-started-turn",
        });
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "Completion of the exact local turn retires its interrupt ownership.");
    }

    [TestMethod]
    [DataRow(WorkerConnectionState.Disconnected)]
    [DataRow(WorkerConnectionState.Degraded)]
    public async Task ChatViewModel_InterruptOwnership_IsClearedAtConnectionBoundary(WorkerConnectionState boundaryState)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }));
        WorkerStatus ready = OwnerStatus("interrupt-boundary-owner", 3, 7);
        ready.ThreadId = "thread-interrupt-boundary";
        await bridge.PublishStateAsync(ready);
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "interrupt-test-owner" };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        vm.SelectedThread = new ThreadSummary { Id = "thread-interrupt-boundary" };
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => Task.FromResult("boundary-local-turn");

        await SendMessageAsync(vm, "start turn before connection boundary", clearComposer: false);
        WorkerStatus busy = OwnerStatus("interrupt-boundary-owner", 3, 7);
        busy.State = WorkerConnectionState.Busy;
        busy.ThreadId = "thread-interrupt-boundary";
        busy.TurnId = "boundary-local-turn";
        await bridge.PublishStateAsync(busy);
        Assert.IsTrue(vm.InterruptCommand.CanExecute);

        WorkerStatus boundary = OwnerStatus("interrupt-boundary-owner", 3, 7);
        boundary.State = boundaryState;
        boundary.ThreadId = "thread-interrupt-boundary";
        await bridge.PublishStateAsync(boundary);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, $"{boundaryState} must clear interrupt ownership.");

        await bridge.PublishStateAsync(busy);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "A stale Busy status must not restore ownership after a connection boundary.");
    }

    [TestMethod]
    public async Task ChatViewModel_InterruptOwnership_CompletionBeforeStartAcknowledgementStaysRetired()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-completion-race" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-completion-race" });
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = async (_, _) =>
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.TurnCompleted,
                ThreadId = "thread-completion-race",
                TurnId = "completed-before-ack",
            });
            return "completed-before-ack";
        };

        await SendMessageAsync(vm, "start and complete quickly", clearComposer: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-completion-race",
            TurnId = "completed-before-ack",
        });

        Assert.IsFalse(vm.InterruptCommand.CanExecute, "A late StartTurn acknowledgement must not resurrect a turn already completed.");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "turn/started after the lost response")]
    [DataRow(true, DisplayName = "turn/started before the lost response")]
    public async Task ChatViewModel_InterruptOwnership_UnknownStartOutcomeAdoptsTheStartedTurn(bool startedBeforeFailure)
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-unknown-start" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-unknown-start" };
        await RunCommandAsync(vm.JoinThreadCommand);
        var turnStarted = new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "thread-unknown-start",
            TurnId = "turn-with-lost-response",
        };
        bridge.StartTurnHandler = async (_, _) =>
        {
            if (startedBeforeFailure)
            {
                await bridge.PublishConversationEventAsync(turnStarted);
            }

            throw new InvalidOperationException("The start response was lost after dispatch.");
        };

        await SendMessageAsync(vm, "start with a lost response", clearComposer: false);
        if (!startedBeforeFailure)
        {
            await bridge.PublishConversationEventAsync(turnStarted);
        }

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-unknown-start",
            TurnId = "turn-with-lost-response",
        });
        Assert.IsTrue(vm.InterruptCommand.CanExecute, "The turn identified by turn/started belongs to the lost local start.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-unknown-start",
            TurnId = "turn-with-lost-response",
        });
        Assert.IsFalse(vm.InterruptCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_InterruptOwnership_NewerLocalStartSupersedesAnUnknownStartOutcome()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()))
        {
            SelectedThread = new ThreadSummary { Id = "thread-superseded-start" },
        };
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-superseded-start" });
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => throw new InvalidOperationException("The start response was lost after dispatch.");
        await SendMessageAsync(vm, "start with a lost response", clearComposer: false);

        Assert.IsTrue(vm.HasPermissionRecoveryHold);
        await RunCommandAsync(vm.DiscardPermissionRecoveryCommand);
        bridge.StartTurnHandler = (_, _) => Task.FromResult("acknowledged-turn");
        await SendMessageAsync(vm, "start again", clearComposer: false);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-superseded-start",
            TurnId = "acknowledged-turn",
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "thread-superseded-start",
            TurnId = "external-turn",
        });
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = "thread-superseded-start",
            TurnId = "external-turn",
        });
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "A later turn must not be attributed to a superseded lost start.");
    }

    [TestMethod]
    public void BoundedOrderedMap_EvictsOldestLiveEntryAfterOutOfOrderRemoval()
    {
        var map = new BoundedOrderedMap<string, int>(2, StringComparer.Ordinal);
        Assert.IsTrue(map.TryAdd("a", 1));
        Assert.IsTrue(map.TryAdd("b", 2));
        Assert.IsFalse(map.TryAdd("a", 3), "An existing key is left unchanged.");
        Assert.IsTrue(map.Remove("a", out int removed));
        Assert.AreEqual(1, removed);

        Assert.IsTrue(map.TryAdd("c", 3));
        Assert.IsTrue(map.TryAdd("d", 4));

        Assert.AreEqual(2, map.Count);
        Assert.IsFalse(map.ContainsKey("b"), "The oldest live entry is evicted first.");
        Assert.AreEqual("c,d", string.Join(",", map.Entries.Select(static entry => entry.Key)));
    }

    [TestMethod]
    public async Task ChatViewModel_InterruptOwnership_DoesNotCrossThreadOrOwnerChanges()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }));
        WorkerStatus ownerAReady = OwnerStatus("interrupt-owner-a", 1, 1);
        ownerAReady.ThreadId = "thread-owner-a";
        await bridge.PublishStateAsync(ownerAReady);
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "interrupt-test-owner" };
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        vm.SelectedThread = new ThreadSummary { Id = "thread-owner-a" };
        await RunCommandAsync(vm.JoinThreadCommand);
        bridge.StartTurnHandler = (_, _) => Task.FromResult("owner-a-turn");

        await SendMessageAsync(vm, "start owned turn", clearComposer: false);
        WorkerStatus ownerABusy = OwnerStatus("interrupt-owner-a", 1, 1);
        ownerABusy.State = WorkerConnectionState.Busy;
        ownerABusy.ThreadId = "thread-owner-a";
        ownerABusy.TurnId = "owner-a-turn";
        await bridge.PublishStateAsync(ownerABusy);
        Assert.IsTrue(vm.InterruptCommand.CanExecute);

        vm.SelectedThread = new ThreadSummary { Id = "thread-owner-b" };
        WorkerStatus wrongThread = OwnerStatus("interrupt-owner-a", 1, 1);
        wrongThread.State = WorkerConnectionState.Busy;
        wrongThread.ThreadId = "thread-owner-b";
        wrongThread.TurnId = "owner-a-turn";
        await bridge.PublishStateAsync(wrongThread);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "A selected/status thread switch must not expose the old turn's interrupt.");

        await bridge.PublishStateAsync(OwnerStatus("interrupt-owner-b", 2, 2));
        WorkerStatus staleOwnerTurn = OwnerStatus("interrupt-owner-b", 2, 2);
        staleOwnerTurn.State = WorkerConnectionState.Busy;
        staleOwnerTurn.ThreadId = "thread-owner-b";
        staleOwnerTurn.TurnId = "owner-a-turn";
        await bridge.PublishStateAsync(staleOwnerTurn);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "An acknowledged turn from a previous owner cannot become interruptible in a new owner.");
    }

    [TestMethod]
    public async Task ChatViewModel_ActiveGoalUsesPrimaryStopAndWaitsForExactTurnCompletion()
    {
        var stopResult = new TaskCompletionSource<StopThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal("goal-thread"),
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it after publishing completion.
            StopThreadGoalHandler = (_, _) => stopResult.Task,
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "goal-thread" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = thread.Id,
            TurnId = "external-turn",
        });
        vm.ComposerText = "keep this draft while stopping";

        Assert.AreEqual("Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute);
        Assert.IsFalse(vm.InterruptCommand.CanExecute, "Goal stop replaces the duplicate Interrupt control, including external turns.");
        Task stopTask = RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count);
        Assert.IsTrue(vm.IsGoalStopPending);
        Assert.AreEqual("Stopping", vm.SendButtonText);
        Assert.IsFalse(vm.SendCommand.CanExecute);
        Assert.AreEqual("keep this draft while stopping", vm.ComposerText);

        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent
        {
            ThreadId = thread.Id,
            TurnId = "external-turn",
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "ship safely", Status = ThreadGoalStatus.Paused },
        });
        Assert.IsTrue(vm.IsGoalStopPending, "A paused-goal notification does not imply the active turn has finished.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = thread.Id,
            TurnId = "external-turn",
        });
        Assert.IsTrue(vm.IsGoalStopPending, "Completion is remembered, but Stop remains pending until its RPC result arrives.");
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });

        StopThreadGoalRequest request = bridge.StopThreadGoalRequests.Single();
        stopResult.SetResult(new StopThreadGoalResult
        {
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "ship safely", Status = ThreadGoalStatus.Paused },
            PauseOutcome = GoalStopStepOutcome.Succeeded,
            InterruptOutcome = GoalStopStepOutcome.Succeeded,
            TurnId = "external-turn",
        });
        await stopTask;

        Assert.IsFalse(vm.IsGoalStopPending);
        Assert.AreEqual("Send", vm.SendButtonText);
        Assert.AreEqual("keep this draft while stopping", vm.ComposerText);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_ActiveGoalCanBeStoppedBetweenTurns()
    {
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal("between-turns") };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "between-turns" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);

        Assert.IsNull(vm.Status.TurnId);
        Assert.AreEqual("Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute, "An active goal remains stoppable during the gap between turns.");
        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.IsFalse(vm.IsGoalStopPending);
        Assert.AreEqual("Send", vm.SendButtonText);
    }

    [TestMethod]
    public async Task ChatViewModel_StopGoalUsesWorkerTurnIdWhenStatusHasNotObservedItYet()
    {
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal("new-turn-id") };
        var resultGate = new TaskCompletionSource<StopThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it after verifying the target turn.
        bridge.StopThreadGoalHandler = (_, _) => resultGate.Task;
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "new-turn-id" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);

        Task stopTask = RunCommandAsync(vm.SendCommand);
        StopThreadGoalRequest request = bridge.StopThreadGoalRequests.Single();
        resultGate.SetResult(new StopThreadGoalResult
        {
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "goal", Status = ThreadGoalStatus.Paused },
            PauseOutcome = GoalStopStepOutcome.Succeeded,
            InterruptOutcome = GoalStopStepOutcome.Succeeded,
            TurnId = "turn-arrived-before-status",
        });
        await stopTask;

        Assert.IsTrue(vm.IsGoalStopPending, "A null/old UI turn snapshot cannot override the Worker’s target turn id.");
        Assert.AreEqual("Stopping", vm.SendButtonText);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = thread.Id,
            TurnId = "turn-arrived-before-status",
        });
        Assert.IsFalse(vm.IsGoalStopPending);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleGoalReadCannotOverwriteNewerGoalNotification()
    {
        var read = new TaskCompletionSource<ThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test owns this read and releases it after publishing a newer goal notification.
        var bridge = new FakeWorkerBridge { GetThreadGoalHandler = (_, _) => read.Task };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "goal-revision" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent
        {
            ThreadId = thread.Id,
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "newer state", Status = ThreadGoalStatus.Paused },
        });
        read.SetResult(new ThreadGoalResult
        {
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "stale state", Status = ThreadGoalStatus.Active },
        });
        await Task.Delay(20);

        Assert.IsFalse(vm.IsGoalStopMode);
        Assert.AreEqual("newer state", vm.SelectedThreadGoal?.Objective);
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownGoalStopReconcilesBeforeAllowingExplicitRetry()
    {
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal("unknown-stop"),
            StopThreadGoalHandler = (_, _) => Task.FromResult(new StopThreadGoalResult
            {
                IsSupported = true,
                PauseOutcome = GoalStopStepOutcome.OutcomeUnknown,
                InterruptOutcome = GoalStopStepOutcome.OutcomeUnknown,
                Message = "result uncertain",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "unknown-stop" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);

        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count, "An unknown outcome is reconciled with a read and never auto-retried.");
        Assert.AreEqual("Retry Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownPausedGoalWithActiveTurnOffersExplicitRetry()
    {
        const string threadId = "unknown-paused-running";
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal(threadId),
        };
        bridge.StopThreadGoalHandler = (_, _) =>
        {
            bridge.CurrentThreadGoal = new ThreadGoalInfo
            {
                ThreadId = threadId,
                Objective = "finish the task",
                Status = ThreadGoalStatus.Paused,
            };
            return Task.FromResult(new StopThreadGoalResult
            {
                IsSupported = true,
                PauseOutcome = GoalStopStepOutcome.Succeeded,
                InterruptOutcome = GoalStopStepOutcome.OutcomeUnknown,
                TurnId = "still-running",
            });
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = "still-running",
        });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);

        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual("Paused", vm.SelectedThreadGoal?.Status.ToString());
        Assert.AreEqual("Retry Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute);
        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count, "The unknown interrupt is never retried automatically.");
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownStopWithClearedGoalAndActiveTurnOffersExplicitRetry()
    {
        const string threadId = "unknown-cleared-running";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        bridge.StopThreadGoalHandler = (_, _) =>
        {
            bridge.CurrentThreadGoal = null;
            return Task.FromResult(new StopThreadGoalResult
            {
                IsSupported = true,
                PauseOutcome = GoalStopStepOutcome.OutcomeUnknown,
                InterruptOutcome = GoalStopStepOutcome.OutcomeUnknown,
                TurnId = "still-running",
            });
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = "still-running",
        });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);

        await RunCommandAsync(vm.SendCommand);

        Assert.IsNull(vm.SelectedThreadGoal);
        Assert.AreEqual("Retry Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute, "A missing goal must not hide the explicit Stop retry while its thread still runs.");
    }

    [TestMethod]
    public void ChatToolWindowXaml_PrimaryGoalStopHasAccessibleNameAndStatusRegion()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{resourceName}' not found.");
        XDocument doc = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XElement? primary = doc.Descendants(presentation + "Button")
            .SingleOrDefault(button => button.Attribute("Command")?.Value == "{Binding SendCommand}");

        Assert.IsNotNull(primary);
        Assert.AreEqual("{Binding SendButtonText}", primary!.Attribute("AutomationProperties.Name")?.Value);
        Assert.AreEqual("{Binding SendButtonGlyph}", primary.Attribute("Content")?.Value);
        Assert.AreEqual("{Binding PrimaryActionHelpText}", primary.Attribute("AutomationProperties.HelpText")?.Value);
        Assert.IsTrue(doc.Descendants(presentation + "TextBlock")
            .Any(text => text.Attribute("Text")?.Value == "{Binding GoalStopStatusText}"
                && text.Attribute("AutomationProperties.LiveSetting")?.Value == "Assertive"));
    }

    [TestMethod]
    public async Task ChatViewModel_CtrlEnterNeverTriggersGoalStop()
    {
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal("keyboard-goal") };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var thread = new ThreadSummary { Id = "keyboard-goal" };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = thread.Id });
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);
        vm.ComposerText = "a draft typed while the goal runs";

        Assert.AreEqual("Stop", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute);
        Assert.IsFalse(vm.SendKeyCommand.CanExecute, "The Send shortcut must not become a Stop shortcut.");
        await RunCommandAsync(vm.SendKeyCommand);

        Assert.AreEqual(0, bridge.StopThreadGoalRequests.Count);
        Assert.AreEqual(0, bridge.StartTurnCallCount);
        Assert.AreEqual("a draft typed while the goal runs", vm.ComposerText);

        // Remote UI does not poll command state: each Goal-mode transition must raise the
        // shortcut's CanExecute notification.
        int notifications = 0;
        vm.SendKeyCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AsyncCommand.CanExecute))
            {
                notifications++;
            }
        };
        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent
        {
            ThreadId = thread.Id,
            Goal = new ThreadGoalInfo { ThreadId = thread.Id, Objective = "finish the task", Status = ThreadGoalStatus.Paused },
        });
        Assert.IsTrue(vm.SendKeyCommand.CanExecute);
        Assert.IsTrue(notifications > 0, "Leaving Goal mode must notify the shortcut's CanExecute.");

        notifications = 0;
        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent { ThreadId = thread.Id, Goal = ActiveGoal(thread.Id) });
        Assert.IsFalse(vm.SendKeyCommand.CanExecute);
        Assert.IsTrue(notifications > 0, "Entering Goal mode must notify the shortcut's CanExecute.");
    }

    [TestMethod]
    public async Task ChatViewModel_PrimaryActionVisibilityFollowsSlashCommandSelection()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.SlashCommands.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor("/status", "Show status"),
        ]);

        vm.SlashCommands.AcceptSuggestionCommand.Execute(null);
        await WaitForAsync(() => vm.SlashCommands.HasActiveCommand);

        Assert.IsFalse(vm.IsPrimaryActionVisible);
        Assert.IsTrue(vm.ShowSlashExecuteButton);
        CollectionAssert.Contains(changed, nameof(ChatViewModel.IsPrimaryActionVisible));
        CollectionAssert.Contains(changed, nameof(ChatViewModel.ShowSlashExecuteButton));
    }

    [TestMethod]
    public async Task ChatViewModel_FailedStopReadCanBeCheckedAgainUntilResolved()
    {
        const string threadId = "unknown-read-fails";
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal(threadId),
            StopThreadGoalHandler = (_, _) => throw new TimeoutException("worker timed out"),
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        bridge.GetThreadGoalHandler = (_, _) => throw new InvalidOperationException("read failed");

        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual("Check Stop Status", vm.SendButtonText);
        Assert.IsTrue(vm.SendCommand.CanExecute, "A failed verification read can be retried explicitly.");
        Assert.IsFalse(vm.IsGoalStopPending);

        bridge.GetThreadGoalHandler = null;
        bridge.CurrentThreadGoal = new ThreadGoalInfo { ThreadId = threadId, Objective = "finish the task", Status = ThreadGoalStatus.Paused };
        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count, "Checking the status never sends another stop.");
        Assert.AreEqual("Send", vm.SendButtonText);
        Assert.AreEqual("Goal stopped.", vm.GoalStopStatusText);
    }

    [TestMethod]
    [DataRow(ThreadGoalStatus.Complete)]
    [DataRow(ThreadGoalStatus.Blocked)]
    [DataRow(ThreadGoalStatus.BudgetLimited)]
    [DataRow(null)]
    public async Task ChatViewModel_UnknownStopWithEndedGoalRestoresSend(ThreadGoalStatus? endedStatus)
    {
        const string threadId = "unknown-ended";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        bridge.StopThreadGoalHandler = (_, _) =>
        {
            bridge.CurrentThreadGoal = endedStatus is { } status
                ? new ThreadGoalInfo { ThreadId = threadId, Objective = "finish the task", Status = status }
                : null;
            return Task.FromException<StopThreadGoalResult>(new TimeoutException("worker timed out"));
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);

        await RunCommandAsync(vm.SendCommand);

        Assert.IsFalse(vm.IsGoalStopPending);
        Assert.AreEqual("Send", vm.SendButtonText);
        vm.ComposerText = "next message";
        Assert.IsTrue(vm.SendCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_StopCompletionNotifiesEveryComposerProperty()
    {
        const string threadId = "completion-notify";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId, turnId: "goal-turn");
        await RunCommandAsync(vm.SendCommand);
        Assert.IsTrue(vm.IsGoalStopPending);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "goal-turn",
        });

        Assert.IsFalse(vm.IsGoalStopPending);
        foreach (string name in new[]
        {
            nameof(ChatViewModel.IsGoalStopPending),
            nameof(ChatViewModel.GoalStopStatusText),
            nameof(ChatViewModel.SendButtonText),
            nameof(ChatViewModel.SendButtonGlyph),
            nameof(ChatViewModel.PrimaryActionHelpText),
            nameof(ChatViewModel.IsPrimaryActionVisible),
        })
        {
            CollectionAssert.Contains(changed, name);
        }
    }

    [TestMethod]
    public async Task ChatViewModel_UnsupportedStopRestoresOrdinaryComposer()
    {
        const string threadId = "unsupported-stop";
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal(threadId),
            StopThreadGoalHandler = (_, _) => Task.FromResult(new StopThreadGoalResult
            {
                IsSupported = false,
                UnavailableReason = "Thread goals are not supported by this app-server.",
            }),
        };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);

        await RunCommandAsync(vm.SendCommand);

        Assert.IsFalse(vm.IsGoalStopMode);
        Assert.AreEqual("Send", vm.SendButtonText);
        Assert.IsTrue(vm.HasGoalStopStatus);
        vm.ComposerText = "continue without goals";
        Assert.IsTrue(vm.SendCommand.CanExecute);
    }

    [TestMethod]
    public async Task ChatViewModel_RetryClearsWhenTheTurnEndsAndTheGoalIsPaused()
    {
        const string threadId = "retry-clears";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        bridge.StopThreadGoalHandler = (request, _) => Task.FromResult(new StopThreadGoalResult
        {
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
            Goal = new ThreadGoalInfo { ThreadId = threadId, Objective = "finish the task", Status = ThreadGoalStatus.Paused },
            PauseOutcome = GoalStopStepOutcome.Succeeded,
            InterruptOutcome = GoalStopStepOutcome.Failed,
            TurnId = "goal-turn",
            Message = "The app-server rejected the current turn interrupt.",
        });
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId, turnId: "goal-turn");

        await RunCommandAsync(vm.SendCommand);
        Assert.AreEqual("Retry Stop", vm.SendButtonText);
        Assert.AreEqual(ThreadGoalStatus.Paused, vm.SelectedThreadGoal?.Status, "A successful pause is retained when the interrupt fails.");

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        Assert.AreEqual("Send", vm.SendButtonText);
        Assert.AreEqual(1, bridge.StopThreadGoalRequests.Count);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleStopResultCannotApplyAfterReturningToTheThread()
    {
        const string threadId = "stale-return";
        var stopResult = new TaskCompletionSource<StopThreadGoalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it after switching threads.
        var bridge = new FakeWorkerBridge
        {
            CurrentThreadGoal = ActiveGoal(threadId),
            StopThreadGoalHandler = (_, _) => stopResult.Task,
        };
#pragma warning restore VSTHRD003
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        var other = new ThreadSummary { Id = "other-thread" };
        vm.Threads.Add(other);
        ThreadSummary original = vm.SelectedThread!;

        Task stopTask = RunCommandAsync(vm.SendCommand);
        vm.SelectedThread = other;
        vm.SelectedThread = original;
        await RunCommandAsync(vm.JoinThreadCommand);
        StopThreadGoalRequest request = bridge.StopThreadGoalRequests.Single();
        stopResult.SetResult(new StopThreadGoalResult
        {
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
            PauseOutcome = GoalStopStepOutcome.Failed,
            InterruptOutcome = GoalStopStepOutcome.NotRequired,
        });
        await stopTask;

        Assert.AreEqual("Stop", vm.SendButtonText, "The earlier operation's failure does not apply to the fresh projection.");
        Assert.IsFalse(vm.HasGoalStopStatus);
    }

    [TestMethod]
    public async Task ChatViewModel_ActiveGoalStillAllowsSlashCommandsAndResumeClearsStopMessage()
    {
        const string threadId = "slash-during-goal";
        var bridge = new FakeWorkerBridge { CurrentThreadGoal = ActiveGoal(threadId) };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        vm.SlashCommands.ShowSuggestions([new SlashCommandSuggestionDescriptor("/goal", "Manage the goal")]);
        vm.SlashCommands.AcceptSuggestionCommand.Execute(null);
        await WaitForAsync(() => vm.SlashCommands.HasActiveCommand);

        Assert.IsTrue(vm.ShowSlashExecuteButton, "An active goal does not block slash commands such as /goal pause.");
        Assert.IsFalse(vm.IsPrimaryActionVisible);
        await RunCommandAsync(vm.SlashCommands.ClearCommandCommand);
        await WaitForAsync(() => !vm.SlashCommands.HasActiveCommand);

        await RunCommandAsync(vm.SendCommand);
        Assert.AreEqual("Goal stopped.", vm.GoalStopStatusText);
        await bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent { ThreadId = threadId, Goal = ActiveGoal(threadId) });

        Assert.AreEqual("Stop", vm.SendButtonText);
        Assert.IsFalse(vm.HasGoalStopStatus, "Resuming the goal clears the previous stop message.");
    }

    [TestMethod]
    public async Task ChatViewModel_PlanRechecksTheGoalStopFenceImmediatelyBeforeStartingTheTurn()
    {
        const string threadId = "plan-fence";
        var bridge = new FakeWorkerBridge { ExperimentalApi = true };
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        MethodInfo executePlan = typeof(ChatViewModel).GetMethod("ExecutePlanAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ExecutePlanAsync.");
        FieldInfo fence = typeof(ChatViewModel).GetField("goalStopFenceVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find goalStopFenceVersion.");
        long captured = (long)fence.GetValue(vm)!;

        // A Stop that starts while /plan awaits its request advances the fence.
        fence.SetValue(vm, captured + 1);
        bool staleStarted = await (Task<bool>)executePlan.Invoke(vm, [threadId, CreateTestPlanInvocation("plan the change"), captured])!;

        Assert.IsFalse(staleStarted);
        Assert.AreEqual(0, bridge.StartTurnCallCount, "A dequeued /plan never starts a turn after a Stop began.");

        bool currentStarted = await (Task<bool>)executePlan.Invoke(vm, [threadId, CreateTestPlanInvocation("plan the change"), captured + 1])!;
        Assert.IsTrue(currentStarted);
        Assert.AreEqual(1, bridge.StartTurnCallCount);
    }

    [TestMethod]
    public async Task ChatViewModel_ForkRechecksTheGoalStopFenceBeforeDispatch()
    {
        const string threadId = "fork-fence";
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        MethodInfo executeFork = typeof(ChatViewModel).GetMethod("ExecuteForkAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find ExecuteForkAsync.");
        FieldInfo fence = GoalStopFenceField();
        long captured = (long)fence.GetValue(vm)!;
        fence.SetValue(vm, captured + 1);

        bool forked = await (Task<bool>)executeFork.Invoke(vm, [threadId, captured])!;

        Assert.IsFalse(forked);
        Assert.AreEqual(0, bridge.ForkThreadRequests.Count(static request => request.CreateLinkedFork),
            "A dequeued /fork never dispatches after a Stop began.");
    }

    [TestMethod]
    public async Task ChatViewModel_ShellPreparationStoppedMidwayNeverOffersConfirmation()
    {
        const string threadId = "shell-fence";
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateJoinedGoalViewModelAsync(bridge, threadId);
        MethodInfo prepareShell = typeof(ChatViewModel).GetMethod("PrepareShellCommandAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find PrepareShellCommandAsync.");
        FieldInfo fence = GoalStopFenceField();
        long captured = (long)fence.GetValue(vm)!;

        bool staleQueued = await (Task<bool>)prepareShell.Invoke(vm, ["-- echo hi", threadId, captured - 1])!;
        Assert.IsFalse(staleQueued);
        Assert.AreEqual(0, bridge.ShellCommandPrepareRequests.Count, "A dequeued /shell is not prepared after a Stop began.");

        // A Stop that begins while the preparation request is in flight discards its confirmation.
        bridge.ShellCommandPrepareHandler = (request, _) =>
        {
            fence.SetValue(vm, captured + 1);
            return Task.FromResult(new ShellCommandPrepareResult
            {
                IsSupported = true,
                IsEligible = true,
                Confirmation = new ShellCommandConfirmationSnapshot { ConfirmationId = "c1", ThreadId = threadId, Command = request.Command },
            });
        };
        bool prepared = await (Task<bool>)prepareShell.Invoke(vm, ["-- echo hi", threadId, captured])!;

        Assert.IsFalse(prepared);
        Assert.IsNull(vm.ShellCommandConfirmation);
        Assert.AreEqual(1, bridge.ShellCommandPrepareRequests.Count);
    }

    private static FieldInfo GoalStopFenceField()
        => typeof(ChatViewModel).GetField("goalStopFenceVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find goalStopFenceVersion.");

    private static async Task<ChatViewModel> CreateJoinedGoalViewModelAsync(FakeWorkerBridge bridge, string threadId, string? turnId = null)
    {
        bridge.UseLegacyApprovalFixture = false;
        bridge.AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "goal-test-owner" };
        var vm = new ChatViewModel(bridge, autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ApprovalModeId = "ask" }));
        var thread = new ThreadSummary { Id = threadId };
        vm.Threads.Add(thread);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        await bridge.PublishAccountAsync(bridge.AccountStatusResult);
        vm.SelectedThread = thread;
        await RunCommandAsync(vm.JoinThreadCommand);
        await AwaitApprovalOperationsAsync(vm);
        if (turnId is not null)
        {
            await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy, ThreadId = threadId, TurnId = turnId });
        }

        return vm;
    }

    private static ThreadGoalInfo ActiveGoal(string threadId)
        => new() { ThreadId = threadId, Objective = "finish the task", Status = ThreadGoalStatus.Active };

    [TestMethod]
    public void ChatViewModel_ConnectionTargetFlyout_IsExclusiveWithUsageAndHistory()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));

        vm.IsHistoryOpen = true;
        vm.IsConnectionTargetOpen = true;
        Assert.IsFalse(vm.IsHistoryOpen);

        vm.IsUsageOpen = true;
        Assert.IsFalse(vm.IsConnectionTargetOpen);

        vm.CloseConnectionTargetCommand.Execute(null);
        Assert.IsFalse(vm.IsConnectionTargetOpen);
    }

    // Awaits the command body through the Remote UI entry point instead of fire-and-forget Execute.
    private static RemoteConnectionProfile SavedRemoteProfile() => new()
    {
        Name = "Build box",
        Endpoint = "wss://build.example.invalid",
        TokenFilePath = @"C:\tokens\codex.token",
        LocalRoot = @"C:\repo",
        ServerRoot = "/srv/repo",
        Enabled = true,
    };

    private static WorkerStatus RemoteStatus(RemoteConnectionProfile profile, WorkerConnectionState state, long generation = 7) => new()
    {
        State = state,
        Message = "The remote codex app-server stopped responding. Reconnect to continue.",
        Target = new ConnectionTargetSnapshot
        {
            Kind = ConnectionTargetKind.Remote,
            DisplayName = profile.Name,
            Fingerprint = profile.ComputeFingerprint(),
            Generation = generation,
        },
    };

    private static WorkerStatus AuthenticationRejectedStatus(RemoteConnectionProfile profile, long generation)
    {
        WorkerStatus status = RemoteStatus(profile, WorkerConnectionState.Degraded, generation);
        status.RecoveryFailureKind = WorkerRecoveryFailureKind.AuthenticationRejected;
        return status;
    }

    private static ExtensionSettings SettingsWith(RemoteConnectionProfile profile) => new()
    {
        RemoteProfiles = [profile],
        SelectedRemoteProfileName = profile.Name,
    };

    [TestMethod]
    public async Task ChatViewModel_RestartAction_DistinguishesLocalRestartFromRemoteReconnect()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Degraded,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local, Generation = 1 },
        });
        Assert.AreEqual("Restart local app-server", vm.RestartActionText);
        StringAssert.Contains(vm.RestartActionHelpText, "local codex app-server process");

        await bridge.PublishStateAsync(RemoteStatus(SavedRemoteProfile(), WorkerConnectionState.Degraded));
        Assert.AreEqual("Reconnect remote app-server", vm.RestartActionText);
        StringAssert.Contains(vm.RestartActionHelpText, "remote server itself is not restarted");
        CollectionAssert.Contains(raised, nameof(ChatViewModel.RestartActionText));
        CollectionAssert.Contains(raised, nameof(ChatViewModel.RestartActionHelpText));
    }

    [TestMethod]
    public async Task ChatViewModel_LocalRestart_UsesTheRestartOperation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings { WindowsSandboxBackendId = "follow" }));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Degraded,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local, Generation = 1 },
        });

        vm.SelectedWindowsSandboxBackendId = "preferMxc";
        await RunCommandAsync(vm.RestartCommand);

        Assert.AreEqual(1, bridge.RestartCallCount);
        Assert.AreEqual(0, bridge.ReconnectRequests.Count);
        Assert.AreEqual(WindowsSandboxBackendPreference.PreferMxc, bridge.LastRestartRequest?.WindowsSandboxBackend,
            "A local restart applies the saved backend, not the one cached from the failed start.");
        Assert.IsFalse(vm.HasWindowsSandboxBackendPending);
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteReconnect_SendsTheAppliedSnapshotAfterReloadingSettings()
    {
        var bridge = new FakeWorkerBridge();
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(RemoteStatus(profile, WorkerConnectionState.Degraded, generation: 9));

        await RunCommandAsync(vm.RestartCommand);

        Assert.AreEqual(0, bridge.RestartCallCount, "A remote target is never restarted.");
        RemoteReconnectRequest request = bridge.ReconnectRequests.Single();
        Assert.AreEqual("Build box", request.ProfileName);
        Assert.AreEqual(profile.ComputeFingerprint(), request.Fingerprint);
        Assert.AreEqual(9, request.ExpectedGeneration);
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteReconnect_ClearsConnectionFailureBannerWhenReady()
    {
        var bridge = new FakeWorkerBridge();
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(AuthenticationRejectedStatus(profile, generation: 9));
        Assert.AreEqual("Reconnection requires sign-in or updated credentials.", vm.RecoveryStatusText);

        bridge.ReconnectStatus = RemoteStatus(profile, WorkerConnectionState.Ready, generation: 10);
        await RunCommandAsync(vm.RestartCommand);

        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
        Assert.AreEqual(string.Empty, vm.RecoveryStatusText);
        Assert.IsFalse(vm.HasRecoveryStatus);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleReady_KeepsConnectionFailureBanner()
    {
        var bridge = new FakeWorkerBridge();
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(AuthenticationRejectedStatus(profile, generation: 9));

        await bridge.PublishStateAsync(RemoteStatus(profile, WorkerConnectionState.Ready, generation: 8));

        Assert.AreEqual(WorkerConnectionState.Degraded, vm.Status.State);
        Assert.AreEqual("Reconnection requires sign-in or updated credentials.", vm.RecoveryStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_RetiredBridgeConnectionLoss_DoesNotPublishFailureBanner()
    {
        var bridge = new FakeWorkerBridge();
        var retired = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        MethodInfo method = typeof(ChatViewModel).GetMethod("HandleConnectionLostAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [retired, WorkerRecoveryFailureKind.AuthenticationRejected])!;

        Assert.AreEqual(string.Empty, vm.RecoveryStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_RecoveryEndingAfterNewerReady_DoesNotPublishFailureBanner()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        MethodInfo method = typeof(ChatViewModel).GetMethod("FinishRecoveryAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(vm, [new ConnectionRecoveryResult(ConnectionRecoveryOutcome.Stopped, 5, WorkerRecoveryFailureKind.AuthenticationRejected)])!;

        Assert.AreEqual(string.Empty, vm.RecoveryStatusText);
        Assert.IsFalse(vm.IsRecovering);
    }

    [TestMethod]
    public async Task ChatViewModel_Ready_KeepsNonConnectionRecoveryNotices()
    {
        var bridge = new FakeWorkerBridge
        {
            StartThreadException = new StreamJsonRpc.RemoteInvocationException(
                "The Worker rejected the connection operation.",
                WorkerErrorCodes.ConnectionOperationRejected,
                errorData: "StaleGeneration"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await RunCommandAsync(vm.NewThreadCommand);
        StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Busy });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        StringAssert.Contains(vm.RecoveryStatusText, "outcome is unknown");
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteReconnect_RejectsChangedRemovedDisabledOrUnsavedProfiles()
    {
        RemoteConnectionProfile applied = SavedRemoteProfile();

        async Task AssertRejectedAsync(ExtensionSettings settings, ConnectionOperationRejectionReason reason, Action<ChatViewModel>? edit = null)
        {
            var bridge = new FakeWorkerBridge();
            using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(settings));
            edit?.Invoke(vm);
            await bridge.PublishStateAsync(RemoteStatus(applied, WorkerConnectionState.Degraded));

            await RunCommandAsync(vm.RestartCommand);

            Assert.AreEqual(0, bridge.ReconnectRequests.Count, reason.ToString());
            Assert.AreEqual(0, bridge.RestartCallCount);
            Assert.AreEqual(ChatViewModel.DescribeRejection(reason), vm.RemoteProfiles.StatusText);
        }

        RemoteConnectionProfile changed = SavedRemoteProfile();
        changed.Endpoint = "wss://other.example.invalid";
        await AssertRejectedAsync(SettingsWith(changed), ConnectionOperationRejectionReason.ProfileChanged);

        RemoteConnectionProfile disabled = SavedRemoteProfile();
        disabled.Enabled = false;
        await AssertRejectedAsync(SettingsWith(disabled), ConnectionOperationRejectionReason.ProfileUnavailable);

        await AssertRejectedAsync(new ExtensionSettings(), ConnectionOperationRejectionReason.ProfileUnavailable);

        await AssertRejectedAsync(
            SettingsWith(SavedRemoteProfile()),
            ConnectionOperationRejectionReason.ProfileChanged,
            vm => vm.RemoteProfiles.SelectedProfile!.ServerRoot = "/srv/edited");
    }

    [TestMethod]
    public async Task ChatViewModel_RemoteReconnect_ShowsTypedWorkerRejection()
    {
        var bridge = new FakeWorkerBridge
        {
            ReconnectException = new StreamJsonRpc.RemoteInvocationException(
                nameof(ConnectionOperationRejectionReason.StaleGeneration),
                WorkerErrorCodes.ConnectionOperationRejected,
                nameof(ConnectionOperationRejectionReason.StaleGeneration)),
        };
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(RemoteStatus(profile, WorkerConnectionState.Degraded));

        await RunCommandAsync(vm.RestartCommand);

        Assert.AreEqual(1, bridge.ReconnectRequests.Count);
        Assert.AreEqual(ChatViewModel.DescribeRejection(ConnectionOperationRejectionReason.StaleGeneration), vm.RemoteProfiles.StatusText);
        Assert.AreEqual(WorkerConnectionState.Degraded, vm.Status.State);
    }

    [TestMethod]
    public async Task ChatViewModel_HealthCheck_RequiresASavedEnabledProfileWithoutPendingEdits()
    {
        var bridge = new FakeWorkerBridge();
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        Assert.IsTrue(vm.CheckProfileHealthCommand.CanExecute);

        // Remote UI does not poll CanExecute, so every transition must also raise a notification.
        int notifications = 0;
        vm.CheckProfileHealthCommand.PropertyChanged += (_, args) =>
        {
            if (string.Equals(args.PropertyName, nameof(AsyncCommand.CanExecute), StringComparison.Ordinal))
            {
                notifications++;
            }
        };

        void AssertTransition(bool expected, string message)
        {
            Assert.AreEqual(expected, vm.CheckProfileHealthCommand.CanExecute, message);
            Assert.IsTrue(notifications > 0, $"No CanExecute notification: {message}");
            notifications = 0;
        }

        vm.RemoteProfiles.SelectedProfile!.Endpoint = "wss://edited.example.invalid";
        AssertTransition(false, "Pending edits block diagnosis.");

        vm.RemoteProfiles.SelectedProfile.Endpoint = profile.Endpoint;
        AssertTransition(true, "Reverting the edit re-enables diagnosis.");

        vm.RemoteProfiles.SelectedProfile.IsEnabled = false;
        AssertTransition(false, "A disabled profile cannot be diagnosed.");

        vm.RemoteProfiles.SelectedProfile.IsEnabled = true;
        AssertTransition(true, "Re-enabling the profile re-enables diagnosis.");

        vm.RemoteProfiles.AddCommand.Execute(null);
        AssertTransition(false, "An unsaved profile cannot be diagnosed.");
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task ChatViewModel_HealthCheck_ShowsHealthSeparatelyFromRpcState()
    {
        var bridge = new FakeWorkerBridge();
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local, Generation = 1 },
        });
        bool connectEnabled = vm.ConnectCommand.CanExecute;

        await RunCommandAsync(vm.CheckProfileHealthCommand);

        ConnectionDiagnosticsRequest request = bridge.DiagnoseRequests.Single();
        Assert.AreEqual("Build box", request.ProfileName);
        Assert.AreEqual(profile.Endpoint, request.Endpoint);
        Assert.IsTrue(vm.ConnectionHealth.HasResult);
        string observedAt = bridge.DiagnoseObservedAt.ToLocalTime().ToString("T", System.Globalization.CultureInfo.CurrentCulture);
        Assert.AreEqual($"Checked profile: 'Build box' at {observedAt}", vm.ConnectionHealth.CheckedProfileText, "The label names the observation time.");
        StringAssert.StartsWith(vm.ConnectionHealth.HealthText, "Health (/healthz): Healthy (HTTP 200");
        StringAssert.StartsWith(vm.ConnectionHealth.ReadyText, "Ready (/readyz): Unhealthy (HTTP 503");
        Assert.AreEqual("RPC connection: Not connected", vm.ConnectionHealth.RpcText, "An inactive profile is never inferred from health.");
        StringAssert.Contains(vm.ConnectionHealth.ScopeText, "does not prove");
        Assert.AreEqual(connectEnabled, vm.ConnectCommand.CanExecute, "Health never changes what Connect can do.");
        Assert.AreEqual(WorkerConnectionState.Ready, vm.Status.State);
    }

    [TestMethod]
    public async Task ChatViewModel_HealthCheck_RpcRowFollowsTheActiveTargetAndPathScope()
    {
        var bridge = new FakeWorkerBridge
        {
            DiagnoseHandler = request => Task.FromResult(new ConnectionDiagnosticsResult
            {
                ProfileName = request.ProfileName,
                RouteCoverage = RouteCoverage.Unverified,
                Health = new HealthProbeResult { State = HealthProbeState.Healthy, HttpStatus = 200 },
                Ready = new HealthProbeResult { State = HealthProbeState.Healthy, HttpStatus = 200 },
            }),
        };
        RemoteConnectionProfile profile = SavedRemoteProfile();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(SettingsWith(profile)));
        await bridge.PublishStateAsync(RemoteStatus(profile, WorkerConnectionState.Degraded));

        await RunCommandAsync(vm.CheckProfileHealthCommand);

        StringAssert.StartsWith(vm.ConnectionHealth.RpcText, "RPC connection: ");
        Assert.AreNotEqual("RPC connection: Not connected", vm.ConnectionHealth.RpcText);
        StringAssert.Contains(vm.ConnectionHealth.ScopeText, "routed path in the endpoint is not verified");
        Assert.AreEqual(WorkerConnectionState.Degraded, vm.Status.State, "A healthy root never upgrades RPC state.");
    }

    [TestMethod]
    public async Task ChatViewModel_HealthCheck_DiscardsStaleCompletionAndClearsOnChanges()
    {
        var pending = new TaskCompletionSource<ConnectionDiagnosticsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it below.
        var bridge = new FakeWorkerBridge { DiagnoseHandler = _ => pending.Task };
#pragma warning restore VSTHRD003
        RemoteConnectionProfile profile = SavedRemoteProfile();
        var settings = SettingsWith(profile);
        settings.RemoteProfiles.Add(new RemoteConnectionProfile
        {
            Name = "Second",
            Endpoint = "wss://second.example.invalid",
            TokenFilePath = @"C:\tokens\second.token",
            LocalRoot = @"C:\second",
            ServerRoot = "/second",
            Enabled = true,
        });
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(settings));

        Task check = RunCommandAsync(vm.CheckProfileHealthCommand);
        Assert.IsTrue(vm.ConnectionHealth.IsChecking);
        Assert.IsFalse(vm.CheckProfileHealthCommand.CanExecute, "Duplicate checks are disabled while one runs.");

        // A selection change invalidates the outstanding check; its late completion is dropped.
        vm.RemoteProfiles.SelectedProfile = vm.RemoteProfiles.Profiles[1];
        pending.SetResult(new ConnectionDiagnosticsResult
        {
            ProfileName = profile.Name,
            Health = new HealthProbeResult { State = HealthProbeState.Healthy },
            Ready = new HealthProbeResult { State = HealthProbeState.Healthy },
        });
        await check;

        Assert.IsFalse(vm.ConnectionHealth.HasResult);
        Assert.AreEqual(string.Empty, vm.ConnectionHealth.HealthText);

        // Editing the checked profile's metadata also invalidates an outstanding check.
        var editing = new TaskCompletionSource<ConnectionDiagnosticsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003 // The test owns this completion source and releases it below.
        bridge.DiagnoseHandler = _ => editing.Task;
#pragma warning restore VSTHRD003
        Task edited = RunCommandAsync(vm.CheckProfileHealthCommand);
        Assert.IsTrue(vm.ConnectionHealth.IsChecking);
        vm.RemoteProfiles.SelectedProfile!.Endpoint = "wss://edited.example.invalid";
        editing.SetResult(new ConnectionDiagnosticsResult
        {
            ProfileName = "Second",
            Health = new HealthProbeResult { State = HealthProbeState.Healthy },
            Ready = new HealthProbeResult { State = HealthProbeState.Healthy },
        });
        await edited;

        Assert.IsFalse(vm.ConnectionHealth.HasResult, "A late result for the previously saved endpoint must be discarded.");
        Assert.IsFalse(vm.ConnectionHealth.IsChecking);
        vm.RemoteProfiles.SelectedProfile.Endpoint = "wss://second.example.invalid";

        // A completed result is cleared by a later Save and by a connection generation change.
        bridge.DiagnoseHandler = null;
        await RunCommandAsync(vm.CheckProfileHealthCommand);
        Assert.IsTrue(vm.ConnectionHealth.HasResult);
        await RunCommandAsync(vm.RemoteProfiles.SaveCommand);
        Assert.IsFalse(vm.ConnectionHealth.HasResult);

        await RunCommandAsync(vm.CheckProfileHealthCommand);
        Assert.IsTrue(vm.ConnectionHealth.HasResult);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Local, Generation = 42 },
        });
        Assert.IsFalse(vm.ConnectionHealth.HasResult);
    }

    [TestMethod]
    public void ChatViewModel_ParseRejection_ReadsTypedErrorData()
    {
        var withData = new StreamJsonRpc.RemoteInvocationException("x", WorkerErrorCodes.ConnectionOperationRejected, "ProfileChanged");
        var messageOnly = new StreamJsonRpc.RemoteInvocationException("LocalProcessRequired", WorkerErrorCodes.ConnectionOperationRejected, errorData: null!);

        Assert.AreEqual(ConnectionOperationRejectionReason.ProfileChanged, ChatViewModel.ParseRejection(withData));
        Assert.AreEqual(ConnectionOperationRejectionReason.LocalProcessRequired, ChatViewModel.ParseRejection(messageOnly));
    }

    private static Task RunCommandAsync(AsyncCommand command, object? parameter = null)
        => ((IAsyncCommand)command).ExecuteAsync(parameter, null!, CancellationToken.None);

    private static void MarkSelectedThreadJoinedForFixture(ChatViewModel viewModel)
    {
        if (viewModel.SelectedThread is null)
        {
            throw new InvalidOperationException("A selected conversation is required to prepare a joined-thread fixture.");
        }

        PropertyInfo joinedProperty = typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))
            ?? throw new InvalidOperationException("Could not find IsThreadJoined.");
        joinedProperty.SetValue(viewModel, true);
    }

    private static void SetWorkingDirectory(ChatViewModel viewModel, string path)
    {
        FieldInfo field = typeof(ChatViewModel).GetField(
            "workingDirectory",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find workingDirectory.");
        field.SetValue(viewModel, path);
    }

    private static ChatItemViewModel SingleConversationItem(
        ChatViewModel viewModel,
        string itemId,
        ConversationEventKind kind)
    {
        string role = kind switch
        {
            ConversationEventKind.AgentMessageDelta => "Codex",
            ConversationEventKind.ReasoningSummaryDelta => "Reasoning",
            ConversationEventKind.CommandOutputDelta => "Command",
            ConversationEventKind.DiffUpdated => "Diff",
            _ => "Codex",
        };
        return viewModel.Items.Single(item => item.ItemId == itemId && item.Kind == kind && item.Role == role);
    }

    private sealed class FakeFilePickerService(IReadOnlyList<string> files, string? savePath = null) : IFilePickerService
    {
        public Task<IReadOnlyList<string>> PickFilesAsync(string? initialDirectory, CancellationToken cancellationToken)
            => Task.FromResult(files);

        public Task<string?> PickSaveFileAsync(string suggestedFileName, CancellationToken cancellationToken)
            => Task.FromResult(savePath);
    }

    private sealed class FakeWorkspaceFileSearchService(IReadOnlyList<WorkspaceFileSearchResult> results)
        : IWorkspaceFileSearchService
    {
        public int CallCount { get; private set; }

        public Func<string, string, CancellationToken, Task<IReadOnlyList<WorkspaceFileSearchResult>>>? SearchHandler { get; set; }

        public Task<IReadOnlyList<WorkspaceFileSearchResult>> SearchAsync(
            string workspaceRoot,
            string query,
            CancellationToken cancellationToken)
        {
            CallCount++;
            if (SearchHandler is not null)
            {
                return SearchHandler(workspaceRoot, query, cancellationToken);
            }

            return Task.FromResult(results);
        }
    }

    private static ModelInfo ModelWithReasoning(string id, params string[] efforts)
        => new()
        {
            Id = id,
            DefaultReasoningEffort = efforts.FirstOrDefault(),
            SupportedReasoningEfforts = efforts
                .Select(effort => new ReasoningEffortInfo { Id = effort, Description = $"{effort} description" })
                .ToArray(),
        };

    // Plan mode needs Experimental API; tests that use it must not depend on the machine's settings file.
    private static MemorySettingsStore ExperimentalSettingsStore()
        => new(new ExtensionSettings { ExperimentalApiEnabled = true });

    private sealed class MemorySettingsStore : IExtensionSettingsStore
    {
        public MemorySettingsStore(ExtensionSettings settings)
        {
            Settings = settings;
        }

        public ExtensionSettings Settings { get; private set; }

        public ExtensionSettings Load()
            => System.Text.Json.JsonSerializer.Deserialize<ExtensionSettings>(
                System.Text.Json.JsonSerializer.Serialize(Settings))
                ?? throw new InvalidOperationException("Could not clone test settings.");

        public void Save(ExtensionSettings settings) => Settings = settings;
    }

    private sealed class GoalConfirmationFixture : IDisposable
    {
        private UserInputViewModel? displayedCard;

        public GoalConfirmationFixture(FakeWorkerBridge bridge, ChatViewModel viewModel, string threadId, string turnId)
        {
            Bridge = bridge;
            ViewModel = viewModel;
            ThreadId = threadId;
            TurnId = turnId;
        }

        public FakeWorkerBridge Bridge { get; }

        public ChatViewModel ViewModel { get; }

        public string ThreadId { get; }

        public string TurnId { get; }

        public UserInputViewModel? Card => displayedCard ?? ViewModel.ActiveUserInput;

        public int StartTurnCallCount => Bridge.StartTurnCallCount;

        public StartTurnRequest? LastStartTurnRequest => Bridge.LastStartTurnRequest;

        public async Task PublishFinalQuestionAsync()
        {
            string question = string.Join('\n',
                "依存制約が変わっていないことを再確認しました。更新済みの変更は保持し、ゴールを回答待ち（blocked）にしました。",
                string.Empty,
                "残りの最新版化には対象フレームワークの変更が必要です。ご提示のAGENTS.mdの範囲外変更の確認ルールに従い、**.NET 11 RC2への移行を進めてよいですか？**");
            await Bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.AgentMessageDelta,
                ThreadId = ThreadId,
                TurnId = TurnId,
                ItemId = "goal-confirmation-agent-message",
                IsAgentMessage = true,
                Text = question,
            });
            await Bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = ThreadId,
                TurnId = TurnId,
                ItemId = "goal-confirmation-agent-message",
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                Text = question,
            });

            await Bridge.PublishThreadGoalChangedAsync(new ThreadGoalEvent
            {
                ThreadId = ThreadId,
                TurnId = TurnId,
                Goal = new ThreadGoalInfo
                {
                    ThreadId = ThreadId,
                    Objective = "preserve package target frameworks",
                    Status = ThreadGoalStatus.Blocked,
                },
            });

            WorkerStatus readyWithoutTurn = OwnerStatus("goal-confirmation-owner", 1, 1);
            readyWithoutTurn.ThreadId = ThreadId;
            await Bridge.PublishStateAsync(readyWithoutTurn);
        }

        public async Task CompleteTurnAsync()
        {
            await Bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.TurnCompleted,
                ThreadId = ThreadId,
                TurnId = TurnId,
            });
            displayedCard = ViewModel.ActiveUserInput;
        }

        public void SelectYes()
        {
            UserInputViewModel card = Card ?? throw new InvalidOperationException("The Goal confirmation card is not available.");
            UserInputOptionViewModel yes = card.Questions.Single().Options.Single(option => option.DisplayLabel == "Yes");
            yes.IsSelected = true;
        }

        public Task SubmitAsync()
        {
            UserInputViewModel card = Card ?? throw new InvalidOperationException("The Goal confirmation card is not available.");
            return RunCommandAsync(card.SubmitCommand);
        }

        public Task ChangeOwnerAsync()
        {
            WorkerStatus replacementOwner = OwnerStatus("goal-confirmation-owner-replacement", 2, 2);
            replacementOwner.ThreadId = ThreadId;
            return Bridge.PublishStateAsync(replacementOwner);
        }

        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class FakeWorkerBridge : IWorkerBridge
    {
        private int listModelProvidersCallCount;
        private int setDefaultModelProviderCallCount;
        private int modelListCallCount;
        private int startTurnCallCount;
        private int readGatewayOAuthCallCount;
        private int startThreadCallCount;
        private ListModelsRequest? lastListModelsRequest;
        private ListModelProvidersRequest? lastListModelProvidersRequest;
        private SetDefaultModelProviderRequest? lastSetDefaultModelProviderRequest;
        private StartTurnRequest? lastStartTurnRequest;
        private StartThreadRequest? lastStartThreadRequest;
        private ReadGatewayOAuthRequest? lastReadGatewayOAuthRequest;
        private LoginGatewayOAuthRequest? lastLoginGatewayOAuthRequest;
        private int listThreadsCallCount;
        private int listThreadSectionsCallCount;
        private int searchThreadsCallCount;

        public event Action<WorkerRecoveryFailureKind>? ConnectionLost { add { } remove { } }

        public event Func<WorkerNotification<WorkerStatus>, Task>? StateChanged;

        public event Func<WorkerNotification<AccountStatus>, Task>? AccountChanged;

        public event Func<WorkerNotification<ConversationEvent>, Task>? ConversationEventReceived;

        public event Func<WorkerNotification<ThreadReadStateChangedEvent>, Task>? ThreadReadStateChanged;

        public event Func<WorkerNotification<ThreadSearchPartialEvent>, Task>? ThreadSearchPartial;

        public event Func<WorkerNotification<ThreadHistoryChangedEvent>, Task>? ThreadHistoryChanged;

        public event Func<WorkerNotification<ThreadAttachmentUpdatedEvent>, Task>? ThreadAttachmentUpdated { add { } remove { } }

        public event Func<WorkerNotification<WindowsSandboxSetupCompletedEvent>, Task>? WindowsSandboxSetupChanged;

        public event Func<WorkerNotification<ApprovalRequest>, Task>? ApprovalRequested { add { } remove { } }

        public event Func<WorkerNotification<string>, Task>? ApprovalResolved { add { } remove { } }

        public event Func<WorkerNotification<UserInputRequest>, Task>? UserInputRequested { add { } remove { } }

        public event Func<WorkerNotification<string>, Task>? UserInputResolved { add { } remove { } }

        public event Func<WorkerNotification<PermissionRequest>, Task>? PermissionRequested { add { } remove { } }

        public event Func<WorkerNotification<string>, Task>? PermissionResolved { add { } remove { } }

        public event Func<WorkerNotification<McpElicitationRequest>, Task>? McpElicitationRequested { add { } remove { } }

        public event Func<WorkerNotification<string>, Task>? McpElicitationResolved { add { } remove { } }

        public event Func<WorkerNotification<UnsupportedInteractionNotice>, Task>? UnsupportedInteractionReceived { add { } remove { } }

        public event Func<WorkerNotification<InteractionAuthStatus>, Task>? InteractionAuthStatusChanged;

        public event Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task>? WorkspaceAnnouncementsChanged;

        public Func<GetWorkspaceAnnouncementsRequest, CancellationToken, Task<ManagedWorkspaceAnnouncements>>? GetWorkspaceAnnouncementsHandler { get; set; }

        public Task<ManagedWorkspaceAnnouncements> GetWorkspaceAnnouncementsAsync(
            GetWorkspaceAnnouncementsRequest request, CancellationToken cancellationToken)
            => GetWorkspaceAnnouncementsHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new ManagedWorkspaceAnnouncements());

        public Func<DismissWorkspaceAnnouncementRequest, Task<bool>>? ValidateAnnouncementHandler { get; set; }

        public Task<bool> ValidateWorkspaceAnnouncementDismissalAsync(DismissWorkspaceAnnouncementRequest request, CancellationToken cancellationToken)
            => ValidateAnnouncementHandler?.Invoke(request) ?? Task.FromResult(true);

        public Func<GetGatewayWorkspaceAnnouncementRequest, CancellationToken, Task<GatewayWorkspaceAnnouncementSnapshot>>? GetGatewayAnnouncementHandler { get; set; }

        public Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(
            GetGatewayWorkspaceAnnouncementRequest request,
            CancellationToken cancellationToken)
            => GetGatewayAnnouncementHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot());

        public Func<DismissGatewayWorkspaceAnnouncementRequest, CancellationToken, Task<bool>>? DismissGatewayAnnouncementHandler { get; set; }

        public Task<bool> DismissGatewayWorkspaceAnnouncementAsync(
            DismissGatewayWorkspaceAnnouncementRequest request,
            CancellationToken cancellationToken)
            => DismissGatewayAnnouncementHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(false);

        public Task PublishWorkspaceAnnouncementsAsync(ManagedWorkspaceAnnouncements value, WorkerStatus? owner = null)
            => WorkspaceAnnouncementsChanged?.Invoke(Notification(value, owner ?? currentStatus)) ?? Task.CompletedTask;

        public Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task>[] CaptureWorkspaceAnnouncementCallbacks()
            => WorkspaceAnnouncementsChanged?.GetInvocationList()
                .Cast<Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task>>()
                .ToArray() ?? [];

        public event Func<WorkerNotification<ContextCompactionEvent>, Task>? ContextCompacted { add { } remove { } }

        public event Func<WorkerNotification<ReviewModeEvent>, Task>? ReviewModeChanged { add { } remove { } }

        public event Func<WorkerNotification<ThreadGoalEvent>, Task>? ThreadGoalChanged;

        public event Func<WorkerNotification<RateLimitsResult>, Task>? RateLimitsChanged;

        public event Func<WorkerNotification<SkillsChangedEvent>, Task>? SkillsChanged;

        public event Func<WorkerNotification<ApprovalAuditRecord>, Task>? ApprovalAuditReceived { add { } remove { } }

        private WorkerStatus currentStatus = new();
        private bool hasPublishedConnectedState;

        public ListModelsResult ModelListResult { get; set; } = new();

        public Func<ListModelsRequest, CancellationToken, Task<ListModelsResult>>? ListModelsHandler { get; set; }

        public ListModelsRequest? LastListModelsRequest => Volatile.Read(ref lastListModelsRequest);

        public ListModelProvidersResult ModelProvidersResult { get; set; } = new();

        public Func<ListModelProvidersRequest, CancellationToken, Task<ListModelProvidersResult>>? ListModelProvidersHandler { get; set; }

        public Func<SetDefaultModelProviderRequest, CancellationToken, Task<ListModelProvidersResult>>? SetDefaultModelProviderHandler { get; set; }

        public int ListModelProvidersCallCount => Volatile.Read(ref listModelProvidersCallCount);

        public int SetDefaultModelProviderCallCount => Volatile.Read(ref setDefaultModelProviderCallCount);

        public ListModelProvidersRequest? LastListModelProvidersRequest => Volatile.Read(ref lastListModelProvidersRequest);

        public SetDefaultModelProviderRequest? LastSetDefaultModelProviderRequest => Volatile.Read(ref lastSetDefaultModelProviderRequest);

        public ListPermissionProfilesResult PermissionProfilesResult { get; set; } = new();
        public Func<ListPermissionProfilesRequest, CancellationToken, Task<ListPermissionProfilesResult>>? PermissionProfilesHandler { get; set; }

        public int ModelListCallCount => Volatile.Read(ref modelListCallCount);

        public StartTurnRequest? LastStartTurnRequest => Volatile.Read(ref lastStartTurnRequest);

        public int StartTurnCallCount => Volatile.Read(ref startTurnCallCount);

        public ThreadGoalInfo? CurrentThreadGoal { get; set; }

        public Func<ThreadGoalRequest, CancellationToken, Task<ThreadGoalResult>>? GetThreadGoalHandler { get; set; }

        public Func<StopThreadGoalRequest, CancellationToken, Task<StopThreadGoalResult>>? StopThreadGoalHandler { get; set; }

        public List<StopThreadGoalRequest> StopThreadGoalRequests { get; } = [];

        public SteerTurnRequest? LastSteerTurnRequest { get; private set; }

        public Exception? SteerTurnException { get; set; }

        public int ReviewCallCount { get; private set; }

        public int RateLimitCallCount { get; private set; }

        private AccountStatus accountStatusResult = new() { State = AccountState.SignedIn };
        private bool hasConfiguredAccountStatus;

        public AccountStatus AccountStatusResult
        {
            get => accountStatusResult;
            set
            {
                accountStatusResult = value;
                hasConfiguredAccountStatus = true;
            }
        }

        public Func<CancellationToken, Task<AccountStatus>>? GetAccountStatusHandler { get; set; }

        public Func<ReadGatewayOAuthRequest, CancellationToken, Task<InteractionAuthStatus>>? ReadGatewayOAuthHandler { get; set; }

        public int ReadGatewayOAuthCallCount => Volatile.Read(ref readGatewayOAuthCallCount);

        public ReadGatewayOAuthRequest? LastReadGatewayOAuthRequest => Volatile.Read(ref lastReadGatewayOAuthRequest);

        public LoginGatewayOAuthRequest? LastLoginGatewayOAuthRequest => Volatile.Read(ref lastLoginGatewayOAuthRequest);

        public RateLimitsResult RateLimitsResult { get; set; } = new();

        public ListSkillsResult SkillsResult { get; set; } = new() { IsSupported = true };

        public Func<int, bool, Task<ListSkillsResult>>? SkillsListHandler { get; set; }

        public int SkillsListCallCount { get; private set; }

        public Func<int, Task<RateLimitsResult>>? RateLimitHandler { get; set; }

        public Func<GetWorktreeChangesRequest, CancellationToken, Task<WorktreeChangesResult>>? WorktreeChangesHandler { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<GetWorktreeChangesRequest> WorktreeChangesRequests { get; } = new();

        public Task<WorktreeChangesResult> GetWorktreeChangesAsync(
            GetWorktreeChangesRequest request,
            CancellationToken cancellationToken)
        {
            WorktreeChangesRequests.Enqueue(request);
            return WorktreeChangesHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new WorktreeChangesResult
                {
                    Availability = WorktreeChangesAvailability.Unavailable,
                    UnavailableReason = "Worktree changes are unavailable for this test connection.",
                });
        }

        public Func<string?, CancellationToken, Task<ThreadPage>>? ListThreadsHandler { get; set; }

        public Func<ListThreadsRequest, CancellationToken, Task<ThreadPage>>? ListThreadsRequestHandler { get; set; }

        public bool PreserveThreadPageOwner { get; set; }

        public int ListThreadsCallCount => Volatile.Read(ref listThreadsCallCount);

        public System.Collections.Concurrent.ConcurrentQueue<ListThreadsRequest> ThreadListRequests { get; } = new();

        public ListThreadsRequest? LastListThreadsRequest { get; private set; }

        public Func<ThreadSearchRequest, CancellationToken, Task<ThreadSearchResult>>? SearchThreadsHandler { get; set; }

        public ThreadSectionsResult ThreadSectionsResult { get; set; } = new();

        public Func<GetThreadListScopesRequest, CancellationToken, Task<ThreadSectionsResult>>? ListThreadSectionsHandler { get; set; }

        public bool PreserveThreadManagementResultOwner { get; set; }

        public int ListThreadSectionsCallCount => Volatile.Read(ref listThreadSectionsCallCount);

        public ThreadSearchRequest? LastThreadSearchRequest { get; private set; }

        public int SearchThreadsCallCount => Volatile.Read(ref searchThreadsCallCount);

        public Func<ThreadMutationRequest, CancellationToken, Task<ThreadMutationResult>>? ArchiveThreadHandler { get; set; }

        public Func<ThreadMutationRequest, CancellationToken, Task<ThreadMutationResult>>? UnarchiveThreadHandler { get; set; }

        public Func<ThreadMutationRequest, CancellationToken, Task<ThreadMutationResult>>? DeleteThreadHandler { get; set; }

        public Func<ThreadMutationRequest, CancellationToken, Task<ThreadMutationResult>>? RevertThreadHandler { get; set; }

        public ThreadMutationRequest? LastThreadMutationRequest { get; private set; }

        public int ArchiveThreadCallCount { get; private set; }

        public int UnarchiveThreadCallCount { get; private set; }

        public int DeleteThreadCallCount { get; private set; }

        public int RevertThreadCallCount { get; private set; }

        public int ReadThreadCallCount { get; private set; }

        public Func<ReadThreadRequest, CancellationToken, Task<ThreadReadResult>>? ReadThreadHandler { get; set; }

        public Func<UpdateThreadReadStateRequest, CancellationToken, Task<UpdateThreadReadStateResult>>? UpdateThreadReadStateHandler { get; set; }

        public UpdateThreadReadStateRequest? LastUpdateThreadReadStateRequest { get; private set; }

        public int UpdateThreadReadStateCallCount { get; private set; }

        public Func<ListThreadItemsRequest, CancellationToken, Task<ThreadItemsPage>>? ListThreadItemsHandler { get; set; }

        public Func<ListThreadTurnsRequest, CancellationToken, Task<ThreadTurnsPage>>? ListThreadTurnsHandler { get; set; }

        public Func<ListThreadAttachmentsRequest, CancellationToken, Task<ThreadAttachmentsPage>>? ListThreadAttachmentsHandler { get; set; }

        public Func<ArtifactActionRequest, CancellationToken, Task<ArtifactActionResult>>? ArtifactActionHandler { get; set; }

        public Func<ShellCommandPrepareRequest, CancellationToken, Task<ShellCommandPrepareResult>>? ShellCommandPrepareHandler { get; set; }

        public Func<ShellCommandExecuteRequest, CancellationToken, Task<ShellCommandExecuteResult>>? ShellCommandExecuteHandler { get; set; }

        public Func<SavedAttachmentAddRequest, CancellationToken, Task<SavedAttachmentMutationResult>>? SavedAttachmentAddHandler { get; set; }

        public Func<SavedAttachmentRemoveRequest, CancellationToken, Task<SavedAttachmentMutationResult>>? SavedAttachmentRemoveHandler { get; set; }

        public Func<WindowsSandboxReadinessRequest, CancellationToken, Task<WindowsSandboxReadinessResult>>? WindowsSandboxReadinessHandler { get; set; }

        public Func<WindowsSandboxSetupStartRequest, CancellationToken, Task<WindowsSandboxSetupStartResult>>? WindowsSandboxSetupStartHandler { get; set; }

        public List<ArtifactActionRequest> ArtifactActionRequests { get; } = [];

        public List<ShellCommandPrepareRequest> ShellCommandPrepareRequests { get; } = [];

        public List<ShellCommandExecuteRequest> ShellCommandExecuteRequests { get; } = [];

        public List<SavedAttachmentAddRequest> SavedAttachmentAddRequests { get; } = [];

        public List<SavedAttachmentRemoveRequest> SavedAttachmentRemoveRequests { get; } = [];

        public List<WindowsSandboxReadinessRequest> WindowsSandboxReadinessRequests { get; } = [];

        public List<WindowsSandboxSetupStartRequest> WindowsSandboxSetupStartRequests { get; } = [];

        public Func<ListPresetsRequest, CancellationToken, Task<ListPresetsResult>>? ListPresetsHandler { get; set; }

        public Func<WritePresetRequest, CancellationToken, Task<WritePresetResult>>? WritePresetHandler { get; set; }

        public int ListPresetsCallCount { get; private set; }

        public List<WritePresetRequest> WritePresetRequests { get; } = [];

        public Task<ListPresetsResult> ListPresetsAsync(ListPresetsRequest request, CancellationToken cancellationToken)
        {
            ListPresetsCallCount++;
            return ListPresetsHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ListPresetsResult { IsSupported = true });
        }

        public Task<WritePresetResult> WritePresetAsync(WritePresetRequest request, CancellationToken cancellationToken)
        {
            WritePresetRequests.Add(request);
            return WritePresetHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new WritePresetResult { IsSupported = true, Outcome = WritePresetOutcome.Written });
        }

        public Task PublishConversationEventAsync(ConversationEvent value, WorkerStatus? status = null)
            => ConversationEventReceived?.Invoke(Notification(value, status ?? currentStatus)) ?? Task.CompletedTask;

        public Func<WorkerNotification<ConversationEvent>, Task>? CaptureConversationEventHandler()
            => ConversationEventReceived;

        public Task PublishThreadReadStateChangedAsync(ThreadReadStateChangedEvent value, WorkerStatus? status = null)
            => ThreadReadStateChanged?.Invoke(Notification(value, status ?? currentStatus)) ?? Task.CompletedTask;

        public Task PublishThreadGoalChangedAsync(ThreadGoalEvent value)
            => ThreadGoalChanged?.Invoke(Notification(value, currentStatus)) ?? Task.CompletedTask;

        public Task PublishWindowsSandboxSetupChangedAsync(WindowsSandboxSetupCompletedEvent value, WorkerStatus? status = null)
            => WindowsSandboxSetupChanged?.Invoke(Notification(value, status ?? currentStatus)) ?? Task.CompletedTask;

        public Exception? StartThreadException { get; set; }

        public int StartThreadCallCount => Volatile.Read(ref startThreadCallCount);

        public Exception? ResolveApprovalException { get; set; }

        public Exception? ResolveUserInputException { get; set; }

        public Func<ResolveUserInputRequest, CancellationToken, Task>? ResolveUserInputHandler { get; set; }

        public List<ResolveUserInputRequest> ResolveUserInputRequests { get; } = [];

        public Exception? StartTurnException { get; set; }

        // Stamps published statuses as a connection that negotiated experimentalApi.
        public bool ExperimentalApi { get; set; }

        public async Task PublishStateAsync(WorkerStatus status)
        {
            bool stampExperimentalTarget = ExperimentalApi && status.Target is null;
            if (ExperimentalApi)
            {
                status.Target ??= new ConnectionTargetSnapshot();
                status.Target.ExperimentalApi = true;
            }

            bool prepareLegacyApproval = UseLegacyApprovalFixture
                && !hasPublishedConnectedState
                && currentStatus.Target is null
                && status.State == WorkerConnectionState.Ready
                && (status.Target is null || stampExperimentalTarget)
                && !HasPublishedAccount && !hasConfiguredAccountStatus
                && GetAccountStatusHandler is null && StateChanged is not null;
            ChatViewModel? legacyViewModel = null;
            if (prepareLegacyApproval)
            {
                // Legacy tests unrelated to approval selection use a safe preset and a verified
                // test account. Explicit account and approval fixtures retain their own behavior.
                Delegate[] subscribers = StateChanged!.GetInvocationList();
                legacyViewModel = subscribers is [{ Target: ChatViewModel.BridgeEvents { Owner: var viewModel } }]
                    ? viewModel
                    : throw new InvalidOperationException("Expected exactly one ChatViewModel state subscriber.");
                ExtensionSettings settings = GetPrivateField<ExtensionSettings>(legacyViewModel, "settings")
                    ?? throw new InvalidOperationException("Expected view model settings.");
                if (settings.ApprovalModeId == "custom")
                {
                    settings.ApprovalModeId = "ask";
                }
                accountStatusResult = new AccountStatus { State = AccountState.SignedIn, RecoveryOwnerIdentity = "legacy-test-owner" };
            }

            ThreadSummary? selectedBeforeReady = legacyViewModel?.SelectedThread;
            hasPublishedConnectedState |= status.State is WorkerConnectionState.Ready
                or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;
            currentStatus = status;
            await (StateChanged?.Invoke(Notification(status, status)) ?? Task.CompletedTask);
            if (legacyViewModel is not null)
            {
                await PublishAccountAsync(accountStatusResult, status);
                // The first owner notification clears the old selection. Legacy tests that
                // selected before connecting model the same row being selected after Ready.
                if (selectedBeforeReady is not null && legacyViewModel.SelectedThread is null)
                {
                    if (string.Equals(selectedBeforeReady.Id, status.ThreadId, StringComparison.Ordinal))
                    {
                        selectedBeforeReady.EffectiveReasoningEffort = status.EffectiveReasoningEffort;
                        selectedBeforeReady.EffectiveServiceTier = status.EffectiveServiceTier;
                    }
                    legacyViewModel.SelectedThread = selectedBeforeReady;
                }
                await AwaitApprovalOperationsAsync(legacyViewModel);
            }
        }
        // Legacy tests unrelated to permissions may use the initial targetless Ready
        // shortcut. Approval, account and ownership tests opt out or configure their own account.
        public bool UseLegacyApprovalFixture { get; set; } = true;

        public bool HasPublishedAccount { get; private set; }

        public Task PublishAccountAsync(AccountStatus status, WorkerStatus? owner = null)
        {
            HasPublishedAccount = true;
            return AccountChanged?.Invoke(Notification(status, owner ?? currentStatus)) ?? Task.CompletedTask;
        }

        public Task PublishRateLimitsAsync(RateLimitsResult result)
            => RateLimitsChanged?.Invoke(Notification(result, currentStatus)) ?? Task.CompletedTask;

        public Task PublishSkillsChangedAsync(SkillsChangedEvent? value = null)
            => SkillsChanged?.Invoke(Notification(value ?? new SkillsChangedEvent(), currentStatus)) ?? Task.CompletedTask;

        public Task PublishInteractionAuthStatusAsync(InteractionAuthStatus value)
            => InteractionAuthStatusChanged?.Invoke(Notification(value, currentStatus)) ?? Task.CompletedTask;

        public int ConnectCallCount { get; private set; }

        // Runs when the bridge would read the persisted selection for a connect.
        public Action? OnConnect { get; set; }

        // When set, supplies the connect result (it may throw or wait).
        public Func<Task<WorkerStatus>>? ConnectHandler { get; set; }

        public Func<ManagedStartupRequest, CancellationToken, Task<WorkerStatus>>? StartManagedStartupLoginHandler { get; set; }

        public Task<WorkerStatus> StartManagedStartupLoginAsync(ManagedStartupRequest request, CancellationToken cancellationToken)
            => StartManagedStartupLoginHandler?.Invoke(request, cancellationToken)
                ?? Task.FromException<WorkerStatus>(new NotSupportedException("Managed startup sign-in is not configured in this fake."));

        public Task<WorkerStatus> ConnectAsync(string workingDirectory, bool experimentalApi, CancellationToken cancellationToken)
        {
            ConnectCallCount++;
            OnConnect?.Invoke();
            return ConnectHandler?.Invoke() ?? Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready });
        }

        public int RestartCallCount { get; private set; }

        public LocalRestartRequest? LastRestartRequest { get; private set; }

        public Task<WorkerStatus> RestartAsync(LocalRestartRequest request, CancellationToken cancellationToken)
        {
            RestartCallCount++;
            LastRestartRequest = request;
            return Task.FromResult(new WorkerStatus { State = WorkerConnectionState.Ready });
        }

        public List<RemoteReconnectRequest> ReconnectRequests { get; } = [];

        public Exception? ReconnectException { get; set; }

        public WorkerStatus? ReconnectStatus { get; set; }

        public Task<WorkerStatus> ReconnectAsync(RemoteReconnectRequest request, CancellationToken cancellationToken)
        {
            ReconnectRequests.Add(request);
            return ReconnectException is null
                ? Task.FromResult(ReconnectStatus ?? new WorkerStatus { State = WorkerConnectionState.Ready })
                : Task.FromException<WorkerStatus>(ReconnectException);
        }

        public List<ConnectionDiagnosticsRequest> DiagnoseRequests { get; } = [];

        public Func<ConnectionDiagnosticsRequest, Task<ConnectionDiagnosticsResult>>? DiagnoseHandler { get; set; }

        public DateTimeOffset DiagnoseObservedAt { get; set; } = new(2026, 10, 2, 9, 15, 30, TimeSpan.Zero);

        public Task<ConnectionDiagnosticsResult> DiagnoseConnectionAsync(ConnectionDiagnosticsRequest request, CancellationToken cancellationToken)
        {
            DiagnoseRequests.Add(request);
            return DiagnoseHandler?.Invoke(request) ?? Task.FromResult(new ConnectionDiagnosticsResult
            {
                ProfileName = request.ProfileName,
                ObservedAt = DiagnoseObservedAt,
                Health = new HealthProbeResult { State = HealthProbeState.Healthy, HttpStatus = 200, DurationMilliseconds = 12, Reason = "The route responded successfully." },
                Ready = new HealthProbeResult { State = HealthProbeState.Unhealthy, HttpStatus = 503, DurationMilliseconds = 14, Reason = "The route responded with an error status." },
            });
        }

        public Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken)
            => GetAccountStatusHandler?.Invoke(cancellationToken) ?? Task.FromResult(AccountStatusResult);

        public Task<StartAccountLoginResult> StartAccountLoginAsync(StartAccountLoginRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new StartAccountLoginResult());

        public List<ListWorkspacesRequest> ListWorkspacesRequests { get; } = [];

        public List<SwitchWorkspaceRequest> SwitchWorkspaceRequests { get; } = [];

        public List<GetThreadMemoryRequest> ThreadMemoryRequests { get; } = [];

        public Task<ListWorkspacesResult> ListWorkspacesAsync(ListWorkspacesRequest request, CancellationToken cancellationToken)
        {
            ListWorkspacesRequests.Add(request);
            return Task.FromResult(new ListWorkspacesResult());
        }

        public Task<SwitchWorkspaceResult> SwitchWorkspaceAsync(SwitchWorkspaceRequest request, CancellationToken cancellationToken)
        {
            SwitchWorkspaceRequests.Add(request);
            return Task.FromResult(new SwitchWorkspaceResult());
        }

        public Task<SwitchWorkspaceResult> CancelWorkspaceLoginAsync(CancelWorkspaceLoginRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new SwitchWorkspaceResult());

        public Task<ThreadMemoryResult> GetThreadMemoryAsync(GetThreadMemoryRequest request, CancellationToken cancellationToken)
        {
            ThreadMemoryRequests.Add(request);
            return Task.FromResult(new ThreadMemoryResult());
        }

        public Task<AccountStatus> LogoutAccountAsync(LogoutAccountRequest request, CancellationToken cancellationToken)
        {
            LastLogoutRequest = request;
            return LogoutHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new AccountStatus { State = AccountState.SignedOut });
        }

        public LogoutAccountRequest? LastLogoutRequest { get; private set; }

        public Func<LogoutAccountRequest, CancellationToken, Task<AccountStatus>>? LogoutHandler { get; set; }

        public ThreadListScopesResult ThreadListScopesResult { get; set; } = new();

        public List<IReadOnlyList<string>?> ListedWorkingDirectories { get; } = [];

        public Task<ThreadListScopesResult> GetThreadListScopesAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken)
            => Task.FromResult(ThreadListScopesResult);

        public async Task<ThreadPage> ListThreadsAsync(ListThreadsRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listThreadsCallCount);
            LastListThreadsRequest = request;
            ThreadListRequests.Enqueue(request);
            ListedWorkingDirectories.Add(request.WorkingDirectories);
            ThreadPage page = await (ListThreadsRequestHandler?.Invoke(request, cancellationToken)
                ?? ListThreadsHandler?.Invoke(request.Cursor, cancellationToken)
                ?? Task.FromResult(new ThreadPage()));
            if (!PreserveThreadPageOwner)
            {
                page.StatePartitionFingerprint = request.StatePartitionFingerprint;
                page.OwnerGeneration = request.OwnerGeneration;
                page.ConnectionGeneration = request.ConnectionGeneration;
            }

            return page;
        }

        public Task<ThreadSectionsResult> ListThreadSectionsAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listThreadSectionsCallCount);
            if (ListThreadSectionsHandler is { } handler)
            {
                return handler(request, cancellationToken);
            }

            ThreadSectionsResult source = ThreadSectionsResult;
            var result = new ThreadSectionsResult
            {
                Sections = source.Sections.ToArray(),
                StatePartitionFingerprint = source.StatePartitionFingerprint,
                OwnerGeneration = source.OwnerGeneration,
                ConnectionGeneration = source.ConnectionGeneration,
            };
            if (!PreserveThreadManagementResultOwner)
            {
                StampMissingOwnerScope(result, request);
            }
            return Task.FromResult(result);
        }

        public async Task<ThreadSearchResult> SearchThreadsAsync(ThreadSearchRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref searchThreadsCallCount);
            LastThreadSearchRequest = request;
            ThreadSearchResult source = await (SearchThreadsHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadSearchResult()));
            var result = new ThreadSearchResult
            {
                IsSupported = source.IsSupported,
                Results = source.Results.ToArray(),
                NextCursor = source.NextCursor,
                StatePartitionFingerprint = source.StatePartitionFingerprint,
                OwnerGeneration = source.OwnerGeneration,
                ConnectionGeneration = source.ConnectionGeneration,
            };
            if (!PreserveThreadManagementResultOwner)
            {
                StampMissingOwnerScope(result, request);
            }
            return result;
        }

        public Task<ThreadMutationResult> ArchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
            => RunThreadMutationAsync(request, ArchiveThreadHandler, mutation => ArchiveThreadCallCount++, cancellationToken);

        public Task<ThreadMutationResult> UnarchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
            => RunThreadMutationAsync(request, UnarchiveThreadHandler, mutation => UnarchiveThreadCallCount++, cancellationToken);

        public Task<ThreadMutationResult> DeleteThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
            => RunThreadMutationAsync(request, DeleteThreadHandler, mutation => DeleteThreadCallCount++, cancellationToken);

        public Task<ThreadMutationResult> RevertThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
            => RunThreadMutationAsync(request, RevertThreadHandler, mutation => RevertThreadCallCount++, cancellationToken);

        private async Task<ThreadMutationResult> RunThreadMutationAsync(
            ThreadMutationRequest request,
            Func<ThreadMutationRequest, CancellationToken, Task<ThreadMutationResult>>? handler,
            Action<ThreadMutationRequest> count,
            CancellationToken cancellationToken)
        {
            LastThreadMutationRequest = request;
            count(request);
            ThreadMutationResult source = await (handler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadMutationResult { Succeeded = true }))
                .ConfigureAwait(false);
            var result = new ThreadMutationResult
            {
                Succeeded = source.Succeeded,
                OutcomeUnknown = source.OutcomeUnknown,
                Message = source.Message,
                StatePartitionFingerprint = source.StatePartitionFingerprint,
                OwnerGeneration = source.OwnerGeneration,
                ConnectionGeneration = source.ConnectionGeneration,
            };
            if (!PreserveThreadManagementResultOwner)
            {
                StampMissingOwnerScope(result, request);
            }
            return result;
        }

        private static void StampMissingOwnerScope(WorkerGenerationResult result, OwnerScopedRequest request)
        {
            result.StatePartitionFingerprint ??= request.StatePartitionFingerprint;
            if (result.OwnerGeneration == 0)
            {
                result.OwnerGeneration = request.OwnerGeneration;
            }

            if (result.ConnectionGeneration == 0)
            {
                result.ConnectionGeneration = request.ConnectionGeneration;
            }
        }

        public Task RaiseThreadSearchPartialAsync(WorkerNotification<ThreadSearchPartialEvent> notification)
            => ThreadSearchPartial?.Invoke(notification) ?? Task.CompletedTask;

        public Task RaiseThreadHistoryChangedAsync(WorkerNotification<ThreadHistoryChangedEvent> notification)
            => ThreadHistoryChanged?.Invoke(notification) ?? Task.CompletedTask;

        public async Task<ThreadReadResult> ReadThreadAsync(ReadThreadRequest request, CancellationToken cancellationToken)
        {
            ReadThreadCallCount++;
            ThreadReadResult result = await (ReadThreadHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadReadResult { Thread = new ThreadSummary { Id = request.ThreadId } }));
            result.StatePartitionFingerprint = request.StatePartitionFingerprint;
            result.OwnerGeneration = request.OwnerGeneration;
            result.ConnectionGeneration = request.ConnectionGeneration;
            return result;
        }

        public async Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(UpdateThreadReadStateRequest request, CancellationToken cancellationToken)
        {
            LastUpdateThreadReadStateRequest = request;
            UpdateThreadReadStateCallCount++;
            UpdateThreadReadStateResult result = await (UpdateThreadReadStateHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new UpdateThreadReadStateResult
                {
                    ThreadId = request.ThreadId,
                    Succeeded = true,
                    State = new ThreadReadStateSnapshot
                    {
                        Kind = request.MarkRead ? ThreadReadStateKind.Read : ThreadReadStateKind.UnreadThreadStart,
                        Revision = "next-revision",
                    },
                }));
            result.ThreadId = request.ThreadId;
            result.StatePartitionFingerprint = request.StatePartitionFingerprint;
            result.OwnerGeneration = request.OwnerGeneration;
            result.ConnectionGeneration = request.ConnectionGeneration;
            return result;
        }

        public async Task<ThreadTurnsPage> ListThreadTurnsAsync(ListThreadTurnsRequest request, CancellationToken cancellationToken)
        {
            ThreadTurnsPage result = await (ListThreadTurnsHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadTurnsPage()));
            result.StatePartitionFingerprint = request.StatePartitionFingerprint;
            result.OwnerGeneration = request.OwnerGeneration;
            result.ConnectionGeneration = request.ConnectionGeneration;
            return result;
        }

        public async Task<ThreadItemsPage> ListThreadItemsAsync(ListThreadItemsRequest request, CancellationToken cancellationToken)
        {
            ThreadItemsPage result = await (ListThreadItemsHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadItemsPage()));
            result.StatePartitionFingerprint = request.StatePartitionFingerprint;
            result.OwnerGeneration = request.OwnerGeneration;
            result.ConnectionGeneration = request.ConnectionGeneration;
            return result;
        }

        public async Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(ListThreadAttachmentsRequest request, CancellationToken cancellationToken)
        {
            ThreadAttachmentsPage page = await (ListThreadAttachmentsHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadAttachmentsPage()));
            page.StatePartitionFingerprint = request.StatePartitionFingerprint;
            page.OwnerGeneration = request.OwnerGeneration;
            page.ConnectionGeneration = request.ConnectionGeneration;
            return page;
        }

        public Task<ArtifactActionResult> ResolveArtifactActionAsync(ArtifactActionRequest request, CancellationToken cancellationToken)
        {
            ArtifactActionRequests.Add(request);
            return ArtifactActionHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ArtifactActionResult { IsSupported = false, UnavailableReason = "Artifact actions are not configured in this fake." });
        }

        public Task<ShellCommandPrepareResult> PrepareShellCommandAsync(ShellCommandPrepareRequest request, CancellationToken cancellationToken)
        {
            ShellCommandPrepareRequests.Add(request);
            return ShellCommandPrepareHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ShellCommandPrepareResult { IsSupported = false, RejectionReason = "Shell command preparation is not configured in this fake." });
        }

        public Task<ShellCommandExecuteResult> ExecuteShellCommandAsync(ShellCommandExecuteRequest request, CancellationToken cancellationToken)
        {
            ShellCommandExecuteRequests.Add(request);
            return ShellCommandExecuteHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ShellCommandExecuteResult { IsSupported = false, Outcome = ShellCommandOutcome.NotSent });
        }

        public Task<SavedAttachmentMutationResult> AddSavedAttachmentAsync(SavedAttachmentAddRequest request, CancellationToken cancellationToken)
        {
            SavedAttachmentAddRequests.Add(request);
            return SavedAttachmentAddHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new SavedAttachmentMutationResult { IsSupported = false, Outcome = AttachmentMutationOutcome.NotSent });
        }

        public Task<SavedAttachmentMutationResult> RemoveSavedAttachmentAsync(SavedAttachmentRemoveRequest request, CancellationToken cancellationToken)
        {
            SavedAttachmentRemoveRequests.Add(request);
            return SavedAttachmentRemoveHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new SavedAttachmentMutationResult { IsSupported = false, Outcome = AttachmentMutationOutcome.NotSent });
        }

        public Task<WindowsSandboxReadinessResult> GetWindowsSandboxReadinessAsync(WindowsSandboxReadinessRequest request, CancellationToken cancellationToken)
        {
            WindowsSandboxReadinessRequests.Add(request);
            return WindowsSandboxReadinessHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new WindowsSandboxReadinessResult { IsSupported = false });
        }

        public Task<WindowsSandboxSetupStartResult> StartWindowsSandboxSetupAsync(WindowsSandboxSetupStartRequest request, CancellationToken cancellationToken)
        {
            WindowsSandboxSetupStartRequests.Add(request);
            return WindowsSandboxSetupStartHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new WindowsSandboxSetupStartResult { IsSupported = false, State = WindowsSandboxSetupState.Unsupported });
        }

        public Task<ListModelsResult> ListModelsAsync(ListModelsRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastListModelsRequest, request);
            Interlocked.Increment(ref modelListCallCount);
            return ListModelsHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(ModelListResult);
        }

        public Task<ListModelProvidersResult> ListModelProvidersAsync(ListModelProvidersRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastListModelProvidersRequest, request);
            Interlocked.Increment(ref listModelProvidersCallCount);
            return ListModelProvidersHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(ModelProvidersResult);
        }

        public Task<ListModelProvidersResult> SetDefaultModelProviderAsync(SetDefaultModelProviderRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastSetDefaultModelProviderRequest, request);
            Interlocked.Increment(ref setDefaultModelProviderCallCount);
            return SetDefaultModelProviderHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(ModelProvidersResult);
        }

        public Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(ListPermissionProfilesRequest request, CancellationToken cancellationToken)
            => PermissionProfilesHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(PermissionProfilesResult);

        public Task<ThreadSummary> StartThreadAsync(StartThreadRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastStartThreadRequest, request);
            Interlocked.Increment(ref startThreadCallCount);
            return StartThreadHandler?.Invoke(request, cancellationToken)
                ?? (StartThreadException is null
                    ? Task.FromResult(new ThreadSummary { Id = "thread-1", ModelProviderId = request.ModelProviderId })
                    : Task.FromException<ThreadSummary>(StartThreadException));
        }

        public Func<StartThreadRequest, CancellationToken, Task<ThreadSummary>>? StartThreadHandler { get; set; }

        public StartThreadRequest? LastStartThreadRequest => Volatile.Read(ref lastStartThreadRequest);

        public string? LastResumedThreadId { get; private set; }

        public ResumeThreadRequest? LastResumeRequest { get; private set; }

        public Task<ThreadSummary> ResumeThreadAsync(ResumeThreadRequest request, CancellationToken cancellationToken)
        {
            LastResumedThreadId = request.ThreadId;
            LastResumeRequest = request;
            return ResumeThreadHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadSummary { Id = request.ThreadId });
        }

        public Func<ResumeThreadRequest, CancellationToken, Task<ThreadSummary>>? ResumeThreadHandler { get; set; }

        public Func<CompactThreadRequest, CancellationToken, Task<CompactThreadResult>>? CompactThreadHandler { get; set; }

        public Func<SaveFeedbackRequest, CancellationToken, Task<SaveFeedbackResult>>? SaveFeedbackHandler { get; set; }

        public List<SaveFeedbackRequest> SaveFeedbackRequests { get; } = [];

        public Task<SaveFeedbackResult> SaveFeedbackAsync(SaveFeedbackRequest request, CancellationToken cancellationToken)
        {
            SaveFeedbackRequests.Add(request);
            return SaveFeedbackHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new SaveFeedbackResult { Outcome = SaveFeedbackOutcome.Saved, SavedPath = request.SavePath });
        }

        public Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastStartTurnRequest, request);
            Interlocked.Increment(ref startTurnCallCount);
            if (StartTurnHandler is not null)
            {
                return StartTurnHandler(request, cancellationToken);
            }

            return StartTurnException is null
                ? Task.FromResult("turn-1")
                : Task.FromException<string>(StartTurnException);
        }

        public Func<StartTurnRequest, CancellationToken, Task<string>>? StartTurnHandler { get; set; }

        public Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken)
        {
            LastSteerTurnRequest = request;
            return SteerTurnException is null
                ? Task.FromResult(request.ExpectedTurnId)
                : Task.FromException<string>(SteerTurnException);
        }

        public InterruptTurnRequest? LastInterruptTurnRequest { get; private set; }

        public Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken)
        {
            LastInterruptTurnRequest = request;
            return Task.CompletedTask;
        }

        public Task<CompactThreadResult> CompactThreadAsync(CompactThreadRequest request, CancellationToken cancellationToken)
            => CompactThreadHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new CompactThreadResult());

        public Func<StartReviewRequest, CancellationToken, Task<StartReviewResult>>? StartReviewHandler { get; set; }

        public Task<StartReviewResult> StartReviewAsync(StartReviewRequest request, CancellationToken cancellationToken)
        {
            ReviewCallCount++;
            return StartReviewHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new StartReviewResult { TurnId = "turn-review" });
        }

        public System.Collections.Concurrent.ConcurrentQueue<ForkThreadRequest> ForkThreadRequests { get; } = new();
        public Func<ForkThreadRequest, CancellationToken, Task<ForkThreadResult>>? ForkThreadHandler { get; set; }

        public Task<ForkThreadResult> ForkThreadAsync(ForkThreadRequest request, CancellationToken cancellationToken)
        {
            ForkThreadRequests.Enqueue(request);
            return ForkThreadHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ForkThreadResult { Thread = new ThreadSummary { Id = "thread-fork" } });
        }

        public Task<ThreadGoalResult> GetThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken)
            => GetThreadGoalHandler?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new ThreadGoalResult { Goal = CurrentThreadGoal });

        public Task<ThreadGoalResult> SetThreadGoalAsync(SetThreadGoalRequest request, CancellationToken cancellationToken)
        {
            CurrentThreadGoal = new ThreadGoalInfo
            {
                ThreadId = request.ThreadId,
                Objective = request.Objective ?? string.Empty,
                Status = request.Status ?? ThreadGoalStatus.Active,
            };
            return Task.FromResult(new ThreadGoalResult { Goal = CurrentThreadGoal });
        }

        public Task<ThreadGoalResult> ClearThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken)
        {
            CurrentThreadGoal = null;
            return Task.FromResult(new ThreadGoalResult { Cleared = true });
        }

        public Task<StopThreadGoalResult> StopThreadGoalAsync(StopThreadGoalRequest request, CancellationToken cancellationToken)
        {
            StopThreadGoalRequests.Add(request);
            if (StopThreadGoalHandler is not null)
            {
                return StopThreadGoalHandler(request, cancellationToken);
            }

            CurrentThreadGoal = CurrentThreadGoal is null
                ? null
                : new ThreadGoalInfo
                {
                    ThreadId = CurrentThreadGoal.ThreadId,
                    Objective = CurrentThreadGoal.Objective,
                    Status = ThreadGoalStatus.Paused,
                };
            return Task.FromResult(new StopThreadGoalResult
            {
                StatePartitionFingerprint = request.StatePartitionFingerprint,
                OwnerGeneration = request.OwnerGeneration,
                ConnectionGeneration = request.ConnectionGeneration,
                Goal = CurrentThreadGoal,
                PauseOutcome = GoalStopStepOutcome.Succeeded,
                InterruptOutcome = currentStatus.TurnId is null ? GoalStopStepOutcome.NotRequired : GoalStopStepOutcome.Succeeded,
                TurnId = currentStatus.TurnId,
            });
        }

        private int listMcpServersCallCount;

        public int ListMcpServersCallCount => Volatile.Read(ref listMcpServersCallCount);

        public Func<ListMcpServersRequest, CancellationToken, Task<McpServerListResult>>? ListMcpServersHandler { get; set; }

        public Task<McpServerListResult> ListMcpServersAsync(ListMcpServersRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listMcpServersCallCount);
            return ListMcpServersHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new McpServerListResult());
        }

        public Task<ListSkillsResult> ListSkillsAsync(ListSkillsRequest request, CancellationToken cancellationToken)
        {
            SkillsListCallCount++;
            return SkillsListHandler?.Invoke(SkillsListCallCount, request.ForceReload) ?? Task.FromResult(SkillsResult);
        }

        public Task<UploadFeedbackResult> UploadFeedbackAsync(UploadFeedbackRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new UploadFeedbackResult { ThreadId = request.ThreadId });

        public Task<RateLimitsResult> GetRateLimitsAsync(GetRateLimitsRequest request, CancellationToken cancellationToken)
        {
            RateLimitCallCount++;
            RateLimitRequests.Add(request);
            return RateLimitHandler?.Invoke(RateLimitCallCount) ?? Task.FromResult(RateLimitsResult);
        }

        public List<GetRateLimitsRequest> RateLimitRequests { get; } = [];

        public NetworkDiagnosticsResult NetworkDiagnosticsResult { get; set; } = new();

        public Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(RunNetworkDiagnosticsRequest request, CancellationToken cancellationToken)
            => Task.FromResult(NetworkDiagnosticsResult);

        public ThreadUsageResult ThreadUsageResult { get; set; } = new() { IsSupported = false };

        public List<string> ThreadUsageRequests { get; } = [];

        public Task<ThreadUsageResult> GetThreadUsageAsync(GetThreadUsageRequest request, CancellationToken cancellationToken)
        {
            ThreadUsageRequests.Add(request.ThreadId);
            return Task.FromResult(ThreadUsageResult);
        }

        public List<ResolveApprovalRequest> ResolveApprovalRequests { get; } = [];

        public Func<ResolveApprovalRequest, CancellationToken, Task>? ResolveApprovalHandler { get; set; }

        public Func<ResolvePermissionSelectionRequest, CancellationToken, Task>? ResolvePermissionSelectionHandler { get; set; }

        public Func<ResolveMcpElicitationRequest, CancellationToken, Task>? ResolveMcpElicitationHandler { get; set; }

        public Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken)
        {
            ResolveApprovalRequests.Add(request);
            return ResolveApprovalHandler?.Invoke(request, cancellationToken)
                ?? (ResolveApprovalException is not null ? Task.FromException(ResolveApprovalException) : Task.CompletedTask);
        }

        public Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken)
        {
            ResolveUserInputRequests.Add(request);
            return ResolveUserInputHandler?.Invoke(request, cancellationToken)
                ?? (ResolveUserInputException is not null ? Task.FromException(ResolveUserInputException) : Task.CompletedTask);
        }

        public Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken)
        {
            ResolvePermissionSelectionRequests.Add(request);
            return ResolvePermissionSelectionHandler?.Invoke(request, cancellationToken) ?? Task.CompletedTask;
        }

        public Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken)
        {
            ResolveMcpElicitationRequests.Add(request);
            return ResolveMcpElicitationHandler?.Invoke(request, cancellationToken) ?? Task.CompletedTask;
        }

        public List<ResolvePermissionSelectionRequest> ResolvePermissionSelectionRequests { get; } = [];

        public List<ResolveMcpElicitationRequest> ResolveMcpElicitationRequests { get; } = [];

        public Task<InteractionAuthStatus> ReadGatewayOAuthAsync(ReadGatewayOAuthRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastReadGatewayOAuthRequest, request);
            Interlocked.Increment(ref readGatewayOAuthCallCount);
            return ReadGatewayOAuthHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new InteractionAuthStatus());
        }

        public Task<InteractionAuthStatus> LoginGatewayOAuthAsync(LoginGatewayOAuthRequest request, CancellationToken cancellationToken)
        {
            Volatile.Write(ref lastLoginGatewayOAuthRequest, request);
            return LoginGatewayOAuthHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new InteractionAuthStatus());
        }

        public Func<LoginGatewayOAuthRequest, CancellationToken, Task<InteractionAuthStatus>>? LoginGatewayOAuthHandler { get; set; }

        public Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancelGatewayOAuthRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new InteractionAuthStatus());

        public Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken)
            => OpenAuthorizationUrlHandler?.Invoke(request, cancellationToken) ?? Task.CompletedTask;

        public Func<OpenAuthorizationUrlRequest, CancellationToken, Task>? OpenAuthorizationUrlHandler { get; set; }

        public Func<StartMcpOAuthLoginRequest, CancellationToken, Task<McpOAuthLoginStatus>>? StartMcpOAuthLoginHandler { get; set; }

        public Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(StartMcpOAuthLoginRequest request, CancellationToken cancellationToken)
            => StartMcpOAuthLoginHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(new McpOAuthLoginStatus());

        public Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public int DisposeCallCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            return ValueTask.CompletedTask;
        }
    }
}
