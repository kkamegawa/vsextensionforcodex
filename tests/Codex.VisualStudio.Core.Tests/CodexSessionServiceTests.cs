using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using StreamJsonRpc;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    [DataRow("codex-cli 0.170.2", true)]
    [DataRow("codex-cli 0.173.0", true)]
    [DataRow("codex-cli 0.174.0", false)]
    [DataRow("unknown", false)]
    public void LegacyStartupDetectionUsesKnownCliVersions(string output, bool expected)
    {
        Assert.AreEqual(expected, CodexProcessHost.IsLegacyStartupVersion(output));
    }

    private static readonly JsonSerializerOptions WireJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] ExpectedModels = ["gpt-5-codex", "gpt-5"];
    private static readonly string[] CreativeOnly = ["Creative"];

    [TestMethod]
    [DataRow("item/started", ConversationEventKind.ItemStarted)]
    [DataRow("item/completed", ConversationEventKind.ItemCompleted)]
    [DataRow("item/agentMessage/delta", ConversationEventKind.AgentMessageDelta)]
    [DataRow("item/reasoning/summaryTextDelta", ConversationEventKind.ReasoningSummaryDelta)]
    [DataRow("item/commandExecution/outputDelta", ConversationEventKind.CommandOutputDelta)]
    [DataRow("turn/diff/updated", ConversationEventKind.DiffUpdated)]
    [DataRow("turn/plan/updated", ConversationEventKind.PlanUpdated)]
    [DataRow("turn/started", ConversationEventKind.TurnStarted)]
    [DataRow("turn/completed", ConversationEventKind.TurnCompleted)]
    [DataRow("error", ConversationEventKind.Error)]
    [DataRow("thread/closed", ConversationEventKind.ThreadClosed)]
    [DataRow("ITEM/STARTED", ConversationEventKind.Unknown)]
    [DataRow("future/notification", ConversationEventKind.Unknown)]
    [DataRow("", ConversationEventKind.Unknown)]
    public void NotificationMethodMapsToExpectedConversationEventKind(string method, ConversationEventKind expectedKind)
        => Assert.AreEqual(expectedKind, CodexSessionService.MapNotificationKind(method));

    [TestMethod]
    public async Task ModelIdValidationRejectsEveryControlCharacterAndAllowsAdjacentCharacters()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);

        foreach (int codePoint in Enumerable.Range(0, 32).Concat(Enumerable.Range(127, 33)))
        {
            string modelId = $"model{(char)codePoint}id";
            await connection.EmitNotificationAsync("thread/settings/updated", new
            {
                threadId = "thread-1",
                threadSettings = new { model = modelId },
            });

            Assert.IsNull(service.EffectiveModelId, $"U+{codePoint:X4} must be rejected.");
        }

        foreach (char allowedCharacter in new[] { ' ', '~', '\u00A0' })
        {
            string modelId = $"model{allowedCharacter}id";
            await connection.EmitNotificationAsync("thread/settings/updated", new
            {
                threadId = "thread-1",
                threadSettings = new { model = modelId },
            });

            Assert.AreEqual(modelId, service.EffectiveModelId, $"U+{(int)allowedCharacter:X4} must remain allowed.");
        }
    }

    [TestMethod]
    public async Task RateLimitWireIdentifierValidationKeepsAllowedAsciiSetAndLengthBoundary()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var updates = new List<RateLimitsResult>();
        service.RateLimitsChanged += (value, _) =>
        {
            updates.Add(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        async Task<string?> ReadPlanTypeAsync(string value)
        {
            updates.Clear();
            await connection.EmitNotificationAsync("account/rateLimits/updated", new
            {
                rateLimits = new { planType = value },
            });

            RateLimitInfo? rateLimits = updates.Single().RateLimits;
            Assert.IsNotNull(rateLimits);
            return rateLimits.PlanType;
        }

        const string allowedCharacters = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-";
        Assert.AreEqual(allowedCharacters, await ReadPlanTypeAsync(allowedCharacters));

        string maxLengthIdentifier = new('a', 128);
        Assert.AreEqual(maxLengthIdentifier, await ReadPlanTypeAsync(maxLengthIdentifier));

        Assert.IsNull(await ReadPlanTypeAsync(new string('a', 129)));

        foreach (string invalidIdentifier in new[] { "has space", "has.dot", "has/slash", "café", "has~tilde" })
        {
            Assert.IsNull(await ReadPlanTypeAsync(invalidIdentifier), $"'{invalidIdentifier}' contains a disallowed character.");
        }
    }

    [TestMethod]
    public async Task RetiredSessionNeverPublishesQueuedStreamingDeltaIntoReplacementOwner()
    {
        var oldConnection = new RecordingConnection();
        var newConnection = new RecordingConnection();
        await using var service = CreateService();
        var publishedTexts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        service.ConversationEventReceived += (value, _) =>
        {
            publishedTexts.Enqueue(value.Text ?? string.Empty);
            return Task.CompletedTask;
        };

        await service.InitializeAsync(oldConnection, Options(), CancellationToken.None);
        await oldConnection.EmitNotificationAsync(
            "item/agentMessage/delta",
            new { threadId = "old-thread", turnId = "old-turn", itemId = "old-item", delta = "retired-owner-secret" });
        await service.InitializeAsync(newConnection, Options(), CancellationToken.None);
        publishedTexts.Clear();
        await Task.Delay(TimeSpan.FromMilliseconds(180));

        Assert.IsFalse(publishedTexts.Any(text => text.Contains("retired-owner-secret", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OwnerWithoutAuthoritativeAccountIdNeverReadsOrWritesSharedSkillCache()
    {
        var store = new NullSkillCatalogStore();
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService(store);
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult first = await service.ListSkillsAsync(false, CancellationToken.None);
        ListSkillsResult cached = await service.ListSkillsAsync(false, CancellationToken.None);

        Assert.IsTrue(first.IsSupported);
        Assert.IsTrue(cached.IsSupported);
        Assert.AreEqual(0, store.ReadCount);
        Assert.AreEqual(0, store.WriteCount);
        Assert.AreEqual(0, store.DeleteCount);
    }

    [TestMethod]
    public async Task InitializeReadsVersionFromFirstUserAgentProduct()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new
                {
                    userAgent = "codex-cli/1.2.3-beta.4+build.5 helper/9.9.9",
                    serverInfo = new { version = "0.1.0" },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        ConversationEvent? connected = null;
        service.ConversationEventReceived += (value, _) =>
        {
            connected = value;
            return Task.CompletedTask;
        };

        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Assert.AreEqual("1.2.3-beta.4+build.5", service.CodexVersion);
        Assert.AreEqual(
            "Connected to codex app-server v1.2.3-beta.4+build.5.",
            connected?.Text);
    }

    [TestMethod]
    [DataRow("Codex Desktop/0.174.0 (Windows 10.0.26200; x86_64) xterm-256color (Codex Desktop; 1.0.0)")]
    [DataRow("codex_vscode/0.174.0 (Windows 10.0.26200; x86_64) vscode/1.99.0")]
    public async Task InitializeReadsVersionWhenTheOriginatorContainsSpaces(string userAgent)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();

        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Assert.AreEqual("0.174.0", service.CodexVersion);
        Assert.AreEqual(CodexFeatureTier.Tier174, service.FeatureTier);
    }

    [TestMethod]
    [DataRow(false, "0.168.0", DisplayName = "local app-server 0.168.0")]
    [DataRow(false, "0.168.9", DisplayName = "local app-server 0.168.9")]
    [DataRow(false, "0.168.0+build.7", DisplayName = "local app-server 0.168.0 build metadata")]
    [DataRow(true, "0.168.0", DisplayName = "remote app-server 0.168.0")]
    [DataRow(true, "0.168.9", DisplayName = "remote app-server 0.168.9")]
    [DataRow(true, "0.168.0+build.7", DisplayName = "remote app-server 0.168.0 build metadata")]
    public async Task InitializeRejectsVersionsBelowMinimumBeforeInitializedForLocalAndRemote(bool remote, string version)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{version}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();

        UnsupportedCodexVersionException error = await Assert.ThrowsExactlyAsync<UnsupportedCodexVersionException>(
            () => service.InitializeAsync(connection, Options(remote: remote), CancellationToken.None));

        StringAssert.Contains(error.Message, $"version {version}");
        StringAssert.Contains(error.Message, SupportedCodexVersions.Minimum);
        Assert.IsNull(service.CodexVersion);
        Assert.AreEqual(CodexFeatureTier.Unsupported, service.FeatureTier);
        Assert.IsFalse(connection.Notifications.Any(notification => notification.Method == "initialized"));
        CollectionAssert.AreEqual(new[] { "initialize" }, connection.Requests.Select(request => request.Method).ToArray());
    }

    [TestMethod]
    public async Task InitializeIgnoresServerInfoVersionWhenUserAgentHasNoVersion()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new
                {
                    userAgent = "malformed user agent",
                    serverInfo = new { version = "0.169.0" },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();

        UnsupportedCodexVersionException error = await Assert.ThrowsExactlyAsync<UnsupportedCodexVersionException>(
            () => service.InitializeAsync(connection, Options(), CancellationToken.None));

        StringAssert.Contains(error.Message, "an unknown version");
        Assert.IsNull(service.CodexVersion);
        Assert.AreEqual(CodexFeatureTier.Unsupported, service.FeatureTier);
        Assert.IsFalse(connection.Notifications.Any(notification => notification.Method == "initialized"));
    }

    [TestMethod]
    public async Task InitializeRejectsUnsafeVersionsAndClearsPreviousVersion()
    {
        string userAgent = "codex/1.2.3";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent, serverInfo = new { version = "invalid" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Assert.AreEqual("1.2.3", service.CodexVersion);

        string[] unsafeUserAgents =
        [
            "codex/1.2",
            "codex/01.2.3",
            "codex/1.2.3\u001b[31m",
            "codex/1.2.3-ベータ",
            $"codex/1.2.3+{new string('a', 59)}",
        ];
        foreach (string value in unsafeUserAgents)
        {
            userAgent = value;
            await Assert.ThrowsExactlyAsync<UnsupportedCodexVersionException>(
                () => service.InitializeAsync(connection, Options(), CancellationToken.None),
                value);
            Assert.IsNull(service.CodexVersion, value);
        }
    }

    [TestMethod]
    [DataRow("0.168.0", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.168.0+build.7", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.168.9", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.169.0-alpha.1", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.169.0+build.7", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.169.0", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.169.1", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.170.0-alpha.1", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.170.0+build.7", CodexFeatureTier.Tier170, false)]
    [DataRow("0.170.0", CodexFeatureTier.Tier170, false)]
    [DataRow("0.170.1", CodexFeatureTier.Tier170, false)]
    [DataRow("0.171.0-alpha.1", CodexFeatureTier.Unsupported, false)]
    [DataRow("0.171.0+build.7", CodexFeatureTier.Tier171, false)]
    [DataRow("0.171.0", CodexFeatureTier.Tier171, false)]
    [DataRow("0.171.1", CodexFeatureTier.Tier171, false)]
    [DataRow("0.172.0", CodexFeatureTier.Tier172, false)]
    [DataRow("0.173.0", CodexFeatureTier.Tier173, false)]
    [DataRow("0.174.0", CodexFeatureTier.Tier174, false)]
    [DataRow("0.174.1", CodexFeatureTier.Tier174, false)]
    [DataRow("0.175.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.175.1", CodexFeatureTier.Tier175, false)]
    [DataRow("0.179.0", CodexFeatureTier.Tier175, false)]
    [DataRow("0.180.0-alpha.1", CodexFeatureTier.Tier175, false)]
    [DataRow("0.180.0", CodexFeatureTier.Tier180, false)]
    [DataRow("0.180.1", CodexFeatureTier.Tier180, true)]
    [DataRow("0.181.0", CodexFeatureTier.Tier180, true)]
    public async Task InitializeAssignsTheFeatureTierOrRejectsTheServer(string version, CodexFeatureTier expected, bool newer)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{version} (Windows 10.0.26200; x86_64)" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();

        if (expected == CodexFeatureTier.Unsupported)
        {
            UnsupportedCodexVersionException error = await Assert.ThrowsExactlyAsync<UnsupportedCodexVersionException>(
                () => service.InitializeAsync(connection, Options(), CancellationToken.None));
            StringAssert.Contains(error.Message, SupportedCodexVersions.Minimum);
            Assert.IsNull(service.CodexVersion);
            Assert.IsFalse(connection.Notifications.Any(notification => notification.Method == "initialized"));
            return;
        }

        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Assert.AreEqual(expected, service.FeatureTier);
        Assert.AreEqual(newer, service.IsNewerThanVerifiedVersion);
        Assert.AreEqual(version, service.CodexVersion);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThreadListUsesPagingAndSourceKindsForArchiveFilter(bool archived)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = Array.Empty<object>(),
                    nextCursor = "next",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadPage page = await service.ListThreadsAsync(
            "cursor", workingDirectories: null, archived, searchTerm: null, sectionId: null, CancellationToken.None);

        var matching = connection.Requests.Where(item => item.Method == "thread/list").ToList();
        Assert.AreEqual(1, matching.Count);
        RecordedRequest request = matching[0];
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters);
        Assert.AreEqual(25, parameters.GetProperty("limit").GetInt32());
        Assert.AreEqual("cursor", parameters.GetProperty("cursor").GetString());
        Assert.AreEqual(archived, parameters.GetProperty("archived").GetBoolean());
        string[] expectedSourceKinds = archived
            ? ["cli", "vscode", "appServer", "unknown"]
            : ["cli", "vscode", "appServer"];
        CollectionAssert.AreEqual(
            expectedSourceKinds,
            parameters.GetProperty("sourceKinds").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.AreEqual("next", page.NextCursor);
    }

    [TestMethod]
    public async Task ThreadListOmitsAnOversizedPreviewWithoutFailingThePage()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { id = "large-preview", preview = new string('p', 8 * 1024 + 1) },
                        new { id = "normal-preview", preview = "available" },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadPage page = await service.ListThreadsAsync(null, CancellationToken.None);

        Assert.AreEqual(2, page.Threads.Count);
        Assert.AreEqual("large-preview", page.Threads[0].Id);
        Assert.IsNull(page.Threads[0].Preview);
        Assert.AreEqual("available", page.Threads[1].Preview);
    }

    [TestMethod]
    public async Task HistoryReadsUseMetadataOnlyAndBoundedPagesWithoutReturningAttachmentPayloads()
    {
        string oversizedPayload = new('x', 65_537);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/read" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                "thread/turns/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = "turn-1", status = "completed", startedAt = 10L, completedAt = 20L } },
                    nextCursor = "turn-cursor",
                }),
                "thread/items/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            turnId = "turn-1",
                            startedAtMs = 11L,
                            completedAtMs = 21L,
                            item = new { id = "item-1", type = "agentMessage", text = "hello history", startedAtMs = 12L, completedAtMs = 13L },
                        },
                        new
                        {
                            turnId = "turn-1",
                            startedAtMs = 31L,
                            completedAtMs = 41L,
                            item = new { id = "item-2", type = "agentMessage", text = "entry timestamp fallback" },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new { id = "item-3", type = "futureItem" },
                        },
                    },
                    nextCursor = "item-cursor",
                }),
                "thread/attachment/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { id = "attachment-1", attachmentType = "example", identityKey = "key-1", createdAt = 30L, payload = new { safe = true } },
                        new { id = "attachment-large", attachmentType = "example", identityKey = "key-large", createdAt = 31L, payload = oversizedPayload },
                    },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSummary thread = await service.ReadThreadAsync("thread-1", CancellationToken.None);
        ThreadTurnsPage turns = await service.ListThreadTurnsAsync("thread-1", null, 500, CancellationToken.None);
        ThreadItemsPage items = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 500, CancellationToken.None);
        ThreadAttachmentsPage attachments = await service.ListThreadAttachmentsAsync("thread-1", null, 500, CancellationToken.None);

        Assert.AreEqual("thread-1", thread.Id);
        Assert.AreEqual("turn-1", turns.Turns.Single().Id);
        Assert.AreEqual("turn-cursor", turns.NextCursor);
        Assert.AreEqual("hello history", items.Items[0].Text);
        Assert.AreEqual(12L, items.Items[0].StartedAtMs);
        Assert.AreEqual(13L, items.Items[0].CompletedAtMs);
        Assert.AreEqual(31L, items.Items[1].StartedAtMs);
        Assert.AreEqual(41L, items.Items[1].CompletedAtMs);
        Assert.IsNull(items.Items[2].Text);
        Assert.AreEqual(ArtifactPartKind.Fallback, items.Items[2].Parts.Single().Kind);
        StringAssert.Contains(items.Items[2].Parts.Single().Text, "futureItem");
        Assert.AreEqual("item-cursor", items.NextCursor);
        Assert.AreEqual(2, attachments.Attachments.Count);
        Assert.IsNotNull(attachments.Attachments[0].UnavailableReason);
        Assert.IsNotNull(attachments.Attachments[1].UnavailableReason);
        string serializedAttachments = JsonSerializer.Serialize(attachments);
        Assert.IsFalse(serializedAttachments.Contains("\"safe\":true", StringComparison.Ordinal));
        Assert.IsFalse(serializedAttachments.Contains("\"payload\":", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(serializedAttachments.Contains("ServerPath", StringComparison.Ordinal));
        Assert.IsFalse(serializedAttachments.Contains(oversizedPayload, StringComparison.Ordinal));

        JsonElement readParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == "thread/read").Parameters);
        Assert.IsFalse(readParameters.GetProperty("includeTurns").GetBoolean());
        JsonElement turnParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == "thread/turns/list").Parameters);
        Assert.AreEqual(50, turnParameters.GetProperty("limit").GetInt32());
        Assert.AreEqual("summary", turnParameters.GetProperty("itemsView").GetString());
        Assert.AreEqual("desc", turnParameters.GetProperty("sortDirection").GetString());
        JsonElement itemParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == "thread/items/list").Parameters);
        Assert.AreEqual(100, itemParameters.GetProperty("limit").GetInt32());
        Assert.AreEqual("desc", itemParameters.GetProperty("sortDirection").GetString());
    }

    [TestMethod]
    public async Task HistoryKeepsPartialCommentaryAndFinalAnswersOnceInOrder()
    {
        // The phases are separate agentMessage items with their own text, so each item is shown
        // exactly once and none of them ends the turn.
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/turns/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = "turn-2", status = "completed", startedAt = 10L, completedAt = 20L, rootTurnId = "turn-1", parentTurnId = "turn-1" } },
                    nextCursor = (string?)null,
                }),
                "thread/items/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { turnId = "turn-2", item = new { id = "fragment", type = "agentMessage", text = "The first result is ready.", phase = "partial_answer" } },
                        new { turnId = "turn-2", item = new { id = "progress", type = "agentMessage", text = "Checking the remaining result.", phase = "commentary" } },
                        new { turnId = "turn-2", item = new { id = "answer", type = "agentMessage", text = "The second result is ready.", phase = "final_answer" } },
                    },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadTurnsPage turns = await service.ListThreadTurnsAsync("thread-1", null, 50, CancellationToken.None);
        ThreadItemsPage items = await service.ListThreadItemsAsync("thread-1", "turn-2", null, 50, CancellationToken.None);

        Assert.AreEqual("turn-2", turns.Turns.Single().Id, "Turn lineage fields are read-compatible.");
        CollectionAssert.AreEqual(new[] { "fragment", "progress", "answer" }, items.Items.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "The first result is ready.", "Checking the remaining result.", "The second result is ready." },
            items.Items.Select(item => item.Text).ToArray());
    }

    [TestMethod]
    public async Task HistoryProjectsVersionedAgentMessageDisplayDecisionsAndFailsClosed()
    {
        using JsonDocument hugeVersionDocument = JsonDocument.Parse("999999999999999999999999999999999999999999999999999999999999999999999999");
        JsonElement hugeVersion = hugeVersionDocument.RootElement.Clone();
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/items/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { turnId = "turn-1", item = new { id = "normal", type = "agentMessage", text = "normal answer" } },
                        new { turnId = "turn-1", item = new { id = "null-moderation", type = "agentMessage", text = "null moderation answer", moderation = (object?)null } },
                        new { turnId = "turn-1", item = new { id = "unmoderated", type = "agentMessage", text = "unmoderated answer", moderation = new { moderated = false } } },
                        new { turnId = "turn-1", item = new { id = "unmoderated-with-display", type = "agentMessage", text = "unmoderated private answer", moderation = new { moderated = false, display = new { version = 1, mode = "hide", replacement = new { kind = "wellbeingPromptHelpline" } } } } },
                        new { turnId = "turn-1", item = new { id = "show", type = "agentMessage", text = "shown answer", moderation = new { moderated = true, display = new { version = 1, mode = "show", trustedContacts = "skip" } } } },
                        new { turnId = "turn-1", item = new { id = "annotated-show", type = "agentMessage", text = "annotated private answer", moderation = new { moderated = true, display = new { version = 1, mode = "show", trustedContacts = "skip", annotation = new { kind = "wellbeingHelpline", subject = "answer" } } } } },
                        new { turnId = "turn-1", item = new { id = "contact-check", type = "agentMessage", text = "private contact-check answer", moderation = new { moderated = true, display = new { version = 1, mode = "show", trustedContacts = "check" } } } },
                        new { turnId = "turn-1", item = new { id = "hide", type = "agentMessage", text = "hidden answer", moderation = new { moderated = true, display = new { version = 1, mode = "hide", replacement = new { kind = "wellbeingPromptHelpline" } } } } },
                        new { turnId = "turn-1", item = new { id = "block", type = "agentMessage", text = "blocked answer", moderation = new { moderated = true, display = new { version = 1, mode = "block", reason = new { kind = "cyber" } } } } },
                        new { turnId = "turn-1", item = new { id = "missing", type = "agentMessage", text = "missing instruction", moderation = new { moderated = true } } },
                        new { turnId = "turn-1", item = new { id = "unknown", type = "agentMessage", text = "unknown instruction", moderation = new { moderated = true, display = new { version = 1, mode = "future" } } } },
                        new { turnId = "turn-1", item = new { id = "invalid", type = "agentMessage", text = "invalid instruction", moderation = new { moderated = true, display = new { version = 2, mode = "show", trustedContacts = "check" } } } },
                        new { turnId = "turn-1", item = new { id = "version-string", type = "agentMessage", text = "string version", moderation = new { moderated = true, display = new { version = "1", mode = "show", trustedContacts = "check" } } } },
                        new { turnId = "turn-1", item = new { id = "version-null", type = "agentMessage", text = "null version", moderation = new { moderated = true, display = new { version = (object?)null, mode = "show", trustedContacts = "check" } } } },
                        new { turnId = "turn-1", item = new { id = "version-fractional", type = "agentMessage", text = "fractional version", moderation = new { moderated = true, display = new { version = 1.5, mode = "show", trustedContacts = "check" } } } },
                        new { turnId = "turn-1", item = new { id = "version-huge", type = "agentMessage", text = "huge version", moderation = new { moderated = true, display = new { version = hugeVersion, mode = "show", trustedContacts = "check" } } } },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 50, CancellationToken.None);
        Dictionary<string, ThreadHistoryItem> items = page.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.IsNull(items["normal"].AgentMessageDisplayDecision);
        Assert.IsNull(items["null-moderation"].AgentMessageDisplayDecision);
        Assert.IsNull(items["unmoderated"].AgentMessageDisplayDecision);
        Assert.AreEqual(AgentMessageDisplayMode.Hide, items["unmoderated-with-display"].AgentMessageDisplayDecision!.Mode);
        StringAssert.Contains(items["unmoderated-with-display"].Text!, "https://findahelpline.com");
        AgentMessageDisplayDecision showDecision = items["show"].AgentMessageDisplayDecision ?? throw new AssertFailedException("The show instruction was not projected.");
        AgentMessageDisplayDecision hideDecision = items["hide"].AgentMessageDisplayDecision ?? throw new AssertFailedException("The hide instruction was not projected.");
        AgentMessageDisplayDecision blockDecision = items["block"].AgentMessageDisplayDecision ?? throw new AssertFailedException("The block instruction was not projected.");
        Assert.AreEqual(AgentMessageDisplayMode.Show, showDecision.Mode);
        Assert.AreEqual("shown answer", showDecision.GetDisplayText(items["show"].Text));
        Assert.AreEqual(AgentMessageDisplayMode.Hide, hideDecision.Mode);
        StringAssert.Contains(hideDecision.GetDisplayText(items["hide"].Text)!, "https://findahelpline.com");
        Assert.IsFalse(items["hide"].Text!.Contains("hidden answer", StringComparison.Ordinal), "Transcript search receives only display-approved history text.");
        Assert.AreEqual(0, items["hide"].Parts.Count, "Unsupported replacement instructions must suppress associated content parts.");
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["annotated-show"].AgentMessageDisplayDecision!.Mode);
        Assert.IsFalse(items["annotated-show"].Text!.Contains("annotated private answer", StringComparison.Ordinal));
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["contact-check"].AgentMessageDisplayDecision!.Mode);
        Assert.IsFalse(items["contact-check"].Text!.Contains("private contact-check answer", StringComparison.Ordinal));
        Assert.AreEqual(AgentMessageDisplayMode.Block, blockDecision.Mode);
        Assert.IsFalse(blockDecision.GetDisplayText(items["block"].Text)!.Contains("blocked answer", StringComparison.Ordinal));
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["missing"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["unknown"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["invalid"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["version-string"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["version-null"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["version-fractional"].AgentMessageDisplayDecision!.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items["version-huge"].AgentMessageDisplayDecision!.Mode);
    }

    [TestMethod]
    public async Task LivePartialAnswerIsShownWithoutCompletingTheTurn()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("item/agentMessage/delta", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            itemId = "fragment",
            delta = "The first result is ready.",
        });
        await Task.Delay(TimeSpan.FromMilliseconds(120));

        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "fragment", type = "agentMessage", text = "The first result is ready.", phase = "partial_answer" },
        });

        await Task.Delay(TimeSpan.FromMilliseconds(120));
        ConversationEvent delta = events.Single(value => value.Kind == ConversationEventKind.AgentMessageDelta);
        Assert.IsTrue(delta.IsAgentMessage);
        Assert.IsNull(delta.PayloadJson, "Raw assistant delta JSON must not survive as a secondary body channel.");
        ConversationEvent partial = events.Single(value => value.Kind == ConversationEventKind.ItemCompleted);
        Assert.AreEqual("The first result is ready.", partial.Text);
        Assert.AreEqual("fragment", partial.ItemId, "The worker must read the completed item's nested item.id.");
        Assert.IsTrue(partial.IsAgentMessage);
        Assert.IsFalse(events.Any(value => value.Kind == ConversationEventKind.TurnCompleted), "Only turn/completed ends a turn.");
    }

    [TestMethod]
    public async Task SupportedHistoryHidesLegacyModeratedAnswer()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex/0.174.0 (Windows; x64)" }),
                "thread/items/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "legacy-answer",
                                type = "agentMessage",
                                text = "legacy visible answer",
                                moderation = new
                                {
                                    moderated = true,
                                    display = new { version = 1, mode = "hide", replacement = new { kind = "wellbeingPromptHelpline" } },
                                },
                            },
                        },
                    },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 50, CancellationToken.None);
        ThreadHistoryItem historyItem = page.Items.Single();

        Assert.AreEqual(CodexFeatureTier.Tier174, service.FeatureTier);
        Assert.AreEqual(AgentMessageDisplayMode.Hide, historyItem.AgentMessageDisplayDecision?.Mode);
        StringAssert.Contains(historyItem.Text!, "https://findahelpline.com");
        Assert.AreEqual(0, historyItem.Parts.Count);
    }

    [TestMethod]
    public async Task McpToolCallHistoryCarriesTheNegotiatedRegistrationScope()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "mcp-env-item",
                type = "mcpToolCall",
                server = "docs",
                tool = "search",
                status = "completed",
                environmentId = "env-a",
                arguments = new { query = "safe" },
                result = (object?)null,
                error = (object?)null,
            },
        });

        ConversationEvent item = events.Single(value => value.Kind == ConversationEventKind.ItemCompleted);
        ArtifactPart part = item.Parts.Single();
        Assert.IsTrue(part.HasRegistrationIdentity);
        Assert.AreEqual("env-a", part.DisplayEnvironmentId);
    }

    [TestMethod]
    public async Task LiveAgentMessageCompletionProjectsModerationDisplayDecisions()
    {
        using JsonDocument hugeVersionDocument = JsonDocument.Parse("999999999999999999999999999999999999999999999999999999999999999999999999");
        JsonElement hugeVersion = hugeVersionDocument.RootElement.Clone();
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
            item = new { id = "started-agent", type = "agentMessage", text = "private started body" },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "hide",
                type = "agentMessage",
                text = "private hidden body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = 1, mode = "hide", replacement = new { kind = "wellbeingPromptHelpline" } },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "block",
                type = "agentMessage",
                text = "private blocked body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = 1, mode = "block", reason = new { kind = "cyber" } },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "invalid",
                type = "agentMessage",
                text = "private invalid body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = 1, mode = "unknown" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "version-string",
                type = "agentMessage",
                text = "private string version body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = "1", mode = "show", trustedContacts = "check" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "version-null",
                type = "agentMessage",
                text = "private null version body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = (object?)null, mode = "show", trustedContacts = "check" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "version-fractional",
                type = "agentMessage",
                text = "private fractional version body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = 1.5, mode = "show", trustedContacts = "check" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "version-huge",
                type = "agentMessage",
                text = "private huge version body",
                moderation = new
                {
                    moderated = true,
                    display = new { version = hugeVersion, mode = "show", trustedContacts = "check" },
                },
            },
        });

        ConversationEvent[] items = events
            .Where(value => value.Kind == ConversationEventKind.ItemCompleted)
            .ToArray();
        Assert.AreEqual(7, items.Length);
        ConversationEvent started = events.Single(value => value.Kind == ConversationEventKind.ItemStarted);
        Assert.AreEqual("started-agent", started.ItemId);
        Assert.IsTrue(started.IsAgentMessage);
        Assert.IsNull(started.PayloadJson);
        Assert.IsFalse(started.Text!.Contains("private started body", StringComparison.Ordinal));
        Assert.IsTrue(items[0].IsAgentMessage);
        Assert.IsNull(items[0].PayloadJson);
        AgentMessageDisplayDecision hiddenDecision = items[0].AgentMessageDisplayDecision
            ?? throw new AssertFailedException("The hidden-item replacement was not projected.");
        Assert.AreEqual(AgentMessageDisplayMode.Hide, hiddenDecision.Mode);
        const string wellbeingReplacement = "If you may be in immediate danger, contact your local emergency services now. You can also reach out to someone you trust. Find a crisis helpline in your country at https://findahelpline.com";
        Assert.AreEqual(wellbeingReplacement, items[0].Text);
        Assert.IsFalse(items[0].Text!.Contains("private hidden body", StringComparison.Ordinal));
        Assert.AreEqual(0, items[0].Parts.Count);
        Assert.AreEqual(wellbeingReplacement, hiddenDecision.GetDisplayText(items[0].Text));
        Assert.IsFalse(hiddenDecision.GetDisplayText(items[0].Text)!.Contains("private hidden body", StringComparison.Ordinal));
        Assert.IsTrue(items[1].IsAgentMessage);
        Assert.AreEqual(AgentMessageDisplayMode.Block, items[1].AgentMessageDisplayDecision?.Mode);
        Assert.IsTrue(items[1].Text!.Contains("blocked by moderation", StringComparison.Ordinal));
        Assert.IsFalse(items[1].Text!.Contains("private blocked body", StringComparison.Ordinal));
        Assert.AreEqual(0, items[1].Parts.Count);
        Assert.IsNull(items[1].PayloadJson);
        Assert.IsFalse(items[1].AgentMessageDisplayDecision!.GetDisplayText(items[1].Text)!.Contains("private blocked body", StringComparison.Ordinal));
        Assert.IsTrue(items[2].IsAgentMessage);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items[2].AgentMessageDisplayDecision?.Mode);
        Assert.IsNull(items[2].PayloadJson);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items[3].AgentMessageDisplayDecision?.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items[4].AgentMessageDisplayDecision?.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items[5].AgentMessageDisplayDecision?.Mode);
        Assert.AreEqual(AgentMessageDisplayMode.Suppress, items[6].AgentMessageDisplayDecision?.Mode);
        Assert.IsTrue(items.All(value => value.Parts.Count == 0), "Restricted assistant events must not retain raw artifact parts.");
        Assert.IsTrue(items.All(value => value.Text is null
            || !value.Text.Contains("private ", StringComparison.Ordinal)), "Restricted assistant events must not retain raw bodies.");
        Assert.IsTrue(items.All(value => value.PayloadJson is null), "No completed agent item may retain a raw payload body.");
    }

    [TestMethod]
    public async Task TurnCompletionDoesNotRetainRawAssistantItemsForDiagnostics()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "diagnostic-thread", preview = "test" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("diagnostic-thread", CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "diagnostic-thread", turn = new { id = "diagnostic-turn" } });
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            completed = value.Kind == ConversationEventKind.TurnCompleted ? value : completed;
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("turn/completed", new
        {
            threadId = "diagnostic-thread",
            turn = new
            {
                id = "diagnostic-turn",
                status = "completed",
                items = new[]
                {
                    new { id = "hidden-agent", type = "agentMessage", text = "private hidden assistant body" },
                },
            },
        });

        Assert.IsNotNull(completed);
        Assert.IsNull(completed.PayloadJson);
        Assert.IsFalse(completed.Text?.Contains("private hidden assistant body", StringComparison.Ordinal) == true);
    }

    [TestMethod]
    public async Task CompletedAgentMessageUsesDisplayLimitAndSignalsLocalTruncation()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };
        string longAnswer = new('a', StreamingBuffer.CommandOutputLimit + 1);

        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "long-answer-thread",
            turnId = "long-answer-turn",
            item = new { id = "long-answer", type = "agentMessage", text = longAnswer },
        });

        Assert.IsNotNull(completed);
        Assert.AreEqual(StreamingBuffer.CommandOutputLimit, System.Text.Encoding.UTF8.GetByteCount(completed.Text!));
        Assert.IsTrue(completed.Truncated);
        Assert.IsFalse(completed.Parts.Single().IsServerTruncated);
        Assert.IsTrue(completed.Parts.Single().IsLocallyTruncated);
    }

    [TestMethod]
    public async Task ListThreadItemsSkipsEntriesFromAnotherTurn()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/items/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { turnId = "turn-1", item = new { id = "item-1", type = "agentMessage", text = "requested turn" } },
                        new { turnId = "turn-2", item = new { id = "item-2", type = "agentMessage", text = "other turn" } },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadItemsPage items = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 50, CancellationToken.None);

        Assert.AreEqual("item-1", items.Items.Single().Id);
        Assert.AreEqual("turn-1", items.Items.Single().TurnId);
    }

    [TestMethod]
    public async Task ListThreadItemsPreservesValidAndMalformedFileEnvironmentSnapshots()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/items/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "with-cwd",
                                type = "agentMessage",
                                text = "answer",
                                fileEnvironment = new
                                {
                                    environmentId = "executor-a",
                                    cwd = "/srv/work/project",
                                    workspaceRoots = new[] { "/srv/work" },
                                },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "one-root",
                                type = "agentMessage",
                                text = "answer",
                                fileEnvironment = new
                                {
                                    environmentId = (string?)null,
                                    cwd = (string?)null,
                                    workspaceRoots = new[] { "/srv/work/project" },
                                },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "multiple-roots",
                                type = "agentMessage",
                                text = "answer",
                                fileEnvironment = new
                                {
                                    environmentId = "executor-a",
                                    cwd = (string?)null,
                                    workspaceRoots = new[] { "/srv/work/project", "/srv/other" },
                                },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "case-equivalent-roots",
                                type = "agentMessage",
                                text = "answer",
                                fileEnvironment = new
                                {
                                    environmentId = "executor-windows",
                                    cwd = (string?)null,
                                    workspaceRoots = new[] { @"C:\Work", @"c:\work" },
                                },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new { id = "malformed", type = "agentMessage", text = "answer", fileEnvironment = "invalid" },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "missing-roots",
                                type = "agentMessage",
                                text = "answer",
                                fileEnvironment = new { environmentId = "executor-a", cwd = "/srv/work/project" },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new { id = "metadata-null", type = "agentMessage", text = "legacy answer", fileEnvironment = (object?)null },
                        },
                        new { turnId = "turn-1", item = new { id = "metadata-absent", type = "agentMessage", text = "legacy answer" } },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 50, CancellationToken.None);
        Dictionary<string, ThreadHistoryItem> items = page.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        MessageFileEnvironment withCwd = items["with-cwd"].FileEnvironment
            ?? throw new AssertFailedException("The valid file environment was not preserved.");
        MessageFileEnvironment oneRoot = items["one-root"].FileEnvironment
            ?? throw new AssertFailedException("The root-only file environment was not preserved.");
        MessageFileEnvironment multipleRoots = items["multiple-roots"].FileEnvironment
            ?? throw new AssertFailedException("The multi-root file environment was not preserved.");
        MessageFileEnvironment caseEquivalentRoots = items["case-equivalent-roots"].FileEnvironment
            ?? throw new AssertFailedException("Case-equivalent Windows roots should be preserved.");
        MessageFileEnvironment malformed = items["malformed"].FileEnvironment
            ?? throw new AssertFailedException("Malformed present metadata must be retained as invalid.");
        MessageFileEnvironment missingRoots = items["missing-roots"].FileEnvironment
            ?? throw new AssertFailedException("Missing workspace roots must be retained as invalid.");

        Assert.IsTrue(withCwd.IsValid);
        Assert.AreEqual("executor-a", withCwd.EnvironmentId);
        Assert.AreEqual("/srv/work/project", withCwd.Cwd);
        CollectionAssert.AreEqual(new[] { "/srv/work" }, withCwd.WorkspaceRoots.ToArray());
        Assert.IsTrue(caseEquivalentRoots.IsValid);
        CollectionAssert.AreEqual(new[] { @"C:\Work" }, caseEquivalentRoots.WorkspaceRoots.ToArray());
        Assert.IsTrue(oneRoot.IsValid, "A root-only snapshot is preserved for the UI's ambiguity check.");
        Assert.IsNull(oneRoot.EnvironmentId);
        Assert.IsTrue(multipleRoots.IsValid, "A structurally valid multi-root snapshot is preserved for the UI's ambiguity check.");
        Assert.IsFalse(malformed.IsValid, "Malformed present metadata must not trigger legacy cwd fallback.");
        Assert.IsFalse(missingRoots.IsValid, "The required workspaceRoots array must be present.");
        Assert.IsNull(items["metadata-null"].FileEnvironment, "A stable null fileEnvironment is equivalent to omitted metadata.");
        Assert.IsNull(items["metadata-absent"].FileEnvironment, "Metadata-free history keeps legacy source-thread resolution.");
    }

    [TestMethod]
    public async Task LiveAgentMessageLifecyclePreservesFileEnvironmentSnapshots()
    {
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
            item = new
            {
                id = "agent-1",
                type = "agentMessage",
                fileEnvironment = new
                {
                    environmentId = "executor-a",
                    cwd = "/srv/work/project",
                    workspaceRoots = new[] { "/srv/work" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "agent-1",
                type = "agentMessage",
                text = "src/File.cs:12",
                fileEnvironment = new
                {
                    environmentId = "executor-b",
                    cwd = "/srv/work/other",
                    workspaceRoots = new[] { "/srv/work" },
                },
            },
        });
        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "agent-null", type = "agentMessage", fileEnvironment = (object?)null },
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new { id = "agent-null", type = "agentMessage", text = "legacy citation", fileEnvironment = (object?)null },
        });

        ConversationEvent started = events.Single(value => value.Kind == ConversationEventKind.ItemStarted
            && string.Equals(value.ItemId, "agent-1", StringComparison.Ordinal));
        ConversationEvent startedNull = events.Single(value => value.Kind == ConversationEventKind.ItemStarted
            && string.Equals(value.ItemId, "agent-null", StringComparison.Ordinal));
        ConversationEvent completed = events.Single(value => value.Kind == ConversationEventKind.ItemCompleted
            && string.Equals(value.ItemId, "agent-1", StringComparison.Ordinal));
        ConversationEvent completedNull = events.Single(value => value.Kind == ConversationEventKind.ItemCompleted
            && string.Equals(value.ItemId, "agent-null", StringComparison.Ordinal));
        Assert.IsTrue(started.IsAgentMessage);
        Assert.AreEqual("executor-a", started.FileEnvironment?.EnvironmentId);
        Assert.AreEqual("executor-b", completed.FileEnvironment?.EnvironmentId);
        Assert.AreEqual("/srv/work/other", completed.FileEnvironment?.Cwd);
        Assert.IsNull(startedNull.FileEnvironment);
        Assert.IsNull(completedNull.FileEnvironment);
    }

    [TestMethod]
    public async Task ReadThreadRejectsMismatchedResponseId()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/read"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "different-thread" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => service.ReadThreadAsync("requested-thread", CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadThreadOmitsOverlongPreviewAndRejectsOverlongResponseId()
    {
        JsonElement response = JsonSerializer.SerializeToElement(new
        {
            thread = new { id = "thread-1", preview = new string('p', 8 * 1024 + 1) },
        });
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/read" ? response : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSummary summary = await service.ReadThreadAsync("thread-1", CancellationToken.None);
        Assert.AreEqual("thread-1", summary.Id);
        Assert.IsNull(summary.Preview);

        response = JsonSerializer.SerializeToElement(new
        {
            thread = new { id = new string('i', 257), preview = "bounded preview" },
        });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => service.ReadThreadAsync("thread-1", CancellationToken.None));
    }

    [TestMethod]
    public async Task ResumeThreadAlwaysExcludesTurns()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.ResumeThreadAsync("thread-1", CancellationToken.None);

        JsonElement parameters = JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == "thread/resume").Parameters);
        Assert.IsTrue(parameters.GetProperty("excludeTurns").GetBoolean());
    }

    [TestMethod]
    public async Task ItemNotificationsProjectTheirTimestamps()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            startedAtMs = 11L,
            item = new { id = "item-1", type = "commandExecution" },
        });

        Assert.IsTrue(events.Any(value => value.ThreadId == "thread-1" && value.StartedAtMs == 11L));
    }

    [TestMethod]
    public async Task ListThreadTurnsProjectsTheTurnError()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/turns/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { id = "turn-1", status = "failed", error = new { message = "raw", codexErrorInfo = "policyCapacityUnavailable" } },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadTurnsPage page = await service.ListThreadTurnsAsync("thread-1", null, 10, CancellationToken.None);

        Assert.AreEqual("policyCapacityUnavailable", page.Turns.Single().ErrorReason);
        Assert.AreEqual(
            $"{LocalizedStrings.Get("Diagnostics.TurnError.PolicyCapacityUnavailable")}\n{LocalizedStrings.Format("Diagnostics.ServerMessage", "raw")}",
            page.Turns.Single().ErrorText);
    }

    [TestMethod]
    public async Task ListThreadTurnsOnlyProjectsActualOrFailedTurnErrors()
    {
        const string secret = "history-turn-secret-value";
        var redactor = new SecretRedactor();
        using IDisposable secretLease = redactor.RegisterSecret(secret);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/turns/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { id = "completed", status = "completed" },
                        new { id = "completed-null", status = "completed", error = (object?)null },
                        new { id = "running", status = "inProgress", error = (object?)null },
                        new { id = "interrupted", status = "interrupted", error = (object?)null },
                        new { id = "interrupted-missing", status = "interrupted" },
                        new { id = "failed", status = "failed", error = (object?)null },
                        new { id = "interrupted-error", status = "interrupted", error = new { message = secret, codexErrorInfo = "futureReason" } },
                        new { id = "completed-error", status = "completed", error = new { message = secret } },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = new CodexSessionService(new ApprovalPolicyEngine(new PathAccessPolicy()), redactor);
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadTurnsPage page = await service.ListThreadTurnsAsync("thread-1", null, 10, CancellationToken.None);
        foreach (string id in new[] { "completed", "completed-null", "running", "interrupted", "interrupted-missing" })
        {
            ThreadTurnSummary turn = page.Turns.Single(value => value.Id == id);
            Assert.IsNull(turn.ErrorReason, id);
            Assert.IsNull(turn.ErrorText, id);
        }

        ThreadTurnSummary failed = page.Turns.Single(value => value.Id == "failed");
        Assert.IsNull(failed.ErrorReason);
        Assert.AreEqual(LocalizedStrings.Get("Diagnostics.TurnError.Unknown"), failed.ErrorText);
        foreach (string id in new[] { "interrupted-error", "completed-error" })
        {
            ThreadTurnSummary turn = page.Turns.Single(value => value.Id == id);
            Assert.IsNull(turn.ErrorReason, id);
            Assert.IsNotNull(turn.ErrorText, id);
            Assert.IsTrue(turn.ErrorText.Contains("[REDACTED]", StringComparison.Ordinal), id);
            Assert.IsFalse(turn.ErrorText.Contains(secret, StringComparison.Ordinal), id);
        }
    }

    [TestMethod]
    public async Task ThreadClosedClearsTheActiveThreadAndPublishesAResumableEvent()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } })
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

        await connection.EmitNotificationAsync("thread/closed", new { threadId = "thread-1" });

        Assert.IsNull(service.ActiveThreadId);
        Assert.IsNull(service.ActiveTurnId);
        ConversationEvent closedEvent = events.Single(value => value.Kind == ConversationEventKind.ThreadClosed);
        Assert.AreEqual("thread-1", closedEvent.ThreadId);
    }

    [TestMethod]
    public async Task ListModelsReturnsModelsAndDefault()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            model = "gpt-5-codex",
                            displayName = "GPT-5 Codex",
                            isDefault = false,
                            defaultReasoningEffort = "high",
                            supportedReasoningEfforts = new[]
                            {
                                new { reasoningEffort = "medium", description = "Balanced" },
                                new { reasoningEffort = "high", description = "Deep" },
                            },
                            defaultServiceTier = "priority",
                            serviceTiers = new[]
                            {
                                new { id = "priority", name = "Priority", description = "Fast queue" },
                            },
                        },
                        new
                        {
                            model = "gpt-5",
                            displayName = "GPT-5",
                            isDefault = true,
                            defaultReasoningEffort = "medium",
                            supportedReasoningEfforts = Array.Empty<object>(),
                            defaultServiceTier = (string?)null,
                            serviceTiers = Array.Empty<object>(),
                        },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(ExpectedModels, result.Models.Select(model => model.Id).ToArray());
        Assert.AreEqual("GPT-5 Codex", result.Models[0].DisplayName);
        Assert.AreEqual("gpt-5", result.DefaultModel);
        Assert.AreEqual("high", result.Models[0].DefaultReasoningEffort);
        Assert.AreEqual(2, result.Models[0].SupportedReasoningEfforts.Count);
        Assert.AreEqual("medium", result.Models[0].SupportedReasoningEfforts[0].Id);
        Assert.AreEqual("priority", result.Models[0].DefaultServiceTier);
        Assert.AreEqual("priority", result.Models[0].ServiceTiers[0].Id);
    }

    [TestMethod]
    public async Task ListModelsDropsMalformedHiddenAndDuplicateModels()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { model = "gpt-5-codex" },
                        new { model = "gpt-5-codex" },
                        new { model = "" },
                        new { model = "bad\rmodel" },
                        new { model = "hidden-model", hidden = true },
                        new { displayName = "No model id" },
                        new { model = "gpt-5" },
                    },
                    defaultModel = "missing",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(ExpectedModels, result.Models.Select(model => model.Id).ToArray());
        Assert.IsNull(result.DefaultModel);
    }

    [TestMethod]
    public async Task ListModelsToleratesUnusedDaybreakAndFutureModelMetadata()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new
                        {
                            model = "gpt-future",
                            displayName = "Future Model",
                            description = "Provider supplied model.",
                            isDefault = true,
                            hidden = false,
                            defaultReasoningEffort = "high",
                            supportedReasoningEfforts = new[] { new { reasoningEffort = "high", description = "Deep" } },
                            availableAccessPrograms = new
                            {
                                cyber = new[] { "daybreakBlue" },
                                daybreakAvailability = "future-enrollment-state",
                            },
                            inputModalities = new[] { "text", "audio" },
                            multiAgentVersion = new { version = "future-runtime", unknownField = true },
                            serviceTiers = new[] { new { id = "priority", name = "Priority", description = "Fast" } },
                        },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        Assert.AreEqual("gpt-future", result.DefaultModel);
        Assert.AreEqual("Future Model", result.Models.Single().DisplayName);
        Assert.AreEqual("high", result.Models.Single().DefaultReasoningEffort);
        Assert.AreEqual("priority", result.Models.Single().ServiceTiers.Single().Id);
    }

    [TestMethod]
    public async Task ListModelsCapturesHiddenDefaultButExcludesItFromVisibleList()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { model = "gpt-5-codex", displayName = "GPT-5 Codex", isDefault = false, hidden = false },
                        new { model = "gpt-5", displayName = "GPT-5", isDefault = false, hidden = false },
                        new
                        {
                            model = "gpt-5.1-codex-max",
                            displayName = "GPT-5.1 Codex Max",
                            isDefault = true,
                            hidden = true,
                            defaultReasoningEffort = "high",
                            supportedReasoningEfforts = new[]
                            {
                                new { reasoningEffort = "high", description = "Deep" },
                            },
                            defaultServiceTier = "standard",
                            serviceTiers = new[] { new { id = "fast", name = "Fast", description = "Lower latency" } },
                        },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(ExpectedModels, result.Models.Select(model => model.Id).ToArray());
        Assert.AreEqual("gpt-5.1-codex-max", result.DefaultModel);
        Assert.AreEqual("gpt-5.1-codex-max", result.DefaultModelInfo!.Id);
        Assert.AreEqual("high", result.DefaultModelInfo.DefaultReasoningEffort);
        Assert.AreEqual("high", result.DefaultModelInfo.SupportedReasoningEfforts.Single().Id);
        Assert.AreEqual("standard", result.DefaultModelInfo.DefaultServiceTier);
        Assert.AreEqual("fast", result.DefaultModelInfo.ServiceTiers[0].Id);
    }

    [TestMethod]
    public async Task ListModelsCapturesTopLevelHiddenDefaultMetadata()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { model = "gpt-5-codex" },
                        new
                        {
                            model = "hidden-default",
                            hidden = true,
                            defaultReasoningEffort = "high",
                            supportedReasoningEfforts = new[]
                            {
                                new { reasoningEffort = "high", description = "Deep" },
                            },
                        },
                    },
                    defaultModel = "hidden-default",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "gpt-5-codex" }, result.Models.Select(model => model.Id).ToArray());
        Assert.AreEqual("hidden-default", result.DefaultModel);
        Assert.IsNotNull(result.DefaultModelInfo);
        Assert.AreEqual("hidden-default", result.DefaultModelInfo.Id);
        Assert.AreEqual("high", result.DefaultModelInfo.DefaultReasoningEffort);
        Assert.AreEqual("high", result.DefaultModelInfo.SupportedReasoningEfforts.Single().Id);
    }

    [TestMethod]
    public async Task ListModelsRequestsHiddenModels()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = (string?)null })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.ListModelsAsync(CancellationToken.None);

        RecordedRequest request = connection.Requests.Single(item => item.Method == "model/list");
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters);
        Assert.IsTrue(parameters.GetProperty("includeHidden").GetBoolean());
    }

    [TestMethod]
    public async Task ModelModalitiesDefaultOnlyWhenPropertyIsOmitted()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { model = "omitted", isDefault = true },
                        new { model = "explicit-empty", inputModalities = Array.Empty<string>() },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "text", "image" }, result.Models.Single(model => model.Id == "omitted").InputModalities.ToArray());
        Assert.AreEqual(0, result.Models.Single(model => model.Id == "explicit-empty").InputModalities.Count);
    }

    [TestMethod]
    public async Task StartTurnRejectsExplicitEmptyModalitiesBeforeDispatch()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[] { new { model = "empty-input", isDefault = true, inputModalities = Array.Empty<string>() } },
                })
                : method == "thread/read"
                    ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", model = "empty-input" } })
                : JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<AttachmentRejectedException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" },
            CancellationToken.None));

        Assert.AreEqual(0, connection.Requests.Count(request => request.Method == "turn/start"));
    }

    [TestMethod]
    public async Task PlanDeltaBatchesAndFinalCompletionSuppressesQueuedAndLateDeltas()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var events = new System.Collections.Concurrent.ConcurrentQueue<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Enqueue(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync("item/plan/delta", new
        {
            threadId = "thread-1", turnId = "turn-1", itemId = "plan-1", delta = "draft "
        });
        await connection.EmitNotificationAsync("item/plan/delta", new
        {
            threadId = "thread-1", turnId = "turn-1", itemId = "plan-1", delta = "text"
        });
        await Task.Delay(TimeSpan.FromMilliseconds(120));
        ConversationEvent delta = events.Single(item => item.Kind == ConversationEventKind.PlanDelta);
        Assert.AreEqual("draft text", delta.PlanDelta?.Text);

        await connection.EmitNotificationAsync("item/plan/delta", new
        {
            threadId = "thread-1", turnId = "turn-1", itemId = "plan-1", delta = "discard me"
        });
        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1", turnId = "turn-1",
            item = new { id = "plan-1", type = "plan", text = "authoritative final" },
        });
        await connection.EmitNotificationAsync("item/plan/delta", new
        {
            threadId = "thread-1", turnId = "turn-1", itemId = "plan-1", delta = "late"
        });
        await Task.Delay(TimeSpan.FromMilliseconds(120));

        ConversationEvent final = events.Last(item => item.Kind == ConversationEventKind.ItemCompleted);
        Assert.AreEqual("authoritative final", final.Text);
        Assert.IsTrue(final.Plan?.IsComplete);
        Assert.AreEqual(1, events.Count(item => item.Kind == ConversationEventKind.PlanDelta));
    }

    [TestMethod]
    public async Task ItemStartedIsEmittedWithoutTranscriptParts()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var events = new System.Collections.Concurrent.ConcurrentQueue<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Enqueue(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync("item/started", new
        {
            threadId = "thread-1", turnId = "turn-1",
            item = new { id = "item-1", type = "commandExecution" },
        });

        ConversationEvent started = events.Single(item => item.Kind == ConversationEventKind.ItemStarted);
        Assert.AreEqual(0, started.Parts.Count);
        Assert.IsNull(started.PayloadJson);
    }

    [TestMethod]
    public async Task ThreadStatusSnapshotAcceptsOnlyCurrentIdleOrBusyState()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var notices = new List<AppServerNotice>();
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Notice is { } notice)
            {
                notices.Add(notice);
            }

            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        long firstGeneration = service.ConnectionGeneration;

        await connection.EmitNotificationAsync("thread/status/changed", new
        {
            threadId = "thread-1", status = new { type = "idle" },
        });
        Assert.IsTrue(service.TryGetThreadStatus("thread-1", firstGeneration, out string idle));
        Assert.AreEqual("idle", idle);

        await connection.EmitNotificationAsync("thread/status/changed", new
        {
            threadId = "thread-1", status = new { type = "active", activeFlags = new[] { "turn" } },
        });
        Assert.IsTrue(service.TryGetThreadStatus("thread-1", firstGeneration, out string busy));
        Assert.AreEqual("busy", busy);

        await connection.EmitNotificationAsync("thread/status/changed", new
        {
            threadId = "thread-1", status = new { type = "notLoaded" },
        });
        Assert.IsFalse(service.TryGetThreadStatus("thread-1", firstGeneration, out _));
        Assert.AreEqual(AppServerNoticeKind.ThreadStatusChanged, notices.Last().Kind);

        await service.InitializeAsync(new RecordingConnection(), Options(), CancellationToken.None);
        Assert.IsFalse(service.TryGetThreadStatus("thread-1", firstGeneration, out _));
        Assert.IsFalse(service.TryGetThreadStatus("thread-1", service.ConnectionGeneration, out _));
    }

    [TestMethod]
    public async Task FileChangeActionResolvesOnlyOwnerBoundLocalPath()
    {
        string root = Path.Combine(Path.GetTempPath(), $"codex-artifact-action-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string localFile = Path.Combine(root, "changed.txt");
        await File.WriteAllTextAsync(localFile, "changed");
        var connection = new RecordingConnection();
        await using var service = CreateService();
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(root), CancellationToken.None);

        await connection.EmitNotificationAsync("item/completed", new
        {
            threadId = "thread-1",
            turnId = "turn-1",
            item = new
            {
                id = "file-change-1",
                type = "fileChange",
                status = "completed",
                changes = new[]
                {
                    new { path = localFile, diff = "+changed", kind = new { type = "update", move_path = (string?)null } },
                },
            },
        });

        ArtifactPart part = completed?.Parts.Single(item => item.Kind == ArtifactPartKind.File)
            ?? throw new AssertFailedException("The completed file change did not produce a typed file part.");
        Assert.IsNotNull(part.ActionId);
        Assert.IsFalse(JsonSerializer.Serialize(completed).Contains(localFile, StringComparison.Ordinal));
        ArtifactActionResult action = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
            ActionId = part.ActionId,
            Action = ArtifactActionKind.Open,
        }, CancellationToken.None);

        Assert.IsTrue(action.Success, action.FailureReason);
        Assert.AreEqual(localFile, action.LocalPath);
        Assert.IsNull(action.PreviewBytes);
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public async Task HistoryProjectsTypedFileAndPlanAndSuppressesOverlappingLateDelta()
    {
        string root = Path.Combine(Path.GetTempPath(), $"codex-history-artifacts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string localFile = Path.Combine(root, "history.txt");
        await File.WriteAllTextAsync(localFile, "history");
        const string artifactCredential = "sk-abcdefghijklmnopqrstuvwxyz0123456789";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/items/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "file-change-1", type = "fileChange", status = "completed",
                                changes = new[] { new { path = localFile, diff = "+history", kind = new { type = artifactCredential, move_path = (string?)null } } },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new { id = "plan-1", type = "plan", text = "final history plan" },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "user-message-1", type = "userMessage",
                                content = new object[]
                                {
                                    new { type = "text", text = "ユーザーからの依頼: " },
                                    new { type = "inputText", text = "旧形式の入力テキスト" },
                                },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "user-message-long-1", type = "userMessage",
                                content = new[] { new { type = "text", text = new string('あ', 22_000) } },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "user-message-empty-prefix-1", type = "userMessage",
                                content = Enumerable.Repeat(new { type = "text", text = string.Empty }, 512)
                                    .Append(new { type = "text", text = "beyond item bound" })
                                    .ToArray(),
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "reasoning-1", type = "reasoning",
                                summary = new[] { "日本語の要約", "Second summary line" },
                                content = new[] { "Private reasoning that must not be displayed" },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "reasoning-empty-summary-1", type = "reasoning",
                                summary = Array.Empty<string>(),
                                content = new[] { "Private reasoning is not a summary" },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "command-1", type = "commandExecution",
                                command = "dotnet build",
                                aggregatedOutput = "Build succeeded. token sk-abcdefghijklmnopqrstuvwxyz0123456789",
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "reasoning-long-1", type = "reasoning",
                                summary = new[] { new string('あ', 22_000) },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "reasoning-boundary-1", type = "reasoning",
                                summary = new[] { "12345", new string('x', 64 * 1024 - 5) },
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "reasoning-empty-prefix-1", type = "reasoning",
                                summary = Enumerable.Repeat(string.Empty, 512).Append("beyond item bound").ToArray(),
                            },
                        },
                        new
                        {
                            turnId = "turn-1",
                            item = new
                            {
                                id = "command-boundary-1", type = "commandExecution",
                                command = "12345",
                                aggregatedOutput = new string('x', 64 * 1024 - 5),
                            },
                        },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(root), CancellationToken.None);

        ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 20, CancellationToken.None);

        ThreadHistoryItem fileItem = page.Items.Single(item => item.Type == "fileChange");
        Assert.IsNotNull(fileItem.Parts.Single().ActionId);
        string serializedFileItem = JsonSerializer.Serialize(fileItem);
        Assert.IsFalse(serializedFileItem.Contains(localFile, StringComparison.Ordinal));
        Assert.IsFalse(serializedFileItem.Contains(artifactCredential, StringComparison.Ordinal));
        StringAssert.Contains(serializedFileItem, "[REDACTED]");
        ThreadHistoryItem userMessageItem = page.Items.Single(item => item.Id == "user-message-1");
        Assert.AreEqual("ユーザーからの依頼: 旧形式の入力テキスト", userMessageItem.Text);
        Assert.AreEqual(userMessageItem.Text, userMessageItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).Text);
        ThreadHistoryItem longUserMessageItem = page.Items.Single(item => item.Id == "user-message-long-1");
        Assert.IsTrue(longUserMessageItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(longUserMessageItem.Text!) <= 64 * 1024);
        ThreadHistoryItem userMessageEmptyPrefixItem = page.Items.Single(item => item.Id == "user-message-empty-prefix-1");
        Assert.AreEqual(string.Empty, userMessageEmptyPrefixItem.Text);
        Assert.AreEqual(string.Empty, userMessageEmptyPrefixItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).Text);
        Assert.IsFalse(userMessageEmptyPrefixItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        ThreadHistoryItem planItem = page.Items.Single(item => item.Type == "plan");
        Assert.IsTrue(planItem.Plan?.IsComplete);
        Assert.AreEqual("final history plan", planItem.Plan?.Explanation);
        ThreadHistoryItem reasoningItem = page.Items.Single(item => item.Id == "reasoning-1");
        Assert.AreEqual($"日本語の要約{Environment.NewLine}Second summary line", reasoningItem.Text);
        Assert.IsFalse(reasoningItem.Text!.Contains("Private reasoning", StringComparison.Ordinal));
        Assert.AreEqual(reasoningItem.Text, reasoningItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).Text);
        ThreadHistoryItem reasoningEmptySummaryItem = page.Items.Single(item => item.Id == "reasoning-empty-summary-1");
        Assert.AreEqual(string.Empty, reasoningEmptySummaryItem.Text);
        Assert.AreEqual(string.Empty, reasoningEmptySummaryItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).Text);
        Assert.IsFalse(reasoningEmptySummaryItem.Text!.Contains("Private reasoning", StringComparison.Ordinal));
        ThreadHistoryItem commandItem = page.Items.Single(item => item.Id == "command-1");
        StringAssert.StartsWith(commandItem.Text!, $"dotnet build{Environment.NewLine}Build succeeded.");
        Assert.IsFalse(commandItem.Text!.Contains("sk-abcdefghijklmnopqrstuvwxyz0123456789", StringComparison.Ordinal));
        StringAssert.Contains(commandItem.Text, "[REDACTED]");
        Assert.AreEqual(commandItem.Text, commandItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).Text);
        ThreadHistoryItem longReasoningItem = page.Items.Single(item => item.Id == "reasoning-long-1");
        Assert.IsTrue(longReasoningItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(longReasoningItem.Text!) <= 64 * 1024);
        ThreadHistoryItem reasoningBoundaryItem = page.Items.Single(item => item.Id == "reasoning-boundary-1");
        Assert.IsTrue(reasoningBoundaryItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(reasoningBoundaryItem.Text!) <= 64 * 1024);
        ThreadHistoryItem reasoningEmptyPrefixItem = page.Items.Single(item => item.Id == "reasoning-empty-prefix-1");
        Assert.IsFalse(reasoningEmptyPrefixItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        Assert.AreEqual(string.Empty, reasoningEmptyPrefixItem.Text);
        ThreadHistoryItem commandBoundaryItem = page.Items.Single(item => item.Id == "command-boundary-1");
        Assert.IsTrue(commandBoundaryItem.Parts.Single(part => part.Kind == ArtifactPartKind.Text).IsLocallyTruncated);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(commandBoundaryItem.Text!) <= 64 * 1024);

        await connection.EmitNotificationAsync("item/plan/delta", new
        {
            threadId = "thread-1", turnId = "turn-1", itemId = "plan-1", delta = "late history overlap",
        });
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "turn/start"));
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public async Task StartTurnForwardsModelAndModeOverridesWhenSet()
    {
        string activeDocument = Path.GetTempFileName();
        string referencedDocument = Path.GetTempFileName();
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "hello",
                Model = "gpt-5",
                ApprovalPolicy = "never",
                ApprovalsReviewer = "user",
                SandboxMode = "readOnly",
                HasEffort = true,
                Effort = "high",
                HasServiceTier = true,
                ServiceTier = "priority",
                CollaborationMode = new CollaborationModeInfo
                {
                    Mode = "plan",
                    Model = "gpt-5",
                    ReasoningEffort = "high",
                    DeveloperInstructions = "Return a plan.",
                },
                IdeContext = new IdeContextInfo
                {
                    ActiveDocumentPath = activeDocument,
                    ReferencedFilePaths = [referencedDocument],
                    SelectionFilePath = activeDocument,
                    SelectionText = "selected text",
                },
            },
            CancellationToken.None);

        RecordedRequest request = connection.Requests.Single(item => item.Method == "turn/start");
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters, WireJsonOptions);
        Assert.AreEqual("gpt-5", parameters.GetProperty("model").GetString());
        Assert.AreEqual("never", parameters.GetProperty("approvalPolicy").GetString());
        Assert.AreEqual("user", parameters.GetProperty("approvalsReviewer").GetString());
        Assert.AreEqual("readOnly", parameters.GetProperty("sandboxPolicy").GetProperty("type").GetString());
        Assert.AreEqual("high", parameters.GetProperty("effort").GetString());
        Assert.IsFalse(parameters.TryGetProperty("personality", out _));
        Assert.AreEqual("priority", parameters.GetProperty("serviceTier").GetString());
        JsonElement collaborationMode = parameters.GetProperty("collaborationMode");
        Assert.AreEqual("plan", collaborationMode.GetProperty("mode").GetString());
        Assert.AreEqual("gpt-5", collaborationMode.GetProperty("settings").GetProperty("model").GetString());
        Assert.AreEqual(
            "high",
            collaborationMode.GetProperty("settings").GetProperty("reasoning_effort").GetString());
        JsonElement[] input = parameters.GetProperty("input").EnumerateArray().ToArray();
        Assert.AreEqual("text", input[0].GetProperty("type").GetString());
        Assert.AreEqual(4, input.Length);
        Assert.AreEqual("mention", input[1].GetProperty("type").GetString());
        Assert.AreEqual(activeDocument, input[1].GetProperty("path").GetString());
        Assert.AreEqual(referencedDocument, input[2].GetProperty("path").GetString());
        StringAssert.Contains(input[3].GetProperty("text").GetString(), "selected text");

        File.Delete(activeDocument);
        File.Delete(referencedDocument);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task StartTurnSendsDefaultCollaborationModeOnlyOnExperimentalConnections(bool experimentalApi, bool expectField)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: experimentalApi), CancellationToken.None);

        await service.StartTurnAsync(DefaultModeTurn("default"), CancellationToken.None);

        RecordedRequest request = connection.Requests.Single(item => item.Method == "turn/start");
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters, WireJsonOptions);
        Assert.AreEqual(expectField, parameters.TryGetProperty("collaborationMode", out JsonElement mode));
        if (expectField)
        {
            Assert.AreEqual("default", mode.GetProperty("mode").GetString());
        }
    }

    [TestMethod]
    public async Task StartTurnRejectsPlanModeWithoutExperimentalApiBeforeDispatch()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.StartTurnAsync(DefaultModeTurn("plan"), CancellationToken.None));

        StringAssert.Contains(error.Message, "Experimental API");
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "turn/start"));
    }

    private static StartTurnRequest DefaultModeTurn(string mode) => new()
    {
        ThreadId = "thread-1",
        Text = "hello",
        Model = "gpt-5",
        ApprovalPolicy = "never",
        ApprovalsReviewer = "user",
        SandboxMode = "readOnly",
        CollaborationMode = new CollaborationModeInfo
        {
            Mode = mode,
            Model = "gpt-5",
        },
    };

    [TestMethod]
    public async Task StartTurnValidatesSkillIdentityAndSendsOnlyStructuredSkillFields()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "skills/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                new
                                {
                                    name = "space.dot",
                                    description = "Run the skill.",
                                    enabled = true,
                                    path = "/repo/.codex/skills/space.dot/SKILL.md",
                                    scope = "repo",
                                },
                            },
                        },
                    },
                }),
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = string.Empty,
                Skill = new SkillInvocationInfo
                {
                    Name = "space.dot",
                    Scope = "repo",
                    Path = "/repo/.codex/skills/space.dot/SKILL.md",
                },
            },
            CancellationToken.None);

        JsonElement parameters = ParametersFor(connection, "turn/start");
        JsonElement[] input = parameters.GetProperty("input").EnumerateArray().ToArray();
        Assert.AreEqual(1, input.Length);
        Assert.AreEqual("skill", input[0].GetProperty("type").GetString());
        Assert.AreEqual("space.dot", input[0].GetProperty("name").GetString());
        Assert.AreEqual("/repo/.codex/skills/space.dot/SKILL.md", input[0].GetProperty("path").GetString());
        Assert.IsFalse(input[0].TryGetProperty("scope", out _));
    }

    [TestMethod]
    public async Task StartTurnDistinguishesOmittedExplicitNullAndValueSettings()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "inherit" },
            CancellationToken.None);
        JsonElement omitted = ParametersFor(connection, "turn/start");
        Assert.IsFalse(omitted.TryGetProperty("effort", out _));
        Assert.IsFalse(omitted.TryGetProperty("serviceTier", out _));

        connection.Requests.Clear();
        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "clear",
                HasEffort = true,
                HasServiceTier = true,
            },
            CancellationToken.None);
        JsonElement cleared = ParametersFor(connection, "turn/start");
        Assert.AreEqual(JsonValueKind.Null, cleared.GetProperty("effort").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, cleared.GetProperty("serviceTier").ValueKind);

        connection.Requests.Clear();
        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "override",
                HasEffort = true,
                Effort = "high",
                HasServiceTier = true,
                ServiceTier = "priority",
            },
            CancellationToken.None);
        JsonElement explicitValues = ParametersFor(connection, "turn/start");
        Assert.AreEqual("high", explicitValues.GetProperty("effort").GetString());
        Assert.AreEqual("priority", explicitValues.GetProperty("serviceTier").GetString());
    }

    [TestMethod]
    public async Task StartTurnBuildsValidatedAttachmentInputsAndDeduplicatesIdeContext()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"codex-attachments-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        string document = Path.Combine(workspace, "notes.md");
        string image = Path.Combine(workspace, "diagram.png");
        await File.WriteAllTextAsync(document, "notes");
        await File.WriteAllBytesAsync(image, [0x89, 0x50, 0x4e, 0x47]);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "inspect",
                Attachments =
                [
                    new AttachmentInfo(image, "image"),
                    new AttachmentInfo(document, "file"),
                    new AttachmentInfo(document, "mention"),
                    new AttachmentInfo(Path.Combine(workspace, ".", "notes.md"), "mention"),
                ],
                IdeContext = new IdeContextInfo
                {
                    ActiveDocumentPath = document,
                    ReferencedFilePaths = [image],
                },
            },
            CancellationToken.None);

        JsonElement parameters = ParametersFor(connection, "turn/start");
        JsonElement[] input = parameters.GetProperty("input").EnumerateArray().ToArray();
        Assert.AreEqual(3, input.Length);
        Assert.AreEqual("localImage", input[1].GetProperty("type").GetString());
        Assert.AreEqual(Path.GetFullPath(image), input[1].GetProperty("path").GetString());
        Assert.AreEqual("mention", input[2].GetProperty("type").GetString());
        Assert.AreEqual(Path.GetFullPath(document), input[2].GetProperty("path").GetString());

        Directory.Delete(workspace, recursive: true);
    }

    [TestMethod]
    public async Task StartTurnAllowsOutsideWorkspaceAttachmentsAndRejectsMoreThanTen()
    {
        string root = Path.Combine(Path.GetTempPath(), $"codex-attachment-policy-{Guid.NewGuid():N}");
        string workspace = Path.Combine(root, "workspace");
        string external = Path.Combine(root, "external");
        string protectedRoot = Path.Combine(root, "protected");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(external);
        Directory.CreateDirectory(protectedRoot);
        string protectedFile = Path.Combine(protectedRoot, "blocked.txt");
        await File.WriteAllTextAsync(protectedFile, "blocked");
        var attachments = new List<AttachmentInfo>();
        for (int index = 0; index < 11; index++)
        {
            string path = Path.Combine(external, $"file-{index}.txt");
            await File.WriteAllTextAsync(path, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            attachments.Add(new AttachmentInfo(path, "mention"));
        }

        var protectedPolicy = new ProtectedDirectoryPolicy([protectedRoot]);
        var pathPolicy = new PathAccessPolicy();
        await using var service = new CodexSessionService(
            new ApprovalPolicyEngine(pathPolicy, protectedPolicy),
            new SecretRedactor(),
            pathPolicy,
            protectedPolicy);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "inspect", Attachments = attachments.Take(10).ToList() },
            CancellationToken.None);
        await Assert.ThrowsExactlyAsync<AttachmentRejectedException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "inspect", Attachments = attachments },
            CancellationToken.None));

        JsonElement[] input = ParametersFor(connection, "turn/start").GetProperty("input").EnumerateArray().ToArray();
        Assert.AreEqual(10, input.Count(item => item.GetProperty("type").GetString() == "mention"));

        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public async Task ProtectedOrMissingAttachmentRejectsTheWholeTurn()
    {
        string root = Path.Combine(Path.GetTempPath(), $"codex-attachment-reject-{Guid.NewGuid():N}");
        string workspace = Path.Combine(root, "workspace");
        string protectedRoot = Path.Combine(root, "protected");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(protectedRoot);
        string readable = Path.Combine(workspace, "readable.txt");
        string protectedFile = Path.Combine(protectedRoot, "blocked.txt");
        string missing = Path.Combine(workspace, "missing.txt");
        await File.WriteAllTextAsync(readable, "ok");
        await File.WriteAllTextAsync(protectedFile, "blocked");
        var protectedPolicy = new ProtectedDirectoryPolicy([protectedRoot]);
        var pathPolicy = new PathAccessPolicy();
        await using var service = new CodexSessionService(
            new ApprovalPolicyEngine(pathPolicy, protectedPolicy),
            new SecretRedactor(),
            pathPolicy,
            protectedPolicy);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);

        try
        {
            foreach ((string path, string name) in new[] { (protectedFile, "blocked.txt"), (missing, "missing.txt") })
            {
                AttachmentRejectedException rejected = await Assert.ThrowsExactlyAsync<AttachmentRejectedException>(() =>
                    service.StartTurnAsync(
                        new StartTurnRequest
                        {
                            ThreadId = "thread-1",
                            Text = "inspect",
                            Attachments = [new AttachmentInfo(readable, "mention"), new AttachmentInfo(path, "mention")],
                        },
                        CancellationToken.None));
                StringAssert.Contains(rejected.Message, name);
                Assert.IsFalse(rejected.Message.Contains(root, StringComparison.OrdinalIgnoreCase));
            }

            Assert.IsFalse(connection.Requests.Any(item => item.Method == "turn/start"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task StartTurnOmitsModelAndModeOverridesWhenUnset()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);

        RecordedRequest request = connection.Requests.Single(item => item.Method == "turn/start");
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters, WireJsonOptions);
        Assert.IsFalse(parameters.TryGetProperty("model", out _));
        Assert.IsFalse(parameters.TryGetProperty("approvalPolicy", out _));
        Assert.IsFalse(parameters.TryGetProperty("approvalsReviewer", out _));
        Assert.IsFalse(parameters.TryGetProperty("sandboxPolicy", out _));
        Assert.IsFalse(parameters.TryGetProperty("permissions", out _));
        Assert.IsFalse(parameters.TryGetProperty("effort", out _));
        Assert.IsFalse(parameters.TryGetProperty("personality", out _));
        Assert.IsFalse(parameters.TryGetProperty("serviceTier", out _));
        Assert.IsFalse(parameters.TryGetProperty("collaborationMode", out _));
    }

    [TestMethod]
    public async Task StartTurnForwardsPermissionProfileWithoutLowLevelOverrides()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello", Permissions = "team-review" },
            CancellationToken.None);

        JsonElement parameters = ParametersFor(connection, "turn/start");
        Assert.AreEqual("team-review", parameters.GetProperty("permissions").GetString());
        Assert.IsFalse(parameters.TryGetProperty("approvalPolicy", out _));
        Assert.IsFalse(parameters.TryGetProperty("approvalsReviewer", out _));
        Assert.IsFalse(parameters.TryGetProperty("sandboxPolicy", out _));
    }

    [TestMethod]
    [DataRow("on-request", "user", "workspaceWrite")]
    [DataRow("on-request", "auto_review", "workspaceWrite")]
    [DataRow("never", "user", "dangerFullAccess")]
    public async Task StartTurnForwardsExactBuiltInApprovalTuple(
        string approvalPolicy,
        string approvalsReviewer,
        string sandboxMode)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(
            new StartTurnRequest
            {
                ThreadId = "thread-1",
                Text = "hello",
                ApprovalPolicy = approvalPolicy,
                ApprovalsReviewer = approvalsReviewer,
                SandboxMode = sandboxMode,
            },
            CancellationToken.None);

        JsonElement parameters = ParametersFor(connection, "turn/start");
        Assert.AreEqual(approvalPolicy, parameters.GetProperty("approvalPolicy").GetString());
        Assert.AreEqual(approvalsReviewer, parameters.GetProperty("approvalsReviewer").GetString());
        Assert.AreEqual(sandboxMode, parameters.GetProperty("sandboxPolicy").GetProperty("type").GetString());
        Assert.IsFalse(parameters.TryGetProperty("permissions", out _));
    }

    [TestMethod]
    public async Task StartTurnRejectsPermissionProfileCombinedWithLowLevelOverrides()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new StartTurnRequest
        {
            ThreadId = "thread-1",
            Text = "hello",
            Permissions = "team-review",
            ApprovalsReviewer = "user",
        };

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => service.StartTurnAsync(request, CancellationToken.None));

        Assert.IsFalse(connection.Requests.Any(item => item.Method == "turn/start"));
    }

    [TestMethod]
    public async Task ListPermissionProfilesUsesCwdAndPaginationAndBoundsUntrustedFields()
    {
        const string longDescription = "This description is intentionally longer than the display boundary. ";
        var connection = new RecordingConnection
        {
            Handler = (method, parameters) => method == "permissionProfile/list"
                ? PermissionProfilePage(parameters, longDescription)
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        string cwd = Path.GetTempPath();
        await service.InitializeAsync(connection, Options(cwd, experimentalApi: true), CancellationToken.None);

        ListPermissionProfilesResult result = await service.ListPermissionProfilesAsync(CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.IsFalse(result.IsTruncated);
        Assert.AreEqual(3, result.Profiles.Count);
        CollectionAssert.AreEqual(
            new[] { "review", "custom", ":workspace" },
            result.Profiles.Select(profile => profile.Id).ToArray());
        Assert.IsTrue(result.Profiles[0].Allowed);
        Assert.IsFalse(result.Profiles[1].Allowed);
        Assert.IsTrue(result.Profiles[0].Description!.Length <= 512);
        Assert.IsFalse(result.Profiles[0].Description!.Any(char.IsControl));

        RecordedRequest[] requests = connection.Requests
            .Where(item => item.Method == "permissionProfile/list")
            .ToArray();
        Assert.AreEqual(2, requests.Length);
        JsonElement first = JsonSerializer.SerializeToElement(requests[0].Parameters, WireJsonOptions);
        JsonElement second = JsonSerializer.SerializeToElement(requests[1].Parameters, WireJsonOptions);
        Assert.AreEqual(cwd, first.GetProperty("cwd").GetString());
        Assert.AreEqual(100, first.GetProperty("limit").GetInt32());
        // permissionProfile/list is an allowlisted read: its 15-second budget is one deadline shared
        // by every overload retry, so each send receives only the remaining time.
        Assert.IsTrue(requests[0].Timeout <= TimeSpan.FromSeconds(15));
        Assert.IsTrue(requests[0].Timeout > TimeSpan.FromSeconds(14));
        Assert.IsFalse(first.TryGetProperty("cursor", out _));
        Assert.AreEqual("page-2", second.GetProperty("cursor").GetString());
    }

    [TestMethod]
    public async Task ListPermissionProfilesStopsAtPageLimitAndHonorsCancellation()
    {
        int page = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "permissionProfile/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = $"profile-{page}", allowed = true } },
                    nextCursor = $"page-{++page}",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ListPermissionProfilesResult result = await service.ListPermissionProfilesAsync(CancellationToken.None);

        Assert.IsTrue(result.IsTruncated);
        Assert.AreEqual(10, connection.Requests.Count(item => item.Method == "permissionProfile/list"));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => service.ListPermissionProfilesAsync(canceled.Token));
    }

    [TestMethod]
    public async Task ListPermissionProfilesDoesNotProbeWhenExperimentalApiIsDisabled()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: false), CancellationToken.None);

        ListPermissionProfilesResult result = await service.ListPermissionProfilesAsync(CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "permissionProfile/list"));
    }

    [TestMethod]
    public async Task ListSkills_ReturnsSkillsAndErrorsFromEveryEntry()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = new object[]
                            {
                                new { message = "SKILL.md front matter is not valid YAML.", path = "/repo/.codex/skills/broken/SKILL.md" },
                            },
                            skills = new object[]
                            {
                                new
                                {
                                    name = "review-diff",
                                    description = "Review the current diff.",
                                    enabled = true,
                                    path = "/repo/.codex/skills/review-diff/SKILL.md",
                                    scope = "repo",
                                },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.IsFalse(result.IsTruncated);
        Assert.AreEqual(1, result.Skills.Count);
        Assert.AreEqual("review-diff", result.Skills[0].Name);
        Assert.AreEqual("repo", result.Skills[0].Scope);
        Assert.AreEqual("/repo/.codex/skills/review-diff/SKILL.md", result.Skills[0].Path);
        Assert.IsTrue(result.Skills[0].Enabled);
        Assert.AreEqual("/repo", result.Skills[0].Cwd);
        Assert.AreEqual(1, result.Errors.Count);
        Assert.AreEqual("SKILL.md front matter is not valid YAML.", result.Errors[0].Message);
        Assert.AreEqual("/repo/.codex/skills/broken/SKILL.md", result.Errors[0].Path);
        Assert.AreEqual("/repo", result.Errors[0].Cwd);

        JsonElement parameters = ParametersFor(connection, "skills/list");
        Assert.AreEqual(0, parameters.GetProperty("cwds").GetArrayLength());
        Assert.IsFalse(parameters.GetProperty("forceReload").GetBoolean());
    }

    [TestMethod]
    public async Task ListSkills_ReturnsEmptyWhenDataPropertyMissing()
    {
        // Matches the Fake app-server's catch-all response (`_ => new { }`) for an unhandled
        // method: no "data" property at all. A naive result.GetProperty("data") would throw
        // KeyNotFoundException here instead of degrading gracefully.
        var connection = new RecordingConnection
        {
            Handler = (method, _) => JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(0, result.Skills.Count);
        Assert.AreEqual(0, result.Errors.Count);
    }

    [TestMethod]
    public async Task ListSkills_DropsSkillsMissingRequiredFields()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                // Missing "path" — required by SkillMetadata, must be dropped.
                                new { name = "no-path", description = "d", enabled = true, scope = "repo" },
                                // Missing "scope" — required by SkillMetadata, must be dropped.
                                new { name = "no-scope", description = "d", enabled = true, path = "/repo/.codex/skills/no-scope/SKILL.md" },
                                // Complete entry — must survive.
                                new { name = "complete", description = "d", enabled = true, path = "/repo/.codex/skills/complete/SKILL.md", scope = "repo" },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.AreEqual(1, result.Skills.Count);
        Assert.AreEqual("complete", result.Skills[0].Name);
    }

    [TestMethod]
    public async Task ListSkills_KeepsLegacyAppPathStringsAsOpaqueIdentifiers()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                new { name = "relative", description = "d", enabled = true, path = "relative/path", scope = "repo" },
                                new { name = "rooted", description = "d", enabled = true, path = "/repo/.codex/skills/rooted/SKILL.md", scope = "repo" },
                                new { name = "control", description = "d", enabled = true, path = "badpath", scope = "repo" },
                                new { name = "empty", description = "d", enabled = true, path = "", scope = "repo" },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        // The schema types skill paths as LegacyAppPathString: a non-absolute value is a valid catalog
        // identifier and is kept verbatim, while empty or control-character values are still dropped.
        CollectionAssert.AreEqual(new[] { "relative", "rooted" }, result.Skills.Select(skill => skill.Name).ToArray());
        CollectionAssert.AreEqual(
            new[] { "relative/path", "/repo/.codex/skills/rooted/SKILL.md" },
            result.Skills.Select(skill => skill.Path).ToArray());
    }

    [TestMethod]
    public async Task ListSkills_NormalizesErrorPathLikeSkillPath()
    {
        // SkillLoadError.Path uses the same opaque-identifier validation as SkillInfo.Path.
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = new object[]
                            {
                                new { message = "relative path error", path = "relative/SKILL.md" },
                                new { message = "rooted path error", path = "/repo/.codex/skills/broken/SKILL.md" },
                                new { message = "control path error", path = "badSKILL.md" },
                            },
                            skills = Array.Empty<object>(),
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.HasCount(3, result.Errors);
        Assert.AreEqual("relative/SKILL.md", result.Errors[0].Path);
        Assert.AreEqual("/repo/.codex/skills/broken/SKILL.md", result.Errors[1].Path);
        Assert.IsNull(result.Errors[2].Path);
    }

    [TestMethod]
    public async Task ListSkills_PreservesLongCwdInsteadOfTruncatingToNull()
    {
        // cwd is a filesystem path, so it must be capped at MaxSkillPathLength (1024) like other
        // path fields, not the shorter MaxSkillTextLength (512) used for prose descriptions --
        // otherwise a long-but-valid working directory would be silently dropped to null.
        string longCwd = "/" + string.Join('/', Enumerable.Repeat("segment", 80));
        Assert.IsTrue(longCwd.Length > 512 && longCwd.Length <= 1024);
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = longCwd,
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                new { name = "review-diff", description = "d", enabled = true, path = "/repo/.codex/skills/review-diff", scope = "repo" },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.AreEqual(longCwd, result.Skills[0].Cwd);
    }

    [TestMethod]
    public async Task ListSkills_RedactsSecretsInDescriptionAndErrorMessage()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            cwd = "/repo",
                            errors = new object[]
                            {
                                new { message = "Failed with token=secret-value", path = "/repo/.codex/skills/broken/SKILL.md" },
                            },
                            skills = new object[]
                            {
                                new
                                {
                                    name = "leaky",
                                    description = "Uses api_key=secret-value internally.",
                                    enabled = true,
                                    path = "/repo/.codex/skills/leaky/SKILL.md",
                                    scope = "repo",
                                },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        StringAssert.Contains(result.Skills[0].Description, "[REDACTED]");
        StringAssert.DoesNotMatch(result.Skills[0].Description, new System.Text.RegularExpressions.Regex("secret-value"));
        StringAssert.Contains(result.Errors[0].Message, "[REDACTED]");
    }

    [TestMethod]
    public async Task ListSkills_TruncatesBeyondMaximumSkillCount()
    {
        object[] skills = Enumerable.Range(0, 205)
            .Select(index => (object)new
            {
                name = $"skill-{index}",
                description = "d",
                enabled = true,
                path = $"/repo/.codex/skills/skill-{index}",
                scope = "repo",
            })
            .ToArray();
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[] { new { cwd = "/repo", errors = Array.Empty<object>(), skills } },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.AreEqual(200, result.Skills.Count);
        Assert.IsTrue(result.IsTruncated);
    }

    [TestMethod]
    public async Task ListSkills_StopsScanningEntriesOnceBothCapsAreReached()
    {
        // skills/list is untrusted and unbounded: once one entry alone fills both the skill and
        // error caps, a second entry must not be scanned at all (not just capped) so a
        // pathological response with a huge "data" array cannot force unbounded per-entry work.
        object[] fillerSkills = Enumerable.Range(0, 200)
            .Select(index => (object)new
            {
                name = $"skill-{index}",
                description = "d",
                enabled = true,
                path = $"/repo/.codex/skills/skill-{index}",
                scope = "repo",
            })
            .ToArray();
        object[] fillerErrors = Enumerable.Range(0, 50)
            .Select(index => (object)new { message = $"error-{index}", path = "/repo/.codex/skills/broken/SKILL.md" })
            .ToArray();
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "skills/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { cwd = "/repo-a", errors = fillerErrors, skills = fillerSkills },
                        new
                        {
                            cwd = "/repo-b",
                            errors = Array.Empty<object>(),
                            skills = new object[]
                            {
                                new { name = "should-not-appear", description = "d", enabled = true, path = "/repo-b/.codex/skills/should-not-appear/SKILL.md", scope = "repo" },
                            },
                        },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListSkillsResult result = await service.ListSkillsAsync(forceReload: false, CancellationToken.None);

        Assert.AreEqual(200, result.Skills.Count);
        Assert.AreEqual(50, result.Errors.Count);
        Assert.IsTrue(result.IsTruncated);
        Assert.IsFalse(result.Skills.Any(skill => skill.Name == "should-not-appear"));
    }

    [TestMethod]
    public async Task ThreadResponsesAndSettingsNotificationTrackEffectiveApprovalState()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/start"
                ? JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-1" },
                    activePermissionProfile = new { id = "review" },
                    approvalPolicy = "on-request",
                    approvalsReviewer = "auto_review",
                    sandbox = new { type = "workspaceWrite" },
                    effort = "medium",
                    serviceTier = "standard",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSummary thread = await service.StartThreadAsync(CancellationToken.None);

        Assert.IsFalse(ParametersFor(connection, "thread/start").TryGetProperty("personality", out _));
        Assert.AreEqual("review", thread.EffectiveApprovalState!.ActivePermissionProfile);
        Assert.AreEqual("auto_review", service.EffectiveApprovalState!.ApprovalsReviewer);
        Assert.AreEqual("medium", thread.EffectiveReasoningEffort);
        Assert.AreEqual("standard", thread.EffectiveServiceTier);
        var changed = new TaskCompletionSource<EffectiveApprovalState>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EffectiveApprovalStateChanged += (value, _) =>
        {
            changed.TrySetResult(value);
            return Task.CompletedTask;
        };
        await connection.EmitNotificationAsync(
            "thread/settings/updated",
            new
            {
                threadId = "thread-1",
                threadSettings = new
                {
                    activePermissionProfile = new { id = ":workspace" },
                    approvalPolicy = "never",
                    approvalsReviewer = "user",
                    sandboxPolicy = new { type = "dangerFullAccess" },
                    effort = "high",
                    serviceTier = "fast",
                },
            });

        EffectiveApprovalState updated = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(":workspace", updated.ActivePermissionProfile);
        Assert.AreEqual("never", updated.ApprovalPolicy);
        Assert.AreEqual("user", updated.ApprovalsReviewer);
        Assert.AreEqual("dangerFullAccess", updated.SandboxMode);
        Assert.AreEqual("high", service.EffectiveReasoningEffort);
        Assert.AreEqual("fast", service.EffectiveServiceTier);

        await connection.EmitNotificationAsync(
            "thread/settings/updated",
            new
            {
                threadId = "stale-thread",
                threadSettings = new
                {
                    activePermissionProfile = new { id = "stale" },
                    approvalPolicy = "never",
                    approvalsReviewer = "user",
                    sandboxPolicy = new { type = "readOnly" },
                },
            });
        Assert.AreSame(updated, service.EffectiveApprovalState);
    }

    [TestMethod]
    public async Task TurnStartObserverFailureDoesNotDiscardAcceptedTurnResponse()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/start" => JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-observer-failure" },
                    approvalPolicy = "on-request",
                    approvalsReviewer = "auto_review",
                    sandbox = new { type = "workspaceWrite" },
                }),
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-observer-failure" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);
        service.EffectiveApprovalStateChanged += (state, _) => state.IsDispatchFence
            ? Task.FromException(new InvalidOperationException("Observer failed."))
            : Task.CompletedTask;

        string turnId = await service.StartTurnAsync(new StartTurnRequest
        {
            ThreadId = "thread-observer-failure",
            Text = "continue after observer failure",
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "user",
            SandboxMode = "workspaceWrite",
        }, CancellationToken.None);

        Assert.AreEqual("turn-observer-failure", turnId);
        Assert.AreEqual("turn-observer-failure", service.ActiveTurnId);
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "turn/start"));
    }

    [TestMethod]
    public async Task ExplicitTurnApprovalOverrideInvalidatesWorkerCacheAtDispatchBoundary()
    {
        var turnRequestSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                if (method == "thread/start")
                {
                    return JsonSerializer.SerializeToElement(new
                    {
                        thread = new { id = "thread-override" },
                        approvalPolicy = "on-request",
                        approvalsReviewer = "auto_review",
                        sandbox = new { type = "workspaceWrite" },
                    });
                }

                if (method == "turn/start")
                {
                    turnRequestSent.TrySetResult(true);
                    return JsonSerializer.SerializeToElement(new { turn = new { id = "turn-override" } });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        ThreadSummary thread = await service.StartThreadAsync(CancellationToken.None);
        EffectiveApprovalState prior = thread.EffectiveApprovalState!;
        var invalidated = new TaskCompletionSource<EffectiveApprovalState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObserver = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EffectiveApprovalStateChanged += async (state, cancellationToken) =>
        {
            if (state.IsDispatchFence)
            {
                invalidated.TrySetResult(state);
                await releaseObserver.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        };

        Task<string> startTurn = service.StartTurnAsync(new StartTurnRequest
        {
            ThreadId = "thread-override",
            Text = "change reviewer",
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "user",
            SandboxMode = "workspaceWrite",
        }, CancellationToken.None);

        EffectiveApprovalState fence = await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await turnRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(startTurn.IsCompleted,
            "The Worker must start the upstream request before awaiting a status observer.");
        releaseObserver.TrySetResult(true);
#pragma warning disable VSTHRD003 // This task is intentionally observed after releasing the blocked status observer.
        string turnId = await startTurn;
#pragma warning restore VSTHRD003
        Assert.AreEqual("turn-override", turnId);
        Assert.IsFalse(fence.IsConfirmed);
        Assert.IsTrue(fence.IsDispatchFence);
        Assert.IsTrue(fence.Revision > prior.Revision);
        Assert.IsFalse(service.EffectiveApprovalState!.IsConfirmed,
            "Review and other permission-sensitive flows must not reuse the old confirmed cache.");

        var updatedTask = new TaskCompletionSource<EffectiveApprovalState>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EffectiveApprovalStateChanged += (state, _) =>
        {
            if (state.IsConfirmed && !state.IsDispatchFence)
            {
                updatedTask.TrySetResult(state);
            }

            return Task.CompletedTask;
        };
        await connection.EmitNotificationAsync("thread/settings/updated", new
        {
            threadId = "thread-override",
            threadSettings = new
            {
                cwd = Environment.CurrentDirectory,
                approvalPolicy = "on-request",
                approvalsReviewer = "user",
                sandbox = new
                {
                    type = "workspaceWrite",
                    networkAccess = true,
                    excludeSlashTmp = false,
                    excludeTmpdirEnvVar = false,
                    writableRoots = new[] { Environment.CurrentDirectory },
                },
            },
        });

        EffectiveApprovalState updated = await updatedTask.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(updated.Revision > fence.Revision);
        Assert.AreEqual("user", updated.ApprovalsReviewer);
        Assert.IsFalse(updated.IsDispatchFence);
    }

    [TestMethod]
    public async Task ResumeAndForkResponsesReplaceEffectiveApprovalState()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/resume" => EffectiveThreadResponse("thread-resumed", "resume-profile", "auto_review"),
                "thread/fork" => EffectiveThreadResponse("thread-forked", "fork-profile", "user"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSummary resumed = await service.ResumeThreadAsync("thread-resumed", CancellationToken.None);
        ForkThreadResult forked = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = "thread-resumed" },
            CancellationToken.None);

        Assert.IsFalse(ParametersFor(connection, "thread/resume").TryGetProperty("personality", out _));
        Assert.AreEqual("resume-profile", resumed.EffectiveApprovalState!.ActivePermissionProfile);
        Assert.AreEqual("auto_review", resumed.EffectiveApprovalState.ApprovalsReviewer);
        Assert.AreEqual("high", resumed.EffectiveReasoningEffort);
        Assert.AreEqual("fast", resumed.EffectiveServiceTier);
        Assert.AreEqual("fork-profile", forked.Thread!.EffectiveApprovalState!.ActivePermissionProfile);
        Assert.AreEqual("user", service.EffectiveApprovalState!.ApprovalsReviewer);
    }

    [TestMethod]
    public async Task LinkedForkUsesPaginatedHistoryAndAttachedThreadFilterForRemoteExperimentalServer()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "parent" } }),
                "thread/fork" => JsonSerializer.SerializeToElement(new { thread = new { id = "child" } }),
                "thread/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { id = "child", preview = "child preview" } },
                    nextCursor = "next-page",
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        WorkerOptions remoteOptions = Options(experimentalApi: true);
        remoteOptions.RemoteEndpoint = "https://app-server.invalid";
        remoteOptions.LocalRoot = Path.GetTempPath();
        remoteOptions.ServerRoot = "/workspace";
        await service.InitializeAsync(connection, remoteOptions, CancellationToken.None);

        ThreadSummary parent = await service.StartThreadAsync(CancellationToken.None);
        ForkThreadResult created = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = parent.Id, CreateLinkedFork = true },
            CancellationToken.None);
        ForkThreadResult related = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = parent.Id, ListLinkedForks = true, Cursor = "page-2" },
            CancellationToken.None);

        Assert.AreEqual("paginated", ParametersFor(connection, "thread/start").GetProperty("historyMode").GetString());
        JsonElement forkParameters = ParametersFor(connection, "thread/fork");
        Assert.IsTrue(forkParameters.GetProperty("attachToSource").GetBoolean());
        Assert.IsTrue(forkParameters.GetProperty("excludeTurns").GetBoolean());
        JsonElement listParameters = ParametersFor(connection, "thread/list");
        Assert.AreEqual("parent", listParameters.GetProperty("attachedToThreadId").GetString());
        Assert.AreEqual("page-2", listParameters.GetProperty("cursor").GetString());
        Assert.IsFalse(listParameters.TryGetProperty("sourceKinds", out _), "The relation query must not apply an intersecting source-kind filter.");
        Assert.AreEqual("parent", created.Thread!.LinkedParentThreadId);
        Assert.AreEqual("parent", related.RelatedThreads.Single().LinkedParentThreadId);
        Assert.AreEqual("next-page", related.NextCursor);
    }

    [TestMethod]
    public async Task LinkedForkRequestsAreNotSentWhenExperimentalApiIsDisabled()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ForkThreadResult created = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = "parent", CreateLinkedFork = true },
            CancellationToken.None);
        ForkThreadResult related = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = "parent", ListLinkedForks = true },
            CancellationToken.None);

        Assert.IsFalse(created.IsSupported);
        Assert.IsFalse(related.IsSupported);
        Assert.IsFalse(connection.Requests.Any(item => item.Method is "thread/fork" or "thread/list"));
    }

    private static JsonElement EffectiveThreadResponse(string threadId, string profileId, string reviewer)
        => JsonSerializer.SerializeToElement(new
        {
            thread = new
            {
                id = threadId,
                settings = new { reasoningEffort = "high", serviceTier = "fast" },
            },
            activePermissionProfile = new { id = profileId },
            approvalPolicy = "on-request",
            approvalsReviewer = reviewer,
            sandbox = new { type = "workspaceWrite" },
        });

    private static JsonElement PermissionProfilePage(object? parameters, string longDescription)
    {
        JsonElement value = JsonSerializer.SerializeToElement(parameters, WireJsonOptions);
        string? cursor = value.TryGetProperty("cursor", out JsonElement cursorValue)
            ? cursorValue.GetString()
            : null;
        return cursor is null
            ? JsonSerializer.SerializeToElement(new
            {
                data = new object[]
                {
                    new { id = "review", description = string.Concat(Enumerable.Repeat(longDescription, 12)) + "\u001b", allowed = true },
                    new { id = "custom", description = "A legal raw profile id that is namespaced by the UI.", allowed = false },
                    new { id = new string('x', 257), description = "too long", allowed = true },
                },
                nextCursor = "page-2",
            })
            : JsonSerializer.SerializeToElement(new
            {
                data = new[]
                {
                    new { id = "review", description = "duplicate", allowed = false },
                    new { id = ":workspace", description = "built-in profile", allowed = true },
                },
                nextCursor = (string?)null,
            });
    }

    [TestMethod]
    public async Task SlashOperationsUseTypedAppServerMethodsAndParameters()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "review/start" => JsonSerializer.SerializeToElement(new
                {
                    reviewThreadId = "thread-review",
                    turn = new { id = "turn-review" },
                }),
                "thread/fork" => JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-fork", preview = "forked" },
                }),
                "thread/goal/get" or "thread/goal/set" => JsonSerializer.SerializeToElement(new
                {
                    goal = new
                    {
                        threadId = "thread-1",
                        objective = "Ship typed slash commands",
                        status = "active",
                        tokenBudget = 1000L,
                        tokensUsed = 10L,
                        timeUsedSeconds = 5L,
                        createdAt = 1L,
                        updatedAt = 2L,
                    },
                }),
                "thread/goal/clear" => JsonSerializer.SerializeToElement(new { cleared = true }),
                "mcpServerStatus/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new
                        {
                            name = "docs",
                            authStatus = "oAuth",
                            tools = new Dictionary<string, object>
                            {
                                ["search"] = new { description = "Search" },
                            },
                            resources = Array.Empty<object>(),
                            resourceTemplates = Array.Empty<object>(),
                            serverInfo = new { title = "Documentation" },
                        },
                    },
                    nextCursor = (string?)null,
                }),
                "feedback/upload" => JsonSerializer.SerializeToElement(new { threadId = "thread-1" }),
                "account/rateLimits/read" => JsonSerializer.SerializeToElement(new
                {
                    rateLimits = new
                    {
                        limitId = "codex",
                        limitName = "Codex",
                        planType = "plus",
                        primary = new { usedPercent = 20, resetsAt = 100L, windowDurationMins = 300L },
                        secondary = (object?)null,
                        credits = new { hasCredits = true, unlimited = false, balance = "10" },
                    },
                    rateLimitsByLimitId = (object?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        CompactThreadResult compact = await service.CompactThreadAsync(
            new CompactThreadRequest { ThreadId = "thread-1" },
            CancellationToken.None);
        StartReviewResult review = await service.StartReviewAsync(
            new StartReviewRequest
            {
                ThreadId = "thread-1",
                Placement = ReviewPlacement.CurrentThread,
                Target = new ReviewTarget { Kind = ReviewTargetKind.BaseBranch, Value = "main" },
            },
            CancellationToken.None);
        ForkThreadResult fork = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = "thread-1" },
            CancellationToken.None);
        ThreadGoalResult goal = await service.GetThreadGoalAsync("thread-1", CancellationToken.None);
        await service.SetThreadGoalAsync(
            new SetThreadGoalRequest
            {
                ThreadId = "thread-1",
                Objective = "Ship typed slash commands",
                Status = ThreadGoalStatus.Active,
                TokenBudget = 1000,
            },
            CancellationToken.None);
        ThreadGoalResult cleared = await service.ClearThreadGoalAsync("thread-1", CancellationToken.None);
        McpServerListResult mcp = await service.ListMcpServersAsync(new ListMcpServersRequest { ThreadId = "thread-1" }, CancellationToken.None);
        UploadFeedbackResult feedback = await service.UploadFeedbackAsync(
            new UploadFeedbackRequest
            {
                Classification = "bug",
                Reason = "Something failed.",
                IncludeLogs = false,
                ThreadId = "thread-1",
            },
            CancellationToken.None);
        RateLimitsResult rateLimits = await service.GetRateLimitsAsync(null, CancellationToken.None);

        Assert.IsTrue(compact.IsSupported);
        Assert.AreEqual("thread-review", review.ReviewThreadId);
        Assert.AreEqual("turn-review", review.TurnId);
        Assert.AreEqual("thread-fork", fork.Thread?.Id);
        Assert.AreEqual("Ship typed slash commands", goal.Goal?.Objective);
        Assert.IsTrue(cleared.Cleared);
        Assert.AreEqual("docs", mcp.Servers[0].Name);
        Assert.AreEqual("search", mcp.Servers[0].ToolNames[0]);
        Assert.AreEqual("thread-1", feedback.ThreadId);
        Assert.AreEqual(20, rateLimits.RateLimits?.Primary?.UsedPercent);

        CollectionAssert.AreEqual(
            new[]
            {
                "initialize",
                "account/gatewayOAuth/read",
                "thread/compact/start",
                "review/start",
                "thread/fork",
                "thread/goal/get",
                "thread/goal/set",
                "thread/goal/clear",
                "mcpServerStatus/list",
                "feedback/upload",
                "account/rateLimits/read",
            },
            connection.Requests.Where(item => item.Method != "configRequirements/read").Select(item => item.Method).ToArray());
        JsonElement reviewParameters = ParametersFor(connection, "review/start");
        Assert.AreEqual("inline", reviewParameters.GetProperty("delivery").GetString());
        Assert.AreEqual("baseBranch", reviewParameters.GetProperty("target").GetProperty("type").GetString());
        Assert.AreEqual("main", reviewParameters.GetProperty("target").GetProperty("branch").GetString());
        JsonElement goalParameters = ParametersFor(connection, "thread/goal/set");
        Assert.AreEqual("active", goalParameters.GetProperty("status").GetString());
        Assert.AreEqual(1000L, goalParameters.GetProperty("tokenBudget").GetInt64());
        Assert.AreEqual("user", goalParameters.GetProperty("origin").GetString(), "User goal edits carry explicit user provenance.");
        Assert.AreEqual("user", ParametersFor(connection, "thread/goal/clear").GetProperty("origin").GetString());
        JsonElement mcpParameters = ParametersFor(connection, "mcpServerStatus/list");
        Assert.AreEqual("toolsAndAuthOnly", mcpParameters.GetProperty("detail").GetString());
        JsonElement feedbackParameters = ParametersFor(connection, "feedback/upload");
        Assert.IsFalse(feedbackParameters.GetProperty("includeLogs").GetBoolean());
    }

    private static StartReviewRequest NewThreadReview(string threadId = "thread-source")
        => new()
        {
            ThreadId = threadId,
            Placement = ReviewPlacement.NewThread,
            Target = new ReviewTarget { Kind = ReviewTargetKind.UncommittedChanges },
        };

    private static StartReviewRequest InlineReviewRequest(string threadId = "thread-1")
        => new()
        {
            ThreadId = threadId,
            Placement = ReviewPlacement.CurrentThread,
            Target = new ReviewTarget { Kind = ReviewTargetKind.BaseBranch, Value = "main" },
        };

    private static JsonElement ReviewThreadResponse(
        string threadId,
        string sandbox = "readOnly",
        string approval = "on-request",
        string? reviewer = null,
        string? profile = null,
        bool networkAccess = false)
        => JsonSerializer.SerializeToElement(new
        {
            thread = new { id = threadId, preview = string.Empty, createdAt = 1L, updatedAt = 1L },
            model = "gpt-test",
            approvalsReviewer = reviewer,
            activePermissionProfile = profile,
            approvalPolicy = approval,
            sandbox = new { type = sandbox, networkAccess },
        });

    private static async Task<CodexSessionService> StartSourceThreadForReviewAsync(RecordingConnection connection, JsonElement newThread, bool experimentalApi = false)
    {
        int starts = 0;
        Func<string, object?, JsonElement> inner = connection.Handler;
        connection.Handler = (method, parameters) =>
        {
            if (method == "thread/start")
            {
                starts++;
                return starts == 1 ? ReviewThreadResponse("thread-source") : newThread;
            }

            return inner(method, parameters);
        };
        CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: experimentalApi), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);
        return service;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task StartReviewNewThread_UsesPaginatedHistoryOnlyWithExperimental(bool experimentalApi)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "review/start"
                ? JsonSerializer.SerializeToElement(new { reviewThreadId = "thread-review", turn = new { id = "turn-review" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(connection, ReviewThreadResponse("thread-review"), experimentalApi);

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.Started, result.Outcome);
        JsonElement[] starts = connection.Requests
            .Where(item => item.Method == "thread/start")
            .Select(item => JsonSerializer.SerializeToElement(item.Parameters, WireJsonOptions))
            .ToArray();
        Assert.AreEqual(2, starts.Length);
        foreach (JsonElement start in starts)
        {
            Assert.AreEqual(
                experimentalApi,
                start.TryGetProperty("historyMode", out JsonElement mode) && mode.GetString() == "paginated",
                "The review conversation uses the same history storage as an ordinary new conversation.");
        }
    }

    [TestMethod]
    public async Task StartReviewNewThreadRefreshesDefaultOAuthAfterAProviderScopedRead()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "review/start"
                ? JsonSerializer.SerializeToElement(new { reviewThreadId = "thread-review", turn = new { id = "turn-review" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        connection.GatewayOAuthReadHandler = (parameters, _) =>
        {
            JsonElement request = JsonSerializer.SerializeToElement(parameters);
            bool isAzure = request.ValueKind == JsonValueKind.Object
                && request.TryGetProperty("modelProvider", out JsonElement provider)
                && provider.GetString() == "azure";
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                providerId = isAzure ? "azure" : "openai",
                providerName = isAzure ? "Azure" : "OpenAI",
                required = false,
                status = (string?)null,
            }));
        };
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(
            connection,
            ReviewThreadResponse("thread-review"));
        _ = await service.ReadGatewayOAuthAsync("azure", CancellationToken.None);

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.Started, result.Outcome);
        JsonElement lastOAuthParameters = JsonSerializer.SerializeToElement(
            connection.Requests.Last(request => request.Method == "account/gatewayOAuth/read").Parameters,
            WireJsonOptions);
        Assert.IsFalse(lastOAuthParameters.TryGetProperty("modelProvider", out _), "The review thread uses the default provider's authorization state.");
        Assert.AreEqual(2, connection.Requests.Count(request => request.Method == "thread/start"));
    }

    [TestMethod]
    public async Task StartReviewNewThread_InheritsSettingsAndMovesActiveThreadOnlyAfterStart()
    {
        string? activeDuringReviewStart = null;
        CodexSessionService? session = null;
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                if (method == "review/start")
                {
                    activeDuringReviewStart = session!.ActiveThreadId;
                    return JsonSerializer.SerializeToElement(new { reviewThreadId = "thread-review", turn = new { id = "turn-review" } });
                }

                return JsonSerializer.SerializeToElement(new { });
            },
        };
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(connection, ReviewThreadResponse("thread-review"));
        session = service;

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.Started, result.Outcome);
        Assert.AreEqual("thread-review", result.CreatedThread?.Id);
        Assert.AreEqual("thread-source", activeDuringReviewStart);
        Assert.AreEqual("thread-review", service.ActiveThreadId);
        Assert.AreEqual("turn-review", service.ActiveTurnId);
        JsonElement start = JsonSerializer.SerializeToElement(
            connection.Requests.Last(item => item.Method == "thread/start").Parameters,
            WireJsonOptions);
        Assert.AreEqual("on-request", start.GetProperty("approvalPolicy").GetString());
        Assert.AreEqual("read-only", start.GetProperty("sandbox").GetString());
        JsonElement review = ParametersFor(connection, "review/start");
        Assert.AreEqual("thread-review", review.GetProperty("threadId").GetString());
        Assert.AreEqual("inline", review.GetProperty("delivery").GetString());
    }

    [TestMethod]
    public async Task StartReviewNewThread_UnmappableSandbox_CreatesNothing()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/start"
                ? ReviewThreadResponse("thread-source", sandbox: "externalSandbox")
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);
        int startsBefore = connection.Requests.Count(item => item.Method == "thread/start");

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.NotCreated, result.Outcome);
        Assert.AreEqual(startsBefore, connection.Requests.Count(item => item.Method == "thread/start"));
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "review/start"));
        Assert.AreEqual("thread-source", service.ActiveThreadId);
    }

    [TestMethod]
    [DataRow("dangerFullAccess", null, null, false)]
    [DataRow("readOnly", "auto_review", null, false)]
    [DataRow("readOnly", null, "unexpected-profile", false)]
    [DataRow("readOnly", null, "", false)]
    [DataRow("readOnly", null, null, true)]
    public async Task StartReviewNewThread_DifferentReportedPermissions_DoNotStartReview(
        string sandbox, string? reviewer, string? profile, bool networkAccess)
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(
            connection,
            ReviewThreadResponse("thread-review", sandbox: sandbox, reviewer: reviewer, profile: profile, networkAccess: networkAccess));

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.CreatedNotStarted, result.Outcome);
        Assert.AreEqual("thread-review", result.CreatedThread?.Id);
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "review/start"));
        Assert.AreEqual("thread-source", service.ActiveThreadId);
    }

    [TestMethod]
    public async Task StartReviewNewThread_ReviewRejected_KeepsConversationAndSelection()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "review/start"
                ? throw new JsonRpcRemoteException(-32000, "rejected")
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(connection, ReviewThreadResponse("thread-review"));

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.CreatedNotStarted, result.Outcome);
        Assert.AreEqual("thread-review", result.CreatedThread?.Id);
        Assert.AreEqual("thread-source", service.ActiveThreadId);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "review/start"));
    }

    [TestMethod]
    public async Task StartReviewNewThread_Disconnect_IsUnknownAndNotResent()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "review/start"
                ? throw new JsonRpcConnectionClosedException("closed")
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(connection, ReviewThreadResponse("thread-review"));

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview(), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.Unknown, result.Outcome);
        Assert.AreEqual("thread-source", service.ActiveThreadId);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "review/start"));
    }

    [TestMethod]
    public async Task StartReviewNewThread_NotActiveSource_CreatesNothing()
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(connection, ReviewThreadResponse("thread-review"));

        StartReviewResult result = await service.StartReviewAsync(NewThreadReview("thread-other"), CancellationToken.None);

        Assert.AreEqual(ReviewStartOutcome.NotCreated, result.Outcome);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/start"));
    }

    [TestMethod]
    public async Task ReadThreadMemory_IsUnavailableWhenExperimentalApiIsDisabled()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = CreateService();
        WorkerOptions options = Options();
        options.ExperimentalApi = false;
        await service.InitializeAsync(connection, options, CancellationToken.None);

        ThreadMemoryResult result = await service.ReadThreadMemoryAsync("thread-1", CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "thread/memory/read"));
    }

    [TestMethod]
    public async Task ReadThreadMemory_RequiresTheJoinedThread()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        WorkerOptions options = Options();
        options.ExperimentalApi = true;
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, options, CancellationToken.None);

        ThreadMemoryResult result = await service.ReadThreadMemoryAsync("thread-1", CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.IsFalse(connection.Requests.Any(item => item.Method == "thread/memory/read"));
    }

    [TestMethod]
    public async Task ReadThreadMemory_ReturnsSummaryForJoinedThread()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/start" => ReviewThreadResponse("thread-memory"),
                "thread/memory/read" => JsonSerializer.SerializeToElement(new { summary = "Stored memory." }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        WorkerOptions options = Options();
        options.ExperimentalApi = true;
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, options, CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);

        ThreadMemoryResult result = await service.ReadThreadMemoryAsync("thread-memory", CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual("thread-memory", result.ThreadId);
        Assert.AreEqual("Stored memory.", result.Summary);
        Assert.AreEqual("thread-memory", ParametersFor(connection, "thread/memory/read").GetProperty("threadId").GetString());
    }

    [TestMethod]
    public async Task ReadThreadMemory_NullSummaryStaysUnavailableWithoutGuessing()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/start" => ReviewThreadResponse("thread-memory"),
                "thread/memory/read" => JsonSerializer.SerializeToElement(new { summary = (string?)null }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        WorkerOptions options = Options();
        options.ExperimentalApi = true;
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, options, CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);

        ThreadMemoryResult result = await service.ReadThreadMemoryAsync("thread-memory", CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.IsNull(result.Summary);
    }

    [TestMethod]
    public async Task LinkedForkRefusalReportsTheServerReasonWithoutCreatingAThread()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "parent" } }),
                "thread/fork" => throw new JsonRpcRemoteException(-32600, "linked forks require persistent thread storage"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        ThreadSummary parent = await service.StartThreadAsync(CancellationToken.None);

        ForkThreadResult created = await service.ForkThreadAsync(
            new ForkThreadRequest { ThreadId = parent.Id, CreateLinkedFork = true },
            CancellationToken.None);

        Assert.IsNull(created.Thread);
        StringAssert.Contains(created.UnavailableReason, "refused the linked fork");
        StringAssert.Contains(created.UnavailableReason, "persistent thread storage");
        Assert.AreEqual("parent", service.ActiveThreadId);
    }

    [TestMethod]
    public async Task WorkspaceRequestsAreNotSentWhenExperimentalApiIsDisabled()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "account/read" => JsonSerializer.SerializeToElement(new
                {
                    account = new { type = "chatgpt", email = "a@example.test", planType = "team" },
                    workspaceRouting = new { chatgptAccountId = "workspace-a" },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        AccountStatus status = await service.GetAccountStatusAsync(CancellationToken.None);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.ListWorkspacesAsync(CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.SwitchWorkspaceAsync(
                new SwitchWorkspaceRequest { SessionId = "session-1", AccountId = "workspace-b", UserConfirmed = true },
                CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.CancelWorkspaceLoginAsync("login-1", CancellationToken.None));

        Assert.AreEqual(AccountState.SignedIn, status.State);
        Assert.IsNull(status.WorkspaceName);
        Assert.IsFalse(connection.Requests.Any(item => item.Method is "accountSession/list" or "accountSession/switch" or "account/login/cancel"));
    }

    [TestMethod]
    public async Task SameEmailAndPlanInAnotherWorkspaceRetiresTheOwner()
    {
        string workspaceId = "workspace-a";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "account/read" => JsonSerializer.SerializeToElement(new
                {
                    account = new { type = "chatgpt", email = "a@example.test", planType = "team" },
                    workspaceRouting = new { chatgptAccountId = workspaceId },
                }),
                "accountSession/list" => WorkspaceSessions(workspaceId),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        long ownerGeneration = service.OwnerGeneration;

        AccountStatus first = await service.GetAccountStatusAsync(CancellationToken.None);
        workspaceId = "workspace-b";
        AccountStatus second = await service.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedIn, first.State);
        Assert.AreEqual(AccountState.Unavailable, second.State);
        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsFalse(service.InvalidatedByOwnerAction);
        Assert.AreNotEqual(ownerGeneration, service.OwnerGeneration);
    }

    [TestMethod]
    public async Task ConfirmedWorkspaceSwitchRetiresTheOwnerAsAnOwnerAction()
    {
        string selected = "workspace-a";
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                switch (method)
                {
                    case "initialize":
                        return JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" });
                    case "thread/start":
                        return JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } });
                    case "accountSession/switch":
                        selected = "workspace-b";
                        return WorkspaceSessions(selected);
                    case "accountSession/list":
                        return WorkspaceSessions(selected);
                    default:
                        return JsonSerializer.SerializeToElement(new { });
                }
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        await service.StartThreadAsync(CancellationToken.None);
        long ownerGeneration = service.OwnerGeneration;

        SwitchWorkspaceResult result = await service.SwitchWorkspaceAsync(
            new SwitchWorkspaceRequest { SessionId = "session-1", AccountId = "workspace-b", UserConfirmed = true },
            CancellationToken.None);

        Assert.AreEqual(WorkspaceSwitchState.Switched, result.State);
        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsTrue(service.InvalidatedByOwnerAction);
        Assert.IsNull(service.ActiveThreadId);
        Assert.AreNotEqual(ownerGeneration, service.OwnerGeneration);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "accountSession/switch"));
    }

    [TestMethod]
    public async Task ConcurrentWorkspaceSwitchesSendAtMostOneSwitch()
    {
        using var listEntered = new ManualResetEventSlim();
        using var releaseList = new ManualResetEventSlim();
        int listCalls = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                switch (method)
                {
                    case "initialize":
                        return JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" });
                    case "accountSession/list":
                        if (Interlocked.Increment(ref listCalls) == 1)
                        {
                            listEntered.Set();
                            releaseList.Wait(TimeSpan.FromSeconds(10));
                        }

                        return WorkspaceSessions("workspace-a");
                    case "accountSession/switch":
                        return WorkspaceSessions("workspace-b");
                    default:
                        return JsonSerializer.SerializeToElement(new { });
                }
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        var request = new SwitchWorkspaceRequest { SessionId = "session-1", AccountId = "workspace-b", UserConfirmed = true };

        Task<SwitchWorkspaceResult> first = Task.Run(() => service.SwitchWorkspaceAsync(request, CancellationToken.None));
        Assert.IsTrue(listEntered.Wait(TimeSpan.FromSeconds(10)), "The first switch reaches its workspace check.");
        SwitchWorkspaceResult second = await Task.Run(() => service.SwitchWorkspaceAsync(request, CancellationToken.None));
        releaseList.Set();
        await first;

        Assert.AreEqual(WorkspaceSwitchState.Failed, second.State);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "accountSession/switch"));
    }

    private static JsonElement WorkspaceSessions(string selectedWorkspaceAccountId)
        => JsonSerializer.SerializeToElement(new
        {
            activeSessionId = "session-1",
            sessions = new[]
            {
                new
                {
                    sessionId = "session-1",
                    selectedWorkspaceAccountId,
                    workspaces = new[]
                    {
                        new { accountId = "workspace-a", name = "Team A" },
                        new { accountId = "workspace-b", name = "Team B" },
                    },
                },
            },
        });

    [TestMethod]
    public async Task GetThreadUsage_ReadsMicrosAndKeepsNullUnknown()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/usage/read"
                ? JsonSerializer.SerializeToElement(new
                {
                    summary = new { },
                    threadUsage = new { nativeUsageUsdMicros = 2_500_000L, estimatedUsageUsdMicros = (long?)null, estimatedUsageCreditsMicros = 0L },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadUsageResult result = await service.GetThreadUsageAsync("thread-1", CancellationToken.None);

        Assert.AreEqual(2_500_000L, result.NativeUsageUsdMicros);
        Assert.IsNull(result.EstimatedUsageUsdMicros);
        Assert.AreEqual(0L, result.EstimatedUsageCreditsMicros);
        Assert.AreEqual("thread-1", ParametersFor(connection, "account/usage/read").GetProperty("threadId").GetString());
    }

    [TestMethod]
    public async Task ListThreads_SendsFixedFolderArray()
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.ListThreadsAsync("cursor", [@"C:\repo", @"C:\repo-wt"], CancellationToken.None);

        JsonElement parameters = ParametersFor(connection, "thread/list");
        Assert.AreEqual(2, parameters.GetProperty("cwd").GetArrayLength());
        Assert.AreEqual("cursor", parameters.GetProperty("cursor").GetString());
    }

    [TestMethod]
    public async Task NetworkDiagnostics_RedactsOutputAndUsesNetworkOnlyArguments()
    {
        IReadOnlyList<string>? arguments = null;
        var connection = new RecordingConnection();
        await using CodexSessionService service = CreateService();
        service.NetworkDiagnosticsRun = (_, args, _, timeout, _) =>
        {
            arguments = args;
            Assert.IsTrue(timeout > TimeSpan.Zero);
            return Task.FromResult(new BoundedProcessResult(
                0,
                "token sk-abcdefghijklmnopqrstuvwxyz0123456789 HTTP 403: <body>private challenge content</body>",
                string.Empty,
                TimedOut: false));
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        NetworkDiagnosticsResult result = await service.RunNetworkDiagnosticsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "doctor", "--network-only", "--no-color", "--ascii" }, arguments!.ToArray());
        Assert.IsFalse(result.Output.Contains("sk-abcdefghijklmnopqrstuvwxyz0123456789", StringComparison.Ordinal));
        StringAssert.Contains(result.Output, "[HTML response omitted]");
        Assert.IsFalse(result.Output.Contains("private challenge content", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NetworkDiagnostics_BoundsOutput()
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = CreateService();
        service.NetworkDiagnosticsRun = (_, _, _, _, _) =>
            Task.FromResult(new BoundedProcessResult(0, new string('x', 40_000), string.Empty, TimedOut: false));
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        NetworkDiagnosticsResult result = await service.RunNetworkDiagnosticsAsync(CancellationToken.None);

        Assert.IsTrue(result.Output.Length <= CodexErrorClassifier.MaximumDiagnosticReportCharacters);
        Assert.EndsWith(CodexErrorClassifier.DiagnosticReportTruncated, result.Output);
    }

    [TestMethod]
    public async Task NetworkDiagnostics_KeepsLineBreaksAndOmitsMultiLineHtmlBodies()
    {
        var connection = new RecordingConnection();
        await using CodexSessionService service = CreateService();
        service.NetworkDiagnosticsRun = (_, _, _, _, _) =>
            Task.FromResult(new BoundedProcessResult(
                1,
                "DNS: ok\r\nHTTPS chatgpt.com: ok\nProxy: HTTP 403 <html>\n<script>challenge()</script>\n</html>\nWebSocket: failed",
                "warning: retry",
                TimedOut: false));
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        NetworkDiagnosticsResult result = await service.RunNetworkDiagnosticsAsync(CancellationToken.None);

        Assert.AreEqual(
            "DNS: ok\nHTTPS chatgpt.com: ok\nProxy: HTTP 403 [HTML response omitted]\nWebSocket: failed\nwarning: retry",
            result.Output);
    }

    [TestMethod]
    public void DiagnosticReport_NeverExceedsTheLimitAndReportsUnterminatedHtml()
    {
        int limit = CodexErrorClassifier.MaximumDiagnosticReportCharacters;
        for (int firstLength = limit - 30; firstLength <= limit; firstLength++)
        {
            string report = CodexErrorClassifier.FormatDiagnosticReport(new string('a', firstLength) + "\nnext line");
            Assert.IsTrue(report.Length <= limit, $"A first line of {firstLength} characters produced {report.Length}.");
        }

        string unterminated = CodexErrorClassifier.FormatDiagnosticReport("DNS: ok\nProxy: <html>\n<p>challenge\nWebSocket: failed");
        Assert.AreEqual("DNS: ok\nProxy: [HTML response omitted]\n" + CodexErrorClassifier.UnterminatedHtmlOmitted, unterminated);

        for (int prefixLength = limit - 120; prefixLength <= limit; prefixLength++)
        {
            string report = CodexErrorClassifier.FormatDiagnosticReport(new string('a', prefixLength) + "\nProxy: <html>\nbody");
            Assert.IsTrue(report.Length <= limit, $"A prefix of {prefixLength} characters before unterminated HTML produced {report.Length}.");
        }
    }

    [TestMethod]
    public void DiagnosticReport_KeepsTextAfterSameLineHtmlResponse()
    {
        string report = CodexErrorClassifier.FormatDiagnosticReport(
            "Proxy: HTTP 403 <html><body>challenge</body></html> WebSocket: failed <html>x</html> done");

        Assert.AreEqual(
            "Proxy: HTTP 403 [HTML response omitted] WebSocket: failed [HTML response omitted] done",
            report);
    }

    [TestMethod]
    public void GitWorktreeScope_ParsesPorcelainAndSkipsBareAndPrunable()
    {
        const string Porcelain = "worktree C:/repo\nHEAD 1\nbranch refs/heads/main\n\nworktree C:/bare\nbare\n\nworktree C:/gone\nprunable gitdir file\n\nworktree C:/repo-wt\nHEAD 2\ndetached\n";

        CollectionAssert.AreEqual(new[] { "C:/repo", "C:/repo-wt" }, GitWorktreeScope.ParseWorktreeRoots(Porcelain).ToArray());
    }

    [TestMethod]
    public void GitWorktreeScope_AppliesSubfolderAndKeepsSessionSpellingAndRemovesDuplicates()
    {
        string working = Path.Combine(Path.GetTempPath(), "Repo", "src", "app");
        string root = Path.Combine(Path.GetTempPath(), "Repo");
        string other = Path.Combine(Path.GetTempPath(), "repo-wt");

        IReadOnlyList<string> paths = GitWorktreeScope.BuildPaths(working, "src/app/", [root, root + Path.DirectorySeparatorChar, other]);

        Assert.AreEqual(2, paths.Count);
        Assert.AreEqual(working, paths[0]);
        Assert.AreEqual(Path.GetFullPath(Path.Combine(other, "src", "app")), paths[1], ignoreCase: true);
    }

    [TestMethod]
    public async Task GitWorktreeScope_OutsideGit_OffersNothing()
    {
        var scope = new GitWorktreeScope((_, _, _, _, _) => Task.FromResult(new BoundedProcessResult(128, string.Empty, "not a git repository", TimedOut: false)));

        Assert.AreEqual(0, (await scope.ResolveAsync(Path.GetTempPath(), CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task BoundedProcessRunner_KillsOnTimeout()
    {
        BoundedProcessResult result = await BoundedProcessRunner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"],
            Path.GetTempPath(),
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.IsTrue(result.TimedOut);
        Assert.IsNull(result.ExitCode);
    }

    [TestMethod]
    public async Task BoundedProcessRunner_CapturesGitStatusLargerThanPreviousLimit()
    {
        BoundedProcessResult result = await BoundedProcessRunner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-Command", "$text = 'x' * 300000; [Console]::Write($text)"],
            Path.GetTempPath(),
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(300000, result.StandardOutput.Length);
        Assert.IsFalse(result.StandardOutputTruncated);
    }

    [TestMethod]
    public async Task BoundedProcessRunner_ReportsWhenOutputExceedsItsCaptureLimit()
    {
        BoundedProcessResult result = await BoundedProcessRunner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-Command", "$text = 'x' * 5000000; [Console]::Write($text)"],
            Path.GetTempPath(),
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(4 * 1024 * 1024, result.StandardOutput.Length);
        Assert.IsTrue(result.StandardOutputTruncated);
    }

    [TestMethod]
    public async Task GetRateLimitsAsync_MissingUsedPercent_RemainsUnknown()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/rateLimits/read"
                ? JsonSerializer.SerializeToElement(new
                {
                    rateLimits = new
                    {
                        limitId = "codex",
                        primary = new { resetsAt = 1_800_000_000L, windowDurationMins = 300L },
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        RateLimitsResult result = await service.GetRateLimitsAsync(null, CancellationToken.None);

        Assert.IsNull(result.RateLimits?.Primary?.UsedPercent);
        Assert.AreEqual(1_800_000_000L, result.RateLimits?.Primary?.ResetsAt);
        Assert.AreEqual(300L, result.RateLimits?.Primary?.WindowDurationMinutes);
    }

    [TestMethod]
    public async Task GetRateLimitsAsync_SendsThreadAndPreservesIndividualSpendWireValues()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/rateLimits/read"
                ? JsonSerializer.SerializeToElement(new
                {
                    usageUnavailable = false,
                    rateLimits = new
                    {
                        limitId = "azure",
                        individualLimit = new
                        {
                            unit = "usd",
                            used = "12345678901234567890.123456789",
                            limit = "unlimited",
                            remainingPercent = 75,
                            resetsAt = 1_800_000_000L,
                        },
                        spendControlReached = true,
                    },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        connection.GatewayOAuthReadHandler = (parameters, _) =>
        {
            JsonElement request = JsonSerializer.SerializeToElement(parameters);
            bool isAzure = request.ValueKind == JsonValueKind.Object
                && request.TryGetProperty("modelProvider", out JsonElement provider)
                && provider.GetString() == "azure";
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                providerId = isAzure ? "azure" : "openai",
                providerName = isAzure ? "Azure" : "OpenAI",
                required = false,
                status = (string?)null,
            }));
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        RateLimitsResult result = await service.GetRateLimitsAsync("thread-42", CancellationToken.None, "azure");
        JsonElement parameters = ParametersFor(connection, "account/rateLimits/read");

        Assert.AreEqual("thread-42", parameters.GetProperty("threadId").GetString());
        JsonElement oauthParameters = JsonSerializer.SerializeToElement(connection.Requests.Last(request => request.Method == "account/gatewayOAuth/read").Parameters, WireJsonOptions);
        Assert.AreEqual("azure", oauthParameters.GetProperty("modelProvider").GetString());
        Assert.IsFalse(result.UsageUnavailable);
        Assert.AreEqual("12345678901234567890.123456789", result.RateLimits?.IndividualLimit?.Used);
        Assert.AreEqual("unlimited", result.RateLimits?.IndividualLimit?.Limit);
        Assert.AreEqual("usd", result.RateLimits?.IndividualLimit?.Unit);
        Assert.AreEqual(75, result.RateLimits?.IndividualLimit?.RemainingPercent);
        Assert.AreEqual(1_800_000_000L, result.RateLimits?.IndividualLimit?.ResetsAt);
        Assert.AreEqual(true, result.RateLimits?.SpendControlReached);
    }

    [TestMethod]
    public async Task GetRateLimitsAsync_UnavailableProviderIsReportedWithoutRawErrorText()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/rateLimits/read"
                ? JsonSerializer.SerializeToElement(new { usageUnavailable = true, error = "private endpoint details" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        RateLimitsResult result = await service.GetRateLimitsAsync("thread-42", CancellationToken.None);

        Assert.IsTrue(result.UsageUnavailable);
        Assert.IsNull(result.UnavailableReason);
    }

    [TestMethod]
    public async Task GetRateLimitsAsync_MalformedProviderEntriesAreIgnoredSafely()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/rateLimits/read"
                ? JsonSerializer.SerializeToElement(new
                {
                    rateLimits = 42,
                    rateLimitsByLimitId = new { bedrock = false },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        RateLimitsResult result = await service.GetRateLimitsAsync("thread-42", CancellationToken.None);

        Assert.IsNull(result.RateLimits);
        Assert.AreEqual(1, result.RateLimitsByLimitId.Count);
        Assert.IsNull(result.RateLimitsByLimitId["bedrock"].Primary);
        Assert.IsNull(result.RateLimitsByLimitId["bedrock"].IndividualLimit);
    }

    [TestMethod]
    public async Task NonIdempotentSlashOperationIsNotRetried()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "feedback/upload"
                ? throw new JsonRpcRemoteException(-32001, "overloaded")
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.UploadFeedbackAsync(
            new UploadFeedbackRequest { Classification = "bug" },
            CancellationToken.None));

        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "feedback/upload"));
    }

    [TestMethod]
    public async Task CompactionReviewAndGoalNotificationsUseDedicatedEvents()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var conversationEvents = new List<ConversationEvent>();
        var compactionEvents = new List<ContextCompactionEvent>();
        var reviewEvents = new List<ReviewModeEvent>();
        var goalEvents = new List<ThreadGoalEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            conversationEvents.Add(value);
            return Task.CompletedTask;
        };
        service.ContextCompacted += (value, _) =>
        {
            compactionEvents.Add(value);
            return Task.CompletedTask;
        };
        service.ReviewModeChanged += (value, _) =>
        {
            reviewEvents.Add(value);
            return Task.CompletedTask;
        };
        service.ThreadGoalChanged += (value, _) =>
        {
            goalEvents.Add(value);
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync(
            "item/completed",
            new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new { id = "compact-1", type = "contextCompaction" },
            });
        await connection.EmitNotificationAsync(
            "item/completed",
            new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "review-1",
                    type = "enteredReviewMode",
                    review = "Review token=secret-value",
                },
            });
        await connection.EmitNotificationAsync(
            "thread/goal/updated",
            new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                goal = new
                {
                    threadId = "thread-1",
                    objective = "Do not expose password=secret-value",
                    status = "active",
                    tokenBudget = (long?)null,
                    tokensUsed = 0L,
                    timeUsedSeconds = 0L,
                    createdAt = 1L,
                    updatedAt = 2L,
                },
            });

        Assert.AreEqual(
            0,
            conversationEvents.Count,
            string.Join(" | ", conversationEvents.Select(item => $"{item.Kind}:{item.Text}")));
        Assert.AreEqual(1, compactionEvents.Count);
        Assert.IsTrue(compactionEvents[0].IsCompleted);
        Assert.AreEqual(1, reviewEvents.Count);
        Assert.AreEqual(ReviewModeChangeKind.Entered, reviewEvents[0].ChangeKind);
        StringAssert.Contains(reviewEvents[0].Review, "[REDACTED]");
        Assert.AreEqual(1, goalEvents.Count);
        StringAssert.Contains(goalEvents[0].Goal?.Objective, "[REDACTED]");
    }

    [TestMethod]
    public async Task SteerRejectsStaleExpectedTurn()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);

        bool threw = false;
        try
        {
            await service.SteerTurnAsync(
                new SteerTurnRequest { ThreadId = "thread-1", ExpectedTurnId = "stale", Text = "more" },
                CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Assert.IsTrue(threw, "Expected InvalidOperationException for stale turn.");
    }

    [TestMethod]
    public async Task AccountReadMapsSignedOutAndSignedInWithoutPersonalInformation()
    {
        // A different account on the same owner is an owner boundary, so each state uses its own owner.
        async Task<AccountStatus> ReadAsync(bool signedIn)
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method == "account/read"
                    ? signedIn
                        ? JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email = "secret@example.com", planType = "plus" } })
                        : JsonSerializer.SerializeToElement(new { account = (object?)null, requiresOpenaiAuth = true })
                    : JsonSerializer.SerializeToElement(new { }),
            };
            await using var service = CreateService();
            await service.InitializeAsync(connection, Options(), CancellationToken.None);
            return await service.GetAccountStatusAsync(CancellationToken.None);
        }

        AccountStatus signedOut = await ReadAsync(signedIn: false);
        AccountStatus signedInStatus = await ReadAsync(signedIn: true);

        Assert.AreEqual(AccountState.SignedOut, signedOut.State);
        Assert.AreEqual(AccountState.SignedIn, signedInStatus.State);
        Assert.AreEqual("plus", signedInStatus.PlanType);
    }

    [TestMethod]
    public async Task AccountReadAllowsMissingPlanAndUnknownFields()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/read"
                ? JsonSerializer.SerializeToElement(new { account = new { type = "future", unknown = 42 } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        AccountStatus status = await service.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedIn, status.State);
        Assert.IsNull(status.PlanType);
    }

    [TestMethod]
    public async Task InterruptLogsRequestAcknowledgementAndTimeUntilTheTurnEnds()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        TextWriter originalError = Console.Error;
        using var log = new StringWriter();
        Console.SetError(log);
        try
        {
            await service.InterruptTurnAsync(
                new InterruptTurnRequest { ThreadId = "thread-1", TurnId = "turn-1" },
                CancellationToken.None);
            await connection.EmitNotificationAsync(
                "turn/completed",
                new { threadId = "thread-1", turn = new { id = "turn-1", status = "interrupted" } });

            // A later completion of a turn nobody asked to stop is not reported as interrupted.
            await connection.EmitNotificationAsync(
                "turn/completed",
                new { threadId = "thread-1", turn = new { id = "turn-2", status = "completed" } });
        }
        finally
        {
            Console.SetError(originalError);
        }

        RecordedRequest interrupt = connection.Requests.Single(request => request.Method == "turn/interrupt");
        Assert.AreEqual("turn-1", JsonSerializer.SerializeToElement(interrupt.Parameters).GetProperty("turnId").GetString());
        string text = log.ToString();
        StringAssert.Contains(text, "turn/interrupt requested thread=thread-1 turn=turn-1");
        StringAssert.Contains(text, "turn/interrupt acknowledged turn=turn-1 elapsedMs=");
        StringAssert.Contains(text, "turn completed after interrupt request turn=turn-1 status=interrupted elapsedMs=");
        Assert.IsFalse(text.Contains("turn=turn-2", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AccountReadAcceptsPlanTypeAddedInContract0159()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/read"
                ? JsonSerializer.SerializeToElement(new
                {
                    account = new { type = "chatgpt", planType = "promax" },
                    workspaceRouting = new { accountRoutingOverride = "NO_CONSTRAINT" },
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        AccountStatus status = await service.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedIn, status.State);
        Assert.AreEqual("promax", status.PlanType);
    }

    [TestMethod]
    public async Task ListModelsToleratesAccessProgramsInTheTargetContract()
    {
        // The target contract adds availableAccessPrograms to Model and promotes a new default model.
        // The catalog must still parse, and the new default must be offered in the picker.
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "model/list"
                ? JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            model = "gpt-6.1-sol",
                            displayName = "GPT-6.1 Sol",
                            isDefault = true,
                            hidden = false,
                            defaultReasoningEffort = "medium",
                            supportedReasoningEfforts = new[] { new { reasoningEffort = "medium", description = "Balanced" } },
                            availableAccessPrograms = new { cyber = new[] { "daybreak" } },
                        },
                        new
                        {
                            model = "gpt-6-astra",
                            displayName = "GPT-6 Astra",
                            isDefault = false,
                            hidden = false,
                            availableAccessPrograms = (object?)null,
                        },
                    },
                    nextCursor = (string?)null,
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListModelsResult result = await service.ListModelsAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "gpt-6.1-sol", "gpt-6-astra" }, result.Models.Select(model => model.Id).ToArray());
        Assert.AreEqual("gpt-6.1-sol", result.DefaultModel);
        Assert.AreEqual("medium", result.Models[0].DefaultReasoningEffort);
    }

    [TestMethod]
    public async Task LoginStartWithoutConnectionReturnsUnavailableStatus()
    {
        await using var service = CreateService();

        StartAccountLoginResult result = await service.StartAccountLoginAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.Unavailable, result.Status.State);
        Assert.AreEqual("Codex could not start ChatGPT sign-in.", result.Status.Message);
        Assert.IsNull(result.AuthUrl);
    }

    [TestMethod]
    public async Task LoginStartUsesChatgptAndRejectsInsecureUrl()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/login/start"
                ? JsonSerializer.SerializeToElement(new { type = "chatgpt", loginId = "login-1", authUrl = "http://example.com/login" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        StartAccountLoginResult result = await service.StartAccountLoginAsync(CancellationToken.None);

        RecordedRequest request = connection.Requests.Single(item => item.Method == "account/login/start");
        JsonElement parameters = JsonSerializer.SerializeToElement(request.Parameters);
        Assert.AreEqual("chatgpt", parameters.GetProperty("type").GetString());
        Assert.AreEqual(AccountState.Unavailable, result.Status.State);
        Assert.IsNull(result.AuthUrl);
    }

    [TestMethod]
    public async Task LoginStartReturnsSecureChatgptBrowserUrl()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/login/start"
                ? JsonSerializer.SerializeToElement(new { type = "chatgpt", loginId = "login-1", authUrl = "https://example.com/login" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        StartAccountLoginResult result = await service.StartAccountLoginAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SigningIn, result.Status.State);
        Assert.AreEqual("login-1", result.LoginId);
        Assert.AreEqual("https://example.com/login", result.AuthUrl);
    }

    [TestMethod]
    public async Task LoginStartContinuesWhenAccountStatusObserverFails()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/login/start"
                ? JsonSerializer.SerializeToElement(new { type = "chatgpt", loginId = "login-1", authUrl = "https://example.com/login" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        service.AccountStatusChanged += (_, _) => throw new InvalidOperationException("observer failed");
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        StartAccountLoginResult result = await service.StartAccountLoginAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SigningIn, result.Status.State);
        Assert.IsTrue(connection.Requests.Any(item => item.Method == "account/login/start"));
    }

    [TestMethod]
    public async Task LogoutRequestsAccountLogoutAndRetiresTheOwnerConnection()
    {
        bool signedIn = true;
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                if (method == "account/logout")
                {
                    signedIn = false;
                    return JsonSerializer.SerializeToElement(new { });
                }

                return method == "account/read"
                    ? JsonSerializer.SerializeToElement(new
                    {
                        account = signedIn ? new { type = "chatgpt", planType = "plus" } : null,
                        requiresOpenaiAuth = true,
                    })
                    : JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        AccountStatus result = await service.LogoutAccountAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedOut, result.State);
        CollectionAssert.AreEqual(
            new[] { "initialize", "account/gatewayOAuth/read", "account/logout" },
            connection.Requests.Where(item => item.Method != "configRequirements/read").Select(item => item.Method).ToArray());
        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsTrue(service.InvalidatedByOwnerAction);
        Assert.AreEqual(AccountState.SignedOut, service.InvalidatedAccountState);
    }

    [TestMethod]
    public async Task AccountNotificationBeforeTheLogoutResponseIsStillTheOwnersLogout()
    {
        RecordingConnection? connection = null;
        connection = new RecordingConnection
        {
            AsyncHandler = async (method, _, _) =>
            {
                if (method == "account/logout")
                {
                    // The notification for this logout is processed before its response.
                    await connection!.EmitNotificationAsync("account/updated", new { authMode = (string?)null, planType = (string?)null });
                }

                return method == "account/read"
                    ? JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email = "a@example.test", planType = "plus" } })
                    : JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.GetAccountStatusAsync(CancellationToken.None);

        AccountStatus result = await service.LogoutAccountAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.SignedOut, result.State);
        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsTrue(service.InvalidatedByOwnerAction);
        Assert.AreEqual(AccountState.SignedOut, service.InvalidatedAccountState);
    }

    [TestMethod]
    public async Task LoginCompletionForTheOwnersSignInIsAnOwnerAction()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/login/start"
                ? JsonSerializer.SerializeToElement(new { type = "chatgpt", loginId = "login-1", authUrl = "https://auth.example.test/start" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartAccountLoginAsync(CancellationToken.None);

        await connection.EmitNotificationAsync("account/login/completed", new { loginId = "login-1", success = true });

        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsTrue(service.InvalidatedByOwnerAction);
    }

    [TestMethod]
    [DataRow("account/updated", null)]
    [DataRow("account/login/completed", "someone-else")]
    [DataRow("account/login/completed", "")]
    public async Task UnsolicitedNotificationForTheSameAccountKeepsTheOwner(string method, string? loginId)
    {
        int reads = 0;
        var connection = new RecordingConnection
        {
            Handler = (requestMethod, _) =>
            {
                if (requestMethod == "account/read")
                {
                    reads++;
                    return JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email = "a@example.test", planType = "plus" } });
                }

                return requestMethod == "account/login/start"
                    ? JsonSerializer.SerializeToElement(new { type = "chatgpt", loginId = "login-1", authUrl = "https://auth.example.test/start" })
                    : JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.GetAccountStatusAsync(CancellationToken.None);
        await service.StartAccountLoginAsync(CancellationToken.None);

        object parameters = method == "account/updated"
            ? new { authMode = "chatgpt", planType = "plus" }
            : string.IsNullOrEmpty(loginId)
                ? new { success = true }
                : new { loginId, success = true };
        await connection.EmitNotificationAsync(method, parameters);

        Assert.AreEqual(2, reads);
        Assert.IsTrue(service.IsConnectionActive);
        Assert.IsFalse(service.InvalidatedByOwnerAction);
    }

    [TestMethod]
    public async Task UnsolicitedNotificationForAChangedAccountRetiresTheOwner()
    {
        string email = "a@example.test";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/read"
                ? JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email, planType = "plus" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var statuses = new List<AccountStatus>();
        service.AccountStatusChanged += (value, _) =>
        {
            statuses.Add(value);
            return Task.CompletedTask;
        };
        await service.GetAccountStatusAsync(CancellationToken.None);

        email = "b@example.test";
        await connection.EmitNotificationAsync("account/updated", new { authMode = "chatgpt", planType = "plus" });

        Assert.IsFalse(service.IsConnectionActive);
        Assert.IsFalse(service.InvalidatedByOwnerAction);
        Assert.AreEqual(AccountState.Unavailable, statuses[^1].State);
        Assert.AreEqual(1, statuses.Count(status => status.State == AccountState.SignedIn));
    }

    [TestMethod]
    public async Task NotificationBeforeTheFirstAccountReadIsCoveredByThatRead()
    {
        int reads = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) =>
            {
                if (method == "account/read")
                {
                    reads++;
                }

                return method == "account/read"
                    ? JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", planType = "plus" } })
                    : JsonSerializer.SerializeToElement(new { });
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync("account/updated", new { authMode = "chatgpt", planType = "plus" });
        AccountStatus status = await service.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(1, reads);
        Assert.AreEqual(AccountState.SignedIn, status.State);
        Assert.IsTrue(service.IsConnectionActive);
    }

    [TestMethod]
    public async Task AccountNotificationReadTimeoutReportsUnavailable()
    {
        bool timeOut = false;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "account/read" && timeOut
                ? Task.FromCanceled<JsonElement>(new CancellationToken(canceled: true))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.GetAccountStatusAsync(CancellationToken.None);
        timeOut = true;
        var statuses = new List<AccountStatus>();
        service.AccountStatusChanged += (value, _) =>
        {
            statuses.Add(value);
            return Task.CompletedTask;
        };

        await connection.EmitNotificationAsync("account/updated", new { authMode = "chatgpt" });

        Assert.AreEqual(AccountState.Unavailable, statuses[^1].State);
    }

    [TestMethod]
    public async Task AccountReadFailureReturnsUnavailable()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/read"
                ? throw new InvalidOperationException("unsupported")
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        AccountStatus status = await service.GetAccountStatusAsync(CancellationToken.None);

        Assert.AreEqual(AccountState.Unavailable, status.State);
    }

    [TestMethod]
    public async Task ScopedApproval_EmitsGrantAndAutoApprovalAuditRecords()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var audit = new List<ApprovalAuditRecord>();
        service.ApprovalAuditRecorded += (record, _) =>
        {
            audit.Add(record);
            return Task.CompletedTask;
        };
        service.ApprovalRequested += (request, cancellationToken) => service.ResolveApprovalAsync(
            new ResolveApprovalRequest
            {
                RequestId = request.RequestId,
                ChoiceId = request.Choices.Single(choice => choice.Label == "Approve for this session").ChoiceId,
            },
            cancellationToken);
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        string cwd = Options().WorkingDirectory;

        await connection.EmitRequestAsync(
            "approval-1",
            "item/commandExecution/requestApproval",
            new { command = "dotnet build", cwd, itemId = "item-1", threadId = "thread-1", turnId = "turn-1", startedAtMs = 1L,
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" } });
        await connection.EmitRequestAsync(
            "approval-2",
            "item/commandExecution/requestApproval",
            new { command = "dotnet build", cwd, itemId = "item-2", threadId = "thread-1", turnId = "turn-2", startedAtMs = 2L,
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" } });

        Assert.AreEqual(2, audit.Count);
        Assert.AreEqual(ApprovalAuditAction.GrantCreated, audit[0].Action);
        Assert.AreEqual(ApprovalScope.Session, audit[0].Scope);
        Assert.AreEqual(ApprovalAuditAction.AutoApproved, audit[1].Action);
        Assert.AreEqual(ApprovalScope.Session, audit[1].Scope);
    }

    [TestMethod]
    public async Task CommandCallback_RequiresFreshApprovalAndCannotCreateAGrant()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var shown = new List<ApprovalRequest>();
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown.Add(request);
            return service.ResolveApprovalAsync(new ResolveApprovalRequest
            {
                RequestId = request.RequestId,
                Decision = ApprovalDecision.AcceptForSession,
            }, cancellationToken);
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        object Parameters(string command, object? approvalId) => new
        {
            command,
            cwd = Options().WorkingDirectory,
            itemId = "same-item",
            threadId = "thread-1",
            turnId = "turn-1",
            startedAtMs = 1L,
            kind = "command",
            approvalId,
            availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
        };

        JsonElement grant = await connection.EmitRequestAsync(
            "grant", "item/commandExecution/requestApproval", Parameters("dotnet build", null));
        JsonElement callback = await connection.EmitRequestAsync(
            "callback", "item/commandExecution/requestApproval", Parameters("dotnet build", "opaque/subcommand"));
        JsonElement unseen = await connection.EmitRequestAsync(
            "unseen", "item/commandExecution/requestApproval", Parameters("dotnet test", "another-id"));
        JsonElement ordinary = await connection.EmitRequestAsync(
            "ordinary", "item/commandExecution/requestApproval", Parameters("dotnet test", null));

        Assert.AreEqual("acceptForSession", grant.GetProperty("decision").GetString());
        Assert.AreEqual("decline", callback.GetProperty("decision").GetString());
        Assert.AreEqual("decline", unseen.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", ordinary.GetProperty("decision").GetString());
        Assert.AreEqual(4, shown.Count);
        Assert.IsTrue(shown[1].IsAdditionalApproval);
        Assert.IsTrue(shown[2].IsAdditionalApproval);
        Assert.IsFalse(shown[1].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.AreEqual(4, shown.Select(request => request.RequestId).Distinct().Count());
    }

    [TestMethod]
    public async Task CommandCallback_InvalidIdsUseOnlyOfferedRefusal()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        int shown = 0;
        service.ApprovalRequested += (_, _) => { shown++; return Task.CompletedTask; };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        object Parameters(object id, string[] decisions) => new
        {
            command = "dotnet build", cwd = Options().WorkingDirectory, itemId = "item",
            threadId = "thread", turnId = "turn", startedAtMs = 1L, kind = "command",
            approvalId = id, availableDecisions = decisions,
        };

        JsonElement declined = await connection.EmitRequestAsync(
            "invalid-1", "item/commandExecution/requestApproval", Parameters(123, ["cancel", "decline"]));
        JsonElement canceled = await connection.EmitRequestAsync(
            "invalid-2", "item/commandExecution/requestApproval", Parameters("  ", ["cancel"]));
        JsonRpcRemoteException error = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => connection.EmitRequestAsync(
            "invalid-3", "item/commandExecution/requestApproval", Parameters("", ["accept"])));
        Assert.AreEqual("decline", declined.GetProperty("decision").GetString());
        Assert.AreEqual("cancel", canceled.GetProperty("decision").GetString());
        Assert.AreEqual(-32602, error.Code);
        Assert.AreEqual(0, shown);
    }

    [TestMethod]
    public async Task HumanCommandApproval_RequiresFreshOneTimeDecisionAndIgnoresSessionChoices()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var shown = new List<ApprovalRequest>();
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown.Add(request);
            ResolveApprovalRequest resolution = request.IsHumanCommand
                ? new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Accept }
                : request.DisplayText == "dotnet build"
                    ? new ResolveApprovalRequest
                    {
                        RequestId = request.RequestId,
                        ChoiceId = request.Choices.Single(choice => choice.Label == "Approve for this session").ChoiceId,
                    }
                    : new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Accept };
            return service.ResolveApprovalAsync(
                resolution,
                cancellationToken);
        };
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        JsonElement initialize = JsonSerializer.SerializeToElement(connection.Requests.Single(request => request.Method == "initialize").Parameters);
        Assert.IsTrue(initialize.GetProperty("capabilities").GetProperty("requiredHumanApproval").GetBoolean());

        object ApprovalParams(string itemId, string kind) => new
        {
            command = "dotnet build",
            cwd = Options().WorkingDirectory,
            itemId,
            threadId = "thread-1",
            turnId = "turn-1",
            startedAtMs = 1L,
            kind,
            availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
        };

        JsonElement priorSessionGrant = await connection.EmitRequestAsync(
            "ordinary-grant", "item/commandExecution/requestApproval", ApprovalParams("item-grant", "command"));
        JsonElement checkpoint = await connection.EmitRequestAsync(
            "human-1", "item/commandExecution/requestApproval", ApprovalParams("item-human", "humanCommand"));
        JsonElement afterCheckpoint = await connection.EmitRequestAsync(
            "ordinary-1", "item/commandExecution/requestApproval", new
            {
                command = "git status",
                cwd = Options().WorkingDirectory,
                itemId = "item-ordinary",
                threadId = "thread-1",
                turnId = "turn-2",
                startedAtMs = 2L,
                kind = "command",
            });

        Assert.AreEqual("acceptForSession", priorSessionGrant.GetProperty("decision").GetString());
        Assert.AreEqual("accept", checkpoint.GetProperty("decision").GetString());
        Assert.AreEqual("accept", afterCheckpoint.GetProperty("decision").GetString());
        Assert.AreEqual(3, shown.Count, "A matching existing grant must not auto-approve a checkpoint, and the checkpoint must not create a grant for another command.");
        Assert.IsFalse(shown[0].IsHumanCommand);
        Assert.IsTrue(shown[1].IsHumanCommand);
        CollectionAssert.AreEqual(
            new[] { ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel },
            shown[1].AvailableDecisions.ToArray());
        Assert.AreEqual(0, shown[1].Choices.Count);
        Assert.IsFalse(shown[2].IsHumanCommand);
    }

    [TestMethod]
    public async Task HumanCommandKindOnFileChangeUsesOrdinaryApprovalCard()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var shown = new List<ApprovalRequest>();
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown.Add(request);
            return service.ResolveApprovalAsync(
                new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Accept },
                cancellationToken);
        };
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        JsonElement response = await connection.EmitRequestAsync(
            "file-kind", "item/fileChange/requestApproval", new
            {
                command = "git diff",
                cwd = Options().WorkingDirectory,
                itemId = "file-item",
                threadId = "thread-1",
                turnId = "turn-1",
                startedAtMs = 1L,
                kind = "humanCommand",
            });

        Assert.AreEqual("accept", response.GetProperty("decision").GetString());
        ApprovalRequest request = shown.Single();
        Assert.IsFalse(request.IsHumanCommand);
        Assert.IsTrue(request.Choices.Any(choice => choice.Label == "Approve this command"));
        Assert.IsFalse(request.Choices.Any(choice => choice.Label == "Approve"));
        CollectionAssert.AreEqual(
            new[] { ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel },
            request.AvailableDecisions.ToArray());
        Assert.IsFalse(request.Choices.Any(choice => choice.Label == "Approve for this session"));
    }

    [TestMethod]
    public async Task HumanCommandApproval_RejectsBlankCommandsAndDeclinesHiddenPermissions()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        int shown = 0;
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown++;
            return service.ResolveApprovalAsync(
                new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Accept },
                cancellationToken);
        };
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);
        object Parameters(
            string command,
            object? additionalPermissions = null,
            object? proposedExecpolicyAmendment = null,
            object? proposedNetworkPolicyAmendments = null) => new
        {
            command,
            cwd = Options().WorkingDirectory,
            itemId = Guid.NewGuid().ToString("N"),
            threadId = "thread-1",
            turnId = "turn-1",
            startedAtMs = 1L,
            kind = "humanCommand",
            additionalPermissions,
            proposedExecpolicyAmendment,
            proposedNetworkPolicyAmendments,
        };

        JsonRpcRemoteException invalid = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => connection.EmitRequestAsync(
            "blank-human-command", "item/commandExecution/requestApproval", Parameters("  ")));
        Assert.AreEqual(-32602, invalid.Code);

        JsonElement declined = await connection.EmitRequestAsync(
            "hidden-human-permissions", "item/commandExecution/requestApproval",
            Parameters("dotnet build", new { network = new { enabled = true } }));

        Assert.AreEqual("decline", declined.GetProperty("decision").GetString());
        Assert.AreEqual(0, shown, "An unshown command or permission request must never reach the approval card.");

        JsonElement emptyPermissions = await connection.EmitRequestAsync(
            "empty-human-permissions", "item/commandExecution/requestApproval",
            Parameters("dotnet build", new { }, Array.Empty<string>(), Array.Empty<object>()));

        Assert.AreEqual("accept", emptyPermissions.GetProperty("decision").GetString());
        Assert.AreEqual(1, shown, "Empty permission containers do not add permissions that need to be shown.");
    }

    [TestMethod]
    public async Task UnknownApprovalKindCannotUseSessionGrantButWriteStdinCan()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var shown = new List<ApprovalRequest>();
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown.Add(request);
            ResolveApprovalRequest resolution = request.Choices.Any(choice => choice.Label == "Approve for this session")
                ? new ResolveApprovalRequest
                {
                    RequestId = request.RequestId,
                    ChoiceId = request.Choices.Single(choice => choice.Label == "Approve for this session").ChoiceId,
                }
                : new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Accept };
            return service.ResolveApprovalAsync(resolution, cancellationToken);
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        object WriteStdin(string turnId, string command = "dotnet build") => new
        {
            approvalId = $"stdin-{turnId}",
            command,
            cwd = Options().WorkingDirectory,
            itemId = Guid.NewGuid().ToString("N"),
            threadId = "thread-1",
            turnId,
            startedAtMs = 1L,
            kind = "writeStdin",
            availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
        };

        JsonElement firstWriteStdin = await connection.EmitRequestAsync(
            "write-stdin-1", "item/commandExecution/requestApproval", WriteStdin("turn-1"));
        JsonElement reusedWriteStdin = await connection.EmitRequestAsync(
            "write-stdin-2", "item/commandExecution/requestApproval", WriteStdin("turn-2"));
        JsonElement commandAfterWriteStdin = await connection.EmitRequestAsync(
            "command-after-write-stdin", "item/commandExecution/requestApproval", new
            {
                command = "dotnet build",
                cwd = Options().WorkingDirectory,
                itemId = Guid.NewGuid().ToString("N"),
                threadId = "thread-1",
                turnId = "turn-3",
                startedAtMs = 1L,
                kind = "command",
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
            });
        Assert.AreEqual(2, shown.Count, "A writeStdin grant must not auto-approve a command request with the same command text.");
        JsonElement commandGrantForReverse = await connection.EmitRequestAsync(
            "command-grant-for-reverse", "item/commandExecution/requestApproval", new
            {
                command = "dotnet test",
                cwd = Options().WorkingDirectory,
                itemId = Guid.NewGuid().ToString("N"),
                threadId = "thread-1",
                turnId = "turn-4",
                startedAtMs = 1L,
                kind = "command",
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
            });
        Assert.AreEqual(3, shown.Count, "The separate command should prompt before its session grant is created.");
        JsonElement writeStdinAfterCommand = await connection.EmitRequestAsync(
            "write-stdin-after-command", "item/commandExecution/requestApproval", WriteStdin("turn-5", "dotnet test"));
        Assert.AreEqual(4, shown.Count, "A command grant must not auto-approve writeStdin with the same command text.");
        JsonElement nonStringKindAfterCommand = await connection.EmitRequestAsync(
            "non-string-kind-after-command", "item/commandExecution/requestApproval", new
            {
                command = "dotnet build",
                cwd = Options().WorkingDirectory,
                itemId = Guid.NewGuid().ToString("N"),
                threadId = "thread-1",
                turnId = "turn-6",
                startedAtMs = 1L,
                kind = new { futureKind = true },
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
            });
        Assert.AreEqual(5, shown.Count, "A non-string kind must not reuse an existing command session grant.");
        JsonElement commandWithExtraPermissions = await connection.EmitRequestAsync(
            "command-with-permissions", "item/commandExecution/requestApproval", new
            {
                command = "npm test",
                cwd = Options().WorkingDirectory,
                itemId = Guid.NewGuid().ToString("N"),
                threadId = "thread-1",
                turnId = "turn-7",
                startedAtMs = 1L,
                kind = "command",
                availableDecisions = new[] { "accept", "acceptForSession", "decline", "cancel" },
                additionalPermissions = new { network = new { enabled = true } },
            });
        JsonElement unknown = await connection.EmitRequestAsync(
            "unknown-kind", "item/commandExecution/requestApproval", new
            {
                command = "dotnet build",
                cwd = Options().WorkingDirectory,
                itemId = Guid.NewGuid().ToString("N"),
                threadId = "thread-1",
                turnId = "turn-8",
                startedAtMs = 1L,
                kind = new { futureKind = true },
                availableDecisions = new object[]
                {
                    "accept",
                    "acceptForSession",
                    "decline",
                    "cancel",
                    new { acceptWithExecpolicyAmendment = new { execpolicy_amendment = new[] { "allow read" } } },
                },
            });

        Assert.AreEqual("acceptForSession", firstWriteStdin.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", reusedWriteStdin.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", commandAfterWriteStdin.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", commandGrantForReverse.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", writeStdinAfterCommand.GetProperty("decision").GetString());
        Assert.AreEqual("accept", nonStringKindAfterCommand.GetProperty("decision").GetString());
        Assert.AreEqual("acceptForSession", commandWithExtraPermissions.GetProperty("decision").GetString());
        Assert.AreEqual("accept", unknown.GetProperty("decision").GetString());
        Assert.AreEqual(7, shown.Count, "Matching kinds may reuse their grants; cross-kind and unsafe requests prompt.");
        Assert.IsTrue(shown[1].AvailableDecisions.Contains(ApprovalDecision.AcceptForSession));
        Assert.IsTrue(shown[1].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.IsTrue(shown[2].AvailableDecisions.Contains(ApprovalDecision.AcceptForSession));
        Assert.IsTrue(shown[2].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.IsTrue(shown[3].AvailableDecisions.Contains(ApprovalDecision.AcceptForSession));
        Assert.IsTrue(shown[3].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.IsFalse(shown[4].AvailableDecisions.Contains(ApprovalDecision.AcceptForSession));
        Assert.IsFalse(shown[4].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.IsTrue(shown[5].AvailableDecisions.Contains(ApprovalDecision.AcceptForSession));
        Assert.IsTrue(shown[5].Choices.Any(choice => choice.Label == "Approve for this session"));
        CollectionAssert.AreEqual(
            new[] { ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel },
            shown[6].AvailableDecisions.ToArray());
        Assert.IsFalse(shown[6].Choices.Any(choice => choice.Label == "Approve for this session"));
        Assert.IsFalse(shown[6].Choices.Any(choice => choice.Label == "Approve and add execution rule"));
    }

    [TestMethod]
    public async Task Initialize_OnlyDeclaresRequiredHumanApprovalWithExperimentalApi()
    {
        foreach (bool experimentalApi in new[] { false, true })
        {
            var connection = new RecordingConnection();
            await using var service = CreateService();
            await service.InitializeAsync(connection, Options(experimentalApi: experimentalApi), CancellationToken.None);

            JsonElement initialize = JsonSerializer.SerializeToElement(connection.Requests.Single(request => request.Method == "initialize").Parameters);
            bool hasCapability = initialize.GetProperty("capabilities").TryGetProperty("requiredHumanApproval", out JsonElement value);
            Assert.AreEqual(experimentalApi, hasCapability);
            if (hasCapability)
            {
                Assert.IsTrue(value.GetBoolean());
            }
        }
    }

    [TestMethod]
    public async Task UserInputRequest_ParsesQuestionsAndReturnsValidatedSelectedLabel()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        UserInputRequest? captured = null;
        service.UserInputRequested += (request, cancellationToken) =>
        {
            captured = request;

            // Simulate the user picking the second option using its opaque Worker-issued id.
            return service.ResolveUserInputAsync(
                new ResolveUserInputRequest
                {
                    RequestId = request.RequestId,
                    Answers = new Dictionary<string, UserInputAnswer>
                    {
                        [request.Questions[0].Id] = new UserInputAnswer
                        {
                            Kind = UserInputAnswerKind.SelectedOptions,
                            OptionIds = [request.Questions[0].Options[1].OptionId],
                        },
                    },
                },
                cancellationToken);
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        JsonElement result = await connection.EmitRequestAsync(
            "ui-1",
            "item/tool/requestUserInput",
            new
            {
                itemId = "item-1",
                threadId = "thread-1",
                turnId = "turn-1",
                isBlocking = true,
                questions = new[]
                {
                    new
                    {
                        id = "q1",
                        header = "Direction",
                        question = "Which portfolio style?",
                        options = new[]
                        {
                            new { label = "Sharp", description = "Black/white/red" },
                            new { label = "Creative", description = "Bold visuals" },
                        },
                    },
                },
            });

        Assert.IsNotNull(captured);
        Assert.AreEqual(1, captured!.Questions.Count);
        Assert.AreEqual(2, captured.Questions[0].Options.Count);

        // Response shape: { answers: { <id>: { answers: [<label>] } } } with only valid, single-select labels.
        string[] selected = result
            .GetProperty("answers")
            .GetProperty("q1")
            .GetProperty("answers")
            .EnumerateArray()
            .Select(item => item.GetString()!)
            .ToArray();
        CollectionAssert.AreEqual(CreativeOnly, selected);
    }

    [TestMethod]
    public async Task ThreadListReadStatesDistinguishReadUnreadAndIneligibleRows()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[]
                    {
                        new { id = "read" }, new { id = "start" }, new { id = "turn" }, new { id = "excluded" }, new { id = "invalid" },
                        new { id = "oversized-revision" }, new { id = "oversized-turn" },
                    },
                    readStates = new Dictionary<string, object>
                    {
                        ["read"] = new { revision = "opaque-read", firstUnread = (object?)null },
                        ["start"] = new { revision = "opaque-start", firstUnread = new { type = "threadStart" } },
                        ["turn"] = new { revision = "opaque-turn", firstUnread = new { type = "turn", turnId = "turn-9" } },
                        ["invalid"] = new { revision = 7, firstUnread = (object?)null },
                        ["oversized-revision"] = new { revision = new string('r', 257), firstUnread = (object?)null },
                        ["oversized-turn"] = new { revision = "opaque-turn", firstUnread = new { type = "turn", turnId = new string('t', 257) } },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadPage page = await service.ListThreadsAsync(null, CancellationToken.None);

        Assert.IsTrue(page.ReadStatesAvailable);
        Assert.AreEqual(ThreadReadStateKind.Read, page.ReadStates["read"].Kind);
        Assert.AreEqual("opaque-read", page.ReadStates["read"].Revision);
        Assert.AreEqual(ThreadReadStateKind.UnreadThreadStart, page.ReadStates["start"].Kind);
        Assert.AreEqual(ThreadReadStateKind.UnreadTurn, page.ReadStates["turn"].Kind);
        Assert.AreEqual("turn-9", page.ReadStates["turn"].TurnId);
        Assert.AreEqual(ThreadReadStateKind.NotApplicable, page.ReadStates["excluded"].Kind);
        Assert.AreEqual(ThreadReadStateKind.Invalid, page.ReadStates["invalid"].Kind);
        Assert.AreEqual(ThreadReadStateKind.Invalid, page.ReadStates["oversized-revision"].Kind);
        Assert.AreEqual(ThreadReadStateKind.Invalid, page.ReadStates["oversized-turn"].Kind);
    }

    [TestMethod]
    public async Task ThreadListNullReadStatesAreUnavailableRatherThanIneligible()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/list" => JsonSerializer.SerializeToElement(new { data = new[] { new { id = "thread" } }, readStates = (object?)null }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        ThreadPage page = await service.ListThreadsAsync(null, CancellationToken.None);

        Assert.IsFalse(page.ReadStatesAvailable);
        Assert.AreEqual(ThreadReadStateKind.Unavailable, page.ReadStates["thread"].Kind);
    }

    [TestMethod]
    public async Task ReadStateConflictUsesOnlyExplicitConflictData()
    {
        JsonElement conflictData = JsonSerializer.SerializeToElement(new
        {
            reason = "readStateConflict",
            readState = new { revision = "latest-opaque", firstUnread = (object?)null },
        });
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/readState/update" => throw new JsonRpcRemoteException(-32600, "Invalid request", conflictData),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        UpdateThreadReadStateResult result = await service.UpdateThreadReadStateAsync(
            "thread",
            "stale-opaque",
            markRead: true,
            cancellationToken: CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.IsTrue(result.Conflict);
        Assert.AreEqual(ThreadReadStateKind.Read, result.State.Kind);
        Assert.AreEqual("latest-opaque", result.State.Revision);
    }

    [TestMethod]
    public async Task GenericInvalidRequestIsNotMistakenForReadStateConflict()
    {
        JsonElement unrelatedData = JsonSerializer.SerializeToElement(new { reason = "invalidParams" });
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/readState/update" => throw new JsonRpcRemoteException(-32600, "Invalid request", unrelatedData),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.UpdateThreadReadStateAsync(
            "thread",
            "revision",
            markRead: true,
            cancellationToken: CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadStateUpdateTimeoutReportsUnknownOutcomeWithoutResending()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/readState/update" => throw new TaskCanceledException("simulated request timeout"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(experimentalApi: true), CancellationToken.None);

        UpdateThreadReadStateResult result = await service.UpdateThreadReadStateAsync(
            "thread",
            "revision",
            markRead: true,
            cancellationToken: CancellationToken.None);

        Assert.IsTrue(result.OutcomeUnknown);
        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(result.Conflict);
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "thread/readState/update"), "An unknown outcome must not be retried.");
    }

    private static CodexSessionService CreateService(ISkillCatalogStore? skillCatalogStore = null)
        => new(
            new ApprovalPolicyEngine(new PathAccessPolicy()),
            new SecretRedactor(),
            null,
            null,
            null,
            skillCatalogStore ?? new NullSkillCatalogStore());

    private static WorkerOptions Options(string? workingDirectory = null, bool experimentalApi = false, bool remote = false) => new()
    {
        WorkingDirectory = workingDirectory ?? Path.GetTempPath(),
        ExtensionVersion = "test",
        ExperimentalApi = experimentalApi,
        RemoteEndpoint = remote ? "wss://app-server.example.invalid" : null,
        LocalRoot = remote ? Path.GetTempPath() : null,
        ServerRoot = remote ? "/srv/repo" : null,
    };

    private static JsonElement ParametersFor(RecordingConnection connection, string method)
        => JsonSerializer.SerializeToElement(
            connection.Requests.Single(item => item.Method == method).Parameters,
            WireJsonOptions);

    private static bool ContainsJsonString(JsonElement element, string expected)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()?.Contains(expected, StringComparison.OrdinalIgnoreCase) == true;
            case JsonValueKind.Object:
                return element.EnumerateObject().Any(property =>
                    property.Name.Contains(expected, StringComparison.OrdinalIgnoreCase)
                    || ContainsJsonString(property.Value, expected));
            case JsonValueKind.Array:
                return element.EnumerateArray().Any(item => ContainsJsonString(item, expected));
            default:
                return false;
        }
    }

    [TestMethod]
    public async Task UnknownServerRequestWithQuestionsIsRejectedWithoutUserInputRouting()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        int requests = 0;
        service.UserInputRequested += (_, _) =>
        {
            requests++;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() =>
            connection.EmitRequestAsync("unknown-1", "future/requestUserInput", new { questions = Array.Empty<object>() }));

        Assert.AreEqual(-32601, exception.Code);
        Assert.AreEqual(0, requests);
    }

    [TestMethod]
    [DataRow(WindowsSandboxBackendPreference.RequireMxc, "explicit windows.sandbox=mxc setting conflicts with windows.allow_mxc=false")]
    [DataRow(WindowsSandboxBackendPreference.PreferMxc, "configuration or local-binding policy may prevent MXC")]
    public async Task WindowsSandboxReadinessReportsConfigurationAndPolicyWithoutClaimingTheActiveBackend(
        WindowsSandboxBackendPreference backend,
        string expectedNotice)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { platformFamily = "windows", platformOs = "windows-11" }),
                "windowsSandbox/readiness" => JsonSerializer.SerializeToElement(new { status = "ready" }),
                "config/read" => JsonSerializer.SerializeToElement(new
                {
                    config = new { windows = new { sandbox = "mxc", allow_mxc = backend == WindowsSandboxBackendPreference.RequireMxc ? false : true }, features = new { prefer_mxc = true } },
                    origins = new { },
                }),
                "configRequirements/read" => JsonSerializer.SerializeToElement(new
                {
                    requirements = new
                    {
                        allowedWindowsSandboxImplementations = new[] { "elevated", "unelevated", "future-backend" },
                        network = new { allowLocalBinding = false },
                    },
                    supportsIndependentSpeedModes = true,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        WorkerOptions options = Options();
        options.WindowsSandboxBackend = backend;
        await service.InitializeAsync(connection, options, CancellationToken.None);

        WindowsSandboxReadinessResult result = await service.GetWindowsSandboxReadinessAsync(new WindowsSandboxReadinessRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        }, CancellationToken.None);

        Assert.AreEqual("ready", result.Status);
        Assert.AreEqual(backend, result.AppliedBackendPreference);
        Assert.IsTrue(result.ConfigKnown);
        Assert.AreEqual("mxc", result.ConfiguredImplementation);
        Assert.AreEqual(backend != WindowsSandboxBackendPreference.RequireMxc, result.AllowMxc);
        Assert.IsTrue(result.PreferMxcFeature);
        Assert.IsTrue(result.RequirementsKnown);
        CollectionAssert.AreEqual(new[] { "elevated", "unelevated" }, result.AllowedImplementations, "Unknown implementations are dropped.");
        Assert.IsFalse(result.AllowLocalBinding);
        StringAssert.Contains(result.BackendNotice, expectedNotice);
        Assert.IsFalse(result.BackendNotice!.Contains("Managed policy does not allow MXC", StringComparison.Ordinal));
        StringAssert.Contains(result.BackendNotice, "does not determine MXC eligibility");
        StringAssert.Contains(result.BackendNotice, "Readiness does not prove which backend runs each command.");
    }

    [TestMethod]
    [DataRow("{\"requirements\":null}", true)]
    [DataRow("{}", false)]
    [DataRow("{\"requirements\":[]}", false)]
    public async Task WindowsSandboxRequirementsAreKnownOnlyForAnObjectOrExplicitNull(string response, bool known)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { platformFamily = "windows", platformOs = "windows-11" }),
                "windowsSandbox/readiness" => JsonSerializer.SerializeToElement(new { status = "ready" }),
                "configRequirements/read" => JsonDocument.Parse(response).RootElement.Clone(),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WindowsSandboxReadinessResult result = await service.GetWindowsSandboxReadinessAsync(new WindowsSandboxReadinessRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        }, CancellationToken.None);

        Assert.AreEqual(known, result.RequirementsKnown);
        Assert.IsNull(result.AllowedImplementations);
        StringAssert.Contains(
            result.BackendNotice,
            known
                ? "managed Windows sandbox requirements do not expose whether MXC is required"
                : "Managed policy could not be read.");
    }

    [TestMethod]
    public async Task WindowsSandboxReadinessReportsUnknownWhenConfigReadsFail()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { platformFamily = "windows", platformOs = "windows-11" }),
                "windowsSandbox/readiness" => JsonSerializer.SerializeToElement(new { status = "notConfigured" }),
                "config/read" or "configRequirements/read" => throw new JsonRpcRemoteException(-32000, "Read failed"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WindowsSandboxReadinessResult result = await service.GetWindowsSandboxReadinessAsync(new WindowsSandboxReadinessRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        }, CancellationToken.None);

        Assert.AreEqual("notConfigured", result.Status);
        Assert.IsFalse(result.ConfigKnown);
        Assert.IsFalse(result.RequirementsKnown);
        Assert.IsNull(result.AllowedImplementations);
        StringAssert.Contains(result.BackendNotice, "could not be read");
    }

    [TestMethod]
    public void RequireMxcStartupFailureNamesTheExtensionSetting()
    {
        string message = WorkerRpcService.AppendSandboxBackendStartupHint("codex app-server exited.", WindowsSandboxBackendPreference.RequireMxc);

        StringAssert.StartsWith(message, "codex app-server exited.");
        StringAssert.Contains(message, "Review the sanitized CLI error");
        StringAssert.Contains(message, "cannot identify which rule rejected the setting");
        Assert.AreEqual("boom", WorkerRpcService.AppendSandboxBackendStartupHint("boom", WindowsSandboxBackendPreference.PreferMxc));
    }

    [TestMethod]
    public async Task InitializePreservesMetadataAndClearsItBeforeReinitialize()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new
                {
                    codexHome = "C:/private/codex",
                    platformFamily = "windows",
                    platformOs = "windows-11",
                    userAgent = $"codex-cli/{SupportedCodexVersions.Target}",
                })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Assert.AreEqual("C:/private/codex", service.InitializationMetadata?.CodexHome);
        Assert.AreEqual("windows", service.InitializationMetadata?.PlatformFamily);

        connection.Handler = (method, _) => method == "initialize"
            ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(new { });
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        Assert.IsNotNull(service.InitializationMetadata);
        Assert.IsNull(service.InitializationMetadata?.CodexHome);
    }

    [TestMethod]
    public async Task KnownServerRequestsWithInvalidRequiredFieldsReturnInvalidParams()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        int approvalRequests = 0;
        int inputRequests = 0;
        service.ApprovalRequested += (_, _) =>
        {
            approvalRequests++;
            return Task.CompletedTask;
        };
        service.UserInputRequested += (_, _) =>
        {
            inputRequests++;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        (string Method, object Parameters)[] invalidRequests =
        [
            ("item/commandExecution/requestApproval", new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1" }),
            ("item/fileChange/requestApproval", new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1", startedAtMs = "now" }),
            ("item/permissions/requestApproval", new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1", cwd = "C:/work", permissions = new { } }),
            ("item/tool/requestUserInput", new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1", questions = Array.Empty<object>() }),
        ];

        foreach ((string method, object parameters) in invalidRequests)
        {
            JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() =>
                connection.EmitRequestAsync("invalid-1", method, parameters));
            Assert.AreEqual(-32602, exception.Code, method);
        }

        Assert.AreEqual(0, approvalRequests);
        Assert.AreEqual(0, inputRequests);
    }

    [TestMethod]
    public async Task CompletedBeforeTurnStartResponseIsNotRevivedByLateStartedNotification()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "turn/start")
                {
                    requestStarted.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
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

        Task<string> start = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" },
            CancellationToken.None);
        await requestStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } });
        response.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }));

        Assert.AreEqual("turn-1", await start);
        Assert.IsNull(service.ActiveTurnId);
        int startedEvents = events.Count(item => item.Kind == ConversationEventKind.TurnStarted);
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-1", turn = new { id = "turn-1" } });
        Assert.IsNull(service.ActiveTurnId);
        Assert.AreEqual(startedEvents, events.Count(item => item.Kind == ConversationEventKind.TurnStarted));
    }

    [TestMethod]
    public async Task OtherThreadOrTurnCompletionDoesNotChangeCurrentTurn()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" },
            CancellationToken.None);

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-2", turn = new { id = "turn-1", status = "completed" } });
        Assert.AreEqual("turn-1", service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-2", status = "completed" } });
        Assert.AreEqual("turn-1", service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } });
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } });
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task CompletionByRootTurnIdClearsActiveTurnAndGuardsBothAliases()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-id", rootTurnId = "root-id" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);
        Assert.AreEqual("turn-id", service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "root-id", status = "completed" } });

        Assert.IsNull(service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-1", turn = new { id = "turn-id", rootTurnId = "root-id" } });
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task CompletionByTurnIdGuardsTheOtherActiveAlias()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-id", rootTurnId = "root-id" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-id", status = "completed" } });

        Assert.IsNull(service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-1", turn = new { id = "root-id" } });

        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task ResumingDifferentThreadClearsPreviousActiveTurn()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "old-turn" } }),
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-2" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);
        Assert.AreEqual("old-turn", service.ActiveTurnId);

        await service.ResumeThreadAsync("thread-2", CancellationToken.None);

        Assert.AreEqual("thread-2", service.ActiveThreadId);
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task StartingNewThreadClearsPreviousActiveTurn()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1" } }),
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "old-turn" } }),
                "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-2" } }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("thread-1", CancellationToken.None);
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-1", Text = "hello" }, CancellationToken.None);
        Assert.AreEqual("old-turn", service.ActiveTurnId);

        await service.StartThreadAsync(CancellationToken.None);

        Assert.AreEqual("thread-2", service.ActiveThreadId);
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task InlineReviewResponseDoesNotReviveTurnCompletedBeforeResponse()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "review/start")
                {
                    reviewStarted.TrySetResult();
                    return reviewResponse.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<StartReviewResult> start = service.StartReviewAsync(
            new StartReviewRequest
            {
                ThreadId = "thread-1",
                Placement = ReviewPlacement.CurrentThread,
                Target = new ReviewTarget { Kind = ReviewTargetKind.BaseBranch, Value = "main" },
            },
            CancellationToken.None);
        await reviewStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "review-root", status = "completed" } });
        reviewResponse.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            reviewThreadId = "thread-1",
            turn = new { id = "review-turn", rootTurnId = "review-root" },
        }));

        Assert.AreEqual("review-turn", (await start).TurnId);
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task InlineReviewWithCompletedResponseClearsPreviousActiveAliasesOnSameThread()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, parameters, _) =>
            {
                if (method == "review/start")
                {
                    reviewStarted.TrySetResult();
                    return reviewResponse.Task;
                }

                return Task.FromResult(method == "turn/start"
                    ? JsonSerializer.SerializeToElement(new { turn = new { id = "previous-turn", rootTurnId = "previous-root" } })
                    : JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" },
            CancellationToken.None);

        Task<StartReviewResult> start = service.StartReviewAsync(
            new StartReviewRequest
            {
                ThreadId = "thread-1",
                Placement = ReviewPlacement.CurrentThread,
                Target = new ReviewTarget { Kind = ReviewTargetKind.BaseBranch, Value = "main" },
            },
            CancellationToken.None);
        await reviewStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "completed-review-turn", status = "completed" } });
        reviewResponse.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            reviewThreadId = "thread-1",
            turn = new { id = "completed-review-turn" },
        }));

        Assert.AreEqual("completed-review-turn", (await start).TurnId);
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task InlineReviewReservesThreadAgainstDeleteUntilItsTurnCompletes()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "review/start")
                {
                    reviewStarted.TrySetResult();
                    return reviewResponse.Task;
                }

                return Task.FromResult(method == "thread/turns/list"
                    ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                    : JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<StartReviewResult> review = service.StartReviewAsync(InlineReviewRequest(), CancellationToken.None);
        await reviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method is "thread/turns/list" or "thread/delete"));

        reviewResponse.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            reviewThreadId = "thread-1",
            turn = new { id = "review-turn" },
        }));
        Assert.AreEqual("review-turn", (await review).TurnId);
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/delete"));

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "review-turn", status = "completed" } });

        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task InlineReviewRemoteRejectionReleasesPendingMutationReservation()
    {
        int reviewAttempts = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "review/start" && Interlocked.Increment(ref reviewAttempts) == 1)
                {
                    return Task.FromException<JsonElement>(new JsonRpcRemoteException(-32000, "rejected"));
                }

                return Task.FromResult(method == "thread/turns/list"
                    ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                    : JsonSerializer.SerializeToElement(new { reviewThreadId = "thread-1" }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.StartReviewAsync(
            InlineReviewRequest(),
            CancellationToken.None));
        StartReviewResult retry = await service.StartReviewAsync(InlineReviewRequest(), CancellationToken.None);
        Assert.AreEqual("thread-1", retry.ReviewThreadId);

        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
        Assert.AreEqual(1, connection.Requests.Count(item => item.Method == "thread/delete"));
    }

    [TestMethod]
    public async Task InlineReviewUnknownOutcomeRemainsBusyUntilCompletionNotification()
    {
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => method == "review/start"
                ? Task.FromException<JsonElement>(new IOException("connection lost"))
                : Task.FromResult(method == "thread/turns/list"
                    ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                    : JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<TurnStartOutcomeUnknownException>(() => service.StartReviewAsync(
            InlineReviewRequest(),
            CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None));
        Assert.AreEqual(0, connection.Requests.Count(item => item.Method == "thread/delete"));

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "review-turn", status = "completed" } });

        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
    }

    [TestMethod]
    public async Task OtherThreadTurnsRemainBusyByIdentityWithoutChangingActivePresentation()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "active-turn" } }),
                "thread/turns/list" => JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-a", Text = "active" },
            CancellationToken.None);

        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-b", turn = new { id = "older-turn", rootTurnId = "root-b" } });
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-b", turn = new { id = "newer-turn", rootTurnId = "root-b" } });

        Assert.AreEqual("thread-a", service.ActiveThreadId);
        Assert.AreEqual("active-turn", service.ActiveTurnId);
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-b", UserConfirmed = true },
            CancellationToken.None));

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-b", turn = new { id = "older-turn", rootTurnId = "root-b", status = "completed" } });
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-b", UserConfirmed = true },
            CancellationToken.None));

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-b", turn = new { id = "newer-turn", rootTurnId = "root-b", status = "completed" } });
        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-b", UserConfirmed = true },
            CancellationToken.None);

        Assert.IsTrue(deletion.Succeeded);
        Assert.AreEqual("thread-a", service.ActiveThreadId);
        Assert.AreEqual("active-turn", service.ActiveTurnId);
    }

    [TestMethod]
    public async Task InlineReviewDoesNotOverwriteAnotherThreadsPendingTurnStart()
    {
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reviewCalls = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "turn/start")
                {
                    turnStarted.TrySetResult();
                    return turnResponse.Task;
                }

                if (method == "review/start")
                {
                    Interlocked.Increment(ref reviewCalls);
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<string> turn = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-a", Text = "hello" },
            CancellationToken.None);
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.StartReviewAsync(
            InlineReviewRequest("thread-b"),
            CancellationToken.None));
        Assert.AreEqual(0, reviewCalls);

        turnResponse.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-a" } }));
        Assert.AreEqual("turn-a", await turn);
        Assert.AreEqual("thread-a", service.ActiveThreadId);
        Assert.AreEqual("turn-a", service.ActiveTurnId);
    }

    [TestMethod]
    public async Task OtherThreadBusyStateClearsWhenCompletionHasNoIdentity()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-other", turn = new { id = "turn-one", rootTurnId = "root-one" } });
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-other", turn = new { id = "turn-two", rootTurnId = "root-one" } });
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-other", UserConfirmed = true },
            CancellationToken.None));

        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-other" });

        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-other", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
    }

    [TestMethod]
    public async Task OtherThreadBusyRootStateClearsWhenCompletionOmitsTurnId()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-other", turn = new { id = "turn-one", rootTurnId = "shared-root" } });
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-other", turn = new { id = "turn-two", rootTurnId = "shared-root" } });
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-other", UserConfirmed = true },
            CancellationToken.None));

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-other", turn = new { rootTurnId = "shared-root", status = "completed" } });

        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-other", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
    }

    [TestMethod]
    public async Task InlineReviewCancellationIsPreservedAndRetainsBusyStateUntilCompletion()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, token) => method == "review/start"
                ? StartCancellableReviewAsync(reviewStarted, token)
                : Task.FromResult(method == "thread/turns/list"
                    ? JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() })
                    : JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<StartReviewResult> review = service.StartReviewAsync(InlineReviewRequest(), cancellation.Token);
        await reviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => review);
        await Assert.ThrowsExactlyAsync<ThreadMutationPreDispatchRejectedException>(() => service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None));

        await connection.EmitNotificationAsync("turn/completed", new { threadId = "thread-1" });
        ThreadMutationResult deletion = await service.DeleteThreadAsync(
            new ThreadMutationRequest { ThreadId = "thread-1", UserConfirmed = true },
            CancellationToken.None);
        Assert.IsTrue(deletion.Succeeded);
    }

    private static async Task<JsonElement> StartCancellableReviewAsync(
        TaskCompletionSource reviewStarted,
        CancellationToken cancellationToken)
    {
        reviewStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return JsonSerializer.SerializeToElement(new { });
    }

    [TestMethod]
    public async Task StartReviewNewThreadResponseWithCompletedRootDoesNotReviveTurn()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection();
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(
            connection,
            ReviewThreadResponse("thread-review"));
        connection.AsyncHandler = (method, parameters, _) =>
        {
            if (method == "review/start")
            {
                reviewStarted.TrySetResult();
                return reviewResponse.Task;
            }

            return Task.FromResult(connection.Handler(method, parameters));
        };

        Task<StartReviewResult> start = service.StartReviewAsync(NewThreadReview(), CancellationToken.None);
        await reviewStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-review", turn = new { id = "review-root", status = "completed" } });
        reviewResponse.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            turn = new { id = "review-turn", rootTurnId = "review-root" },
        }));

        Assert.AreEqual("review-turn", (await start).TurnId);
        Assert.AreEqual("thread-review", service.ActiveThreadId);
        Assert.IsNull(service.ActiveTurnId);
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-review", turn = new { id = "review-turn", rootTurnId = "review-root" } });
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task StartReviewNewThread_SelectionChangedAfterReviewStartPreservesStartedResult()
    {
        var reviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingConnection();
        int threadStarts = 0;
        await using CodexSessionService service = await StartSourceThreadForReviewAsync(
            connection,
            ReviewThreadResponse("thread-review"));
        connection.AsyncHandler = (method, parameters, _) =>
        {
            if (method == "review/start")
            {
                reviewStarted.TrySetResult();
                return reviewResponse.Task;
            }

            if (method == "thread/start" && Interlocked.Increment(ref threadStarts) > 1)
            {
                return Task.FromResult(ReviewThreadResponse("thread-new"));
            }

            return Task.FromResult(connection.Handler(method, parameters));
        };

        Task<StartReviewResult> review = service.StartReviewAsync(NewThreadReview(), CancellationToken.None);
        await reviewStarted.Task;
        ThreadSummary selected = await service.StartThreadAsync(CancellationToken.None);
        reviewResponse.TrySetResult(JsonSerializer.SerializeToElement(new
        {
            turn = new { id = "review-turn" },
        }));

        StartReviewResult result = await review;
        Assert.AreEqual("thread-new", selected.Id);
        Assert.AreEqual("thread-new", service.ActiveThreadId);
        Assert.AreEqual(ReviewStartOutcome.Started, result.Outcome);
        Assert.AreEqual("thread-review", result.CreatedThread?.Id);
        Assert.IsFalse(result.CreatedThread?.EffectiveApprovalState?.IsConfirmed ?? true,
            "A stale review response must not publish permission evidence or replace the newer selection.");
    }

    [TestMethod]
    public async Task OldGenerationResponseAndNotificationCannotChangeCurrentState()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldConnection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method == "turn/start")
                {
                    requestStarted.TrySetResult();
                    return response.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };
        var currentConnection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(oldConnection, Options(), CancellationToken.None);
        Task<string> oldStart = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "old-thread", Text = "hello" },
            CancellationToken.None);
        await requestStarted.Task;

        await service.InitializeAsync(currentConnection, Options(), CancellationToken.None);
        await oldConnection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "old-thread", turn = new { id = "old-turn" } });
        response.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "old-turn" } }));

        TurnStartOutcomeUnknownException failure = await Assert.ThrowsExactlyAsync<TurnStartOutcomeUnknownException>(() => oldStart);
        Assert.IsTrue(failure.InnerException is JsonRpcConnectionClosedException);
        Assert.IsNull(service.ActiveThreadId);
        Assert.IsNull(service.ActiveTurnId);
    }

    [TestMethod]
    public async Task ConnectionCloseReleasesApprovalWithoutStaleResolvedNotification()
    {
        var connection = new RecordingConnection();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService();
        int resolved = 0;
        service.ApprovalRequested += (_, _) =>
        {
            requested.TrySetResult();
            return Task.CompletedTask;
        };
        service.ApprovalResolved += (_, _) =>
        {
            resolved++;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<JsonElement> pending = connection.EmitRequestAsync(
            "approval-1",
            "item/commandExecution/requestApproval",
            new { command = "dotnet build", threadId = "thread-1", turnId = "turn-1", itemId = "item-1", startedAtMs = 1L });
        await requested.Task;
        connection.EmitClosed();

        await Assert.ThrowsExactlyAsync<JsonRpcRequestResolvedException>(() => pending);
        Assert.AreEqual(0, resolved);
    }

    [TestMethod]
    public async Task ConnectionCloseReleasesUserInputAndEmitsResolvedOnce()
    {
        var connection = new RecordingConnection();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService();
        int resolved = 0;
        service.UserInputRequested += (_, _) =>
        {
            requested.TrySetResult();
            return Task.CompletedTask;
        };
        service.UserInputResolved += (_, _) =>
        {
            resolved++;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<JsonElement> pending = connection.EmitRequestAsync(
            "input-1",
            "item/tool/requestUserInput",
            new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                itemId = "item-1",
                isBlocking = true,
                questions = new[]
                {
                    new { id = "choice", header = "Choice", question = "Pick one", options = (object?)null },
                },
            });
        await requested.Task;
        connection.EmitClosed();

        await Assert.ThrowsExactlyAsync<JsonRpcRequestResolvedException>(() => pending);
        Assert.AreEqual(1, resolved);
    }

    [TestMethod]
    public async Task OldResolvedEventCannotResolveSameRequestIdInNewGeneration()
    {
        var oldConnection = new RecordingConnection();
        var currentConnection = new RecordingConnection();
        var requestSignals = new Queue<TaskCompletionSource>();
        var firstRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        requestSignals.Enqueue(firstRequested);
        requestSignals.Enqueue(secondRequested);
        await using var service = CreateService();
        int resolved = 0;
        string? oldClientRequestId = null;
        string? currentClientRequestId = null;
        service.ApprovalResolved += (_, _) =>
        {
            resolved++;
            return Task.CompletedTask;
        };
        int requestCount = 0;
        service.ApprovalRequested += (request, _) =>
        {
            if (requestCount++ == 0)
            {
                oldClientRequestId = request.RequestId;
            }
            else if (requestCount == 2)
            {
                currentClientRequestId = request.RequestId;
            }
            requestSignals.Dequeue().TrySetResult();
            return Task.CompletedTask;
        };
        await service.InitializeAsync(oldConnection, Options(), CancellationToken.None);

        object parameters = new { command = "dotnet build", threadId = "thread-1", turnId = "turn-1", itemId = "item-1", startedAtMs = 1L };
        Task<JsonElement> oldRequest = oldConnection.EmitRequestAsync("same-id", "item/commandExecution/requestApproval", parameters);
        await firstRequested.Task;
        await service.InitializeAsync(currentConnection, Options(), CancellationToken.None);
        await Assert.ThrowsExactlyAsync<JsonRpcRequestResolvedException>(() => oldRequest);
        Assert.AreEqual(0, resolved);

        Task<JsonElement> currentRequest = currentConnection.EmitRequestAsync("same-id", "item/commandExecution/requestApproval", parameters);
        await secondRequested.Task;
        await oldConnection.EmitNotificationAsync("serverRequest/resolved", new { requestId = "same-id" });
        Assert.IsFalse(currentRequest.IsCompleted);
        Assert.IsNotNull(oldClientRequestId);
        await service.ResolveApprovalAsync(
            new ResolveApprovalRequest { RequestId = oldClientRequestId!, Decision = ApprovalDecision.Accept },
            CancellationToken.None);
        Assert.IsFalse(currentRequest.IsCompleted);
        Assert.IsNotNull(currentClientRequestId);
        await service.ResolveApprovalAsync(
            new ResolveApprovalRequest { RequestId = currentClientRequestId!, Decision = ApprovalDecision.Accept },
            CancellationToken.None);
        Assert.AreEqual("accept", (await currentRequest).GetProperty("decision").GetString());
        Assert.AreEqual(1, resolved);
    }

    [TestMethod]
    public async Task UnknownNotificationIsNotProjectedToConversationObservers()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        events.Clear();

        await connection.EmitNotificationAsync("future/notification", new { secret = "do-not-project" });

        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    public async Task TurnCompletedCarriesTurnIdFromWireShape()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "turn/start"
                ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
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
        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "hello" },
            CancellationToken.None);

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } });

        Assert.IsNull(service.ActiveTurnId);
        ConversationEvent completed = events.Single(item => item.Kind == ConversationEventKind.TurnCompleted);
        Assert.AreEqual("turn-1", completed.TurnId);
    }

    [TestMethod]
    [DataRow("completed", TurnCompletionStatus.Completed)]
    [DataRow("interrupted", TurnCompletionStatus.Interrupted)]
    [DataRow("failed", TurnCompletionStatus.Failed)]
    [DataRow("futureStatus", TurnCompletionStatus.Unknown)]
    [DataRow(null, TurnCompletionStatus.Unknown)]
    public async Task TurnCompletedProjectsOnlyKnownCompletionStatuses(string? status, TurnCompletionStatus expected)
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        var events = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            events.Add(value);
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        events.Clear();

        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-1", turn = new { id = "turn-1", status } });

        ConversationEvent completed = events.Single(item => item.Kind == ConversationEventKind.TurnCompleted);
        Assert.AreEqual(expected, completed.CompletionStatus);
    }

    [TestMethod]
    public async Task TurnStartedForNewThreadBeforeStartResponseIsNotSuppressed()
    {
        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method != "turn/start")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                }

                if (Interlocked.Increment(ref starts) == 1)
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-a" } }));
                }

                secondRequestStarted.TrySetResult();
                return secondResponse.Task;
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
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-a", Text = "first" }, CancellationToken.None);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-a", turn = new { id = "turn-a", status = "completed" } });

        Task<string> second = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-b", Text = "second" },
            CancellationToken.None);
        await secondRequestStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/started",
            new { threadId = "thread-b", turn = new { id = "turn-b" } });

        Assert.AreEqual("turn-b", service.ActiveTurnId);
        Assert.IsTrue(events.Any(item => item.Kind == ConversationEventKind.TurnStarted && item.TurnId == "turn-b"));

        secondResponse.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-b" } }));
        Assert.AreEqual("turn-b", await second);
        Assert.AreEqual("thread-b", service.ActiveThreadId);
        Assert.AreEqual("turn-b", service.ActiveTurnId);
    }

    [TestMethod]
    public async Task NewThreadCompletionBeforeStartResponseIsNotRevived()
    {
        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var connection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) =>
            {
                if (method != "turn/start")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                }

                if (Interlocked.Increment(ref starts) == 1)
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-a" } }));
                }

                secondRequestStarted.TrySetResult();
                return secondResponse.Task;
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
        await service.StartTurnAsync(new StartTurnRequest { ThreadId = "thread-a", Text = "first" }, CancellationToken.None);
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-a", turn = new { id = "turn-a", status = "completed" } });

        Task<string> second = service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-b", Text = "second" },
            CancellationToken.None);
        await secondRequestStarted.Task;
        await connection.EmitNotificationAsync(
            "turn/completed",
            new { threadId = "thread-b", turn = new { id = "turn-b", status = "completed" } });
        secondResponse.TrySetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-b" } }));

        Assert.AreEqual("turn-b", await second);
        Assert.IsNull(service.ActiveTurnId);
        Assert.IsTrue(events.Any(item => item.Kind == ConversationEventKind.TurnCompleted && item.TurnId == "turn-b"));
    }

    [TestMethod]
    public async Task NumericServerRequestResolvedReleasesPendingApproval()
    {
        var connection = new RecordingConnection();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService();
        int resolved = 0;
        string? resolvedThreadId = null;
        service.ApprovalRequested += (_, _) =>
        {
            requested.TrySetResult();
            return Task.CompletedTask;
        };
        service.ApprovalResolved += (resolution, _) =>
        {
            resolved++;
            resolvedThreadId = resolution.ThreadId;
            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<JsonElement> pending = connection.EmitRequestAsync(
            7L,
            "item/commandExecution/requestApproval",
            new { command = "dotnet build", threadId = "thread-1", turnId = "turn-1", itemId = "item-1", startedAtMs = 1L });
        await requested.Task;
        await connection.EmitNotificationAsync("serverRequest/resolved", new { threadId = "thread-1", requestId = 7L });

        await Assert.ThrowsExactlyAsync<JsonRpcRequestResolvedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, resolved);
        Assert.AreEqual("thread-1", resolvedThreadId,
            "The resolved event preserves the source conversation for UI card scoping.");
    }

    [TestMethod]
    public async Task UnmappableAttachmentIsRejectedBeforeTurnStart()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-map-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        string inside = Path.Combine(workspace, "inside.txt");
        string outside = Path.Combine(root, "outside.txt");
        File.WriteAllText(inside, "inside");
        File.WriteAllText(outside, "outside");
        try
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method == "turn/start"
                    ? JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } })
                    : JsonSerializer.SerializeToElement(new { }),
            };
            await using var service = CreateService();
            WorkerOptions options = Options(workspace);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            AttachmentRejectedException rejected = await Assert.ThrowsExactlyAsync<AttachmentRejectedException>(() =>
                service.StartTurnAsync(
                    new StartTurnRequest
                    {
                        ThreadId = "thread-1",
                        Text = "hello",
                        Attachments = [new AttachmentInfo(outside, "mention")],
                    },
                    CancellationToken.None));
            StringAssert.Contains(rejected.Message, "outside.txt");
            Assert.IsFalse(connection.Requests.Any(item => item.Method == "turn/start"));

            await service.StartTurnAsync(
                new StartTurnRequest
                {
                    ThreadId = "thread-1",
                    Text = "hello",
                    Attachments = [new AttachmentInfo(inside, "mention")],
                },
                CancellationToken.None);
            string json = ParametersFor(connection, "turn/start").GetRawText();
            StringAssert.Contains(json, "/srv/workspace/inside.txt");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RemoteModeMapsWorkingDirectoryImagesAndIdeContextThroughTheSharedMapper()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-map-" + Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(root, "workspace");
        string source = Path.Combine(workspace, "src");
        Directory.CreateDirectory(source);
        string image = Path.Combine(workspace, "shot.png");
        string document = Path.Combine(source, "Program.cs");
        string referenced = Path.Combine(source, "Helper.cs");
        string outside = Path.Combine(root, "outside.cs");
        File.WriteAllText(image, "png");
        File.WriteAllText(document, "class Program {}");
        File.WriteAllText(referenced, "class Helper {}");
        File.WriteAllText(outside, "class Outside {}");
        try
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method switch
                {
                    "thread/start" => JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", cwd = "/srv/workspace" } }),
                    "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
                    _ => JsonSerializer.SerializeToElement(new { }),
                },
            };
            await using var service = CreateService();
            WorkerOptions options = Options(workspace);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            ThreadSummary thread = await service.StartThreadAsync(CancellationToken.None);
            await service.StartTurnAsync(
                new StartTurnRequest
                {
                    ThreadId = "thread-1",
                    Text = "inspect",
                    Attachments = [new AttachmentInfo(image, "image")],
                    IdeContext = new IdeContextInfo
                    {
                        ActiveDocumentPath = document,
                        ReferencedFilePaths = [referenced, outside],
                    },
                },
                CancellationToken.None);

            Assert.AreEqual("/srv/workspace", ParametersFor(connection, "thread/start").GetProperty("cwd").GetString());
            Assert.AreEqual(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(thread.Cwd!)));
            JsonElement[] input = ParametersFor(connection, "turn/start").GetProperty("input").EnumerateArray().ToArray();
            JsonElement localImage = input.Single(item => item.GetProperty("type").GetString() == "localImage");
            Assert.AreEqual("/srv/workspace/shot.png", localImage.GetProperty("path").GetString());
            string json = ParametersFor(connection, "turn/start").GetRawText();
            StringAssert.Contains(json, "/srv/workspace/src/Program.cs");
            StringAssert.Contains(json, "/srv/workspace/src/Helper.cs");
            Assert.IsFalse(json.Contains("outside.cs", StringComparison.Ordinal));
            Assert.IsFalse(json.Contains(Path.GetFileName(root), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RemoteModeStartAndResumeKeepUnusedExperimentalPathsServerNative()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "codex-resume-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method switch
                {
                    "thread/start" or "thread/resume" => JsonSerializer.SerializeToElement(new
                    {
                        sandbox = new { type = "workspaceWrite", writableRoots = new[] { "/srv/workspace/shared" } },
                        runtimeWorkspaceRoots = new[] { "/srv/workspace", "/srv/workspace/shared" },
                        thread = new
                        {
                            id = "thread-1",
                            cwd = "/srv/workspace",
                            daybreakEnabled = true,
                            daybreakProgramPropagationEnrolled = true,
                        },
                    }),
                    _ => JsonSerializer.SerializeToElement(new { }),
                },
            };
            await using var service = CreateService();
            WorkerOptions options = Options(workspace, experimentalApi: true);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            ThreadSummary started = await service.StartThreadAsync(CancellationToken.None);
            ThreadSummary resumed = await service.ResumeThreadAsync("thread-1", CancellationToken.None);

            string localWorkspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            Assert.AreEqual(localWorkspace, Path.TrimEndingDirectorySeparator(Path.GetFullPath(started.Cwd!)));
            Assert.AreEqual(localWorkspace, Path.TrimEndingDirectorySeparator(Path.GetFullPath(resumed.Cwd!)));
            JsonElement startParameters = ParametersFor(connection, "thread/start");
            Assert.AreEqual("/srv/workspace", startParameters.GetProperty("cwd").GetString());
            Assert.IsFalse(ContainsJsonString(startParameters, localWorkspace));
            JsonElement resumeParameters = ParametersFor(connection, "thread/resume");
            Assert.AreEqual("thread-1", resumeParameters.GetProperty("threadId").GetString());
            Assert.IsTrue(resumeParameters.GetProperty("excludeTurns").GetBoolean());
            Assert.IsFalse(ContainsJsonString(resumeParameters, localWorkspace));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    public async Task RemoteModeThreadListShowsMappedWorkingDirectoryOrAFixedLabel()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "codex-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(workspace, "sub"));
        try
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method == "thread/list"
                    ? JsonSerializer.SerializeToElement(new
                    {
                        data = new[]
                        {
                            new { id = "thread-1", cwd = "/srv/workspace/sub" },
                            new { id = "thread-2", cwd = "/srv/other/secret" },
                        },
                    })
                    : JsonSerializer.SerializeToElement(new { }),
            };
            await using var service = CreateService();
            WorkerOptions options = Options(workspace);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            ThreadPage page = await service.ListThreadsAsync(null, CancellationToken.None);

            Assert.AreEqual(
                Path.Combine(Path.GetFullPath(workspace), "sub"),
                Path.GetFullPath(page.Threads[0].Cwd!));
            Assert.AreEqual(CodexSessionService.RemoteWorkingDirectoryLabel, page.Threads[1].Cwd);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    public async Task RemoteModeMapsPermissionProfileWorkingDirectory()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "codex-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var connection = new RecordingConnection();
            await using var service = CreateService();
            WorkerOptions options = Options(workspace, experimentalApi: true);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            await service.ListPermissionProfilesAsync(CancellationToken.None);

            Assert.AreEqual(
                "/srv/workspace",
                ParametersFor(connection, "permissionProfile/list").GetProperty("cwd").GetString());
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    public async Task RemoteModeBlocksApprovalForAnUnmappableServerPath()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "codex-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var connection = new RecordingConnection();
            await using var service = CreateService();
            var requests = new List<ApprovalRequest>();
            service.ApprovalRequested += (request, cancellationToken) =>
            {
                requests.Add(request);
                return service.ResolveApprovalAsync(
                    new ResolveApprovalRequest { RequestId = request.RequestId, Decision = ApprovalDecision.Cancel },
                    cancellationToken);
            };
            WorkerOptions options = Options(workspace);
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/workspace";
            await service.InitializeAsync(connection, options, CancellationToken.None);

            JsonElement blocked = await connection.EmitRequestAsync(
                "approval-1",
                "item/commandExecution/requestApproval",
                new { command = "ls", cwd = "/srv/other", itemId = "item-1", threadId = "thread-1", turnId = "turn-1", startedAtMs = 1L });
            await connection.EmitRequestAsync(
                "approval-2",
                "item/commandExecution/requestApproval",
                new { command = "ls", cwd = "/srv/workspace", itemId = "item-2", threadId = "thread-1", turnId = "turn-1", startedAtMs = 2L });

            // The unmappable request is declined without reaching the UI; the mapped one is shown
            // with its local working directory.
            Assert.AreEqual("decline", blocked.GetProperty("decision").GetString());
            ApprovalRequest shown = requests.Single();
            Assert.AreNotEqual("remote-path-unmappable", shown.RiskKey);
            Assert.IsFalse(shown.IsPolicyBlocked);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoalStopUsesCapturedConnectionAndDoesNotInterruptReplacementOwner()
    {
        var oldConnection = new RecordingConnection();
        var replacementConnection = new RecordingConnection
        {
            AsyncHandler = (method, _, _) => Task.FromResult(method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "goal-thread", preview = "goal" } })
                : JsonSerializer.SerializeToElement(new { })),
        };
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldConnection.AsyncHandler = async (method, _, _) =>
        {
            if (method == "thread/resume")
            {
                return JsonSerializer.SerializeToElement(new { thread = new { id = "goal-thread", preview = "goal" } });
            }
 
            if (method == "thread/goal/get")
            {
                return JsonSerializer.SerializeToElement(new
                {
                    goal = new { threadId = "goal-thread", objective = "Keep working", status = "active", tokenBudget = 500L, tokensUsed = 12L },
                });
            }

            if (method == "thread/goal/set")
            {
                pauseEntered.TrySetResult();
                await releasePause.Task;
                return JsonSerializer.SerializeToElement(new
                {
                    goal = new { threadId = "goal-thread", objective = "Keep working", status = "paused", tokenBudget = 500L, tokensUsed = 12L },
                });
            }

            return JsonSerializer.SerializeToElement(new { });
        };

        await using var service = CreateService();
        await service.InitializeAsync(oldConnection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("goal-thread", CancellationToken.None);
        await oldConnection.EmitNotificationAsync("turn/started", new { threadId = "goal-thread", turn = new { id = "autonomous-turn" } });

        Task<StopThreadGoalResult> stop = service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);
        Task<StopThreadGoalResult>? duplicate = null;
        try
        {
            await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            duplicate = service.StopThreadGoalAsync(
                new StopThreadGoalRequest { ThreadId = "goal-thread" },
                CancellationToken.None);
            Assert.IsFalse(duplicate.IsCompleted, "An overlapping stop waits instead of reporting a failure it never had.");
            Assert.AreEqual(1, oldConnection.Requests.Count(request => request.Method == "thread/goal/get"));
            Assert.AreEqual(1, oldConnection.Requests.Count(request => request.Method == "thread/goal/set"));
            await service.InitializeAsync(replacementConnection, Options(), CancellationToken.None);

            // The replacement owner rejoins the same thread while the duplicate is still queued.
            await service.ResumeThreadAsync("goal-thread", CancellationToken.None);
            await replacementConnection.EmitNotificationAsync("turn/started", new { threadId = "goal-thread", turn = new { id = "replacement-turn" } });
        }
        finally
        {
            releasePause.TrySetResult();
        }

        await Assert.ThrowsExactlyAsync<JsonRpcConnectionClosedException>(() => stop);

        // The queued duplicate stays bound to the replaced owner; it never reaches the new connection.
        await Assert.ThrowsExactlyAsync<JsonRpcConnectionClosedException>(() => duplicate!);
        Assert.IsFalse(oldConnection.Requests.Any(request => request.Method == "turn/interrupt"));
        Assert.IsFalse(replacementConnection.Requests.Any(request =>
            request.Method is "thread/goal/get" or "thread/goal/set" or "turn/interrupt"));
    }

    [TestMethod]
    public async Task GoalStopCanReadPausedGoalWhenGatewayCredentialIsRequired()
    {
        var connection = new RecordingConnection
        {
            GatewayOAuthReadResponse = JsonSerializer.SerializeToElement(new
            {
                providerId = "test-provider",
                providerName = "Test provider",
                required = false,
                status = (string?)null,
            }),
            Handler = (method, _) => method switch
            {
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "goal-thread", preview = "goal" } }),
                "thread/goal/get" => JsonSerializer.SerializeToElement(new
                {
                    goal = new { threadId = "goal-thread", objective = "Keep working", status = "paused", tokenBudget = 500L, tokensUsed = 12L },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("goal-thread", CancellationToken.None);
        connection.GatewayOAuthReadResponse = JsonSerializer.SerializeToElement(new
        {
            providerId = "test-provider",
            providerName = "Test provider",
            required = true,
            status = "notReady",
        });
        await service.ReadGatewayOAuthAsync(CancellationToken.None);
        await connection.EmitNotificationAsync("turn/started", new { threadId = "goal-thread", turn = new { id = "paused-goal-turn" } });

        StopThreadGoalResult result = await service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);

        Assert.IsTrue(service.GatewayOAuthRequired);
        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(ThreadGoalStatus.Paused, result.Goal?.Status);
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "thread/goal/get"));
        Assert.AreEqual(GoalStopStepOutcome.NotRequired, result.PauseOutcome);
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "thread/goal/set"));

        // A retry after a successful pause still interrupts the same-thread turn.
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        Assert.AreEqual("paused-goal-turn", result.TurnId);
    }

    [TestMethod]
    public async Task GoalStopSendsStatusOnlyPauseBeforeInterruptingTheLatestTurn()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(
            method => method == "thread/goal/set" ? GoalResponse("paused") : null);

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        Assert.AreEqual("goal-turn", result.TurnId);
        CollectionAssert.AreEqual(
            new[] { "thread/goal/get", "thread/goal/set", "turn/interrupt" },
            GoalStopMethods(connection));
        JsonElement pause = ParametersFor(connection, "thread/goal/set");
        Assert.AreEqual("paused", pause.GetProperty("status").GetString());
        Assert.IsFalse(pause.TryGetProperty("objective", out _), "A status-only pause preserves the objective.");
        Assert.AreEqual("user", pause.GetProperty("origin").GetString(), "Goal Stop is an explicit user action.");
        Assert.IsFalse(pause.TryGetProperty("tokenBudget", out _), "A status-only pause preserves the budget.");
    }

    [TestMethod]
    public async Task GoalStopStillInterruptsWhenPauseTimesOut()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(
            method => method == "thread/goal/set" ? throw new TaskCanceledException("request timed out") : null);

        Assert.AreEqual(GoalStopStepOutcome.OutcomeUnknown, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "thread/goal/set"), "A timed-out pause is never retried automatically.");
    }

    [TestMethod]
    public async Task GoalStopStillInterruptsWhenPauseIsRejected()
    {
        (StopThreadGoalResult result, _) = await RunGoalStopScenarioAsync(
            method => method == "thread/goal/set" ? throw new JsonRpcRemoteException(-32000, "rejected") : null);

        Assert.AreEqual(GoalStopStepOutcome.Failed, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        Assert.AreEqual(ThreadGoalStatus.Active, result.Goal?.Status, "A failed pause is never reported as Paused.");
    }

    [TestMethod]
    public async Task GoalStopKeepsPauseWhenInterruptIsRejected()
    {
        (StopThreadGoalResult result, _) = await RunGoalStopScenarioAsync(method => method switch
        {
            "thread/goal/set" => GoalResponse("paused"),
            "turn/interrupt" => throw new JsonRpcRemoteException(-32000, "rejected"),
            _ => null,
        });

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Failed, result.InterruptOutcome);
        Assert.AreEqual(ThreadGoalStatus.Paused, result.Goal?.Status);
    }

    [TestMethod]
    public async Task GoalStopReportsInterruptTimeoutAsUnknown()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(method => method switch
        {
            "thread/goal/set" => GoalResponse("paused"),
            "turn/interrupt" => throw new TaskCanceledException("request timed out"),
            _ => null,
        });

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.OutcomeUnknown, result.InterruptOutcome);
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "turn/interrupt"));
    }

    [TestMethod]
    public async Task GoalStopAttemptsPauseAndInterruptWhenGoalReadFails()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(method => method switch
        {
            "thread/goal/get" => throw new JsonRpcRemoteException(-32000, "read failed"),
            "thread/goal/set" => GoalResponse("paused"),
            _ => null,
        });

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        CollectionAssert.AreEqual(
            new[] { "thread/goal/get", "thread/goal/set", "turn/interrupt" },
            GoalStopMethods(connection));
    }

    [TestMethod]
    public async Task GoalStopInterruptsTheTurnWhenTheGoalAlreadyCompleted()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(
            method => method == "thread/goal/get" ? GoalResponse("complete") : null);

        Assert.AreEqual(GoalStopStepOutcome.NotRequired, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.InterruptOutcome);
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "thread/goal/set"));
    }

    [TestMethod]
    public async Task GoalStopBetweenTurnsPausesWithoutInterrupting()
    {
        (StopThreadGoalResult result, RecordingConnection connection) = await RunGoalStopScenarioAsync(
            method => method == "thread/goal/set" ? GoalResponse("paused") : null,
            startTurn: false);

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, result.PauseOutcome);
        Assert.AreEqual(GoalStopStepOutcome.NotRequired, result.InterruptOutcome);
        Assert.IsNull(result.TurnId);
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "turn/interrupt"));
    }

    [TestMethod]
    public async Task GoalStopAfterTimedOutTurnStartReportsUnknownUntilTheTurnIsObserved()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "thread/resume" => JsonSerializer.SerializeToElement(new { thread = new { id = "goal-thread", preview = "goal" } }),
                "turn/start" => throw new TaskCanceledException("request timed out"),
                "thread/goal/get" => GoalResponse("active"),
                "thread/goal/set" => GoalResponse("paused"),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("goal-thread", CancellationToken.None);
        await Assert.ThrowsExactlyAsync<TurnStartOutcomeUnknownException>(() => service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "goal-thread", Text = "hello" },
            CancellationToken.None));

        StopThreadGoalResult beforeStarted = await service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);

        Assert.AreEqual(GoalStopStepOutcome.OutcomeUnknown, beforeStarted.InterruptOutcome, "A timed-out start may have created a server turn.");
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "turn/interrupt"));

        await connection.EmitNotificationAsync("turn/started", new { threadId = "goal-thread", turn = new { id = "late-turn" } });
        StopThreadGoalResult afterStarted = await service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);

        Assert.AreEqual(GoalStopStepOutcome.Succeeded, afterStarted.InterruptOutcome);
        Assert.AreEqual("late-turn", afterStarted.TurnId);

        await connection.EmitNotificationAsync("turn/completed", new { threadId = "goal-thread", turn = new { id = "late-turn" } });
        StopThreadGoalResult afterCompleted = await service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);

        Assert.AreEqual(GoalStopStepOutcome.NotRequired, afterCompleted.InterruptOutcome);
    }

    private static async Task<(StopThreadGoalResult Result, RecordingConnection Connection)> RunGoalStopScenarioAsync(
        Func<string, JsonElement?> respond,
        bool startTurn = true)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/resume"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "goal-thread", preview = "goal" } })
                : respond(method) ?? (method == "thread/goal/get" ? GoalResponse("active") : JsonSerializer.SerializeToElement(new { })),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.ResumeThreadAsync("goal-thread", CancellationToken.None);
        if (startTurn)
        {
            await connection.EmitNotificationAsync("turn/started", new { threadId = "goal-thread", turn = new { id = "goal-turn" } });
        }

        StopThreadGoalResult result = await service.StopThreadGoalAsync(
            new StopThreadGoalRequest { ThreadId = "goal-thread" },
            CancellationToken.None);
        return (result, connection);
    }

    private static JsonElement GoalResponse(string status)
        => JsonSerializer.SerializeToElement(new
        {
            goal = new { threadId = "goal-thread", objective = "Keep working", status, tokenBudget = 500L, tokensUsed = 12L },
        });

    private static string[] GoalStopMethods(RecordingConnection connection)
        => connection.Requests
            .Select(request => request.Method)
            .Where(method => method is "thread/goal/get" or "thread/goal/set" or "turn/interrupt")
            .ToArray();

    private sealed class RecordingConnection : IJsonRpcConnection
    {
        public event Func<JsonRpcMessage, CancellationToken, Task>? NotificationReceived;

        public event Func<JsonRpcMessage, CancellationToken, Task<JsonElement>>? RequestReceived;

        public event EventHandler<Exception?>? Closed;

        public Func<string, object?, JsonElement> Handler { get; set; } = (_, _) => JsonSerializer.SerializeToElement(new { });

        public JsonElement GatewayOAuthReadResponse { get; set; } = JsonSerializer.SerializeToElement(new
        {
            providerId = "test-provider",
            providerName = "Test provider",
            required = false,
            status = (string?)null,
        });

        public Func<object?, CancellationToken, Task<JsonElement>>? GatewayOAuthReadHandler { get; set; }

        public Func<string, object?, CancellationToken, Task<JsonElement>>? AsyncHandler { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public List<RecordedNotification> Notifications { get; } = new();

        public string? LastCorrelatedRequestId { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<JsonElement> SendRequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Enqueue(new RecordedRequest(method, parameters, timeout));
            if (method == "account/gatewayOAuth/read")
            {
                return GatewayOAuthReadHandler?.Invoke(parameters, cancellationToken)
                    ?? Task.FromResult(GatewayOAuthReadResponse.Clone());
            }

            return ApplyUnconfiguredFixture(method, parameters,
                AsyncHandler?.Invoke(method, parameters, cancellationToken)
                ?? Task.FromResult(Handler(method, parameters)));
        }

        public Task<JsonElement> SendCorrelatedRequestAsync(string method, object? parameters, string requestId, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastCorrelatedRequestId = requestId;
            Requests.Enqueue(new RecordedRequest(method, parameters, timeout));
            return ApplyUnconfiguredFixture(method, parameters,
                AsyncHandler?.Invoke(method, parameters, cancellationToken)
                ?? Task.FromResult(Handler(method, parameters)));
        }

        public Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Notifications.Add(new RecordedNotification(method, parameters));
            return Task.CompletedTask;
        }

        public Task EmitNotificationAsync(string method, object parameters)
            => NotificationReceived?.Invoke(
                new JsonRpcMessage
                {
                    Method = method,
                    Params = JsonSerializer.SerializeToElement(parameters),
                },
                CancellationToken.None) ?? Task.CompletedTask;

        public Task<JsonElement> EmitRequestAsync(string id, string method, object parameters)
            => RequestReceived?.Invoke(
                new JsonRpcMessage
                {
                    Id = JsonSerializer.SerializeToElement(id),
                    Method = method,
                    Params = JsonSerializer.SerializeToElement(parameters),
                },
                CancellationToken.None)
                ?? Task.FromResult(JsonSerializer.SerializeToElement(new { }));

        public Task<JsonElement> EmitRequestAsync(long id, string method, object parameters)
            => RequestReceived?.Invoke(
                new JsonRpcMessage
                {
                    Id = JsonSerializer.SerializeToElement(id),
                    Method = method,
                    Params = JsonSerializer.SerializeToElement(parameters),
                },
                CancellationToken.None)
                ?? Task.FromResult(JsonSerializer.SerializeToElement(new { }));

        public void EmitClosed(Exception? exception = null) => Closed?.Invoke(this, exception);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async Task<JsonElement> ApplyUnconfiguredFixture(
            string method,
            object? parameters,
            Task<JsonElement> responseTask)
        {
            JsonElement response = await responseTask.ConfigureAwait(false);
            if (method == "initialize"
                && (response.ValueKind != JsonValueKind.Object
                    || !response.EnumerateObject().Any(property => property.Name is "userAgent" or "serverInfo")))
            {
                // A handler that does not model the server version gets a supported target server;
                // any other initialize fields it returns are kept.
                var initialize = response.ValueKind == JsonValueKind.Object
                    && response.EnumerateObject().Any(property => property.Name.StartsWith("platform", StringComparison.Ordinal) || property.Name == "codexHome")
                        ? System.Text.Json.Nodes.JsonNode.Parse(response.GetRawText())!.AsObject()
                        : new System.Text.Json.Nodes.JsonObject();
                initialize["userAgent"] = $"codex-cli/{SupportedCodexVersions.Target}";
                return JsonSerializer.SerializeToElement(initialize);
            }

            if (response.ValueKind != JsonValueKind.Object || response.EnumerateObject().Any())
            {
                return response;
            }

            return method switch
            {
                "model/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new { model = "model-a", isDefault = true },
                        new { model = "gpt-5", isDefault = false },
                        new { model = "gpt-5-codex", isDefault = false },
                        new { model = "model-x", isDefault = false },
                    },
                    nextCursor = (string?)null,
                }),
                "thread/turns/list" => JsonSerializer.SerializeToElement(new
                {
                    data = Array.Empty<object>(),
                    nextCursor = (string?)null,
                }),
                "thread/read" => JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = ReadStringParameter(parameters, "threadId") ?? "thread-1", model = "model-a" },
                }),
                "thread/start" => JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-1", model = "model-a" },
                }),
                _ => response,
            };
        }

        private static string? ReadStringParameter(object? parameters, string propertyName)
        {
            if (parameters is null)
            {
                return null;
            }

            JsonElement value = JsonSerializer.SerializeToElement(parameters);
            return value.TryGetProperty(propertyName, out JsonElement property)
                && property.ValueKind == JsonValueKind.String
                    ? property.GetString()
                    : null;
        }
    }

    private sealed record RecordedRequest(string Method, object? Parameters, TimeSpan Timeout);

    private sealed record RecordedNotification(string Method, object? Parameters);

    private sealed class NullSkillCatalogStore : ISkillCatalogStore
    {
        public int ReadCount { get; private set; }
        public int WriteCount { get; private set; }
        public int DeleteCount { get; private set; }

        public ValueTask<ListSkillsResult?> TryReadAsync(
            string workspace,
            string statePartitionKey,
            string? codexVersion,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            ReadCount++;
            return ValueTask.FromResult<ListSkillsResult?>(null);
        }

        public ValueTask WriteAsync(
            string workspace,
            string statePartitionKey,
            string? codexVersion,
            ListSkillsResult result,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            WriteCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string workspace, string statePartitionKey, CancellationToken cancellationToken)
        {
            DeleteCount++;
            return ValueTask.CompletedTask;
        }
    }
}
