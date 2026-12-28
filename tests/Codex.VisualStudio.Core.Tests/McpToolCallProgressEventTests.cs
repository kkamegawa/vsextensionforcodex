using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task McpProgressBuffersEarlyUpdatesAndPublishesOnlyForStartedCall()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "mcp-thread" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };

        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new
        {
            threadId = "mcp-thread",
            turn = new { id = "mcp-turn" },
        });
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Preparing the call.",
        });
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Waiting for the server.",
        });
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Waiting for the server.",
        });
        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            item = new { id = "mcp-item", type = "mcpToolCall" },
        });
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Running the query.",
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            item = new { id = "mcp-item", type = "mcpToolCall", server = "fixture", tool = "search", status = "completed" },
        });
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Late update.",
        });

        ConversationEvent started = events.Single(value => value.Kind == ConversationEventKind.ItemStarted);
        Assert.AreEqual("mcp-item", started.ItemId);
        Assert.AreEqual("mcpToolCall", started.ItemType);
        Assert.AreEqual("Waiting for the server.", started.McpToolCallProgressText);
        ConversationEvent[] progress = events.Where(value => value.Kind == ConversationEventKind.McpToolCallProgress).ToArray();
        Assert.AreEqual(1, progress.Length);
        Assert.AreEqual("Running the query.", progress[0].Text);
        Assert.IsFalse(events.Any(value => value.Kind == ConversationEventKind.AppServerNotice
            && value.Notice?.Kind == AppServerNoticeKind.McpToolCallProgress));
        Assert.IsTrue(events.Any(value => value.Kind == ConversationEventKind.ItemCompleted
            && value.ItemId == "mcp-item"
            && value.Parts.Any(part => part.Kind == ArtifactPartKind.Fallback)));
    }

    [TestMethod]
    public async Task McpProgressRestoresActiveCallFromHistoryAndIgnoresCompletedReplay()
    {
        int itemListCount = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/turns/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = "mcp-turn", status = "inProgress" } },
                }),
                "thread/items/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new
                        {
                            turnId = "mcp-turn",
                            item = new
                            {
                                id = "mcp-item",
                                type = "mcpToolCall",
                                status = Interlocked.Increment(ref itemListCount) == 1 ? "inProgress" : "completed",
                            },
                        },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };

        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        ThreadTurnsPage turns = await service.ListThreadTurnsAsync("mcp-thread", null, 50, CancellationToken.None);
        Assert.AreEqual("inProgress", turns.Turns.Single().Status);

        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Progress recorded while restoring.",
        });

        ThreadItemsPage activeItems = await service.ListThreadItemsAsync("mcp-thread", null, null, 50, CancellationToken.None);
        ThreadHistoryItem activeItem = activeItems.Items.Single();
        Assert.IsTrue(activeItem.IsActiveMcpToolCall);
        Assert.AreEqual("Progress recorded while restoring.", activeItem.McpToolCallProgressText);
        Assert.IsFalse(events.Any(value => value.Kind == ConversationEventKind.McpToolCallProgress));

        ThreadItemsPage completedItems = await service.ListThreadItemsAsync("mcp-thread", null, null, 50, CancellationToken.None);
        Assert.IsFalse(completedItems.Items.Single().IsActiveMcpToolCall);
        await connection.EmitNotificationAsync("item/mcpToolCall/progress", new
        {
            threadId = "mcp-thread",
            turnId = "mcp-turn",
            itemId = "mcp-item",
            message = "Late replay after completion.",
        });

        Assert.IsFalse(events.Any(value => value.Kind == ConversationEventKind.McpToolCallProgress));
    }
}
