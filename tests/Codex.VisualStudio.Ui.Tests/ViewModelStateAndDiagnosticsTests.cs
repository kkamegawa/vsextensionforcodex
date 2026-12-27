using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

// Resumed thread settings, MCP status, diagnostic ZIP saving, and compaction outcomes.
public sealed partial class ViewModelTests
{
    private static async Task<ChatViewModel> CreateJoinableViewModelAsync(FakeWorkerBridge bridge, CodexFeatureTier tier, ExtensionSettings? settings = null)
    {
        var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(settings ?? new ExtensionSettings()));
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, FeatureTier = tier });
        vm.SelectedThread = new ThreadSummary { Id = "thread-saved" };
        return vm;
    }

    [TestMethod]
    public async Task Resume_AppliesSavedSettingsWithNullMeaningDefaults()
    {
        FakeWorkerBridge bridge = CreateModelCommandBridge();
        bridge.ResumeThreadHandler = (request, _) => Task.FromResult(new ThreadSummary
        {
            Id = request.ThreadId,
            EffectiveModelId = "model-b",
            EffectiveReasoningEffort = null,
            EffectiveServiceTier = null,
            HasAuthoritativeTurnSettings = true,
        });
        using ChatViewModel vm = await CreateJoinableViewModelAsync(
            bridge,
            CodexFeatureTier.Baseline,
            new ExtensionSettings { ReasoningEffortId = "low", ServiceTierId = "priority" });

        await RunCommandAsync(vm.JoinThreadCommand);
        await SendMessageAsync(vm, "hello", clearComposer: false);

        Assert.AreEqual("model-b", vm.SelectedModel);
        Assert.IsFalse(bridge.LastStartTurnRequest!.HasEffort, "A null effort means the model default.");
        Assert.AreEqual("default", bridge.LastStartTurnRequest.ServiceTier, "A null tier means normal speed.");
    }

    [TestMethod]
    public async Task Resume_FailureDoesNotMentionACliVersion()
    {
        var bridge = new FakeWorkerBridge
        {
            ResumeThreadHandler = (_, _) => Task.FromException<ThreadSummary>(
                new StreamJsonRpc.RemoteInvocationException("history could not be loaded", -32000, errorData: null)),
        };
        using ChatViewModel vm = await CreateJoinableViewModelAsync(bridge, CodexFeatureTier.Unsupported);

        await RunCommandAsync(vm.JoinThreadCommand);

        StringAssert.Contains(vm.HistoryStatusText, "history could not be loaded");
        Assert.IsFalse(vm.HistoryStatusText.Contains("Codex CLI", StringComparison.Ordinal));
        Assert.IsFalse(vm.IsThreadJoined);
        Assert.AreEqual("thread-saved", vm.SelectedThread?.Id, "The history row stays selected.");
    }

    [TestMethod]
    public async Task Resume_ConnectionFailureDoesNotMentionACliVersion()
    {
        var bridge = new FakeWorkerBridge
        {
            ResumeThreadHandler = (_, _) => Task.FromException<ThreadSummary>(new IOException("the connection closed")),
        };
        using ChatViewModel vm = await CreateJoinableViewModelAsync(bridge, CodexFeatureTier.Unsupported);

        await RunCommandAsync(vm.JoinThreadCommand);

        StringAssert.Contains(vm.HistoryStatusText, "the connection closed");
        Assert.IsFalse(vm.HistoryStatusText.Contains("Codex CLI", StringComparison.Ordinal));
        Assert.IsFalse(vm.IsThreadJoined);
    }

    [TestMethod]
    [DataRow(McpRuntimeStatus.Connected, "oAuth", 0, null, "authentication oAuth; runtime connected; 0 tools")]
    [DataRow(McpRuntimeStatus.NotStarted, "oAuth", 0, null, "authentication oAuth; runtime not started; 0 tools")]
    [DataRow(McpRuntimeStatus.AuthenticationRequired, "oAuth", 3, null, "authentication sign-in required; runtime authentication required; 3 tools")]
    [DataRow(McpRuntimeStatus.Unknown, "", 1, null, "authentication unknown; runtime unknown; 1 tool")]
    [DataRow(McpRuntimeStatus.Failed, "notLoggedIn", 0, "listing failed", "runtime failed; tool discovery failed: listing failed")]
    public void McpStatus_ShowsThreeSeparateValues(McpRuntimeStatus runtime, string auth, int tools, string? toolsError, string expected)
    {
        string text = ChatViewModel.FormatMcpServerStatus(new McpServerStatusInfo
        {
            Name = "docs",
            AuthStatus = auth,
            HasRuntimeDetails = true,
            RuntimeStatus = runtime,
            ToolCount = tools,
            ToolsError = toolsError,
        });

        StringAssert.Contains(text, expected);
    }

    [TestMethod]
    public void McpStatus_UnknownInventoryDoesNotReportZeroTools()
    {
        string text = ChatViewModel.FormatMcpServerStatus(new McpServerStatusInfo { Name = "docs" });

        Assert.AreEqual("- docs: status unknown. Refresh to confirm.", text);
    }

    [TestMethod]
    public void McpStatus_ConfirmedRuntimeWithoutInventoryDoesNotReportToolCounts()
    {
        string text = ChatViewModel.FormatMcpServerStatus(new McpServerStatusInfo
        {
            Name = "docs",
            IsRuntimeStatusConfirmed = true,
            RuntimeStatus = McpRuntimeStatus.Connected,
        });

        Assert.AreEqual("- docs: runtime connected.", text);
    }

    [TestMethod]
    public void McpStatus_OlderTierKeepsAuthenticationOnlyFormat()
    {
        string text = ChatViewModel.FormatMcpServerStatus(new McpServerStatusInfo { Name = "docs", AuthStatus = "oAuth", ToolNames = ["a", "b"] });

        Assert.AreEqual("- docs: oAuth; 2 tools, 0 resources, 0 templates", text);
    }

    [TestMethod]
    public void AccountPanel_HidesSecurityNoticeWithoutTitleOrDescription()
    {
        var account = new AccountPanelViewModel();
        account.Update(new AccountStatus
        {
            State = AccountState.SignedIn,
            SecuritySetupNotice = new AccountSecuritySetupNotice
            {
                AccountId = "account-1",
                UserId = "user-1",
                Title = " ",
                Description = string.Empty,
                ActionLabel = string.Empty,
                ActionUrl = "https://security.example.test/setup",
            },
        });

        Assert.IsFalse(account.HasSecuritySetupNotice);
        Assert.IsFalse(account.HasSecuritySetupAction);
    }

    [TestMethod]
    public void ChatItem_ContentTokenCountShowsZeroAndHidesMissingOrNegativeValues()
    {
        var item = new ChatItemViewModel("Codex", "answer", ConversationEventKind.ItemCompleted);
        var changedProperties = new List<string?>();
        item.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        Assert.IsFalse(item.HasContentTokenCount);
        Assert.AreEqual(string.Empty, item.ContentTokenCountText);

        item.ApplyContentTokenCount(null);
        item.ApplyContentTokenCount(-1);
        Assert.IsFalse(item.HasContentTokenCount, "Missing and negative counts must stay hidden when no valid count has been received.");

        item.ApplyContentTokenCount(0);

        Assert.IsTrue(item.HasContentTokenCount);
        Assert.IsFalse(string.IsNullOrWhiteSpace(item.ContentTokenCountText));
        CollectionAssert.Contains(changedProperties, nameof(ChatItemViewModel.ContentTokenCountText));
        CollectionAssert.Contains(changedProperties, nameof(ChatItemViewModel.HasContentTokenCount));
        CollectionAssert.DoesNotContain(changedProperties, nameof(ChatItemViewModel.ApplyContentTokenCount),
            "Remote UI must not receive a PropertyChanged name that is not a public bindable property.");

        item.ApplyContentTokenCount(null);
        item.ApplyContentTokenCount(-1);

        Assert.IsTrue(item.HasContentTokenCount, "An incomplete or invalid later event must not erase a valid count.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(item.ContentTokenCountText));
    }

    [TestMethod]
    public async Task CompletedAssistantItem_UpdatesContentTokenCountOnTheLegacyDailyUsePath()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        var thread = new ThreadSummary { Id = "thread-token-count-legacy" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-token-count-legacy",
            TurnId = "turn-token-count-legacy",
            ItemId = "assistant-token-count-legacy",
            IsAgentMessage = true,
            ContentTokenCount = 23,
            Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "legacy answer" }],
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "assistant-token-count-legacy");
        Assert.IsTrue(item.HasContentTokenCount);
        Assert.AreEqual(LocalizedStrings.Format("Diagnostics.ContentTokenCount", 23), item.ContentTokenCountText);
    }

    [TestMethod]
    public async Task CompletedAssistantItem_UpdatesContentTokenCountOnTheBufferedDisplayPath()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Tier170,
        });
        var thread = new ThreadSummary { Id = "thread-token-count-buffered" };
        vm.Threads.Add(thread);
        vm.SelectedThread = thread;

        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-token-count-buffered",
            TurnId = "turn-token-count-buffered",
            ItemId = "assistant-token-count-buffered",
            IsAgentMessage = true,
            ContentTokenCount = 37,
            Text = "buffered answer",
        });

        ChatItemViewModel item = vm.Items.Single(value => value.ItemId == "assistant-token-count-buffered");
        Assert.IsTrue(item.HasContentTokenCount);
        Assert.AreEqual(LocalizedStrings.Format("Diagnostics.ContentTokenCount", 37), item.ContentTokenCountText);
    }

    [TestMethod]
    public async Task ReadyCatalogRefreshDoesNotOverwriteANewerAccountNotification()
    {
        int modelCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, WorkspaceName = "Older workspace" },
        };
        var modelRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelResponse = new TaskCompletionSource<ListModelsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ListModelsHandler = async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref modelCalls);
            modelRequestStarted.TrySetResult();
            return await modelResponse.Task.WaitAsync(cancellationToken);
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        Assert.AreEqual(0, modelCalls, "Publishing Ready does not start an additional catalog refresh in this fixture.");
        // Complete the proactive account verification before exercising the independent
        // catalog snapshot. Otherwise its newer read can legitimately supersede Checking.
        await WaitForAsync(() => vm.Account.State == AccountState.SignedIn);
        Task refreshTask = vm.RefreshReadyStateAsync(reloadThreads: false);
        await modelRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.Unavailable,
            Message = "The current account status could not be read.",
        });
        Assert.AreEqual(AccountState.Unavailable, vm.Account.State,
            "The newer account notification must be applied before the delayed catalog response is released.");
        modelResponse.SetResult(new ListModelsResult());
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, modelCalls, "The Ready-state synchronization performs one catalog refresh.");
        Assert.AreEqual(AccountState.Unavailable, vm.Account.State,
            "A catalog response must not restore account status captured before a newer account notification.");
    }

    [TestMethod]
    public async Task ReadyCatalogRefreshDoesNotOverwriteIndependentCheckingDuringModelDiscovery()
    {
        var modelRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelResponse = new TaskCompletionSource<ListModelsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus
            {
                State = AccountState.SignedIn,
                WorkspaceName = "Older workspace",
                SecuritySetupNotice = new AccountSecuritySetupNotice
                {
                    AccountId = "account-1",
                    UserId = "user-1",
                    Title = "Security notice",
                    Description = "Review the account settings.",
                },
            },
        };
        bridge.ListModelsHandler = async (_, cancellationToken) =>
        {
            modelRequestStarted.TrySetResult();
            return await modelResponse.Task.WaitAsync(cancellationToken);
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        // Complete the proactive account verification before exercising the independent
        // catalog snapshot. Otherwise its newer read can legitimately supersede Checking.
        await WaitForAsync(() => vm.Account.State == AccountState.SignedIn);
        Task refreshTask = vm.RefreshReadyStateAsync(reloadThreads: false);
        await modelRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking });
        modelResponse.SetResult(new ListModelsResult());
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(AccountState.Checking, vm.Account.State,
            "A Checking notification from an independent account update must invalidate the older catalog snapshot.");
        Assert.IsFalse(vm.HasAccountSecuritySetupNotice,
            "The older signed-in snapshot must not restore its security action while the identity reread is pending.");
    }

    [TestMethod]
    public async Task ReadyCatalogRefreshAllowsCheckingNotificationBeforeSignedInAccountResult()
    {
        int accountReads = 0;
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus { State = AccountState.SignedIn, WorkspaceName = "Current workspace", SnapshotRevision = 2 },
        };
        var initialRead = new TaskCompletionSource<AccountStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.GetAccountStatusHandler = async cancellationToken =>
        {
            int read = Interlocked.Increment(ref accountReads);
            if (read == 1)
            {
#pragma warning disable VSTHRD003 // The test holds the proactive read until the explicit refresh completes.
                return await initialRead.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
            }

            await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking, SnapshotRevision = 1 });
            cancellationToken.ThrowIfCancellationRequested();
            return bridge.AccountStatusResult;
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Connecting });
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.SignedIn });
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        Assert.AreEqual(0, Volatile.Read(ref accountReads), "The initial account is already resolved.");
        int initialRateLimitCalls = bridge.RateLimitCallCount;
        await bridge.PublishAccountAsync(new AccountStatus { State = AccountState.Checking });

        // Await the refresh itself so its stale response has been applied or rejected.
        // The read counter alone only observes completion of the underlying bridge call.
        var refreshMethod = typeof(ChatViewModel).GetMethod("RefreshThreadApprovalAccountAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Task proactiveRefresh = (Task)refreshMethod.Invoke(vm, [vm.CaptureOwnerSnapshot(), bridge])!;
        try
        {
            await WaitForAsync(() => Volatile.Read(ref accountReads) == 1);
            await vm.RefreshReadyStateAsync(reloadThreads: false).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(2, accountReads, "Proactive verification and explicit catalog refresh each read the account.");
            Assert.AreEqual(initialRateLimitCalls + 1, bridge.RateLimitCallCount, "The signed-in catalog result must refresh usage after Checking invalidates the cache.");
        }
        finally
        {
            initialRead.TrySetResult(new AccountStatus { State = AccountState.Checking, SnapshotRevision = 1 });
#pragma warning disable VSTHRD003 // The test awaits the explicitly invoked refresh and its UI continuation.
            await proactiveRefresh.WaitAsync(TimeSpan.FromSeconds(5));
#pragma warning restore VSTHRD003
        }
        Assert.AreEqual(AccountState.SignedIn, vm.Account.State);
        Assert.AreEqual("Current workspace", vm.Account.WorkspaceName);
        Assert.AreEqual(initialRateLimitCalls + 1, bridge.RateLimitCallCount, "The stale proactive response must not refresh usage again.");
    }

    [TestMethod]
    public async Task ReadyCatalogRefreshRejectsCheckingNotificationNewerThanItsAccountSnapshot()
    {
        var bridge = new FakeWorkerBridge
        {
            AccountStatusResult = new AccountStatus
            {
                State = AccountState.SignedIn,
                SnapshotRevision = 1,
                SecuritySetupNotice = new AccountSecuritySetupNotice
                {
                    AccountId = "account-1",
                    UserId = "user-1",
                    Title = "Security notice",
                    Description = "Review the account settings.",
                },
            },
        };
        bridge.GetAccountStatusHandler = async cancellationToken =>
        {
            await bridge.PublishAccountAsync(new AccountStatus
            {
                State = AccountState.Checking,
                SnapshotRevision = 2,
            });
            cancellationToken.ThrowIfCancellationRequested();
            return bridge.AccountStatusResult;
        };

        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });

        await vm.RefreshReadyStateAsync(reloadThreads: false).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(AccountState.Checking, vm.Account.State,
            "A Checking notification newer than the returned catalog snapshot must not be overwritten by that older snapshot.");
        Assert.IsFalse(vm.HasAccountSecuritySetupNotice,
            "The stale signed-in snapshot must not restore its security action.");
    }

    [TestMethod]
    public async Task AccountSnapshotRevisionResetsWhenWorkerOwnerChanges()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));

        await bridge.PublishStateAsync(ReadyOwnerStatus(100, "partition-before-worker-restart"));
        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedIn,
            SnapshotRevision = 100,
        });
        Assert.AreEqual(AccountState.SignedIn, vm.Account.State);

        await bridge.PublishStateAsync(ReadyOwnerStatus(101, "partition-after-worker-restart"));
        await bridge.PublishAccountAsync(new AccountStatus
        {
            State = AccountState.SignedOut,
            SnapshotRevision = 1,
        });

        Assert.AreEqual(AccountState.SignedOut, vm.Account.State,
            "A new Worker owner starts a new snapshot sequence and its low revision must not be rejected as stale.");
    }

    [TestMethod]
    public void ChatToolWindowXaml_ContentTokenCountIsBoundAndHiddenWhenMissing()
    {
        using Stream stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream("Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml")!;
        System.Xml.Linq.XDocument doc = System.Xml.Linq.XDocument.Load(stream);
        System.Xml.Linq.XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        System.Xml.Linq.XElement tokenCount = doc.Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding ContentTokenCountText}");

        Assert.AreEqual("{Binding HasContentTokenCount, Converter={StaticResource BoolToVis}}", tokenCount.Attribute("Visibility")?.Value);
    }

    [TestMethod]
    public void ChatToolWindowXaml_BoundsSecurityAndMcpDetailsContent()
    {
        using Stream stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream("Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml")!;
        System.Xml.Linq.XDocument doc = System.Xml.Linq.XDocument.Load(stream);
        System.Xml.Linq.XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        System.Xml.Linq.XElement noticeDescription = doc.Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding AccountSecuritySetupDescription}");
        System.Xml.Linq.XElement noticeScrollViewer = noticeDescription.Ancestors(presentation + "ScrollViewer").First();
        Assert.AreEqual("96", noticeScrollViewer.Attribute("MaxHeight")?.Value);
        Assert.AreEqual("Auto", noticeScrollViewer.Attribute("VerticalScrollBarVisibility")?.Value);

        System.Xml.Linq.XElement mcpServers = doc.Descendants(presentation + "ItemsControl")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding InteractionAuthStatus.McpServers}");
        System.Xml.Linq.XElement mcpScrollViewer = (System.Xml.Linq.XElement)mcpServers.Parent!;
        Assert.AreEqual(presentation + "ScrollViewer", mcpScrollViewer.Name);
        Assert.AreEqual("220", mcpScrollViewer.Attribute("MaxHeight")?.Value);
        Assert.AreEqual("Auto", mcpScrollViewer.Attribute("VerticalScrollBarVisibility")?.Value);
    }

    [TestMethod]
    public async Task NotStartedMcpStatusDoesNotPreventComposerSend()
    {
        var bridge = new FakeWorkerBridge
        {
            ListMcpServersHandler = (_, _) => Task.FromResult(new McpServerListResult
            {
                Servers = [new McpServerStatusInfo
                {
                    Name = "docs",
                    AuthStatus = "oAuth",
                    HasRuntimeDetails = true,
                    RuntimeStatus = McpRuntimeStatus.NotStarted,
                }],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            FeatureTier = CodexFeatureTier.Baseline,
        });
        await bridge.PublishInteractionAuthStatusAsync(new InteractionAuthStatus());

        vm.ComposerText = "/mcp";
        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.ListMcpServersCallCount);
        StringAssert.Contains(vm.Items.Last().Text, "runtime not started");

        vm.ComposerText = "send while the server has not reported a startup status";
        Assert.IsTrue(vm.SendCommand.CanExecute, "The composer remains available after reporting the deferred server state.");
        await RunCommandAsync(vm.SendCommand);

        Assert.AreEqual(1, bridge.StartTurnCallCount);
        Assert.AreEqual("send while the server has not reported a startup status", bridge.LastStartTurnRequest?.Text);
    }

    [TestMethod]
    public void ChatToolWindowXaml_HeaderKeepsStatusOnItsOwnRowAboveAWrappingToolbar()
    {
        using Stream stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream("Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml")!;
        System.Xml.Linq.XDocument doc = System.Xml.Linq.XDocument.Load(stream);
        System.Xml.Linq.XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        System.Xml.Linq.XElement detail = doc.Descendants(presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding StatusDetailText}");
        System.Xml.Linq.XElement status = detail.Parent!;
        System.Xml.Linq.XElement restart = doc.Descendants(presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding RestartCommand}");
        System.Xml.Linq.XElement toolbar = restart.Parent!;

        // A narrow pane must not squeeze the connection and account status (acceptance 2026-10-26).
        Assert.AreEqual("0", status.Attribute("Grid.Row")?.Value);
        Assert.AreEqual(presentation + "WrapPanel", toolbar.Name);
        Assert.AreEqual("1", toolbar.Attribute("Grid.Row")?.Value);
        Assert.AreSame(status.Parent, toolbar.Parent);
        Assert.AreEqual("Wrap", detail.Attribute("TextWrapping")?.Value);
    }

    private static ChatViewModel CreateDiagnosticsViewModel(FakeWorkerBridge bridge, string? savePath)
        => new(
            bridge,
            autoConnect: false,
            filePickerService: new FakeFilePickerService([], savePath));

    [TestMethod]
    public async Task Diagnostics_LocalSaveUsesPickerAndExcludesLogsByDefault()
    {
        string target = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateDiagnosticsViewModel(bridge, target);
        string? confirmation = null;
        vm.DiagnosticsConfirmationOverride = message =>
        {
            confirmation = message;
            return Task.FromResult(ChatViewModel.DiagnosticsSaveChoice.WithoutLogs);
        };
        await bridge.PublishStateAsync(SupportedVersionStatus());

        await RunComposerAsync(vm, "/diagnostics");

        SaveFeedbackRequest request = bridge.SaveFeedbackRequests.Single();
        Assert.AreEqual(target, request.SavePath);
        Assert.IsFalse(request.IncludeLogs);
        Assert.AreEqual("visual-studio", request.Classification);
        StringAssert.Contains(confirmation, "this computer");
        Assert.IsTrue(vm.Items.Any(item => item.Text.Contains("diagnostic ZIP was saved", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Diagnostics_ExistingLocalPathIsRejectedBeforeRequest()
    {
        string existing = Path.GetTempFileName();
        try
        {
            var bridge = new FakeWorkerBridge();
            using ChatViewModel vm = CreateDiagnosticsViewModel(bridge, existing);
            vm.DiagnosticsConfirmationOverride = _ => Task.FromResult(ChatViewModel.DiagnosticsSaveChoice.WithoutLogs);
            await bridge.PublishStateAsync(SupportedVersionStatus());

            await RunComposerAsync(vm, "/diagnostics");

            Assert.AreEqual(0, bridge.SaveFeedbackRequests.Count);
            Assert.IsTrue(vm.Items.Any(item => item.Text.Contains("already exists", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(existing);
        }
    }

    [TestMethod]
    public async Task Diagnostics_RemoteRequiresAbsoluteServerPathAndLabelsResult()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateDiagnosticsViewModel(bridge, savePath: null);
        vm.DiagnosticsConfirmationOverride = _ => Task.FromResult(ChatViewModel.DiagnosticsSaveChoice.WithLogs);
        WorkerStatus remote = SupportedVersionStatus();
        remote.Target = new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Remote, DisplayName = "devbox" };
        await bridge.PublishStateAsync(remote);

        await RunComposerAsync(vm, "/diagnostics relative.zip");
        Assert.AreEqual(0, bridge.SaveFeedbackRequests.Count);

        await RunComposerAsync(vm, "/diagnostics /tmp/codex-diag.zip");

        SaveFeedbackRequest request = bridge.SaveFeedbackRequests.Single();
        Assert.AreEqual("/tmp/codex-diag.zip", request.SavePath);
        Assert.IsTrue(request.IncludeLogs);
        Assert.IsTrue(vm.Items.Any(item => item.Text.Contains("Server path: /tmp/codex-diag.zip", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Diagnostics_UnconfirmedOutcomeIsReportedWithoutResend()
    {
        var bridge = new FakeWorkerBridge
        {
            SaveFeedbackHandler = (_, _) => Task.FromResult(new SaveFeedbackResult
            {
                Outcome = SaveFeedbackOutcome.Unconfirmed,
                Message = "The connection ended before the app-server confirmed the save.",
            }),
        };
        using ChatViewModel vm = CreateDiagnosticsViewModel(bridge, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip"));
        vm.DiagnosticsConfirmationOverride = _ => Task.FromResult(ChatViewModel.DiagnosticsSaveChoice.WithoutLogs);
        await bridge.PublishStateAsync(SupportedVersionStatus());

        await RunComposerAsync(vm, "/diagnostics");

        Assert.AreEqual(1, bridge.SaveFeedbackRequests.Count);
        Assert.IsTrue(vm.Items.Any(item => item.Role == "Error" && item.Text.Contains("confirmed the save", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Diagnostics_CancelSendsNothing()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = CreateDiagnosticsViewModel(bridge, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip"));
        vm.DiagnosticsConfirmationOverride = _ => Task.FromResult(ChatViewModel.DiagnosticsSaveChoice.Cancel);
        await bridge.PublishStateAsync(SupportedVersionStatus());

        await RunComposerAsync(vm, "/diagnostics");

        Assert.AreEqual(0, bridge.SaveFeedbackRequests.Count);
    }

    private static async Task<ChatViewModel> CreateCompactionViewModelAsync(FakeWorkerBridge bridge)
    {
        var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready, ThreadId = "thread-1" });
        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        await RunCommandAsync(vm.JoinThreadCommand);
        return vm;
    }

    [TestMethod]
    public async Task Compaction_RpcErrorIsReportedAsFailure()
    {
        var bridge = new FakeWorkerBridge
        {
            CompactThreadHandler = (_, _) => Task.FromException<CompactThreadResult>(new InvalidOperationException("boom")),
        };
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");

        Assert.IsTrue(vm.Items.Any(item => item.Text.Contains(ChatViewModel.CompactionFailedText, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Compaction_TurnEndingWithoutCompactionIsReportedAsFailure()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-compact",
        });

        Assert.AreEqual(1, vm.Items.Count(item => item.Text == ChatViewModel.CompactionFailedText));
    }

    [TestMethod]
    public async Task Compaction_CompletedCompactionIsNotReportedAsFailure()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");
        await RaiseContextCompactedAsync(vm, new ContextCompactionEvent { ThreadId = "thread-1", IsCompleted = true });
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-compact",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text == ChatViewModel.CompactionFailedText));
    }

    [TestMethod]
    public async Task Compaction_FailureNotifiedBeforeTheRequestReturnsIsReportedOnce()
    {
        var bridge = new FakeWorkerBridge();
        bridge.CompactThreadHandler = async (_, _) =>
        {
            await bridge.PublishConversationEventAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.TurnCompleted,
                ThreadId = "thread-1",
                TurnId = "turn-compact",
            });
            return new CompactThreadResult();
        };
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-later",
        });

        Assert.AreEqual(1, vm.Items.Count(item => item.Text == ChatViewModel.CompactionFailedText),
            "The early failure is reported, and a later unrelated turn is not.");
    }

    [TestMethod]
    public async Task Compaction_BackgroundFailureDoesNotPolluteSelectedThreadAndClearsTracking()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");
        vm.SelectedThread = new ThreadSummary { Id = "thread-2" };
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.Error,
            ThreadId = "thread-1",
            Text = "Compaction failed on thread-1.",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text == ChatViewModel.CompactionFailedText),
            "A background thread's compaction failure must not appear in the selected transcript.");
        Assert.AreNotEqual(ChatViewModel.CompactionFailedText, vm.SlashCommands.StatusAnnouncement,
            "A background thread's failure must not replace the selected thread's command status.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-later",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text == ChatViewModel.CompactionFailedText),
            "The failure event retires tracking even while its thread is not selected.");
    }

    [TestMethod]
    public async Task Compaction_BackgroundCompletionDoesNotPolluteSelectedThreadAndClearsTracking()
    {
        var bridge = new FakeWorkerBridge();
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        await RunComposerAsync(vm, "/compact");
        vm.SelectedThread = new ThreadSummary { Id = "thread-2" };
        await RaiseContextCompactedAsync(vm, new ContextCompactionEvent { ThreadId = "thread-1", IsCompleted = true });

        Assert.IsFalse(vm.Items.Any(item => item.Text == "Context compaction completed."),
            "A background thread's completion must not appear in the selected transcript.");
        Assert.AreNotEqual("Context compaction completed.", vm.SlashCommands.StatusAnnouncement,
            "A background thread's completion must not replace the selected thread's command status.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-1" };
        await bridge.PublishConversationEventAsync(new ConversationEvent
        {
            Kind = ConversationEventKind.TurnCompleted,
            ThreadId = "thread-1",
            TurnId = "turn-later",
        });

        Assert.IsFalse(vm.Items.Any(item => item.Text == ChatViewModel.CompactionFailedText),
            "The completion event retires tracking even while its thread is not selected.");
    }

    [TestMethod]
    public async Task Compaction_LateSuccessfulRpcResponseDoesNotPolluteSelectedThread()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestResult = new TaskCompletionSource<CompactThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            CompactThreadHandler = async (_, _) =>
            {
                requestStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test intentionally completes this RPC from the controlling test method.
                return await requestResult.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            },
        };
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        Task compact = RunComposerAsync(vm, "/compact");
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedThread = new ThreadSummary { Id = "thread-2" };
        requestResult.SetResult(new CompactThreadResult());
        await compact;

        Assert.IsFalse(vm.Items.Any(item => item.Text == "Context compaction started."),
            "A successful background thread's delayed RPC response must not appear in the selected transcript.");
        Assert.AreNotEqual("Context compaction started.", vm.SlashCommands.StatusAnnouncement,
            "A successful background thread's delayed RPC response must not replace the selected thread's command status.");
    }

    [TestMethod]
    public async Task Compaction_RpcFailureAfterSelectionChangeDoesNotPolluteSelectedThread()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestResult = new TaskCompletionSource<CompactThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            CompactThreadHandler = async (_, _) =>
            {
                requestStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test intentionally completes this RPC from the controlling test method.
                return await requestResult.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            },
        };
        using ChatViewModel vm = await CreateCompactionViewModelAsync(bridge);

        Task compact = RunComposerAsync(vm, "/compact");
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedThread = new ThreadSummary { Id = "thread-2" };
        requestResult.SetException(new InvalidOperationException("boom"));
        await compact;

        Assert.IsFalse(vm.Items.Any(item => item.Text == ChatViewModel.CompactionFailedText),
            "An RPC failure must not appear in a different thread selected while the request was pending.");
        Assert.AreNotEqual(ChatViewModel.CompactionFailedText, vm.SlashCommands.StatusAnnouncement,
            "An RPC failure must not replace the selected thread's command status.");
    }
}
