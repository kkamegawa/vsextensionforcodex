using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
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
        Assert.AreEqual("MCP tool", card.Role);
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
