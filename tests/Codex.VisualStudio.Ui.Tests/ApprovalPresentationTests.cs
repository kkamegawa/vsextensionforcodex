using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;
using Codex.VisualStudio.TestSupport;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ApprovalCardsWithSameRequestIdRemainConversationScoped()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false)
        {
            SelectedThread = new ThreadSummary { Id = "thread-a" },
        };
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo resolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        async Task AddApprovalAsync(string? threadId)
        {
            await (Task)requested.Invoke(vm, [Notification(new ApprovalRequest
            {
                RequestId = "reused-request-id",
                ThreadId = threadId ?? string.Empty,
                Risk = ApprovalRiskCategory.Destructive,
                DisplayText = "Command with a reused request id",
                AvailableDecisions = AcceptDeclineCancel,
            })])!;
        }

        await AddApprovalAsync("thread-a");
        vm.SelectedThread = new ThreadSummary { Id = "thread-b" };
        MarkSelectedThreadJoinedForFixture(vm);
        await AddApprovalAsync(null);
        Assert.AreEqual(0, vm.PendingInteractions.Count,
            "A threadless duplicate request stays attached to its original conversation.");
        vm.SelectedThread = new ThreadSummary { Id = "thread-a" };
        MarkSelectedThreadJoinedForFixture(vm);
        ApprovalViewModel first = vm.PendingInteractions.Single().Approval!;

        vm.SelectedThread = new ThreadSummary { Id = "thread-b" };
        MarkSelectedThreadJoinedForFixture(vm);
        await AddApprovalAsync("thread-b");
        ApprovalViewModel second = vm.PendingInteractions.Single().Approval!;
        Assert.AreNotSame(first, second);

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.WaitingForApproval,
            ThreadId = "thread-b",
        });
        await (Task)resolved.Invoke(vm, [Notification("reused-request-id", vm.Status)])!;
        Assert.IsFalse(second.IsResolved, "An unscoped acknowledgement cannot choose between two conversations.");
        Assert.IsFalse(first.IsResolved);

        var secondResolution = Notification("reused-request-id", vm.Status);
        secondResolution.ThreadId = "thread-b";
        await (Task)resolved.Invoke(vm, [secondResolution])!;
        Assert.IsTrue(second.IsResolved);
        Assert.AreEqual(0, vm.PendingInteractions.Count);

        vm.SelectedThread = new ThreadSummary { Id = "thread-a" };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(first, vm.PendingInteractions.Single().Approval,
            "Resolving the same id in another conversation leaves the source card pending.");
        Assert.IsFalse(first.IsResolved);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.WaitingForApproval,
            ThreadId = "thread-a",
        });
        var firstResolution = Notification("reused-request-id", vm.Status);
        firstResolution.ThreadId = "thread-a";
        await (Task)resolved.Invoke(vm, [firstResolution])!;
        Assert.IsTrue(first.IsResolved);
        Assert.AreEqual(0, vm.PendingInteractions.Count);
    }

    [TestMethod]
    public async Task ApprovalGroups_ExpandOldestAndSelectOnlyOneIndependentCard()
    {
        using var vm = new ChatViewModel();
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo resolved = typeof(ChatViewModel).GetMethod(
            "OnApprovalResolvedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        vm.SelectedThread = new ThreadSummary { Id = "thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        static ApprovalRequest Request(string id, string thread, string turn, string item) => new()
        {
            RequestId = id,
            Method = "item/commandExecution/requestApproval",
            ThreadId = thread,
            TurnId = turn,
            ItemId = item,
            IsAdditionalApproval = true,
            DisplayText = "dotnet build",
            Reason = "Additional permission requested",
        };

        foreach (ApprovalRequest request in new[]
        {
            Request("a1", "thread", "turn", "item"),
            Request("b1", "thread", "turn", "other"),
            Request("a2", "thread", "turn", "item"),
            Request("a3", "thread", "turn", "item"),
            Request("c1", "thread", "other-turn", "item"),
            Request("d1", "other-thread", "turn", "item"),
        })
        {
            await (Task)requested.Invoke(vm, [Notification(request)])!;
        }

        Assert.IsTrue(vm.PendingInteractions.Select(card => card.RequestId)
            .SequenceEqual(["a1", "a2", "a3", "b1", "c1"]));
        InteractionCardViewModel first = vm.PendingInteractions[0];
        InteractionCardViewModel second = vm.PendingInteractions[1];
        InteractionCardViewModel third = vm.PendingInteractions[2];
        Assert.IsTrue(first.ShowGroupSelector);
        Assert.AreEqual("Approval 1 of 3", first.GroupSelectionLabel);
        Assert.AreEqual("Approval 2 of 3", second.GroupSelectionLabel);
        Assert.IsTrue(first.IsGroupExpanded);
        Assert.IsFalse(second.IsGroupExpanded);
        Assert.IsFalse(third.IsGroupExpanded);
        Assert.IsTrue(vm.PendingInteractions.Skip(3).All(card => card.IsGroupExpanded && !card.ShowGroupSelector));
        Assert.IsTrue(second.Approval!.IsAdditionalApproval);
        Assert.AreEqual("dotnet build", second.Approval.DisplayText);

        await RunCommandAsync(second.SelectGroupCommand);
        Assert.IsFalse(first.IsGroupExpanded);
        Assert.IsTrue(second.IsGroupExpanded);
        Assert.IsFalse(third.IsGroupExpanded);
        Assert.IsTrue(second.Approval.CanResolve);

        await (Task)resolved.Invoke(vm, [Notification("a2")])!;
        Assert.IsTrue(second.Approval.IsResolved);
        Assert.IsTrue(first.IsGroupExpanded);
        Assert.IsFalse(third.IsGroupExpanded);
        Assert.AreEqual("Approval 2 of 2", third.GroupSelectionLabel);
        await (Task)resolved.Invoke(vm, [Notification("a2")])!;
        Assert.AreEqual(4, vm.PendingInteractions.Count);
        vm.SelectedThread = new ThreadSummary { Id = "other-thread" };
        Assert.AreEqual(0, vm.PendingInteractions.Count);
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual("d1", vm.PendingInteractions.Single().RequestId);
    }

    [TestMethod]
    public async Task Dispose_ResolvesPendingApprovalCards()
    {
        var vm = new ChatViewModel();
        MethodInfo requested = typeof(ChatViewModel).GetMethod(
            "OnApprovalRequestedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        vm.SelectedThread = new ThreadSummary { Id = "thread" };
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)requested.Invoke(vm, [Notification(new ApprovalRequest
        {
            RequestId = "pending",
            Method = "item/commandExecution/requestApproval",
            ThreadId = "thread",
            TurnId = "turn",
            ItemId = "item",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
        })])!;

        ApprovalViewModel approval = vm.PendingInteractions.Single().Approval!;
        vm.Dispose();
        Assert.IsTrue(approval.IsResolved);
        vm.Dispose();
    }

    [TestMethod]
    public void ApprovalGroup_NotifiesLabelOnceAfterUpdatingIndexAndCount()
    {
        var card = new InteractionCardViewModel("Approval", "a");
        var labels = new List<string>();
        card.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(card.GroupSelectionLabel))
            {
                labels.Add(card.GroupSelectionLabel);
            }
        };

        card.SetGroupPresentation(2, 3, false);
        card.SetGroupPresentation(2, 3, false);

        Assert.AreEqual("Approval 2 of 3", labels.Single());
    }

    [TestMethod]
    public async Task ApprovalDeadlineWarning_ResolutionSuppressesInFlightWarningAsync()
    {
        var clock = new ApprovalTestTimeProvider(DateTimeOffset.UtcNow);
        using var card = new ApprovalViewModel(
            new ApprovalRequest { RequestId = "a", ExpiresAtUtc = clock.GetUtcNow().AddMinutes(5) },
            (_, _, _) => Task.CompletedTask, new SafeMarkdownService(), clock);
        using var release = new ManualResetEventSlim();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? observed = null;
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        card.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(card.IsDeadlineWarning) && publishing.TrySetResult())
            {
                Assert.IsTrue(release.Wait(timeout));
                observed = card.IsDeadlineWarning;
            }
        };
        Task tick = Task.Run(() => clock.Advance(TimeSpan.FromMinutes(4)));
        try
        {
            await publishing.Task.WaitAsync(timeout);
            card.MarkResolved();
        }
        finally
        {
            release.Set();
            await tick.WaitAsync(timeout);
        }
        Assert.IsTrue(card.IsResolved);
        Assert.IsFalse(observed);
    }

    [TestMethod]
    public void ApprovalDeadlineWarning_UsesReceiptDeadlineAndStopsOnResolution()
    {
        DateTimeOffset now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var clock = new ApprovalTestTimeProvider(now);
        using var first = new ApprovalViewModel(
            new ApprovalRequest { RequestId = "a", ExpiresAtUtc = now.AddMinutes(5) },
            (_, _, _) => Task.CompletedTask, new SafeMarkdownService(), clock);
        using var resolved = new ApprovalViewModel(
            new ApprovalRequest { RequestId = "b", ExpiresAtUtc = now.AddMinutes(5) },
            (_, _, _) => Task.CompletedTask, new SafeMarkdownService(), clock);
        clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(59));
        Assert.IsFalse(first.IsDeadlineWarning);
        resolved.MarkResolved();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue(first.IsDeadlineWarning);
        bool? refreshed = null;
        first.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(first.IsDeadlineWarning))
            {
                refreshed = first.IsDeadlineWarning;
            }
        };
        first.MarkResolved();
        Assert.IsFalse(refreshed);
        Assert.IsFalse(resolved.IsDeadlineWarning);
        Assert.IsTrue(resolved.IsResolved);
    }
}
