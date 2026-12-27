using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ChatViewModel_FallbackCompletionDoesNotExposeBufferedQuestion()
    {
        const string threadId = "fallback-question";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = threadId,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = "turn",
            ItemId = "hidden",
            IsAgentMessage = true,
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = "turn",
            ItemId = "hidden",
            IsAgentMessage = true,
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback }],
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "turn",
        });

        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_OtherThreadCompletionCannotConsumePlanTurnWithSameId()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "unrelated-thread",
            TurnId = "turn-1",
        });
        Assert.IsNull(vm.ActiveUserInput);

        await CompletePlanTurnAsync(vm, "- Implement the reviewed change");
        Assert.AreEqual("thread-1", vm.ActiveUserInput?.ThreadId);
    }

    [TestMethod]
    public async Task ChatViewModel_ProseQuestionIsStoredWhenItsThreadIsNotSelected()
    {
        const string threadId = "hidden-prose-question-thread";
        const string turnId = "hidden-prose-question-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = turnId,
        });
        vm.SelectedThread = new ThreadSummary { Id = "other-prose-question-thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "hidden-prose-question-item",
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "hidden-prose-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "The source question stays hidden while a different conversation is selected.");
        vm.SelectedThread = null;

        Assert.AreEqual(threadId, vm.ActiveUserInput?.ThreadId);
        Assert.IsTrue(vm.ActiveUserInput?.IsSynthetic);
    }

    [TestMethod]
    public async Task ChatViewModel_IdlessTurnCompletionDoesNotClearOtherConversationQuestionCaptures()
    {
        const string firstThread = "idless-completion-first-thread";
        const string secondThread = "idless-completion-second-thread";
        const string firstTurn = "idless-completion-first-turn";
        const string secondTurn = "idless-completion-second-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = firstThread,
            TurnId = firstTurn,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = firstThread,
            TurnId = firstTurn,
            ItemId = "first-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = secondThread,
            TurnId = secondTurn,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = secondThread,
            TurnId = secondTurn,
            ItemId = "second-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });

        vm.SelectedThread = new ThreadSummary { Id = firstThread };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = firstThread,
            TurnId = firstTurn,
        });
        Assert.AreEqual(firstThread, vm.ActiveUserInput?.ThreadId,
            "An id-less completion must not erase a question capture owned by another conversation.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = firstThread,
            TurnId = firstTurn,
            ItemId = "first-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        FieldInfo captureField = typeof(ChatViewModel).GetField("choicePromptTurnCaptures", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new AssertFailedException("The conversation-scoped question capture store should be present.");
        System.Collections.IDictionary captures = (System.Collections.IDictionary)(captureField.GetValue(vm)
            ?? throw new AssertFailedException("The conversation-scoped question capture store should be initialized."));
        Assert.AreEqual(1, captures.Count,
            "A late event from the retired first turn must not recreate a capture beside the second conversation's remaining question.");
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            TurnId = secondTurn,
        });
        vm.SelectedThread = new ThreadSummary { Id = secondThread };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(secondThread, vm.ActiveUserInput?.ThreadId,
            "A delayed event from the retired first turn must not reactivate it and make the second completion ambiguous.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadOnlyHideAllowsQuestionFromLaterTurnInSameConversation()
    {
        const string threadId = "thread-only-hide-conversation";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = "old-turn-one",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = "old-turn-two",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            ItemId = "hidden-without-turn-id",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
            Text = prompt,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = "new-question-turn",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = "new-question-turn",
            ItemId = "new-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "new-question-turn",
        });

        Assert.AreEqual("new-question-turn", vm.ActiveUserInput?.SourceAgentMessageTurnId,
            "A thread-scoped Hide must not leave a persistent tombstone that blocks later turns.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessChoicePromptEventsUseMatchingStatusIdentity()
    {
        const string threadId = "threadless-question-thread";
        const string turnId = "threadless-question-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = turnId,
        });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            TurnId = turnId,
        });

        Assert.AreEqual(threadId, vm.ActiveUserInput?.ThreadId,
            "Threadless prose events can use the matching active status identity to preserve question detection.");
        Assert.AreEqual(turnId, vm.ActiveUserInput?.SourceAgentMessageTurnId);
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessQuestionEventsSkipRetiredTurnAndUseCurrentStatus()
    {
        const string threadId = "threadless-after-retired-thread";
        const string oldTurnId = "threadless-after-retired-old-turn";
        const string currentTurnId = "threadless-after-retired-current-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = oldTurnId,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = oldTurnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = oldTurnId,
            ItemId = "old-non-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "The previous turn completed without a question.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = oldTurnId,
        });

        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Busy,
            ThreadId = threadId,
            TurnId = currentTurnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent { Kind = ConversationEventKind.TurnCompleted });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            TurnId = currentTurnId,
        });

        Assert.AreEqual(currentTurnId, vm.ActiveUserInput?.SourceAgentMessageTurnId,
            "A retired known turn must not mask the current turn reported by status when event ids are absent.");
    }

    [TestMethod]
    public async Task ChatViewModel_ThreadlessHideFindsCaptureByItemWhenMultipleTurnsAreActive()
    {
        const string hiddenThreadId = "threadless-hide-hidden-thread";
        const string visibleThreadId = "threadless-hide-visible-thread";
        const string hiddenTurnId = "threadless-hide-hidden-turn";
        const string visibleTurnId = "threadless-hide-visible-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = hiddenThreadId,
            TurnId = hiddenTurnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = hiddenThreadId,
            TurnId = hiddenTurnId,
            ItemId = "threadless-hide-item",
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = hiddenThreadId,
            TurnId = hiddenTurnId,
            ItemId = "threadless-hide-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = visibleThreadId,
            TurnId = visibleTurnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = visibleThreadId,
            TurnId = visibleTurnId,
            ItemId = "visible-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "threadless-hide-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "unmatched-delayed-hidden-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = hiddenThreadId,
            TurnId = hiddenTurnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = visibleThreadId,
            TurnId = visibleTurnId,
        });

        vm.SelectedThread = new ThreadSummary { Id = hiddenThreadId };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.IsNull(vm.ActiveUserInput, "A threadless Hide must prevent a question card for its uniquely identified item.");
        vm.SelectedThread = new ThreadSummary { Id = visibleThreadId };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreEqual(visibleThreadId, vm.ActiveUserInput?.ThreadId,
            "The same threadless Hide must leave an unrelated turn's question intact.");
    }

    [TestMethod]
    public async Task ChatViewModel_HideOfEarlierStreamingItemPreservesLaterLoosePrompt()
    {
        const string threadId = "hide-earlier-streaming-thread";
        const string turnId = "hide-earlier-streaming-turn";
        const string loosePrompt = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-streaming-item",
            IsAgentMessage = true,
            Text = "A separate answer is still streaming.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-loose-prompt-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = loosePrompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-streaming-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("later-loose-prompt-item", vm.ActiveUserInput?.SourceAgentMessageItemId,
            "Hiding an earlier streaming item must preserve loose parsing for the later completed question.");
    }

    [TestMethod]
    public async Task ChatViewModel_OutOfOrderCompletionKeepsLatestStartedQuestion()
    {
        const string threadId = "out-of-order-question-thread";
        const string turnId = "out-of-order-question-turn";
        const string loosePrompt = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-item",
            IsAgentMessage = true,
            Text = "The earlier response is still streaming.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-question-item",
            IsAgentMessage = true,
            Text = loosePrompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = loosePrompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "The earlier response finished after the later question.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("later-question-item", vm.ActiveUserInput?.SourceAgentMessageItemId,
            "Completion arrival order must not make an older item replace the later started question.");
    }

    [TestMethod]
    public async Task ChatViewModel_ManyHiddenItemsDoNotSuppressLaterVisibleQuestion()
    {
        const string threadId = "many-hidden-items-thread";
        const string turnId = "many-hidden-items-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        for (int index = 0; index < 65; index++)
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = threadId,
                TurnId = turnId,
                ItemId = $"hidden-item-{index}",
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
                Text = $"Hidden response {index}.",
            });
        }

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "visible-question-after-many-hides",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("visible-question-after-many-hides", vm.ActiveUserInput?.SourceAgentMessageItemId,
            "Bounded hidden-item history must not discard a later visible question in the same turn.");
    }

    [TestMethod]
    public async Task ChatViewModel_ManyLaterHiddenItemsDoNotSuppressVisibleLooseQuestion()
    {
        const string threadId = "many-later-hidden-items-thread";
        const string turnId = "many-later-hidden-items-turn";
        const string itemId = "visible-loose-question-before-hides";
        const string prompt = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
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
        for (int index = 0; index < 65; index++)
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = threadId,
                TurnId = turnId,
                ItemId = $"later-hidden-item-{index}",
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
            });
        }

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual(itemId, vm.ActiveUserInput?.SourceAgentMessageItemId,
            "Hidden items without captured body text must not displace the latest visible loose question.");
    }

    [TestMethod]
    public async Task ChatViewModel_ManyCompletedItemsDoNotSuppressLatestVisibleQuestion()
    {
        const string threadId = "many-completed-items-thread";
        const string turnId = "many-completed-items-turn";
        const string prompt = "Continue with this change?\n1. Yes\n2. No";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        for (int index = 0; index < 257; index++)
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = threadId,
                TurnId = turnId,
                ItemId = $"completed-status-{index}",
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                Text = $"Completed status message {index}.",
            });
        }

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "latest-visible-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("latest-visible-question", vm.ActiveUserInput?.SourceAgentMessageItemId,
            "The latest visible question remains eligible when older completion IDs are evicted.");
    }

    [TestMethod]
    public async Task ChatViewModel_HiddenThreadTurnCompletionMarksRawTurnConsumed()
    {
        const string threadId = "hidden-completed-thread";
        const string turnId = "hidden-completed-turn";
        const string itemId = "hidden-completed-item";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = "different-selected-thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "A hidden conversation's question stays out of the selected conversation.");
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        UserInputViewModel questionCard = vm.ActiveUserInput
            ?? throw new AssertFailedException("The completed question should be retained with its owning conversation.");
        Assert.AreEqual(itemId, questionCard.SourceAgentMessageItemId);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        Assert.AreSame(questionCard, vm.ActiveUserInput,
            "A replay from a retired turn cannot replace the visible question card.");
        Assert.AreEqual(1, vm.PendingInteractions.Count,
            "A replay from a retired turn cannot enqueue a duplicate question card.");
    }

    [TestMethod]
    public async Task ChatViewModel_QuestionCaptureDoesNotCrossTurnsOrAcceptLateDelta()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            ThreadId = "question-owner-thread",
        });

        const string threadId = "question-owner-thread";
        const string turnId = "question-owner-turn";
        const string itemId = "question-owner-item";
        const string approvedPrompt = "Continue with this change?\n1. Yes\n2. No";
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = approvedPrompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "other-question-thread",
            TurnId = "other-question-turn",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId,
            IsAgentMessage = true,
            Text = "Which database?\n1. Secret\n2. Public",
        });
        Assert.IsNull(vm.ActiveUserInput, "A different conversation completion cannot consume this question capture.");

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "A late delta cannot change an already approved item body.");
    }

    [TestMethod]
    public async Task ChatViewModel_RestrictedCompletionWithoutIdsDiscardsQuestionCapture()
    {
        const string threadId = "restricted-question-thread";
        const string turnId = "restricted-question-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "restricted-provisional-item",
            IsAgentMessage = true,
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "restricted-provisional-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "restricted-provisional-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Hide,
                DisplayText = "This answer is hidden.",
            },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "A restrictive completion without IDs must discard matching body captures across the owner.");
    }

    [TestMethod]
    public async Task ChatViewModel_QuestionAtEndOfLongMessageRemainsDetectable()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        string prompt = string.Concat(new string('x', 20 * 1024), "\n\nContinue with this change?\n1. Yes\n2. No");

        await RaiseConversationEventAsync(vm, new ConversationEvent { Kind = ConversationEventKind.TurnStarted });
        await RaiseAgentMessageAsync(vm, "agent-long-question", prompt);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "test-thread",
            TurnId = "test-turn",
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_DiscardedLastQuestionUsesStrictParserForEarlierMessages()
    {
        const string threadId = "discarded-last-thread";
        const string turnId = "discarded-last-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-loose-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "last-status-message",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Hide,
                DisplayText = "This answer is hidden.",
            },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "A discarded final message must not make an earlier loose numbered list eligible for a card.");
    }

    [TestMethod]
    public async Task ChatViewModel_RepeatedHideBeforeCaptureDoesNotOverrideLaterQuestion()
    {
        const string threadId = "repeated-hide-thread";
        const string turnId = "repeated-hide-turn";
        const string looseQuestion = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "hidden-before-capture",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-visible-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = looseQuestion,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "hidden-before-capture",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Why did the build fail?", vm.ActiveUserInput?.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_LateHideForEarlierItemDoesNotReplaceDeltaFreeLastMessage()
    {
        const string threadId = "late-hide-thread";
        const string turnId = "late-hide-turn";
        const string looseQuestion = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-message-with-delta",
            IsAgentMessage = true,
            Text = "A progress update.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-message-with-delta",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "A progress update.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "last-message-without-delta",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = looseQuestion,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-message-with-delta",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Why did the build fail?", vm.ActiveUserInput?.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_HideForInterleavedPendingItemPreventsEarlierLoosePrompt()
    {
        const string threadId = "interleaved-hide-thread";
        const string turnId = "interleaved-hide-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "interleaved-first-item",
            IsAgentMessage = true,
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "interleaved-pending-item",
            IsAgentMessage = true,
            Text = "A later item that is still streaming.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "interleaved-first-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "interleaved-pending-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "A final hidden item must not promote an earlier message through the loose parser.");
    }

    [TestMethod]
    public async Task ChatViewModel_HideCompletingBeforeEarlierVisibleQuestionAllowsLateShow()
    {
        const string threadId = "out-of-order-hide-thread";
        const string turnId = "out-of-order-hide-turn";
        const string prompt = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-question",
            IsAgentMessage = true,
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-hidden-message",
            IsAgentMessage = true,
            Text = "A later message that will be hidden.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "later-hidden-message",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "earlier-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = prompt,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("earlier-question", vm.ActiveUserInput?.SourceAgentMessageItemId,
            "A late Show completion must win when it arrives after the latest hidden item completed.");
    }

    [TestMethod]
    public async Task ChatViewModel_LateHideForEvictedEarlierItemPreservesLastQuestion()
    {
        const string threadId = "evicted-hide-thread";
        const string turnId = "evicted-hide-turn";
        const string looseQuestion = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "evicted-earlier-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "A completed progress message.",
        });
        for (int i = 0; i < 16; i++)
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemCompleted,
                ThreadId = threadId,
                TurnId = turnId,
                ItemId = $"evicting-message-{i}",
                IsAgentMessage = true,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
                Text = $"Progress update {i}.",
            });
        }
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "last-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = looseQuestion,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "evicted-earlier-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Why did the build fail?", vm.ActiveUserInput?.Questions[0].Question);
    }

    [TestMethod]
    public async Task ChatViewModel_UnscopedHideDoesNotSuppressAmbiguousQuestionCapture()
    {
        const string threadId = "unscoped-hide-thread";
        const string turnId = "unscoped-hide-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "visible-before-unscoped-hide",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            ItemId = "hidden-with-partial-conversation-ids",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ItemId = "hidden-without-conversation-ids",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Why did the build fail?", vm.ActiveUserInput?.Questions[0].Question,
            "A Hide event with no matching item or conversation IDs cannot suppress an unrelated completed question.");
    }

    [TestMethod]
    public async Task ChatViewModel_EvictedTurnCaptureCannotBeRecreatedByReplay()
    {
        const string firstThreadId = "evicted-turn-thread-0";
        const string firstTurnId = "evicted-turn-0";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = firstThreadId });
        vm.SelectedThread = new ThreadSummary { Id = firstThreadId };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = firstThreadId,
            TurnId = firstTurnId,
            ItemId = "evicted-turn-question",
            IsAgentMessage = true,
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        for (int i = 1; i <= 32; i++)
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.AgentMessageDelta,
                ThreadId = $"evicted-turn-thread-{i}",
                TurnId = $"evicted-turn-{i}",
                ItemId = $"evicted-turn-item-{i}",
                IsAgentMessage = true,
                Text = "An unrelated in-progress message.",
            });
        }
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = firstThreadId,
            TurnId = firstTurnId,
            ItemId = "evicted-turn-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = firstThreadId,
            TurnId = firstTurnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "An evicted turn must stay retired when replayed events arrive.");
    }

    [TestMethod]
    public async Task ChatViewModel_PartialTurnCompletionDoesNotBlockNextTurn()
    {
        const string threadId = "partial-complete-thread";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = "partial-turn-1",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = "partial-turn-1",
            ItemId = "partial-turn-question",
            IsAgentMessage = true,
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
        });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = "partial-turn-2",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = "partial-turn-2",
            ItemId = "next-turn-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "partial-turn-2",
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "A partial completion scope must retire with the next TurnStarted event.");
        Assert.AreEqual("partial-turn-2", vm.ActiveUserInput?.SourceAgentMessageTurnId,
            "The visible question must come from the turn started after the partial completion.");

        UserInputViewModel? current = vm.ActiveUserInput;
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = "partial-turn-1",
            ItemId = "partial-turn-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Apply the old change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = "partial-turn-1",
        });

        Assert.AreSame(current, vm.ActiveUserInput);
        Assert.AreEqual(1, vm.PendingInteractions.Count,
            "Delayed events for the previous turn must not queue an obsolete question.");
    }

    [TestMethod]
    public async Task ChatViewModel_ItemlessScopedHideBlocksCompletionReplay()
    {
        const string threadId = "itemless-hide-thread";
        const string turnId = "itemless-hide-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "itemless-hide-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "itemless-hide-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "A scoped Hide with no item ID must retire the whole turn against replay.");
    }

    [TestMethod]
    public async Task ChatViewModel_IdentitylessHideRemainsBlockedAfterAnotherThreadStarts()
    {
        const string threadId = "identityless-hide-thread";
        const string turnId = "identityless-hide-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "identityless-hide-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = "unrelated-thread",
            TurnId = "unrelated-turn",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "identityless-hide-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "An unrelated TurnStarted must not reopen unscoped question capture.");
    }

    [TestMethod]
    public async Task ChatViewModel_PartialHideDoesNotSuppressOtherThreadQuestion()
    {
        const string visibleThreadId = "visible-partial-hide-thread";
        const string visibleTurnId = "visible-partial-hide-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = visibleThreadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = visibleThreadId,
            TurnId = visibleTurnId,
            ItemId = "visible-question-in-other-thread",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "unrelated-hidden-thread",
            ItemId = "hidden-item-with-partial-scope",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = visibleThreadId,
            TurnId = visibleTurnId,
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "A partial Hide scope must not mark another thread's capture as uncertain.");
    }

    [TestMethod]
    public async Task ChatViewModel_PartialHideWithoutItemDoesNotSuppressNewTurnQuestion()
    {
        const string threadId = "persistent-partial-hide-thread";
        const string turnId = "newer-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "delayed-question-after-partial-hide",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "A Hide with no item identity cannot suppress a question from a later explicitly started turn.");
    }

    [TestMethod]
    public async Task ChatViewModel_PartialHideWithoutMatchingItemDoesNotSuppressQuestionInItsThread()
    {
        const string threadId = "partial-hide-current-thread";
        const string turnId = "partial-hide-current-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "visible-question-before-partial-hide",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            ItemId = "unknown-hidden-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "A partial Hide for an unknown item cannot suppress an unrelated visible question.");
    }

    [TestMethod]
    public async Task ChatViewModel_HideAfterPartialTurnCompletionWithoutItemDoesNotSuppressNewTurnQuestion()
    {
        const string threadId = "hide-after-partial-complete-thread";
        const string turnId = "new-turn-after-hide";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide },
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnStarted,
            ThreadId = threadId,
            TurnId = turnId,
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "replayed-question-after-partial-completion",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Continue with this change?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.AreEqual("Continue with this change?", vm.ActiveUserInput?.Questions[0].Question,
            "An identityless Hide after a partial completion cannot suppress the next explicit turn's question.");
    }

    [TestMethod]
    public async Task ChatViewModel_SyntheticQuestionStaleCommandCannotResolveHiddenConversation()
    {
        const string threadId = "synthetic-stale-command-thread";
        const string turnId = "synthetic-stale-command-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });
        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "synthetic-stale-question-item",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Do you want me to continue?\n1. Yes\n2. No",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        UserInputViewModel question = vm.ActiveUserInput
            ?? throw new AssertFailedException("The prose question should be retained for its source conversation.");
        question.Questions[0].Options[0].IsSelected = true;
        vm.SelectedThread = new ThreadSummary { Id = "synthetic-stale-other-thread" };
        MarkSelectedThreadJoinedForFixture(vm);
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(question.SubmitCommand);

        Assert.IsNull(vm.ActiveUserInput, "The hidden question must not be projected into another conversation.");
        Assert.AreEqual(0, bridge.StartTurnCallCount,
            "A stale synthetic-question command must not send its answer into a different conversation.");
        Assert.IsFalse(question.IsResolved);

        vm.SelectedThread = new ThreadSummary { Id = threadId };
        MarkSelectedThreadJoinedForFixture(vm);
        Assert.AreSame(question, vm.ActiveUserInput,
            "Returning to the source conversation restores the same pending prose question.");
        await RunCommandAsync(vm.JoinThreadCommand);
        await RunCommandAsync(question.SubmitCommand);
        Assert.AreEqual(1, bridge.StartTurnCallCount,
            "The same question command succeeds after returning to the source conversation.");
        Assert.AreEqual(threadId, bridge.LastStartTurnRequest?.ThreadId,
            "The answer is sent to the original conversation after it is selected again.");
        Assert.IsTrue(question.IsResolved);
        Assert.IsNull(vm.ActiveUserInput);
    }

    [TestMethod]
    public async Task ChatViewModel_ImplementationOfferIsStoredWhenItsThreadIsNotSelected()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        vm.SelectedThread = new ThreadSummary { Id = "unrelated-thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        await RaiseConversationEventAsync(vm, CompletedPlanItem("- Step"));
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        Assert.IsNull(vm.ActiveUserInput, "The completed offer stays hidden while another conversation is selected.");
        vm.SelectedThread = null;

        Assert.IsNotNull(vm.ActiveUserInput, "The status thread can reveal the stored offer when no history row is selected.");
        Assert.AreEqual("thread-1", vm.ActiveUserInput!.ThreadId);
    }

    [TestMethod]
    public async Task ChatViewModel_ProposedPlanItemRemainsEligibleAlongsideStructuredPlanItem()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        vm.SelectedThread = new ThreadSummary { Id = "unrelated-thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanUpdated,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "structured-plan-item",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                Steps = [new PlanStepInfo { StepId = "step-1", Text = "Inspect the current code", Status = "completed" }],
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanDelta,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            PlanDelta = new TurnPlanDeltaEvent
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                ItemId = "turn-1-plan",
                Text = "- Implement the reviewed change",
            },
        });
        await CompletePlanTurnAsync(vm, "- Implement the reviewed change");

        Assert.IsNull(vm.ActiveUserInput, "The plan offer remains hidden while another conversation is selected.");
        vm.SelectedThread = null;

        Assert.AreEqual("thread-1", vm.ActiveUserInput?.ThreadId,
            "A structured plan item in the same turn must not suppress a separate proposed plan item.");
    }

    [TestMethod]
    public async Task ChatViewModel_CompletedPlanItemWithTextRemainsEligibleAlongsideStructuredSteps()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanUpdated,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "structured-plan-item",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                Steps = [new PlanStepInfo { StepId = "step-1", Text = "Inspect the current code", Status = "completed" }],
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "proposed-plan-item",
            IsAgentMessage = true,
            Text = "## Plan\n\n- Add the feature",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                IsComplete = true,
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        Assert.AreEqual("thread-1", vm.ActiveUserInput?.ThreadId,
            "A structured plan item must not suppress a separate completed proposed plan item.");
    }

    [TestMethod]
    public async Task ChatViewModel_PayloadOnlyStructuredPlanDoesNotOfferImplementation()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        vm.SelectedThread = new ThreadSummary { Id = "unrelated-thread" };
        MarkSelectedThreadJoinedForFixture(vm);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanUpdated,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            PayloadJson = "{\"title\":\"Inspect the current code\"}",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                IsComplete = true,
                Explanation = "Inspect the current code before implementation.",
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        vm.SelectedThread = null;
        Assert.IsNull(vm.ActiveUserInput, "Payload-only structured steps must not be mistaken for a proposed plan that needs approval.");
    }

    [TestMethod]
    public async Task ChatViewModel_PlanOfferWaitsForConversationIdentityOnCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);
        await RaiseConversationEventAsync(vm, CompletedPlanItem("- Implement the feature"));

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            TurnId = "turn-1",
        });
        Assert.IsNull(vm.ActiveUserInput,
            "A turn id without a conversation id must not consume a Plan offer from the only Plan thread.");

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });
        Assert.AreEqual("thread-1", vm.ActiveUserInput?.ThreadId,
            "The explicit conversation identity should still produce the Plan question card.");
    }

    [TestMethod]
    public async Task ChatViewModel_ItemlessStructuredPlanDoesNotOfferImplementationForLaterText()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanUpdated,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                Steps = [new PlanStepInfo { StepId = "step-1", Text = "Inspect the current code", Status = "completed" }],
            },
        });
        ConversationEvent laterTextWithoutItemId = CompletedPlanItem("- The plan is ready");
        laterTextWithoutItemId.ItemId = null;
        await RaiseConversationEventAsync(vm, laterTextWithoutItemId);
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        Assert.IsNull(vm.ActiveUserInput, "A structured plan update without an item ID must remain structured for the entire turn.");
    }

    [TestMethod]
    public async Task ChatViewModel_ItemlessStructuredPlanAllowsItemIdentifiedProposal()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreatePlanThreadAsync(bridge);

        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.PlanUpdated,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                Steps = [new PlanStepInfo { StepId = "step-1", Text = "Inspect the current code", Status = "completed" }],
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
            ItemId = "proposed-plan-item",
            IsAgentMessage = true,
            Text = "## Plan\n\n- Add the feature",
            Plan = new TurnPlanSnapshot
            {
                ThreadId = "thread-1",
                TurnId = "turn-1",
                IsComplete = true,
            },
        });
        await RaiseConversationEventAsync(vm, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-1",
        });

        Assert.AreEqual("thread-1", vm.ActiveUserInput?.ThreadId,
            "An item-identified proposed Plan remains eligible even after an itemless structured update.");
    }

    [TestMethod]
    public async Task ChatViewModel_IncompleteLastMessageUsesStrictParserForEarlierMessages()
    {
        const string threadId = "incomplete-last-thread";
        const string turnId = "incomplete-last-turn";
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = threadId });

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "completed-loose-question",
            IsAgentMessage = true,
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "completed-loose-question",
            IsAgentMessage = true,
            AgentMessageDisplayDecision = new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show },
            Text = "Why did the build fail?\nThe runner stopped early. I checked:\n1. The SDK version\n2. The output path",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.AgentMessageDelta,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = "incomplete-last-item",
            IsAgentMessage = true,
            Text = "The answer is still streaming.",
        });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = threadId,
            TurnId = turnId,
        });

        Assert.IsNull(vm.ActiveUserInput, "An incomplete trailing item makes earlier messages ineligible for the loose parser.");
    }
}
