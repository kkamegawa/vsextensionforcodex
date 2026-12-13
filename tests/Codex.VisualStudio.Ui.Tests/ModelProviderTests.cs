using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;
using System.Globalization;
using System.IO;
using System.Text.Json;
using StreamJsonRpc;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private static readonly string[] AzureModelIds = ["azure-model"];
    private static readonly string[] ConfiguredDefaultModelIds = ["configured-default-model"];
    private static readonly string[] OpenAiModelIds = ["openai-model"];
    private static readonly string[] BuiltInFallbackModelIds = ["gpt-5-codex", "gpt-5"];
    private static readonly string[] ReasoningSummaryModeIds = ["auto", "concise", "detailed", "none"];
    private static readonly string[] EnglishReasoningSummaryModeLabels = ["Auto", "Concise", "Detailed", "None"];
    private static readonly string[] JapaneseReasoningSummaryModeLabels = ["自動", "簡潔", "詳細", "なし"];
    private static readonly string[] RequiredModelProviderStringKeys =
    [
        "Provider.DisplayNameDefault",
        "Provider.Type.OpenAI",
        "Provider.Type.CustomGateway",
        "Provider.Type.Bedrock",
        "Provider.Type.GoogleCloud",
        "Provider.Error.NotConfigured",
        "Provider.Error.PolicyConflict",
        "Provider.Error.Mismatch",
        "Provider.ResumeError.NotConfigured",
        "Provider.ResumeError.PolicyConflict",
        "Provider.ResumeError.Mismatch",
        "Provider.ResumeError.ReadOnlyGuidance",
        "Provider.FixedDefault",
        "Provider.DefaultWriteOutcomeUnknown",
        "Provider.DefaultRefreshFailed",
        "Provider.DefaultWriteFailed",
        "Provider.BaseUrlLabel",
        "Provider.Unknown",
        "Provider.SavedConversation",
        "Provider.SavedConversationHelp",
        "Provider.SelectionHelp",
        "Provider.SetDefault",
        "Provider.SetDefaultTooltip",
        "Provider.SelectorAutomationName",
        "Provider.DefaultChanged",
        "Provider.ModelsUnavailable",
        "Provider.GatewayOAuthReadFailed",
        "Provider.GatewayOAuthOperationFailed",
    ];

    [TestMethod]
    [DoNotParallelize]
    public void ModelProviderStringsArePresentInEnglishAndJapaneseResources()
    {
        using Stream? englishStream = typeof(LocalizedStrings).Assembly.GetManifestResourceStream("Codex.VisualStudio.Contracts.Strings.en.json");
        using Stream? japaneseStream = typeof(LocalizedStrings).Assembly.GetManifestResourceStream("Codex.VisualStudio.Contracts.Strings.ja.json");
        Assert.IsNotNull(englishStream);
        Assert.IsNotNull(japaneseStream);
        Dictionary<string, string> english = JsonSerializer.Deserialize<Dictionary<string, string>>(englishStream)!;
        Dictionary<string, string> japanese = JsonSerializer.Deserialize<Dictionary<string, string>>(japaneseStream)!;
        CollectionAssert.AreEquivalent(english.Keys.ToArray(), japanese.Keys.ToArray());
        foreach (string key in RequiredModelProviderStringKeys)
        {
            Assert.IsTrue(english.ContainsKey(key), $"English localization is missing the required key {key}.");
            Assert.IsTrue(japanese.ContainsKey(key), $"Japanese localization is missing the required key {key}.");
        }

        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            foreach ((string key, string expected) in english)
            {
                Assert.AreEqual(expected, LocalizedStrings.Get(key), $"English localization missing for {key}.");
                Assert.IsFalse(string.Equals(key, expected, StringComparison.Ordinal), $"English localization must not fall back to the key {key}.");
            }

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            foreach ((string key, string expected) in japanese)
            {
                Assert.AreEqual(expected, LocalizedStrings.Get(key), $"Japanese localization missing for {key}.");
                Assert.IsFalse(string.Equals(key, expected, StringComparison.Ordinal), $"Japanese localization must not fall back to the key {key}.");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ReasoningSummaryModesAreClosedAndLocalizedForCurrentUiCulture()
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            using var english = new ChatViewModel(
                new FakeWorkerBridge(),
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            CollectionAssert.AreEqual(ReasoningSummaryModeIds, english.ReasoningSummaryModes.Select(mode => mode.Id).ToArray());
            CollectionAssert.AreEqual(EnglishReasoningSummaryModeLabels, english.ReasoningSummaryModes.Select(mode => mode.DisplayText).ToArray());

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            using var japanese = new ChatViewModel(
                new FakeWorkerBridge(),
                autoConnect: false,
                settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            CollectionAssert.AreEqual(JapaneseReasoningSummaryModeLabels, japanese.ReasoningSummaryModes.Select(mode => mode.DisplayText).ToArray());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [TestMethod]
    public async Task ChatViewModel_ConfiguredDefaultScopesOAuthButNotNewConversationRequests()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "azure"),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread", ModelProviderId = "azure" }),
            ListModelsHandler = (request, _) =>
            {
                string modelId = request.ModelProviderId is null ? "configured-default-model" : request.ModelProviderId + "-model";
                return Task.FromResult(new ListModelsResult
                {
                    Models = [new ModelInfo { Id = modelId }],
                    DefaultModel = modelId,
                });
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAsync(() => bridge.LastReadGatewayOAuthRequest?.ProviderId == "azure");

        Assert.AreEqual("azure", vm.SelectedModelProviderId, "The provider catalog identifies the effective configured provider for OAuth.");
        Assert.AreEqual("Azure", vm.CurrentModelProviderName, "A new conversation shows the provider marked as the configured default.");
        Assert.IsNull(bridge.LastListModelsRequest?.ModelProviderId, "New-conversation model listing must let the app-server use its configured default.");
        CollectionAssert.AreEqual(ConfiguredDefaultModelIds, vm.Models.ToArray());

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.IsNull(bridge.LastStartThreadRequest?.ModelProviderId, "New conversations must let the app-server use its configured default.");
        Assert.AreEqual("azure", vm.SelectedThread?.ModelProviderId, "The app-server response reports the effective provider without a request override.");

        int modelListCallsBeforeSavedThread = bridge.ModelListCallCount;
        vm.SelectedThread = new ThreadSummary { Id = "saved-thread", ModelProviderId = "openai" };
        await WaitForAsync(() =>
            bridge.ModelListCallCount > modelListCallsBeforeSavedThread
            && bridge.LastListModelsRequest?.ModelProviderId == "openai");
        Assert.AreEqual("openai", bridge.LastListModelsRequest?.ModelProviderId, "A saved conversation must use its stored provider.");
        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName, "A saved conversation shows its stored provider, resolved through the catalog.");
        Assert.IsTrue(vm.ShowSelectedThreadProvider);
        Assert.IsTrue(vm.SelectedThreadProviderText.Contains("OpenAI", StringComparison.Ordinal));

        vm.SelectedThread = new ThreadSummary
        {
            Id = "named-saved-thread",
            ModelProviderId = "openai",
            ModelProviderName = "Saved OpenAI",
        };
        Assert.AreEqual("Saved OpenAI", vm.CurrentModelProviderName, "A saved provider name takes precedence over the catalog name.");

        int modelListCallsBeforeUnknownProvider = bridge.ModelListCallCount;
        vm.SelectedThread = new ThreadSummary { Id = "unknown-provider-thread", ModelProviderId = "future-provider" };
        await WaitForAsync(() => bridge.ModelListCallCount > modelListCallsBeforeUnknownProvider);
        Assert.AreEqual(LocalizedStrings.Get("Provider.Unknown"), vm.CurrentModelProviderName);
        Assert.IsTrue(vm.ShowCurrentModelProviderName);

        int modelListCallsBeforeLegacyThread = bridge.ModelListCallCount;
        vm.SelectedThread = new ThreadSummary { Id = "legacy-thread" };
        await WaitForAsync(() => bridge.ModelListCallCount > modelListCallsBeforeLegacyThread);
        Assert.IsNull(bridge.LastListModelsRequest?.ModelProviderId, "A saved conversation without provider metadata must not inherit the configured provider.");
        Assert.AreEqual(string.Empty, vm.CurrentModelProviderName);
        Assert.IsFalse(vm.ShowCurrentModelProviderName);
    }

    [TestMethod]
    public async Task ChatViewModel_LoadingDefaultProviderNotifiesRemoteUiHeader()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        var changedProperties = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        vm.PropertyChanged += (_, args) => changedProperties.Enqueue(args.PropertyName);

        Assert.IsFalse(vm.ShowCurrentModelProviderName);

        await vm.PopulateModelsAsync();

        string?[] notifications = changedProperties.ToArray();
        CollectionAssert.DoesNotContain(notifications, "SetSelectedModelProviderId",
            "Remote UI cannot resolve a property-change notification named after a method.");
        CollectionAssert.Contains(notifications, nameof(ChatViewModel.SelectedModelProviderId));
        CollectionAssert.Contains(notifications, nameof(ChatViewModel.ShowCurrentModelProviderName));
        CollectionAssert.Contains(notifications, nameof(ChatViewModel.CurrentModelProviderName));
        Assert.IsTrue(vm.ShowCurrentModelProviderName);
        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName);
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadDoesNotForwardLegacyProviderSelection()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread", ModelProviderId = "openai" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        vm.SelectedModelProviderId = "azure";
        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName, "The header follows the configured default instead of the legacy composer selection.");
        vm.SelectedThread = new ThreadSummary { Id = "saved-thread", ModelProviderId = "openai" };

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual(1, bridge.StartThreadCallCount);
        Assert.IsNotNull(bridge.LastStartThreadRequest);
        Assert.IsNull(bridge.LastStartThreadRequest!.ModelProviderId, "The new conversation always follows the app-server configuration.");
        Assert.AreEqual("openai", vm.SelectedThread?.ModelProviderId, "The app-server starts the thread with its configured default.");
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadWithoutProviderMetadataShowsConfiguredDefaultAndNotifiesRemoteUi()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        var changedProperties = new List<string?>();
        vm.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual("new-thread", vm.SelectedThread?.Id);
        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName);
        Assert.IsTrue(vm.ShowCurrentModelProviderName);
        CollectionAssert.Contains(changedProperties, nameof(ChatViewModel.CurrentModelProviderName));
        CollectionAssert.Contains(changedProperties, nameof(ChatViewModel.ShowCurrentModelProviderName));

        vm.SelectedThread = new ThreadSummary { Id = "legacy-thread" };
        Assert.AreEqual(string.Empty, vm.CurrentModelProviderName, "A providerless historical thread must not inherit a new conversation's provider snapshot.");
        Assert.IsFalse(vm.ShowCurrentModelProviderName);
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadWithoutProviderMetadataShowsDefaultWhenCatalogArrivesLater()
    {
        var catalogRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogResponse = new TaskCompletionSource<ListModelProvidersResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) =>
            {
                catalogRequested.TrySetResult();
#pragma warning disable VSTHRD003 // The test controls the response to verify late catalog delivery.
                return catalogResponse.Task;
#pragma warning restore VSTHRD003
            },
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(ProviderCatalog(defaultProviderId: "azure")),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        Task ready = bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAsync(() => vm.Status.State == WorkerConnectionState.Ready);
        Task catalogLoad = vm.PopulateModelsAsync();
        await catalogRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual("new-thread", vm.SelectedThread?.Id);
        Assert.IsFalse(vm.ShowCurrentModelProviderName, "The provider label stays hidden until the configured catalog is known.");

        catalogResponse.TrySetResult(ProviderCatalog(defaultProviderId: "openai"));
        await Task.WhenAll(ready, catalogLoad).WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => vm.ShowCurrentModelProviderName);

        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName);

        ThreadSummary createdThread = vm.SelectedThread!;
        vm.SelectedThread = null;
        vm.SelectedModelProviderId = "azure";
        await RunCommandAsync(vm.SetDefaultModelProviderCommand);
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);

        vm.SelectedThread = createdThread;
        Assert.AreEqual("OpenAI", vm.CurrentModelProviderName, "A created conversation keeps the provider first resolved when its late catalog arrives.");
    }

    [TestMethod]
    public async Task ChatViewModel_LateDefaultDoesNotRelabelThreadWhenInitialCatalogHasNoDefault()
    {
        var catalogRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogResponse = new TaskCompletionSource<ListModelProvidersResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) =>
            {
                catalogRequested.TrySetResult();
#pragma warning disable VSTHRD003 // The test controls the response to verify late catalog delivery.
                return catalogResponse.Task;
#pragma warning restore VSTHRD003
            },
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(ProviderCatalog(defaultProviderId: "azure")),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        Task ready = bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAsync(() => vm.Status.State == WorkerConnectionState.Ready);
        Task catalogLoad = vm.PopulateModelsAsync();
        await catalogRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await RunCommandAsync(vm.NewThreadCommand);
        ThreadSummary createdThread = vm.SelectedThread!;
        Assert.IsFalse(vm.ShowCurrentModelProviderName);

        catalogResponse.TrySetResult(ProviderCatalog(defaultProviderId: "missing-provider"));
        await Task.WhenAll(ready, catalogLoad).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(vm.ShowCurrentModelProviderName, "The first catalog without a default leaves the new conversation's provider unresolved.");

        vm.SelectedThread = null;
        vm.SelectedModelProviderId = "azure";
        await RunCommandAsync(vm.SetDefaultModelProviderCommand);
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);

        vm.SelectedThread = createdThread;
        Assert.AreEqual(string.Empty, vm.CurrentModelProviderName, "A later default is not assigned to a conversation whose first catalog had no default.");
        Assert.IsFalse(vm.ShowCurrentModelProviderName);
    }

    [TestMethod]
    public async Task ChatViewModel_SavedThreadProviderLoadsModelsAndOAuthWhenCatalogIsNotLoaded()
    {
        var bridge = new FakeWorkerBridge
        {
            ReadGatewayOAuthHandler = (request, _) => Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                ModelProviderId = request.ProviderId,
                Message = $"OAuth status for {request.ProviderId}",
                State = InteractionAuthState.Authenticated,
            }),
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "azure-model" }],
                DefaultModel = "azure-model",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        vm.SelectedThread = new ThreadSummary { Id = "saved-thread", ModelProviderId = "azure" };

        await WaitForAsync(() => bridge.LastListModelsRequest?.ModelProviderId == "azure"
            && bridge.ReadGatewayOAuthCallCount > 0);

        Assert.AreEqual(1, bridge.ListModelProvidersCallCount);
        Assert.AreEqual("azure", bridge.LastListModelsRequest?.ModelProviderId);
        Assert.AreEqual("azure", bridge.LastReadGatewayOAuthRequest?.ProviderId);
        Assert.AreEqual(InteractionAuthState.Authenticated, vm.InteractionAuthStatus?.State);
        CollectionAssert.AreEqual(AzureModelIds, vm.Models.ToArray());
    }

    [TestMethod]
    public async Task ChatViewModel_EmptyFailedProviderCatalogCanBeRetried()
    {
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) => Interlocked.Increment(ref catalogCalls) == 1
                ? Task.FromResult(new ListModelProvidersResult
                {
                    DefaultCatalogRefreshFailed = true,
                    Providers = [],
                })
                : Task.FromResult(ProviderCatalog(defaultProviderId: "azure")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        Assert.AreEqual(0, vm.ModelProviders.Count);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultRefreshFailed"), vm.ModelProviderStatusText);

        await vm.PopulateModelsAsync();

        Assert.AreEqual(2, bridge.ListModelProvidersCallCount);
        Assert.AreEqual("azure", vm.SelectedModelProviderId);
        Assert.AreEqual(2, vm.ModelProviders.Count);
        Assert.IsTrue(vm.ModelProviders.Any(provider => provider.Id == "openai"));
        Assert.IsTrue(vm.ModelProviders.Any(provider => provider.Id == "azure"));
        Assert.IsFalse(vm.ShowModelProviderStatus);
    }

    [TestMethod]
    public async Task ChatViewModel_InitialProviderCatalogLoadsModelsOnlyOnce()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (request, _) => Task.FromResult(new ListModelsResult
            {
                Models = [new ModelInfo { Id = $"{request.ModelProviderId}-model" }],
                DefaultModel = $"{request.ModelProviderId}-model",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        Assert.AreEqual(1, bridge.ListModelProvidersCallCount);
        Assert.AreEqual(1, bridge.ModelListCallCount);
        Assert.IsNull(bridge.LastListModelsRequest?.ModelProviderId, "New-conversation model listing uses the app-server default.");
    }

    [TestMethod]
    public async Task ChatViewModel_SuccessfulModelReadDoesNotClearProviderCatalogFailure()
    {
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) => Task.FromException<ListModelProvidersResult>(new InvalidOperationException("catalog unavailable")),
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "gpt-5" }],
                DefaultModel = "gpt-5",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        Assert.AreEqual(1, bridge.ModelListCallCount);
        Assert.IsTrue(vm.Models.Contains("gpt-5"));
        Assert.AreEqual(LocalizedStrings.Get("Provider.ModelsUnavailable"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadProviderRejectionFailsTrackedMutationAndKeepsGuidance()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromException<ThreadSummary>(
                new RemoteInvocationException(
                    "provider response included sensitive text",
                    WorkerErrorCodes.UpstreamOperationFailed,
                    ProviderErrorCodes.ModelProviderNotConfigured)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual(1, bridge.StartThreadCallCount);
        Assert.IsNull(vm.SelectedThread);
        Assert.AreEqual(LocalizedStrings.Get("Provider.Error.NotConfigured"), vm.ModelProviderStatusText);
        Assert.IsFalse(vm.ModelProviderStatusText.Contains("sensitive", StringComparison.Ordinal));
        Assert.IsFalse(vm.RecoveryStatusText.Contains("provider response included sensitive text", StringComparison.Ordinal));
        Assert.IsFalse(vm.Items.Any(item => item.Text.Contains("provider response included sensitive text", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadUnknownProviderErrorReportsUnknownOutcomeWithoutShowingDetails()
    {
        const string message = "Provider request failed at [endpoint redacted].";
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromException<ThreadSummary>(
                new RemoteInvocationException(message, WorkerErrorCodes.UpstreamOperationFailed, errorData: null)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        await RunCommandAsync(vm.NewThreadCommand);

        Assert.AreEqual(1, bridge.StartThreadCallCount);
        Assert.IsNull(vm.SelectedThread);
        Assert.AreEqual(string.Empty, vm.ModelProviderStatusText, "An unknown dispatched outcome is reported by the recovery status, not as a definite provider rejection.");
        Assert.IsFalse(vm.ShowModelProviderStatus);
        Assert.IsFalse(string.IsNullOrWhiteSpace(vm.RecoveryStatusText), "The dispatched mutation exposes its recovery status.");
        Assert.IsFalse(vm.RecoveryStatusText.Contains(message, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_NewThreadUsesConfiguredDefaultWhenTrackedMutationIsDelayed()
    {
        var mutationUiHopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMutationUiHop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startRequestReceived = new TaskCompletionSource<StartThreadRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startThreadResponse = new TaskCompletionSource<ThreadSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "azure"),
            StartThreadHandler = (request, _) =>
            {
                startRequestReceived.TrySetResult(request);
#pragma warning disable VSTHRD003 // The test controls the response to keep thread creation in flight.
                return startThreadResponse.Task;
#pragma warning restore VSTHRD003
            },
        };
        Func<Action, Task> trackedMutationUiAsync = async action =>
        {
            mutationUiHopStarted.TrySetResult();
            await releaseMutationUiHop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            action();
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, trackedMutationUiAsync: trackedMutationUiAsync);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        Task starting = RunCommandAsync(vm.NewThreadCommand);
        try
        {
            await mutationUiHopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNull(bridge.LastStartThreadRequest, "The tracked mutation must still be waiting before its RPC dispatch.");

            releaseMutationUiHop.TrySetResult();
            StartThreadRequest request = await startRequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            startThreadResponse.TrySetResult(new ThreadSummary { Id = "thread-default", ModelProviderId = "azure" });
#pragma warning disable VSTHRD003 // The test awaits the specific NewThread command it started above.
            await starting.WaitAsync(TimeSpan.FromSeconds(5));
#pragma warning restore VSTHRD003

            Assert.IsNull(request.ModelProviderId, "The configured provider is resolved by the app-server.");
            Assert.AreEqual("azure", vm.SelectedThread?.ModelProviderId);
        }
        finally
        {
            releaseMutationUiHop.TrySetResult();
            startThreadResponse.TrySetResult(new ThreadSummary { Id = "thread-default", ModelProviderId = "azure" });
        }
    }

    [TestMethod]
    public async Task ChatViewModel_StaleProviderCatalogResponseDoesNotOverwriteNewerCatalog()
    {
        var firstResponse = new TaskCompletionSource<ListModelProvidersResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) => Interlocked.Increment(ref catalogCalls) == 1
                ? firstResponse.Task
                : Task.FromResult(ProviderCatalog(defaultProviderId: "azure")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        Task firstPopulation = vm.PopulateModelsAsync();
        await WaitForAsync(() => Volatile.Read(ref catalogCalls) == 1);
        Task secondPopulation = vm.PopulateModelsAsync();
        await WaitForAsync(() => Volatile.Read(ref catalogCalls) == 2);
        await secondPopulation;

        firstResponse.SetResult(ProviderCatalog(defaultProviderId: "openai"));
        await firstPopulation;

        Assert.AreEqual("azure", vm.ModelProviders.Single(provider => provider.IsDefault).Id);
    }

    [TestMethod]
    public async Task ChatViewModel_SetDefaultModelProviderWritesOnceAndRefreshesCatalog()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "azure",
                Providers =
                [
                    new ModelProviderInfo { Id = "azure", Name = "Azure", Type = "custom" },
                    new ModelProviderInfo { Id = "openai", Name = "OpenAI", Type = "openai" },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        vm.SelectedModelProviderId = "azure";
        bool sawProviderMove = false;
        bool bindingClearedSelectionDuringCatalogUpdate = false;
        vm.ModelProviders.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
            {
                sawProviderMove = true;
                vm.SelectedModelProviderId = null;
                bindingClearedSelectionDuringCatalogUpdate |= vm.SelectedModelProviderId is null;
            }
        };
        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.IsTrue(sawProviderMove, "The reordered result must exercise the selector's collection-move path.");
        Assert.IsFalse(bindingClearedSelectionDuringCatalogUpdate);
        Assert.AreEqual("azure", vm.SelectedModelProviderId);
        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount, "The default action must issue one write with no retry.");
        Assert.AreEqual("azure", bridge.LastSetDefaultModelProviderRequest?.ProviderId);
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);
        Assert.AreEqual("Azure", vm.CurrentModelProviderName, "The header follows the catalog's updated configured default.");
        Assert.IsFalse(vm.CanSetDefaultModelProvider);
        Assert.IsTrue(vm.ShowModelProviderStatus);
    }

    [TestMethod]
    public async Task ChatViewModel_SetDefaultModelProviderRequiresReadyWorkerAndTracksStatusChanges()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread", ModelProviderId = "openai" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        vm.SelectedModelProviderId = "azure";

        Assert.IsFalse(vm.CanSetDefaultModelProvider, "Disconnected workers cannot change the default provider.");

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.IsTrue(vm.CanSetDefaultModelProvider);

        foreach (WorkerConnectionState state in new[] { WorkerConnectionState.Connecting, WorkerConnectionState.Degraded })
        {
            await bridge.PublishStateAsync(new WorkerStatus { State = state });

            Assert.IsFalse(vm.CanSetDefaultModelProvider, $"The default-provider action must be disabled while the worker is {state}.");
            await RunCommandAsync(vm.SetDefaultModelProviderCommand);
            Assert.AreEqual(0, bridge.SetDefaultModelProviderCallCount);
        }

        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        Assert.IsTrue(vm.CanSetDefaultModelProvider, "A ready worker re-enables the explicit action.");
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultCatalogRemovingSelectedProviderRefreshesGatewayOAuth()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (request, _) => Task.FromResult(new ListModelsResult
            {
                Models = [new ModelInfo { Id = $"{request.ModelProviderId}-model" }],
                DefaultModel = $"{request.ModelProviderId}-model",
            }),
            ReadGatewayOAuthHandler = (request, _) => Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                ModelProviderId = request.ProviderId,
                Message = $"OAuth status for {request.ProviderId}",
                State = InteractionAuthState.Authenticated,
            }),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "openai",
                Providers = [new ModelProviderInfo { Id = "openai", Name = "OpenAI", Type = "openai" }],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await WaitForAsync(() => vm.InteractionAuthStatus?.StatusText == "OAuth status for openai");
        vm.SelectedModelProviderId = "azure";
        await WaitForAsync(() => vm.InteractionAuthStatus?.StatusText == "OAuth status for azure");
        int readsBeforeDefaultChange = bridge.ReadGatewayOAuthCallCount;

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        await WaitForAsync(() => bridge.ReadGatewayOAuthCallCount > readsBeforeDefaultChange
            && bridge.LastReadGatewayOAuthRequest?.ProviderId == "openai"
            && vm.InteractionAuthStatus?.StatusText == "OAuth status for openai");

        Assert.AreEqual("openai", vm.SelectedModelProviderId);
        Assert.AreEqual("OAuth status for openai", vm.InteractionAuthStatus?.StatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_NullDefaultProviderRefreshPreservesCatalogAndReportsRefreshFailure()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "azure",
                Providers = null!,
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(2, vm.ModelProviders.Count);
        Assert.IsTrue(vm.ModelProviders.Any(provider => provider.Id == "openai"));
        Assert.IsTrue(vm.ModelProviders.Any(provider => provider.Id == "azure"));
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultRefreshFailed"), vm.ModelProviderStatusText);
        Assert.AreNotEqual(LocalizedStrings.Get("Provider.DefaultWriteOutcomeUnknown"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_SetDefaultModelProviderFailureKeepsCatalogAndDoesNotRetry()
    {
        const string secret = "secret-provider-write";
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromException<ListModelProvidersResult>(
                new RemoteInvocationException(
                    $"Bearer {secret}",
                    WorkerErrorCodes.UpstreamOperationRejected,
                    "setDefaultRejected")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount, "A rejected write is definite and must not be retried.");
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "openai").IsDefault);
        Assert.IsFalse(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);
        Assert.IsTrue(vm.ShowModelProviderStatus);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultWriteFailed"), vm.ModelProviderStatusText);
        Assert.IsFalse(vm.ModelProviderStatusText.Contains(secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownRemoteProviderFailureUsesTheConfirmedRefreshedDefault()
    {
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) => Task.FromResult(ProviderCatalog(
                Interlocked.Increment(ref catalogCalls) == 1 ? "openai" : "azure")),
            SetDefaultModelProviderHandler = (_, _) => Task.FromException<ListModelProvidersResult>(
                new RemoteInvocationException(
                    "provider response was lost",
                    WorkerErrorCodes.UpstreamOperationFailed,
                    "connectionLost")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount, "An unknown write outcome must not be retried.");
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultChanged"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultProviderUnknownOutcomeUsesTheConfirmedCatalog()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "azure",
                DefaultWriteOutcomeUnknown = true,
                Providers = ProviderCatalog("azure").Providers,
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount);
        Assert.AreEqual("azure", vm.ModelProviders.Single(provider => provider.IsDefault).Id);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultChanged"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultCatalogRefreshFailureShowsKnownChangedDefault()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "azure",
                DefaultCatalogRefreshFailed = true,
                Providers = ProviderCatalog("openai").Providers,
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount);
        Assert.AreEqual("azure", vm.ModelProviders.Single(provider => provider.IsDefault).Id);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultRefreshFailed"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownWriteWithEmptyCatalogPreservesTheLastUsableSelector()
    {
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) => Interlocked.Increment(ref catalogCalls) == 1
                ? Task.FromResult(ProviderCatalog(defaultProviderId: "openai"))
                : Task.FromResult(ProviderCatalog(defaultProviderId: "azure")),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultWriteOutcomeUnknown = true,
                Providers = Array.Empty<ModelProviderInfo>(),
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(2, vm.ModelProviders.Count);
        Assert.AreEqual("azure", vm.SelectedModelProviderId);
        Assert.AreEqual(2, bridge.ListModelProvidersCallCount, "An empty uncertain result must trigger a fresh provider catalog read.");
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "azure").IsDefault);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultChanged"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_UnknownWriteWithEmptyCatalogKeepsUnknownGuidanceWhenRefreshDoesNotConfirmDefault()
    {
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) =>
            {
                Interlocked.Increment(ref catalogCalls);
                return Task.FromResult(ProviderCatalog(defaultProviderId: "openai"));
            },
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultWriteOutcomeUnknown = true,
                Providers = Array.Empty<ModelProviderInfo>(),
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(2, bridge.ListModelProvidersCallCount);
        Assert.AreEqual("openai", vm.ModelProviders.Single(provider => provider.IsDefault).Id);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultWriteOutcomeUnknown"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_DefaultWriteDoesNotReportSuccessWhenRefreshedCatalogDisagrees()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(ProviderCatalog(defaultProviderId: "openai")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        vm.SelectedModelProviderId = "azure";

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.AreEqual(1, bridge.SetDefaultModelProviderCallCount);
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.Id == "openai").IsDefault);
        Assert.AreEqual(LocalizedStrings.Get("Provider.DefaultRefreshFailed"), vm.ModelProviderStatusText);
        Assert.AreNotEqual(LocalizedStrings.Get("Provider.DefaultChanged"), vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_CatalogFallbackDoesNotReloadTheSavedThreadProvider()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (request, _) =>
            {
                string modelId = $"{request.ModelProviderId}-model";
                return Task.FromResult(new ListModelsResult { Models = [new ModelInfo { Id = modelId }], DefaultModel = modelId });
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        vm.SelectedThread = new ThreadSummary { Id = "saved-thread", ModelProviderId = "azure" };
        await WaitForAsync(() => bridge.LastListModelsRequest?.ModelProviderId == "azure"
            && vm.Models.Contains("azure-model"));

        Assert.AreEqual("azure", bridge.LastListModelsRequest?.ModelProviderId);
        Assert.AreEqual(1, bridge.ModelListCallCount, "The automatic catalog load should fetch the saved conversation's provider models once.");
    }

    [TestMethod]
    public async Task ChatViewModel_ProviderCatalogDeduplicatesAndReconcilesItemsById()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "openai",
                Providers =
                [
                    new ModelProviderInfo { Id = "openai", Name = "OpenAI", Type = "openai" },
                    new ModelProviderInfo { Id = "azure", Name = "Azure", Type = "custom" },
                    new ModelProviderInfo { Id = "bedrock", Name = "Bedrock", Type = "bedrock" },
                ],
            },
            SetDefaultModelProviderHandler = (_, _) => Task.FromResult(new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "azure",
                Providers =
                [
                    new ModelProviderInfo { Id = "azure", Name = "Azure Updated", Type = "custom" },
                    new ModelProviderInfo { Id = "azure", Name = "Duplicate Azure", Type = "custom" },
                    new ModelProviderInfo { Id = "openai", Name = "OpenAI Updated", Type = "openai" },
                ],
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        ModelProviderInfo openAiProvider = vm.ModelProviders.Single(provider => provider.Id == "openai");
        ModelProviderInfo azureProvider = vm.ModelProviders.Single(provider => provider.Id == "azure");
        vm.SelectedModelProviderId = "azure";
        bool sawRemoval = false;
        bool bindingClearedSelectionDuringCatalogUpdate = false;
        vm.ModelProviders.CollectionChanged += (_, args) =>
        {
            if (args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Move
                or System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
            {
                sawRemoval |= args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove;
                vm.SelectedModelProviderId = null;
                bindingClearedSelectionDuringCatalogUpdate |= vm.SelectedModelProviderId is null;
            }
        };

        await RunCommandAsync(vm.SetDefaultModelProviderCommand);

        Assert.IsTrue(sawRemoval, "The stale third provider must be removed from the reconciled catalog.");
        Assert.IsFalse(bindingClearedSelectionDuringCatalogUpdate);
        Assert.AreEqual(2, vm.ModelProviders.Count);
        Assert.AreEqual("azure", vm.ModelProviders[0].Id);
        Assert.AreEqual("openai", vm.ModelProviders[1].Id);
        Assert.AreSame(azureProvider, vm.ModelProviders[0]);
        Assert.AreSame(openAiProvider, vm.ModelProviders[1]);
        Assert.AreEqual("Azure Updated", azureProvider.Name);
        Assert.AreEqual("OpenAI Updated", openAiProvider.Name);
        Assert.AreEqual("azure", vm.ModelProviders.Single(provider => provider.IsDefault).Id);
        Assert.AreEqual("azure", vm.SelectedModelProviderId);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleModelListResponseDoesNotReplaceSavedProviderModels()
    {
        var staleModelList = new TaskCompletionSource<ListModelsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int modelListCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "openai-model" }],
                DefaultModel = "openai-model",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();

        bridge.ListModelsHandler = (_, _) => Interlocked.Increment(ref modelListCalls) == 1
            ? staleModelList.Task
            : Task.FromResult(new ListModelsResult
            {
                Models = [new ModelInfo { Id = "azure-model" }],
                DefaultModel = "azure-model",
            });
        Task stalePopulation = vm.PopulateModelsAsync();
        await WaitForAsync(() => Volatile.Read(ref modelListCalls) == 1);

        vm.SelectedThread = new ThreadSummary { Id = "saved-azure-thread", ModelProviderId = "azure" };
        await WaitForAsync(() =>
            Volatile.Read(ref modelListCalls) == 2
            && vm.Models.Contains("azure-model"));
        staleModelList.SetResult(new ListModelsResult
        {
            Models = [new ModelInfo { Id = "openai-model" }],
            DefaultModel = "openai-model",
        });
        await stalePopulation;

        CollectionAssert.AreEqual(AzureModelIds, vm.Models.ToArray());
        Assert.AreEqual("azure-model", vm.SelectedModel);
        Assert.AreEqual("azure", bridge.LastListModelsRequest?.ModelProviderId);
    }

    [TestMethod]
    public async Task ChatViewModel_SavedProviderModelListFailureDropsModelsFromThePreviousProvider()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ModelListResult = new ListModelsResult
            {
                Models = [new ModelInfo { Id = "openai-model" }],
                DefaultModel = "openai-model",
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        bridge.ListModelsHandler = (_, _) => Task.FromException<ListModelsResult>(new InvalidOperationException("provider model list failed"));

        vm.SelectedThread = new ThreadSummary { Id = "saved-azure-thread", ModelProviderId = "azure" };
        await WaitForAsync(() => vm.ShowModelProviderStatus && vm.SelectedModel == "gpt-5-codex");

        CollectionAssert.AreEqual(BuiltInFallbackModelIds, vm.Models.ToArray());
        Assert.IsFalse(vm.Models.Contains("openai-model"));
    }

    [TestMethod]
    public async Task ChatViewModel_SameProviderModelListRefreshFailureKeepsLastUsableModelsAndSelection()
    {
        int modelListCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (_, _) => Interlocked.Increment(ref modelListCalls) == 1
                ? Task.FromResult(new ListModelsResult
                {
                    Models = [new ModelInfo { Id = "openai-model" }],
                    DefaultModel = "openai-model",
                })
                : Task.FromException<ListModelsResult>(new InvalidOperationException("transient model list failure")),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        vm.SelectedModel = "openai-model";

        await vm.PopulateModelsAsync();

        CollectionAssert.AreEqual(OpenAiModelIds, vm.Models.ToArray());
        Assert.AreEqual("openai-model", vm.SelectedModel);
        Assert.AreEqual(LocalizedStrings.Get("Provider.ModelsUnavailable"), vm.ModelProviderStatusText);
        Assert.IsNull(bridge.LastListModelsRequest?.ModelProviderId, "The configured default model list request remains unscoped when it fails.");
    }

    [TestMethod]
    public async Task ChatViewModel_SavedProviderWithEmptyModelListKeepsBuiltInFallback()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (request, _) => request.ModelProviderId == "azure"
                ? Task.FromResult(new ListModelsResult())
                : Task.FromResult(new ListModelsResult
                {
                    Models = [new ModelInfo { Id = "openai-model" }],
                    DefaultModel = "openai-model",
                }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();

        vm.SelectedThread = new ThreadSummary { Id = "saved-azure-thread", ModelProviderId = "azure" };
        await WaitForAsync(() => bridge.LastListModelsRequest?.ModelProviderId == "azure"
            && vm.Models.SequenceEqual(BuiltInFallbackModelIds));

        CollectionAssert.AreEqual(BuiltInFallbackModelIds, vm.Models.ToArray());
        Assert.AreEqual(BuiltInFallbackModelIds[0], vm.SelectedModel);
        Assert.AreEqual("azure", bridge.LastListModelsRequest?.ModelProviderId);
    }

    [TestMethod]
    public async Task ChatViewModel_EmptyModelListClearsPreviousModelsAndSelection()
    {
        int modelListCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (_, _) => Interlocked.Increment(ref modelListCalls) == 1
                ? Task.FromResult(new ListModelsResult
                {
                    Models = [new ModelInfo { Id = "openai-model" }],
                    DefaultModel = "openai-model",
                })
                : Task.FromResult(new ListModelsResult()),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();
        Assert.AreEqual("openai-model", vm.SelectedModel);
        Assert.IsTrue(vm.Models.Contains("openai-model"));

        await vm.PopulateModelsAsync();

        Assert.AreEqual(2, bridge.ModelListCallCount);
        Assert.AreEqual(0, vm.Models.Count);
        Assert.IsNull(vm.SelectedModel);
        Assert.IsNull(bridge.LastListModelsRequest?.ModelProviderId, "New-conversation model listing uses the app-server default.");
    }

    [TestMethod]
    public async Task ChatViewModel_UnprojectedRemoteModelErrorDoesNotDisplayServerMessage()
    {
        const string secret = "Bearer secret-unprojected-provider-error";
        const string endpoint = "private.provider.example.test/v1";
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ListModelsHandler = (_, _) => Task.FromException<ListModelsResult>(
                new RemoteInvocationException($"{secret}; {endpoint}", -32603, errorData: null)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        Assert.AreEqual(LocalizedStrings.Get("Provider.ModelsUnavailable"), vm.ModelProviderStatusText);
        Assert.IsFalse(vm.ModelProviderStatusText.Contains(secret, StringComparison.Ordinal));
        Assert.IsFalse(vm.ModelProviderStatusText.Contains(endpoint, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_GatewayOAuthReadFailureShowsLocalizedSafeMessage()
    {
        const string secret = "bearer-secret-oauth-status";
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ReadGatewayOAuthHandler = (_, _) => Task.FromException<InteractionAuthStatus>(
                new RemoteInvocationException(secret, WorkerErrorCodes.UpstreamOperationFailed, errorData: null)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();
        await WaitForAsync(() => vm.InteractionAuthStatus?.State == InteractionAuthState.Failed);

        Assert.IsNotNull(vm.InteractionAuthStatus);
        Assert.AreEqual(LocalizedStrings.Get("Provider.GatewayOAuthReadFailed"), vm.InteractionAuthStatus.StatusText);
        Assert.IsFalse(vm.InteractionAuthStatus.StatusText.Contains(secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatViewModel_GatewayOAuthLoginFailureRetainsProviderScopeAndRetrySupport()
    {
        const string secret = "bearer-secret-oauth-login";
        int loginCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "azure"),
            LoginGatewayOAuthHandler = (_, _) =>
            {
                Interlocked.Increment(ref loginCalls);
                return Task.FromException<InteractionAuthStatus>(new InvalidOperationException(secret));
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        int previousStatusReads = bridge.ReadGatewayOAuthCallCount;
        bridge.ReadGatewayOAuthHandler = (request, _) => Task.FromResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            ModelProviderId = request.ProviderId,
            State = InteractionAuthState.Unavailable,
        });

        await RunCommandAsync(vm.ReadGatewayOAuthCommand);
        await WaitForAsync(() =>
            bridge.ReadGatewayOAuthCallCount > previousStatusReads
            && vm.ShowGatewayOAuthLogin);
        await RunCommandAsync(vm.LoginGatewayOAuthCommand);

        Assert.AreEqual(1, Volatile.Read(ref loginCalls));
        Assert.AreEqual("azure", bridge.LastReadGatewayOAuthRequest?.ProviderId);
        Assert.AreEqual("azure", bridge.LastLoginGatewayOAuthRequest?.ProviderId);
        Assert.IsTrue(vm.ShowGatewayOAuthLogin, "A failed provider-scoped login should preserve the selected provider scope and remain retryable.");
        Assert.IsNotNull(vm.InteractionAuthStatus, "A login failure should expose safe retry guidance.");
        Assert.AreEqual(LocalizedStrings.Get("Provider.GatewayOAuthOperationFailed"), vm.InteractionAuthStatus.StatusText);
        Assert.IsFalse(vm.InteractionAuthStatus.StatusText.Contains(secret, StringComparison.Ordinal));

        await RunCommandAsync(vm.LoginGatewayOAuthCommand);

        Assert.AreEqual(2, Volatile.Read(ref loginCalls), "The failed scoped login remains available for an explicit retry.");
        Assert.AreEqual("azure", bridge.LastLoginGatewayOAuthRequest?.ProviderId);
    }

    [TestMethod]
    public async Task ChatViewModel_GatewayOAuthCancelRemainsAvailableWhileSavedProviderStatusLoads()
    {
        var azureReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAzureRead = new TaskCompletionSource<InteractionAuthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        int azureReadCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ReadGatewayOAuthHandler = (request, _) =>
            {
                if (request.ProviderId == "openai")
                {
                    return Task.FromResult(new InteractionAuthStatus
                    {
                        IsLocal = true,
                        IsSupported = true,
                        ModelProviderId = "openai",
                        State = InteractionAuthState.LoginPending,
                    });
                }

                if (Interlocked.Increment(ref azureReadCount) == 1)
                {
                    azureReadStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test releases this provider read after the cancel path is verified.
                    return firstAzureRead.Task;
#pragma warning restore VSTHRD003
                }

                return Task.FromResult(new InteractionAuthStatus
                {
                    IsLocal = true,
                    IsSupported = true,
                    ModelProviderId = request.ProviderId,
                    State = InteractionAuthState.Unavailable,
                });
            },
        };
        IWorkerBridge recordingBridge = System.Reflection.DispatchProxy.Create<IWorkerBridge, GatewayOAuthCancelRecordingProxy>();
        var cancelRecorder = (GatewayOAuthCancelRecordingProxy)(object)recordingBridge;
        cancelRecorder.Inner = bridge;
        int cancelAttempts = 0;
        cancelRecorder.CancelHandler = (_, _) => Interlocked.Increment(ref cancelAttempts) == 1
            ? Task.FromException<InteractionAuthStatus>(new IOException("The cancellation response was lost."))
            : Task.FromResult(new InteractionAuthStatus
            {
                IsLocal = true,
                IsSupported = true,
                ModelProviderId = "openai",
                State = InteractionAuthState.Unavailable,
            });
        using var vm = new ChatViewModel(recordingBridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);
        await WaitForAsync(() => vm.InteractionAuthStatus?.State == InteractionAuthState.LoginPending);

        int readsBeforeSelection = bridge.ReadGatewayOAuthCallCount;
        vm.SelectedThread = new ThreadSummary { Id = "saved-azure-thread", ModelProviderId = "azure" };
        await azureReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(InteractionAuthState.LoginPending, vm.InteractionAuthStatus?.State);
        Assert.IsTrue(vm.CancelGatewayOAuthCommand.CanExecute, "A pending OAuth flow remains cancellable while the newly selected provider status is loading.");
        await RunCommandAsync(vm.CancelGatewayOAuthCommand);

        Assert.AreEqual(1, cancelRecorder.CancelCallCount, "The first cancel attempt was dispatched exactly once.");
        Assert.IsNotNull(cancelRecorder.LastCancelRequest);
        Assert.AreEqual(InteractionAuthState.LoginPending, vm.InteractionAuthStatus?.State, "A lost cancel response must leave a still-pending flow retryable.");
        Assert.IsTrue(vm.CancelGatewayOAuthCommand.CanExecute, "Cancel remains available when its own outcome is unknown.");

        await RunCommandAsync(vm.CancelGatewayOAuthCommand);

        Assert.AreEqual(2, cancelRecorder.CancelCallCount, "The explicit retry dispatches exactly one additional cancel.");
        Assert.IsNotNull(cancelRecorder.LastCancelRequest);
        Assert.IsTrue(bridge.ReadGatewayOAuthCallCount >= readsBeforeSelection + 2, "A confirmed cancel refreshes the currently selected provider after the operation.");
        Assert.AreEqual("azure", bridge.LastReadGatewayOAuthRequest?.ProviderId, "Cancel carries no provider id; status refresh targets the current provider.");
        Assert.IsTrue(typeof(OwnerScopedRequest).IsAssignableFrom(typeof(CancelGatewayOAuthRequest)));
        Assert.IsNull(typeof(CancelGatewayOAuthRequest).GetProperty("ProviderId"), "The cancel RPC targets the pending app-server Gateway OAuth flow and is owner-scoped, not provider-scoped.");
        Assert.AreEqual(bridge.LastReadGatewayOAuthRequest!.StatePartitionFingerprint, cancelRecorder.LastCancelRequest!.StatePartitionFingerprint);
        Assert.AreEqual(bridge.LastReadGatewayOAuthRequest.OwnerGeneration, cancelRecorder.LastCancelRequest.OwnerGeneration);
        Assert.AreEqual(bridge.LastReadGatewayOAuthRequest.ConnectionGeneration, cancelRecorder.LastCancelRequest.ConnectionGeneration);
        firstAzureRead.TrySetResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            ModelProviderId = "azure",
            State = InteractionAuthState.Unavailable,
        });
        await WaitForAsync(() => vm.InteractionAuthStatus?.State == InteractionAuthState.Unavailable);
    }

    [TestMethod]
    public async Task ChatViewModel_LateGatewayOAuthCancelFailureDoesNotReplaceAnotherProviderStatus()
    {
        var azureReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var azureRead = new TaskCompletionSource<InteractionAuthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelResult = new TaskCompletionSource<InteractionAuthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            ReadGatewayOAuthHandler = (request, _) =>
            {
                if (request.ProviderId == "openai")
                {
                    return Task.FromResult(new InteractionAuthStatus
                    {
                        IsLocal = true,
                        IsSupported = true,
                        ModelProviderId = "openai",
                        State = InteractionAuthState.LoginPending,
                    });
                }

                azureReadStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test publishes Azure's status before completing the older cancel request.
                return azureRead.Task;
#pragma warning restore VSTHRD003
            },
        };
        IWorkerBridge recordingBridge = System.Reflection.DispatchProxy.Create<IWorkerBridge, GatewayOAuthCancelRecordingProxy>();
        var cancelRecorder = (GatewayOAuthCancelRecordingProxy)(object)recordingBridge;
        cancelRecorder.Inner = bridge;
        cancelRecorder.CancelHandler = (_, _) =>
        {
            cancelStarted.TrySetResult();
#pragma warning disable VSTHRD003 // The test completes the cancel response after the newer provider status arrives.
            return cancelResult.Task;
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(recordingBridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });
        await RunCommandAsync(vm.ReadGatewayOAuthCommand);
        await WaitForAsync(() => vm.InteractionAuthStatus?.State == InteractionAuthState.LoginPending);

        Task cancelTask = RunCommandAsync(vm.CancelGatewayOAuthCommand);
        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SelectedThread = new ThreadSummary { Id = "saved-azure-thread", ModelProviderId = "azure" };
        await azureReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        azureRead.SetResult(new InteractionAuthStatus
        {
            IsLocal = true,
            IsSupported = true,
            ModelProviderId = "azure",
            Message = "Azure provider status is current.",
            State = InteractionAuthState.Unavailable,
        });
        await WaitForAsync(() => vm.InteractionAuthStatus?.State == InteractionAuthState.Unavailable
            && vm.InteractionAuthStatus.StatusText == "Azure provider status is current.");

        cancelResult.SetException(new IOException("The older cancellation response was lost."));
        await cancelTask;

        Assert.AreEqual(1, cancelRecorder.CancelCallCount);
        Assert.AreEqual(InteractionAuthState.Unavailable, vm.InteractionAuthStatus?.State);
        Assert.AreEqual("Azure provider status is current.", vm.InteractionAuthStatus?.StatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_StaleProviderCatalogFailureDoesNotReplaceTheCurrentStatus()
    {
        var staleCatalogStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleCatalog = new TaskCompletionSource<ListModelProvidersResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int catalogCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListModelProvidersHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref catalogCalls) == 1)
                {
                    staleCatalogStarted.TrySetResult();
                    return staleCatalog.Task.ContinueWith(static completed => completed.GetAwaiter().GetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                return Task.FromResult(ProviderCatalog(defaultProviderId: "azure"));
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        Task stalePopulation = vm.PopulateModelsAsync();
        await staleCatalogStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.PopulateModelsAsync();
        staleCatalog.SetException(new InvalidOperationException("stale provider catalog failed"));
        await stalePopulation;

        Assert.IsFalse(vm.ShowModelProviderStatus, "A stale catalog failure must not overwrite the current provider catalog state.");
        Assert.IsTrue(vm.ModelProviders.Single(provider => provider.IsDefault).Id == "azure");
    }

    [TestMethod]
    public async Task ChatViewModel_OwnerChangeClearsProviderCatalog()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "openai"),
            StartThreadHandler = (_, _) => Task.FromResult(new ThreadSummary { Id = "new-thread", ModelProviderId = "openai" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(OwnerStatus("provider-owner-a", 1, 1));
        await vm.PopulateModelsAsync();

        Assert.AreEqual("openai", vm.SelectedModelProviderId);
        await bridge.PublishStateAsync(OwnerStatus("provider-owner-b", 2, 2));

        Assert.IsNull(vm.SelectedModelProviderId);
        Assert.AreEqual(0, vm.ModelProviders.Count);
        Assert.AreEqual(string.Empty, vm.CurrentModelProviderName);
        Assert.IsFalse(vm.ShowCurrentModelProviderName);
    }

    [TestMethod]
    public async Task ChatViewModel_ProviderRemoteFailureDisplaysSanitizedServerGuidanceAsSafeText()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = ProviderCatalog(defaultProviderId: "azure"),
            ListModelsHandler = (_, _) => Task.FromException<ListModelsResult>(
                new RemoteInvocationException("**Model request failed** at [endpoint redacted].", WorkerErrorCodes.UpstreamOperationFailed, errorData: null)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await vm.PopulateModelsAsync();
        await WaitForAsync(() => vm.ShowModelProviderStatus);

        Assert.AreEqual("Model request failed at [endpoint redacted].", vm.ModelProviderStatusText);
    }

    [TestMethod]
    public async Task ChatViewModel_ModelProviderCatalogRejectsUnsafeIdentifiersAndCredentialUrls()
    {
        var bridge = new FakeWorkerBridge
        {
            ModelProvidersResult = new ListModelProvidersResult
            {
                CanChangeDefault = true,
                DefaultProviderId = "openai",
                Providers =
                [
                    new ModelProviderInfo
                    {
                        Id = "openai",
                        Name = "OpenAI",
                        BaseUrl = "https://user:secret@api.example.test/v1",
                        Type = "openai",
                    },
                    new ModelProviderInfo
                    {
                        Id = "unsafe\r\nprovider",
                        Name = "Untrusted provider",
                        BaseUrl = "https://api.example.test/v1",
                        Type = "custom",
                    },
                ],
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        await vm.PopulateModelsAsync();

        ModelProviderInfo provider = vm.ModelProviders.Single();
        Assert.AreEqual("openai", provider.Id);
        Assert.IsNull(provider.BaseUrl);
        Assert.IsFalse(vm.ModelProviders.Any(value => value.Id.Contains('\r') || value.Id.Contains('\n')));
    }

    // DispatchProxy creates a runtime-derived type from this base.
#pragma warning disable CA1852
    private class GatewayOAuthCancelRecordingProxy : System.Reflection.DispatchProxy
    {
        public FakeWorkerBridge Inner { get; set; } = null!;

        public Func<CancelGatewayOAuthRequest, CancellationToken, Task<InteractionAuthStatus>>? CancelHandler { get; set; }

        public int CancelCallCount { get; private set; }

        public CancelGatewayOAuthRequest? LastCancelRequest { get; private set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || args is null)
            {
                throw new InvalidOperationException("The worker bridge proxy received an incomplete invocation.");
            }

            if (string.Equals(targetMethod.Name, nameof(IWorkerBridge.CancelGatewayOAuthAsync), StringComparison.Ordinal))
            {
                var request = (CancelGatewayOAuthRequest)args[0]!;
                var cancellationToken = (CancellationToken)args[1]!;
                CancelCallCount++;
                LastCancelRequest = request;
                return CancelHandler?.Invoke(request, cancellationToken)
                    ?? Inner.CancelGatewayOAuthAsync(request, cancellationToken);
            }

            return targetMethod.Invoke(Inner, args);
        }
    }
#pragma warning restore CA1852

    private static ListModelProvidersResult ProviderCatalog(string defaultProviderId)
        => new()
        {
            CanChangeDefault = true,
            DefaultProviderId = defaultProviderId,
            Providers =
            [
                new ModelProviderInfo { Id = "openai", Name = "OpenAI", Type = "openai" },
                new ModelProviderInfo { Id = "azure", Name = "Azure", Type = "custom" },
            ],
        };
}
