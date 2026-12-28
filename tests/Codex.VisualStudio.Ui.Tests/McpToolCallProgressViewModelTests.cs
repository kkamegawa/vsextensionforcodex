using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;
using System.Globalization;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ChatViewModel_McpProgressSurvivesBusyAndApprovalStatusChanges()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "mcp-thread" });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            ItemType = "mcpToolCall",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            Text = "Waiting for the server.",
        });

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
        foreach (WorkerConnectionState state in new[] { WorkerConnectionState.Busy, WorkerConnectionState.WaitingForApproval })
        {
            await bridge.PublishStateAsync(new WorkerStatus { State = state, ThreadId = "mcp-thread" });
            Assert.AreEqual("Waiting for the server.", card.McpToolCallProgressText, $"Progress was cleared when state became {state}.");
        }
    }

    [TestMethod]
    public async Task ChatViewModel_McpProgressClearsWhenThreadCloses()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "mcp-thread" });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            ItemType = "mcpToolCall",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            Text = "Waiting for the server.",
        });

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
        Assert.AreEqual("Waiting for the server.", card.McpToolCallProgressText);
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ThreadClosed,
            ThreadId = "mcp-thread",
            TurnId = "another-mcp-turn",
        });

        Assert.AreEqual(string.Empty, card.McpToolCallProgressText);
    }

    [TestMethod]
    public async Task ChatViewModel_DelayedMcpProgressFromRetiredWorkspaceBridgeIsIgnored()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"codex workspace mcp stale event {Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var initialBridge = new FakeWorkerBridge();
            var replacementBridge = new FakeWorkerBridge();
            using var viewModel = new ChatViewModel(
                initialBridge,
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()),
                bridgeFactory: () => replacementBridge);

            Func<WorkerNotification<ConversationEvent>, Task> queuedInitialCallback;
            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(
                Path.Combine(directory, "first.slnx"),
                directory));
            queuedInitialCallback = initialBridge.CaptureConversationEventHandler()
                ?? throw new InvalidOperationException("The initial worker did not subscribe to conversation events.");

            await viewModel.ObserveWorkspaceAsync(new WorkspaceIdentity(
                Path.Combine(directory, "second.slnx"),
                directory));

            WorkerStatus sharedOwner = ReadyOwnerStatus(1, "shared-workspace-owner");
            await replacementBridge.PublishStateAsync(sharedOwner);
            viewModel.SelectedThread = new ThreadSummary { Id = "shared-thread" };
            await replacementBridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.ItemStarted,
                ThreadId = "shared-thread",
                TurnId = "shared-turn",
                ItemId = "shared-mcp-item",
                ItemType = "mcpToolCall",
                McpToolCallProgressText = "Progress from the active workspace.",
            });
            ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "shared-mcp-item");

            await queuedInitialCallback(Notification(new ConversationEvent
            {
                Kind = ConversationEventKind.McpToolCallProgress,
                ThreadId = "shared-thread",
                TurnId = "shared-turn",
                ItemId = "shared-mcp-item",
                Text = "Delayed progress from the previous workspace.",
            }, sharedOwner));

            Assert.AreEqual("Progress from the active workspace.", card.McpToolCallProgressText,
                "A queued callback from the retired bridge must not update the replacement workspace's matching MCP item.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("en-US", "MCP tool", "MCP tool call started.")]
    [DataRow("ja-JP", "MCP ツール", "MCP ツール呼び出しを開始しました。")]
    public async Task ChatViewModel_McpToolCardLabelsFollowUiCulture(string cultureName, string expectedRole, string expectedStartedText)
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            using var viewModel = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
            await RaiseConversationEventAsync(viewModel, new ConversationEvent
            {
                Kind = ConversationEventKind.ItemStarted,
                ThreadId = "mcp-thread",
                TurnId = "mcp-turn",
                ItemId = "mcp-item",
                ItemType = "mcpToolCall",
            });

            ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
            Assert.AreEqual(expectedRole, card.Role);
            Assert.AreEqual(expectedStartedText, card.Text.TrimEnd('\r', '\n'));
            Assert.AreEqual(
                cultureName == "ja-JP" ? "MCP ツールの進行状況" : "MCP tool progress",
                card.McpToolCallProgressAutomationName);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ResumedActiveMcpHistoryRestoresLiveCardAndProgress()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadTurnsHandler = (_, _) => Task.FromResult(new ThreadTurnsPage
            {
                Turns = [new ThreadTurnSummary { Id = "mcp-turn", Status = "inProgress" }],
            }),
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        Id = "mcp-item",
                        TurnId = "mcp-turn",
                        Type = "mcpToolCall",
                        IsActiveMcpToolCall = true,
                        McpToolCallProgressText = "Progress recorded before the view resumed.",
                    },
                ],
            }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "mcp-thread" });
        viewModel.SelectedThread = new ThreadSummary { Id = "mcp-thread" };

        await WaitForAsync(() => viewModel.Items.Any(item => item.ItemId == "mcp-item"));

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
        Assert.AreEqual(LocalizedStrings.Get("McpTool.Role"), card.Role);
        Assert.AreEqual(LocalizedStrings.Get("McpTool.Started"), card.Text.TrimEnd('\r', '\n'));
        Assert.IsTrue(card.IsMcpToolCall);
        Assert.IsFalse(card.IsHistoryCompleted);
        Assert.AreEqual("Progress recorded before the view resumed.", card.McpToolCallProgressText);

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            Text = "MCP tool result.",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "MCP fixture / search (completed)." }],
        });
        Assert.IsTrue(card.IsHistoryCompleted);
        Assert.AreEqual(string.Empty, card.McpToolCallProgressText);

        System.Reflection.MethodInfo refreshMethod = typeof(ChatViewModel).GetMethod(
            "RefreshSelectedHistoryAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)refreshMethod.Invoke(viewModel, null)!;

        Assert.IsTrue(card.IsHistoryCompleted);
        Assert.AreEqual(string.Empty, card.McpToolCallProgressText);
    }

    [TestMethod]
    public async Task ChatViewModel_McpProgressUpdatesMatchingCardAndKeepsFinalResult()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-a",
            ItemType = "mcpToolCall",
            Text = "MCP tool call started.",
            McpToolCallProgressText = "Preparing the query.",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-a",
            Text = "Waiting for the server.",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-a",
            Text = "Waiting for the server.",
        });

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item-a");
        Assert.IsTrue(card.IsMcpToolCall);
        Assert.AreEqual("Waiting for the server.", card.McpToolCallProgressText);
        Assert.AreEqual(1, viewModel.Items.Count(item => item.ItemId == "mcp-item-a"));

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-a",
            Text = "Final tool result.",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "MCP server / search (completed)." }],
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-a",
            Text = "late progress",
        });

        Assert.AreEqual("Final tool result.", card.Text.TrimEnd('\r', '\n'));
        Assert.AreEqual(string.Empty, card.McpToolCallProgressText);
        Assert.IsTrue(card.IsHistoryCompleted);

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-b",
            ItemType = "mcpToolCall",
            Text = "MCP tool call started.",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item-b",
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "MCP fixture / search (completed)." }],
        });

        ChatItemViewModel completedFallbackCard = viewModel.Items.Single(item => item.ItemId == "mcp-item-b");
        Assert.AreEqual("MCP fixture / search (completed).", completedFallbackCard.Text.TrimEnd('\r', '\n'));
    }

    [TestMethod]
    public async Task ChatViewModel_McpFallbackCompletionFromHistoryUpdatesExistingCard()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage { NextCursor = "older" }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "mcp-thread" });
        viewModel.SelectedThread = new ThreadSummary { Id = "mcp-thread" };
        await WaitForAsync(() => viewModel.CanLoadOlderHistory);
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread",
            TurnId = "mcp-turn",
            ItemId = "mcp-item",
            ItemType = "mcpToolCall",
        });

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
        Assert.AreEqual(LocalizedStrings.Get("McpTool.Started"), card.Text.TrimEnd('\r', '\n'));
        bridge.ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
        {
            Items =
            [
                new ThreadHistoryItem
                {
                    Id = "mcp-item",
                    TurnId = "mcp-turn",
                    Type = "mcpToolCall",
                    StartedAtMs = 1000,
                    CompletedAtMs = 2500,
                    Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = "MCP fixture / search (completed)." }],
                },
            ],
        });

        await RunCommandAsync(viewModel.LoadOlderHistoryCommand);

        Assert.AreSame(card, viewModel.Items.Single(item => item.ItemId == "mcp-item"));
        Assert.AreEqual("MCP fixture / search (completed).", card.Text.TrimEnd('\r', '\n'));
        Assert.AreEqual(ChatItemViewModel.FormatTiming(1000, 2500), card.TimingText);
        Assert.IsTrue(card.IsHistoryCompleted);
        Assert.AreEqual(string.Empty, card.McpToolCallProgressText);
    }

    [TestMethod]
    public async Task ChatViewModel_McpFallbackCompletionFromHistoryCreatesCompletedCard()
    {
        const string completionText = "MCP fixture / search (completed).";
        var bridge = new FakeWorkerBridge
        {
            ListThreadItemsHandler = (_, _) => Task.FromResult(new ThreadItemsPage
            {
                Items =
                [
                    new ThreadHistoryItem
                    {
                        Id = "mcp-item",
                        TurnId = "mcp-turn",
                        Type = "mcpToolCall",
                        StartedAtMs = 1000,
                        CompletedAtMs = 2500,
                        Parts = [new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = completionText }],
                    },
                ],
            }),
        };
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "mcp-thread" });
        viewModel.SelectedThread = new ThreadSummary { Id = "mcp-thread" };

        await WaitForAsync(() => viewModel.Items.Any(item => item.ItemId == "mcp-item"));

        ChatItemViewModel card = viewModel.Items.Single(item => item.ItemId == "mcp-item");
        Assert.AreEqual(LocalizedStrings.Get("McpTool.Role"), card.Role);
        Assert.AreEqual(completionText, card.Text.TrimEnd('\r', '\n'));
        Assert.AreEqual(ChatItemViewModel.FormatTiming(1000, 2500), card.TimingText);
        Assert.IsTrue(card.IsMcpToolCall);
        Assert.IsTrue(card.IsHistoryCompleted);
    }

    [TestMethod]
    public async Task ChatViewModel_McpProgressIsIsolatedByThreadAndClearedAtTurnCompletion()
    {
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(bridge, autoConnect: false);

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread-a",
            TurnId = "mcp-turn-a",
            ItemId = "shared-item",
            ItemType = "mcpToolCall",
            Text = "MCP tool call started.",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.McpToolCallProgress,
            ThreadId = "mcp-thread-a",
            TurnId = "mcp-turn-a",
            ItemId = "shared-item",
            Text = "Thread A progress.",
        });
        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.ItemStarted,
            ThreadId = "mcp-thread-b",
            TurnId = "mcp-turn-b",
            ItemId = "shared-item",
            ItemType = "mcpToolCall",
            Text = "MCP tool call started.",
        });

        ChatItemViewModel threadACard = viewModel.Items.Single(item => item.ThreadId == "mcp-thread-a" && item.ItemId == "shared-item");
        Assert.AreEqual("Thread A progress.", threadACard.McpToolCallProgressText);
        Assert.IsFalse(viewModel.Items.Any(item => item.ThreadId == "mcp-thread-b" && item.ItemId == "shared-item"));

        await RaiseConversationEventAsync(viewModel, new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "mcp-thread-a",
            TurnId = "mcp-turn-a",
            CompletionStatus = TurnCompletionStatus.Interrupted,
        });

        Assert.AreEqual(string.Empty, threadACard.McpToolCallProgressText);
    }
}
