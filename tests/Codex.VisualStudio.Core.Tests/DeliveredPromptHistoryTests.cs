using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task HistoryProjectsExplicitAndLegacyDeliveredPromptsWithoutSchedulingMetadata()
    {
        const string cron = "Automation: nightly build\nAutomation ID: run-id-sentinel\nAutomation memory: C:\\secret\\memory-path-sentinel\nLast run: last-run-sentinel\n\nBuild the release.";
        const string heartbeat = "<heartbeat>\r\n<automation_id>heartbeat-id-sentinel</automation_id>\r\n<current_time_iso>heartbeat-time-sentinel</current_time_iso>\r\n<instructions>\r\n  - Keep the existing indentation.\r\n</instructions>\r\n</heartbeat>";
        const string heartbeatLf = "<heartbeat>\n<current_time_iso>heartbeat-lf-time-sentinel</current_time_iso>\n<instructions>\n  - LF instructions stay visible.\n</instructions>\n</heartbeat>";
        const string delegated = "<codex_delegation>\n  <source_thread_id>source-thread-17</source_thread_id>\n  <input>Use &amp;lt;literal&amp;gt; and &amp;amp; exactly once.</input>\n</codex_delegation>";
        const string rawSentinel = "run-id-sentinel memory-path-sentinel last-run-sentinel heartbeat-id-sentinel heartbeat-time-sentinel";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/items/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { turnId = "turn-1", item = new { id = "cron", type = "functionCallOutput", kind = "automation", name = "anything", @namespace = "anywhere", output = cron, isSteer = true } },
                        new { turnId = "turn-1", item = new { id = "heartbeat", type = "functionCallOutput", kind = "automation", output = heartbeat } },
                        new { turnId = "turn-1", item = new { id = "heartbeat-lf", type = "functionCallOutput", kind = "automation", output = heartbeatLf } },
                        new { turnId = "turn-1", item = new { id = "legacy-agent", type = "functionCallOutput", name = "automation_run", @namespace = "agent", output = cron } },
                        new { turnId = "turn-1", item = new { id = "legacy-app", type = "functionCallOutput", kind = (string?)null, name = "automation_update", @namespace = "codex_app", output = heartbeat } },
                        new { turnId = "turn-1", item = new { id = "malformed-cron", type = "functionCallOutput", kind = "automation", output = "Automation: name\nAutomation ID: malformed-run-sentinel\nAutomation memory: malformed-memory-sentinel\nLast run: malformed-last-run-sentinel\nInstructions without the required blank line." } },
                        new { turnId = "turn-1", item = new { id = "duplicate-cron", type = "functionCallOutput", kind = "automation", output = "Automation: name\nAutomation ID: duplicate-run-sentinel\nAutomation memory: duplicate-header-memory-sentinel\nLast run: duplicate-header-last-run-sentinel\n\nAutomation memory:duplicate-body-memory-sentinel\nLast run:duplicate-body-last-run-sentinel" } },
                        new { turnId = "turn-1", item = new { id = "empty-heartbeat", type = "functionCallOutput", kind = "automation", output = "<heartbeat><current_time_iso>empty-time-sentinel</current_time_iso><instructions></instructions></heartbeat>" } },
                        new { turnId = "turn-1", item = new { id = "malformed-heartbeat", type = "functionCallOutput", kind = "automation", output = "<heartbeat><current_time_iso>malformed-time-sentinel</current_time_iso><instructions>malformed-heartbeat-body-sentinel" } },
                        new { turnId = "turn-1", item = new { id = "non-text-cron", type = "functionCallOutput", kind = "automation", output = new { text = "non-text-body-sentinel" } } },
                        new { turnId = "turn-1", item = new { id = "delegation", type = "functionCallOutput", kind = "delegation", @namespace = "codex_app", name = "create_thread", output = delegated } },
                        new { turnId = "turn-1", item = new { id = "plain-delegation", type = "functionCallOutput", kind = "delegation", output = "Plain delegated text stays literal." } },
                        new { turnId = "turn-1", item = new { id = "legacy-delegation", type = "functionCallOutput", @namespace = "codex_tui", name = "send_message_to_thread", output = "<codex_delegation><source_thread_id>source-thread-2</source_thread_id><input>Check the second source.</input></codex_delegation>" } },
                        new { turnId = "turn-1", item = new { id = "legacy-json-delegation", type = "functionCallOutput", kind = (string?)null, @namespace = "codex_app", name = "create_thread", output = "{\"threadId\":\"thread-json-prompt\"}" } },
                        new { turnId = "turn-1", item = new { id = "malformed-delegation", type = "functionCallOutput", kind = "delegation", output = "<codex_delegation><source_thread_id>bad-source-sentinel</source_thread_id><input>unclosed-input-sentinel" } },
                        new { turnId = "turn-1", item = new { id = "delegation-missing-source", type = "functionCallOutput", kind = "delegation", output = "<codex_delegation><input>missing-source-body-sentinel</input></codex_delegation>" } },
                        new { turnId = "turn-1", item = new { id = "delegation-missing-close", type = "functionCallOutput", kind = "delegation", output = "<codex_delegation><source_thread_id>missing-close-source</source_thread_id><input>missing-close-body-sentinel</input>" } },
                        new { turnId = "turn-1", item = new { id = "ordinary-tool", type = "functionCallOutput", kind = "toolResult", @namespace = "agent", name = "automation_run", output = cron } },
                        new { turnId = "turn-1", item = new { id = "unknown-kind", type = "functionCallOutput", kind = "future", @namespace = "agent", name = "automation_run", output = cron } },
                        new { turnId = "turn-1", item = new { id = "null-kind-legacy", type = "functionCallOutput", kind = (string?)null, @namespace = "agent", name = "automation_run", output = cron } },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 100, CancellationToken.None);
        Dictionary<string, ThreadHistoryItem> items = page.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.AreEqual(ThreadHistoryPromptKind.Scheduled, items["cron"].PromptKind);
        Assert.AreEqual("Build the release.", items["cron"].Text);
        Assert.AreEqual(0, items["cron"].Parts.Count);
        Assert.IsTrue(items["cron"].IsSteer, "A steer remains attached to the active turn's delivered prompt item.");
        Assert.AreEqual("  - Keep the existing indentation.", items["heartbeat"].Text);
        Assert.AreEqual("  - LF instructions stay visible.", items["heartbeat-lf"].Text);
        Assert.AreEqual("Build the release.", items["legacy-agent"].Text);
        Assert.AreEqual("  - Keep the existing indentation.", items["legacy-app"].Text);
        Assert.IsNull(items["malformed-cron"].Text);
        Assert.AreEqual(ThreadHistoryPromptKind.Scheduled, items["malformed-cron"].PromptKind);
        Assert.AreEqual(0, items["malformed-cron"].Parts.Count);
        Assert.IsNull(items["duplicate-cron"].Text);
        Assert.IsNull(items["empty-heartbeat"].Text);
        Assert.IsNull(items["malformed-heartbeat"].Text);
        Assert.IsNull(items["non-text-cron"].Text);
        Assert.AreEqual(ThreadHistoryPromptKind.Scheduled, items["non-text-cron"].PromptKind);
        Assert.AreEqual(ThreadHistoryPromptKind.Delegated, items["delegation"].PromptKind);
        Assert.AreEqual("Use &lt;literal&gt; and &amp; exactly once.", items["delegation"].Text);
        Assert.AreEqual("source-thread-17", items["delegation"].PromptSourceThreadId);
        Assert.AreEqual("Plain delegated text stays literal.", items["plain-delegation"].Text);
        Assert.AreEqual("Check the second source.", items["legacy-delegation"].Text);
        Assert.AreEqual("source-thread-2", items["legacy-delegation"].PromptSourceThreadId);
        Assert.AreEqual("{\"threadId\":\"thread-json-prompt\"}", items["legacy-json-delegation"].Text);
        Assert.IsNull(items["malformed-delegation"].Text);
        Assert.AreEqual(ThreadHistoryPromptKind.Delegated, items["malformed-delegation"].PromptKind);
        Assert.AreEqual("bad-source-sentinel", items["malformed-delegation"].PromptSourceThreadId);
        Assert.IsNull(items["delegation-missing-source"].Text);
        Assert.IsNull(items["delegation-missing-source"].PromptSourceThreadId);
        Assert.IsNull(items["delegation-missing-close"].Text);
        Assert.AreEqual("missing-close-source", items["delegation-missing-close"].PromptSourceThreadId);
        Assert.AreEqual(ThreadHistoryPromptKind.None, items["ordinary-tool"].PromptKind);
        Assert.AreEqual(ThreadHistoryPromptKind.None, items["unknown-kind"].PromptKind);
        Assert.AreEqual(ThreadHistoryPromptKind.Scheduled, items["null-kind-legacy"].PromptKind);

        string serialized = JsonSerializer.Serialize(page);
        Assert.IsFalse(serialized.Contains(rawSentinel, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("malformed-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("malformed-memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("duplicate-header-memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("duplicate-body-memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("empty-time-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("malformed-time-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("malformed-heartbeat-body-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("non-text-body-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("unclosed-input-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("missing-source-body-sentinel", StringComparison.Ordinal));
        Assert.IsTrue(serialized.Contains("missing-close-source", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("missing-close-body-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SearchAndThreadPreviewsProjectKnownPromptEnvelopesAndSuppressTruncatedMetadata()
    {
        const string cron = "Automation: nightly task\nAutomation ID: preview-run-sentinel\nAutomation memory: C:\\preview\\memory-sentinel\nLast run: preview-last-run-sentinel\n\nPreview instruction.";
        const string heartbeat = "<heartbeat><automation_id>preview-heartbeat-sentinel</automation_id><current_time_iso>preview-time-sentinel</current_time_iso><instructions>Check the latest result.</instructions></heartbeat>";
        const string ordinary = "A normal preview that starts with an ordinary word.";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { id = "safe-preview", preview = cron, name = ordinary },
                        new { id = "malformed-preview", preview = "... Automation ID: hidden-run-sentinel\n… Automation memory:hidden-memory-sentinel", name = "Plain task" },
                        new { id = "single-line-metadata-preview", preview = "Automation: hidden-task-sentinel", name = "Plain task" },
                        new { id = "truncated-tag-preview", preview = "<automation_id hidden-heartbeat-id-sentinel", name = "Plain task" },
                        new { id = "malformed-heartbeat-preview", preview = "<heartbeat>hidden-preview-heartbeat-sentinel</heartbeat", name = "Heartbeat task" },
                        new { id = "closing-heartbeat-preview", preview = "</heartbeat>hidden-closing-heartbeat-sentinel", name = "Heartbeat task" },
                        new { id = "ordinary-preview", preview = ordinary, name = "Ordinary title" },
                        new { id = "automation-title", preview = "Home Automation: fix the dashboard", name = "Home Automation: fix" },
                        new { id = "embedded-marker-preview", preview = "This example mentions Automation ID: as a field name.", name = "Prompt field examples" },
                        new { id = "flattened-metadata-preview", preview = "… task title Automation ID: hidden-flattened-run Automation memory: hidden-flattened-memory Last run: 2026-12-27T10:00:00Z", name = "Flattened task" },
                        new { id = "clipped-metadata-name", preview = "Ordinary preview", name = "… task title Automation ID: hidden-name-id" },
                    },
                }),
                "thread/search" or "thread/search/stream" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { thread = new { id = "safe-search", preview = heartbeat }, snippet = cron },
                        new { thread = new { id = "malformed-search", preview = "… Automation memory: hidden-search-memory-sentinel" }, snippet = "… Automation ID: hidden-search-run-sentinel" },
                        new { thread = new { id = "malformed-heartbeat-search", preview = "<current_time_iso>hidden-search-time-sentinel" }, snippet = "<automation_id>hidden-search-automation-id-sentinel" },
                        new { thread = new { id = "malformed-heartbeat-wrapper-search", preview = "<heartbeat>hidden-search-heartbeat-preview</heartbeat" }, snippet = "<heartbeat>hidden-search-heartbeat-snippet</heartbeat>" },
                        new { thread = new { id = "single-line-metadata-search", preview = "Automation ID:hidden-search-id-sentinel" }, snippet = "Automation memory:hidden-search-memory-line-sentinel" },
                        new { thread = new { id = "last-run-metadata-search", preview = "Last run: 2026-12-27T10:00:00Z" }, snippet = "… Last run: 2026-12-27T10:00:00Z" },
                        new { thread = new { id = "ordinary-last-run-search", preview = "Last run: failed tests" }, snippet = "Last run: failed tests" },
                        new { thread = new { id = "ordinary-search", preview = ordinary }, snippet = ordinary },
                        new { thread = new { id = "automation-title-search", name = "Home Automation: fix", preview = "Keep this Home Automation: fix note." }, snippet = "Explain <codex_delegation as ordinary documentation text." },
                        new { thread = new { id = "embedded-marker-search", preview = "The Automation ID: field appears in a log." }, snippet = "Use Automation memory: as a label in the guide." },
                        new { thread = new { id = "flattened-metadata-search", preview = "… task title Automation ID: hidden-search-flat-run Automation memory: hidden-search-flat-memory Last run: 2026-12-27T10:00:00Z" }, snippet = "… title Automation ID: hidden-snippet-run Automation memory: hidden-snippet-memory Last run: 2026-12-27T10:00:00Z" },
                    },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadPage threadPage = await service.ListThreadsAsync(null, CancellationToken.None);
        ThreadSearchResult search = await service.SearchThreadsAsync(
            new ThreadSearchRequest { SearchTerm = "task", RequestId = Guid.NewGuid().ToString("N") },
            CancellationToken.None);
        Dictionary<string, ThreadSummary> threads = threadPage.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        Dictionary<string, ThreadSearchHit> hits = search.Results.ToDictionary(hit => hit.Thread.Id, StringComparer.Ordinal);

        Assert.AreEqual("Preview instruction.", threads["safe-preview"].Preview);
        Assert.IsNull(threads["malformed-preview"].Preview);
        Assert.IsNull(threads["single-line-metadata-preview"].Preview);
        Assert.IsNull(threads["truncated-tag-preview"].Preview);
        Assert.IsNull(threads["malformed-heartbeat-preview"].Preview);
        Assert.IsNull(threads["closing-heartbeat-preview"].Preview);
        Assert.AreEqual(ordinary, threads["ordinary-preview"].Preview);
        Assert.AreEqual("Home Automation: fix", threads["automation-title"].Name);
        Assert.AreEqual("Home Automation: fix the dashboard", threads["automation-title"].Preview);
        Assert.AreEqual("This example mentions Automation ID: as a field name.", threads["embedded-marker-preview"].Preview);
        Assert.IsNull(threads["flattened-metadata-preview"].Preview);
        Assert.IsNull(threads["clipped-metadata-name"].Name);
        Assert.AreEqual("Check the latest result.", hits["safe-search"].Thread.Preview);
        Assert.AreEqual("Preview instruction.", hits["safe-search"].Snippet);
        Assert.IsNull(hits["malformed-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["malformed-search"].Snippet);
        Assert.IsNull(hits["malformed-heartbeat-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["malformed-heartbeat-search"].Snippet);
        Assert.IsNull(hits["malformed-heartbeat-wrapper-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["malformed-heartbeat-wrapper-search"].Snippet);
        Assert.IsNull(hits["single-line-metadata-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["single-line-metadata-search"].Snippet);
        Assert.IsNull(hits["last-run-metadata-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["last-run-metadata-search"].Snippet);
        Assert.AreEqual("Last run: failed tests", hits["ordinary-last-run-search"].Thread.Preview);
        Assert.AreEqual("Last run: failed tests", hits["ordinary-last-run-search"].Snippet);
        Assert.AreEqual(ordinary, hits["ordinary-search"].Thread.Preview);
        Assert.AreEqual(ordinary, hits["ordinary-search"].Snippet);
        Assert.AreEqual("Home Automation: fix", hits["automation-title-search"].Thread.Name);
        Assert.AreEqual("Keep this Home Automation: fix note.", hits["automation-title-search"].Thread.Preview);
        Assert.AreEqual("Explain <codex_delegation as ordinary documentation text.", hits["automation-title-search"].Snippet);
        Assert.AreEqual("The Automation ID: field appears in a log.", hits["embedded-marker-search"].Thread.Preview);
        Assert.AreEqual("Use Automation memory: as a label in the guide.", hits["embedded-marker-search"].Snippet);
        Assert.IsNull(hits["flattened-metadata-search"].Thread.Preview);
        Assert.AreEqual(string.Empty, hits["flattened-metadata-search"].Snippet);

        string serialized = JsonSerializer.Serialize(new { threadPage, search });
        Assert.IsFalse(serialized.Contains("preview-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("preview-heartbeat-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("preview-time-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("preview-last-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("preview/memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-memory-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-time-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-automation-id-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-task-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-heartbeat-id-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-preview-heartbeat-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-closing-heartbeat-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-heartbeat-preview", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-heartbeat-snippet", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-id-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-memory-line-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-flattened-run", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-flattened-memory", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-flat-run", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-search-flat-memory", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-snippet-run", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-snippet-memory", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("hidden-name-id", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task LiveDeliveredPromptNotificationsNeverForwardRawFunctionOutputPayloads()
    {
        const string cron = "Automation: nightly\nAutomation ID: live-run-sentinel\nAutomation memory: C:\\live\\private-memory\nLast run: live-last-run\n\nRefresh the report.";
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "live-prompt", type = "functionCallOutput", kind = "automation", output = cron },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "live-prompt", type = "functionCallOutput", kind = "automation", output = cron, isSteer = true },
        });
        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "ordinary-tool-start", type = "functionCallOutput", kind = "toolResult", output = "ordinary-tool-output" },
        });

        ConversationEvent completed = events.Single(value => value.Kind == ConversationEventKind.ItemCompleted);
        Assert.AreEqual("Refresh the report.", completed.Text);
        Assert.AreEqual(ThreadHistoryPromptKind.Scheduled, completed.PromptKind);
        Assert.IsTrue(completed.IsSteer);
        Assert.IsNull(completed.PayloadJson);
        ConversationEvent ordinaryStart = events.Single(value =>
            value.Kind == ConversationEventKind.ItemStarted
            && value.Text?.Contains("functionCallOutput", StringComparison.Ordinal) == true);
        Assert.AreEqual(ConversationEventKind.ItemStarted, ordinaryStart.Kind);
        StringAssert.Contains(ordinaryStart.Text!, "functionCallOutput");
        Assert.IsNull(ordinaryStart.PayloadJson);
        Assert.IsFalse(events.Any(value => value.ItemId == "live-prompt" && value.Kind == ConversationEventKind.ItemStarted));
        Assert.IsFalse(JsonSerializer.Serialize(events).Contains("live-run-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(events).Contains("private-memory", StringComparison.Ordinal));
    }
}
