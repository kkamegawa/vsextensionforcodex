using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

// Baseline behavior for presets, diagnostic ZIP saving, MCP runtime details,
// generated-image references, and authoritative resume settings.
public sealed partial class CodexSessionServiceTests
{
    private static readonly string[] AllPresetSlots = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];

    [TestMethod]
    [DataRow("0.169.0-alpha.3", "0.169.0", -1)]
    [DataRow("0.169.0-alpha.3", "0.169.0-alpha.10", -1)]
    [DataRow("0.169.0-alpha", "0.169.0-alpha.1", -1)]
    [DataRow("0.169.0-1", "0.169.0-alpha", -1)]
    [DataRow("0.169.0+build.1", "0.169.0+build.2", 0)]
    [DataRow("0.170.0", "0.169.9", 1)]
    public void CodexCliVersionUsesSemanticVersioningPrecedence(string left, string right, int expected)
    {
        int actual = CodexCliVersion.Parse(left).CompareTo(CodexCliVersion.Parse(right));

        Assert.AreEqual(expected, Math.Sign(actual));
    }

    [TestMethod]
    public async Task ListPresetsReadsLayersAndAppliesEditAndDeleteRules()
    {
        object? readParameters = null;
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method != "config/read")
            {
                return null;
            }

            readParameters = parameters;
            return JsonSerializer.SerializeToElement(new
            {
                config = new { },
                origins = new { },
                layers = new object[]
                {
                    Layer("sessionFlags", null, new { tui = new { presets = new Dictionary<string, object> { ["3"] = new { input = "/review", label = "" } } } }),
                    Layer("project", null, new { tui = new { presets = new Dictionary<string, object> { ["2"] = new { input = "project prompt", label = "Project" } } } }, disabledReason: "untrusted"),
                    Layer("user", "user-v1", new
                    {
                        tui = new
                        {
                            presets = new Dictionary<string, object>
                            {
                                ["1"] = new { input = "line one\n  line two ", label = "  Mine " },
                                ["3"] = new { input = "/status", label = "Shadowed" },
                                ["4"] = new { input = "!rm -rf", label = "Invalid" },
                            },
                        },
                    }),
                    Layer("system", null, new { tui = new { presets = new Dictionary<string, object> { ["5"] = new { input = "system prompt" } } } }),
                },
            });
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListPresetsResult result = await service.ListPresetsAsync(CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual("user-v1", result.UserLayerVersion);
        CollectionAssert.AreEqual(AllPresetSlots, result.Slots.Select(slot => slot.Slot).ToArray());
        using JsonDocument parameters = JsonDocument.Parse(JsonSerializer.Serialize(readParameters));
        Assert.IsTrue(parameters.RootElement.GetProperty("includeLayers").GetBoolean());

        PresetSlotInfo mine = result.Slots.Single(slot => slot.Slot == "1");
        Assert.AreEqual("line one\n  line two ", mine.Input, "Preset input keeps newlines and spaces.");
        Assert.AreEqual("Mine", mine.Label);
        Assert.AreEqual(PresetLayerKind.User, mine.SourceLayer);
        Assert.IsTrue(mine.CanEdit);
        Assert.IsTrue(mine.CanDelete);

        PresetSlotInfo disabledProject = result.Slots.Single(slot => slot.Slot == "2");
        Assert.AreEqual(PresetLayerKind.None, disabledProject.SourceLayer, "A disabled layer does not define slots.");
        Assert.IsTrue(disabledProject.CanEdit);
        Assert.IsFalse(disabledProject.CanDelete);

        PresetSlotInfo shadowed = result.Slots.Single(slot => slot.Slot == "3");
        Assert.AreEqual(PresetLayerKind.SessionFlags, shadowed.SourceLayer);
        Assert.AreEqual("/review", shadowed.Input);
        Assert.IsFalse(shadowed.CanEdit);
        Assert.IsFalse(shadowed.CanDelete);

        Assert.IsNull(result.Slots.Single(slot => slot.Slot == "4").Input, "An input the CLI would reject is not offered.");

        PresetSlotInfo system = result.Slots.Single(slot => slot.Slot == "5");
        Assert.AreEqual(PresetLayerKind.System, system.SourceLayer);
        Assert.IsFalse(system.CanEdit);
        Assert.IsFalse(system.CanDelete);
    }

    [TestMethod]
    public async Task WritePresetSendsOneReplaceEditWithTheObservedVersion()
    {
        var writes = new List<object?>();
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method == "config/batchWrite")
            {
                writes.Add(parameters);
                return JsonSerializer.SerializeToElement(new { status = "ok", version = "user-v2", filePath = "C:/codex/config.toml" });
            }

            return method == "config/read" ? UserOnlyPresetLayers("user-v1") : null;
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WritePresetResult saved = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "7", Input = "Explain this file", Label = null, ExpectedVersion = "user-v1" },
            CancellationToken.None);
        WritePresetResult deleted = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "1", Input = null, ExpectedVersion = "user-v1" },
            CancellationToken.None);

        Assert.AreEqual(WritePresetOutcome.Written, saved.Outcome);
        Assert.AreEqual(WritePresetOutcome.Written, deleted.Outcome);
        Assert.AreEqual(2, writes.Count);
        // Serialize as the JSON-RPC connections do, which drop null properties of ordinary objects.
        var wireOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        using JsonDocument save = JsonDocument.Parse(JsonSerializer.Serialize(writes[0], wireOptions));
        JsonElement edit = save.RootElement.GetProperty("edits").EnumerateArray().Single();
        Assert.AreEqual("tui.presets.7", edit.GetProperty("keyPath").GetString());
        Assert.IsFalse(edit.GetProperty("keyPath").GetString() is "features.multi_agent" or "agents.enabled");
        Assert.AreEqual("replace", edit.GetProperty("mergeStrategy").GetString());
        Assert.AreEqual("Explain this file", edit.GetProperty("value").GetProperty("input").GetString());
        Assert.AreEqual(string.Empty, edit.GetProperty("value").GetProperty("label").GetString(), "A missing label is written as an explicit empty string.");
        Assert.AreEqual("user-v1", save.RootElement.GetProperty("expectedVersion").GetString());
        using JsonDocument delete = JsonDocument.Parse(JsonSerializer.Serialize(writes[1], wireOptions));
        JsonElement deleteEdit = delete.RootElement.GetProperty("edits").EnumerateArray().Single();
        Assert.AreEqual("tui.presets.1", deleteEdit.GetProperty("keyPath").GetString());
        Assert.IsFalse(deleteEdit.GetProperty("keyPath").GetString() is "features.multi_agent" or "agents.enabled");
        Assert.IsTrue(deleteEdit.TryGetProperty("value", out JsonElement deleteValue), "A delete must send an explicit null value.");
        Assert.AreEqual(JsonValueKind.Null, deleteValue.ValueKind);
    }

    [TestMethod]
    [DataRow("   ", "cannot be empty")]
    [DataRow("  !dir", "not shell commands")]
    public async Task WritePresetRejectsInputTheCliRejectsWithoutWriting(string input, string message)
    {
        int writes = 0;
        var connection = CurrentTargetConnection((method, _) =>
        {
            writes += method == "config/batchWrite" ? 1 : 0;
            return method == "config/read" ? UserOnlyPresetLayers("user-v1") : null;
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WritePresetResult result = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "2", Input = input, ExpectedVersion = "user-v1" },
            CancellationToken.None);

        Assert.AreEqual(WritePresetOutcome.Rejected, result.Outcome);
        StringAssert.Contains(result.Message, message);
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    public void PresetRulesBoundInputAtEightThousandUtf8Bytes()
    {
        Assert.IsNull(PresetRules.ValidateInput(new string('a', PresetRules.MaximumInputBytes)));
        StringAssert.Contains(PresetRules.ValidateInput(new string('a', PresetRules.MaximumInputBytes + 1)), "8,000");
        StringAssert.Contains(PresetRules.ValidateInput(new string('あ', 2667)), "8,000", "Multi-byte text is measured in UTF-8 bytes.");
    }

    [TestMethod]
    public async Task WritePresetReportsConflictsWithoutRetrying()
    {
        int writes = 0;
        var connection = CurrentTargetConnection((method, _) =>
        {
            if (method == "config/batchWrite")
            {
                writes++;
                throw new JsonRpcRemoteException(
                    -32600,
                    "configuration version conflict",
                    JsonSerializer.SerializeToElement(new { config_write_error_code = "configVersionConflict" }));
            }

            return method == "config/read" ? UserOnlyPresetLayers("user-v1") : null;
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WritePresetResult stale = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "2", Input = "hello", ExpectedVersion = "user-v0" },
            CancellationToken.None);
        WritePresetResult raced = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "2", Input = "hello", ExpectedVersion = "user-v1" },
            CancellationToken.None);

        Assert.AreEqual(WritePresetOutcome.Conflict, stale.Outcome);
        Assert.AreEqual(WritePresetOutcome.Conflict, raced.Outcome);
        Assert.AreEqual(1, writes, "A stale version is rejected before writing, and a conflict is never retried.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WritePresetRefusesAUserLayerWithoutAVersion(bool blankVersion)
    {
        int writes = 0;
        object userLayer = blankVersion
            ? new { name = new { type = "user" }, version = "  ", config = new { } }
            : new { name = new { type = "user" }, config = new { } };
        var connection = CurrentTargetConnection((method, _) =>
        {
            writes += method == "config/batchWrite" ? 1 : 0;
            return method == "config/read"
                ? JsonSerializer.SerializeToElement(new { config = new { }, origins = new { }, layers = new[] { userLayer } })
                : null;
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WritePresetResult result = await service.WritePresetAsync(
            new WritePresetRequest { Slot = "2", Input = "hello", ExpectedVersion = null },
            CancellationToken.None);

        Assert.AreEqual(WritePresetOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.Message, "version");
        Assert.AreEqual(0, writes, "A write without an optimistic-concurrency guard must never be sent.");
    }

    [TestMethod]
    public async Task SaveFeedbackSendsTheServerPathWithoutExtraLogs()
    {
        object? saveParameters = null;
        string zip = ServerZipPath();
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method != "feedback/save")
            {
                return null;
            }

            saveParameters = parameters;
            return JsonSerializer.SerializeToElement(new { savedPath = zip, threadId = "thread-1" });
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        SaveFeedbackResult result = await service.SaveFeedbackAsync(
            new SaveFeedbackRequest { Classification = "visual-studio", ThreadId = "thread-1", SavePath = zip },
            CancellationToken.None);

        Assert.AreEqual(SaveFeedbackOutcome.Saved, result.Outcome);
        Assert.AreEqual(zip, result.SavedPath);
        using JsonDocument parameters = JsonDocument.Parse(JsonSerializer.Serialize(saveParameters));
        Assert.AreEqual(zip, parameters.RootElement.GetProperty("savePath").GetString());
        Assert.IsFalse(parameters.RootElement.GetProperty("includeLogs").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, parameters.RootElement.GetProperty("extraLogFiles").ValueKind);
        Assert.AreEqual("visual-studio", parameters.RootElement.GetProperty("classification").GetString());
    }

    [TestMethod]
    public async Task SaveFeedbackReportsServerErrorsAndUnconfirmedOutcomes()
    {
        bool close = false;
        var connection = CurrentTargetConnection((method, _) =>
        {
            if (method != "feedback/save")
            {
                return null;
            }

            if (close)
            {
                throw new JsonRpcConnectionClosedException("closed");
            }

            throw new JsonRpcRemoteException(-32600, "path already exists");
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var request = new SaveFeedbackRequest { Classification = "visual-studio", SavePath = ServerZipPath() };

        SaveFeedbackResult failed = await service.SaveFeedbackAsync(request, CancellationToken.None);
        close = true;
        SaveFeedbackResult unconfirmed = await service.SaveFeedbackAsync(request, CancellationToken.None);

        Assert.AreEqual(SaveFeedbackOutcome.Failed, failed.Outcome);
        StringAssert.Contains(failed.Message, "path already exists");
        Assert.AreEqual(SaveFeedbackOutcome.Unconfirmed, unconfirmed.Outcome);
        Assert.AreEqual(2, connection.Requests.Count(item => item.Method == "feedback/save"), "Each save is sent once.");
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.SaveFeedbackAsync(
            new SaveFeedbackRequest { Classification = "visual-studio", SavePath = "relative.zip" },
            CancellationToken.None));
    }

    [TestMethod]
    public async Task McpRuntimeDetailsAreReadOnlyForSupportedVersions()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "mcpServerStatus/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new object[]
                    {
                        new
                        {
                            name = "docs",
                            authStatus = "oAuth",
                            runtimeStatus = "authenticationRequired",
                            tools = new { },
                            resources = Array.Empty<object>(),
                            resourceTemplates = Array.Empty<object>(),
                            toolsError = "discovery failed\u001b[31m token=secret-value",
                            toolListMeta = new { opaque = "do-not-forward" },
                        },
                        new
                        {
                            name = "future",
                            authStatus = "unsupported",
                            runtimeStatus = "somethingNew",
                            tools = new { search = new { name = "search", inputSchema = new { } } },
                            resources = Array.Empty<object>(),
                            resourceTemplates = Array.Empty<object>(),
                        },
                        new
                        {
                            name = "deferred",
                            authStatus = "oAuth",
                            tools = new { },
                            resources = Array.Empty<object>(),
                            resourceTemplates = Array.Empty<object>(),
                        },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        McpServerListResult result = await service.ListMcpServersAsync(new ListMcpServersRequest(), CancellationToken.None);

        McpServerStatusInfo docs = result.Servers.Single(server => server.Name == "docs");
        McpServerStatusInfo future = result.Servers.Single(server => server.Name == "future");
        McpServerStatusInfo deferred = result.Servers.Single(server => server.Name == "deferred");
        Assert.IsTrue(docs.HasRuntimeDetails);
        Assert.AreEqual(1, future.ToolCount);
        Assert.IsFalse(JsonSerializer.Serialize(result).Contains("do-not-forward", StringComparison.Ordinal));
        Assert.AreEqual(McpRuntimeStatus.AuthenticationRequired, docs.RuntimeStatus);
        Assert.AreEqual(McpRuntimeStatus.Unknown, future.RuntimeStatus);
        Assert.AreEqual(McpRuntimeStatus.NotStarted, deferred.RuntimeStatus);
        Assert.IsNotNull(docs.ToolsError);
        Assert.IsFalse(docs.ToolsError.Any(char.IsControl));
    }

    [TestMethod]
    public async Task ReasoningSummaryReadsEffectiveDefaultAndWritesOnlyTheSelectedClosedSetValue()
    {
        string effectiveMode = "detailed";
        JsonElement? writeParameters = null;
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method == "config/read")
            {
                return JsonSerializer.SerializeToElement(new { config = new { model_reasoning_summary = effectiveMode } });
            }

            if (method == "config/batchWrite")
            {
                writeParameters = JsonSerializer.SerializeToElement(parameters);
                using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
                effectiveMode = document.RootElement.GetProperty("edits")[0].GetProperty("value").GetString()!;
            }

            return null;
        });
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult initial = await service.ReadReasoningSummaryAsync(CancellationToken.None);
        Assert.IsTrue(initial.IsSupported);
        Assert.AreEqual("detailed", initial.EffectiveMode);

        ReasoningSummarySettingResult saved = await service.SetReasoningSummaryAsync("concise", CancellationToken.None);
        Assert.IsTrue(saved.IsSupported);
        Assert.AreEqual("concise", saved.RequestedMode);
        Assert.AreEqual("concise", saved.EffectiveMode);
        Assert.IsFalse(saved.WasOverridden);
        Assert.IsNotNull(writeParameters);
        JsonElement write = writeParameters.Value;
        Assert.AreEqual("model_reasoning_summary", write.GetProperty("edits")[0].GetProperty("keyPath").GetString());
        Assert.AreEqual("replace", write.GetProperty("edits")[0].GetProperty("mergeStrategy").GetString());
        Assert.IsFalse(write.GetProperty("reloadUserConfig").GetBoolean());

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => service.SetReasoningSummaryAsync("ultra", CancellationToken.None));
    }

    [TestMethod]
    public async Task ReasoningSummaryReportsWhenTheEffectiveConfigOverridesTheRequestedValue()
    {
        const string effectiveMode = "auto";
        var connection = CurrentTargetConnection((method, _) => method == "config/read"
            ? JsonSerializer.SerializeToElement(new { config = new { model_reasoning_summary = effectiveMode } })
            : null);
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult result = await service.SetReasoningSummaryAsync("concise", CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual("concise", result.RequestedMode);
        Assert.AreEqual(effectiveMode, result.EffectiveMode);
        Assert.IsTrue(result.WasOverridden);
    }

    [TestMethod]
    public async Task ReasoningSummaryReportsUnsupportedWhenTheConnectedCliIsTooOld()
    {
        var connection = CurrentTargetConnection(static (_, _) => null, "0.173.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult result = await service.ReadReasoningSummaryAsync(CancellationToken.None);

        Assert.IsFalse(result.IsSupported);
        Assert.IsNotNull(result.UnavailableReason);
        Assert.IsFalse(connection.Requests.Any(static request => request.Method == "config/read"));
    }

    [TestMethod]
    public async Task GeneratedImageItemsProjectReferencesInlineDataAndFailures()
    {
        // A 1x1 PNG.
        const string rawPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
        var connection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        var completed = new List<ConversationEvent>();
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed.Add(value);
            }

            return Task.CompletedTask;
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        object[] items =
        [
            new { id = "image-file", type = "imageGeneration", status = "completed", revisedPrompt = (string?)null, fileId = "file-abc", imageMetadata = new { backendHint = "future-layout" }, inputImages = new[] { new { path = "C:/secret/input.png", sha256 = new string('0', 64) } } },
            new { id = "image-inline", type = "imageGeneration", status = "completed", revisedPrompt = (string?)null, result = rawPng, imageMetadata = "malformed-for-this-surface" },
            new { id = "image-both", type = "imageGeneration", status = "completed", revisedPrompt = (string?)null, fileId = "file-def", result = string.Empty, imageMetadata = (object?)null },
            new { id = "image-failed", type = "imageGeneration", status = "failed", revisedPrompt = (string?)null, result = string.Empty, failure = new { message = "blocked" } },
        ];
        foreach (object item in items)
        {
            await connection.EmitNotificationAsync("item/completed", new { threadId = "thread-1", turnId = "turn-1", item });
        }

        Assert.AreEqual(4, completed.Count);
        Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.ReferenceOnly"), completed[0].Parts[0].Text);
        Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.GeneratedFromOne"), completed[0].Parts[1].Text);
        Assert.IsFalse(JsonSerializer.Serialize(completed[0]).Contains("secret", StringComparison.Ordinal), "Input image paths are not exposed.");
        ArtifactPart inlineImage = completed[1].Parts.Single(part => part.Kind == ArtifactPartKind.Image);
        Assert.AreEqual("image/png", inlineImage.MimeType,
            "Unrecognized or malformed per-image metadata must not hide inline image content.");
        Assert.IsNotNull(inlineImage.ActionId);
        CollectionAssert.AreEqual(new[] { ArtifactActionKind.Preview }, inlineImage.AllowedActions.ToArray());
        Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.InlinePreviewOnly"), completed[1].Parts[0].Text);
        StringAssert.Contains(completed[2].Parts.Single().Text, LocalizedStrings.Get("DailyUse.ImageGeneration.ReferenceOnly"),
            "fileId wins over an empty migration result.");
        Assert.IsNull(completed[2].Parts.Single().ActionId);
        Assert.AreEqual(0, completed[2].Parts.Single().AllowedActions.Count);
        Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.Failed"), completed[3].Parts.Single().Text);
    }

    [TestMethod]
    [DataRow(false, "workspace", true, DisplayName = "Local workspace storage inside the workspace is available")]
    [DataRow(false, "codex_home_inside", true, DisplayName = "Local codex_home storage inside the workspace is available")]
    [DataRow(false, "codex_home", false, DisplayName = "Local codex_home storage outside the workspace is denied")]
    [DataRow(false, "remote_executor", false, DisplayName = "POSIX remote executor paths are not mapped by a local app-server")]
    [DataRow(true, "workspace", true, DisplayName = "Remote workspace storage inside the mapping is available")]
    [DataRow(true, "codex_home", true, DisplayName = "Remote codex_home storage inside the explicit mapping is available")]
    [DataRow(true, "codex_home_outside_mapping", false, DisplayName = "Remote codex_home storage outside the explicit mapping is denied")]
    public async Task GeneratedImageSavedPathActionsFollowStorageAndConnectionBoundaries(
        bool remote,
        string storage,
        bool expectedAvailable)
    {
        string id = Guid.NewGuid().ToString("N");
        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-workspace-{id}");
        string codexHome = Path.Combine(Path.GetTempPath(), $"codex-image-home-{id}");
        string relativePath = storage is "workspace" or "remote_executor"
            ? Path.Combine("generated_images", "generated.png")
            : Path.Combine("codex_home", "generated_images", "generated.png");
        string localPath = remote || storage is "workspace" or "codex_home_inside" or "remote_executor"
            ? Path.Combine(workspace, relativePath)
            : Path.Combine(codexHome, "generated_images", "generated.png");
        string savedPath = !remote && storage == "remote_executor"
            ? "/remote/workspace/generated_images/generated.png"
            : remote
            ? (storage == "codex_home_outside_mapping"
                ? "/codex-home/generated_images/generated.png"
                : "/srv/repo/" + relativePath.Replace(Path.DirectorySeparatorChar, '/'))
            : localPath;
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await File.WriteAllBytesAsync(localPath, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="));

        var connection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        WorkerOptions options = Options(workspace, remote: remote);
        if (remote)
        {
            options.LocalRoot = workspace;
            options.ServerRoot = "/srv/repo";
        }

        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };

        try
        {
            await service.InitializeAsync(connection, options, CancellationToken.None);
            await connection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new { id = "generated-image", type = "imageGeneration", status = "completed", savedPath },
            });

            ArtifactPart image = completed?.Parts.Single()
                ?? throw new AssertFailedException("The generated image did not produce one image part.");
            if (expectedAvailable)
            {
                Assert.IsNotNull(image.ActionId);
                CollectionAssert.AreEqual(
                    new[] { ArtifactActionKind.Preview, ArtifactActionKind.Open, ArtifactActionKind.Reveal },
                    image.AllowedActions.ToArray());
                ArtifactActionResult opened = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
                {
                    StatePartitionFingerprint = service.StatePartitionFingerprint,
                    OwnerGeneration = service.OwnerGeneration,
                    ConnectionGeneration = service.ConnectionGeneration,
                    ActionId = image.ActionId,
                    Action = ArtifactActionKind.Open,
                }, CancellationToken.None);

                Assert.IsTrue(opened.Success, opened.FailureReason);
                Assert.AreEqual(localPath, opened.LocalPath);

                File.Delete(localPath);
                ArtifactActionResult afterDeletion = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
                {
                    StatePartitionFingerprint = service.StatePartitionFingerprint,
                    OwnerGeneration = service.OwnerGeneration,
                    ConnectionGeneration = service.ConnectionGeneration,
                    ActionId = image.ActionId,
                    Action = ArtifactActionKind.Reveal,
                }, CancellationToken.None);
                Assert.IsFalse(afterDeletion.Success, "A saved image that disappears after registration cannot be opened or revealed.");
            }
            else
            {
                Assert.IsNull(image.ActionId);
                Assert.AreEqual(0, image.AllowedActions.Count);
                Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.SavedFileUnavailable"), image.Text);
            }
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }

            if (Directory.Exists(codexHome))
            {
                Directory.Delete(codexHome, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task UnusableGeneratedImagePathFallsBackToInlinePreviewOnly()
    {
        const string rawPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        string outsidePath = Path.Combine(Path.GetTempPath(), $"codex-image-outside-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(outsidePath, Convert.FromBase64String(rawPng));

        var connection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };

        try
        {
            await connection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "generated-image",
                    type = "imageGeneration",
                    status = "completed",
                    savedPath = outsidePath,
                    fileId = "opaque-file-id",
                    result = rawPng,
                },
            });

            ArtifactPart image = completed?.Parts.Single(part => part.Kind == ArtifactPartKind.Image)
                ?? throw new AssertFailedException("The inline image was not retained as a preview.");
            Assert.IsNull(image.DisplayName);
            Assert.IsNotNull(image.ActionId);
            CollectionAssert.AreEqual(new[] { ArtifactActionKind.Preview }, image.AllowedActions.ToArray());
            Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.InlinePreviewOnly"), completed?.Parts[0].Text);
            Assert.IsFalse(JsonSerializer.Serialize(completed).Contains(outsidePath, StringComparison.Ordinal));

            ArtifactActionResult preview = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
            {
                StatePartitionFingerprint = service.StatePartitionFingerprint,
                OwnerGeneration = service.OwnerGeneration,
                ConnectionGeneration = service.ConnectionGeneration,
                ActionId = image.ActionId,
                Action = ArtifactActionKind.Preview,
            }, CancellationToken.None);

            Assert.IsTrue(preview.Success, preview.FailureReason);
            CollectionAssert.AreEqual(Convert.FromBase64String(rawPng), preview.PreviewBytes);
            Assert.IsFalse(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories).Any(),
                "Inline previews remain in the isolated preview store and do not create a persistent workspace copy.");

            await connection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "invalid-inline-image",
                    type = "imageGeneration",
                    status = "completed",
                    result = "not an image",
                },
            });

            ArtifactPart invalidInline = completed?.Parts.Single()
                ?? throw new AssertFailedException("Invalid inline image data did not produce a fallback part.");
            Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.NoSafePreview"), invalidInline.Text);
            Assert.IsNull(invalidInline.ActionId);
        }
        finally
        {
            if (File.Exists(outsidePath))
            {
                File.Delete(outsidePath);
            }

            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task GeneratedImageOverPreviewByteLimitKeepsOnlyOpenAndRevealActions()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Generated image file actions require the Windows host.");
        }

        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-large-{Guid.NewGuid():N}");
        string localPath = Path.Combine(workspace, "generated_images", "large.png");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await File.WriteAllBytesAsync(localPath, DailyUseArtifactStoreTests.CreatePng(
            1,
            1,
            ArtifactPreviewValidator.MaximumBytes + 1));

        var connection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };

        try
        {
            await connection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "large-generated-image",
                    type = "imageGeneration",
                    status = "completed",
                    savedPath = localPath,
                },
            });

            ArtifactPart image = completed?.Parts.Single()
                ?? throw new AssertFailedException("The large generated image did not produce one image part.");
            Assert.IsNotNull(image.ActionId);
            CollectionAssert.AreEqual(new[] { ArtifactActionKind.Open, ArtifactActionKind.Reveal }, image.AllowedActions.ToArray());

            ArtifactActionResult preview = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
            {
                StatePartitionFingerprint = service.StatePartitionFingerprint,
                OwnerGeneration = service.OwnerGeneration,
                ConnectionGeneration = service.ConnectionGeneration,
                ActionId = image.ActionId,
                Action = ArtifactActionKind.Preview,
            }, CancellationToken.None);
            Assert.IsFalse(preview.Success);

            foreach (ArtifactActionKind actionKind in new[] { ArtifactActionKind.Open, ArtifactActionKind.Reveal })
            {
                ArtifactActionResult action = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
                {
                    StatePartitionFingerprint = service.StatePartitionFingerprint,
                    OwnerGeneration = service.OwnerGeneration,
                    ConnectionGeneration = service.ConnectionGeneration,
                    ActionId = image.ActionId,
                    Action = actionKind,
                }, CancellationToken.None);

                Assert.IsTrue(action.Success, action.FailureReason);
                Assert.AreEqual(localPath, action.LocalPath);
            }

            await File.WriteAllTextAsync(localPath, "The generated image was replaced after its actions were registered.");
            ArtifactActionResult afterReplacement = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
            {
                StatePartitionFingerprint = service.StatePartitionFingerprint,
                OwnerGeneration = service.OwnerGeneration,
                ConnectionGeneration = service.ConnectionGeneration,
                ActionId = image.ActionId,
                Action = ArtifactActionKind.Open,
            }, CancellationToken.None);
            Assert.IsFalse(afterReplacement.Success, "Open and Reveal recheck the saved image signature at action time.");
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task GeneratedImageWithMismatchedSavedPathMimeOffersNoFileActions()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Generated image file actions require the Windows host.");
        }

        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-mime-{Guid.NewGuid():N}");
        string localPath = Path.Combine(workspace, "generated_images", "mismatch.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await File.WriteAllBytesAsync(localPath, DailyUseArtifactStoreTests.CreatePng(1, 1));

        var connection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };

        try
        {
            await connection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "mismatched-generated-image",
                    type = "imageGeneration",
                    status = "completed",
                    savedPath = localPath,
                },
            });

            ArtifactPart image = completed?.Parts.Single()
                ?? throw new AssertFailedException("The mismatched image did not produce one image part.");
            Assert.IsNull(image.ActionId);
            Assert.AreEqual(0, image.AllowedActions.Count);
            Assert.AreEqual(LocalizedStrings.Get("DailyUse.ImageGeneration.SavedFileUnavailable"), image.Text);
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task RemoteGeneratedImageActionsExpireWhenExplicitPathMappingChanges()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Generated image file actions require the Windows host.");
        }

        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-remap-{Guid.NewGuid():N}");
        string localPath = Path.Combine(workspace, "generated_images", "mapped.png");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await File.WriteAllBytesAsync(localPath, DailyUseArtifactStoreTests.CreatePng(1, 1));

        var firstConnection = CurrentTargetConnection((_, _) => null);
        var secondConnection = CurrentTargetConnection((_, _) => null);
        await using var service = CreateService();
        WorkerOptions originalOptions = Options(workspace, remote: true);
        originalOptions.LocalRoot = workspace;
        originalOptions.ServerRoot = "/srv/repo";
        ConversationEvent? completed = null;
        service.ConversationEventReceived += (value, _) =>
        {
            if (value.Kind == ConversationEventKind.ItemCompleted)
            {
                completed = value;
            }

            return Task.CompletedTask;
        };

        try
        {
            await service.InitializeAsync(firstConnection, originalOptions, CancellationToken.None);
            await firstConnection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "mapped-generated-image",
                    type = "imageGeneration",
                    status = "completed",
                    savedPath = "/srv/repo/generated_images/mapped.png",
                },
            });

            ArtifactPart originalImage = completed?.Parts.Single()
                ?? throw new AssertFailedException("The mapped image did not produce one image part.");
            Assert.IsNotNull(originalImage.ActionId);

            WorkerOptions changedOptions = Options(workspace, remote: true);
            changedOptions.LocalRoot = workspace;
            changedOptions.ServerRoot = "/srv/other";
            await service.InitializeAsync(secondConnection, changedOptions, CancellationToken.None);

            ArtifactActionResult staleAction = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
            {
                StatePartitionFingerprint = service.StatePartitionFingerprint,
                OwnerGeneration = service.OwnerGeneration,
                ConnectionGeneration = service.ConnectionGeneration,
                ActionId = originalImage.ActionId,
                Action = ArtifactActionKind.Open,
            }, CancellationToken.None);
            Assert.IsFalse(staleAction.Success);

            await secondConnection.EmitNotificationAsync("item/completed", new
            {
                threadId = "thread-1",
                turnId = "turn-1",
                item = new
                {
                    id = "unmapped-generated-image",
                    type = "imageGeneration",
                    status = "completed",
                    savedPath = "/srv/repo/generated_images/mapped.png",
                },
            });
            ArtifactPart remappedImage = completed?.Parts.Single()
                ?? throw new AssertFailedException("The remapped image did not produce one image part.");
            Assert.IsNull(remappedImage.ActionId);
            Assert.AreEqual(0, remappedImage.AllowedActions.Count);
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task HistoryGeneratedImageUsesTheSameValidatedSavedFileActions()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Generated image file actions require the Windows host.");
        }

        string workspace = Path.Combine(Path.GetTempPath(), $"codex-image-history-{Guid.NewGuid():N}");
        string localPath = Path.Combine(workspace, "generated_images", "history.png");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await File.WriteAllBytesAsync(localPath, DailyUseArtifactStoreTests.CreatePng(1, 1));

        var connection = CurrentTargetConnection((method, _) => method == "thread/items/list"
            ? JsonSerializer.SerializeToElement(new
            {
                data = new object[]
                {
                    new
                    {
                        turnId = "turn-1",
                        item = new
                        {
                            id = "history-generated-image",
                            type = "imageGeneration",
                            status = "completed",
                            savedPath = localPath,
                        },
                    },
                },
                nextCursor = (string?)null,
            })
            : null);
        await using var service = CreateService();

        try
        {
            await service.InitializeAsync(connection, Options(workspace), CancellationToken.None);
            ThreadItemsPage page = await service.ListThreadItemsAsync("thread-1", "turn-1", null, 20, CancellationToken.None);
            ArtifactPart image = page.Items.Single().Parts.Single();

            Assert.IsNotNull(image.ActionId);
            CollectionAssert.AreEqual(
                new[] { ArtifactActionKind.Preview, ArtifactActionKind.Open, ArtifactActionKind.Reveal },
                image.AllowedActions.ToArray());
            ArtifactActionResult opened = await service.ResolveArtifactActionAsync(new ArtifactActionRequest
            {
                StatePartitionFingerprint = service.StatePartitionFingerprint,
                OwnerGeneration = service.OwnerGeneration,
                ConnectionGeneration = service.ConnectionGeneration,
                ActionId = image.ActionId,
                Action = ArtifactActionKind.Open,
            }, CancellationToken.None);
            Assert.IsTrue(opened.Success, opened.FailureReason);
            Assert.AreEqual(localPath, opened.LocalPath);
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task ResumeMarksSettingsAuthoritativeForSupportedVersions()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{SupportedCodexVersions.Target}" }),
                "thread/resume" => JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = "thread-1", cwd = "C:/work" },
                    model = "gpt-5-codex",
                    reasoningEffort = "high",
                    serviceTier = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ThreadSummary resumed = await service.ResumeThreadAsync("thread-1", CancellationToken.None);

        Assert.IsTrue(resumed.HasAuthoritativeTurnSettings);
        Assert.IsNull(resumed.EffectiveServiceTier);
    }

    private static RecordingConnection CurrentTargetConnection(Func<string, object?, JsonElement?> handler, string? version = null)
        => new()
        {
            Handler = (method, parameters) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = $"codex-cli/{version ?? SupportedCodexVersions.Target}" })
                : handler(method, parameters) ?? JsonSerializer.SerializeToElement(new { }),
        };

    private static object Layer(string type, string? version, object config, string? disabledReason = null)
        => new { name = new { type }, version = version ?? $"{type}-version", config, disabledReason };

    private static JsonElement UserOnlyPresetLayers(string version)
        => JsonSerializer.SerializeToElement(new
        {
            config = new { },
            origins = new { },
            layers = new object[]
            {
                Layer("user", version, new { tui = new { presets = new Dictionary<string, object> { ["1"] = new { input = "old", label = "Old" } } } }),
            },
        });

    private static string ServerZipPath()
        => OperatingSystem.IsWindows() ? @"C:\diagnostics\codex-diagnostics.zip" : "/tmp/codex-diagnostics.zip";
}
