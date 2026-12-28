using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Shell;
using VSUI = Microsoft.VisualStudio.Extensibility.UI;
using ReentrantSemaphore = Microsoft.VisualStudio.Threading.ReentrantSemaphore;

namespace Codex.VisualStudio.Extension;

[DataContract]
public sealed class ThreadTurnOptionViewModel
{
    public ThreadTurnOptionViewModel(string id, string displayLabel, string? errorText = null, string? errorReason = null)
    {
        Id = id;
        DisplayLabel = displayLabel;
        ErrorText = errorText;
        ErrorReason = errorReason;
    }

    [DataMember] public string Id { get; }
    [DataMember] public string DisplayLabel { get; }
    [DataMember] public string? ErrorText { get; }
    [DataMember] public string? ErrorReason { get; }
}

// Remote UI serializes the data context to a proxy in the VS process. Only DataMember
// properties of DataContract types reach that proxy — a class without the attributes is
// serialized as an EMPTY object and every binding to it silently fails (buttons with bound
// Content render as empty pills, bound text stays blank).
[DataContract]
public sealed partial class ChatViewModel : ObservableObject, IDisposable
{
    private const string MissingReasoningSummaryText = "No reasoning summary was saved for this item.";

    private IWorkerBridge bridge;
    private readonly Func<IWorkerBridge> bridgeFactory;
    private readonly Func<Action, Task> trackedMutationUiAsync;
    private readonly OutputChannel? outputChannel;
    private readonly SafeMarkdownService markdown;
    private readonly CancellationTokenSource lifetime = new();
    private readonly WorkspaceDirectoryResolver workspaceDirectoryResolver;
    private readonly ProjectScaffolder projectScaffolder;
    private readonly AgentsFileInitializer agentsFileInitializer;
    private readonly IFilePickerService filePickerService;
    private readonly IWorkspaceFileSearchService workspaceFileSearchService;
    private readonly IProtectedDirectoryPolicy protectedDirectoryPolicy;
    private readonly VisualStudioExtensibility? extensibility;
    private readonly Func<string, CancellationToken, Task<bool>>? deleteThreadConfirmationPrompt;
    private readonly SlashCommandCatalog slashCommandCatalog = new();
    private readonly SlashCommandParser slashCommandParser;
    private readonly SlashCommandCoordinator slashCommandCoordinator = new();
    private readonly IExtensionSettingsStore settingsStore;
    private readonly IExternalLinkOpener externalLinkOpener;
    private readonly string accountSecuritySetupAutomationName = LocalizedStrings.Get("Account.SecurityNotice.AutomationName");
    private readonly Lock accountStatusUpdateGate = new();
    private long accountStatusUpdateRevision;
    private long latestAccountStatusSnapshotRevision;
    private int catalogAccountReadPendingCount;
    private readonly TimeProvider timeProvider;
    private readonly ReentrantSemaphore usageRefreshGate = ExtensionConcurrency.CreateSemaphore();
    private readonly object usageScopeGate = new();
    private int reviewThreadStartInFlight;
    private string? usageThreadId;
    private readonly ExtensionSettings settings;
    private readonly RemoteProfilesPresentationViewModel remoteProfiles;
    // One gate for every same-instance profile/settings mutation, reconnect snapshot validation,
    // and the Worker RPC dispatch that follows (design: profile freshness).
    private readonly ReentrantSemaphore profileOperationGate = ExtensionConcurrency.CreateSemaphore();
    private readonly ConnectionHealthPresentationViewModel connectionHealth;
    private RemoteProfileViewModel? observedHealthProfile;
    private readonly Lock interactionPresentationGate = new();
    private readonly Dictionary<InteractionCardKey, InteractionCardViewModel> interactionCards = new();
    private readonly Dictionary<QuestionInteractionKey, InteractionCardViewModel> questionInteractions = new();
    private readonly HashSet<InteractionCardKey> adoptedInteractionCards = [];
    private readonly HashSet<QuestionInteractionKey> adoptedQuestionInteractions = [];
    private readonly HashSet<InteractionCardKey> resolvedInteractionTombstones = [];
    private readonly Queue<InteractionCardKey> resolvedInteractionTombstoneOrder = new();
    private const int MaxResolvedInteractionTombstones = 512;
    private long questionInteractionSequence;
    private readonly Dictionary<string, ThreadHistoryRowViewModel> threadRowsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> threadReadStateSequences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> threadReadStateRequestGenerations = new(StringComparer.Ordinal);
    // Thread id -> request token of the update that owns the thread's read-state controls. Tokens
    // are unique for the ViewModel lifetime, so a request that outlives an owner reset can never
    // release or match an update started after the reset.
    private readonly ConcurrentDictionary<string, long> threadReadStateUpdatesInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<McpInventoryScope, Task<McpServerListResult>> mcpInventoryReadsInFlight = new();
    private long lastThreadReadStateRequestToken;
    // OnUiAsync runs inline on the calling thread in the OOP host, so worker notifications and
    // response continuations can interleave. This gate makes each check-then-apply step on the
    // thread rows and read-state sequences atomic.
    private readonly Lock threadHistoryStateGate = new();
    private readonly Lock threadListRequestGate = new();
    private ThreadListRequestLease? activeThreadListRequest;
    private const string ImplementPlanRequestPrefix = "implement-plan:";
    private const int MaximumTrackedLocalTurns = 32;
    private const int MaximumCompletedLocalTurns = 256;
    private const int MaximumPendingLocalTurnStarts = 16;
    private const int MaximumPendingCompletedTurnIds = 16;
    // Earlier messages scanned for a choice prompt when the turn's last message holds none.
    private const int MaximumEarlierAgentMessages = 16;
    private const string ImplementPlanOptionId = "implement";
    internal const string ImplementPlanPrompt = "Implement the plan.";
    // The turn's agent messages in arrival order, bounded so a long turn cannot grow memory unbounded.
    private readonly BoundedOrderedMap<string, StringBuilder> agentRawText = new(MaximumEarlierAgentMessages + 1, StringComparer.Ordinal);
    private readonly Dictionary<string, StringBuilder> itemRawText = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MessageFileEnvironment> pendingMessageFileEnvironments = new(StringComparer.Ordinal);
    private readonly Queue<string> pendingMessageFileEnvironmentOrder = new();
    private bool pendingMessageFileEnvironmentOverflowed;
    private InteractionAuthStatus? interactionAuthStatus;
    private readonly object interactionAuthSnapshotGate = new();
    private long lastGatewayAuthSnapshotRevision;
    private long lastMcpAuthSnapshotRevision;
    private string? lastAgentRawKey;
    private int disposed;
    private int connecting;
    private InterruptibilityDiagnostic? lastInterruptibilityDiagnostic;
    private WorkerStatus status = new() { State = WorkerConnectionState.Disconnected, Message = "Open Codex to connect." };
    private ThreadSummary? selectedThread;
    private bool historyRowSelectionCleared;
    private long selectedModeRevision;
    private bool isRebuildingThreadRows;
    private string? providerRejectedThreadId;
    private long selectedThreadGeneration;
    private string composerText = string.Empty;
    private string? nextCursor;
    private bool initialized;
    private bool isHistoryOpen;
    private bool shouldFocusHistoryOpenButton;
    private int historyFocusGeneration;
    private bool isUsageOpen;
    private bool isConnectionTargetOpen;
    // Profile name the current or last connection attempt used; null means local stdio.
    private string? connectedProfileName;
    private string? observedStatePartitionFingerprint;
    private long observedOwnerGeneration;
    private bool usageConnectionActive;
    private long usageConnectionGeneration;
    private long usageScopeGeneration;
    private long usageFetchedGeneration = -1;
    private long rateLimitPushVersion;
    private DateTimeOffset? latestRateLimitsAt;
    private string? usageRateLimitsThreadId;
    private string? usageRateLimitsProviderId;
    private bool ideContextEnabled = true;
    private string? selectedModel;
    private string selectedReasoningEffortId = ReasoningEffortCatalog.DefaultId;
    private ApprovalModeOption? selectedApprovalMode;
    private ApprovalModeOption? pendingApprovalMode;
    private bool confirmationStartsNewThread;
    private string? workingDirectory;
    private readonly Dictionary<string, PendingReasoningOverride> pendingReasoningByThread = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> reasoningRestoreByThread = new(StringComparer.Ordinal);
    private bool unassignedPlanModeEnabled;
    private RecoveryPlanModeSnapshot? recoveryPlanMode;
    private readonly HashSet<string> planModeThreads = new(StringComparer.Ordinal);
    private string selectedServiceTierId = ServiceTierCatalog.DefaultId;
    private readonly Dictionary<string, PendingServiceTierOverride> pendingServiceTierByThread = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> serviceTierRestoreByThread = new(StringComparer.Ordinal);
    // A /model speed that is not a picker option ("default" for standard, or an off-catalog flex).
    private string? modelCommandServiceTier;
    private ListModelsResult modelCatalog = new();
    private string? modelCatalogProviderId;
    private bool hasLoadedModelCatalogForProvider;
    // The model selected from the previous owner's catalog, restored on the next catalog read.
    private string? modelBeforeOwnerChange;
    private RateLimitsResult? latestRateLimits;
    private readonly HashSet<SlashCommandId> unavailableSlashCommands = [];
    private readonly BoundedOrderedSet<LocalTurnKey> locallyStartedTurns = new(MaximumTrackedLocalTurns);
    private readonly BoundedOrderedSet<LocalTurnKey> completedLocalTurns = new(MaximumCompletedLocalTurns);
    private readonly BoundedOrderedMap<Guid, PendingLocalTurnStart> pendingLocalTurnStarts = new(MaximumPendingLocalTurnStarts);
    private int drainingSlashQueue;
    private CancellationTokenSource? fileSuggestionRefresh;
    private ListSkillsResult? skillsSnapshot;
    private DateTimeOffset skillsSnapshotExpiresAt;
    private Task? skillsLoadTask;
    private string? skillsLoadFailure;
    private bool skillsRefreshPending;
    private long minimumSkillsGeneration;
    private long skillSelectionSequence;
    private Dictionary<string, SkillInfo> skillSelections = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ChatItemViewModel> inFlightMutations = [];
    private Action<WorkerRecoveryFailureKind>? bridgeConnectionLostHandler;
    private BridgeEvents? bridgeEvents;

    // Keep the originating worker with callbacks already queued when a workspace closes.
    internal sealed class BridgeEvents(ChatViewModel owner, IWorkerBridge source)
    {
        internal ChatViewModel Owner { get; } = owner;
        internal Task StateChangedAsync(WorkerNotification<WorkerStatus> value) => Owner.OnStateChangedAsync(source, value);
        internal Task AccountChangedAsync(WorkerNotification<AccountStatus> value) => Owner.OnAccountChangedAsync(source, value);
        internal Task ConversationEventReceivedAsync(WorkerNotification<ConversationEvent> value) => Owner.ApplyConversationEventAsync(source, value);
        internal Task WorkspaceAnnouncementsChangedAsync(WorkerNotification<ManagedWorkspaceAnnouncements> value) => Owner.OnWorkspaceAnnouncementsChangedAsync(source, value);
        internal Task ThreadReadStateChangedAsync(WorkerNotification<ThreadReadStateChangedEvent> value) => Owner.OnThreadReadStateChangedAsync(source, value);
    }
    private CancellationTokenSource? recoveryCancellation;
    private bool recoveryStatusIsConnectionFailure;

    // Status callbacks are not serialized, so publishing and clearing a connection-failure banner
    // decide against the current bridge and status under one gate.
    private readonly Lock connectionFailureBannerGate = new();
    private bool historyIsStale;
    private bool isHistoryLoading;
    private bool canLoadOlderHistory;
    private string? threadTurnsCursor;
    private ThreadItemCursor? threadItemsCursor;
    private readonly HashSet<string> deletedAttachmentIds = new(StringComparer.Ordinal);
    private readonly Lock attachmentRefreshGate = new();
    private bool attachmentRefreshRunning;
    private bool attachmentRefreshRequested;
    private readonly HashSet<string> historyItemKeys = new(StringComparer.Ordinal);
    private long historyBytes;
    private int bufferedEventCount;
    private long bufferedEventBytes;
    private readonly Queue<WorkerNotification<ConversationEvent>> pendingHistoryEvents = new();
    private const int MaximumVisibleHistoryItems = 1000;
    private const int MaxAttachmentReconciliationPasses = 3;
    private const long MaximumVisibleHistoryBytes = 16 * 1024 * 1024;
    private const int MaximumBufferedHistoryEvents = 1024;
    private const long MaximumBufferedHistoryBytes = 8 * 1024 * 1024;
    private readonly ObservableCollection<ThreadAttachmentPresentationViewModel> threadAttachments = [];
    private readonly ObservableCollection<ThreadTurnOptionViewModel> threadTurns = [];
    private readonly ObservableCollection<ThreadHistoryRowViewModel> threadRows = [];
    private readonly ObservableCollection<ChatItemViewModel> transcriptItems = [];
    private readonly WindowsSandboxTranscriptHeaderPresentationViewModel transcriptHeaderPresentation;
    private readonly ChatItemViewModel transcriptSandboxHeader;

    private sealed record UnifiedSlashSuggestionSnapshot(
        List<SlashCommandSuggestionDescriptor> Suggestions,
        Dictionary<string, SkillInfo> SkillSelections);

    private readonly record struct PendingReasoningOverride(string Effort, string? RestoreEffort);

    public ChatViewModel(OutputChannel? outputChannel = null, VisualStudioExtensibility? extensibility = null)
        : this(new WorkerBridge(outputChannel), outputChannel, extensibility, autoConnect: true, bridgeFactory: () => new WorkerBridge(outputChannel))
    {
    }

    internal ChatViewModel(
        IWorkerBridge bridge,
        OutputChannel? outputChannel = null,
        VisualStudioExtensibility? extensibility = null,
        bool autoConnect = true,
        IFilePickerService? filePickerService = null,
        IWorkspaceFileSearchService? workspaceFileSearchService = null,
        IProtectedDirectoryPolicy? protectedDirectoryPolicy = null,
        IExtensionSettingsStore? settingsStore = null,
        IExternalLinkOpener? externalLinkOpener = null,
        TimeProvider? timeProvider = null,
        Func<IWorkerBridge>? bridgeFactory = null,
        Func<Action, Task>? trackedMutationUiAsync = null,
        Func<string, CancellationToken, Task<bool>>? deleteThreadConfirmationPrompt = null,
        IThreadApprovalSelectionStore? threadApprovalSelectionStore = null)
    {
        this.bridge = bridge;
        this.bridgeFactory = bridgeFactory ?? (() => new WorkerBridge(outputChannel));
        this.trackedMutationUiAsync = trackedMutationUiAsync ?? OnUiAsync;
        this.outputChannel = outputChannel;
        this.extensibility = extensibility;
        markdown = new SafeMarkdownService(CreateMarkdownAction);
        this.deleteThreadConfirmationPrompt = deleteThreadConfirmationPrompt;
        artifactFileActions = new ArtifactFileActions(extensibility);
        ConversationTextDocuments = new ConversationTextDocuments(extensibility);
        workspaceDirectoryResolver = new WorkspaceDirectoryResolver(extensibility);
        projectScaffolder = new ProjectScaffolder(extensibility);
        agentsFileInitializer = new AgentsFileInitializer(extensibility);
        this.filePickerService = filePickerService ?? new FilePickerService(extensibility);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.workspaceFileSearchService = workspaceFileSearchService
            ?? new WorkspaceFileSearchService(extensibility, this.timeProvider);
        this.protectedDirectoryPolicy = protectedDirectoryPolicy ?? new ProtectedDirectoryPolicy();
        this.settingsStore = settingsStore ?? new FileExtensionSettingsStore();
        this.threadApprovalSelectionStore = threadApprovalSelectionStore ?? new ThreadApprovalSelectionStore();
        this.externalLinkOpener = externalLinkOpener ?? new ExternalLinkOpener();
        InitializeConversationText();
        InitializeTranscriptSearch();
        InitializeThreadListScopeOptions();
        ThreadSections.Add(CreateAllSectionsOption());
        settings = this.settingsStore.Load();
        remoteProfiles = new RemoteProfilesPresentationViewModel(settings, this.settingsStore, profileOperationGate);
        connectionHealth = new ConnectionHealthPresentationViewModel(markdown);
        connectedProfileName = remoteProfiles.AppliedProfileName;
        transcriptHeaderPresentation = new WindowsSandboxTranscriptHeaderPresentationViewModel(this);
        transcriptSandboxHeader = ChatItemViewModel.CreateWindowsSandboxPanelHeader(transcriptHeaderPresentation);
        slashCommandParser = new SlashCommandParser(slashCommandCatalog);
        SubscribeBridge(bridge);
        RegisterWorkspaceAnnouncementResume();
        // The welcome/empty state and transcript projection are driven by Items; keep both in
        // sync with every mutation (Add/Clear from any call site) via a single subscription.
        transcriptItems.Add(transcriptSandboxHeader);
        Items.CollectionChanged += OnItemsCollectionChanged;
        Threads.CollectionChanged += OnThreadsCollectionChanged;
        ThreadTurns.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HistoryTurnSummaryText));
            NotifyThreadManagementCanExecuteChanged();
        };
        PendingSkills.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPendingSkill));
            RaiseCommandStates();
        };
        ConnectCommand = new AsyncCommand(ConnectAsync, () => Status.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded);
        RestartCommand = new AsyncCommand(RestartAsync, () => Status.State == WorkerConnectionState.Degraded);
        NewThreadCommand = new AsyncCommand(NewThreadAsync, () => Status.State == WorkerConnectionState.Ready);
        LoadMoreCommand = new AsyncCommand(
            LoadMoreAsync,
            () => initialized && nextCursor is not null && !IsThreadListRequestActive);
        LoadOlderHistoryCommand = new AsyncCommand(LoadOlderHistoryAsync, () => SelectedThread is not null && canLoadOlderHistory && !isHistoryLoading && !historyIsStale);
        JoinThreadCommand = new AsyncCommand(JoinSelectedThreadAsync, CanJoinSelectedThread);
        OriginNewCommand = new AsyncCommand(id => ResolveOriginConfirmationAsync(id, false),
            () => !WorkspaceChanging && Status.State == WorkerConnectionState.Ready);
        OriginJoinCommand = new AsyncCommand(id => ResolveOriginConfirmationAsync(id, true));
        OriginCancelCommand = new AsyncCommand(id => ResolveOriginConfirmationAsync(id, null));
        RefreshHistoryCommand = new AsyncCommand(RefreshSelectedHistoryAsync, () => SelectedThread is not null && historyIsStale && !isHistoryLoading && Status.State == WorkerConnectionState.Ready);
        MarkSelectedThreadReadCommand = new AsyncCommand(
            () => UpdateSelectedThreadReadStateAsync(markRead: true),
            () => CanMarkSelectedThreadRead);
        MarkSelectedThreadUnreadCommand = new AsyncCommand(
            () => UpdateSelectedThreadReadStateAsync(markRead: false),
            () => CanMarkSelectedThreadUnread);
        RefreshAttachmentsCommand = new AsyncCommand(RefreshAttachmentsAsync, () => SelectedThread is not null && Status.State == WorkerConnectionState.Ready);
        SendCommand = new AsyncCommand(SendAsync, CanSend);
        SendKeyCommand = new AsyncCommand(() => IsGoalPrimaryMode ? Task.CompletedTask : SendAsync(), () => !IsGoalPrimaryMode && CanSend());
        InterruptCommand = new AsyncCommand(InterruptAsync, CanInterruptSelectedThread);
        AccountCommand = new AsyncCommand(ExecuteAccountActionAsync, CanExecuteAccountAction);
        DismissAccountSecuritySetupCommand = new AsyncCommand(
            DismissAccountSecuritySetupAsync,
            () => Account.HasSecuritySetupNotice);
        OpenAccountSecuritySetupCommand = new AsyncCommand(
            OpenAccountSecuritySetupAsync,
            () => Account.HasSecuritySetupAction);
        InitializeWorkspaceCommands();
        ToggleHistoryCommand = new AsyncCommand(() => SetHistoryOpenAsync(!IsHistoryOpen));
        CloseHistoryCommand = new AsyncCommand(() => SetHistoryOpenAsync(false));
        ToggleUsageCommand = new AsyncCommand(ToggleUsageAsync, () => IsUsageAvailable);
        CloseUsageCommand = new AsyncCommand(() =>
        {
            IsUsageOpen = false;
            return Task.CompletedTask;
        });
        ToggleConnectionTargetCommand = new AsyncCommand(() =>
        {
            IsConnectionTargetOpen = !IsConnectionTargetOpen;
            return Task.CompletedTask;
        });
        CloseConnectionTargetCommand = new AsyncCommand(() =>
        {
            IsConnectionTargetOpen = false;
            return Task.CompletedTask;
        });
        ApplyRemoteProfileCommand = new AsyncCommand(ApplyRemoteProfileAsync, () => CanReconnectForProfile() && remoteProfiles.HasSelection);
        UseLocalAppServerCommand = new AsyncCommand(UseLocalAppServerAsync, CanReconnectForProfile);
        CheckProfileHealthCommand = new AsyncCommand(CheckProfileHealthAsync, CanCheckProfileHealth);
        ReadGatewayOAuthCommand = new AsyncCommand(ReadGatewayOAuthAsync, CanReadGatewayOAuth);
        LoginGatewayOAuthCommand = new AsyncCommand(LoginGatewayOAuthAsync, CanLoginGatewayOAuth);
        CancelGatewayOAuthCommand = new AsyncCommand(CancelGatewayOAuthAsync, CanCancelGatewayOAuth);
        OpenGatewayAuthorizationCommand = new AsyncCommand(OpenGatewayAuthorizationAsync, CanOpenGatewayAuthorization);
        InitializeModelProviderCommands();
        PendingInteractions.CollectionChanged += (_, _) => NotifyPendingInteractionProperties();
        remoteProfiles.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RemoteProfilesPresentationViewModel.SelectedProfile))
            {
                ApplyRemoteProfileCommand.RaiseCanExecuteChanged();

                // The diagnostic profile is the selection; a different selection clears it.
                connectionHealth.Clear();
                ObserveHealthProfile(remoteProfiles.SelectedProfile);
            }
        };
        remoteProfiles.SavedProfilesChanged += (_, _) =>
        {
            connectionHealth.Clear();
            CheckProfileHealthCommand.RaiseCanExecuteChanged();
        };
        ObserveHealthProfile(remoteProfiles.SelectedProfile);
        OpenUsageDashboardCommand = new AsyncCommand(() => OpenExternalLinkAsync(ExternalLinkTarget.UsageDashboard));
        OpenUsageHelpCommand = new AsyncCommand(() => OpenExternalLinkAsync(ExternalLinkTarget.UsageHelp));
        AttachCommand = new AsyncCommand(AttachAsync);
        RestoreQuarantinedDraftCommand = new AsyncCommand(RestoreQuarantinedDraftAsync, CanRestoreQuarantinedDraft);
        DiscardQuarantinedDraftCommand = new AsyncCommand(DiscardQuarantinedDraftAsync, () => QuarantinedDraft is not null);
        ConfirmApprovalModeCommand = new AsyncCommand(ConfirmApprovalModeAsync, () => HasApprovalModeConfirmation);
        CancelApprovalModeCommand = new AsyncCommand(CancelApprovalModeAsync, () => HasApprovalModeConfirmation);
        InitializePermissionRecoveryCommands();
        InitializeDailyUseCommands();
        InitializePresetCommands();
        SlashCommands.Configure(OnSlashSuggestionAcceptedAsync, ExecuteSlashSubmissionAsync, OnSlashCommandClearedAsync);
        SlashCommands.SuggestionsDismissed += DismissMcpCompletion;
        SlashCommands.PropertyChanged += OnSlashCommandsPropertyChanged;
        FileSuggestions.Configure(OnFileSuggestionAcceptedAsync);

        // Suggestion chips for the empty state. Selecting one populates the composer; the
        // user then presses Send. Keeps behavior simple and avoids needing editor context.
        Suggestions =
        [
            new SuggestionChip("Review this code for bugs and edge cases", UseSuggestionAsync),
            new SuggestionChip("Fix all errors in the active document", UseSuggestionAsync),
            new SuggestionChip("Write unit tests for this file", UseSuggestionAsync),
        ];

        Models = ["gpt-5-codex", "gpt-5"];
        selectedModel = Models[0];
        ReasoningEfforts = [];
        RefreshReasoningEfforts();
        ServiceTiers = [];
        RefreshServiceTiers();

        approvalModes = ApprovalModeCatalog.CreateBuiltIns();
        selectedApprovalMode = FindApprovalMode(ApprovalModeCatalog.CustomId);
        ApprovalModeOption? configuredApprovalMode = FindApprovalMode(settings.ApprovalModeId);
        bool isPendingPermissionProfile = settings.ApprovalModeId?.StartsWith("permission:", StringComparison.Ordinal) == true;
        if (configuredApprovalMode is null && isPendingPermissionProfile)
        {
            string rawPermissionId = settings.ApprovalModeId!["permission:".Length..];
            if (IsValidPermissionProfileId(rawPermissionId))
            {
                string safeId = markdown.ToSafeText(rawPermissionId).Trim();
                configuredApprovalMode = new ApprovalModeOption(
                    settings.ApprovalModeId,
                    $"Permission: {safeId}",
                    "Loading this Codex permission profile.",
                    null,
                    null,
                    null,
                    "Loading",
                    rawPermissionId);
                approvalModes.Add(configuredApprovalMode);
            }
            else
            {
                isPendingPermissionProfile = false;
            }
        }

        ApprovalModeOption desiredApprovalMode = configuredApprovalMode
            ?? selectedApprovalMode
            ?? throw new InvalidOperationException("The built-in Custom approval mode is missing.");
        if (configuredApprovalMode is null && !isPendingPermissionProfile)
        {
            settings.ApprovalModeId = ApprovalModeCatalog.CustomId;
            this.settingsStore.Save(settings);
        }
        if (string.Equals(desiredApprovalMode.Id, ApprovalModeCatalog.FullAccessId, StringComparison.Ordinal))
        {
            selectedApprovalMode = FindApprovalMode(ApprovalModeCatalog.CustomId);
            BeginApprovalModeConfirmation(desiredApprovalMode, startsNewThread: false);
        }
        else
        {
            selectedApprovalMode = desiredApprovalMode;
        }

        if (autoConnect)
        {
            StartWorkspaceWatch();
        }
    }

    [DataMember]
    public RemoteProfilesPresentationViewModel RemoteProfiles => remoteProfiles;

    [DataMember]
    public ConnectionHealthPresentationViewModel ConnectionHealth => connectionHealth;

    [DataMember]
    public AsyncCommand CheckProfileHealthCommand { get; }

    private bool IsRemoteTarget => Status.Target?.Kind == ConnectionTargetKind.Remote;

    // Local Restart replaces the Worker-owned process; remote Reconnect closes and reopens only
    // this window's socket and never stops the externally managed server.
    [DataMember]
    public string RestartActionText => IsRemoteTarget ? "Reconnect remote app-server" : "Restart local app-server";

    [DataMember]
    public string RestartActionHelpText => IsRemoteTarget
        ? "Closes and reopens this window's connection to the remote app-server you run. The remote server itself is not restarted."
        : "Stops and restarts the local codex app-server process that this window owns.";

    // The source list of loaded summaries. The XAML binds ThreadRows, so this collection is not
    // replicated to Remote UI.
    public ObservableCollection<ThreadSummary> Threads { get; } = new();

    [DataMember]
    public ObservableCollection<ThreadHistoryRowViewModel> ThreadRows => threadRows;

    [DataMember]
    public ThreadHistoryRowViewModel? SelectedThreadRow
    {
        get => historyRowSelectionCleared || selectedThread is null ? null : FindThreadRow(selectedThread.Id);
        set
        {
            if (value is null)
            {
                // Remote UI can write null back asynchronously after a ListBox collection rebuild,
                // after isRebuildingThreadRows has already been cleared. Preserve the selection
                // while its row is still present; Reset explicitly clears it through
                // ClearHistoryRowSelection.
                if (!isRebuildingThreadRows
                    && (selectedThread is null || FindThreadRow(selectedThread.Id) is null))
                {
                    ClearHistoryRowSelection();
                }

                return;
            }

            // A removed row can still arrive through a delayed Remote UI selection update.
            if (!ThreadRows.Contains(value) || (IsSolutionScope && !BelongsToCurrentSolution(value.Thread)))
            {
                OnPropertyChanged(nameof(SelectedThreadRow));
                return;
            }

            historyRowSelectionCleared = false;
            if (!string.Equals(selectedThread?.Id, value.Id, StringComparison.Ordinal))
            {
                SelectedThread = value.Thread;
            }
            else
            {
                if (selectedThread is not null && selectedThread.Archived != value.Thread.Archived)
                {
                    // The same conversation can be refreshed with a new archive state while it
                    // remains selected. Update only that mutable state to preserve join/transcript state.
                    selectedThread.Archived = value.Thread.Archived;
                    OnPropertyChanged(nameof(ThreadArchiveActionText));
                    RaiseCommandStates();
                }

                OnPropertyChanged(nameof(SelectedThreadRow));
            }
        }
    }

    private void ClearHistoryRowSelection()
    {
        if (historyRowSelectionCleared)
        {
            return;
        }

        historyRowSelectionCleared = true;
        OnPropertyChanged(nameof(SelectedThreadRow));
    }

    public ObservableCollection<ChatItemViewModel> Items { get; } = new();

    // Remote UI receives this presentation projection. Items remains the canonical conversation
    // and history collection; its synthetic leading row is never persisted or counted as history.
    [DataMember]
    public ObservableCollection<ChatItemViewModel> TranscriptItems => transcriptItems;

    // Every outstanding interaction remains independently actionable while the composer and
    // transcript continue to work. The XAML hosts this collection in a bounded virtualized list.
    [DataMember]
    public ObservableCollection<InteractionCardViewModel> PendingInteractions { get; } = new();

    // Compatibility projections for existing tests and extensions that inspect the first card.
    // These do not drive the UI and never serialize a queue-only state.
    [DataMember]
    public ApprovalViewModel? ActiveApproval => PendingInteractions.Select(card => card.Approval).FirstOrDefault(item => item is not null);

    [DataMember]
    public bool HasActiveApproval => ActiveApproval is not null;

    [DataMember]
    public string ApprovalQueueText => PendingInteractions.Count(card => card.Approval is not null) switch
    {
        0 => string.Empty,
        1 => "1 approval pending",
        int count => $"{count} approvals pending",
    };

    [DataMember]
    public UserInputViewModel? ActiveUserInput => PendingInteractions.Select(card => card.UserInput).FirstOrDefault(item => item is not null);

    [DataMember]
    public bool HasActiveUserInput => ActiveUserInput is not null;

    [DataMember]
    public string UserInputQueueText => PendingInteractions.Count(card => card.UserInput is not null) switch
    {
        0 => string.Empty,
        1 => "1 question pending",
        int count => $"{count} questions pending",
    };

    [DataMember]
    public InteractionAuthStatusPresentationViewModel? InteractionAuthStatus { get; private set; }

    [DataMember]
    public bool HasInteractionAuthStatus => InteractionAuthStatus is not null && !string.IsNullOrWhiteSpace(InteractionAuthStatus.StatusText);

    // Two-way bound to the MCP details toggle so the toggle and the details share one source of truth.
    [DataMember]
    public bool IsInteractionAuthStatusExpanded
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool ShowGatewayOAuthLogin => CanLoginGatewayOAuth();

    [DataMember]
    public bool ShowGatewayOAuthCancel => CanCancelGatewayOAuth();

    [DataMember]
    public AsyncCommand ReadGatewayOAuthCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand LoginGatewayOAuthCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand CancelGatewayOAuthCommand { get; private set; } = null!;

    [DataMember]
    public AsyncCommand OpenGatewayAuthorizationCommand { get; private set; } = null!;

    // Opt-in structured API support. Natural-language confirmation/choice prompts are detected
    // locally regardless of this flag; this setting only asks codex to expose experimental
    // request_user_input APIs on the next connect.
    [DataMember]
    public bool ExperimentalApiEnabled
    {
        get => settings.ExperimentalApiEnabled;
        set
        {
            if (settings.ExperimentalApiEnabled == value)
            {
                return;
            }

            settings.ExperimentalApiEnabled = value;
            settingsStore.Save(settings);
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlanModeHelpText));
            OnPropertyChanged(nameof(SelectedThreadReadStateText));
            OnPropertyChanged(nameof(ShowSelectedThreadReadState));
        }
    }

    // Intentionally NOT a DataMember: the XAML binds the flattened Account* properties below.
    public AccountPanelViewModel Account { get; } = new();

    // Shown beneath the connection status. The account is never checked without a connected
    // Worker, so before the first connection or after a failed one "Checking account..." would
    // look like a stuck loading state; show the connection status's own message instead.
    [DataMember]
    public string StatusDetailText => Status.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded
        && Account.State == AccountState.Checking
        && !string.IsNullOrEmpty(Status.Message)
        ? Status.Message
        : Account.DisplayText;

    [DataMember]
    public string StatusStateText => Status.State.ToString();

    [DataMember]
    public bool IsRecovering
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasRecoveryStatus));
                NotifyInterruptibilityChanged();
                RaiseCommandStates();
            }
        }
    }

    [DataMember]
    public string RecoveryStatusText
    {
        get => field;
        private set
        {
            // Any other notice replaces the connection-failure banner and owns the text from now on.
            recoveryStatusIsConnectionFailure = false;
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasRecoveryStatus));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool HasRecoveryStatus => IsRecovering || !string.IsNullOrWhiteSpace(RecoveryStatusText);

    [DataMember]
    public RecoveryDraftViewModel? QuarantinedDraft
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasQuarantinedDraft));
                RestoreQuarantinedDraftCommand?.RaiseCanExecuteChanged();
                DiscardQuarantinedDraftCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public bool HasQuarantinedDraft => QuarantinedDraft is not null;

    [DataMember]
    public AsyncCommand RestoreQuarantinedDraftCommand { get; }

    [DataMember]
    public AsyncCommand DiscardQuarantinedDraftCommand { get; }

    [DataMember]
    public string StatusVersionText
    {
        get
        {
            string version = GetVisibleCodexVersion();
            return version.Length == 0 ? string.Empty : $"\u00b7 Codex {version}";
        }
    }

    [DataMember]
    public string StatusAutomationName
    {
        get
        {
            string version = GetVisibleCodexVersion();
            return version.Length == 0
                ? StatusStateText
                : $"{StatusStateText}, Codex version {version}";
        }
    }

    [DataMember]
    public string StatusAutomationHelpText
    {
        get
        {
            string message = ToSafeHeaderText(Status.Message);
            return message.Length == 0 ? "Codex connection status." : message;
        }
    }

    [DataMember]
    public bool ShowAccountAction => Account.ShowAction;

    [DataMember]
    public bool ShowWorkspaceSwitcherButton => ShowWorkspaceSwitcher;

    [DataMember]
    public string AccountActionText => Account.ActionText;

    [DataMember]
    public bool HasAccountSecuritySetupNotice => Account.HasSecuritySetupNotice;

    [DataMember]
    public bool HasAccountSecuritySetupAction => Account.HasSecuritySetupAction;

    [DataMember]
    public string AccountSecuritySetupAutomationName => accountSecuritySetupAutomationName;

    [DataMember]
    public string AccountSecuritySetupTitle => Account.SecuritySetupTitle;

    [DataMember]
    public string AccountSecuritySetupDescription => Account.SecuritySetupDescription;

    [DataMember]
    public string AccountSecuritySetupActionLabel => Account.SecuritySetupActionLabel;

    [DataMember]
    public string DismissAccountSecuritySetupText => Account.SecuritySetupDismissText;

    [DataMember]
    public WorkerStatus Status
    {
        get => status;
        private set
        {
            if (!string.Equals(status.TurnId, value.TurnId, StringComparison.Ordinal)
                || status.State != value.State
                || status.Target?.Generation != value.Target?.Generation
                || status.Target?.OwnerGeneration != value.Target?.OwnerGeneration
                || !string.Equals(status.Target?.StatePartitionFingerprint, value.Target?.StatePartitionFingerprint, StringComparison.Ordinal))
            {
                InvalidateMcpCompletion();
                CloseMcpLoginSuggestions();
            }

            if (value.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded
                && status.State is not (WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded))
            {
                CapturePermissionRecoveryOnDisconnect();
            }

            WorkerConnectionState previousState = status.State;
            long? previousGeneration = status.Target?.Generation;
            string? previousPartition = observedStatePartitionFingerprint;
            long previousOwnerGeneration = observedOwnerGeneration;
            if (SetProperty(ref status, value))
            {
                InteractionAuthStatus?.NotifyMcpThreadChanged();
                NotifyModelProviderPresentationChanged();
                OnPropertyChanged(nameof(ShowWorkspaceSwitcherButton));
                OpenWorkspacePickerCommand?.RaiseCanExecuteChanged();
                RefreshWorkspacesCommand?.RaiseCanExecuteChanged();
                SwitchWorkspaceCommand?.RaiseCanExecuteChanged();
                string? currentPartition = value.Target?.StatePartitionFingerprint;
                long currentOwnerGeneration = value.Target?.OwnerGeneration ?? 0;
                long currentGeneration = value.Target?.Generation ?? 0;
                observedStatePartitionFingerprint = currentPartition;
                observedOwnerGeneration = currentOwnerGeneration;
                bool announcementBoundaryChanged = previousGeneration != value.Target?.Generation
                    || previousOwnerGeneration != currentOwnerGeneration
                    || !string.Equals(previousPartition, currentPartition, StringComparison.Ordinal);
                if (announcementBoundaryChanged)
                {
                    lock (announcementStateGate)
                    {
                        announcementsSuspended = true;
                        announcementAccountRefreshRequired = true;
                        ResetWorkspaceAnnouncementOwner();
                    }
                }
                else if (value.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded or WorkerConnectionState.Connecting)
                {
                    ClearWorkspaceAnnouncements();
                }

                if (value.State == WorkerConnectionState.Ready && (announcementBoundaryChanged || previousState != WorkerConnectionState.Ready))
                {
                    _ = RefreshWorkspaceAnnouncementsAsync();
                }

                bool accountRevisionBoundaryChanged = (previousGeneration ?? 0) != currentGeneration
                    || !string.Equals(previousPartition, currentPartition, StringComparison.Ordinal)
                    || previousOwnerGeneration != currentOwnerGeneration;
                if (accountRevisionBoundaryChanged)
                {
                    lock (accountStatusUpdateGate)
                    {
                        latestAccountStatusSnapshotRevision = 0;
                        accountStatusUpdateRevision++;
                    }
                }

                if (!string.Equals(previousPartition, currentPartition, StringComparison.Ordinal)
                    || previousOwnerGeneration != currentOwnerGeneration)
                {
                    if (HasPendingPermissionRecoveryChanges || pendingApprovalMode is not null)
                    {
                        CapturePermissionRecoveryOnDisconnect();
                    }

                    IsWorkspacePickerOpen = false;
                    workspaces.Clear();
                    SelectedWorkspace = null;
                    workspaceSessionId = null;
                    pendingWorkspaceLoginId = null;
                    OnPropertyChanged(nameof(IsWorkspaceLoginPending));
                    if (QuarantinedDraft is null && HasDraftContent())
                    {
                        QuarantinedDraft = CaptureRecoveryDraft();
                    }

                    ClearOwnerScopedState();
                }
                else if ((previousGeneration ?? 0) != currentGeneration
                    || value.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded)
                {
                    if ((previousGeneration ?? 0) != currentGeneration
                        || (value.State == WorkerConnectionState.Disconnected && previousState != WorkerConnectionState.Disconnected))
                    {
                        ResetThreadApprovalSession();
                        RefreshThreadApprovalSelection();
                    }
                    ClearLocalTurnTracking();
                    ClearInteractionAuthConnectionState();
                }

                RefreshInteractionProjection();

                if (IsConnectedState(value.State) && !IsConnectedState(previousState))
                {
                    OnThreadApprovalConnectionReady();
                }

                // Goal presentation changes notify interruptibility, so a reset already re-evaluated it.
                bool goalProjectionReset = false;
                if (previousGeneration != value.Target?.Generation
                    || previousOwnerGeneration != currentOwnerGeneration
                    || !string.Equals(previousPartition, currentPartition, StringComparison.Ordinal))
                {
                    ResetGoalProjection();
                    goalProjectionReset = true;
                }

                UpdateUsageConnectionLifecycle(value.State);
                OnGoalStatusChanged(value);
                if (!goalProjectionReset)
                {
                    NotifyInterruptibilityChanged();
                }

                // Callers apply only current-owner status, so Ready resolves a connection-failure banner.
                if (value.State == WorkerConnectionState.Ready)
                {
                    ClearConnectionFailureStatus();
                    if (value.TurnId is null && IsMcpArgumentDraft(ComposerText) && !SlashCommands.IsSuggestionOpen)
                    {
                        UpdateComposerSuggestions(ComposerText);
                    }
                }

                // A new connection generation makes any outstanding health result stale.
                if (previousGeneration != value.Target?.Generation)
                {
                    connectionHealth.Clear();
                }
                else
                {
                    connectionHealth.UpdateRpc(value, StatusStateText);
                }

                OnPropertyChanged(nameof(RestartActionText));
                OnPropertyChanged(nameof(RestartActionHelpText));
                RaiseCommandStates();
                OnPropertyChanged(nameof(IsDegraded));
                OnPropertyChanged(nameof(IsTurnActive));
                OnPropertyChanged(nameof(SendButtonText));
                OnPropertyChanged(nameof(SendButtonGlyph));
                OnPropertyChanged(nameof(PrimaryActionHelpText));
                OnPropertyChanged(nameof(StatusDetailText));
                OnPropertyChanged(nameof(ConnectionTargetLabel));
                OnPropertyChanged(nameof(StatusStateText));
                OnPropertyChanged(nameof(StatusVersionText));
                OnPropertyChanged(nameof(StatusAutomationName));
                OnPropertyChanged(nameof(StatusAutomationHelpText));
                OnModelProviderStatusChanged();
                OnUsageProviderStatusChanged(value);
                OnReasoningSummaryStatusChanged(value);
                OnPropertyChanged(nameof(EffectiveApprovalModeText));
                OnPropertyChanged(nameof(IsUsageAvailable));
                OnPropertyChanged(nameof(IsPlanModeAvailable));
                OnPropertyChanged(nameof(IsThreadReadStateAvailable));
                OnPropertyChanged(nameof(ShowReadStateExperimentalNotice));
                OnPropertyChanged(nameof(SelectedThreadReadStateText));
                OnPropertyChanged(nameof(CanUpdateSelectedThreadReadState));
                OnPropertyChanged(nameof(CanMarkSelectedThreadRead));
                OnPropertyChanged(nameof(CanMarkSelectedThreadUnread));
                OnPropertyChanged(nameof(ShowSelectedThreadReadState));
                OnPropertyChanged(nameof(PlanModeHelpText));
                OnPropertyChanged(nameof(PlanModeEnabled));
                RaiseThreadReadStateCommandStates();
                OnDailyUseStatusChanged(previousGeneration, value);
                OnPresetsStatusChanged(previousGeneration, value);
                RestorePermissionRecoveryForReadyConnection();
                bool refreshAnnouncementAccount;
                lock (announcementStateGate)
                {
                    refreshAnnouncementAccount = announcementAccountRefreshRequired
                        && value.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;
                    if (refreshAnnouncementAccount)
                    {
                        announcementAccountRefreshRequired = false;
                    }
                }

                if (refreshAnnouncementAccount)
                {
                    _ = RefreshThreadApprovalAfterAnnouncementAsync();
                }
            }
        }
    }

    private string ToSafeHeaderText(string? value)
        => HeaderWhitespace().Replace(markdown.ToSafeText(value ?? string.Empty), " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderWhitespace();

    internal OwnerSnapshot CaptureOwnerSnapshot()
    {
        ConnectionTargetSnapshot? target = Status.Target;
        return new OwnerSnapshot(
            target?.StatePartitionFingerprint,
            target?.OwnerGeneration ?? 0,
            target?.Generation ?? 0);
    }

    private bool IsCurrentOwner(OwnerSnapshot snapshot)
    {
        ConnectionTargetSnapshot? target = Status.Target;
        return snapshot.OwnerGeneration == (target?.OwnerGeneration ?? 0)
            && snapshot.ConnectionGeneration == (target?.Generation ?? 0)
            && string.Equals(
                snapshot.StatePartitionFingerprint,
                target?.StatePartitionFingerprint,
                StringComparison.Ordinal);
    }

    private bool IsNotificationCurrent<T>(WorkerNotification<T> notification)
        => IsCurrentOwner(new OwnerSnapshot(
            notification.StatePartitionFingerprint,
            notification.OwnerGeneration,
            notification.ConnectionGeneration));

    private static OwnerSnapshot NotificationOwner<T>(WorkerNotification<T> notification)
        => new(
            notification.StatePartitionFingerprint,
            notification.OwnerGeneration,
            notification.ConnectionGeneration);

    private void SubscribeBridge(IWorkerBridge source)
    {
        bridgeConnectionLostHandler = failureKind =>
        {
            if (ReferenceEquals(source, bridge))
            {
                _ = HandleConnectionLostAsync(source, failureKind);
            }
        };
        source.ConnectionLost += bridgeConnectionLostHandler;
        bridgeEvents = new BridgeEvents(this, source);
        source.StateChanged += bridgeEvents.StateChangedAsync;
        source.AccountChanged += bridgeEvents.AccountChangedAsync;
        source.ConversationEventReceived += bridgeEvents.ConversationEventReceivedAsync;
        source.WorkspaceAnnouncementsChanged += bridgeEvents.WorkspaceAnnouncementsChangedAsync;
        source.ThreadReadStateChanged += bridgeEvents.ThreadReadStateChangedAsync;
        source.ThreadSearchPartial += OnThreadSearchPartialAsync;
        source.ThreadHistoryChanged += OnThreadHistoryChangedAsync;
        source.ThreadAttachmentUpdated += OnThreadAttachmentUpdatedAsync;
        source.WindowsSandboxSetupChanged += OnWindowsSandboxSetupChangedAsync;
        source.ApprovalRequested += OnApprovalRequestedAsync;
        source.ApprovalResolved += OnApprovalResolvedAsync;
        source.UserInputRequested += OnUserInputRequestedAsync;
        source.UserInputResolved += OnUserInputResolvedAsync;
        source.PermissionRequested += OnPermissionRequestedAsync;
        source.PermissionResolved += OnPermissionResolvedAsync;
        source.McpElicitationRequested += OnMcpElicitationRequestedAsync;
        source.McpElicitationResolved += OnMcpElicitationResolvedAsync;
        source.UnsupportedInteractionReceived += OnUnsupportedInteractionReceivedAsync;
        source.InteractionAuthStatusChanged += OnInteractionAuthStatusChangedAsync;
        source.ContextCompacted += OnContextCompactedAsync;
        source.ReviewModeChanged += OnReviewModeChangedAsync;
        source.ThreadGoalChanged += OnThreadGoalChangedAsync;
        source.RateLimitsChanged += OnRateLimitsChangedAsync;
        source.SkillsChanged += OnSkillsChangedAsync;
        source.ApprovalAuditReceived += OnApprovalAuditReceivedAsync;
    }

    private void UnsubscribeBridge(IWorkerBridge source)
    {
        if (bridgeConnectionLostHandler is not null)
        {
            source.ConnectionLost -= bridgeConnectionLostHandler;
            bridgeConnectionLostHandler = null;
        }
        if (bridgeEvents is not null)
        {
            source.StateChanged -= bridgeEvents.StateChangedAsync;
            source.AccountChanged -= bridgeEvents.AccountChangedAsync;
            source.ConversationEventReceived -= bridgeEvents.ConversationEventReceivedAsync;
            source.WorkspaceAnnouncementsChanged -= bridgeEvents.WorkspaceAnnouncementsChangedAsync;
            source.ThreadReadStateChanged -= bridgeEvents.ThreadReadStateChangedAsync;
            bridgeEvents = null;
        }
        source.ThreadSearchPartial -= OnThreadSearchPartialAsync;
        source.ThreadHistoryChanged -= OnThreadHistoryChangedAsync;
        source.ThreadAttachmentUpdated -= OnThreadAttachmentUpdatedAsync;
        source.ApprovalRequested -= OnApprovalRequestedAsync;
        source.ApprovalResolved -= OnApprovalResolvedAsync;
        source.UserInputRequested -= OnUserInputRequestedAsync;
        source.UserInputResolved -= OnUserInputResolvedAsync;
        source.PermissionRequested -= OnPermissionRequestedAsync;
        source.PermissionResolved -= OnPermissionResolvedAsync;
        source.McpElicitationRequested -= OnMcpElicitationRequestedAsync;
        source.McpElicitationResolved -= OnMcpElicitationResolvedAsync;
        source.UnsupportedInteractionReceived -= OnUnsupportedInteractionReceivedAsync;
        source.InteractionAuthStatusChanged -= OnInteractionAuthStatusChangedAsync;
        source.ContextCompacted -= OnContextCompactedAsync;
        source.ReviewModeChanged -= OnReviewModeChangedAsync;
        source.ThreadGoalChanged -= OnThreadGoalChangedAsync;
        source.RateLimitsChanged -= OnRateLimitsChangedAsync;
        source.SkillsChanged -= OnSkillsChangedAsync;
        source.ApprovalAuditReceived -= OnApprovalAuditReceivedAsync;
    }

    private Task HandleConnectionLostAsync(IWorkerBridge source, WorkerRecoveryFailureKind failureKind)
        => RecoverConnectionAsync(source, failureKind, firstConnectionRoot: null);

    // A non-null firstConnectionRoot marks a failed first Worker start: no owner existed yet, so
    // there is no draft to isolate, no operation to mark uncertain, and no owner state to clear.
    private async Task RecoverConnectionAsync(
        IWorkerBridge source,
        WorkerRecoveryFailureKind failureKind,
        string? firstConnectionRoot)
    {
        if (!ConnectionRecoveryCoordinator.IsTransient(failureKind) || lifetime.IsCancellationRequested)
        {
            // A replacement bridge may already be connected when this loss is reported.
            await OnUiAsync(() =>
            {
                if (!lifetime.IsCancellationRequested && ReferenceEquals(source, bridge))
                {
                    TryDiscardPendingAgentRawTextAfterConnectionLoss();
                }

                TryShowConnectionFailureStatus(failureKind, () => ReferenceEquals(source, bridge));
            }).ConfigureAwait(false);
            return;
        }

        bool firstConnection = firstConnectionRoot is not null;
        string? root = firstConnectionRoot ?? workingDirectory;
        string? profileName = connectedProfileName;
        string? fingerprint = profileName is null
            ? null
            : settings.RemoteProfiles.FirstOrDefault(profile => string.Equals(profile.Name, profileName, StringComparison.Ordinal))?.ComputeFingerprint();
        bool experimentalApi = settings.ExperimentalApiEnabled;
        bool started = false;
        await OnUiAsync(() =>
        {
            if (!ReferenceEquals(source, bridge))
            {
                return;
            }

            if (!lifetime.IsCancellationRequested)
            {
                TryDiscardPendingAgentRawTextAfterConnectionLoss();
            }

            if (IsRecovering)
            {
                return;
            }

            if (firstConnection)
            {
                IsRecovering = true;
                RecoveryStatusText = "The Codex Worker did not start in time. Retrying…";
                recoveryCancellation?.Cancel();
                recoveryCancellation?.Dispose();
                recoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                started = true;
                return;
            }

            if (QuarantinedDraft is null && HasDraftContent())
            {
                QuarantinedDraft = CaptureRecoveryDraft();
            }

            ChatItemViewModel[] uncertainOperations = inFlightMutations.Values
                .Concat(Items.Where(static item => item.IsDeliveryUnknown))
                .Distinct()
                .ToArray();
            foreach (ChatItemViewModel item in uncertainOperations)
            {
                item.MarkDeliveryUnknown();
            }
            inFlightMutations.Clear();

            CapturePermissionRecoveryOnDisconnect();

            // Every reconnect attempt gets a new owner partition, so the recovered status clears
            // owner-scoped state again. Keep the Plan selections aside and restore them only if
            // this recovery reconnects to the validated same target.
            CapturePlanModeForRecovery();
            ClearOwnerScopedState(preserveAgentDisplayDecisions: true);
            if (uncertainOperations.Length > 0)
            {
                Items.Add(new ChatItemViewModel(
                    "Status",
                    $"{uncertainOperations.Length} unresolved operation(s) have an unknown delivery outcome. They were not retried.",
                    ConversationEventKind.Error));
            }
            IsRecovering = true;
            RecoveryStatusText = "Connection lost. Reconnecting and verifying the active target…";
            recoveryCancellation?.Cancel();
            recoveryCancellation?.Dispose();
            recoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            started = true;
        }).ConfigureAwait(false);

        if (!started)
        {
            return;
        }

        CancellationTokenSource? cancellation = recoveryCancellation;
        if (cancellation is null || cancellation.IsCancellationRequested || root is null)
        {
            await FinishRecoveryAsync(new ConnectionRecoveryResult(ConnectionRecoveryOutcome.Stopped, 0, WorkerRecoveryFailureKind.RootChanged)).ConfigureAwait(false);
            return;
        }

        ConnectionRecoveryResult result = await ConnectionRecoveryCoordinator.RunAsync(
            async (_, token) => await RecoverAttemptAsync(root, profileName, fingerprint, experimentalApi, token).ConfigureAwait(false),
            token => IsRecoveryTargetValidAsync(root, profileName, fingerprint, experimentalApi, token),
            cancellation.Token,
            timeProvider: timeProvider).ConfigureAwait(false);
        await FinishRecoveryCoreAsync(result, firstConnection).ConfigureAwait(false);
    }

    private bool HasDraftContent()
        => ComposerText.Length > 0 || HasPendingAttachments || HasPendingSkill
            || inFlightMutations.Count > 0
            || Items.Any(static item => item.IsDeliveryUnknown);

    private RecoveryDraftViewModel CaptureRecoveryDraft()
    {
        string[] attachmentPaths = PendingAttachments.Select(static attachment => attachment.FullPath).ToArray();
        SkillInvocationInfo? skill = PendingSkills.FirstOrDefault()?.Invocation;
        SkillInvocationInfo? skillCopy = skill is null ? null : new SkillInvocationInfo { Name = skill.Name, Scope = skill.Scope, Path = skill.Path };
        bool uncertain = inFlightMutations.Count > 0 || Items.Any(static item => item.IsDeliveryUnknown);
        return new RecoveryDraftViewModel(
            ComposerText,
            attachmentPaths.Select(static path => Path.GetFileName(path) ?? "Attachment").ToArray(),
            attachmentPaths,
            selectedModel,
            selectedReasoningEffortId,
            selectedServiceTierId,
            PlanModeEnabled,
            skillCopy,
            uncertain,
            RestoreQuarantinedDraftCommand,
            DiscardQuarantinedDraftCommand,
            markdown);
    }

    private async Task<WorkerStatus> RecoverAttemptAsync(
        string root,
        string? profileName,
        string? fingerprint,
        bool experimentalApi,
        CancellationToken cancellationToken)
    {
        return await profileOperationGate.ExecuteAsync(async () =>
        {
            if (!IsRecoveryTargetValid(root, profileName, fingerprint, experimentalApi))
            {
                return new WorkerStatus { State = WorkerConnectionState.Degraded, RecoveryFailureKind = WorkerRecoveryFailureKind.ProfileChanged };
            }

            IWorkerBridge previous = bridge;
            UnsubscribeBridge(previous);
            bridge = bridgeFactory();
            SubscribeBridge(bridge);
            await previous.DisposeAsync().ConfigureAwait(false);
            await OnUiAsync(RetireReplacedWorkerOwner).ConfigureAwait(false);

            WorkerStatus result;
            try
            {
                result = await bridge.ConnectAsync(root, experimentalApi, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ExtensionDiagnostics.Write("Transient Worker recovery attempt failed", ex);
                return new WorkerStatus { State = WorkerConnectionState.Degraded, RecoveryFailureKind = WorkerRecoveryFailureKind.PeerUnresponsive };
            }

            await OnUiAsync(() =>
            {
                if (CanApplyStatusSnapshot(result))
                {
                    Status = result;
                }
            }).ConfigureAwait(false);
            if (result.State != WorkerConnectionState.Ready)
            {
                return result;
            }

            workingDirectory = root;
            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    // A replacement Worker numbers owner and connection generations from zero and salts its state
    // partition with a new instance ID, so the retired Worker's owner must not stay the baseline that
    // the replacement's status snapshots and notifications are compared with. The target kind and
    // display identity stay, so a failed attempt still offers the matching Restart or Reconnect.
    private void RetireReplacedWorkerOwner()
    {
        ConnectionTargetSnapshot? target = Status.Target;
        if (target is null)
        {
            return;
        }

        ConnectionTargetSnapshot retired = target.Clone();
        retired.Generation = 0;
        retired.OwnerGeneration = 0;
        retired.StatePartitionFingerprint = null;
        Status = new WorkerStatus
        {
            State = Status.State,
            Message = Status.Message,
            CodexVersion = Status.CodexVersion,
            RecoveryFailureKind = Status.RecoveryFailureKind,
            Target = retired,
        };
    }

    private async Task<bool> IsRecoveryTargetValidAsync(
        string root,
        string? profileName,
        string? fingerprint,
        bool experimentalApi,
        CancellationToken cancellationToken)
    {
        return await profileOperationGate.ExecuteAsync(
            () => ValueTask.FromResult(IsRecoveryTargetValid(root, profileName, fingerprint, experimentalApi)),
            cancellationToken).ConfigureAwait(false);
    }

    private bool IsRecoveryTargetValid(string root, string? profileName, string? fingerprint, bool experimentalApi)
    {
        if (!string.Equals(workingDirectory, root, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(remoteProfiles.AppliedProfileName, profileName, StringComparison.Ordinal)
            || settings.ExperimentalApiEnabled != experimentalApi)
        {
            return false;
        }

        if (profileName is null)
        {
            return fingerprint is null;
        }

        RemoteConnectionProfile? applied = settings.RemoteProfiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, profileName, StringComparison.Ordinal));
        return applied is not null
            && string.Equals(applied.ComputeFingerprint(), fingerprint, StringComparison.Ordinal);
    }

    private Task FinishRecoveryAsync(ConnectionRecoveryResult result)
        => FinishRecoveryCoreAsync(result, firstConnection: false);

    private async Task FinishRecoveryCoreAsync(ConnectionRecoveryResult result, bool firstConnection)
    {
        bool readyStateSynchronized = false;
        if (result.Outcome == ConnectionRecoveryOutcome.Reconnected)
        {
            using var synchronizationDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            synchronizationDeadline.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                if (!await RefreshReadyCatalogsAsync().WaitAsync(synchronizationDeadline.Token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The connection owner changed during recovered initialization.");
                }

                await SynchronizeRecoveredThreadListAsync(synchronizationDeadline.Token).ConfigureAwait(false);
                readyStateSynchronized = true;
            }
            catch (OperationCanceledException) when (synchronizationDeadline.IsCancellationRequested)
            {
                await OnUiAsync(() => MarkThreadListStale("Connection restored, but initialization timed out. Reconnect to refresh models and history.")).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ExtensionDiagnostics.Write("Recovered connection state synchronization failed", ex);
                await OnUiAsync(() => MarkThreadListStale("Connection restored, but initialization did not complete. Reconnect to refresh models and history.")).ConfigureAwait(false);
            }
        }

        await OnUiAsync(() =>
        {
            IsRecovering = false;
            RecoveryPlanModeSnapshot? preservedPlanMode = recoveryPlanMode;
            recoveryPlanMode = null;
            switch (result.Outcome)
            {
                case ConnectionRecoveryOutcome.Reconnected:
                    RestoreRecoveredPlanMode(preservedPlanMode);
                    if (readyStateSynchronized)
                    {
                        // A first connection had no previous conversation to choose again.
                        RecoveryStatusText = firstConnection
                            ? string.Empty
                            : "Connection restored. Choose a conversation to inspect its history, then Join explicitly before sending.";
                    }
                    break;
                case ConnectionRecoveryOutcome.Cancelled:
                    RecoveryStatusText = string.Empty;
                    break;
                default:
                    // An explicit connection may have succeeded while the episode was ending.
                    TryShowConnectionFailureStatus(result.LastFailureKind, () => !IsLiveConnectionState(Status.State));
                    break;
            }

            RaiseCommandStates();
        }).ConfigureAwait(false);
    }

    private void CapturePlanModeForRecovery()
        => recoveryPlanMode = new RecoveryPlanModeSnapshot(planModeThreads.ToArray(), unassignedPlanModeEnabled);

    private void RestoreRecoveredPlanMode(RecoveryPlanModeSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        planModeThreads.UnionWith(snapshot.ThreadIds);
        unassignedPlanModeEnabled |= snapshot.UnassignedEnabled;
        OnPropertyChanged(nameof(PlanModeEnabled));
    }

    private sealed record RecoveryPlanModeSnapshot(string[] ThreadIds, bool UnassignedEnabled);

    private async Task SynchronizeRecoveredThreadListAsync(CancellationToken cancellationToken)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ThreadListRefreshOutcome outcome = await RefreshCompleteThreadListAsync(
            owner,
            "Conversation list synchronized. Select one to inspect read-only history.",
            cancellationToken).ConfigureAwait(false);

        // Only a failed request for the still-current owner makes this owner's list stale. A
        // superseded owner or a concurrent request for the same owner leaves the list untouched.
        if (outcome == ThreadListRefreshOutcome.Failed && !cancellationToken.IsCancellationRequested)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    MarkThreadListStale("Connection restored, but thread history could not be synchronized. Refresh manually.");
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task<ThreadListRefreshOutcome> RefreshCompleteThreadListAsync(
        OwnerSnapshot owner,
        string successMessage,
        CancellationToken cancellationToken)
    {
        ThreadListRequestLease? lease = TryBeginThreadListRequest(owner);
        if (lease is null)
        {
            return ThreadListRefreshOutcome.Busy;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        HistoryListMetrics? metrics = null;
        try
        {
            long historyGeneration = Interlocked.Read(ref historyManagementGeneration);
            await OnUiAsync(RaiseCommandStates).ConfigureAwait(false);
            Dictionary<string, long> readStateWatermark = CaptureThreadReadStateSequences();
            long scopeGeneration = Interlocked.Read(ref threadListScopeGeneration);
            IReadOnlyList<string>? workingDirectories = threadListWorkingDirectories;
            var read = new HistoryRead(lease, scopeGeneration, historyGeneration, CurrentHistoryKey(), readStateWatermark);
            (ThreadPage page, int fetched, bool isFirstPage) = await ReadHistoryPageAsync(
                read, workingDirectories, null, cancellationToken).ConfigureAwait(false);
            bool applied = false;
            IReadOnlyList<SlashCommandInvocation> canceled = Array.Empty<SlashCommandInvocation>();
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (!IsCurrentHistoryRead(read, page))
                    {
                        return;
                    }

                    int filtered = ReconcileHistoryRows(page.Threads);
                    metrics = new HistoryListMetrics(selectedThreadListScopeId, fetched, filtered, ThreadRows.Count);
                    CacheHistoryPage(read, page, isFirstPage, displayed: true);
                    historyHasAdditionalPages = false;
                    ApplyThreadReadStates(page, readStateWatermark);
                    nextCursor = page.NextCursor;
                    initialized = true;
                    HistoryStatusText = successMessage;

                    // A filtered list says nothing about conversations outside it.
                    if (!IsSolutionScope && page.NextCursor is null && workingDirectories is null
                        && !showArchivedThreads
                        && string.IsNullOrWhiteSpace(historySearchText)
                        && string.IsNullOrWhiteSpace(selectedThreadSectionId))
                    {
                        canceled = CancelMissingThreads(owner);
                    }

                    applied = true;
                    RaiseCommandStates();
                }
            }).ConfigureAwait(false);

            if (applied && canceled.Count > 0)
            {
                await ShowSlashStatusAsync(
                    $"Canceled {canceled.Count} queued slash commands because their threads no longer exist.").ConfigureAwait(false);
            }

            return applied ? ThreadListRefreshOutcome.Applied : ThreadListRefreshOutcome.Superseded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Conversation list refresh failed; keeping existing rows", ex);
            await SetThreadListFailureStatusAsync(
                owner,
                "Conversation list could not be refreshed. Existing conversations were kept; try again.").ConfigureAwait(false);
            return ThreadListRefreshOutcome.Failed;
        }
        finally
        {
            bool reload = EndThreadListRequest(lease);
            LogHistoryTiming("history_refresh_completed", start, metrics);
            await OnUiAsync(RaiseCommandStates).ConfigureAwait(false);
            if (reload)
            {
                await ReloadThreadsAsync().ConfigureAwait(false);
            }
        }
    }

    // A thread-list request blocks another request only while its owner is still current, so a
    // slow request from a retired connection never suppresses the new owner's first page.
    private ThreadListRequestLease? TryBeginThreadListRequest(OwnerSnapshot owner)
    {
        lock (threadListRequestGate)
        {
            if (activeThreadListRequest is { } active && IsCurrentOwner(active.Owner))
            {
                return null;
            }

            var lease = new ThreadListRequestLease(owner);
            activeThreadListRequest = lease;
            return lease;
        }
    }

    // An account or workspace change can retain the same worker owner. A request
    // for the old origin must not block the new one or drain its queued refresh.
    private void RetireHistoryRequests()
    {
        lock (threadListRequestGate)
        {
            activeThreadListRequest = null;
            threadListReloadPending = 0;
        }
    }

    private bool EndThreadListRequest(ThreadListRequestLease lease)
    {
        lock (threadListRequestGate)
        {
            if (!ReferenceEquals(activeThreadListRequest, lease))
            {
                return false;
            }

            activeThreadListRequest = null;
            return Interlocked.Exchange(ref threadListReloadPending, 0) != 0;
        }
    }

    private bool QueueThreadListRefreshIfBusy(OwnerSnapshot requestedOwner)
    {
        _ = requestedOwner; // A stale caller can still queue a refresh for the current owner.
        lock (threadListRequestGate)
        {
            if (activeThreadListRequest is not { } active
                || !IsCurrentOwner(active.Owner))
            {
                return false;
            }

            // requestedOwner can become stale between observing Busy and acquiring this gate.
            // The pending refresh is drained through ReloadThreadsAsync, which captures the current
            // owner, so keep it when any live owner's request can drain it.
            Volatile.Write(ref threadListReloadPending, 1);
            return true;
        }
    }

    private bool IsThreadListRequestActive
    {
        get
        {
            lock (threadListRequestGate)
            {
                return activeThreadListRequest is { } active && IsCurrentOwner(active.Owner);
            }
        }
    }

    private sealed class ThreadListRequestLease
    {
        public ThreadListRequestLease(OwnerSnapshot owner) => Owner = owner;

        public OwnerSnapshot Owner { get; }
    }

    private enum ThreadListRefreshOutcome
    {
        Applied,
        Busy,
        Superseded,
        Failed,
    }

    private void MarkThreadListStale(string message)
    {
        initialized = false;
        RecoveryStatusText = message;
        RaiseCommandStates();
    }

    private void TryShowConnectionFailureStatus(WorkerRecoveryFailureKind failureKind, Func<bool> isStillCurrent)
    {
        lock (connectionFailureBannerGate)
        {
            if (!isStillCurrent())
            {
                return;
            }

            RecoveryStatusText = GetRecoveryFailureText(failureKind);
            recoveryStatusIsConnectionFailure = true;
        }
    }

    private void ClearConnectionFailureStatus()
    {
        lock (connectionFailureBannerGate)
        {
            if (recoveryStatusIsConnectionFailure)
            {
                RecoveryStatusText = string.Empty;
            }
        }
    }

    private static bool IsLiveConnectionState(WorkerConnectionState state)
        => state is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;

    private static string GetRecoveryFailureText(WorkerRecoveryFailureKind failureKind) => failureKind switch
    {
        WorkerRecoveryFailureKind.AuthenticationRejected => "Reconnection requires sign-in or updated credentials.",
        WorkerRecoveryFailureKind.TlsRejected => "The server identity could not be verified. Reconnection stopped.",
        WorkerRecoveryFailureKind.ProfileChanged => "The connection profile changed. Review the target and connect manually.",
        WorkerRecoveryFailureKind.RootChanged => "The working directory changed. Choose a working directory and connect manually.",
        WorkerRecoveryFailureKind.OwnerChanged => "The app-server owner changed. Select a conversation to inspect history; no conversation was resumed.",
        WorkerRecoveryFailureKind.ConfigurationChanged => "The connection configuration changed. Review it and connect manually.",
        WorkerRecoveryFailureKind.UnsupportedServerVersion => $"The Codex CLI is not supported. Use Codex CLI {SupportedCodexVersions.Minimum} or later (recommended {SupportedCodexVersions.Recommended}), then connect manually.",
        WorkerRecoveryFailureKind.None => "Reconnection stopped. Connect manually to continue.",
        _ => "Automatic reconnection stopped. Check the connection and connect manually.",
    };

    private async Task RestoreQuarantinedDraftAsync()
    {
        RecoveryDraftViewModel? draft = QuarantinedDraft;
        if (draft is null || SelectedThread is null || !IsThreadJoined || IsRecovering)
        {
            return;
        }

        int requestedAttachments = draft.AttachmentPaths.Count;
        int restoredAttachments = 0;
        bool skillRestoreFailed = false;
        bool settingsRestoreFailed = false;
        await OnUiAsync(() =>
        {
            SetComposerText(draft.Text);
            foreach (string path in draft.AttachmentPaths)
            {
                if (TryAddPendingAttachment(path))
                {
                    restoredAttachments++;
                }
            }

            if (draft.Model is not null && modelCatalog.Models.Any(model => string.Equals(model.Id, draft.Model, StringComparison.Ordinal)))
            {
                SelectedModel = draft.Model;
            }
            else if (draft.Model is not null)
            {
                settingsRestoreFailed = true;
            }

            if (draft.ReasoningEffort is not null && FindReasoningEffort(draft.ReasoningEffort) is not null)
            {
                SelectedReasoningEffortId = draft.ReasoningEffort;
            }
            else if (draft.ReasoningEffort is not null)
            {
                settingsRestoreFailed = true;
            }

            if (draft.ServiceTier is not null && ServiceTiers.Any(option => string.Equals(option.Id, draft.ServiceTier, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedServiceTierId = draft.ServiceTier;
            }
            else if (draft.ServiceTier is not null)
            {
                settingsRestoreFailed = true;
            }

            if (draft.PlanModeEnabled && !IsPlanModeAvailable)
            {
                settingsRestoreFailed = true;
            }

            PlanModeEnabled = draft.PlanModeEnabled;
            if (draft.Skill is { } skill
                && skillsSnapshot?.Skills.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, skill.Name, StringComparison.Ordinal)
                    && string.Equals(candidate.Scope, skill.Scope, StringComparison.Ordinal)
                    && string.Equals(candidate.Path, skill.Path, StringComparison.Ordinal)) is { } currentSkill)
            {
                PendingSkills.Clear();
                PendingSkills.Add(new PendingSkillViewModel(
                    string.IsNullOrWhiteSpace(currentSkill.DisplayName) ? currentSkill.Name : currentSkill.DisplayName!,
                    FormatSkillScope(currentSkill.Scope),
                    currentSkill.Description,
                    new SkillInvocationInfo { Name = currentSkill.Name, Scope = currentSkill.Scope, Path = currentSkill.Path },
                    RemovePendingSkillAsync,
                    currentSkill.DefaultPrompt,
                    UsePendingSkillPromptAsync,
                    markdown));
            }
            else if (draft.Skill is not null)
            {
                skillRestoreFailed = true;
            }

            QuarantinedDraft = null;
            RecoveryStatusText = requestedAttachments != restoredAttachments || skillRestoreFailed || settingsRestoreFailed
                ? "Draft text restored. Some attachments, selected skill, or settings were unavailable and must be reviewed and restored manually."
                : "Draft restored to the composer. Review it before sending.";
        }).ConfigureAwait(false);
    }

    private bool CanRestoreQuarantinedDraft()
        => QuarantinedDraft is not null
            && !IsRecovering
            && SelectedThread is not null
            && IsThreadJoined
            && string.IsNullOrWhiteSpace(ComposerText)
            && !HasPendingAttachments
            && !HasPendingSkill;

    private Task DiscardQuarantinedDraftAsync()
    {
        QuarantinedDraft = null;
        RecoveryStatusText = "Quarantined draft discarded.";
        return Task.CompletedTask;
    }

    private async Task<bool> RunTrackedMutationAsync(
        string operationName,
        OwnerSnapshot owner,
        Func<Task> dispatch,
        Func<Exception, bool>? isDefiniteFailure = null,
        Action<bool>? reportFailureCertainty = null)
    {
        var operationRow = new ChatItemViewModel("Status", $"{operationName} request sent.", ConversationEventKind.ItemStarted)
        {
            ThreadId = SelectedThread?.Id,
            TurnId = Status.TurnId,
            OwnerGeneration = owner.OwnerGeneration,
            ConnectionGeneration = owner.ConnectionGeneration,
        };
        Guid operationId = Guid.NewGuid();
        await trackedMutationUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                Items.Add(operationRow);
                inFlightMutations[operationId] = operationRow;
            }
        }).ConfigureAwait(false);

        try
        {
            await dispatch().ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                inFlightMutations.Remove(operationId);
                Items.Remove(operationRow);
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            bool definiteFailure = isDefiniteFailure?.Invoke(ex) == true;
            reportFailureCertainty?.Invoke(definiteFailure);
            await OnUiAsync(() =>
            {
                if (inFlightMutations.Remove(operationId))
                {
                    if (definiteFailure)
                    {
                        Items.Remove(operationRow);
                    }
                    else
                    {
                        operationRow.MarkDeliveryUnknown();
                    }
                }
                else if (definiteFailure)
                {
                    Items.Remove(operationRow);
                }
            }).ConfigureAwait(false);
            if (IsCurrentOwner(owner) && !definiteFailure)
            {
                RecoveryStatusText = $"{operationName} outcome is unknown. It was not retried; review the current state before trying again.";
            }
            if (definiteFailure)
            {
                ExtensionDiagnostics.Write($"{operationName} was rejected ({ex.GetType().Name}).");
            }
            else
            {
                ExtensionDiagnostics.Write($"{operationName} outcome is unknown after dispatch", ex);
            }

            return false;
        }
    }

    private T StampOwner<T>(T request) where T : OwnerScopedRequest
    {
        return StampOwner(request, CaptureOwnerSnapshot());
    }

    private static T StampOwner<T>(T request, OwnerSnapshot owner) where T : OwnerScopedRequest
    {
        request.StatePartitionFingerprint = owner.StatePartitionFingerprint;
        request.OwnerGeneration = owner.OwnerGeneration;
        request.ConnectionGeneration = owner.ConnectionGeneration;
        return request;
    }

    private bool CanApplyStatusNotification(WorkerNotification<WorkerStatus> notification)
        => CanApplyStatusOwner(notification.StatePartitionFingerprint, notification.OwnerGeneration, notification.ConnectionGeneration);

    private bool CanApplyStatusSnapshot(WorkerStatus snapshot)
        => CanApplyStatusOwner(
            snapshot.Target?.StatePartitionFingerprint,
            snapshot.Target?.OwnerGeneration ?? 0,
            snapshot.Target?.Generation ?? 0);

    private bool CanApplyStatusOwner(string? fingerprint, long ownerGeneration, long connectionGeneration)
    {
        OwnerSnapshot current = CaptureOwnerSnapshot();
        if (ownerGeneration < current.OwnerGeneration)
        {
            return false;
        }

        if (ownerGeneration == current.OwnerGeneration
            && !string.Equals(fingerprint, current.StatePartitionFingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        return ownerGeneration > current.OwnerGeneration
            || connectionGeneration >= current.ConnectionGeneration;
    }

    internal readonly record struct OwnerSnapshot(
        string? StatePartitionFingerprint,
        long OwnerGeneration,
        long ConnectionGeneration);

    private readonly record struct QuestionOwnerKey(string? StatePartitionFingerprint, long OwnerGeneration)
    {
        public static QuestionOwnerKey From(OwnerSnapshot owner)
            => new(owner.StatePartitionFingerprint, owner.OwnerGeneration);
    }

    private readonly record struct InteractionCardKey(
        QuestionOwnerKey Owner,
        long ConnectionGeneration,
        string ThreadId,
        string Kind,
        string RequestId);

    private readonly record struct QuestionInteractionKey(
        QuestionOwnerKey Owner,
        long ConnectionGeneration,
        string ThreadId,
        string RequestId);

    private readonly record struct LocalTurnKey(OwnerSnapshot Owner, string ThreadId, string TurnId);

    private readonly record struct McpInventoryScope(OwnerSnapshot Owner, string? ThreadId);

    private readonly record struct InterruptibilityDiagnostic(
        WorkerConnectionState State,
        bool Joined,
        bool Recovering,
        bool Goal,
        bool ThreadMatches,
        bool HasTurn,
        bool LocalStartKnown,
        bool Eligible);

    private sealed class PendingLocalTurnStart(OwnerSnapshot owner, string threadId)
    {
        public OwnerSnapshot Owner { get; } = owner;

        public string ThreadId { get; } = threadId;

        public HashSet<string> CompletedTurnIds { get; } = new(StringComparer.Ordinal);

        public bool CompletedTurnTrackingOverflowed { get; set; }

        // The first turn the app-server reported as started on this thread while the start was pending.
        public string? ObservedStartedTurnId { get; set; }

        // The start response was lost after dispatch; the next turn/started on this thread identifies the turn.
        public bool AwaitingStartAfterUnknownOutcome { get; set; }
    }

    private void BeginLocalTurnStart(Guid operationId, OwnerSnapshot owner, string threadId)
    {
        if (!IsCurrentOwner(owner) || string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        // A newer local start supersedes a lost start on the same thread, so a later turn is never
        // attributed to it.
        Guid[] superseded = pendingLocalTurnStarts.Entries
            .Where(entry => entry.Value.AwaitingStartAfterUnknownOutcome
                && entry.Value.Owner == owner
                && string.Equals(entry.Value.ThreadId, threadId, StringComparison.Ordinal))
            .Select(static entry => entry.Key)
            .ToArray();
        foreach (Guid supersededOperationId in superseded)
        {
            pendingLocalTurnStarts.Remove(supersededOperationId);
        }

        pendingLocalTurnStarts.TryAdd(operationId, new PendingLocalTurnStart(owner, threadId));
    }

    private void AcknowledgeLocalTurnStart(Guid operationId, OwnerSnapshot owner, string threadId, string turnId)
    {
        if (!pendingLocalTurnStarts.Remove(operationId, out PendingLocalTurnStart? pending)
            || pending is null
            || !IsCurrentOwner(owner)
            || pending.Owner != owner
            || !string.Equals(pending.ThreadId, threadId, StringComparison.Ordinal))
        {
            return;
        }

        AdoptLocalTurn(pending, turnId);
    }

    private void AdoptLocalTurn(PendingLocalTurnStart pending, string turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId)
            || pending.CompletedTurnTrackingOverflowed
            || pending.CompletedTurnIds.Contains(turnId))
        {
            return;
        }

        var key = new LocalTurnKey(pending.Owner, pending.ThreadId, turnId);
        if (completedLocalTurns.Contains(key))
        {
            return;
        }

        locallyStartedTurns.Add(key);
        NotifyInterruptibilityChanged();
    }

    // A start whose response was lost keeps its pending entry so the turn/started notification can
    // identify the turn: one already observed during the request, or otherwise the next one.
    private void MarkLocalTurnStartOutcomeUnknown(Guid operationId)
    {
        if (!pendingLocalTurnStarts.Remove(operationId, out PendingLocalTurnStart? pending)
            || pending is null
            || !IsCurrentOwner(pending.Owner))
        {
            return;
        }

        if (pending.ObservedStartedTurnId is { } observedTurnId)
        {
            AdoptLocalTurn(pending, observedTurnId);
            return;
        }

        pending.AwaitingStartAfterUnknownOutcome = true;
        pendingLocalTurnStarts.TryAdd(operationId, pending);
    }

    private void CompletePendingLocalTurnStart(Guid operationId)
    {
        if (pendingLocalTurnStarts.Remove(operationId, out PendingLocalTurnStart? pending)
            && pending is { AwaitingStartAfterUnknownOutcome: true })
        {
            pendingLocalTurnStarts.TryAdd(operationId, pending);
        }
    }

    private void ObserveStartedTurn(OwnerSnapshot owner, ConversationEvent value)
    {
        if (string.IsNullOrWhiteSpace(value.ThreadId) || string.IsNullOrWhiteSpace(value.TurnId))
        {
            return;
        }

        foreach (KeyValuePair<Guid, PendingLocalTurnStart> entry in pendingLocalTurnStarts.Entries)
        {
            PendingLocalTurnStart pending = entry.Value;
            if (pending.Owner != owner || !string.Equals(pending.ThreadId, value.ThreadId, StringComparison.Ordinal))
            {
                continue;
            }

            if (pending.AwaitingStartAfterUnknownOutcome)
            {
                pendingLocalTurnStarts.Remove(entry.Key);
                AdoptLocalTurn(pending, value.TurnId);
                return;
            }

            pending.ObservedStartedTurnId ??= value.TurnId;
        }
    }

    private void RetireCompletedLocalTurn(OwnerSnapshot owner, ConversationEvent value)
    {
        if (string.IsNullOrWhiteSpace(value.ThreadId) || string.IsNullOrWhiteSpace(value.TurnId))
        {
            return;
        }

        var key = new LocalTurnKey(owner, value.ThreadId, value.TurnId);
        bool removed = locallyStartedTurns.Remove(key);
        completedLocalTurns.Add(key);

        foreach (PendingLocalTurnStart pending in pendingLocalTurnStarts.Entries.Select(static entry => entry.Value))
        {
            if (pending.Owner != owner || !string.Equals(pending.ThreadId, value.ThreadId, StringComparison.Ordinal))
            {
                continue;
            }

            if (pending.CompletedTurnIds.Add(value.TurnId)
                && pending.CompletedTurnIds.Count > MaximumPendingCompletedTurnIds)
            {
                pending.CompletedTurnTrackingOverflowed = true;
                pending.CompletedTurnIds.Clear();
            }
        }

        if (removed)
        {
            NotifyInterruptibilityChanged();
        }
    }

    private void ClearLocalTurnTracking()
    {
        locallyStartedTurns.Clear();
        completedLocalTurns.Clear();
        pendingLocalTurnStarts.Clear();
    }

    private bool IsStatusTurnLocallyStarted()
        => !string.IsNullOrWhiteSpace(Status.ThreadId)
            && !string.IsNullOrWhiteSpace(Status.TurnId)
            && locallyStartedTurns.Contains(new LocalTurnKey(
                CaptureOwnerSnapshot(),
                Status.ThreadId,
                Status.TurnId));

    private void NotifyInterruptibilityChanged()
    {
        OnPropertyChanged(nameof(IsLocallyInterruptible));
        InterruptCommand.RaiseCanExecuteChanged();

        var diagnostic = new InterruptibilityDiagnostic(
            Status.State,
            IsThreadJoined,
            IsRecovering,
            IsGoalPrimaryMode,
            SelectedThread is not null && string.Equals(SelectedThread.Id, Status.ThreadId, StringComparison.Ordinal),
            !string.IsNullOrWhiteSpace(Status.TurnId),
            IsStatusTurnLocallyStarted(),
            CanInterruptSelectedThread());
        if (lastInterruptibilityDiagnostic == diagnostic)
        {
            return;
        }

        lastInterruptibilityDiagnostic = diagnostic;
        _ = ExtensionDiagnostics.WriteOutputAsync(
            outputChannel,
            $"[INTERRUPT] state={diagnostic.State} joined={diagnostic.Joined} recovering={diagnostic.Recovering} goal={diagnostic.Goal} threadMatches={diagnostic.ThreadMatches} hasTurn={diagnostic.HasTurn} localStartKnown={diagnostic.LocalStartKnown} eligible={diagnostic.Eligible}");
    }

    private void ClearOwnerScopedState(bool preserveAgentDisplayDecisions = false)
    {
        ClearModelProviderOwnerState();
        permissionRecovery = new PermissionRecoveryState();
        slashCommandCoordinator.CancelAll();
        CancelFileSuggestionRefresh();
        SlashCommands.ClearForOwnerChange();
        ResetPresets();
        pendingCompaction = null;
        FileSuggestions.CloseSuggestions();
        FileSuggestions.Suggestions.Clear();
        unavailableSlashCommands.Clear();
        skillsSnapshot = null;
        skillsSnapshotExpiresAt = default;
        skillsLoadTask = null;
        skillsLoadFailure = null;
        skillsRefreshPending = false;
        minimumSkillsGeneration = 0;
        skillSelectionSequence++;
        skillSelections.Clear();
        agentRawText.Clear();
        pendingMessageFileEnvironments.Clear();
        pendingMessageFileEnvironmentOrder.Clear();
        pendingMessageFileEnvironmentOverflowed = false;
        pendingAgentRawKeys.Clear();
        if (!preserveAgentDisplayDecisions)
        {
            restrictedAgentDisplayDecisions.Clear();
            overflowedAgentDisplayDecisionScopes.Clear();
        }
        completedAgentMessageKeys.Clear();
        completedAgentMessageKeyOrder.Clear();
        itemRawText.Clear();
        lastAgentRawKey = null;
        pendingReasoningByThread.Clear();
        reasoningRestoreByThread.Clear();
        pendingServiceTierByThread.Clear();
        serviceTierRestoreByThread.Clear();
        modelCommandServiceTier = null;
        planModeThreads.Clear();
        unassignedPlanModeEnabled = false;
        ClearQuestionCaptureState();
        initialized = false;
        nextCursor = null;
        sessionOrigins.Clear();
        originHistoryRequested = false;
        SetOriginConfirmation(null);
        ResetThreadListScope();

        CancellationTokenSource? previousWorktreeRequest;
        lock (worktreeChangesRequestGate)
        {
            lock (threadHistoryStateGate)
            {
                selectedThread = null;
                selectedThreadGeneration++;
                threadReadStateSequences.Clear();
                threadReadStateRequestGenerations.Clear();

                // A request of the retired owner keeps its own token, so its completion cannot release
                // a same-thread update started by the new owner.
                threadReadStateUpdatesInFlight.Clear();
            }

            previousWorktreeRequest = InvalidateWorktreeChangesForThreadChangeCore();
        }
        CancelWorktreeChangesRequest(previousWorktreeRequest);

        ClearLocalTurnTracking();
        providerRejectedThreadId = null;
        OnPropertyChanged(nameof(SelectedThread));
        OnPropertyChanged(nameof(ShowHistoryDetails));
        ThreadReadStateStatusText = string.Empty;
        NotifySelectedThreadReadStateChanged();
        OnPropertyChanged(nameof(PlanModeEnabled));
        // The Goal reset below also re-evaluates interruptibility for the cleared selection.
        ResetGoalProjection();
        IsThreadJoined = false;
        IsHistoryStale = false;
        HistoryStatusText = string.Empty;
        CanLoadOlderHistory = false;
        threadTurnsCursor = null;
        threadItemsCursor = null;
        historyItemKeys.Clear();
        historyBytes = 0;
        pendingHistoryEvents.Clear();
        bufferedEventCount = 0;
        bufferedEventBytes = 0;
        ThreadAttachments.Clear();
        ThreadAttachmentsStatusText = string.Empty;
        ThreadTurns.Clear();
        OnPropertyChanged(nameof(EffectiveApprovalModeText));
        lock (threadHistoryStateGate)
        {
            Threads.Clear();
            threadRowsById.Clear();
        }

        Items.Clear();
        inFlightMutations.Clear();
        SetComposerText(string.Empty);
        PendingAttachments.Clear();
        OnPropertyChanged(nameof(HasPendingAttachments));
        PendingSkills.Clear();
        OnPropertyChanged(nameof(HasPendingSkill));
        ClearDailyUseOwnerState();

        lock (interactionPresentationGate)
        {
            foreach (InteractionCardViewModel card in interactionCards.Values
                .Concat(questionInteractions.Values)
                .Distinct())
            {
                card.MarkResolved();
            }

            interactionCards.Clear();
            questionInteractions.Clear();
            adoptedInteractionCards.Clear();
            adoptedQuestionInteractions.Clear();
            resolvedInteractionTombstones.Clear();
            resolvedInteractionTombstoneOrder.Clear();
            PendingInteractions.Clear();
        }
        ClearInteractionAuthConnectionState();

        ResetThreadApprovalSession();
        RefreshThreadApprovalSelection();

        IsHistoryOpen = false;
        IsUsageOpen = false;
        InvalidateUsage();
        Interlocked.Increment(ref usageConnectionGeneration);
        usageConnectionActive = false;
        // The new owner's catalog keeps this choice when it still offers it (ADR-013 account change).
        if (modelCatalog.Models.Count > 0 && selectedModel is not null)
        {
            modelBeforeOwnerChange = selectedModel;
        }

        modelCatalog = new ListModelsResult();
        modelCatalogProviderId = null;
        hasLoadedModelCatalogForProvider = false;
        Models.Clear();
        Models.Add("gpt-5-codex");
        Models.Add("gpt-5");
        selectedModel = Models[0];
        OnPropertyChanged(nameof(SelectedModel));
        RefreshReasoningEfforts();
        RefreshServiceTiers();
        UpdateAccount(new AccountStatus { State = AccountState.Checking });
        RaiseCommandStates();
    }

    private string GetVisibleCodexVersion()
        => Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval
            ? ToSafeHeaderText(Status.CodexVersion)
            : string.Empty;

    [DataMember]
    public ThreadSummary? SelectedThread
    {
        get => selectedThread;
        set
        {
            lock (threadApprovalSelectionGate)
            {
                string? previousModelProviderId = CurrentModelProviderId;
                bool selectionChanged;
                CancellationTokenSource? previousWorktreeRequest = null;
                lock (worktreeChangesRequestGate)
                {
                    lock (usageScopeGate)
                    {
                        selectionChanged = SetProperty(ref selectedThread, value);
                        if (selectionChanged)
                        {
                            InvalidateUsageForSelectionCore();
                        }
                    }

                    if (selectionChanged)
                    {
                        lock (threadHistoryStateGate)
                        {
                            selectedThreadGeneration++;
                            if (value is not null)
                            {
                                // Selection keeps the row's last known read state; only a newer server
                                // response replaces it.
                                GetOrCreateThreadRow(value);
                            }
                        }

                        previousWorktreeRequest = InvalidateWorktreeChangesForThreadChangeCore();
                    }
                }

                if (selectionChanged)
                {
                    SetOriginConfirmation(null);
                    // History selection never inherits the previous conversation's join.
                    IsThreadJoined = false;
                    InvalidateMcpCompletion();
                    CloseMcpLoginSuggestions();
                    InteractionAuthStatus?.InvalidateMcpLoginChoices(value?.Id ?? Status.ThreadId);
                    CancelWorktreeChangesRequest(previousWorktreeRequest);
                    historyRowSelectionCleared = false;
                    OnManagedSelectedThreadChanged();
                    ResetTranscriptSearchForThreadChange();
                    OnSelectedThreadProviderChanged(previousModelProviderId);
                    if (IsWorktreeChangesOpen)
                    {
                        _ = RefreshWorktreeChangesAsync();
                    }

                    OnPropertyChanged(nameof(PlanModeEnabled));
                    ThreadReadStateStatusText = string.Empty;
                    NotifySelectedThreadReadStateChanged();
                    if (value is not null)
                    {
                        AssignUnownedServerInteractionsToThread(value.Id);
                    }
                    RefreshInteractionProjection();
                    OnDailyUseThreadChanged(value?.Id);
                    OnPropertyChanged(nameof(EffectiveApprovalModeText));
                    NotifyPermissionRecoveryChanged();
                    OnPropertyChanged(nameof(IsHistoryOnly));
                    OnPropertyChanged(nameof(HasHistoryNotice));
                    OnGoalThreadChanged(value?.Id);
                    NotifyInterruptibilityChanged();
                    usageThreadId = null;
                    Usage.UpdateThreadUsage(null);
                    if (IsUsageOpen)
                    {
                        _ = RefreshUsageAsync(force: false);
                    }
                    if (value is not null)
                    {
                        Items.Clear();
                        ThreadAttachments.Clear();
                        ThreadAttachmentsStatusText = string.Empty;
                        ThreadTurns.Clear();
                        deletedAttachmentIds.Clear();
                        IsHistoryStale = false;
                        HistoryStatusText = "Loading read-only history…";
                        CanLoadOlderHistory = false;
                        historyItemKeys.Clear();
                        historyBytes = 0;
                        threadTurnsCursor = null;
                        threadItemsCursor = null;
                        _ = ReadSelectedThreadHistoryAsync(value);
                        _ = DrainSlashQueuesAsync(value.Id);
                    }
                    else
                    {
                        Items.Clear();
                        ThreadAttachments.Clear();
                        ThreadAttachmentsStatusText = string.Empty;
                        ThreadTurns.Clear();
                    }
                    RefreshThreadApprovalSelection();
                }
            }
        }
    }

    [DataMember]
    public string ComposerText
    {
        get => composerText;
        set
        {
            if (composerText == value)
            {
                return;
            }

            composerText = value;
            UpdateComposerSuggestions(value);
            OnPropertyChanged(nameof(ComposerAdmissionReason));
            OnPropertyChanged(nameof(HasComposerAdmissionReason));

            // Deliberately do NOT raise PropertyChanged for ComposerText on this binding-driven
            // (user-typing) path. The data context is replicated to a proxy in a separate process,
            // so the notification is echoed back to the TextBox asynchronously — outside WPF's
            // synchronous "transfer" window that normally suppresses a binding's own echo — which
            // re-assigns TextBox.Text and snaps the caret to position 0 on every keystroke. The
            // TextBox already holds this value, so the echo is redundant. Programmatic changes go
            // through SetComposerText, which DOES notify so the TextBox reflects the new value.
            OnPropertyChanged(nameof(IsComposerEmpty));
            RaiseCommandStates();
        }
    }

    // Plan mode needs the experimental turn/start.collaborationMode field, which the app-server
    // rejects unless the current connection negotiated experimentalApi. The saved setting only
    // applies on the next connect, so availability follows the connection, not the setting.
    [DataMember]
    public bool IsPlanModeAvailable => Status.Target?.ExperimentalApi == true;

    [DataMember]
    public string PlanModeHelpText => IsPlanModeAvailable
        ? "Keep planning mode active until you turn it off."
        : settings.ExperimentalApiEnabled
            ? "Plan mode becomes available after reconnecting with Experimental API."
            : "Plan mode requires Experimental API. Enable it and reconnect.";

    // Plan selection belongs to its conversation: only enabled conversations are stored, and the
    // threadless composer has its own flag until a conversation is created from it.
    [DataMember]
    public bool PlanModeEnabled
    {
        get => GetPlanModeForThread(selectedThread?.Id);
        set
        {
            if (selectedThread is null)
            {
                SetUnassignedPlanMode(value);
            }
            else
            {
                SetPlanModeForThread(selectedThread.Id, value);
            }
        }
    }

    private bool GetPlanModeForThread(string? threadId)
        => IsPlanModeAvailable
            && (threadId is null ? unassignedPlanModeEnabled : planModeThreads.Contains(threadId));

    private void SetPlanModeForThread(string threadId, bool enabled)
    {
        bool changed = enabled ? planModeThreads.Add(threadId) : planModeThreads.Remove(threadId);
        if (changed && string.Equals(selectedThread?.Id, threadId, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(PlanModeEnabled));
        }
    }

    private void SetUnassignedPlanMode(bool enabled)
    {
        if (unassignedPlanModeEnabled == enabled)
        {
            return;
        }

        unassignedPlanModeEnabled = enabled;
        if (selectedThread is null)
        {
            OnPropertyChanged(nameof(PlanModeEnabled));
        }
    }

    // Replaces the composer text from code (clear-after-send, suggestion chips). Unlike the
    // binding-driven setter this raises PropertyChanged for ComposerText so the TextBox updates;
    // the caret-reset concern does not apply because the user is not mid-typing here.
    private void SetComposerText(string value)
    {
        if (composerText == value)
        {
            return;
        }

        composerText = value;
        UpdateComposerSuggestions(value);
        OnPropertyChanged(nameof(ComposerText));
        OnPropertyChanged(nameof(IsComposerEmpty));
        RaiseCommandStates();
    }

    // True when the active thread has no transcript items — drives the centered welcome state.
    [DataMember]
    public bool IsThreadEmpty => Items.Count == 0;

    // True when the composer is empty — drives the "Ask Codex" placeholder overlay
    // (WPF TextBox has no native placeholder, and custom converters cannot be used because
    // they would not resolve inside VS's WPF process).
    [DataMember]
    public bool IsComposerEmpty => string.IsNullOrEmpty(composerText);

    // Two-way bound to the in-tree thread-history panel. The History, Usage, and
    // connection-target flyouts are mutually exclusive.
    [DataMember]
    public bool IsHistoryOpen
    {
        get => isHistoryOpen;
        set
        {
            if (SetProperty(ref isHistoryOpen, value))
            {
                Interlocked.Increment(ref historyFocusGeneration);
                ShouldFocusHistoryOpenButton = false;
                if (value)
                {
                    CloseOtherFlyouts(nameof(IsHistoryOpen));
                }
                else
                {
                    SetOriginConfirmation(null);
                }
            }
        }
    }

    [DataMember]
    public bool ShouldFocusHistoryOpenButton
    {
        get => shouldFocusHistoryOpenButton;
        private set => SetProperty(ref shouldFocusHistoryOpenButton, value);
    }

    private Task SetHistoryOpenAsync(bool isOpen)
    {
        if (IsHistoryOpen == isOpen)
        {
            return Task.CompletedTask;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (isOpen)
        {
            // Recheck the live list before showing it. It may contain newer rows or additional
            // pages, so replaying a cached first page here would discard local changes.
            HistoryListMetrics metrics;
            bool cacheHit;
            lock (threadApprovalSelectionGate)
            {
                ClearOutOfScopePreviewUnderSelectionLock();
                lock (threadHistoryStateGate)
                {
                    int inputCount = Threads.Count;
                    FilterSolutionHistoryRowsUnderLock();
                    cacheHit = GetHistoryPage() is { } page && timeProvider.GetUtcNow() < page.ExpiresAt;
                    metrics = new HistoryListMetrics(selectedThreadListScopeId, inputCount, Threads.Count, ThreadRows.Count);
                    IsHistoryOpen = true;
                }
            }
            LogHistoryTiming("history_open_presented", start, metrics, cacheHit ? "hit" : "miss");
            OnThreadManagementHistoryOpened();
            _ = RefreshThreadListScopesAsync();
            if (!historyHasAdditionalPages && !IsThreadListRequestActive
                && !cacheHit && originHistoryRequested && !WorkspaceChanging
                && (CurrentHistoryKey() is not null || Volatile.Read(ref historyRefreshDeferredForAccount) != 0))
            {
                _ = ReloadThreadsAsync();
            }
        }
        else
        {
            IsHistoryOpen = false;
            int focusGeneration = Volatile.Read(ref historyFocusGeneration);
            _ = RestoreHistoryToggleFocusAsync(focusGeneration);
        }
        return Task.CompletedTask;
    }

    private async Task RestoreHistoryToggleFocusAsync(int focusGeneration)
    {
        // Let the collapsed header become visible before asking its button to take focus.
        await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            if (Volatile.Read(ref disposed) == 0
                && Volatile.Read(ref historyFocusGeneration) == focusGeneration
                && !IsHistoryOpen)
            {
                ShouldFocusHistoryOpenButton = true;
            }
        }).ConfigureAwait(false);

        await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            if (Volatile.Read(ref disposed) == 0
                && Volatile.Read(ref historyFocusGeneration) == focusGeneration
                && !IsHistoryOpen)
            {
                ShouldFocusHistoryOpenButton = false;
            }
        }).ConfigureAwait(false);
    }

    [DataMember]
    public bool IsUsageOpen
    {
        get => isUsageOpen;
        set
        {
            if (SetProperty(ref isUsageOpen, value) && value)
            {
                CloseOtherFlyouts(nameof(IsUsageOpen));
            }
        }
    }

    [DataMember]
    public bool IsConnectionTargetOpen
    {
        get => isConnectionTargetOpen;
        set
        {
            if (SetProperty(ref isConnectionTargetOpen, value) && value)
            {
                CloseOtherFlyouts(nameof(IsConnectionTargetOpen));
            }
        }
    }

    // Where turns run: the connected remote profile, or the local app-server. This reflects the
    // connection, not the row being edited in the flyout.
    [DataMember]
    public string ConnectionTargetText => connectedProfileName is null ? "Local" : markdown.ToSafeText(connectedProfileName).Trim();

    // Only a live RPC connection is labeled as connected; otherwise the flyout names the intended
    // target (Disconnected, Connecting, Degraded).
    [DataMember]
    public string ConnectionTargetLabel
        => Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval
            ? "Connected to:"
            : "Target:";

    [DataMember]
    public string ConnectionTargetAutomationName => connectedProfileName is null
        ? "Connection target: local codex app-server"
        : $"Connection target: remote profile {markdown.ToSafeText(connectedProfileName).Trim()}";

    [DataMember]
    public AsyncCommand ToggleConnectionTargetCommand { get; }

    [DataMember]
    public AsyncCommand CloseConnectionTargetCommand { get; }

    [DataMember]
    public AsyncCommand ApplyRemoteProfileCommand { get; }

    [DataMember]
    public AsyncCommand UseLocalAppServerCommand { get; }

    private void CloseOtherFlyouts(string keep)
    {
        if (keep != nameof(IsWorkspacePickerOpen) && isWorkspacePickerOpen)
        {
            isWorkspacePickerOpen = false;
            OnPropertyChanged(nameof(IsWorkspacePickerOpen));
        }
        if (keep != nameof(IsHistoryOpen) && isHistoryOpen)
        {
            isHistoryOpen = false;
            SetOriginConfirmation(null);
            Interlocked.Increment(ref historyFocusGeneration);
            ShouldFocusHistoryOpenButton = false;
            OnPropertyChanged(nameof(IsHistoryOpen));
        }

        if (keep != nameof(IsUsageOpen) && isUsageOpen)
        {
            isUsageOpen = false;
            OnPropertyChanged(nameof(IsUsageOpen));
        }

        if (keep != nameof(IsWorktreeChangesOpen) && isWorktreeChangesOpen)
        {
            IsWorktreeChangesOpen = false;
        }

        if (keep != nameof(IsConnectionTargetOpen) && isConnectionTargetOpen)
        {
            isConnectionTargetOpen = false;
            OnPropertyChanged(nameof(IsConnectionTargetOpen));
        }
    }

    [DataMember]
    public bool IsUsageAvailable
        => IsConnectedState(Status.State)
            && (Account.IsSignedIn || CurrentModelProviderId is { Length: > 0 } provider && !UsagePresentation.IsCodexProvider(provider));

    [DataMember]
    public UsagePresentation Usage { get; } = new();

    [DataMember]
    public ObservableCollection<SuggestionChip> Suggestions { get; }

    [DataMember]
    public SlashCommandPresentationViewModel SlashCommands { get; } = new();

    [DataMember]
    public FileSuggestionPresentationViewModel FileSuggestions { get; } = new();

    [DataMember]
    public ObservableCollection<AttachmentChipViewModel> PendingAttachments { get; } = [];

    [DataMember]
    public ObservableCollection<PendingSkillViewModel> PendingSkills { get; } = [];

    [DataMember]
    public bool HasPendingSkill => PendingSkills.Count > 0;

    [DataMember]
    public bool HasPendingAttachments => PendingAttachments.Count > 0;

    [DataMember]
    public ObservableCollection<string> Models { get; }

    [DataMember]
    public ObservableCollection<ReasoningEffortOption> ReasoningEfforts { get; }

    [DataMember]
    public ObservableCollection<ServiceTierOption> ServiceTiers { get; }

    [DataMember]
    public string SelectedServiceTierId
    {
        get => selectedServiceTierId;
        set
        {
            ServiceTierOption? option = ServiceTiers.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, value, StringComparison.OrdinalIgnoreCase));
            if (option is null || !SetProperty(ref selectedServiceTierId, option.Id))
            {
                return;
            }

            settings.ServiceTierId = option.Id;
            modelCommandServiceTier = null;
            settingsStore.Save(settings);
            OnPropertyChanged(nameof(ServiceTierHelpText));
        }
    }

    [DataMember]
    public bool HasServiceTiers => ServiceTiers.Count > 1;

    [DataMember]
    public string ServiceTierHelpText
        => modelCommandServiceTier switch
        {
            DefaultServiceTierRequestValue => "Standard speed, selected with /model.",
            { } tier => $"{tier} speed, selected with /model.",
            null => ServiceTiers.FirstOrDefault(option =>
                    string.Equals(option.Id, SelectedServiceTierId, StringComparison.OrdinalIgnoreCase))?.AutomationName
                ?? "Inherit the service tier from the Codex configuration.",
        };

    [DataMember]
    public string SelectedReasoningEffortId
    {
        get => selectedReasoningEffortId;
        set
        {
            ReasoningEffortOption? option = FindReasoningEffort(value);
            if (option is null || string.Equals(selectedReasoningEffortId, option.Id, StringComparison.Ordinal))
            {
                return;
            }

            selectedReasoningEffortId = option.Id;
            settings.ReasoningEffortId = option.Id;
            settingsStore.Save(settings);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReasoningEffortHelpText));
        }
    }

    [DataMember]
    public bool HasReasoningEfforts => ReasoningEfforts.Count > 1;

    [DataMember]
    public string ReasoningEffortHelpText
        => FindReasoningEffort(SelectedReasoningEffortId)?.Description
            ?? "Inherit the reasoning effort from the Codex configuration.";

    [DataMember]
    public string? SelectedModel
    {
        get => selectedModel;
        set
        {
            // The VS-side ComboBox writes null back through the TwoWay SelectedItem binding
            // whenever its ItemsSource momentarily invalidates the current selection. Remote UI
            // delivers that write-back asynchronously, so it can arrive after a newer selection
            // was already set here and would blank the picker. Only ignore the null when the
            // current selection is still a valid entry (the signature of a stale write-back);
            // if the current selection is already invalid, let the null through so the VM does
            // not end up stuck on a value that no longer exists in the list.
            if (value is null && selectedModel is not null && Models.Contains(selectedModel))
            {
                return;
            }

            if (SetProperty(ref selectedModel, value))
            {
                RefreshReasoningEfforts();
                RefreshServiceTiers();
                UpdateComposerSuggestions(ComposerText);
                OnPropertyChanged(nameof(ComposerAdmissionReason));
                OnPropertyChanged(nameof(HasComposerAdmissionReason));
                RaiseCommandStates();
            }
        }
    }

    [DataMember]
    public ObservableCollection<string> Modes { get; } = ["Agent", "Chat"];

    [DataMember]
    public string SelectedMode
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                if (SelectedThread is { } thread)
                {
                    lock (permissionRecoveryGate)
                    {
                        Interlocked.Increment(ref selectedModeRevision);
                        permissionRecovery.SelectMode(thread.Id);
                    }

                    NotifyPermissionRecoveryChanged();
                }

                if (IsApprovalModeEnabled)
                {
                    EnsureCustomThreadConfirmation();
                }
                OnPropertyChanged(nameof(IsApprovalModeEnabled));
                OnPropertyChanged(nameof(ApprovalModeHelpText));
            }
        }
    } = "Agent";

    private readonly Lock approvalModesGate = new();
    private ObservableCollection<ApprovalModeOption> approvalModes = [];

    [DataMember]
    public ObservableCollection<ApprovalModeOption> ApprovalModes => Volatile.Read(ref approvalModes);

    // Published collections are never mutated. Remote UI receives a property change for each new snapshot.
    private void UpdateApprovalModes(Action<List<ApprovalModeOption>> update)
    {
        bool changed = false;
        lock (approvalModesGate)
        {
            ObservableCollection<ApprovalModeOption> previous = approvalModes;
            List<ApprovalModeOption> next = previous.ToList();
            update(next);
            changed = PublishApprovalModesLocked(previous, next);
        }
        if (changed)
        {
            OnPropertyChanged(nameof(ApprovalModes));
        }
    }

    private bool PublishApprovalModesLocked(ObservableCollection<ApprovalModeOption> previous, List<ApprovalModeOption> next)
    {
        bool changed = previous.Count != next.Count;
        for (int index = 0; !changed && index < next.Count; index++)
        {
            changed = !ReferenceEquals(previous[index], next[index]);
        }
        if (changed)
        {
            Volatile.Write(ref approvalModes, new ObservableCollection<ApprovalModeOption>(next));
        }
        return changed;
    }

    public ApprovalModeOption? SelectedApprovalMode
    {
        get => selectedApprovalMode;
        set
        {
            if (value is null || !IsApprovalModeEnabled)
            {
                return;
            }

            RequestApprovalMode(value);
        }
    }

    [DataMember]
    public string SelectedApprovalModeId
    {
        get => SelectedApprovalMode?.Id ?? string.Empty;
        set
        {
            // Remote UI can echo SelectedValue when ItemsSource is replaced.
            if (string.Equals(value, selectedApprovalMode?.Id, StringComparison.Ordinal))
            {
                return;
            }
            ApprovalModeOption? option = FindApprovalMode(value);
            if (option is not null && IsApprovalModeEnabled)
            {
                RequestApprovalMode(option);
            }
        }
    }

    [DataMember]
    public bool IsApprovalModeEnabled => string.Equals(SelectedMode, "Agent", StringComparison.Ordinal);

    [DataMember]
    public string ApprovalModeHelpText => !IsApprovalModeEnabled
        ? "Approval mode is unavailable in Chat mode. Chat uses a read-only sandbox without approval prompts."
        : string.Join(" ", new[] { SelectedApprovalMode?.Description ?? "Select a permission mode.", threadApprovalSelectionWarning }
            .Where(static text => !string.IsNullOrWhiteSpace(text)));

    [DataMember]
    public bool HasApprovalModeConfirmation => pendingApprovalMode is not null;

    private string approvalModeConfirmationText = string.Empty;

    [DataMember]
    public string ApprovalModeConfirmationText
    {
        get => approvalModeConfirmationText;
        private set => SetProperty(ref approvalModeConfirmationText, value);
    }

    [DataMember]
    public AsyncCommand ConfirmApprovalModeCommand { get; }

    [DataMember]
    public AsyncCommand CancelApprovalModeCommand { get; }

    [DataMember]
    public string DesiredApprovalModeText
        => pendingApprovalMode?.DisplayText ?? selectedApprovalMode?.DisplayText ?? "Selection required";

    [DataMember]
    public string EffectiveApprovalModeText
    {
        get
        {
            EffectiveApprovalState? effective;
            if (SelectedThread is { } selected)
            {
                effective = GetSelectedEffectivePermissions();
                if (effective is null
                    && string.Equals(Status.ThreadId, selected.Id, StringComparison.Ordinal)
                    && Status.EffectiveApprovalState is { ThreadId: null } displayOnlyStatus)
                {
                    effective = displayOnlyStatus;
                }

                effective ??= selected.EffectiveApprovalState;
            }
            else
            {
                effective = Status.EffectiveApprovalState;
            }

            if (effective is null)
            {
                return "Not reported by the app-server";
            }

            if (IsPermissionEvidenceUnconfirmedAfterDispatch(selectedThread?.Id ?? effective.ThreadId))
            {
                return LocalizedStrings.Get("Approval.UnconfirmedByAppServer");
            }

            if (!string.IsNullOrWhiteSpace(effective.ActivePermissionProfile))
            {
                return $"Permission profile: {ToSafeHeaderText(effective.ActivePermissionProfile)}";
            }

            return $"approval={ToSafeHeaderText(effective.ApprovalPolicy) switch { "" => "default", string value => value }}, "
                + $"reviewer={ToSafeHeaderText(effective.ApprovalsReviewer) switch { "" => "default", string value => value }}, "
                + $"sandbox={ToSafeHeaderText(effective.SandboxMode) switch { "" => "default", string value => value }}";
        }
    }

    public bool IsDegraded => Status.State == WorkerConnectionState.Degraded;

    // Bound by the composer to show the Interrupt button only while a turn is active.
    [DataMember]
    public bool IsTurnActive => Status.TurnId is not null;

    [DataMember]
    public string SendButtonText => IsGoalPrimaryMode
        ? GoalPrimaryActionText
        : IsTurnActive ? "Steer" : "Send";

    [DataMember]
    public string SendButtonGlyph => IsGoalPrimaryMode ? "\uE71A" : "\uE724";

    [DataMember]
    public string PrimaryActionHelpText => IsGoalPrimaryMode
        ? GoalPrimaryActionHelpText
        : IsTurnActive
            ? "Send a message to steer the active turn."
            : "Send a message to the conversation.";

    public AsyncCommand ConnectCommand { get; }

    [DataMember]
    public AsyncCommand RestartCommand { get; }

    [DataMember]
    public AsyncCommand NewThreadCommand { get; }

    [DataMember]
    public AsyncCommand LoadMoreCommand { get; }

    [DataMember]
    public AsyncCommand LoadOlderHistoryCommand { get; }

    [DataMember]
    public AsyncCommand JoinThreadCommand { get; }

    [DataMember]
    public AsyncCommand RefreshHistoryCommand { get; }

    [DataMember]
    public AsyncCommand MarkSelectedThreadReadCommand { get; }

    [DataMember]
    public AsyncCommand MarkSelectedThreadUnreadCommand { get; }

    [DataMember]
    public bool IsThreadReadStateAvailable => Status.Target?.ExperimentalApi == true;

    [DataMember]
    public bool ShowReadStateExperimentalNotice => !IsThreadReadStateAvailable;

    public ThreadReadStateSnapshot? SelectedThreadReadState
        => selectedThread is { } thread ? FindThreadRow(thread.Id)?.ReadState : null;

    [DataMember]
    public bool CanUpdateSelectedThreadReadState
        => IsThreadReadStateAvailable
            && selectedThread is { } thread
            && !threadReadStateUpdatesInFlight.ContainsKey(thread.Id)
            && SelectedThreadReadState is { Kind: ThreadReadStateKind.Read or ThreadReadStateKind.UnreadThreadStart or ThreadReadStateKind.UnreadTurn, Revision: { Length: > 0 } };

    [DataMember]
    public bool CanMarkSelectedThreadRead
        => CanUpdateSelectedThreadReadState
            && SelectedThreadReadState?.Kind is ThreadReadStateKind.UnreadThreadStart or ThreadReadStateKind.UnreadTurn;

    [DataMember]
    public bool CanMarkSelectedThreadUnread
        => CanUpdateSelectedThreadReadState && SelectedThreadReadState?.Kind == ThreadReadStateKind.Read;

    [DataMember]
    public bool ShowSelectedThreadReadState
        => selectedThread is not null && IsThreadReadStateAvailable;

    [DataMember]
    public string SelectedThreadReadStateText => !IsThreadReadStateAvailable
        ? settings.ExperimentalApiEnabled
            ? "Read state controls become available after reconnecting with Experimental API."
            : "Enable Experimental API and reconnect to change read state."
        : SelectedThreadReadState?.Kind switch
        {
            ThreadReadStateKind.Read => "Read",
            ThreadReadStateKind.UnreadThreadStart => "Unread from the start",
            ThreadReadStateKind.UnreadTurn => "Unread",
            ThreadReadStateKind.NotApplicable => "Read state does not apply to this conversation.",
            ThreadReadStateKind.Invalid => "Read state is invalid and cannot be changed.",
            _ => "Read state is unavailable.",
        };

    [DataMember]
    public string ThreadReadStateStatusText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public AsyncCommand RefreshAttachmentsCommand { get; }

    [DataMember]
    public bool IsThreadJoined
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyOriginBanner();
                RefreshInteractionProjection();
                OnPropertyChanged(nameof(IsHistoryOnly));
                NotifyThreadManagementCanExecuteChanged();
                NotifyInterruptibilityChanged();
                RaiseCommandStates();
            }
        }
    }

    [DataMember]
    public bool IsHistoryOnly => SelectedThread is not null && !IsThreadJoined;

    [DataMember]
    public bool HasHistoryNotice => IsHistoryOnly || IsHistoryStale || !string.IsNullOrWhiteSpace(ThreadAttachmentsStatusText);

    [DataMember]
    public bool HasHistoryStatusText => !string.IsNullOrWhiteSpace(HistoryStatusText);

    [DataMember]
    public bool IsHistoryStale
    {
        get => historyIsStale;
        private set
        {
            if (SetProperty(ref historyIsStale, value))
            {
                OnPropertyChanged(nameof(HasHistoryNotice));
                OnPropertyChanged(nameof(HistoryStatusText));
                RefreshHistoryCommand.RaiseCanExecuteChanged();
                LoadOlderHistoryCommand.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public string HistoryStatusText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasHistoryStatusText));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool CanLoadOlderHistory
    {
        get => canLoadOlderHistory;
        private set
        {
            if (SetProperty(ref canLoadOlderHistory, value))
            {
                LoadOlderHistoryCommand.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public ObservableCollection<ThreadAttachmentPresentationViewModel> ThreadAttachments => threadAttachments;

    [DataMember]
    public string ThreadAttachmentsStatusText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasHistoryNotice));
            }
        }
    } = string.Empty;

    [DataMember]
    public ObservableCollection<ThreadTurnOptionViewModel> ThreadTurns => threadTurns;

    [DataMember]
    public string HistoryTurnSummaryText => ThreadTurns.Count == 1 ? "1 turn in loaded history" : $"{ThreadTurns.Count} turns in loaded history";

    [DataMember]
    public AsyncCommand SendCommand { get; }

    // Ctrl+Enter only sends. It never triggers Goal Stop, so a keyboard send cannot stop work
    // and cannot bypass the composer lock while a Goal is active or stopping.
    [DataMember]
    public AsyncCommand SendKeyCommand { get; }

    [DataMember]
    public AsyncCommand InterruptCommand { get; }

    [DataMember]
    public AsyncCommand AccountCommand { get; }

    [DataMember]
    public AsyncCommand DismissAccountSecuritySetupCommand { get; }

    [DataMember]
    public AsyncCommand OpenAccountSecuritySetupCommand { get; }

    [DataMember]
    public AsyncCommand ToggleHistoryCommand { get; }

    [DataMember]
    public AsyncCommand CloseHistoryCommand { get; }

    [DataMember]
    public AsyncCommand ToggleUsageCommand { get; }

    [DataMember]
    public AsyncCommand CloseUsageCommand { get; }

    [DataMember]
    public AsyncCommand OpenUsageDashboardCommand { get; }

    [DataMember]
    public AsyncCommand OpenUsageHelpCommand { get; }

    [DataMember]
    public AsyncCommand AttachCommand { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Interlocked.Increment(ref usageConnectionGeneration);
        InvalidateUsage();
        connectionHealth.Clear();
        transcriptHeaderPresentation.Detach();
        recoveryCancellation?.Cancel();
        recoveryCancellation?.Dispose();
        recoveryCancellation = null;
        UnsubscribeBridge(bridge);
        workspaceSubscription?.Dispose();
        UnregisterWorkspaceAnnouncementResume();
        lock (interactionPresentationGate)
        {
            foreach (InteractionCardViewModel card in interactionCards.Values
                .Concat(questionInteractions.Values)
                .Distinct())
            {
                card.MarkResolved();
            }
        }

        lifetime.Cancel();
        CancelFileSuggestionRefresh();
        slashCommandCoordinator.CancelAll();
        DisposeDailyUse();
        (ConversationTextDocuments as IDisposable)?.Dispose();
        lifetime.Dispose();
        ValueTask bridgeDisposal = bridge.DisposeAsync();
        if (!bridgeDisposal.IsCompletedSuccessfully)
        {
            _ = ObserveBridgeDisposalAsync(bridgeDisposal);
        }
    }

    private static async Task ObserveBridgeDisposalAsync(ValueTask bridgeDisposal)
    {
        try
        {
            await bridgeDisposal.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Worker bridge disposal failed", ex);
        }
    }

    /// <summary>
    /// Interactive connect: resolves the working directory, prompting the user for one if no
    /// solution/folder is open. Used by <see cref="ConnectCommand"/> and lazily by
    /// <see cref="SendAsync"/> before the first send. Returns <see langword="true"/> if the
    /// connection reached <see cref="WorkerConnectionState.Ready"/>.
    /// </summary>
    private async Task<bool> ConnectAsync()
    {
        long revision = Interlocked.Read(ref workspaceRevision);
        bool IsCurrentWorkspace() => !WorkspaceChanging && revision == Interlocked.Read(ref workspaceRevision);
        if (!IsCurrentWorkspace())
        {
            return false;
        }

        string? workingDirectory;
        try
        {
            workingDirectory = await workspaceDirectoryResolver.ResolveAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }

        if (workingDirectory is null)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentWorkspace())
                {
                    Status = new WorkerStatus
                    {
                        State = WorkerConnectionState.Disconnected,
                        Message = "No working directory was chosen. Click Connect to choose one.",
                    };
                }
            }).ConfigureAwait(false);
            return false;
        }

        // A folder picker may outlive the workspace that opened it.
        return await profileOperationGate.ExecuteAsync(
            () => IsCurrentWorkspace()
                ? new ValueTask<bool>(ConnectWithDirectoryUnderGateAsync(workingDirectory, reloadThreads: false))
                : ValueTask.FromResult(false),
            lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Scaffolds (if needed) and connects the worker to <paramref name="workingDirectory"/>,
    /// then loads account status and threads once ready. Returns <see langword="true"/> if the
    /// connection reached <see cref="WorkerConnectionState.Ready"/>.
    /// </summary>
    private async Task<bool> ConnectWithDirectoryAsync(string workingDirectory, bool reloadThreads = false, bool profileGateHeld = false)
    {
        if (profileGateHeld)
        {
            return await ConnectWithDirectoryUnderGateAsync(workingDirectory, reloadThreads).ConfigureAwait(false);
        }

        // Keep the profile operation exclusive until the connect guard is cleared, so a queued
        // profile action never observes an in-flight connect and silently drops its dispatch.
        return await profileOperationGate.ExecuteAsync(
            () => new ValueTask<bool>(ConnectWithDirectoryUnderGateAsync(workingDirectory, reloadThreads)),
            lifetime.Token).ConfigureAwait(false);
    }

    private async Task<bool> ConnectWithDirectoryUnderGateAsync(string workingDirectory, bool reloadThreads)
    {
        // The auto-connect watcher and a user-initiated Send/Connect can both reach here; the
        // guard ensures only one connect attempt runs at a time so we never spawn two workers.
        if (Interlocked.CompareExchange(ref connecting, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            return await ConnectUnderGateAsync(workingDirectory, reloadThreads).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref connecting, 0);
        }
    }

    // Called under profileOperationGate with the connect guard held.
    private async Task<bool> ConnectUnderGateAsync(string workingDirectory, bool reloadThreads)
    {
        try
        {
            await projectScaffolder.EnsureScaffoldAsync(workingDirectory, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Project scaffolding failed; continuing with Worker connection", ex);
        }

        // Capture the target under the gate so the label names the profile the bridge
        // dispatches, even when a queued selection/save completed while we waited.
        string? targetProfileName = remoteProfiles.AppliedProfileName;
        string? targetSandboxBackendId = targetProfileName is null
            ? WindowsSandboxBackendCatalog.Find(settings.WindowsSandboxBackendId).Id
            : null;
        await OnUiAsync(() =>
        {
            SetConnectedProfileName(targetProfileName);
            SetConnectedSandboxBackend(targetSandboxBackendId);
        }).ConfigureAwait(false);
        WorkerStatus result;
        IWorkerBridge connectingBridge = bridge;
        bool workerStartFailed = false;
        try
        {
            result = await connectingBridge.ConnectAsync(workingDirectory, settings.ExperimentalApiEnabled, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Initial Worker connection failed", ex);

            // A Worker that started too slowly or lost its transport is a transient failure.
            workerStartFailed = ConnectionRecoveryCoordinator.IsTransientException(ex);
            result = new WorkerStatus
            {
                State = WorkerConnectionState.Degraded,
                Message = "Could not connect to the Codex Worker. See diagnostics.log.",

                // Keep the attempted remote target so recovery offers Reconnect, not a local
                // restart. Generation 0 marks that no Worker connection was ever confirmed.
                Target = targetProfileName is null
                    ? null
                    : new ConnectionTargetSnapshot { Kind = ConnectionTargetKind.Remote, DisplayName = targetProfileName },
            };
        }

        bool applied = false;
        await OnUiAsync(() =>
        {
            if (CanApplyStatusSnapshot(result))
            {
                Status = result;
                applied = true;
            }
        }).ConfigureAwait(false);
        if (!applied)
        {
            return false;
        }

        if (result.RequiresManagedStartupSignIn)
        {
            this.workingDirectory = workingDirectory;
        }

        if (workerStartFailed)
        {
            // Recovery validates its target against the current root, which a first start has
            // not recorded yet. The episode waits for this connect to release profileOperationGate.
            this.workingDirectory = workingDirectory;
            _ = RecoverConnectionAsync(
                connectingBridge,
                WorkerRecoveryFailureKind.PeerUnresponsive,
                firstConnectionRoot: workingDirectory);
            return false;
        }

        if (result.State == WorkerConnectionState.Ready)
        {
            this.workingDirectory = workingDirectory;
            unavailableSlashCommands.Clear();
            initialized = true;
            await RefreshReadyStateAsync(reloadThreads).ConfigureAwait(false);
        }

        return result.State == WorkerConnectionState.Ready;
    }

    private void SetConnectedProfileName(string? profileName)
    {
        if (string.Equals(connectedProfileName, profileName, StringComparison.Ordinal))
        {
            return;
        }

        connectedProfileName = profileName;
        OnPropertyChanged(nameof(ConnectionTargetText));
        OnPropertyChanged(nameof(ConnectionTargetAutomationName));
        OnPropertyChanged(nameof(ShowWindowsSandboxSetup));
        OnPropertyChanged(nameof(ShowWindowsSandboxPanel));
        OnPropertyChanged(nameof(ShowRemoteManagedPolicyPanel));
        SyncTranscriptSandboxHeaderPresence();
    }

    // Switching the connection target replaces the Worker's app-server connection, so it waits
    // until no connect, turn, or approval is in flight.
    private bool CanReconnectForProfile()
        => Volatile.Read(ref connecting) == 0
            && Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded
            && Status.TurnId is null;

    private async Task ApplyRemoteProfileAsync()
    {
        // Capture the row Apply was invoked for; the selection may change while this waits.
        RemoteProfileViewModel? invoked = remoteProfiles.SelectedProfile;
        await profileOperationGate.ExecuteAsync(async () =>
        {
            if (!remoteProfiles.TryGetApplicableProfile(invoked, out string profileName, out string error))
            {
                remoteProfiles.ReportStatus(error);
                return;
            }

            // Persist that same profile under the gate so the bridge connects to it, not to a
            // selection still queued behind this operation.
            remoteProfiles.PersistAppliedSelectionUnderGate(invoked!);

            await ReconnectForProfileAsync($"Connected with remote profile '{profileName}'.").ConfigureAwait(false);
        }, lifetime.Token).ConfigureAwait(false);
    }

    private async Task UseLocalAppServerAsync()
    {
        await profileOperationGate.ExecuteAsync(async () =>
        {
            // Persist the local selection before the Worker bridge reads settings for connect.
            remoteProfiles.ClearSelectionUnderGate();
            await ReconnectForProfileAsync("Connected to the local codex app-server.").ConfigureAwait(false);
        }, lifetime.Token).ConfigureAwait(false);
    }

    private async Task RetrySavedProfileConnectAsync()
    {
        await profileOperationGate.ExecuteAsync(async () =>
        {
            await ReconnectForProfileAsync("Connected with the saved remote profile.").ConfigureAwait(false);
        }, lifetime.Token).ConfigureAwait(false);
    }

    private async Task ReconnectForProfileAsync(string successText)
    {
        string? directory = workingDirectory;
        if (directory is null)
        {
            try
            {
                directory = await workspaceDirectoryResolver.ResolveAsync(lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
        }

        if (directory is null)
        {
            remoteProfiles.ReportStatus("Open a solution or folder, then connect again.");
            return;
        }

        IReadOnlyList<SlashCommandInvocation> canceled = slashCommandCoordinator.CancelAll();
        if (canceled.Count > 0)
        {
            await ShowSlashStatusAsync(
                $"Canceled {canceled.Count} queued slash commands because the connection target changed.").ConfigureAwait(false);
        }

        bool connected = await ConnectWithDirectoryAsync(directory, reloadThreads: true, profileGateHeld: true).ConfigureAwait(false);
        remoteProfiles.ReportStatus(connected
            ? successText
            : $"Could not connect: {markdown.ToSafeText(Status.Message).Trim()}");
    }

    private async Task RestartAsync()
    {
        if (IsRemoteTarget)
        {
            if (Status.Target!.Generation == 0)
            {
                // The Worker never confirmed this remote connection, so there is no generation
                // snapshot to reconnect; rerun the full saved-profile connect instead.
                await RetrySavedProfileConnectAsync().ConfigureAwait(false);
                return;
            }

            await ReconnectRemoteAsync().ConfigureAwait(false);
            return;
        }

        IReadOnlyList<SlashCommandInvocation> canceled = slashCommandCoordinator.CancelAll();
        if (canceled.Count > 0)
        {
            await ShowSlashStatusAsync(
                $"Canceled {canceled.Count} queued slash commands because the worker is restarting.").ConfigureAwait(false);
        }

        WindowsSandboxBackendOption sandboxBackend = WindowsSandboxBackendCatalog.Find(settings.WindowsSandboxBackendId);
        await OnUiAsync(() => SetConnectedSandboxBackend(sandboxBackend.Id)).ConfigureAwait(false);
        WorkerStatus result = await bridge.RestartAsync(
            new LocalRestartRequest { WindowsSandboxBackend = sandboxBackend.Preference },
            lifetime.Token).ConfigureAwait(false);
        bool applied = false;
        await OnUiAsync(() =>
        {
            if (CanApplyStatusSnapshot(result))
            {
                Status = result;
                applied = true;
            }
        }).ConfigureAwait(false);
        if (applied && result.State == WorkerConnectionState.Ready)
        {
            unavailableSlashCommands.Clear();
            await RefreshReadyStateAsync(reloadThreads: true).ConfigureAwait(false);
        }
    }

    // Explicit remote reconnect: reload saved settings and require that the applied profile is
    // still saved, enabled, unedited, and unchanged before the Worker reads the token again.
    private async Task ReconnectRemoteAsync()
    {
        await profileOperationGate.ExecuteAsync(async () =>
        {
            ConnectionTargetSnapshot? appliedTarget = Status.Target;
            if (!TryCreateReconnectRequest(appliedTarget, out RemoteReconnectRequest? request, out ConnectionOperationRejectionReason reason))
            {
                await ShowConnectionNoticeAsync(DescribeRejection(reason)).ConfigureAwait(false);
                return;
            }

            // Share the connect guard so an auto or lazy connect cannot overlap this reconnect.
            if (Interlocked.CompareExchange(ref connecting, 1, 0) != 0)
            {
                return;
            }

            IReadOnlyList<SlashCommandInvocation> canceled = slashCommandCoordinator.CancelAll();
            if (canceled.Count > 0)
            {
                await ShowSlashStatusAsync(
                    $"Canceled {canceled.Count} queued slash commands because the remote connection is reconnecting.").ConfigureAwait(false);
            }

            WorkerStatus result;
            try
            {
                result = await bridge.ReconnectAsync(request!, lifetime.Token).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == WorkerErrorCodes.ConnectionOperationRejected)
            {
                await ShowConnectionNoticeAsync(DescribeRejection(ParseRejection(ex))).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                Interlocked.Exchange(ref connecting, 0);
            }

            bool statusApplied = false;
            await OnUiAsync(() =>
            {
                if (CanApplyStatusSnapshot(result))
                {
                    Status = result;
                    statusApplied = true;
                }
            }).ConfigureAwait(false);
            if (statusApplied && result.State == WorkerConnectionState.Ready)
            {
                unavailableSlashCommands.Clear();
                await RefreshReadyStateAsync(reloadThreads: true).ConfigureAwait(false);
            }
        }, lifetime.Token).ConfigureAwait(false);
    }

    // Called under profileOperationGate. Never reads a token file.
    private bool TryCreateReconnectRequest(
        ConnectionTargetSnapshot? applied,
        out RemoteReconnectRequest? request,
        out ConnectionOperationRejectionReason reason)
    {
        request = null;
        reason = ConnectionOperationRejectionReason.RemoteConnectionRequired;
        if (applied is not { Kind: ConnectionTargetKind.Remote } || string.IsNullOrEmpty(applied.DisplayName))
        {
            return false;
        }

        RemoteConnectionProfile? saved = settingsStore.Load().RemoteProfiles
            .FirstOrDefault(profile => profile is not null && string.Equals(profile.Name, applied.DisplayName, StringComparison.Ordinal));
        if (saved is null || !saved.Enabled)
        {
            reason = ConnectionOperationRejectionReason.ProfileUnavailable;
            return false;
        }

        if (remoteProfiles.FindByPersistedName(saved.Name)?.HasUnsavedChanges == true
            || !string.Equals(saved.ComputeFingerprint(), applied.Fingerprint, StringComparison.Ordinal))
        {
            reason = ConnectionOperationRejectionReason.ProfileChanged;
            return false;
        }

        request = new RemoteReconnectRequest
        {
            ProfileName = saved.Name,
            Fingerprint = applied.Fingerprint!,
            ExpectedGeneration = applied.Generation,
        };
        return true;
    }

    internal static ConnectionOperationRejectionReason ParseRejection(StreamJsonRpc.RemoteInvocationException exception)
    {
        string? data = exception.ErrorData?.ToString() ?? exception.Message;
        return Enum.TryParse(data?.Trim('"'), out ConnectionOperationRejectionReason reason)
            ? reason
            : Enum.TryParse(exception.Message, out reason) ? reason : ConnectionOperationRejectionReason.StaleGeneration;
    }

    internal static string DescribeRejection(ConnectionOperationRejectionReason reason) => reason switch
    {
        ConnectionOperationRejectionReason.LocalProcessRequired
            => "Restart applies only to the local app-server. Use Reconnect remote app-server for a remote profile.",
        ConnectionOperationRejectionReason.RemoteConnectionRequired
            => "Reconnect applies only to a remote profile. Use Restart local app-server instead.",
        ConnectionOperationRejectionReason.ProfileUnavailable
            => "The applied remote profile is no longer saved and enabled. Apply a saved profile or use the local app-server.",
        ConnectionOperationRejectionReason.ProfileChanged
            => "The applied remote profile has unsaved or saved changes. Save it and connect with it again, or use the local app-server.",
        _ => "The connection changed before the request ran. Check the connection status and try again.",
    };

    private Task ShowConnectionNoticeAsync(string message)
        => OnUiAsync(() =>
        {
            string safeMessage = markdown.ToSafeText(message).Trim();
            remoteProfiles.ReportStatus(safeMessage);
            Items.Add(new ChatItemViewModel("Status", safeMessage, ConversationEventKind.ItemCompleted));
        });

    private void ObserveHealthProfile(RemoteProfileViewModel? profile)
    {
        if (observedHealthProfile is not null)
        {
            observedHealthProfile.PropertyChanged -= OnHealthProfileChanged;
        }

        observedHealthProfile = profile;
        if (profile is not null)
        {
            profile.PropertyChanged += OnHealthProfileChanged;
        }

        CheckProfileHealthCommand.RaiseCanExecuteChanged();
    }

    private void OnHealthProfileChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Editing the checked profile's metadata invalidates any shown or in-flight result, so a
        // late completion for the previously saved endpoint is discarded.
        if (e.PropertyName is nameof(RemoteProfileViewModel.Name)
            or nameof(RemoteProfileViewModel.Endpoint)
            or nameof(RemoteProfileViewModel.TokenFilePath)
            or nameof(RemoteProfileViewModel.LocalRoot)
            or nameof(RemoteProfileViewModel.ServerRoot)
            or nameof(RemoteProfileViewModel.IsEnabled))
        {
            connectionHealth.Clear();
        }

        CheckProfileHealthCommand.RaiseCanExecuteChanged();
    }

    // Health diagnosis targets only a saved, enabled profile without pending edits whose saved
    // endpoint passes the shared policy. It is independent of the active connection.
    private bool CanCheckProfileHealth()
    {
        RemoteConnectionProfile? saved = remoteProfiles.SelectedProfile?.PersistedProfile;
        return saved is not null
            && saved.Enabled
            && remoteProfiles.SelectedProfile!.HasUnsavedChanges == false
            && RemoteEndpointPolicy.Validate(saved.Endpoint).IsValid
            && !connectionHealth.IsChecking;
    }

    private async Task CheckProfileHealthAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        RemoteProfileViewModel? row = remoteProfiles.SelectedProfile;
        RemoteConnectionProfile? saved = row?.PersistedProfile;
        if (row is null || saved is null || !CanCheckProfileHealth())
        {
            return;
        }

        long token = connectionHealth.Begin(saved.Name, saved.ComputeFingerprint());
        CheckProfileHealthCommand.RaiseCanExecuteChanged();
        try
        {
            ConnectionDiagnosticsResult result = await bridge.DiagnoseConnectionAsync(
                new ConnectionDiagnosticsRequest { ProfileName = saved.Name, Endpoint = saved.Endpoint },
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    connectionHealth.Complete(token, result, Status, StatusStateText);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Connection health check failed", ex);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    connectionHealth.Fail(token, "The health check could not run because the Codex Worker is unavailable.");
                }
            })
                .ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(CheckProfileHealthCommand.RaiseCanExecuteChanged).ConfigureAwait(false);
        }
    }

    internal async Task RefreshReadyStateAsync(bool reloadThreads)
    {
        _ = RefreshThreadListScopesAsync();
        await RefreshReadyCatalogsAsync(reloadThreads).ConfigureAwait(false);
    }

    private async Task<bool> RefreshReadyCatalogsAsync(bool? reloadThreads = null)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long accountStatusRevision = Interlocked.Read(ref accountStatusUpdateRevision);
        AccountStatus accountStatus;
        Interlocked.Increment(ref catalogAccountReadPendingCount);
        try
        {
            accountStatus = await bridge.GetAccountStatusAsync(lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref catalogAccountReadPendingCount);
        }

        if (!IsCurrentOwner(owner))
        {
            return false;
        }

        ExtensionDiagnostics.Write($"Account status received state={accountStatus.State} plan={accountStatus.PlanType ?? "none"}");

        // Model discovery must not wait on Remote UI account synchronization. Account updates
        // raise several cross-process property and command notifications, and a delayed VS-side
        // subscriber previously kept the picker on its built-in fallback entries indefinitely.
        await PopulateModelsAsync().ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return false;
        }

        await PopulatePermissionProfilesAsync().ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return false;
        }

        bool isSignedIn = false;
        bool deferHistoryUntilAccountResolved = false;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                UpdateAccountIfRevision(accountStatus, accountStatusRevision);
                isSignedIn = IsUsageAvailable;
                deferHistoryUntilAccountResolved = ShouldDeferReadyHistoryRefresh(reloadThreads);
            }
        }).ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return false;
        }

        // Recovery synchronizes its own first page. Normal Ready can overlap the
        // authenticated list request with usage without delaying an open History panel.
        Task history = deferHistoryUntilAccountResolved ? Task.CompletedTask : reloadThreads switch
        {
            true => ReloadThreadsAsync(),
            false => LoadMoreAsync(),
            null => Task.CompletedTask,
        };
        Task usage = isSignedIn ? RefreshUsageAsync(force: false) : Task.CompletedTask;
        await Task.WhenAll(history, usage).ConfigureAwait(false);
        return IsCurrentOwner(owner);
    }

    private async Task NewThreadAsync()
    {
        await CreateThreadAsync().ConfigureAwait(false);
    }

    private sealed record CreatedThreadApprovalContext(OwnerSnapshot Owner, string ThreadId, long Generation, long Revision);

    private async Task<CreatedThreadApprovalContext?> CreateThreadAsync(
        ApprovalModeOption? confirmedCustom = null,
        ThreadApprovalConfirmationFence? expectedConfirmation = null,
        Action<string>? onThreadCreated = null)
    {
        // New conversations omit the provider so the app-server uses its effective Codex configuration.
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        IWorkerBridge sourceBridge = bridge;
        bool IsSameWorkspace() => !WorkspaceChanging && ReferenceEquals(sourceBridge, bridge);
        long sourceGeneration;
        long sourceUserApprovalSelectionRevision;
        string? sourceThreadId;
        lock (threadApprovalSelectionGate)
        {
            sourceGeneration = Interlocked.Read(ref selectedThreadGeneration);
            sourceUserApprovalSelectionRevision = userThreadApprovalSelectionRevision;
            sourceThreadId = SelectedThread?.Id;
        }
        bool adopted = false;
        Task bindingOperation = Task.CompletedTask;
        long adoptedGeneration = 0;
        long adoptedApprovalRevision = 0;
        ModelProviderInfo? defaultProvider = ModelProviders.FirstOrDefault(static provider => provider.IsDefault);
        string? defaultProviderId = defaultProvider?.Id;
        string? defaultProviderName = defaultProvider?.Name;
        ThreadSummary? thread = null;
        StreamJsonRpc.RemoteInvocationException? providerStartFailure = null;
        bool started = await RunTrackedMutationAsync("New conversation", owner, async () =>
        {
            try
            {
                if (!IsSameWorkspace())
                {
                    return;
                }

                thread = await sourceBridge.StartThreadAsync(
                    StampOwner(new StartThreadRequest(), owner),
                    lifetime.Token).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteInvocationException exception) when (exception.ErrorCode == WorkerErrorCodes.UpstreamOperationFailed)
            {
                providerStartFailure = exception;
                throw;
            }
        }, exception => exception is StreamJsonRpc.RemoteInvocationException { ErrorCode: WorkerErrorCodes.UpstreamOperationFailed }
            && GetProviderErrorCode(exception) is not null)
            .ConfigureAwait(false);
        if (!IsSameWorkspace())
        {
            return null;
        }

        if (!started || thread is null)
        {
            if (providerStartFailure is not null && GetProviderErrorCode(providerStartFailure) is not null)
            {
                await OnUiAsync(() =>
                {
                    if (IsCurrentOwner(owner))
                    {
                        SetModelProviderStatus(DescribeModelProviderFailure(providerStartFailure));
                    }
                else
                {
                    Interlocked.Increment(ref selectedModeRevision);
                }
                }).ConfigureAwait(false);
            }

            return null;
        }

        // Preserve the exact server-created id even if adoption fails because selection changed.
        onThreadCreated?.Invoke(thread.Id);

        await OnUiAsync(() =>
        {
            lock (threadApprovalSelectionGate)
            {
                if (!IsSameWorkspace() || !IsCurrentOwner(owner))
                {
                    return;
                }

                RememberOrigin(thread.Id);
                if (IsInHistoryScope(thread))
                {
                    Threads.Insert(0, thread);
                }
                cleanApprovalThreads.Add(thread.Id);
                if (sourceGeneration != Interlocked.Read(ref selectedThreadGeneration)
                    || !string.Equals(sourceThreadId, SelectedThread?.Id, StringComparison.Ordinal)
                    || sourceUserApprovalSelectionRevision != userThreadApprovalSelectionRevision
                    || (expectedConfirmation is not null
                        && (!ReferenceEquals(expectedConfirmation, threadApprovalConfirmationFence)
                            || !IsThreadApprovalConfirmationCurrent())))
                {
                    return;
                }
                if (sourceThreadId is null)
                {
                    RemovePlanImplementationOffers(owner, string.Empty);
                }

                // The threadless Plan selection moves to the conversation created from it.
                if (selectedThread is null && unassignedPlanModeEnabled)
                {
                    planModeThreads.Add(thread.Id);
                    unassignedPlanModeEnabled = false;
                }

                RememberCreatedThreadProviderFallback(thread, defaultProviderId, defaultProviderName);

                ResetTranscriptSearchForThreadChange();
                string? previousProviderId = CurrentModelProviderId;
                CancellationTokenSource? previousWorktreeRequest;
                lock (worktreeChangesRequestGate)
                {
                    lock (usageScopeGate)
                    {
                        lock (threadHistoryStateGate)
                        {
                            selectedThread = thread;
                            selectedThreadGeneration++;
                        }

                        InvalidateUsageForSelectionCore();
                    }

                    previousWorktreeRequest = InvalidateWorktreeChangesForThreadChangeCore();
                }

                CancelWorktreeChangesRequest(previousWorktreeRequest);
                AssignUnownedServerInteractionsToThread(thread.Id);
                RefreshInteractionProjection();
                OnSelectedThreadProviderChanged(previousProviderId);
                if (IsWorktreeChangesOpen)
                {
                    _ = RefreshWorktreeChangesAsync();
                }
                OnPropertyChanged(nameof(PlanModeEnabled));
                OnGoalThreadChanged(thread.Id);
                SetOriginConfirmation(null);
                IsThreadJoined = true;
                NotifyOriginBanner();
                OnPropertyChanged(nameof(SelectedThread));
                OnPropertyChanged(nameof(ShowHistoryDetails));
                NotifyModelProviderPresentationChanged();
                ThreadReadStateStatusText = string.Empty;
                NotifySelectedThreadReadStateChanged();
                OnPropertyChanged(nameof(IsHistoryOnly));
                OnPropertyChanged(nameof(EffectiveApprovalModeText));
                string? boundMode = confirmedCustom?.Id ?? (sourceThreadId is null ? threadlessApprovalSelection : null);
                bool bindFull = boundMode == ApprovalModeCatalog.FullAccessId
                    && confirmedFullApprovalThreads.Contains(string.Empty);
                if (sourceThreadId is null)
                {
                    confirmedFullApprovalThreads.Remove(string.Empty);
                    lastNonFullThreadApprovalSelections.Remove(string.Empty);
                    threadlessApprovalSelection = null;
                }
                ResetSelectedHistoryState(thread);
                RefreshThreadApprovalSelection(boundMode, bindFull, isNewThread: true);
                adoptedGeneration = Interlocked.Read(ref selectedThreadGeneration);
                adoptedApprovalRevision = threadApprovalSelectionRevision;
                if (boundMode is not null)
                {
                    lock (threadApprovalOperationGate)
                    {
                        bindingOperation = threadApprovalOperationTail;
                    }
                }
                adopted = true;
            }
        }).ConfigureAwait(false);

        if (adopted)
        {
#pragma warning disable VSTHRD003 // This is the captured ordered selection operation.
            await bindingOperation.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            await RefreshThreadReadStateAfterLifecycleAsync(thread.Id, owner).ConfigureAwait(false);
            CreatedThreadApprovalContext? result = null;
            await OnUiAsync(() => result = ResolveCreatedThreadApprovalContext(
                new CreatedThreadApprovalContext(owner, thread.Id, adoptedGeneration, adoptedApprovalRevision))).ConfigureAwait(false);
            return result;
        }
        return null;
    }

    private bool CanJoinSelectedThread()
    {
        if (WorkspaceChanging || HasOriginConfirmation || SelectedThread is not { } thread || IsThreadJoined || IsRecovering)
        {
            return false;
        }

        // A pending request can keep the active conversation busy until the user rejoins it.
        bool sameThread = string.Equals(Status.ThreadId, thread.Id, StringComparison.Ordinal);
        return Status.State switch
        {
            WorkerConnectionState.Ready => Status.TurnId is null || sameThread,
            WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval => sameThread,
            _ => false,
        };
    }

    private async Task JoinSelectedThreadAsync()
    {
        long selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
        ThreadSummary? thread = SelectedThread;
        if (thread is null || !CanJoinSelectedThread())
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long revision = Interlocked.Read(ref workspaceRevision);
        if (!await VerifyWorkspaceForSendAsync().ConfigureAwait(false)
            || !IsCurrentJoin(owner, selectionGeneration, revision, thread.Id) || !CanJoinSelectedThread())
        {
            return;
        }

        if (CurrentOriginContext is { } current && MismatchedOrigin(thread) is { } origin)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentJoin(owner, selectionGeneration, revision, thread.Id) && CanJoinSelectedThread())
                {
                    SetOriginConfirmation(new OriginConfirmation(Guid.NewGuid().ToString("N"), owner,
                        revision, selectionGeneration, thread.Id, OriginIdentity, SafeMarkdownService.ToSafeLiteralText(current), origin));
                }
            }).ConfigureAwait(false);
            return;
        }

        await ResumeSelectedThreadAsync(thread, owner, selectionGeneration, revision).ConfigureAwait(false);
    }

    private async Task ResumeSelectedThreadAsync(
        ThreadSummary thread, OwnerSnapshot owner, long selectionGeneration, long revision, string? confirmedOrigin = null)
    {
        bool StillSelected() => IsCurrentJoin(owner, selectionGeneration, revision, thread.Id)
            && confirmedOrigin == MismatchedOrigin(thread);
        IWorkerBridge source = bridge;
        long resumeDispatchSequence = CapturePermissionEvidenceResumeFence(thread.Id);
        ThreadSummary? resumed = null;
        Exception? resumeRejection = null;
        bool joined = await RunTrackedMutationAsync("Join conversation", owner, async () =>
        {
            try
            {
                if (!StillSelected() || !CanJoinSelectedThread())
                {
                    return;
                }
                resumed = await source.ResumeThreadAsync(
                    StampOwner(new ResumeThreadRequest
                    {
                        ThreadId = thread.Id,
                        ModelProviderId = thread.ModelProviderId,
                        UserConfirmed = true,
                    }, owner),
                    lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A closed connection or a timeout fails the resume as much as an RPC error does.
                resumeRejection = ex;
                throw;
            }
        }).ConfigureAwait(false);
        if (!StillSelected())
        {
            return;
        }
        if (!joined && resumeRejection is not null)
        {
            string? providerErrorCode = GetProviderErrorCode(resumeRejection);
            string recoveryText = DescribeResumeFailure(resumeRejection);
            // The history row is kept and the resume is not retried automatically.
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && selectionGeneration == Interlocked.Read(ref selectedThreadGeneration))
                {
                    if (providerErrorCode is not null
                        && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                    {
                        providerRejectedThreadId = thread.Id;
                    }
                    HistoryStatusText = recoveryText;
                    NotifyInterruptibilityChanged();
                    RaiseCommandStates();
                }
            }).ConfigureAwait(false);
            if (providerErrorCode is not null && selectionGeneration == Interlocked.Read(ref selectedThreadGeneration))
            {
                await ReadSelectedThreadHistoryAsync(thread, recoveryText).ConfigureAwait(false);
            }
            return;
        }

        if (!joined || resumed is null || resumed.Id != thread.Id || !StillSelected())
        {
            return;
        }

        await OnUiAsync(() =>
        {
            if (!StillSelected())
            {
                return;
            }

            ApplyPermissionEvidence(thread, resumed.EffectiveApprovalState, isResume: true, resumeDispatchSequence);

            providerRejectedThreadId = null;

            string? settingsNotice = null;
            if (resumed.HasAuthoritativeTurnSettings)
            {
                // 0.164.0+ returns the thread's saved settings: nulls are meaningful values.
                thread.EffectiveReasoningEffort = resumed.EffectiveReasoningEffort;
                thread.EffectiveServiceTier = resumed.EffectiveServiceTier;
                thread.EffectiveModelId = resumed.EffectiveModelId;
                settingsNotice = ApplyResumedTurnSettings(resumed);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(resumed.EffectiveReasoningEffort))
                {
                    thread.EffectiveReasoningEffort = resumed.EffectiveReasoningEffort;
                }
                if (!string.IsNullOrWhiteSpace(resumed.EffectiveServiceTier))
                {
                    thread.EffectiveServiceTier = resumed.EffectiveServiceTier;
                }
            }

            IsThreadJoined = true;
            _ = LoadSelectedThreadGoalAsync(thread.Id);
            OnPropertyChanged(nameof(EffectiveApprovalModeText));
            HistoryStatusText = settingsNotice is null
                ? "Conversation joined. Sending and turn controls are enabled."
                : $"Conversation joined. Sending and turn controls are enabled. {settingsNotice}";
        }).ConfigureAwait(false);

        if (!StillSelected() || !IsThreadJoined)
        {
            return;
        }

        await RefreshThreadReadStateAfterLifecycleAsync(thread.Id, owner).ConfigureAwait(false);
        if (!StillSelected() || !IsThreadJoined)
        {
            return;
        }
        if (IsPermissionRecoveryHeld(thread.Id))
        {
            await ReadSelectedThreadHistoryAsync(thread, "Conversation history reconciled.", replaceTranscript: true, ownerFence: owner).ConfigureAwait(false);
            await OnUiAsync(() => ReconcilePermissionRecovery(thread.Id, owner)).ConfigureAwait(false);
        }
        await DrainSlashQueuesAsync(thread.Id).ConfigureAwait(false);
    }

    private async Task ReadSelectedThreadHistoryAsync(
        ThreadSummary thread,
        string? completionStatusText = null,
        bool replaceTranscript = false,
        OwnerSnapshot? ownerFence = null)
    {
        OwnerSnapshot owner = ownerFence ?? CaptureOwnerSnapshot();
        if (!IsCurrentOwner(owner))
        {
            return;
        }

        long selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);

        // A watermark, not a reservation: the row keeps its last known state while this read is
        // pending, and a newer notification or list snapshot still wins over this response.
        long readStateSequence = GetThreadReadStateSequence(thread.Id);
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner)
                && selectedThreadGeneration == selectionGeneration
                && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
            {
                isHistoryLoading = true;
                RaiseCommandStates();
            }
        }).ConfigureAwait(false);
        try
        {
            ThreadReadResult read = await bridge.ReadThreadAsync(
                StampOwner(new ReadThreadRequest { ThreadId = thread.Id }, owner), lifetime.Token).ConfigureAwait(false);
            ThreadTurnsPage turns = await bridge.ListThreadTurnsAsync(
                StampOwner(new ListThreadTurnsRequest { ThreadId = thread.Id, Limit = 50 }, owner), lifetime.Token).ConfigureAwait(false);
            ThreadItemsPage items = await bridge.ListThreadItemsAsync(
                StampOwner(new ListThreadItemsRequest { ThreadId = thread.Id, Limit = 100 }, owner), lifetime.Token).ConfigureAwait(false);
            (List<ThreadAttachmentMetadata> attachments, bool truncated) = await ListAllAttachmentMetadataAsync(thread.Id, owner, lifetime.Token).ConfigureAwait(false);

            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner)
                    || selectedThreadGeneration != selectionGeneration
                    || !string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                {
                    return;
                }

                if (!MatchesOwner(read, owner) || !MatchesOwner(turns, owner) || !MatchesOwner(items, owner))
                {
                    MarkHistoryStale("History changed while it was loading. Refresh before relying on this transcript.");
                    return;
                }

                if (replaceTranscript)
                {
                    ResetSelectedHistoryState(thread);
                }

                thread.Name = string.IsNullOrWhiteSpace(read.Thread.Name) ? thread.Name : read.Thread.Name;
                thread.Preview = string.IsNullOrWhiteSpace(read.Thread.Preview) ? thread.Preview : read.Thread.Preview;
                // A partial history read must not erase the list's cross-folder warning.
                if (!string.IsNullOrWhiteSpace(read.Thread.Cwd) && thread.Cwd != read.Thread.Cwd)
                {
                    thread.Cwd = read.Thread.Cwd;
                    if (originConfirmation is { } prompt && prompt.Origin != MismatchedOrigin(thread))
                    {
                        SetOriginConfirmation(null);
                    }
                    if (IsThreadJoined)
                    {
                        NotifyOriginBanner();
                    }
                }
                thread.UpdatedAt = read.Thread.UpdatedAt;
                lock (threadHistoryStateGate)
                {
                    FindThreadRow(thread.Id)?.UpdateThread(thread);
                    if (GetThreadReadStateSequence(thread.Id) == readStateSequence)
                    {
                        AdvanceThreadReadStateSequence(thread.Id);
                        ApplyThreadReadState(thread.Id, IsThreadReadStateAvailable ? read.ReadState : null);
                    }
                }
                threadTurnsCursor = turns.NextCursor;
                threadItemsCursor = items.NextCursor is null ? null : new ThreadItemCursor { Kind = ThreadItemCursorKind.Opaque, Value = items.NextCursor };
                foreach (ThreadHistoryItem item in items.Items.Reverse())
                {
                    MergeHistoryItem(thread.Id, item, owner, prepend: false);
                }

                MergeThreadTurns(thread.Id, turns.Turns.Reverse(), owner, prepend: false);

                foreach (ThreadAttachmentMetadata attachment in attachments)
                {
                    MergeAttachment(attachment);
                }

                ThreadAttachmentsStatusText = truncated
                    ? "Showing the first 100 attachment records; the bounded metadata view has more entries."
                    : string.Empty;

                CanLoadOlderHistory = threadItemsCursor is not null || threadTurnsCursor is not null;
                isHistoryLoading = false;
                RaiseCommandStates();
                HistoryStatusText = IsHistoryStale
                    ? "History synchronization was incomplete. Refresh to load a consistent transcript."
                    : completionStatusText ?? "Read-only history. Join explicitly before sending or controlling this conversation.";
                RefreshAttachmentsCommand.RaiseCanExecuteChanged();
                DrainPendingHistoryEvents(owner, thread.Id);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Could not load read-only thread history", ex);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner)
                    && selectedThreadGeneration == selectionGeneration
                    && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                {
                    MarkHistoryStale("History could not be loaded completely. Refresh to try again.");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner)
                    && selectedThreadGeneration == selectionGeneration
                    && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                {
                    isHistoryLoading = false;
                    RaiseCommandStates();
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task LoadOlderHistoryAsync()
    {
        ThreadSummary? thread = SelectedThread;
        ThreadItemCursor? cursor = threadItemsCursor;
        string? turnsCursor = threadTurnsCursor;
        if (thread is null || (cursor is null && turnsCursor is null) || IsHistoryStale || isHistoryLoading)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        await OnUiAsync(() =>
        {
            isHistoryLoading = true;
            RaiseCommandStates();
        }).ConfigureAwait(false);
        try
        {
            ThreadItemsPage? page = cursor is null ? null : await bridge.ListThreadItemsAsync(
                StampOwner(new ListThreadItemsRequest { ThreadId = thread.Id, Cursor = cursor, Limit = 100 }, owner), lifetime.Token).ConfigureAwait(false);
            ThreadTurnsPage? turns = turnsCursor is null ? null : await bridge.ListThreadTurnsAsync(
                StampOwner(new ListThreadTurnsRequest { ThreadId = thread.Id, Cursor = turnsCursor, Limit = 50 }, owner), lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner) || SelectedThread?.Id != thread.Id)
                {
                    return;
                }

                if ((page is not null && !MatchesOwner(page, owner)) || (turns is not null && !MatchesOwner(turns, owner)))
                {
                    MarkHistoryStale("History changed while paging. Refresh before relying on this transcript.");
                    return;
                }

                foreach (ThreadHistoryItem item in page?.Items ?? Array.Empty<ThreadHistoryItem>())
                {
                    MergeHistoryItem(thread.Id, item, owner, prepend: true);
                }

                MergeThreadTurns(thread.Id, turns?.Turns ?? Array.Empty<ThreadTurnSummary>(), owner, prepend: true);

                threadItemsCursor = page?.NextCursor is null ? null : new ThreadItemCursor { Kind = ThreadItemCursorKind.Opaque, Value = page.NextCursor };
                threadTurnsCursor = turns?.NextCursor;
                CanLoadOlderHistory = threadItemsCursor is not null || threadTurnsCursor is not null;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ExtensionDiagnostics.Write("Could not load an older history page", ex);
            await OnUiAsync(() => MarkHistoryStale("History paging failed. Refresh to load a consistent transcript.")).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                isHistoryLoading = false;
                RaiseCommandStates();
                if (IsCurrentOwner(owner) && SelectedThread?.Id == thread.Id)
                {
                    DrainPendingHistoryEvents(owner, thread.Id);
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task RefreshSelectedHistoryAsync()
    {
        ThreadSummary? thread = SelectedThread;
        if (thread is null || Status.State != WorkerConnectionState.Ready || isHistoryLoading)
        {
            return;
        }

        Items.Clear();
        historyItemKeys.Clear();
        historyBytes = 0;
        pendingHistoryEvents.Clear();
        bufferedEventCount = 0;
        bufferedEventBytes = 0;
        threadItemsCursor = null;
        threadTurnsCursor = null;
        ThreadAttachments.Clear();
        ThreadAttachmentsStatusText = string.Empty;
        ThreadTurns.Clear();
        IsHistoryStale = false;
        HistoryStatusText = "Refreshing read-only history…";
        await ReadSelectedThreadHistoryAsync(thread).ConfigureAwait(false);
    }

    private static bool MatchesOwner(WorkerGenerationResult result, OwnerSnapshot owner)
        => result.OwnerGeneration == owner.OwnerGeneration
            && result.ConnectionGeneration == owner.ConnectionGeneration
            && string.Equals(result.StatePartitionFingerprint, owner.StatePartitionFingerprint, StringComparison.Ordinal);

    private void MergeHistoryItem(string threadId, ThreadHistoryItem historyItem, OwnerSnapshot owner, bool prepend)
    {
        string key = string.Concat(owner.StatePartitionFingerprint, ":", owner.OwnerGeneration, ":", owner.ConnectionGeneration, ":", threadId, ":", historyItem.TurnId, ":", historyItem.Id);
        ChatItemViewModel? existingItem = Items.LastOrDefault(item => string.Equals(item.HistoryKey, key, StringComparison.Ordinal)
            || (string.Equals(item.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(item.TurnId, historyItem.TurnId, StringComparison.Ordinal)
                && string.Equals(item.ItemId, historyItem.Id, StringComparison.Ordinal)
                && item.OwnerGeneration == owner.OwnerGeneration
                && item.ConnectionGeneration == owner.ConnectionGeneration));
        if (historyItem.IsActiveMcpToolCall && existingItem?.IsHistoryCompleted == true)
        {
            return;
        }

        if (historyItem.ErrorReason is null && historyItem.Plan is null
            && historyItem.PromptKind == ThreadHistoryPromptKind.None
            && IsFallbackOnly(historyItem.Parts, historyItem.Text)
            && !(historyItem.Type == "mcpToolCall"
                && !historyItem.IsActiveMcpToolCall
                && historyItem.Parts.FirstOrDefault(static part => part.Kind == ArtifactPartKind.Fallback)?.Text is { Length: > 0 })
            && (historyItem.Type != "agentMessage"
                || (historyItem.AgentMessageDisplayDecision is null or { Mode: AgentMessageDisplayMode.Show }
                    && GetRestrictedAgentDisplayDecision(owner, threadId, historyItem.TurnId, historyItem.Id) is null)))
        {
            // Do not reserve the key for a placeholder. A later page may supply real content.
            if (existingItem is not null)
            {
                existingItem.ApplyTiming(historyItem.StartedAtMs, historyItem.CompletedAtMs);
                CompleteFallbackItem(existingItem, key);
            }

            return;
        }

        if (!historyItemKeys.Add(key))
        {
            AgentMessageDisplayDecision? decision = existingItem is null
                ? null
                : ResolveHistoryAgentMessageDisplayDecision(existingItem, historyItem, owner, threadId);
            bool incomingRestriction = historyItem.Type == "agentMessage"
                && decision is { Mode: not AgentMessageDisplayMode.Show };
            if (existingItem is not null && (!existingItem.IsHistoryCompleted || incomingRestriction))
            {
                SetHistoryTranscriptText(existingItem, historyItem, decision);
                existingItem.AgentDisplayDecision = decision;
                existingItem.UsesBufferedAgentMessageDisplay = RequiresBufferedAgentMessageDisplay() && historyItem.Type == "agentMessage";
                RecordRestrictedAgentDisplayDecision(existingItem, decision);
                ApplyDailyUseHistoryItem(existingItem, historyItem, threadId, owner, decision);
                ApplyMcpToolCallHistoryState(existingItem, historyItem);
                existingItem.HistoryKey = key;
                existingItem.IsHistoryCompleted = !historyItem.IsActiveMcpToolCall;
                TrimHistoryWindow();
            }

            return;
        }

        if (existingItem is not null)
        {
            AgentMessageDisplayDecision? decision = ResolveHistoryAgentMessageDisplayDecision(existingItem, historyItem, owner, threadId);
            SetHistoryTranscriptText(existingItem, historyItem, decision);
            existingItem.AgentDisplayDecision = decision;
            existingItem.UsesBufferedAgentMessageDisplay = RequiresBufferedAgentMessageDisplay() && historyItem.Type == "agentMessage";
            RecordRestrictedAgentDisplayDecision(existingItem, decision);
            ApplyDailyUseHistoryItem(existingItem, historyItem, threadId, owner, decision);
            ApplyMcpToolCallHistoryState(existingItem, historyItem);
            existingItem.HistoryKey = key;
            existingItem.IsHistoryCompleted = !historyItem.IsActiveMcpToolCall;
            TrimHistoryWindow();
            return;
        }

        string role = GetHistoryRole(historyItem, IsJapaneseUi);
        ConversationEventKind kind = historyItem.IsActiveMcpToolCall
            ? ConversationEventKind.ItemStarted
            : historyItem.ErrorReason is not null ? ConversationEventKind.Error : role switch
        {
            "You" => ConversationEventKind.ItemCompleted,
            "Command" => ConversationEventKind.CommandOutputDelta,
            "Reasoning" => ConversationEventKind.ReasoningSummaryDelta,
            "Codex" => ConversationEventKind.AgentMessageDelta,
            _ => ConversationEventKind.ItemCompleted,
        };
        bool missingReasoningSummary = IsMissingReasoningSummary(kind, historyItem.Text);
        AgentMessageDisplayDecision? agentMessageDisplayDecision = historyItem.Type == "agentMessage"
            ? ResolveAgentMessageDisplayDecision(
                historyItem.AgentMessageDisplayDecision,
                GetRestrictedAgentDisplayDecision(owner, threadId, historyItem.TurnId, historyItem.Id))
            : null;
        string displayText = historyItem.IsActiveMcpToolCall
            ? LocalizedStrings.Get("McpTool.Started")
            : missingReasoningSummary
            ? MissingReasoningSummaryText
            : GetHistoryDisplayText(historyItem, agentMessageDisplayDecision);
        SafeMarkdownRenderResult rendered = RenderConversationText(
            displayText,
            agentMessageDisplayDecision?.Mode is null or AgentMessageDisplayMode.Show,
            threadId,
            ResolveThreadCwd(threadId),
            historyItem.FileEnvironment);
        var item = new ChatItemViewModel(role, rendered.Text, kind)
        {
            ItemId = historyItem.Id,
            ThreadId = threadId,
            TurnId = historyItem.TurnId,
            AgentDisplayDecision = agentMessageDisplayDecision,
            FileEnvironment = MergeMessageFileEnvironments(null, historyItem.FileEnvironment),
            UsesBufferedAgentMessageDisplay = RequiresBufferedAgentMessageDisplay() && historyItem.Type == "agentMessage",
            HistoryKey = key,
            IsHistoryCompleted = !historyItem.IsActiveMcpToolCall,
            StatePartitionFingerprint = owner.StatePartitionFingerprint,
            OwnerGeneration = owner.OwnerGeneration,
            ConnectionGeneration = owner.ConnectionGeneration,
        };
        if (item.UsesBlockRendering)
        {
            item.UpdateBlocks(rendered.Blocks);
        }
        RecordRestrictedAgentDisplayDecision(item, agentMessageDisplayDecision);
        if (missingReasoningSummary)
        {
            item.IsCollapsed = false;
        }

        ApplyDailyUseHistoryItem(item, historyItem, threadId, owner, agentMessageDisplayDecision);
        ApplyMcpToolCallHistoryState(item, historyItem);
        if (prepend)
        {
            Items.Insert(0, item);
        }
        else
        {
            Items.Add(item);
        }
        TrimHistoryWindow();
    }

    private void TrimHistoryWindow()
    {
        bool trimmed = false;
        while (Items.Count > MaximumVisibleHistoryItems || historyBytes > MaximumVisibleHistoryBytes)
        {
            ChatItemViewModel? oldest = Items.FirstOrDefault();
            if (oldest is null)
            {
                break;
            }

            if (oldest.HistoryKey is not null)
            {
                historyItemKeys.Remove(oldest.HistoryKey);
            }
            Items.Remove(oldest);
            trimmed = true;
        }

        if (trimmed)
        {
            MarkHistoryStale("The transcript reached its 1,000-item / 16 MiB display limit. Refresh to load a consistent recent window.");
        }
    }

    private void MarkHistoryStale(string message)
    {
        IsHistoryStale = true;
        CanLoadOlderHistory = false;
        HistoryStatusText = message;
    }

    private void DrainPendingHistoryEvents(OwnerSnapshot owner, string threadId)
    {
        while (pendingHistoryEvents.TryDequeue(out WorkerNotification<ConversationEvent>? notification))
        {
            bufferedEventCount--;
            bufferedEventBytes -= GetConversationEventBytes(notification.Value);
            if (IsNotificationCurrent(notification) && string.Equals(notification.Value.ThreadId, threadId, StringComparison.Ordinal))
            {
                _ = OnConversationEventAsync(notification);
            }
        }
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        MirrorTranscriptItems(e);

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            historyBytes = 0;
        }

        if (e.OldItems is not null)
        {
            foreach (ChatItemViewModel item in e.OldItems)
            {
                historyBytes -= Encoding.UTF8.GetByteCount(item.Text);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (ChatItemViewModel item in e.NewItems)
            {
                historyBytes += Encoding.UTF8.GetByteCount(item.Text);
            }
        }

        historyBytes = Math.Max(0, historyBytes);
        OnPropertyChanged(nameof(IsThreadEmpty));
        SyncTranscriptSandboxHeaderPresence();
    }

    private void MirrorTranscriptItems(NotifyCollectionChangedEventArgs e)
    {
        int headerOffset = GetTranscriptHeaderOffset();
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: > 0 } newItems
                && e.NewStartingIndex >= 0
                && e.NewStartingIndex + newItems.Count <= Items.Count
                && transcriptItems.Count - headerOffset == Items.Count - newItems.Count
                && CollectionItemsMatchCanonical(newItems, e.NewStartingIndex)
                && (e.NewStartingIndex == 0
                    || TranscriptRangeMatchesCanonical(e.NewStartingIndex - 1, e.NewStartingIndex - 1, 1))
                && (e.NewStartingIndex + newItems.Count == Items.Count
                    || TranscriptRangeMatchesCanonical(e.NewStartingIndex, e.NewStartingIndex + newItems.Count, 1)):
            {
                int index = e.NewStartingIndex + headerOffset;
                foreach (ChatItemViewModel item in newItems)
                {
                    transcriptItems.Insert(index++, item);
                }

                break;
            }

            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: > 0 } oldItems
                && e.OldStartingIndex >= 0
                && e.OldStartingIndex <= Items.Count
                && e.OldStartingIndex + oldItems.Count <= transcriptItems.Count - headerOffset
                && transcriptItems.Count - headerOffset == Items.Count + oldItems.Count
                && CollectionItemsMatchTranscript(oldItems, e.OldStartingIndex + headerOffset)
                && (e.OldStartingIndex == 0
                    || TranscriptRangeMatchesCanonical(e.OldStartingIndex - 1, e.OldStartingIndex - 1, 1))
                && (e.OldStartingIndex == Items.Count
                    || TranscriptRangeMatchesCanonical(e.OldStartingIndex + oldItems.Count, e.OldStartingIndex, 1)):
                for (int removed = 0; removed < oldItems.Count; removed++)
                {
                    transcriptItems.RemoveAt(e.OldStartingIndex + headerOffset);
                }

                break;

            case NotifyCollectionChangedAction.Replace when e.NewItems is { Count: > 0 } newItems
                && e.OldItems is { Count: > 0 } oldItems
                && newItems.Count == oldItems.Count
                && e.NewStartingIndex >= 0
                && e.NewStartingIndex + newItems.Count <= Items.Count
                && transcriptItems.Count - headerOffset == Items.Count
                && CollectionItemsMatchTranscript(oldItems, e.NewStartingIndex + headerOffset)
                && CollectionItemsMatchCanonical(newItems, e.NewStartingIndex)
                && (e.NewStartingIndex == 0
                    || TranscriptRangeMatchesCanonical(e.NewStartingIndex - 1, e.NewStartingIndex - 1, 1))
                && (e.NewStartingIndex + newItems.Count == Items.Count
                    || TranscriptRangeMatchesCanonical(e.NewStartingIndex + newItems.Count, e.NewStartingIndex + newItems.Count, 1)):
                for (int replaced = 0; replaced < newItems.Count; replaced++)
                {
                    transcriptItems[e.NewStartingIndex + replaced + headerOffset] = (ChatItemViewModel)newItems[replaced]!;
                }

                break;

            case NotifyCollectionChangedAction.Move when e.OldItems is { Count: 1 } oldItems
                && e.OldStartingIndex >= 0
                && e.NewStartingIndex >= 0
                && e.OldStartingIndex < Items.Count
                && e.NewStartingIndex < Items.Count
                && transcriptItems.Count - headerOffset == Items.Count
                && CollectionItemsMatchTranscript(oldItems, e.OldStartingIndex + headerOffset):
                transcriptItems.Move(e.OldStartingIndex + headerOffset, e.NewStartingIndex + headerOffset);
                int movedRangeStart = Math.Min(e.OldStartingIndex, e.NewStartingIndex);
                int movedRangeCount = Math.Abs(e.OldStartingIndex - e.NewStartingIndex) + 1;
                if (!TranscriptRangeMatchesCanonical(movedRangeStart, movedRangeStart, movedRangeCount))
                {
                    RebuildTranscriptItems();
                }

                return;

            case NotifyCollectionChangedAction.Reset:
                RebuildTranscriptItems();
                return;

            default:
                RebuildTranscriptItems();
                return;
        }

    }

    private bool TranscriptRangeMatchesCanonical(int transcriptIndex, int itemIndex, int count)
    {
        int headerOffset = GetTranscriptHeaderOffset();
        if (transcriptIndex < 0
            || itemIndex < 0
            || count < 0
            || transcriptIndex + count > transcriptItems.Count - headerOffset
            || itemIndex + count > Items.Count)
        {
            return false;
        }

        for (int offset = 0; offset < count; offset++)
        {
            if (!ReferenceEquals(transcriptItems[transcriptIndex + offset + headerOffset], Items[itemIndex + offset]))
            {
                return false;
            }
        }

        return true;
    }

    private bool CollectionItemsMatchCanonical(System.Collections.IList changedItems, int itemIndex)
    {
        if (itemIndex < 0 || itemIndex + changedItems.Count > Items.Count)
        {
            return false;
        }

        for (int offset = 0; offset < changedItems.Count; offset++)
        {
            if (changedItems[offset] is not ChatItemViewModel item || !ReferenceEquals(Items[itemIndex + offset], item))
            {
                return false;
            }
        }

        return true;
    }

    private bool CollectionItemsMatchTranscript(System.Collections.IList changedItems, int transcriptIndex)
    {
        int headerOffset = GetTranscriptHeaderOffset();
        if (transcriptIndex < headerOffset || transcriptIndex + changedItems.Count > transcriptItems.Count)
        {
            return false;
        }

        for (int offset = 0; offset < changedItems.Count; offset++)
        {
            if (changedItems[offset] is not ChatItemViewModel item
                || !ReferenceEquals(transcriptItems[transcriptIndex + offset], item))
            {
                return false;
            }
        }

        return true;
    }

    private void RebuildTranscriptItems()
    {
        SyncTranscriptSandboxHeaderPresence();

        int headerOffset = GetTranscriptHeaderOffset();
        int currentCount = transcriptItems.Count - headerOffset;
        int sharedPrefix = 0;
        while (sharedPrefix < currentCount
            && sharedPrefix < Items.Count
            && ReferenceEquals(transcriptItems[sharedPrefix + headerOffset], Items[sharedPrefix]))
        {
            sharedPrefix++;
        }

        int sharedSuffix = 0;
        while (sharedSuffix < currentCount - sharedPrefix
            && sharedSuffix < Items.Count - sharedPrefix
            && ReferenceEquals(
                transcriptItems[transcriptItems.Count - sharedSuffix - 1],
                Items[Items.Count - sharedSuffix - 1]))
        {
            sharedSuffix++;
        }

        int oldMiddleCount = currentCount - sharedPrefix - sharedSuffix;
        for (int removed = 0; removed < oldMiddleCount; removed++)
        {
            transcriptItems.RemoveAt(headerOffset + sharedPrefix);
        }

        int newMiddleCount = Items.Count - sharedPrefix - sharedSuffix;
        for (int inserted = 0; inserted < newMiddleCount; inserted++)
        {
            transcriptItems.Insert(headerOffset + sharedPrefix + inserted, Items[sharedPrefix + inserted]);
        }
    }

    private void SyncTranscriptSandboxHeaderPresence()
    {
        bool shouldIncludeHeader = ShowWindowsSandboxPanel || IsThreadEmpty;
        bool hasHeader = GetTranscriptHeaderOffset() == 1;
        if (shouldIncludeHeader && !hasHeader)
        {
            transcriptItems.Insert(0, transcriptSandboxHeader);
        }
        else if (!shouldIncludeHeader && hasHeader)
        {
            transcriptItems.RemoveAt(0);
        }
    }

    private int GetTranscriptHeaderOffset()
        => transcriptItems.Count > 0 && ReferenceEquals(transcriptItems[0], transcriptSandboxHeader) ? 1 : 0;

    // ThreadRows mirrors Threads position by position, so Remote UI receives incremental row
    // changes. threadRowsById additionally keeps the selected row when it is not on a loaded page.
    private void OnThreadsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (threadHistoryStateGate)
        {
            if (e.Action == NotifyCollectionChangedAction.Add
                && e.NewItems is not null
                && e.NewStartingIndex >= 0
                && e.NewStartingIndex <= threadRows.Count)
            {
                int index = e.NewStartingIndex;
                foreach (ThreadSummary thread in e.NewItems)
                {
                    threadRows.Insert(index++, GetOrCreateThreadRow(thread));
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Remove
                && e.OldItems is not null
                && e.OldStartingIndex >= 0
                && e.OldStartingIndex + e.OldItems.Count <= threadRows.Count)
            {
                for (int removed = 0; removed < e.OldItems.Count; removed++)
                {
                    threadRows.RemoveAt(e.OldStartingIndex);
                }

                if (!reconcilingHistoryRows)
                {
                    PruneThreadRows();
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Replace
                && e.NewItems is not null
                && e.NewStartingIndex >= 0
                && e.NewStartingIndex + e.NewItems.Count <= threadRows.Count)
            {
                for (int index = 0; index < e.NewItems.Count; index++)
                {
                    ThreadHistoryRowViewModel row = GetOrCreateThreadRow((ThreadSummary)e.NewItems[index]!);
                    int rowIndex = e.NewStartingIndex + index;
                    if (!ReferenceEquals(threadRows[rowIndex], row))
                    {
                        threadRows[rowIndex] = row;
                    }
                }

                if (!reconcilingHistoryRows)
                {
                    PruneThreadRows();
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Move
                && e.OldStartingIndex >= 0
                && e.NewStartingIndex >= 0
                && e.OldStartingIndex < threadRows.Count
                && e.NewStartingIndex < threadRows.Count)
            {
                threadRows.Move(e.OldStartingIndex, e.NewStartingIndex);
            }
            else
            {
                RebuildThreadRows();
            }
        }

        if (!reconcilingHistoryRows)
        {
            OnPropertyChanged(nameof(SelectedThreadRow));
        }
    }

    private void RebuildThreadRows()
    {
        isRebuildingThreadRows = true;
        try
        {
            threadRows.Clear();
            foreach (ThreadSummary thread in Threads)
            {
                threadRows.Add(GetOrCreateThreadRow(thread));
            }

            PruneThreadRows();
        }
        finally
        {
            isRebuildingThreadRows = false;
        }
    }

    private void PruneThreadRows()
    {
        var retainedIds = new HashSet<string>(Threads.Select(static thread => thread.Id), StringComparer.Ordinal);
        if (selectedThread is not null)
        {
            retainedIds.Add(selectedThread.Id);
        }

        foreach (string staleId in threadRowsById.Keys.Where(id => !retainedIds.Contains(id)).ToList())
        {
            threadRowsById.Remove(staleId);
        }
    }

    // Keeps the row (and its read state) for a thread; only OnThreadsCollectionChanged places rows
    // in ThreadRows, so a selected thread outside the loaded pages never appears as an extra row.
    private ThreadHistoryRowViewModel GetOrCreateThreadRow(ThreadSummary thread)
    {
        lock (threadHistoryStateGate)
        {
            if (threadRowsById.TryGetValue(thread.Id, out ThreadHistoryRowViewModel? row))
            {
                row.UpdateThread(thread);
                row.OriginLabel = GetOriginLabel(thread);
                UpdateSearchSnippetActions(row, thread.SearchSnippet);
                return row;
            }

            row = new ThreadHistoryRowViewModel(thread) { OriginLabel = GetOriginLabel(thread) };
            UpdateSearchSnippetActions(row, thread.SearchSnippet);
            threadRowsById.Add(thread.Id, row);
            return row;
        }
    }

    private ThreadHistoryRowViewModel? FindThreadRow(string threadId)
    {
        lock (threadHistoryStateGate)
        {
            return threadRowsById.TryGetValue(threadId, out ThreadHistoryRowViewModel? row) ? row : null;
        }
    }

    private Dictionary<string, long> CaptureThreadReadStateSequences()
    {
        lock (threadHistoryStateGate)
        {
            return new(threadReadStateSequences, StringComparer.Ordinal);
        }
    }

    private void ApplyThreadReadStates(ThreadPage page, Dictionary<string, long> sequenceWatermark)
    {
        lock (threadHistoryStateGate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ThreadSummary thread in page.Threads)
            {
                if (!seen.Add(thread.Id))
                {
                    continue;
                }

                long capturedSequence = sequenceWatermark.TryGetValue(thread.Id, out long watermark) ? watermark : 0;
                if (GetThreadReadStateSequence(thread.Id) != capturedSequence)
                {
                    continue;
                }

                ThreadReadStateSnapshot? state = page.ReadStatesAvailable
                    && page.ReadStates.TryGetValue(thread.Id, out ThreadReadStateSnapshot? availableState)
                        ? availableState
                        : null;
                AdvanceThreadReadStateSequence(thread.Id);
                ApplyThreadReadState(thread.Id, state);
            }
        }
    }

    private void ApplyThreadReadState(string threadId, ThreadReadStateSnapshot? state)
    {
        lock (threadHistoryStateGate)
        {
            ThreadHistoryRowViewModel? row = FindThreadRow(threadId);
            if (row is null)
            {
                ThreadSummary? thread = Threads.FirstOrDefault(item => string.Equals(item.Id, threadId, StringComparison.Ordinal));
                if (thread is null && string.Equals(selectedThread?.Id, threadId, StringComparison.Ordinal))
                {
                    thread = selectedThread;
                }

                row = thread is null ? null : GetOrCreateThreadRow(thread);
            }

            UpdateCachedHistoryReadState(threadId, state);
            row?.UpdateReadState(state);
            if (string.Equals(selectedThread?.Id, threadId, StringComparison.Ordinal))
            {
                NotifySelectedThreadReadStateChanged();
            }
        }
    }

    // Remote UI re-reads a bound value only on PropertyChanged, so every change that can affect
    // the selected thread's read-state controls (including the in-flight flag) raises all of them.
    private void NotifySelectedThreadReadStateChanged()
    {
        OnPropertyChanged(nameof(SelectedThreadRow));
        OnPropertyChanged(nameof(SelectedThreadReadState));
        OnPropertyChanged(nameof(SelectedThreadReadStateText));
        OnPropertyChanged(nameof(CanUpdateSelectedThreadReadState));
        OnPropertyChanged(nameof(CanMarkSelectedThreadRead));
        OnPropertyChanged(nameof(CanMarkSelectedThreadUnread));
        OnPropertyChanged(nameof(ShowSelectedThreadReadState));
        RaiseThreadReadStateCommandStates();
    }

    private long AdvanceThreadReadStateSequence(string threadId)
    {
        lock (threadHistoryStateGate)
        {
            long sequence = threadReadStateSequences.TryGetValue(threadId, out long current) ? current + 1 : 1;
            threadReadStateSequences[threadId] = sequence;
            return sequence;
        }
    }

    private long GetThreadReadStateSequence(string threadId)
    {
        lock (threadHistoryStateGate)
        {
            return threadReadStateSequences.TryGetValue(threadId, out long sequence) ? sequence : 0;
        }
    }

    private long GetThreadReadStateRequestGeneration(string threadId)
    {
        lock (threadHistoryStateGate)
        {
            return threadReadStateRequestGenerations.TryGetValue(threadId, out long generation) ? generation : 0;
        }
    }

    private void SetTranscriptText(ChatItemViewModel item, string text)
    {
        historyBytes -= Encoding.UTF8.GetByteCount(item.Text);
        item.Text = text;
        historyBytes += Encoding.UTF8.GetByteCount(text);
    }

    private AgentMessageDisplayDecision? ResolveHistoryAgentMessageDisplayDecision(
        ChatItemViewModel existingItem,
        ThreadHistoryItem historyItem,
        OwnerSnapshot owner,
        string threadId)
    {
        if (historyItem.Type != "agentMessage")
        {
            return null;
        }

        AgentMessageDisplayDecision? decision = ResolveAgentMessageDisplayDecision(
            existingItem.AgentDisplayDecision,
            historyItem.AgentMessageDisplayDecision);
        return ResolveAgentMessageDisplayDecision(
            decision,
            GetRestrictedAgentDisplayDecision(owner, threadId, historyItem.TurnId, historyItem.Id));
    }

    private void SetHistoryTranscriptText(
        ChatItemViewModel item,
        ThreadHistoryItem historyItem,
        AgentMessageDisplayDecision? decision)
    {
        item.FileEnvironment = MergeMessageFileEnvironments(item.FileEnvironment, historyItem.FileEnvironment);
        bool missingReasoningSummary = IsMissingReasoningSummary(item.Kind, historyItem.Text);
        string displayText = missingReasoningSummary
            ? MissingReasoningSummaryText
            : GetHistoryDisplayText(historyItem, decision);
        SafeMarkdownRenderResult rendered = RenderConversationText(
            displayText,
            decision?.Mode is null or AgentMessageDisplayMode.Show,
            item.ThreadId,
            ResolveThreadCwd(item.ThreadId),
            item.FileEnvironment);
        SetTranscriptText(item, rendered.Text);
        if (item.UsesBlockRendering)
        {
            item.UpdateBlocks(rendered.Blocks);
        }
        if (missingReasoningSummary)
        {
            item.IsCollapsed = false;
        }
    }

    private static bool IsMissingReasoningSummary(ConversationEventKind kind, string? text)
        => kind == ConversationEventKind.ReasoningSummaryDelta && string.IsNullOrWhiteSpace(text);

    private void ResetSelectedHistoryState(ThreadSummary thread)
    {
        IsHistoryStale = false;
        HistoryStatusText = "Read-only history. Join explicitly before sending or controlling this conversation.";
        CanLoadOlderHistory = false;
        threadTurnsCursor = null;
        threadItemsCursor = null;
        historyItemKeys.Clear();
        historyBytes = 0;
        pendingHistoryEvents.Clear();
        bufferedEventCount = 0;
        bufferedEventBytes = 0;
        ThreadAttachments.Clear();
        ThreadAttachmentsStatusText = string.Empty;
        ThreadTurns.Clear();
        deletedAttachmentIds.Clear();
        Items.Clear();
    }

    private void MergeThreadTurns(string threadId, IEnumerable<ThreadTurnSummary> turns, OwnerSnapshot owner, bool prepend)
    {
        var knownIds = ThreadTurns.Select(static turn => turn.Id).ToHashSet(StringComparer.Ordinal);
        foreach (ThreadTurnSummary summary in turns)
        {
            var turn = new ThreadTurnOptionViewModel(
                summary.Id,
                CreateThreadTurnDisplayLabel(summary),
                summary.ErrorText,
                summary.ErrorReason);
            if (knownIds.Add(turn.Id))
            {
                if (prepend)
                {
                    ThreadTurns.Insert(0, turn);
                }
                else
                {
                    ThreadTurns.Add(turn);
                }

                // A turn's failure lives on the turn, not on an item, so replay adds its own row.
                if (turn.ErrorText is not null)
                {
                    MergeHistoryItem(
                        threadId,
                        new ThreadHistoryItem
                        {
                            Id = TurnErrorItemId(turn.Id),
                            TurnId = turn.Id,
                            Type = "error",
                            Text = turn.ErrorText,
                            ErrorReason = turn.ErrorReason,
                        },
                        owner,
                        prepend);
                }
            }
        }
    }

    private string CreateThreadTurnDisplayLabel(ThreadTurnSummary turn)
    {
        string normalizedId = new(turn.Id.Where(static character => !char.IsControl(character)).ToArray());
        string displayId = normalizedId.Length > 16
            ? $"{normalizedId[..8]}…{normalizedId[^8..]}"
            : normalizedId;
        if (displayId.Length == 0)
        {
            displayId = IsJapaneseUi ? "不明" : "unknown";
        }
        displayId = SafeMarkdownService.ToSafeLiteralText(displayId);

        string status = turn.Status switch
        {
            "completed" => IsJapaneseUi ? "完了" : "completed",
            "inProgress" or "in_progress" => IsJapaneseUi ? "進行中" : "in progress",
            "failed" => IsJapaneseUi ? "失敗" : "failed",
            "interrupted" => IsJapaneseUi ? "中断" : "interrupted",
            _ => IsJapaneseUi ? "状態不明" : "status unknown",
        };
        return IsJapaneseUi ? $"ターン {displayId} · {status}" : $"Turn {displayId} · {status}";
    }

    private static string TurnErrorItemId(string? turnId) => $"turn-error-{turnId}";

    private void ShowTurnError(ConversationEvent value, WorkerNotification<ConversationEvent> notification)
    {
        string itemId = TurnErrorItemId(value.TurnId);
        ChatItemViewModel? existing = Items.LastOrDefault(item =>
            string.Equals(item.ItemId, itemId, StringComparison.Ordinal)
            && string.Equals(item.ThreadId, value.ThreadId, StringComparison.Ordinal)
            && string.Equals(item.StatePartitionFingerprint, notification.StatePartitionFingerprint, StringComparison.Ordinal)
            && item.OwnerGeneration == notification.OwnerGeneration);
        if (existing is not null)
        {
            if (value.Kind == ConversationEventKind.TurnCompleted)
            {
                FinishTurnError(existing, value);
                return;
            }

            existing.Text = markdown.ToSafeText(value.Text ?? string.Empty).Trim();
            existing.IsRetryingTurnError = value.WillRetry == true;
            return;
        }

        Items.Add(new ChatItemViewModel("Error", markdown.ToSafeText(value.Text ?? string.Empty).Trim(), ConversationEventKind.Error)
        {
            ItemId = itemId,
            ThreadId = value.ThreadId,
            TurnId = value.TurnId,
            StatePartitionFingerprint = notification.StatePartitionFingerprint,
            OwnerGeneration = notification.OwnerGeneration,
            ConnectionGeneration = notification.ConnectionGeneration,
            IsRetryingTurnError = value.WillRetry == true,
        });
        TrimHistoryWindow();
    }

    private void ResolveRetriedTurnError(ConversationEvent value, WorkerNotification<ConversationEvent> notification)
    {
        if (string.IsNullOrWhiteSpace(value.TurnId))
        {
            return;
        }

        string itemId = TurnErrorItemId(value.TurnId);
        ChatItemViewModel? existing = Items.LastOrDefault(item =>
            string.Equals(item.ItemId, itemId, StringComparison.Ordinal)
            && string.Equals(item.ThreadId, value.ThreadId, StringComparison.Ordinal)
            && string.Equals(item.StatePartitionFingerprint, notification.StatePartitionFingerprint, StringComparison.Ordinal)
            && item.OwnerGeneration == notification.OwnerGeneration
            && item.IsRetryingTurnError);
        if (existing is not null)
        {
            FinishTurnError(existing, value);
        }
    }

    private void FinishTurnError(ChatItemViewModel existing, ConversationEvent value)
    {
        if (!existing.IsRetryingTurnError)
        {
            return;
        }

        existing.IsRetryingTurnError = false;
        if (value.CompletionStatus == TurnCompletionStatus.Completed)
        {
            existing.Text = LocalizedStrings.Get("Diagnostics.TurnError.RetrySucceeded");
        }
        else
        {
            string retryingText = LocalizedStrings.Get("Diagnostics.TurnError.Retrying");
            string detail = value.CompletionStatus == TurnCompletionStatus.Failed && !string.IsNullOrWhiteSpace(value.Text)
                ? markdown.ToSafeText(value.Text).Trim()
                : existing.Text.Replace(retryingText, string.Empty, StringComparison.Ordinal).Trim();
            string terminalText = LocalizedStrings.Get("Diagnostics.TurnError.RetryEnded");
            if (detail.EndsWith(terminalText, StringComparison.Ordinal))
            {
                existing.Text = detail;
            }
            else if (detail.Length == 0)
            {
                existing.Text = terminalText;
            }
            else
            {
                existing.Text = string.Concat(detail, "\r\n", terminalText);
            }
        }
    }

    // Attachment refreshes are single-flight. A request that arrives while a scan runs is
    // coalesced into one follow-up scan, so scans never overlap and an older scan can never
    // overwrite a newer membership view. If membership keeps changing for the whole bounded
    // reconciliation pass, the list is exposed as stale with the explicit Refresh action.
    private async Task RefreshAttachmentsAsync()
    {
        lock (attachmentRefreshGate)
        {
            if (attachmentRefreshRunning)
            {
                attachmentRefreshRequested = true;
                return;
            }

            attachmentRefreshRunning = true;
            attachmentRefreshRequested = false;
        }

        bool released = false;
        try
        {
            for (int pass = 1; ; pass++)
            {
                await RefreshAttachmentsOnceAsync().ConfigureAwait(false);
                bool stale = false;
                lock (attachmentRefreshGate)
                {
                    if (!attachmentRefreshRequested)
                    {
                        attachmentRefreshRunning = false;
                        released = true;
                        return;
                    }

                    attachmentRefreshRequested = false;
                    if (pass >= MaxAttachmentReconciliationPasses)
                    {
                        attachmentRefreshRunning = false;
                        released = true;
                        stale = true;
                    }
                }

                if (stale)
                {
                    await OnUiAsync(() => ThreadAttachmentsStatusText = "Attachment metadata kept changing while it was refreshed. Refresh again to load a consistent list.").ConfigureAwait(false);
                    return;
                }
            }
        }
        finally
        {
            if (!released)
            {
                lock (attachmentRefreshGate)
                {
                    attachmentRefreshRunning = false;
                }
            }
        }
    }

    private async Task RefreshAttachmentsOnceAsync()
    {
        ThreadSummary? thread = SelectedThread;
        if (thread is null || Status.State != WorkerConnectionState.Ready)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        try
        {
            var deleted = new HashSet<string>(deletedAttachmentIds, StringComparer.Ordinal);
            (List<ThreadAttachmentMetadata> all, bool truncated) = await ListAllAttachmentMetadataAsync(
                thread.Id,
                owner,
                lifetime.Token,
                deleted,
                () => IsCurrentOwner(owner) && SelectedThread?.Id == thread.Id).ConfigureAwait(false);

            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner) || SelectedThread?.Id != thread.Id)
                {
                    return;
                }

                ThreadAttachments.Clear();
                foreach (ThreadAttachmentMetadata attachment in all)
                {
                    MergeAttachment(attachment);
                }

                ThreadAttachmentsStatusText = truncated
                    ? "Showing the first 100 attachment records; the bounded metadata view has more entries."
                    : string.Empty;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ExtensionDiagnostics.Write("Could not refresh attachment metadata", ex);
            await OnUiAsync(() => ThreadAttachmentsStatusText = "Attachment metadata could not be refreshed. Retry when the connection is ready.").ConfigureAwait(false);
        }
    }

    private void MergeAttachment(ThreadAttachmentMetadata attachment)
    {
        // Deletion tombstones hide only that exact attachment ID; a newer generation of the
        // same identity keeps its own ID and is not hidden by the old tombstone.
        if (deletedAttachmentIds.Contains(attachment.Id)
            || ThreadAttachments.Any(existing => string.Equals(existing.Id, attachment.Id, StringComparison.Ordinal)))
        {
            return;
        }

        var key = new AttachmentMembershipKey(attachment.AttachmentType, attachment.IdentityKey);
        for (int index = 0; index < ThreadAttachments.Count; index++)
        {
            ThreadAttachmentPresentationViewModel existing = ThreadAttachments[index];
            if (existing.MembershipKey == key)
            {
                if (attachment.CreatedAt >= existing.CreatedAt)
                {
                    ThreadAttachments[index] = new ThreadAttachmentPresentationViewModel(attachment, markdown, RemoveSavedAttachmentAsync, CreateSavedAttachmentPresentation(attachment));
                }

                return;
            }
        }

        if (ThreadAttachments.Count >= 100)
        {
            return;
        }

        ThreadAttachments.Add(new ThreadAttachmentPresentationViewModel(attachment, markdown, RemoveSavedAttachmentAsync, CreateSavedAttachmentPresentation(attachment)));
    }

    private async Task<(List<ThreadAttachmentMetadata> Items, bool Truncated)> ListAllAttachmentMetadataAsync(
        string threadId,
        OwnerSnapshot owner,
        CancellationToken cancellationToken,
        HashSet<string>? excludedIds = null,
        Func<bool>? isCurrent = null)
    {
        var result = new List<ThreadAttachmentMetadata>(100);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Membership is keyed by (threadId, attachmentType, identityKey); the thread is fixed
        // per scan. A recreated record or a duplicate page entry with a new server ID replaces
        // the older generation of the same identity instead of adding a second row.
        var memberships = new Dictionary<AttachmentMembershipKey, int>();
        string? cursor = null;
        bool truncated = false;
        do
        {
            ThreadAttachmentsPage page = await bridge.ListThreadAttachmentsAsync(
                StampOwner(new ListThreadAttachmentsRequest { ThreadId = threadId, Cursor = cursor, Limit = 50 }, owner), cancellationToken).ConfigureAwait(false);
            if (!MatchesOwner(page, owner) || isCurrent is not null && !isCurrent())
            {
                throw new InvalidOperationException("Attachment page ownership changed during history synchronization.");
            }

            foreach (ThreadAttachmentMetadata attachment in page.Attachments)
            {
                if (excludedIds?.Contains(attachment.Id) == true || !seen.Add(attachment.Id))
                {
                    continue;
                }

                var key = new AttachmentMembershipKey(attachment.AttachmentType, attachment.IdentityKey);
                if (memberships.TryGetValue(key, out int index))
                {
                    if (attachment.CreatedAt >= result[index].CreatedAt)
                    {
                        result[index] = attachment;
                    }

                    continue;
                }

                if (result.Count == 100)
                {
                    truncated = true;
                    break;
                }

                memberships.Add(key, result.Count);
                result.Add(attachment);
            }

            cursor = page.NextCursor;
            truncated |= result.Count == 100 && cursor is not null;
            if (truncated)
            {
                break;
            }
        }
        while (cursor is not null && result.Count < 100);

        return (result, truncated);
    }

    private Task OnThreadReadStateChangedAsync(IWorkerBridge eventBridge, WorkerNotification<ThreadReadStateChangedEvent> notification)
        => OnUiAsync(() =>
        {
            if (!ReferenceEquals(eventBridge, bridge) || !IsNotificationCurrent(notification)
                || string.IsNullOrWhiteSpace(notification.Value.ThreadId)
                || !IsThreadReadStateAvailable)
            {
                return;
            }

            string threadId = notification.Value.ThreadId;
            lock (threadHistoryStateGate)
            {
                // Subscribers are also notified of this client's own committed update. A receipt
                // identical to the displayed one is not a concurrent change.
                if (FindThreadRow(threadId)?.ReadState is { } displayed
                    && IsSameReadState(displayed, notification.Value.State))
                {
                    return;
                }

                AdvanceThreadReadStateSequence(threadId);
                ApplyThreadReadState(threadId, notification.Value.State);

                // While this client's own update is pending, its completion reports the outcome.
                if (string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
                    && !threadReadStateUpdatesInFlight.ContainsKey(threadId))
                {
                    ThreadReadStateStatusText = "Read state changed. Review the current state before choosing an action.";
                }
            }
        });

    private static bool IsSameReadState(ThreadReadStateSnapshot left, ThreadReadStateSnapshot right)
        => left.Kind == right.Kind
            && !string.IsNullOrEmpty(left.Revision)
            && string.Equals(left.Revision, right.Revision, StringComparison.Ordinal)
            && string.Equals(left.TurnId, right.TurnId, StringComparison.Ordinal);

    private async Task UpdateSelectedThreadReadStateAsync(bool markRead)
    {
        ThreadSummary thread;
        string expectedRevision;
        OwnerSnapshot owner;
        long selectionGeneration;
        long sequence;
        long requestGeneration;
        lock (threadHistoryStateGate)
        {
            ThreadReadStateSnapshot? state = SelectedThreadReadState;
            if (SelectedThread is not { } selected
                || !IsThreadReadStateAvailable
                || state?.Revision is not { Length: > 0 } revision
                || !CanUpdateSelectedThreadReadState)
            {
                return;
            }

            requestGeneration = Interlocked.Increment(ref lastThreadReadStateRequestToken);
            if (!threadReadStateUpdatesInFlight.TryAdd(selected.Id, requestGeneration))
            {
                return;
            }

            thread = selected;
            expectedRevision = revision;
            threadReadStateRequestGenerations[thread.Id] = requestGeneration;
            owner = CaptureOwnerSnapshot();
            selectionGeneration = selectedThreadGeneration;
            sequence = AdvanceThreadReadStateSequence(thread.Id);
        }

        ThreadReadStateStatusText = markRead ? "Marking conversation as read…" : "Marking conversation as unread…";
        NotifySelectedThreadReadStateChanged();

        try
        {
            UpdateThreadReadStateResult result = await bridge.UpdateThreadReadStateAsync(
                StampOwner(new UpdateThreadReadStateRequest
                {
                    ThreadId = thread.Id,
                    ExpectedRevision = expectedRevision,
                    MarkRead = markRead,
                }, owner),
                lifetime.Token).ConfigureAwait(false);

            string completionText = result.Conflict
                ? "Read state changed elsewhere. Review the current state and choose again."
                : result.Succeeded
                    ? markRead ? "Conversation marked as read." : "Conversation marked as unread."
                    : "Read state was not changed. Review the current state and try again.";
            bool refreshLatestState = false;
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (!IsCurrentOwner(owner)
                        || requestGeneration != GetThreadReadStateRequestGeneration(thread.Id)
                        || !MatchesOwner(result, owner)
                        || !string.Equals(result.ThreadId, thread.Id, StringComparison.Ordinal))
                    {
                        return;
                    }

                    bool isSelected = selectedThreadGeneration == selectionGeneration
                        && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal);
                    if (result.OutcomeUnknown)
                    {
                        // The server may have committed the mark. Read the current receipt instead
                        // of resending the update.
                        refreshLatestState = true;
                        if (isSelected)
                        {
                            ThreadReadStateStatusText = "The update result could not be confirmed. Checking the latest read state…";
                        }

                        return;
                    }

                    if (GetThreadReadStateSequence(thread.Id) != sequence)
                    {
                        // The notification for this same committed receipt can arrive before the
                        // response; only a different receipt is a concurrent change.
                        if (FindThreadRow(thread.Id)?.ReadState is { } displayed && IsSameReadState(displayed, result.State))
                        {
                            if (isSelected)
                            {
                                ThreadReadStateStatusText = completionText;
                            }

                            return;
                        }

                        refreshLatestState = true;
                        if (isSelected)
                        {
                            ThreadReadStateStatusText = "Read state changed during the update. Refreshing the latest state…";
                        }

                        return;
                    }

                    AdvanceThreadReadStateSequence(thread.Id);
                    ApplyThreadReadState(thread.Id, result.State);
                    if (isSelected)
                    {
                        ThreadReadStateStatusText = completionText;
                    }
                }
            }).ConfigureAwait(false);

            if (refreshLatestState)
            {
                await RefreshThreadReadStateAfterUpdateAsync(thread.Id, owner, requestGeneration, result.OutcomeUnknown).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Could not update conversation read state", ex);
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (IsCurrentOwner(owner)
                        && requestGeneration == GetThreadReadStateRequestGeneration(thread.Id)
                        && GetThreadReadStateSequence(thread.Id) == sequence
                        && selectedThreadGeneration == selectionGeneration
                        && string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                    {
                        ThreadReadStateStatusText = "The read-state update could not be confirmed. Refresh the conversation before trying again.";
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    threadReadStateUpdatesInFlight.TryRemove(new KeyValuePair<string, long>(thread.Id, requestGeneration));
                    if (string.Equals(SelectedThread?.Id, thread.Id, StringComparison.Ordinal))
                    {
                        // The controls were last evaluated while this update was in flight.
                        NotifySelectedThreadReadStateChanged();
                    }
                    else
                    {
                        RaiseThreadReadStateCommandStates();
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    // thread/start and thread/resume return only a thread summary, so the row reads its read state
    // once afterwards; otherwise a new or joined conversation has no receipt or explicit actions
    // until a later notification. A newer notification or list snapshot still wins over this read.
    private async Task RefreshThreadReadStateAfterLifecycleAsync(string threadId, OwnerSnapshot owner)
    {
        if (!IsThreadReadStateAvailable)
        {
            return;
        }

        long sequence = GetThreadReadStateSequence(threadId);
        try
        {
            ThreadReadResult latest = await bridge.ReadThreadAsync(
                StampOwner(new ReadThreadRequest { ThreadId = threadId }, owner),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (!IsCurrentOwner(owner)
                        || GetThreadReadStateSequence(threadId) != sequence
                        || !MatchesOwner(latest, owner)
                        || !string.Equals(latest.Thread.Id, threadId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    AdvanceThreadReadStateSequence(threadId);
                    ApplyThreadReadState(threadId, IsThreadReadStateAvailable ? latest.ReadState : null);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Could not read the read state after starting or joining a conversation", ex);
        }
    }

    private async Task RefreshThreadReadStateAfterUpdateAsync(
        string threadId,
        OwnerSnapshot owner,
        long requestGeneration,
        bool outcomeUnknown)
    {
        long sequence = GetThreadReadStateSequence(threadId);
        try
        {
            ThreadReadResult latest = await bridge.ReadThreadAsync(
                StampOwner(new ReadThreadRequest { ThreadId = threadId }, owner),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (!IsCurrentOwner(owner)
                        || requestGeneration != GetThreadReadStateRequestGeneration(threadId)
                        || GetThreadReadStateSequence(threadId) != sequence
                        || !MatchesOwner(latest, owner)
                        || !string.Equals(latest.Thread.Id, threadId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    AdvanceThreadReadStateSequence(threadId);
                    ApplyThreadReadState(threadId, IsThreadReadStateAvailable ? latest.ReadState : null);
                    if (string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
                    {
                        ThreadReadStateStatusText = outcomeUnknown
                            ? "The latest read state was loaded because the update result could not be confirmed. Check it before choosing again."
                            : "Read state synchronized after a concurrent change.";
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Could not refresh read state after an update", ex);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner)
                    && requestGeneration == GetThreadReadStateRequestGeneration(threadId)
                    && string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
                {
                    ThreadReadStateStatusText = outcomeUnknown
                        ? "The update result could not be confirmed and the latest state could not be loaded. Refresh the conversation before trying again."
                        : "Read state changed concurrently and could not be refreshed. Refresh the conversation before trying again.";
                }
            }).ConfigureAwait(false);
        }
    }

    private Task OnThreadAttachmentUpdatedAsync(WorkerNotification<ThreadAttachmentUpdatedEvent> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification) || SelectedThread?.Id != notification.Value.ThreadId)
            {
                return;
            }

            if (notification.Value.Operation == ThreadAttachmentOperation.Deleted)
            {
                deletedAttachmentIds.Add(notification.Value.AttachmentId);
                ThreadAttachmentPresentationViewModel? existing = ThreadAttachments.FirstOrDefault(
                    item => string.Equals(item.Id, notification.Value.AttachmentId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    ThreadAttachments.Remove(existing);
                }
            }
            else
            {
                _ = RefreshAttachmentsAsync();
            }
        });

    private async Task LoadMoreAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ThreadListRequestLease? lease = TryBeginThreadListRequest(owner);
        if (lease is null)
        {
            return;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        HistoryListMetrics? metrics = null;
        try
        {
            await OnUiAsync(RaiseCommandStates).ConfigureAwait(false);
            string? cursor = nextCursor;
            Dictionary<string, long> readStateWatermark = CaptureThreadReadStateSequences();
            long scopeGeneration = Interlocked.Read(ref threadListScopeGeneration);
            long historyGeneration = Interlocked.Read(ref historyManagementGeneration);
            var read = new HistoryRead(lease, scopeGeneration, historyGeneration, CurrentHistoryKey(), readStateWatermark);
            (ThreadPage page, int fetched, bool isFirstPage) = await ReadHistoryPageAsync(
                read, threadListWorkingDirectories, cursor, lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (threadHistoryStateGate)
                {
                    if (!IsCurrentHistoryRead(read, page))
                    {
                        return;
                    }

                    int filtered = AddDistinctThreads(page.Threads);
                    metrics = new HistoryListMetrics(selectedThreadListScopeId, fetched, filtered, ThreadRows.Count);
                    historyHasAdditionalPages = cursor is not null;
                    if (cursor is null)
                    {
                        CacheHistoryPage(read, page, isFirstPage, displayed: true);
                    }
                    ApplyThreadReadStates(page, readStateWatermark);
                    nextCursor = page.NextCursor;
                    initialized = true;
                    RaiseCommandStates();
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            await SetThreadListFailureStatusAsync(owner, "Conversation list loading was canceled. Existing conversations were kept.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Conversation list page failed; keeping existing rows", ex);
            await SetThreadListFailureStatusAsync(owner, "More conversations could not be loaded. Existing conversations were kept; try again.").ConfigureAwait(false);
        }
        finally
        {
            bool reload = EndThreadListRequest(lease);
            LogHistoryTiming("history_refresh_completed", start, metrics);
            await OnUiAsync(RaiseCommandStates).ConfigureAwait(false);
            if (reload)
            {
                await ReloadThreadsAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ReloadThreadsAsync()
    {
        if (settings.ExperimentalApiEnabled && !string.IsNullOrWhiteSpace(HistorySearchText))
        {
            // A refresh queued behind an in-flight list request must preserve the active
            // experimental search instead of replacing its rows with unfiltered data.
            await SearchHistoryAsync().ConfigureAwait(false);
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ThreadListRefreshOutcome outcome = await RefreshCompleteThreadListAsync(
            owner,
            "Conversation list refreshed. Select one to inspect read-only history.",
            lifetime.Token).ConfigureAwait(false);
        if (outcome == ThreadListRefreshOutcome.Busy)
        {
            if (QueueThreadListRefreshIfBusy(owner))
            {
                return;
            }

            outcome = await RefreshCompleteThreadListAsync(
                owner,
                "Conversation list refreshed. Select one to inspect read-only history.",
                lifetime.Token).ConfigureAwait(false);
            if (outcome == ThreadListRefreshOutcome.Busy && !QueueThreadListRefreshIfBusy(owner))
            {
                await SetThreadListFailureStatusAsync(
                    owner,
                    "Conversation list refresh is busy. Try again.").ConfigureAwait(false);
            }

            return;
        }

        if (outcome == ThreadListRefreshOutcome.Failed)
        {
            await SetThreadListFailureStatusAsync(
                owner,
                "Conversation list could not be refreshed. Existing conversations were kept; try again.").ConfigureAwait(false);
        }
    }

    private int AddDistinctThreads(IEnumerable<ThreadSummary> pageThreads)
    {
        int filteredCount = 0;
        var existingIds = new HashSet<string>(Threads.Select(static thread => thread.Id), StringComparer.Ordinal);
        foreach (ThreadSummary thread in pageThreads)
        {
            if (!IsInHistoryScope(thread))
            {
                continue;
            }

            filteredCount++;
            TrackLinkedForkRelationship(thread);

            if (string.IsNullOrWhiteSpace(thread.LinkedParentThreadId) && existingIds.Add(thread.Id))
            {
                Threads.Add(thread);
            }
        }
        return filteredCount;
    }

    private IReadOnlyList<SlashCommandInvocation> CancelMissingThreads(OwnerSnapshot owner)
    {
        if (!IsCurrentOwner(owner))
        {
            return Array.Empty<SlashCommandInvocation>();
        }

        var existingThreadIds = new HashSet<string>(Threads.Select(static thread => thread.Id), StringComparer.Ordinal);
        return slashCommandCoordinator.CancelMissingThreads(existingThreadIds);
    }

    private Task SetThreadListFailureStatusAsync(OwnerSnapshot owner, string message)
        => OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                HistoryStatusText = message;
            }
        });

    internal async Task PopulateModelsAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        await EnsureModelProviderCatalogAsync(owner, callerWillPopulateModels: true).ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return;
        }

        long providerSelectionGeneration = Interlocked.Read(ref modelProviderSelectionGeneration);
        ThreadSummary? selectedThread = SelectedThread;
        string? savedThreadProviderId = selectedThread?.ModelProviderId;
        string? modelListProviderId = savedThreadProviderId;
        string? providerId = selectedThread is null ? selectedModelProviderId : savedThreadProviderId;
        ListModelsResult result;
        try
        {
            result = await bridge.ListModelsAsync(
                StampOwner(new ListModelsRequest { ModelProviderId = modelListProviderId }, owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Model list refresh failed; keeping the last usable model list when available", ex);
            await OnUiAsync(() =>
            {
                if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                {
                    if (!hasLoadedModelCatalogForProvider
                        || !string.Equals(modelCatalogProviderId, providerId, StringComparison.Ordinal))
                    {
                        ResetModelCatalogToBuiltInFallback();
                    }

                    SetModelProviderStatus(
                        DescribeModelProviderFailure(ex),
                        isDefaultOutcome: false,
                        clearAfterModelListSuccess: true);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                "[CODEX MODELS] Failed to query the app-server model list; keeping the last usable model list when available.").ConfigureAwait(false);
            return;
        }

        if (!IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
        {
            return;
        }

        var modelIds = result.Models
            .Select(model => model.Id)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The catalog default may be a hidden preset that the picker list excludes. Make sure it is
        // still offered (and pre-selected) by inserting it at the top of the dropdown when missing.
        bool defaultInjected = false;
        if (!string.IsNullOrWhiteSpace(result.DefaultModel)
            && !modelIds.Contains(result.DefaultModel!, StringComparer.Ordinal))
        {
            modelIds.Insert(0, result.DefaultModel!);
            defaultInjected = true;
        }

        if (modelIds.Count == 0)
        {
            bool clearedStaleModelCatalog = false;
            await OnUiAsync(() =>
            {
                if (!IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                {
                    return;
                }

                if (!hasLoadedModelCatalogForProvider
                    || !string.Equals(modelCatalogProviderId, providerId, StringComparison.Ordinal))
                {
                    ResetModelCatalogToBuiltInFallback();
                }
                else
                {
                    modelCatalog = result;
                    modelCatalogProviderId = providerId;
                    hasLoadedModelCatalogForProvider = true;
                    modelBeforeOwnerChange = null;

                    // This is a successful, authoritative empty response. Remove the selected item
                    // first so a delayed Remote UI null writeback cannot preserve a stale model.
                    if (SelectedModel is { } selectedModel && Models.Contains(selectedModel))
                    {
                        Models.Remove(selectedModel);
                    }

                    SelectedModel = null;
                    Models.Clear();
                    RefreshServiceTiers();
                    UpdateComposerSuggestions(ComposerText);
                    RefreshReasoningEfforts();
                    OnPropertyChanged(nameof(ComposerAdmissionReason));
                    OnPropertyChanged(nameof(HasComposerAdmissionReason));
                    clearedStaleModelCatalog = true;
                }

                if (modelProviderStatusClearsAfterModelListSuccess)
                {
                    SetModelProviderStatus(string.Empty);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                clearedStaleModelCatalog
                    ? "[CODEX MODELS] The app-server returned no models; stale model choices were cleared."
                    : "[CODEX MODELS] The app-server returned no models; built-in fallback choices are being kept.").ConfigureAwait(false);
            return;
        }
        string defaultModelLabel = string.IsNullOrWhiteSpace(result.DefaultModel)
            ? "(none reported)"
            : defaultInjected
                ? $"{result.DefaultModel} (added to list)"
                : result.DefaultModel!;
        await ExtensionDiagnostics.WriteOutputAsync(
            outputChannel,
            $"[CODEX MODELS] Available models ({modelIds.Count}): {string.Join(", ", modelIds)}. Default: {defaultModelLabel}.").ConfigureAwait(false);

        await OnUiAsync(() =>
        {
            if (!IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
            {
                return;
            }

            modelCatalog = result;
            modelCatalogProviderId = providerId;
            hasLoadedModelCatalogForProvider = true;
            string? previousSelection = SelectedModel;
            string? carriedModel = modelBeforeOwnerChange;
            modelBeforeOwnerChange = null;

            // Merge in place instead of Clear+Add: with Remote UI, clearing the list would
            // momentarily invalidate the VS-side ComboBox selection, whose TwoWay binding then
            // asynchronously writes SelectedModel = null back and clobbers the selection set
            // below. Insert new entries and Move existing ones into the catalog's order (both
            // raise granular CollectionChanged notifications that WPF's ComboBox applies without
            // touching the selection), and only then drop stale entries so the proxy-side
            // selection never becomes invalid.
            for (int i = 0; i < modelIds.Count; i++)
            {
                string modelId = modelIds[i];
                int existingIndex = Models.IndexOf(modelId);
                if (existingIndex < 0)
                {
                    Models.Insert(i, modelId);
                }
                else if (existingIndex != i)
                {
                    Models.Move(existingIndex, i);
                }
            }

            if (carriedModel is not null && modelIds.Contains(carriedModel, StringComparer.Ordinal))
            {
                SelectedModel = carriedModel;
            }
            else if (result.DefaultModel is not null && Models.Contains(result.DefaultModel))
            {
                SelectedModel = result.DefaultModel;
            }
            else if (previousSelection is not null && modelIds.Contains(previousSelection, StringComparer.Ordinal))
            {
                SelectedModel = previousSelection;
            }
            else
            {
                SelectedModel = modelIds[0];
            }

            for (int i = Models.Count - 1; i >= 0; i--)
            {
                if (!modelIds.Contains(Models[i], StringComparer.Ordinal))
                {
                    Models.RemoveAt(i);
                }
            }

            RefreshServiceTiers();
            UpdateComposerSuggestions(ComposerText);
            RefreshReasoningEfforts();
            OnPropertyChanged(nameof(ComposerAdmissionReason));
            OnPropertyChanged(nameof(HasComposerAdmissionReason));
            if (carriedModel is not null)
            {
                AddCatalogChangeNotices(carriedModel);
            }

            if (modelProviderStatusClearsAfterModelListSuccess)
            {
                SetModelProviderStatus(string.Empty);
            }
        }).ConfigureAwait(false);
    }

    // After an owner change, each kept selection the new catalog does not offer falls back to the
    // catalog default. The client cannot tell whether the catalog belongs to the new account, so the
    // notices only describe the selection.
    private void AddCatalogChangeNotices(string carriedModel)
    {
        var notices = new List<string>();
        if (!string.Equals(SelectedModel, carriedModel, StringComparison.Ordinal))
        {
            notices.Add($"The model {carriedModel} is not in the current model list, so {SelectedModel ?? "the default model"} is selected.");
        }

        if (settings.ReasoningEffortId.Length > 0 && FindReasoningEffort(settings.ReasoningEffortId) is null)
        {
            notices.Add($"The reasoning effort {settings.ReasoningEffortId} is not offered by {SelectedModel}, so the model default is used.");
        }

        if (settings.ServiceTierId.Length > 0
            && !ServiceTiers.Any(option => string.Equals(option.Id, settings.ServiceTierId, StringComparison.OrdinalIgnoreCase)))
        {
            notices.Add($"The speed {settings.ServiceTierId} is not offered by {SelectedModel}, so the default speed is used.");
        }

        foreach (string notice in notices)
        {
            Items.Add(new ChatItemViewModel("Status", markdown.ToSafeText(notice).Trim(), ConversationEventKind.ItemCompleted));
        }
    }

    private async Task SendAsync()
    {
        if (IsGoalPrimaryMode)
        {
            await StopThreadGoalAsync().ConfigureAwait(false);
            return;
        }

        if (!await VerifyWorkspaceForSendAsync().ConfigureAwait(false))
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        // Typing a normal message supersedes a still-pending prose-detected choice card (the user
        // chose to answer in their own words instead of picking an option).
        UserInputViewModel? activeUserInput = ActiveUserInput;
        if (activeUserInput?.IsSynthetic == true)
        {
            await OnUiAsync(() => RemoveUserInput(activeUserInput)).ConfigureAwait(false);
        }

        string composerSnapshot = ComposerText;
        string text = IsMcpArgumentDraft(composerSnapshot)
            ? composerSnapshot
            : UnescapeFinalFileToken(composerSnapshot);
        SlashCommandParseResult parseResult = slashCommandParser.Parse(text);
        switch (parseResult.Kind)
        {
            case SlashCommandParseKind.Command:
                if (parseResult.Invocation is not null
                    && await ScheduleOrExecuteSlashCommandAsync(parseResult.Invocation).ConfigureAwait(false))
                {
                    await OnUiAsync(() =>
                    {
                        if (IsCurrentOwner(owner) && string.Equals(ComposerText, composerSnapshot, StringComparison.Ordinal))
                        {
                            SetComposerText(string.Empty);
                            if (parseResult.Invocation?.Definition.Id == SlashCommandId.Status)
                            {
                                // Clearing the composer also closes suggestions and clears their announcement.
                                SlashCommands.ShowStatus(LocalizedStrings.Get("SlashCommand.StatusDisplayed"));
                            }
                        }
                    }).ConfigureAwait(false);
                }

                return;

            case SlashCommandParseKind.Unsupported:
            case SlashCommandParseKind.Unknown:
            case SlashCommandParseKind.InputTooLong:
                await ShowSlashFailureAsync(parseResult.ErrorMessage ?? "The slash command could not be parsed.").ConfigureAwait(false);
                return;

            case SlashCommandParseKind.EscapedPrompt:
                text = parseResult.PromptText ?? string.Empty;
                break;
        }

        bool connected = Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;
        await SendMessageAsync(text, clearComposer: true, expectedOwner: connected ? owner : null).ConfigureAwait(false);
    }

    // Core send path, shared by the composer (clearComposer: true) and the synthetic-choice resolver
    // (clearComposer: false), which sends the picked option text as the next turn.
    private async Task SendMessageAsync(string text, bool clearComposer, OwnerSnapshot? expectedOwner = null)
    {
        _ = await SendMessageCoreAsync(text, clearComposer, expectedOwner, null, null).ConfigureAwait(false);
    }

    private async Task<bool?> SendMessageCoreAsync(string text, bool clearComposer, OwnerSnapshot? expectedOwner,
        string? expectedThreadId, long? expectedSelectionGeneration, bool implementPlan = false, bool forceStartTurn = false,
        Action<string>? onThreadCreated = null)
    {
        long workspaceAtSend = Interlocked.Read(ref workspaceRevision);
        bool IsExpectedTargetCurrent() => !WorkspaceChanging && workspaceAtSend == Interlocked.Read(ref workspaceRevision)
            && (expectedSelectionGeneration is null
                ? expectedThreadId is null
                : expectedSelectionGeneration == Interlocked.Read(ref selectedThreadGeneration)
                    && (expectedThreadId is null
                        || string.Equals(SelectedThread?.Id ?? Status.ThreadId ?? string.Empty, expectedThreadId, StringComparison.Ordinal)));

        if (!IsExpectedTargetCurrent())
        {
            return false;
        }

        if (HasPermissionRecoveryHold || !await CanSendWithRecoveredPermissionsAsync(expectedThreadId ?? SelectedThread?.Id).ConfigureAwait(false))
        {
            await ShowSlashFailureAsync("Review the effective permissions before sending.").ConfigureAwait(false);
            return false;
        }

        OwnerSnapshot owner = expectedOwner ?? CaptureOwnerSnapshot();
        if (!IsCurrentOwner(owner) || !IsExpectedTargetCurrent())
        {
            return false;
        }
        if (SelectedThread is not null && !IsThreadJoined)
        {
            await ShowSlashFailureAsync("This conversation is read-only. Join it explicitly before sending.").ConfigureAwait(false);
            return false;
        }
        if (HasPendingSkill && Status.State is WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
        {
            await ShowSlashStatusAsync("A skill is pending. Wait for the current turn or remove the skill chip before sending.").ConfigureAwait(false);
            return false;
        }

        if (Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        {
            // Not connected yet: this is the user's first send with no solution/folder open.
            // Resolve (prompting for a working directory if needed) and connect before
            // sending. Leave the composer text intact if the user cancels the prompt or the
            // connection fails, so nothing is lost.
            bool connected = await ConnectAsync().ConfigureAwait(false);
            if (!connected || !IsExpectedTargetCurrent())
            {
                return false;
            }
            if (expectedOwner is null)
            {
                owner = CaptureOwnerSnapshot();
            }
        }

        if (string.IsNullOrWhiteSpace(text)
            && (Status.TurnId is not null || (!HasPendingAttachments && !HasPendingSkill)))
        {
            return false;
        }

        CreatedThreadApprovalContext? created = null;
        if (expectedThreadId is null && SelectedThread is null)
        {
            created = await CreateThreadAsync(onThreadCreated: onThreadCreated).ConfigureAwait(false);
            if (created is null)
            {
                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync("The message was not sent because the new conversation could not be selected.").ConfigureAwait(false);
                }
                return false;
            }

            if (expectedSelectionGeneration is not null)
            {
                // Creating the requested new conversation intentionally changes selection once.
                expectedSelectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
            }
        }

        string? targetThreadId = expectedThreadId ?? created?.ThreadId ?? SelectedThread?.Id;
        if (targetThreadId is null || !IsExpectedTargetCurrent())
        {
            return false;
        }
        IWorkerBridge turnBridge = bridge;

        if (WorkspaceChanging || !IsCurrentOwner(owner) || IsRecovering || !ReferenceEquals(bridge, turnBridge))
        {
            return false;
        }

        if (forceStartTurn || Status.TurnId is null)
        {
            if (GetCollaborationModeBlocker(targetThreadId, forcePlanMode: false) is { } blocker)
            {
                await ShowSlashFailureAsync($"The message was not sent. {blocker}").ConfigureAwait(false);
                return false;
            }

            string displayText = string.IsNullOrWhiteSpace(text)
                ? HasPendingSkill
                    ? $"Invoked skill: {PendingSkills[0].DisplayName}."
                    : PendingAttachments.Count == 1 ? "Attached 1 file." : $"Attached {PendingAttachments.Count} files."
                : markdown.ToSafeText(text);
            ChatItemViewModel? optimisticItem = null;
            long modeRevision = Interlocked.Read(ref selectedModeRevision);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && !IsRecovering && ReferenceEquals(bridge, turnBridge))
                {
                    optimisticItem = new ChatItemViewModel("You", displayText, ConversationEventKind.ItemStarted)
                    {
                        ThreadId = targetThreadId,
                        StatePartitionFingerprint = owner.StatePartitionFingerprint,
                        OwnerGeneration = owner.OwnerGeneration,
                        ConnectionGeneration = owner.ConnectionGeneration,
                    };
                    Items.Add(optimisticItem);
                }
            }).ConfigureAwait(false);
            (StartTurnRequest request, ThreadApprovalDispatchFence? approvalFence) = await CreateStartTurnRequestAsync(
                targetThreadId,
                text,
                forcePlanMode: false, implementPlan: implementPlan).ConfigureAwait(false);
            CreatedThreadApprovalContext? resolvedCreation = null;
            if (created is not null)
            {
                CreatedThreadApprovalContext captured = created;
                await OnUiAsync(() => resolvedCreation = ResolveCreatedThreadApprovalContext(captured)).ConfigureAwait(false);
            }
            if (created is not null && (resolvedCreation is null || approvalFence is null || approvalFence.Owner != resolvedCreation.Owner
                || approvalFence.ThreadId != resolvedCreation.ThreadId || approvalFence.ThreadGeneration != resolvedCreation.Generation
                || approvalFence.SelectionRevision != resolvedCreation.Revision))
            {
                if (optimisticItem is not null)
                {
                    await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                }
                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync("The message was not sent because the conversation or permission selection changed.").ConfigureAwait(false);
                }
                return false;
            }
            if (WorkspaceChanging || !IsCurrentOwner(owner) || IsRecovering || !ReferenceEquals(bridge, turnBridge))
            {
                if (optimisticItem is not null)
                {
                    await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                }

                return false;
            }

            StampOwner(request, owner);
            Guid operationId = Guid.NewGuid();
            try
            {
                bool dispatchAllowed = false;
                await OnUiAsync(() =>
                {
                    lock (permissionRecoveryGate)
                    {
                        if (WorkspaceChanging || !IsCurrentOwner(owner) || IsRecovering || !ReferenceEquals(bridge, turnBridge)
                            || modeRevision != Interlocked.Read(ref selectedModeRevision)
                            || !IsExpectedTargetCurrent() || (forceStartTurn && Status.TurnId is not null)
                            || approvalFence is null || !CanDispatchThreadApproval(approvalFence)
                            || !TryBeginPermissionRecovery(operationId, targetThreadId, request))
                        {
                            return;
                        }

                        if (optimisticItem is not null)
                        {
                            inFlightMutations[operationId] = optimisticItem;
                        }
                        RecordThreadApprovalDispatch(request);
                        BeginLocalTurnStart(operationId, owner, targetThreadId);
                        dispatchAllowed = true;
                    }
                }).ConfigureAwait(false);
                if (!dispatchAllowed)
                {
                    if (optimisticItem is not null)
                    {
                        await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                    }

                    await ShowThreadApprovalDispatchBlockedAsync(owner, targetThreadId).ConfigureAwait(false);
                    return false;
                }

                string startedTurnId = await turnBridge.StartTurnAsync(request, lifetime.Token).ConfigureAwait(false);
                await OnUiAsync(() =>
                {
                    EndPermissionRecovery(operationId, outcomeUnknown: false);
                    if (IsCurrentOwner(owner))
                    {
                        if (implementPlan)
                        {
                            SetPlanModeForThread(targetThreadId, false);
                        }
                        RecordStartedTurnMode(request, startedTurnId);
                    }

                    AcknowledgeLocalTurnStart(operationId, owner, targetThreadId, startedTurnId);

                    if (IsCurrentOwner(owner)
                        && SelectedThread?.Id == targetThreadId
                        && optimisticItem is not null
                        && Items.Contains(optimisticItem))
                    {
                        optimisticItem.ThreadId = targetThreadId;
                        optimisticItem.TurnId = startedTurnId;
                        optimisticItem.OwnerGeneration = owner.OwnerGeneration;
                        optimisticItem.ConnectionGeneration = owner.ConnectionGeneration;
                    }
                }).ConfigureAwait(false);
                await OnUiAsync(() => inFlightMutations.Remove(operationId)).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == WorkerErrorCodes.AttachmentRejected)
            {
                await OnUiAsync(() => inFlightMutations.Remove(operationId)).ConfigureAwait(false);
                if (!IsCurrentOwner(owner))
                {
                    return false;
                }

                if (optimisticItem is not null)
                {
                    await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                }

                // The Worker rejects an attachment a remote app-server cannot read (outside the
                // mapped local root) before the turn starts, so nothing was sent. Show the reason
                // and keep the chips so the user can remove or move the file.
                await ShowSlashFailureAsync($"The message was not sent: {ex.Message}").ConfigureAwait(false);
                return false;
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == WorkerErrorCodes.SkillRejected)
            {
                await OnUiAsync(() => inFlightMutations.Remove(operationId)).ConfigureAwait(false);
                if (optimisticItem is not null)
                {
                    await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                }

                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync($"The selected skill is no longer available: {ex.Message}").ConfigureAwait(false);
                }

                return false;
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode is WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected)
            {
                await OnUiAsync(() => inFlightMutations.Remove(operationId)).ConfigureAwait(false);
                if (optimisticItem is not null)
                {
                    await OnUiAsync(() => Items.Remove(optimisticItem)).ConfigureAwait(false);
                }

                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync($"The message was rejected before it was sent: {ex.Message}").ConfigureAwait(false);
                }

                return false;
            }
            catch (WorkerRpcUnavailableException)
            {
                await OnUiAsync(() =>
                {
                    inFlightMutations.Remove(operationId);
                    if (optimisticItem is not null)
                    {
                        Items.Remove(optimisticItem);
                    }
                }).ConfigureAwait(false);

                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync("The message was not sent because the Worker connection is restarting. Wait for it to reconnect, then try again.").ConfigureAwait(false);
                }

                return false;
            }
            catch (OperationCanceledException ex)
            {
                await ShowStartTurnOutcomeUnknownAsync(operationId, owner, ex).ConfigureAwait(false);
                return null;
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == WorkerErrorCodes.UpstreamOperationFailed)
            {
                await ShowStartTurnOutcomeUnknownAsync(operationId, owner, ex).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                await ShowStartTurnOutcomeUnknownAsync(operationId, owner, ex).ConfigureAwait(false);
                return null;
            }
            finally
            {
                await OnUiAsync(() =>
                {
                    EndPermissionRecovery(operationId, outcomeUnknown: false);
                    CompletePendingLocalTurnStart(operationId);
                }).ConfigureAwait(false);
            }

            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner))
                {
                    return;
                }

                ClearSentAttachments(request.Attachments);
                ClearSentSkill(request.Skill);
                ConsumeNextTurnSettings(request);
            }).ConfigureAwait(false);
        }
        else
        {
            bool dispatchAllowed = false;
            var optimisticItem = new ChatItemViewModel("You", markdown.ToSafeText(text), ConversationEventKind.ItemStarted)
            {
                ThreadId = targetThreadId,
                TurnId = Status.TurnId,
                StatePartitionFingerprint = owner.StatePartitionFingerprint,
                OwnerGeneration = owner.OwnerGeneration,
                ConnectionGeneration = owner.ConnectionGeneration,
            };
            Guid operationId = Guid.NewGuid();
            await OnUiAsync(() =>
            {
                if (WorkspaceChanging || !IsCurrentOwner(owner) || IsRecovering || !ReferenceEquals(bridge, turnBridge)
                    || !IsExpectedTargetCurrent())
                {
                    return;
                }

                Items.Add(optimisticItem);
                inFlightMutations[operationId] = optimisticItem;
                dispatchAllowed = true;
            }).ConfigureAwait(false);
            if (!dispatchAllowed)
            {
                return false;
            }

            try
            {
                await turnBridge.SteerTurnAsync(
                    StampOwner(new SteerTurnRequest { ThreadId = targetThreadId, ExpectedTurnId = Status.TurnId, Text = text }, owner),
                    lifetime.Token).ConfigureAwait(false);
                await OnUiAsync(() => inFlightMutations.Remove(operationId)).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode is WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected)
            {
                await OnUiAsync(() =>
                {
                    inFlightMutations.Remove(operationId);
                    Items.Remove(optimisticItem);
                }).ConfigureAwait(false);

                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync($"The message was rejected before it was sent: {ex.Message}").ConfigureAwait(false);
                }

                return false;
            }
            catch (WorkerRpcUnavailableException)
            {
                await OnUiAsync(() =>
                {
                    inFlightMutations.Remove(operationId);
                    Items.Remove(optimisticItem);
                }).ConfigureAwait(false);

                if (IsCurrentOwner(owner))
                {
                    await ShowSlashFailureAsync("The message was not sent because the Worker connection is restarting. Wait for it to reconnect, then try again.").ConfigureAwait(false);
                }

                return false;
            }
            catch (Exception ex)
            {
                await OnUiAsync(() =>
                {
                    if (inFlightMutations.Remove(operationId))
                    {
                        optimisticItem.MarkDeliveryUnknown();
                    }
                }).ConfigureAwait(false);
                await ShowSlashFailureAsync("Delivery is unknown. The message was not retried. Review the transcript and composer before sending again.").ConfigureAwait(false);
                ExtensionDiagnostics.Write("Turn steer outcome is unknown after dispatch", ex);
                return null;
            }
        }

        if (clearComposer)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    SetComposerText(string.Empty);
                }
            }).ConfigureAwait(false);
        }

        return true;
    }

    private async Task ShowStartTurnOutcomeUnknownAsync(Guid operationId, OwnerSnapshot owner, Exception exception)
    {
        await OnUiAsync(() =>
        {
            EndPermissionRecovery(operationId, outcomeUnknown: true);
            NotifyPermissionRecoveryChanged();
            if (inFlightMutations.Remove(operationId, out ChatItemViewModel? item))
            {
                item.MarkDeliveryUnknown();
            }

            MarkLocalTurnStartOutcomeUnknown(operationId);
            if (IsCurrentOwner(owner))
            {
                RecoveryStatusText = "Message delivery outcome is unknown. The request was not retried.";
            }
        }).ConfigureAwait(false);

        if (IsCurrentOwner(owner))
        {
            await ShowSlashFailureAsync(
                "Delivery is unknown. The message was not retried. Review the transcript and composer before sending again.").ConfigureAwait(false);
        }

        ExtensionDiagnostics.Write("Turn start outcome is unknown after dispatch", exception);
    }

    private async Task<(StartTurnRequest Request, ThreadApprovalDispatchFence? Fence)> CreateStartTurnRequestAsync(
        string threadId,
        string text,
        bool forcePlanMode,
        bool implementPlan = false)
    {
        ThreadApprovalDispatchFence? fence = null;
        ApprovalModeOption? approvalMode = null;
        await OnUiAsync(() =>
        {
            lock (threadApprovalSelectionGate)
            {
                fence = CaptureThreadApprovalDispatch(threadId);
                approvalMode = selectedApprovalMode;
            }
        }).ConfigureAwait(false);
        bool useReportedPermissions = fence?.UsesReported == true;
        bool isChat = fence?.IsChat == true;
        bool isPlanModeEnabled = !implementPlan && (forcePlanMode || GetPlanModeForThread(threadId));
        string? model = SelectedModel;
        // Callers check GetCollaborationModeBlocker first, so a required mode always has a model
        // and Plan mode is only requested on a connection that negotiated experimentalApi.
        bool sendCollaborationMode = IsPlanModeAvailable && !string.IsNullOrWhiteSpace(model);
        AttachmentInfo[] attachments = PendingAttachments
            .Select(attachment => new AttachmentInfo
            {
                Path = attachment.FullPath,
                Kind = IsImageAttachment(attachment.FullPath) ? "image" : "mention",
            })
            .ToArray();
        IdeContextInfo? ideContext = ideContextEnabled
            ? await IdeContextCaptureService.CaptureAsync(
                workingDirectory,
                AsyncCommand.CurrentClientContext,
                lifetime.Token,
                observedWorkspace?.Path).ConfigureAwait(false)
            : null;
        TurnSettingResolution reasoning = ResolveReasoningSetting(threadId);
        TurnSettingResolution serviceTier = ResolveServiceTierSetting(threadId);
        string? modelProviderId = string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
            ? SelectedThread?.ModelProviderId
            : null;
        return (StampOwner(new StartTurnRequest
        {
            ThreadId = threadId,
            ModelProviderId = modelProviderId,
            Text = text,
            Model = model,
            ApprovalPolicy = useReportedPermissions ? null : isChat ? "never" : approvalMode?.ApprovalPolicy,
            ApprovalsReviewer = useReportedPermissions ? null : isChat ? "user" : approvalMode?.ApprovalsReviewer,
            SandboxMode = useReportedPermissions ? null : isChat ? "readOnly" : approvalMode?.SandboxMode,
            Permissions = useReportedPermissions || isChat ? null : approvalMode?.Permissions,
            HasEffort = reasoning.HasValue,
            Effort = reasoning.Value,
            HasServiceTier = serviceTier.HasValue,
            ServiceTier = serviceTier.Value,
            CollaborationMode = sendCollaborationMode
                ? new CollaborationModeInfo
                {
                    Mode = isPlanModeEnabled ? "plan" : "default",
                    Model = model!,
                    ReasoningEffort = reasoning.Value,
                }
                : null,
            IdeContext = ideContext,
            Attachments = attachments,
            Skill = PendingSkills.FirstOrDefault()?.Invocation,
        }), fence);
    }

    // A connection that negotiated experimentalApi sends an explicit collaboration mode on every
    // turn so disabling Plan mode reliably returns to default; that mode carries a required model.
    private string? GetCollaborationModeBlocker(string threadId, bool forcePlanMode)
    {
        bool isPlanModeEnabled = forcePlanMode || GetPlanModeForThread(threadId);
        if (isPlanModeEnabled && !IsPlanModeAvailable)
        {
            return PlanModeHelpText;
        }

        return IsPlanModeAvailable && string.IsNullOrWhiteSpace(SelectedModel)
            ? "Select a model before starting a turn. The collaboration mode requires one."
            : null;
    }

    // Next-turn settings apply to exactly one started turn. Compare against the request so a
    // value re-queued while the turn was starting survives for the following turn.
    private void ConsumeNextTurnSettings(StartTurnRequest request)
    {
        if (pendingReasoningByThread.TryGetValue(request.ThreadId, out PendingReasoningOverride reasoningPending)
            && request.HasEffort
            && string.Equals(reasoningPending.Effort, request.Effort, StringComparison.Ordinal))
        {
            pendingReasoningByThread.Remove(request.ThreadId);
            reasoningRestoreByThread[request.ThreadId] = reasoningPending.RestoreEffort;
        }
        else if (reasoningRestoreByThread.TryGetValue(request.ThreadId, out string? reasoningRestore)
            && request.HasEffort
            && string.Equals(reasoningRestore, request.Effort, StringComparison.Ordinal))
        {
            reasoningRestoreByThread.Remove(request.ThreadId);
        }

        if (pendingServiceTierByThread.TryGetValue(request.ThreadId, out PendingServiceTierOverride? pending)
            && request.HasServiceTier
            && string.Equals(pending.Tier, request.ServiceTier, StringComparison.Ordinal))
        {
            pendingServiceTierByThread.Remove(request.ThreadId);
            serviceTierRestoreByThread[request.ThreadId] = pending.RestoreTier;
        }
        else if (serviceTierRestoreByThread.TryGetValue(request.ThreadId, out string? restore)
            && request.HasServiceTier
            && string.Equals(restore, request.ServiceTier, StringComparison.Ordinal))
        {
            serviceTierRestoreByThread.Remove(request.ThreadId);
        }
    }

    private TurnSettingResolution ResolveServiceTierSetting(string threadId)
    {
        if (pendingServiceTierByThread.TryGetValue(threadId, out PendingServiceTierOverride? pending))
        {
            if (SelectedModelSupportsServiceTier(pending.Tier))
            {
                return new TurnSettingResolution(true, pending.Tier);
            }
        }

        if (serviceTierRestoreByThread.TryGetValue(threadId, out string? restore))
        {
            if (restore is null || SelectedModelSupportsServiceTier(restore))
            {
                return new TurnSettingResolution(true, restore);
            }
        }

        if (modelCommandServiceTier is not null)
        {
            return new TurnSettingResolution(true, modelCommandServiceTier);
        }

        ServiceTierOption? configured = ServiceTiers.FirstOrDefault(option =>
            option.Id.Length > 0
            && string.Equals(option.Id, settings.ServiceTierId, StringComparison.OrdinalIgnoreCase));
        return configured is null
            ? new TurnSettingResolution(false, null)
            : new TurnSettingResolution(true, configured.Id);
    }

    private bool SelectedModelSupportsServiceTier(string tier)
        => GetSelectedModelInfo()?.ServiceTiers.Any(option =>
            string.Equals(option.Id, tier, StringComparison.OrdinalIgnoreCase)) == true;

    private string? GetEffectiveServiceTier(string threadId)
    {
        ThreadSummary? thread = SelectedThread;
        if (thread is not null && string.Equals(thread.Id, threadId, StringComparison.Ordinal))
        {
            return thread.EffectiveServiceTier;
        }

        return string.Equals(Status.ThreadId, threadId, StringComparison.Ordinal)
            ? Status.EffectiveServiceTier
            : null;
    }

    private sealed record PendingServiceTierOverride(string Tier, string? RestoreTier);

    private readonly record struct TurnSettingResolution(bool HasValue, string? Value);

    private void UpdateComposerSuggestions(string text)
    {
        ClearMcpDismissalIfDraftChanged(text);
        InvalidateMcpCompletion();
        if (TryGetFileSuggestionQuery(text, out string query))
        {
            SlashCommands.CloseSuggestions();
            QueueFileSuggestionRefresh(query);
            return;
        }

        CancelFileSuggestionRefresh();
        FileSuggestions.CloseSuggestions();

        if (SlashCommands.HasActiveCommand)
        {
            return;
        }

        if (TryShowSlashArgumentCompletions(text))
        {
            return;
        }

        if (string.IsNullOrEmpty(text)
            || text[0] != '/'
            || text.StartsWith("//", StringComparison.Ordinal))
        {
            SlashCommands.CloseSuggestions();
            return;
        }

        int separator = text.IndexOfAny([' ', '\t', '\r', '\n']);
        string filter = separator < 0 ? text : text[..separator];
        IReadOnlyList<SlashCommandSuggestionDescriptor> builtIns = slashCommandCatalog
            .Filter(filter)
            .Select(CreateSlashCommandSuggestion)
            .ToArray();
        bool requiresSkillRefresh = skillsSnapshot is null
            || timeProvider.GetUtcNow() >= skillsSnapshotExpiresAt;
        if (requiresSkillRefresh)
        {
            skillsRefreshPending = true;
        }

        UnifiedSlashSuggestionSnapshot suggestionSnapshot = BuildUnifiedSlashSuggestions(builtIns, text[1..]);
        skillSelections = suggestionSnapshot.SkillSelections;
        SlashCommands.ShowSuggestions(suggestionSnapshot.Suggestions);
        if (requiresSkillRefresh)
        {
            _ = EnsureSkillsLoadedAsync();
        }
    }

    private static (int Start, int End, bool HasNewThreadOption) GetCompletionToken(
        string text, int commandEnd, SlashCommandId command)
    {
        int start = commandEnd;
        bool hasNewThreadOption = false;
        while (true)
        {
            while (start < text.Length && char.IsWhiteSpace(text[start]))
            {
                start++;
            }

            int end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            if (command != SlashCommandId.Review || hasNewThreadOption || end == text.Length
                || !text.AsSpan(start, end - start).Equals(SlashCommandArgumentParser.NewThreadOption, StringComparison.OrdinalIgnoreCase))
            {
                return (start, end, hasNewThreadOption);
            }

            hasNewThreadOption = true;
            start = end;
        }
    }

    private bool TryShowSlashArgumentCompletions(string text)
    {
        int commandEnd = text.IndexOfAny([' ', '\t', '\r', '\n']);
        if (commandEnd <= 1 || text[0] != '/' || text.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        string commandName = text.Substring(1, commandEnd - 1);
        if (!slashCommandCatalog.TryFind(commandName, out SlashCommandDefinition? definition)
            || definition is null)
        {
            return false;
        }

        if (definition.Id == SlashCommandId.Mcp)
        {
            return ShowMcpArgumentCompletions(text, commandEnd);
        }

        if (definition.Id is not (SlashCommandId.Goal
                or SlashCommandId.Review
                or SlashCommandId.Model
                or SlashCommandId.Reasoning
                or SlashCommandId.Permissions))
        {
            return false;
        }

        var (argumentStart, argumentEnd, hasNewThreadOption) = GetCompletionToken(text, commandEnd, definition.Id);
        string argumentPrefix = text.Substring(argumentStart, argumentEnd - argumentStart);
        SlashCommandSuggestionDescriptor command = CreateSlashCommandSuggestion(definition);
        SlashCommandOptionDescriptor[] choices = command.Options?.ToArray() ?? [];
        if (hasNewThreadOption)
        {
            choices = choices.Where(static choice => choice.Value != SlashCommandArgumentParser.NewThreadOption).ToArray();
        }

        if (choices.Any(choice => string.Equals(choice.Value, argumentPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            SlashCommands.CloseSuggestions();
            return true;
        }

        if (!command.IsAvailable || choices.Length == 0)
        {
            SlashCommands.ShowSuggestions(
            [
                new SlashCommandSuggestionDescriptor(
                    command.CommandName,
                    command.UnavailableReason.Length > 0
                        ? command.UnavailableReason
                        : LocalizedStrings.Get("SlashCommand.ArgumentNoMatches"),
                    IsAvailable: true,
                    IsSelectable: false),
            ]);
            return true;
        }

        SlashCommandOptionDescriptor[] matches = choices
            .Where(choice => argumentPrefix.Length == 0
                || choice.Value.StartsWith(argumentPrefix, StringComparison.OrdinalIgnoreCase)
                || choice.DisplayText.StartsWith(argumentPrefix, StringComparison.OrdinalIgnoreCase))
            .Take(9)
            .ToArray();
        if (matches.Length == 0)
        {
            SlashCommands.ShowSuggestions([]);
            if (definition.Id is not (SlashCommandId.Review or SlashCommandId.Goal))
            {
                SlashCommands.ShowStatus(LocalizedStrings.Get("SlashCommand.ArgumentNoMatches"));
            }
            return true;
        }

        SlashCommands.ShowSuggestions(matches.Select(choice => new SlashCommandSuggestionDescriptor(
            choice.Value,
            choice.Description,
            IsArgumentCompletion: true,
            ArgumentValue: choice.Value,
            CompletionSourceText: text)));
        return true;
    }

    private void AcceptSlashArgumentCompletion(SlashCommandSuggestionViewModel suggestion)
    {
        if (!string.Equals(ComposerText, suggestion.CompletionSourceText, StringComparison.Ordinal))
        {
            UpdateComposerSuggestions(ComposerText);
            SlashCommands.ShowStatus(LocalizedStrings.Get("SlashCommand.ArgumentChanged"));
            return;
        }

        string text = suggestion.CompletionSourceText;
        int commandEnd = text.IndexOfAny([' ', '\t', '\r', '\n']);
        if (commandEnd <= 1 || !slashCommandCatalog.TryFind(text[1..commandEnd], out SlashCommandDefinition? definition)
            || definition is null)
        {
            return;
        }

        if (definition.Id == SlashCommandId.Mcp)
        {
            if (!CanStartMcpLogin() || !SlashCommands.Suggestions.Contains(suggestion))
            {
                return;
            }

            McpCommandArgumentParser.TryGetCompletion(text, commandEnd, out int start, out int end, out _, out bool serverArgument);
            string replacement = !serverArgument && end < text.Length && char.IsWhiteSpace(text[end])
                ? suggestion.ArgumentValue.TrimEnd()
                : suggestion.ArgumentValue;
            SetComposerText(string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(end)));
            if (serverArgument)
            {
                SlashCommands.CloseSuggestions();
            }
            return;
        }

        var (argumentStart, argumentEnd, _) = GetCompletionToken(text, commandEnd, definition.Id);
        SetComposerText(string.Concat(
            text.AsSpan(0, argumentStart),
            suggestion.ArgumentValue,
            text.AsSpan(argumentEnd)));
        SlashCommands.CloseSuggestions();
    }

    private UnifiedSlashSuggestionSnapshot BuildUnifiedSlashSuggestions(
        IReadOnlyList<SlashCommandSuggestionDescriptor> builtIns,
        string skillQuery)
    {
        var selections = new Dictionary<string, SkillInfo>(StringComparer.Ordinal);
        int skillCapacity = skillsSnapshot?.Skills.Count ?? 0;
        var result = new List<SlashCommandSuggestionDescriptor>(builtIns.Count + skillCapacity + 4);
        result.AddRange(builtIns);
        result.Add(new SlashCommandSuggestionDescriptor(
            "Skills",
            "Structured skill invocation",
            IsAvailable: true,
            IsSkill: false,
            IsSelectable: false));

        if (skillsSnapshot is null)
        {
            if (!string.IsNullOrWhiteSpace(skillsLoadFailure))
            {
                result.Add(new SlashCommandSuggestionDescriptor(
                    "Skills temporarily unavailable",
                    skillsLoadFailure,
                    IsAvailable: true,
                    IsSelectable: false));
                return new UnifiedSlashSuggestionSnapshot(result, selections);
            }

            result.Add(new SlashCommandSuggestionDescriptor(
                "Loading skills…",
                "Fetching the skill catalog.",
                IsAvailable: true,
                IsSelectable: false));
            return new UnifiedSlashSuggestionSnapshot(result, selections);
        }

        if (!skillsSnapshot.IsSupported)
        {
            result.Add(new SlashCommandSuggestionDescriptor(
                "Skills unavailable",
                skillsSnapshot.UnavailableReason ?? "This app-server does not expose skills.",
                IsAvailable: true,
                IsSelectable: false));
            return new UnifiedSlashSuggestionSnapshot(result, selections);
        }

        SkillInfo[] uniqueSkills = skillsSnapshot.Skills
            .GroupBy(skill => string.Concat(skill.Name, "\0", skill.Scope, "\0", skill.Path), StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        SkillInfo[] matches = uniqueSkills
            .Where(skill => SkillMatches(skill, skillQuery))
            .OrderBy(skill => SkillRank(skill, skillQuery))
            .ThenByDescending(skill => skill.Enabled)
            .ThenBy(skill => ScopeRank(skill.Scope))
            .ThenBy(skill => skill.DisplayName ?? skill.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(skill => skill.Name, StringComparer.Ordinal)
            .ThenBy(skill => skill.Path, StringComparer.Ordinal)
            .ToArray();
        Dictionary<(string Name, string Scope), SkillInfo[]> pathCollisions = uniqueSkills
            .GroupBy(skill => (skill.Name, skill.Scope))
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(skill => skill.Path, StringComparer.Ordinal).ToArray());

        foreach (SkillInfo skill in matches)
        {
            string id = $"skill-{skillsSnapshot.Generation}-{Interlocked.Increment(ref skillSelectionSequence)}";
            bool isLiveCatalog = !skillsRefreshPending
                && !skillsSnapshot.IsStale
                && skillsSnapshot.Generation >= minimumSkillsGeneration;
            bool canSelect = isLiveCatalog && skill.Enabled;
            if (canSelect)
            {
                selections[id] = skill;
            }

            string displayName = string.IsNullOrWhiteSpace(skill.DisplayName) ? skill.Name : skill.DisplayName!;
            SkillInfo[] pathCollision = pathCollisions[(skill.Name, skill.Scope)];
            string scopeLabel = FormatSkillScope(skill.Scope);
            if (pathCollision.Length > 1)
            {
                int ordinal = Array.FindIndex(pathCollision, candidate => string.Equals(candidate.Path, skill.Path, StringComparison.Ordinal)) + 1;
                scopeLabel = $"{scopeLabel} {ordinal} of {pathCollision.Length}";
            }

            if (!isLiveCatalog)
            {
                scopeLabel = $"{scopeLabel} · Cached";
            }

            result.Add(new SlashCommandSuggestionDescriptor(
                $"/{displayName}",
                skill.Description,
                IsAvailable: canSelect,
                UnavailableReason: !isLiveCatalog
                    ? "Cached skill metadata cannot be selected until the catalog refresh completes."
                    : skill.Enabled ? string.Empty : "Skill is disabled.",
                IsSkill: true,
                ScopeLabel: scopeLabel,
                SelectionId: id,
                BrandColor: skill.BrandColor ?? string.Empty,
                IsSelectable: canSelect));
        }

        if (matches.Length == 0)
        {
            result.Add(new SlashCommandSuggestionDescriptor(
                "No matching skills",
                "Try the skill name or description.",
                IsAvailable: true,
                IsSelectable: false));
        }

        if (skillsRefreshPending)
        {
            result.Add(new SlashCommandSuggestionDescriptor(
                "Cached skill catalog",
                "Showing cached skills while the Worker refreshes the catalog in the background.",
                IsAvailable: true,
                IsSelectable: false));
        }
        else if (!string.IsNullOrWhiteSpace(skillsLoadFailure))
        {
            result.Add(new SlashCommandSuggestionDescriptor(
                "Skill refresh failed",
                $"{skillsLoadFailure} Cached skills remain visible; reopen the menu later to retry.",
                IsAvailable: true,
                IsSelectable: false));
        }

        if (skillsSnapshot.IsTruncated)
        {
            result.Add(new SlashCommandSuggestionDescriptor(
                "Skill catalog incomplete",
                "Showing every skill returned by the Worker; additional app-server skills were omitted by its safety limit.",
                IsAvailable: true,
                IsSelectable: false));
        }

        return new UnifiedSlashSuggestionSnapshot(result, selections);
    }

    private async Task EnsureSkillsLoadedAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        Task load = skillsLoadTask ??= LoadSkillsAsync();
        try
        {
            await load.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Skill discovery failed.", ex);
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner) || !ReferenceEquals(skillsLoadTask, load))
                {
                    return;
                }

                skillsRefreshPending = false;
                skillsLoadFailure = markdown.ToSafeText(ex.Message).Trim();
                skillsSnapshotExpiresAt = timeProvider.GetUtcNow().AddSeconds(60);
                if (!string.IsNullOrEmpty(ComposerText) && ComposerText[0] == '/')
                {
                    UpdateComposerSuggestions(ComposerText);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (IsCurrentOwner(owner) && ReferenceEquals(skillsLoadTask, load))
            {
                skillsLoadTask = null;
            }
        }
    }

    private async Task LoadSkillsAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        bool forceReload = skillsSnapshot is not null
            && minimumSkillsGeneration > skillsSnapshot.Generation;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            ListSkillsResult result = await bridge.ListSkillsAsync(StampOwner(new ListSkillsRequest { ForceReload = forceReload }, owner), lifetime.Token).ConfigureAwait(false);
            if (!IsCurrentOwner(owner))
            {
                return;
            }
            bool accepted = false;
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner))
                {
                    return;
                }

                long currentGeneration = skillsSnapshot?.Generation ?? long.MinValue;
                if (result.Generation < minimumSkillsGeneration
                    || result.Generation < currentGeneration
                    || (result.Generation == currentGeneration
                        && result.IsStale
                        && skillsSnapshot?.IsStale == false))
                {
                    return;
                }

                accepted = true;
                skillsLoadFailure = null;
                skillsSnapshot = result;
                minimumSkillsGeneration = Math.Max(minimumSkillsGeneration, result.Generation);
                skillsRefreshPending = result.IsStale;
                skillsSnapshotExpiresAt = timeProvider.GetUtcNow().AddSeconds(60);
                if (!string.IsNullOrEmpty(ComposerText)
                    && ComposerText[0] == '/'
                    && !ComposerText.StartsWith("//", StringComparison.Ordinal))
                {
                    UpdateComposerSuggestions(ComposerText);
                }
            }).ConfigureAwait(false);

            if (accepted)
            {
                return;
            }

            // Only a generation mismatch retries here. A stale cache result is final for this
            // call because the Worker owns its single background refresh and emits skills/changed
            // after that refresh succeeds.
            forceReload = true;
        }

        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            skillsRefreshPending = false;
            skillsLoadFailure = "The cached skill catalog could not be refreshed.";
            skillsSnapshotExpiresAt = timeProvider.GetUtcNow().AddSeconds(60);
            if (!string.IsNullOrEmpty(ComposerText)
                && ComposerText[0] == '/'
                && !ComposerText.StartsWith("//", StringComparison.Ordinal))
            {
                UpdateComposerSuggestions(ComposerText);
            }
        }).ConfigureAwait(false);
    }

    private Task OnSkillsChangedAsync(WorkerNotification<SkillsChangedEvent> notification)
        // Worker notifications arrive on the StreamJsonRpc dispatch thread; mutating
        // skillsRefreshPending/skillsLoadFailure and rebuilding SlashCommands.Suggestions
        // from that thread races with LoadSkillsAsync's own OnUiAsync-marshaled writes and
        // touches Remote UI-bound collections off the UI thread.
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            SkillsChangedEvent value = notification.Value;
            minimumSkillsGeneration = Math.Max(minimumSkillsGeneration, value.Generation);
            skillsRefreshPending = true;
            skillsLoadFailure = null;
            skillsSnapshotExpiresAt = default;
            if (!string.IsNullOrEmpty(ComposerText) && ComposerText[0] == '/')
            {
                UpdateComposerSuggestions(ComposerText);
            }

            _ = EnsureSkillsLoadedAsync();
        });

    private static bool SkillMatches(SkillInfo skill, string query)
    {
        if (query.Length == 0)
        {
            return true;
        }

        string name = skill.Name;
        string display = skill.DisplayName ?? string.Empty;
        return name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || display.Contains(query, StringComparison.OrdinalIgnoreCase)
            || skill.Description.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static int SkillRank(SkillInfo skill, string query)
    {
        if (query.Length == 0) return 6;
        string display = skill.DisplayName ?? string.Empty;
        if (string.Equals(skill.Name, query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(display, query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (skill.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (display.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 3;
        if (IsWordBoundary(skill.Name, query) || IsWordBoundary(display, query)) return 4;
        if (skill.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || display.Contains(query, StringComparison.OrdinalIgnoreCase)) return 5;
        return 6;
    }

    private static bool IsWordBoundary(string value, string query)
        => value.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Any(word => word.StartsWith(query, StringComparison.OrdinalIgnoreCase));

    private static int ScopeRank(string scope)
        => scope.ToLowerInvariant() switch
        {
            "repo" => 0,
            "user" => 1,
            "system" => 2,
            "admin" => 3,
            _ => 4,
        };

    private static string FormatSkillScope(string scope)
        => scope.ToLowerInvariant() switch
        {
            "repo" => "Repository",
            "user" => "User",
            "system" => "System",
            "admin" => "Admin",
            _ => "Unknown",
        };

    internal async Task PopulatePermissionProfilesAsync()
    {
        OwnerSnapshot owner;
        CancellationTokenSource sessionSource;
        CancellationToken session;
        long requestSequence;
        lock (approvalModesGate)
        {
            if (!IsThreadApprovalAccountResolved || !IsConnectedState(Status.State))
            {
                return;
            }

            owner = CaptureOwnerSnapshot();
            sessionSource = threadApprovalSession;
            session = sessionSource.Token;
            requestSequence = Interlocked.Increment(ref permissionProfileCatalogRequestSequence);
        }

        ListPermissionProfilesResult result;
        try
        {
            result = await bridge.ListPermissionProfilesAsync(StampOwner(new ListPermissionProfilesRequest(), owner), lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Permission profile discovery failed; preserving the saved selection", ex);
            return;
        }

        // Unsupported, transient, or incomplete catalogs are not authoritative. Preserve both
        // the current picker state and saved stable ID until a complete successful response.
        if (!result.IsSupported || result.IsTruncated)
        {
            return;
        }

        ApprovalModeOption[] discovered = result.Profiles
            .Where(static profile => profile.Allowed && IsValidPermissionProfileId(profile.Id))
            .GroupBy(static profile => profile.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                PermissionProfileInfo profile = group.First();
                string safeId = markdown.ToSafeText(profile.Id).Trim();
                string safeDescription = markdown.ToSafeText(profile.Description ?? string.Empty).Trim();
                return new ApprovalModeOption(
                    $"permission:{profile.Id}",
                    $"Permission: {safeId}",
                    safeDescription.Length == 0 ? "Codex permission profile." : safeDescription,
                    null,
                    null,
                    null,
                    "PermissionProfile",
                    profile.Id);
            })
            .ToArray();

        await OnUiAsync(() =>
        {
            lock (threadApprovalSelectionGate)
            {
                bool changed;
                bool unavailableSelection = false;
                bool notifyConfirmation = false;
                lock (approvalModesGate)
                {
                    if (!ReferenceEquals(sessionSource, threadApprovalSession) || session.IsCancellationRequested
                        || !IsCurrentOwner(owner) || !IsThreadApprovalAccountResolved
                        || requestSequence <= acceptedPermissionProfileCatalogSequence)
                    {
                        return;
                    }

                    ObservableCollection<ApprovalModeOption> previous = approvalModes;
                    List<ApprovalModeOption> next = previous.ToList();
                    string? activeId = selectedApprovalMode?.Id;
                    foreach (ApprovalModeOption option in discovered)
                    {
                        int index = next.FindIndex(candidate => string.Equals(candidate.Id, option.Id, StringComparison.Ordinal));
                        if (index < 0)
                        {
                            next.Add(option);
                        }
                        else if (string.Equals(next[index].Source, "Loading", StringComparison.Ordinal))
                        {
                            if (ReferenceEquals(selectedApprovalMode, next[index]))
                            {
                                selectedApprovalMode = option;
                            }
                            next[index] = option;
                        }
                    }

                    next.RemoveAll(option => (option.Source is "PermissionProfile" or "Loading")
                        && !discovered.Any(candidate => string.Equals(candidate.Id, option.Id, StringComparison.Ordinal)));

                    permissionProfileCatalogOwner = owner;
                    confirmedPermissionProfileIds = new HashSet<string>(discovered.Select(static option => option.Id), StringComparer.Ordinal);
                    acceptedPermissionProfileCatalogSequence = requestSequence;
                    if (activeId?.StartsWith("permission:", StringComparison.Ordinal) == true
                        && !discovered.Any(candidate => string.Equals(candidate.Id, activeId, StringComparison.Ordinal)))
                    {
                        selectedApprovalMode = null;
                        threadApprovalSelectionRequiresChoice = true;
                        threadApprovalSelectionWarning = "The saved permission profile is unavailable. Select an available permission mode.";
                        unresolvedThreadApprovalModeId = activeId;
                        if (pendingApprovalMode is null)
                        {
                            threadApprovalSelectionRevision++;
                            ClearApprovalModeConfirmationState();
                            notifyConfirmation = true;
                        }
                        unavailableSelection = true;
                    }
                    changed = PublishApprovalModesLocked(previous, next);
                }

                if (changed)
                {
                    OnPropertyChanged(nameof(ApprovalModes));
                }
                if (notifyConfirmation)
                {
                    NotifyApprovalModeConfirmationChanged();
                }
                if (!ReferenceEquals(sessionSource, threadApprovalSession) || session.IsCancellationRequested || !IsCurrentOwner(owner)
                    || requestSequence != Interlocked.Read(ref acceptedPermissionProfileCatalogSequence))
                {
                    return;
                }
                if (unavailableSelection)
                {
                    ShowSlashStatusOnUi("The saved permission profile is unavailable. Select an available permission mode.");
                }
                NotifyThreadApprovalPresentation();
                if (pendingApprovalMode is null && unresolvedThreadApprovalModeId is { } unresolved
                    && confirmedPermissionProfileIds?.Contains(unresolved) == true)
                {
                    RefreshThreadApprovalSelection();
                }
            }
        }).ConfigureAwait(false);
    }

    private static bool IsValidPermissionProfileId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        string trimmed = id.Trim();
        return string.Equals(id, trimmed, StringComparison.Ordinal)
            && trimmed.Length <= 256
            && !trimmed.Any(char.IsControl);
    }

    private static bool TryGetFileSuggestionQuery(string text, out string query)
    {
        query = string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int tokenStart = text.LastIndexOfAny([' ', '\t', '\r', '\n']) + 1;
        string token = text[tokenStart..];
        if (token.Length == 0
            || token[0] != '#'
            || token.StartsWith("##", StringComparison.Ordinal))
        {
            return false;
        }

        query = token[1..];
        return true;
    }

    private static string UnescapeFinalFileToken(string text)
    {
        int tokenStart = text.LastIndexOfAny([' ', '\t', '\r', '\n']) + 1;
        return text.AsSpan(tokenStart).StartsWith("##", StringComparison.Ordinal)
            ? string.Concat(text.AsSpan(0, tokenStart), text.AsSpan(tokenStart + 1))
            : text;
    }

    private void QueueFileSuggestionRefresh(string query)
    {
        CancelFileSuggestionRefresh();
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        fileSuggestionRefresh = refresh;
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        _ = RefreshFileSuggestionsAsync(query, refresh, owner);
    }

    private async Task RefreshFileSuggestionsAsync(string query, CancellationTokenSource refresh, OwnerSnapshot owner)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), refresh.Token).ConfigureAwait(false);
            string? workspaceRoot = workingDirectory
                ?? await workspaceDirectoryResolver.TryResolveFromWorkspaceAsync(refresh.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                await OnUiAsync(() =>
                {
                    if (IsFileSuggestionRefreshCurrent(refresh, owner))
                    {
                        FileSuggestions.CloseSuggestions();
                    }
                }).ConfigureAwait(false);
                return;
            }

            if (!IsFileSuggestionRefreshCurrent(refresh, owner))
            {
                return;
            }

            IReadOnlyList<WorkspaceFileSearchResult> results = await workspaceFileSearchService
                .SearchAsync(workspaceRoot, query, refresh.Token)
                .ConfigureAwait(false);
            if (!IsFileSuggestionRefreshCurrent(refresh, owner))
            {
                return;
            }

            FileSuggestionDescriptor[] descriptors = results
                .Select(result => new FileSuggestionDescriptor(
                    result.Path,
                    Path.GetFileName(result.Path),
                    result.DisplayPath))
                .ToArray();
            await OnUiAsync(() =>
            {
                if (IsFileSuggestionRefreshCurrent(refresh, owner))
                {
                    FileSuggestions.ShowSuggestions(descriptors);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!IsFileSuggestionRefreshCurrent(refresh, owner))
            {
                return;
            }

            ExtensionDiagnostics.Write("Refreshing file suggestions failed", ex);
            await OnUiAsync(() =>
            {
                if (IsFileSuggestionRefreshCurrent(refresh, owner))
                {
                    FileSuggestions.CloseSuggestions();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            CompleteFileSuggestionRefresh(ref fileSuggestionRefresh, refresh);
        }
    }

    internal static void CompleteFileSuggestionRefresh(
        ref CancellationTokenSource? currentRefresh,
        CancellationTokenSource completedRefresh)
    {
        CancellationTokenSource? released = Interlocked.CompareExchange(
            ref currentRefresh,
            null,
            completedRefresh);
        if (ReferenceEquals(released, completedRefresh))
        {
            completedRefresh.Dispose();
        }
    }

    private void CancelFileSuggestionRefresh()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref fileSuggestionRefresh, null);
        if (previous is null)
        {
            return;
        }

        previous.Cancel();
        previous.Dispose();
    }

    private Task OnFileSuggestionAcceptedAsync(FileSuggestionViewModel suggestion)
    {
        if (!TryAddPendingAttachment(suggestion.FullPath))
        {
            FileSuggestions.CloseSuggestions();
            return Task.CompletedTask;
        }

        string text = UnescapeFinalFileToken(ComposerText);
        int tokenStart = text.LastIndexOfAny([' ', '\t', '\r', '\n']) + 1;
        string replacement = string.Concat("#", suggestion.DisplayName, " ");
        SetComposerText(string.Concat(text.AsSpan(0, tokenStart), replacement));
        return Task.CompletedTask;
    }

    private SlashCommandSuggestionDescriptor CreateSlashCommandSuggestion(SlashCommandDefinition definition)
    {
        bool isAvailable = !unavailableSlashCommands.Contains(definition.Id);
        string unavailableReason = isAvailable
            ? string.Empty
            : $"The /{definition.Name} command is unavailable for this app-server session.";
        SlashCommandOptionDescriptor[]? options = definition.Id switch
        {
            SlashCommandId.Goal =>
            [
                new("get", "Show", "Show the current goal."),
                new("set", "Set", "Set a new goal objective."),
                new("edit", "Edit", "Replace the current goal objective."),
                new("pause", "Pause", "Pause the current goal."),
                new("resume", "Resume", "Resume the current goal."),
                new("clear", "Clear", "Clear the current goal."),
            ],
            SlashCommandId.Review =>
            [
                new("uncommitted", "Uncommitted changes", "Review working-tree changes."),
                new("base", "Base branch", "Review changes against a base branch."),
                new("commit", "Commit", "Review a specific commit."),
                new("custom", "Custom", "Review using custom instructions."),
                new(SlashCommandArgumentParser.NewThreadOption, "New conversation", "Review in a new conversation. Add a target, or leave it empty for uncommitted changes."),
            ],
            SlashCommandId.Model => Models
                .Select(model => new SlashCommandOptionDescriptor(model, model))
                .ToArray(),
            SlashCommandId.Reasoning => ReasoningEfforts
                .Skip(1)
                .Select(effort => new SlashCommandOptionDescriptor(
                    effort.Id,
                    effort.DisplayText,
                    effort.Description))
                .ToArray(),
            SlashCommandId.Permissions => ApprovalModes
                .Select(mode => new SlashCommandOptionDescriptor(mode.Id, mode.DisplayText, mode.Description))
                .ToArray(),
            _ => null,
        };

        if (definition.Id == SlashCommandId.Reasoning && (options is null || options.Length == 0))
        {
            isAvailable = false;
            unavailableReason = "The selected model did not report supported reasoning efforts.";
        }
        else if (definition.Id == SlashCommandId.Fast && !SelectedModelSupportsFastTier())
        {
            isAvailable = false;
            unavailableReason = "The selected model did not report a fast service tier.";
        }
        string argumentHint = definition.Id switch
        {
            SlashCommandId.Feedback => "Feedback reason",
            SlashCommandId.Goal => "Goal objective for Set or Edit",
            SlashCommandId.Review => "[--new-thread] Branch, commit, or custom instructions",
            SlashCommandId.Plan => "Optional prompt to start in Plan mode",
            SlashCommandId.Shell => "[--timeout-ms N] -- <command>. The command stays inert until you confirm it.",
            SlashCommandId.Model => "[model] [--reasoning <level>] [--speed <tier>]",
            SlashCommandId.Diagnostics => "Remote connections: an absolute path on the app-server host for the new ZIP",
            _ => string.Empty,
        };
        bool showArgumentInput = definition.ArgumentKind is
            SlashCommandArgumentKind.OptionalText
            or SlashCommandArgumentKind.RequiredText
            or SlashCommandArgumentKind.GoalOperation
            or SlashCommandArgumentKind.ReviewTarget;
        return new SlashCommandSuggestionDescriptor(
            string.Concat("/", definition.Name),
            definition.Description,
            argumentHint,
            showArgumentInput,
            isAvailable,
            unavailableReason,
            options);
    }

    private ModelInfo? GetSelectedModelInfo()
    {
        if (string.Equals(modelCatalog.DefaultModelInfo?.Id, SelectedModel, StringComparison.Ordinal))
        {
            return modelCatalog.DefaultModelInfo;
        }

        return modelCatalog.Models.FirstOrDefault(
            model => string.Equals(model.Id, SelectedModel, StringComparison.Ordinal));
    }

    private void RefreshServiceTiers()
    {
        IReadOnlyList<ServiceTierOption> options = ServiceTierCatalog.Create(GetSelectedModelInfo(), markdown);
        ServiceTierCatalog.Merge(ServiceTiers, options);
        ServiceTierOption? configured = ServiceTiers.FirstOrDefault(option =>
            string.Equals(option.Id, settings.ServiceTierId, StringComparison.OrdinalIgnoreCase));
        string displayedId = configured?.Id ?? ServiceTierCatalog.DefaultId;
        if (!string.Equals(selectedServiceTierId, displayedId, StringComparison.Ordinal))
        {
            selectedServiceTierId = displayedId;
            OnPropertyChanged(nameof(SelectedServiceTierId));
        }

        OnPropertyChanged(nameof(HasServiceTiers));
        OnPropertyChanged(nameof(ServiceTierHelpText));
    }

    private void RefreshReasoningEfforts()
    {
        IReadOnlyList<ReasoningEffortOption> options = ReasoningEffortCatalog.Create(GetSelectedModelInfo(), markdown);
        ReasoningEffortCatalog.Merge(ReasoningEfforts, options);
        selectedReasoningEffortId = FindReasoningEffort(settings.ReasoningEffortId)?.Id
            ?? ReasoningEffortCatalog.DefaultId;
        OnPropertyChanged(nameof(SelectedReasoningEffortId));
        OnPropertyChanged(nameof(HasReasoningEfforts));
        OnPropertyChanged(nameof(ReasoningEffortHelpText));
    }

    private ReasoningEffortOption? FindReasoningEffort(string? id)
        => id is null
            ? null
            : ReasoningEfforts.FirstOrDefault(option =>
                string.Equals(option.Id, id, StringComparison.OrdinalIgnoreCase));

    private TurnSettingResolution ResolveReasoningSetting(string threadId)
    {
        if (pendingReasoningByThread.TryGetValue(threadId, out PendingReasoningOverride pending))
        {
            if (SelectedModelSupportsReasoningEffort(pending.Effort))
            {
                return new TurnSettingResolution(true, pending.Effort);
            }
        }

        if (reasoningRestoreByThread.TryGetValue(threadId, out string? restore))
        {
            if (restore is null || SelectedModelSupportsReasoningEffort(restore))
            {
                return new TurnSettingResolution(true, restore);
            }
        }

        ReasoningEffortOption? persistent = FindReasoningEffort(settings.ReasoningEffortId);
        return persistent is null || persistent.Id.Length == 0
            ? new TurnSettingResolution(false, null)
            : new TurnSettingResolution(true, persistent.Id);
    }

    private bool SelectedModelSupportsReasoningEffort(string effort)
        => GetSelectedModelInfo()?.SupportedReasoningEfforts.Any(option =>
            string.Equals(option.Id, effort, StringComparison.OrdinalIgnoreCase)) == true;

    private bool SelectedModelSupportsFastTier()
        => GetSelectedModelInfo()?.ServiceTiers.Any(
            tier => string.Equals(tier.Id, "fast", StringComparison.OrdinalIgnoreCase)) == true;

    private Task OnSlashSuggestionAcceptedAsync(SlashCommandSuggestionViewModel suggestion)
    {
        if (suggestion.IsArgumentCompletion)
        {
            AcceptSlashArgumentCompletion(suggestion);
            return Task.CompletedTask;
        }

        if (suggestion.IsSkill)
        {
            if (!skillSelections.TryGetValue(suggestion.SelectionId, out SkillInfo? skill))
            {
                SlashCommands.ShowFailure("The selected skill is no longer available. Reopen the menu and try again.");
                return Task.CompletedTask;
            }

            var invocation = new SkillInvocationInfo
            {
                Name = skill.Name,
                Scope = skill.Scope,
                Path = skill.Path,
            };
            PendingSkillViewModel chip = new(
                string.IsNullOrWhiteSpace(skill.DisplayName) ? skill.Name : skill.DisplayName!,
                FormatSkillScope(skill.Scope),
                skill.Description,
                invocation,
                RemovePendingSkillAsync,
                skill.DefaultPrompt,
                UsePendingSkillPromptAsync,
                markdown);
            PendingSkills.Clear();
            PendingSkills.Add(chip);
            // Only the slash query is removed. The normal composer remains visible so the
            // user can add text, or start a skill-only turn when it is empty.
            SetComposerText(string.Empty);
            SlashCommands.ShowStatus("Skill selected. Add text or send when ready.");
            return Task.CompletedTask;
        }

        SetComposerText(string.Empty);
        return Task.CompletedTask;
    }

    private Task RemovePendingSkillAsync()
    {
        PendingSkills.Clear();
        SlashCommands.ShowStatus("Skill removed. Text-only sending is available again.");
        return Task.CompletedTask;
    }

    private Task UsePendingSkillPromptAsync(string prompt)
    {
        if (!IsComposerEmpty)
        {
            SlashCommands.ShowStatus("Clear the composer before using the suggested prompt.");
            return Task.CompletedTask;
        }

        SetComposerText(prompt);
        // A suggested prompt is ordinary composer text. If it begins with '/', keep the
        // integrated menu closed until the user explicitly types a new slash trigger.
        SlashCommands.CloseSuggestions();
        return Task.CompletedTask;
    }

    private void ClearSentSkill(SkillInvocationInfo? skill)
    {
        if (skill is null || PendingSkills.Count == 0)
        {
            return;
        }

        SkillInvocationInfo pending = PendingSkills[0].Invocation;
        if (string.Equals(pending.Name, skill.Name, StringComparison.Ordinal)
            && string.Equals(pending.Scope, skill.Scope, StringComparison.Ordinal)
            && string.Equals(pending.Path, skill.Path, StringComparison.Ordinal))
        {
            PendingSkills.Clear();
        }
    }

    private Task OnSlashCommandClearedAsync()
        => Task.CompletedTask;

    private async Task<bool> ExecuteSlashSubmissionAsync(SlashCommandSubmission submission)
    {
        string commandName = submission.CommandName.TrimStart('/');
        string arguments = BuildSlashSubmissionArguments(commandName, submission.OptionValue, submission.ArgumentText);
        SlashCommandParseResult parseResult = slashCommandParser.Parse(
            string.IsNullOrEmpty(arguments)
                ? string.Concat("/", commandName)
                : string.Concat("/", commandName, " ", arguments));
        if (parseResult.Kind != SlashCommandParseKind.Command || parseResult.Invocation is null)
        {
            await ShowSlashFailureAsync(parseResult.ErrorMessage ?? "The slash command could not be parsed.").ConfigureAwait(false);
            return false;
        }

        return await ScheduleOrExecuteSlashCommandAsync(parseResult.Invocation).ConfigureAwait(false);
    }

    private static string BuildSlashSubmissionArguments(
        string commandName,
        string? optionValue,
        string argumentText)
    {
        // `/shell` passes an executable string to the local Worker. Preserve every character
        // after its delimiter, including trailing spaces and newlines; other slash commands
        // retain their existing normalized argument behavior.
        string argument = string.Equals(commandName, "shell", StringComparison.OrdinalIgnoreCase)
            ? argumentText
            : argumentText.Trim();
        if (string.Equals(commandName, "goal", StringComparison.OrdinalIgnoreCase))
        {
            return optionValue switch
            {
                null or "get" => string.Empty,
                "set" or "edit" => string.IsNullOrEmpty(argument)
                    ? optionValue
                    : string.Concat(optionValue, " ", argument),
                _ => optionValue,
            };
        }

        if (string.Equals(commandName, "review", StringComparison.OrdinalIgnoreCase))
        {
            return optionValue switch
            {
                null or "uncommitted" => "uncommitted",
                _ => string.IsNullOrEmpty(argument)
                    ? optionValue
                    : string.Concat(optionValue, " ", argument),
            };
        }

        return optionValue ?? argument;
    }

    private async Task<bool> ScheduleOrExecuteSlashCommandAsync(SlashCommandInvocation invocation)
    {
        McpCommandArguments? mcpArguments = null;
        if (invocation.Definition.Id == SlashCommandId.Mcp
            && !McpCommandArgumentParser.TryParse(invocation.Arguments, out mcpArguments))
        {
            await ShowSlashFailureAsync("Use /mcp, /mcp login, or /mcp login <server>.").ConfigureAwait(false);
            return false;
        }

        if (mcpArguments?.IsLogin == true && !CanStartMcpLogin())
        {
            await ShowSlashFailureAsync("Wait for the active turn to finish and connect before starting MCP sign-in.").ConfigureAwait(false);
            return false;
        }

        if (IsGoalStopUnresolvedFor(SelectedThread?.Id))
        {
            await ShowSlashFailureAsync("Wait for the goal stop to finish before running commands in this conversation.").ConfigureAwait(false);
            return false;
        }

        // Syntax errors surface now; a queued /model must never replace a valid one and fail later.
        if (invocation.Definition.Id == SlashCommandId.Model
            && !ModelCommandArgumentParser.TryParse(invocation.Arguments, out _, out string? modelSyntaxError))
        {
            await ShowSlashFailureAsync(modelSyntaxError!).ConfigureAwait(false);
            return false;
        }

        if (invocation.Definition.Id == SlashCommandId.Shell && Status.TurnId is not null)
        {
            await ShowSlashFailureAsync("Wait for the active turn to finish before preparing a shell command.").ConfigureAwait(false);
            return false;
        }

        bool providerGoalRecoveryCommand = IsProviderGoalRecoveryCommand(invocation);
        if (SelectedThread is not null && !IsThreadJoined && !providerGoalRecoveryCommand)
        {
            await ShowSlashFailureAsync("This conversation is read-only. Join it explicitly before running commands.").ConfigureAwait(false);
            return false;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (RequiresWorkerConnection(invocation.Definition.Id)
            && Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        {
            bool connected = await ConnectAsync().ConfigureAwait(false);
            if (!connected)
            {
                return false;
            }

            if (!IsCurrentOwner(owner))
            {
                return false;
            }
        }

        string? targetThreadId = SelectedThread?.Id ?? Status.ThreadId;
        bool requiresThread = RequiresThread(invocation);
        if (requiresThread && targetThreadId is null)
        {
            CreatedThreadApprovalContext? created = await CreateThreadAsync().ConfigureAwait(false);
            if (!IsCurrentOwner(owner))
            {
                return false;
            }

            CreatedThreadApprovalContext? current = null;
            if (created is not null)
            {
                await OnUiAsync(() => current = ResolveCreatedThreadApprovalContext(created)).ConfigureAwait(false);
            }
            if (current is null)
            {
                await ShowSlashFailureAsync("The slash command was not run because the new conversation could not be selected.").ConfigureAwait(false);
                return false;
            }
            targetThreadId = current.ThreadId;
        }

        if (requiresThread && targetThreadId is null)
        {
            await ShowSlashFailureAsync("The slash command requires an active thread.").ConfigureAwait(false);
            return false;
        }

        if (mcpArguments?.IsLogin == true)
        {
            // Login is never queued. A new turn may have started during connection.
            return await ExecuteMcpLoginAsync(mcpArguments.ServerName, targetThreadId, owner).ConfigureAwait(false);
        }

        if (providerGoalRecoveryCommand)
        {
            // Goal pause and clear do not send model input and remain available while a provider
            // configuration error keeps the conversation in read-only history mode.
            return await ExecuteSlashCommandAsync(invocation, targetThreadId, owner).ConfigureAwait(false);
        }

        if (!invocation.IsImmediateWhileTurnActive && targetThreadId is not null)
        {
            if (HasPermissionRecoverySnapshot)
            {
                await ShowSlashFailureAsync("Verify or discard the held commands before issuing another command.").ConfigureAwait(false);
                return false;
            }

            await CanSendWithRecoveredPermissionsAsync(targetThreadId).ConfigureAwait(false);
        }

        SlashCommandQueueDecision decision = slashCommandCoordinator.Schedule(
            invocation,
            targetThreadId,
            Status.TurnId is not null,
            pendingApprovalMode is not null || HasPermissionRecoverySnapshotOrHold(targetThreadId));
        if (decision.Kind is SlashCommandQueueDecisionKind.QueueFull or SlashCommandQueueDecisionKind.Rejected)
        {
            await ShowSlashFailureAsync(decision.Message).ConfigureAwait(false);
            return false;
        }

        if (decision.Kind is SlashCommandQueueDecisionKind.Queued or SlashCommandQueueDecisionKind.Replaced)
        {
            await ShowSlashStatusAsync(decision.Message).ConfigureAwait(false);
            return true;
        }

        return await ExecuteSlashCommandAsync(invocation, targetThreadId, owner).ConfigureAwait(false);
    }

    private static bool RequiresThread(SlashCommandInvocation invocation)
        => invocation.Definition.Id is
            SlashCommandId.Compact
            or SlashCommandId.Fork
            or SlashCommandId.Fast
            or SlashCommandId.Goal
            or SlashCommandId.Reasoning
            or SlashCommandId.Review
            or SlashCommandId.Shell
            || (invocation.Definition.Id == SlashCommandId.Plan
                && !string.IsNullOrWhiteSpace(invocation.Arguments));

    private bool IsProviderGoalRecoveryCommand(SlashCommandInvocation invocation)
        => IsProviderRejectedThread(SelectedThread?.Id)
            && invocation.Definition.Id == SlashCommandId.Goal
            && SlashCommandArgumentParser.TryParseGoal(invocation.Arguments, out GoalCommandArguments? arguments, out _)
            && arguments?.Operation is GoalCommandOperation.Pause or GoalCommandOperation.Clear;

    private bool IsProviderGoalRecoveryComposerText()
        => IsProviderRejectedThread(SelectedThread?.Id)
            && slashCommandParser.Parse(ComposerText) is { Kind: SlashCommandParseKind.Command, Invocation: { } invocation }
            && IsProviderGoalRecoveryCommand(invocation);

    private bool IsProviderRejectedThread(string? threadId)
        => !string.IsNullOrWhiteSpace(threadId)
            && string.Equals(providerRejectedThreadId, threadId, StringComparison.Ordinal);

    private static bool RequiresWorkerConnection(SlashCommandId commandId)
        => commandId is
            SlashCommandId.Compact
            or SlashCommandId.Feedback
            or SlashCommandId.Fork
            or SlashCommandId.Goal
            or SlashCommandId.Mcp
            or SlashCommandId.Presets
            or SlashCommandId.Diagnostics
            or SlashCommandId.Review
            or SlashCommandId.Shell;

    private async Task<bool> ExecuteSlashCommandAsync(
        SlashCommandInvocation invocation,
        string? targetThreadId,
        OwnerSnapshot? expectedOwner = null,
        long? expectedGoalStopFenceVersion = null)
    {
        if (IsGoalStopUnresolvedFor(targetThreadId)
            || expectedGoalStopFenceVersion is { } expectedFence && expectedFence != CaptureGoalStopFenceVersion()
            || expectedOwner is { } owner && !IsCurrentOwner(owner))
        {
            return false;
        }

        if (!invocation.IsImmediateWhileTurnActive && !IsProviderGoalRecoveryCommand(invocation) && targetThreadId is not null
            && !await CanSendWithRecoveredPermissionsAsync(targetThreadId).ConfigureAwait(false))
        {
            bool restored = false;
            await OnUiAsync(() =>
            {
                if (expectedOwner is null || IsCurrentOwner(expectedOwner.Value))
                {
                    restored = slashCommandCoordinator.TryRestoreFront(targetThreadId, invocation);
                }
            }).ConfigureAwait(false);
            if (restored)
            {
                await ShowSlashStatusAsync("Command held until the reported permissions are reviewed.").ConfigureAwait(false);
            }
            else
            {
                await ShowSlashFailureAsync("The command was not dispatched because permissions changed. Review permissions before retrying.").ConfigureAwait(false);
            }

            return false;
        }

        // Commands that await before their side effect recheck this fence immediately before
        // dispatch, so a Stop that begins during the await still prevents the work.
        long dispatchFence = expectedGoalStopFenceVersion ?? CaptureGoalStopFenceVersion();
        long mcpSelectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
        try
        {
            return invocation.Definition.Id switch
            {
                SlashCommandId.Compact => await ExecuteCompactAsync(targetThreadId!, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Feedback => await ExecuteFeedbackAsync(invocation.Arguments, targetThreadId, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Fork => await ExecuteForkAsync(targetThreadId!, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Goal => await ExecuteGoalCoreAsync(targetThreadId!, invocation.Arguments, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Mcp => await ExecuteMcpAsync(targetThreadId, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Review => await ExecuteReviewAsync(targetThreadId!, invocation.Arguments, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Fast => await ExecuteFastAsync(targetThreadId!).ConfigureAwait(false),
                SlashCommandId.Model => await ExecuteModelAsync(invocation.Arguments).ConfigureAwait(false),
                SlashCommandId.Plan => await ExecutePlanAsync(targetThreadId, invocation, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Reasoning => await ExecuteReasoningAsync(targetThreadId!, invocation.Arguments).ConfigureAwait(false),
                SlashCommandId.IdeContext => await ExecuteIdeContextAsync().ConfigureAwait(false),
                SlashCommandId.Init => await ExecuteInitAsync().ConfigureAwait(false),
                SlashCommandId.Status => await ExecuteStatusAsync(targetThreadId).ConfigureAwait(false),
                SlashCommandId.Permissions => await ExecutePermissionsAsync(invocation.Arguments).ConfigureAwait(false),
                SlashCommandId.Shell => await PrepareShellCommandAsync(invocation.Arguments, targetThreadId!, dispatchFence).ConfigureAwait(false),
                SlashCommandId.Presets => await ExecutePresetsAsync().ConfigureAwait(false),
                SlashCommandId.Diagnostics => await ExecuteDiagnosticsAsync(invocation.Arguments, targetThreadId).ConfigureAwait(false),
                SlashCommandId.Doctor => await ExecuteDoctorAsync().ConfigureAwait(false),
                _ => false,
            };
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Slash command /{invocation.Definition.Name} failed", ex);
            await OnUiAsync(() =>
            {
                if (invocation.Definition.Id != SlashCommandId.Mcp
                    || ((expectedOwner is null || IsCurrentOwner(expectedOwner.Value))
                        && mcpSelectionGeneration == Interlocked.Read(ref selectedThreadGeneration)
                        && string.Equals(SelectedThread?.Id ?? Status.ThreadId, targetThreadId, StringComparison.Ordinal)))
                {
                    ShowSlashFailureOnUi($"The /{invocation.Definition.Name} command failed. See diagnostics.log.");
                }
            }).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> ExecuteCompactAsync(string threadId, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (!await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false))
        {
            return false;
        }

        CompactionOperation? operation = null;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                operation = BeginCompactionTracking(threadId);
            }
        }).ConfigureAwait(false);
        if (operation is null)
        {
            return false;
        }

        CompactThreadResult result;
        try
        {
            result = await bridge.CompactThreadAsync(
                StampOwner(new CompactThreadRequest { ThreadId = threadId }, owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ExtensionDiagnostics.Write("Context compaction request failed", ex);
            await OnUiAsync(() =>
            {
                if (EndCompactionTracking(operation))
                {
                    ReportCompactionFailure(threadId);
                }
            }).ConfigureAwait(false);

            return false;
        }
        catch (OperationCanceledException)
        {
            await OnUiAsync(() => EndCompactionTracking(operation)).ConfigureAwait(false);
            throw;
        }

        if (!IsCurrentOwner(owner))
        {
            await OnUiAsync(() => EndCompactionTracking(operation)).ConfigureAwait(false);
            return false;
        }

        bool started = await HandleCompactionResultAsync(threadId, result, owner, operation).ConfigureAwait(false);
        if (!started)
        {
            await OnUiAsync(() => EndCompactionTracking(operation)).ConfigureAwait(false);
        }

        return started;
    }

    private async Task<bool> ExecuteFeedbackAsync(string arguments, string? threadId, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        string reason = arguments.Trim();
        if (reason.Length == 0)
        {
            await ShowSlashFailureAsync("Enter feedback text after /feedback.").ConfigureAwait(false);
            return false;
        }

        if (!await ConfirmFeedbackAsync(reason).ConfigureAwait(false))
        {
            await ShowSlashStatusAsync("Feedback submission was canceled.").ConfigureAwait(false);
            return false;
        }

        // The confirmation prompt awaits the user, so a Stop may have begun meanwhile.
        if (!IsCurrentOwner(owner)
            || !await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false))
        {
            return false;
        }

        UploadFeedbackResult result = await bridge.UploadFeedbackAsync(
            StampOwner(new UploadFeedbackRequest
            {
                Classification = "visual-studio",
                Reason = reason,
                IncludeLogs = false,
                ThreadId = threadId,
            }, owner),
            lifetime.Token).ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return false;
        }
        return await HandleOperationResultAsync(SlashCommandId.Feedback, result, "Feedback was uploaded.").ConfigureAwait(false);
    }

    private async Task<bool> ConfirmFeedbackAsync(string reason)
    {
        if (extensibility is null)
        {
            return false;
        }

        FeedbackSubmissionChoice choice = await extensibility.Shell().ShowPromptAsync(
            $"Send this feedback to Codex?\r\n\r\n{reason}\r\n\r\nExtension logs will not be included.",
            new PromptOptions<FeedbackSubmissionChoice>
            {
                Choices =
                {
                    { "Send feedback", FeedbackSubmissionChoice.Send },
                    { "Cancel", FeedbackSubmissionChoice.Cancel },
                },
                DefaultChoiceIndex = 1,
                DismissedReturns = FeedbackSubmissionChoice.Cancel,
                Title = "Send Codex Feedback",
            },
            lifetime.Token).ConfigureAwait(false);
        return choice == FeedbackSubmissionChoice.Send;
    }

    private async Task<bool> ExecuteForkAsync(string threadId, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long revision = Interlocked.Read(ref workspaceRevision);
        IWorkerBridge source = bridge;
        bool SameWorkspace() => IsCurrentOwner(owner) && !WorkspaceChanging && revision == Interlocked.Read(ref workspaceRevision);
        if (!await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false) || !SameWorkspace())
        {
            return false;
        }

        ForkThreadResult result = await source.ForkThreadAsync(
            StampOwner(new ForkThreadRequest { ThreadId = threadId }, owner),
            lifetime.Token).ConfigureAwait(false);
        if (!SameWorkspace())
        {
            return false;
        }

        if (!await EnsureOperationSupportedAsync(SlashCommandId.Fork, result).ConfigureAwait(false))
        {
            return false;
        }

        if (result.Thread is null)
        {
            await ShowSlashFailureAsync("The app-server did not return the forked thread.").ConfigureAwait(false);
            return false;
        }

        await OnUiAsync(() =>
        {
            if (!SameWorkspace())
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(result.Thread.LinkedParentThreadId)
                && !string.IsNullOrWhiteSpace(result.ParentThreadId))
            {
                result.Thread.LinkedParentThreadId = result.ParentThreadId;
            }

            RememberOrigin(result.Thread.Id, threadId);
            TrackLinkedForkRelationship(result.Thread);
            if (IsInHistoryScope(result.Thread))
            {
                Threads.Insert(0, result.Thread);
            }
            // Selection loads read-only history. Joining the forked conversation remains an
            // explicit user action, just like selecting any other history entry.
            SelectedThread = result.Thread;
        }).ConfigureAwait(false);
        await ShowSlashStatusAsync("Forked the thread and switched to the new copy.").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecuteGoalCoreAsync(string threadId, string arguments, long fenceVersion)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long projectionRevision = Volatile.Read(ref goalProjectionRevision);
        if (!SlashCommandArgumentParser.TryParseGoal(arguments, out GoalCommandArguments? goalArguments, out string? error)
            || goalArguments is null)
        {
            await ShowSlashFailureAsync(error ?? "The goal command is invalid.").ConfigureAwait(false);
            return false;
        }

        ThreadGoalResult result;
        switch (goalArguments.Operation)
        {
            case GoalCommandOperation.Get:
                result = await bridge.GetThreadGoalAsync(StampOwner(new ThreadGoalRequest { ThreadId = threadId }, owner), lifetime.Token).ConfigureAwait(false);
                break;
            case GoalCommandOperation.Clear:
                result = await RunGoalMutationAsync(fenceVersion, () => bridge.ClearThreadGoalAsync(
                    StampOwner(new ThreadGoalRequest { ThreadId = threadId }, owner), lifetime.Token)).ConfigureAwait(false)
                    ?? throw new OperationCanceledException("The goal operation was fenced by a Stop request.");
                break;
            case GoalCommandOperation.Set:
            case GoalCommandOperation.Edit:
                result = await RunGoalMutationAsync(fenceVersion, () => bridge.SetThreadGoalAsync(
                    StampOwner(new SetThreadGoalRequest
                    {
                        ThreadId = threadId,
                        Objective = goalArguments.Objective,
                        Status = ThreadGoalStatus.Active,
                    }, owner),
                    lifetime.Token)).ConfigureAwait(false)
                    ?? throw new OperationCanceledException("The goal operation was fenced by a Stop request.");
                break;
            case GoalCommandOperation.Pause:
            case GoalCommandOperation.Resume:
                ThreadGoalResult current = await bridge.GetThreadGoalAsync(StampOwner(new ThreadGoalRequest { ThreadId = threadId }, owner), lifetime.Token).ConfigureAwait(false);
                if (!await EnsureOperationSupportedAsync(
                        SlashCommandId.Goal,
                        current,
                        () => IsCurrentGoalCommandProjection(owner, threadId, projectionRevision)).ConfigureAwait(false))
                {
                    return false;
                }

                if (current.Goal is null)
                {
                    await ShowSlashFailureAsync("No goal is set for this thread.").ConfigureAwait(false);
                    return false;
                }

                result = await RunGoalMutationAsync(fenceVersion, () => bridge.SetThreadGoalAsync(
                    StampOwner(new SetThreadGoalRequest
                    {
                        ThreadId = threadId,
                        Objective = current.Goal.Objective,
                        TokenBudget = current.Goal.TokenBudget,
                        Status = goalArguments.Operation == GoalCommandOperation.Pause
                            ? ThreadGoalStatus.Paused
                            : ThreadGoalStatus.Active,
                    }, owner),
                    lifetime.Token)).ConfigureAwait(false)
                    ?? throw new OperationCanceledException("The goal operation was fenced by a Stop request.");
                break;
            default:
                return false;
        }

        if (!result.IsSupported)
        {
            await EnsureOperationSupportedAsync(
                SlashCommandId.Goal,
                result,
                () => IsCurrentGoalCommandProjection(owner, threadId, projectionRevision)).ConfigureAwait(false);
            return false;
        }

        bool applied = false;
        await OnUiAsync(() =>
        {
            if (!ApplyGoalCommandResult(owner, threadId, projectionRevision, result.Cleared ? null : result.Goal))
            {
                return;
            }

            ShowSlashStatusOnUi(FormatGoal(result));
            applied = true;
        }).ConfigureAwait(false);

        return applied;
    }

    private async Task<bool> ExecuteMcpAsync(string? threadId, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
        bool IsCurrentRequest()
            => IsCurrentOwner(owner)
                && selectionGeneration == Interlocked.Read(ref selectedThreadGeneration)
                && string.Equals(SelectedThread?.Id ?? Status.ThreadId, threadId, StringComparison.Ordinal);
        if (!await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false))
        {
            return false;
        }

        McpServerListResult result = await bridge.ListMcpServersAsync(
            StampOwner(new ListMcpServersRequest { ThreadId = threadId, IsInventoryDisplay = true }, owner),
            lifetime.Token).ConfigureAwait(false);
        if (!IsCurrentRequest())
        {
            return false;
        }

        if (result.CredentialFailure != McpCredentialFailure.None)
        {
            string failure = result.CredentialFailure switch
            {
                McpCredentialFailure.TimedOut => "MCP credential preparation timed out. Check the Codex connection and refresh /mcp when it is ready.",
                _ => "MCP credentials could not be prepared. Check your Codex sign-in and connection settings, reconnect, then refresh /mcp.",
            };
            await OnUiAsync(() =>
            {
                if (IsCurrentRequest())
                {
                    ShowSlashFailureOnUi(failure);
                }
            }).ConfigureAwait(false);
            return false;
        }

        if (!await EnsureOperationSupportedAsync(SlashCommandId.Mcp, result, IsCurrentRequest).ConfigureAwait(false))
        {
            return false;
        }

        string message = FormatMcpServerList(result);
        bool displayed = false;
        await OnUiAsync(() =>
        {
            if (IsCurrentRequest())
            {
                ShowSlashStatusOnUi(message);
                displayed = true;
            }
        }).ConfigureAwait(false);
        return displayed;
    }

    internal static string FormatMcpServerList(McpServerListResult result)
    {
        if (result.IsPartial)
        {
            const string warning = "MCP server list retrieval timed out. The inventory is incomplete. Unconfirmed entries may change. Refresh /mcp to check again.";
            return result.Servers.Count == 0
                ? warning
                : warning + "\r\n" + string.Join("\r\n", result.Servers.Select(
                    server => FormatMcpServerStatus(server, server.HasInventoryDetails)));
        }

        return result.Servers.Count == 0
            ? "No MCP servers are configured."
            : string.Join("\r\n", result.Servers.Select(FormatMcpServerStatus));
    }

    // 0.164.0+ servers report authentication, runtime state, and tool discovery separately. A tool
    // count of zero never implies a failed or unauthenticated server.
    internal static string FormatMcpServerStatus(McpServerStatusInfo server)
        => FormatMcpServerStatus(server, hasInventoryDetails: true);

    private static string FormatMcpServerStatus(McpServerStatusInfo server, bool hasInventoryDetails)
    {
        string name = server.DisplayName ?? server.Name;
        string resources = $"{server.ResourceCount} resources, {server.ResourceTemplateCount} templates";
        string startupDuration = FormatMcpStartupDuration(server.StartupDurationMs);
        string measuredStartup = startupDuration.Length > 0 ? $"; startup {startupDuration}" : string.Empty;
        string runtime = server.RuntimeStatus switch
        {
            McpRuntimeStatus.NotStarted => "not started",
            McpRuntimeStatus.Starting => "starting",
            McpRuntimeStatus.Connected => "connected",
            McpRuntimeStatus.AuthenticationRequired => "authentication required",
            McpRuntimeStatus.Failed => "failed",
            McpRuntimeStatus.Cancelled => "cancelled",
            McpRuntimeStatus.Disabled => "disabled",
            _ => "unknown",
        };
        if (!hasInventoryDetails)
        {
            return server.RuntimeStatus == McpRuntimeStatus.Unknown
                ? $"- {name}: status unknown."
                : server.IsRuntimeStatusConfirmed
                    ? $"- {name}: runtime {runtime}."
                    : $"- {name}: runtime {runtime} (observed, unconfirmed).";
        }

        if (!server.HasRuntimeDetails)
        {
            if (string.IsNullOrWhiteSpace(server.AuthStatus))
            {
                return server.IsRuntimeStatusConfirmed
                    ? $"- {name}: runtime {runtime}."
                    : $"- {name}: status unknown. Refresh to confirm.";
            }

            return $"- {name}: {server.AuthStatus}; {server.ToolNames.Count} tools, {resources}{measuredStartup}";
        }

        string authentication = server.RuntimeStatus == McpRuntimeStatus.AuthenticationRequired
            ? "sign-in required"
            : string.IsNullOrWhiteSpace(server.AuthStatus) ? "unknown" : server.AuthStatus;
        string tools = server.ToolsError is { Length: > 0 } toolsError
            ? $"tool discovery failed: {toolsError}"
            : server.ToolCount == 1 ? "1 tool" : $"{server.ToolCount} tools";
        return $"- {name}: authentication {authentication}; runtime {runtime}; {tools}; {resources}{measuredStartup}";
    }

    private async Task<bool> ExecuteReviewAsync(string threadId, string arguments, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        if (!SlashCommandArgumentParser.TryParseReview(arguments, out ReviewCommandArguments? reviewArguments, out string? error)
            || reviewArguments is null)
        {
            await ShowSlashFailureAsync(error ?? "The review target is invalid.").ConfigureAwait(false);
            return false;
        }

        if (!await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false))
        {
            return false;
        }

        var target = new ReviewTarget
        {
            Kind = reviewArguments.Target switch
            {
                ReviewCommandTargetKind.UncommittedChanges => ReviewTargetKind.UncommittedChanges,
                ReviewCommandTargetKind.BaseBranch => ReviewTargetKind.BaseBranch,
                ReviewCommandTargetKind.Commit => ReviewTargetKind.Commit,
                ReviewCommandTargetKind.Custom => ReviewTargetKind.Custom,
                _ => ReviewTargetKind.UncommittedChanges,
            },
            Value = reviewArguments.Value,
        };
        if (reviewArguments.NewThread)
        {
            return await ExecuteReviewInNewThreadAsync(threadId, target, owner).ConfigureAwait(false);
        }

        StartReviewResult result = await bridge.StartReviewAsync(
            StampOwner(new StartReviewRequest { ThreadId = threadId, Target = target }, owner),
            lifetime.Token).ConfigureAwait(false);
        if (!IsCurrentOwner(owner))
        {
            return false;
        }
        return await HandleOperationResultAsync(SlashCommandId.Review, result, "Code review started.").ConfigureAwait(false);
    }

    private async Task<bool> ExecuteReviewInNewThreadAsync(string threadId, ReviewTarget target, OwnerSnapshot owner)
    {
        if (Interlocked.CompareExchange(ref reviewThreadStartInFlight, 1, 0) != 0)
        {
            await ShowSlashFailureAsync("A review is already starting in a separate conversation.").ConfigureAwait(false);
            return false;
        }

        try
        {
            StartReviewResult result;
            try
            {
                result = await bridge.StartReviewAsync(
                    StampOwner(new StartReviewRequest { ThreadId = threadId, Target = target, Placement = ReviewPlacement.NewThread }, owner),
                    lifetime.Token).ConfigureAwait(false);
            }
            catch (WorkerRpcUnavailableException)
            {
                // Nothing left the extension, so no conversation exists and there is nothing to check.
                result = new StartReviewResult
                {
                    Outcome = ReviewStartOutcome.NotCreated,
                    FailureReason = "The review was not sent because the Worker connection is restarting. Wait for it to reconnect, then try again.",
                };
            }
            catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode is WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected)
            {
                result = new StartReviewResult
                {
                    Outcome = ReviewStartOutcome.NotCreated,
                    FailureReason = $"The review was rejected before it was sent: {ex.Message}",
                };
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested)
            {
                // A lost response proves nothing about the server, so the start is never assumed or resent.
                ExtensionDiagnostics.Write("Separate-conversation review outcome is unknown", ex);
                result = new StartReviewResult { Outcome = ReviewStartOutcome.Unknown };
            }

            if (!IsCurrentOwner(owner))
            {
                return false;
            }

            if (!result.IsSupported)
            {
                await ShowSlashFailureAsync(result.UnavailableReason ?? "The app-server does not support this command.").ConfigureAwait(false);
                return false;
            }

            if (result.CreatedThread is { } created)
            {
                RememberOrigin(created.Id, threadId);
            }

            switch (result.Outcome)
            {
                case ReviewStartOutcome.Started when result.CreatedThread is not null:
                    return await AdoptReviewThreadAsync(result.CreatedThread, threadId, owner).ConfigureAwait(false);
                case ReviewStartOutcome.CreatedNotStarted:
                    await AddThreadRowAsync(result.CreatedThread, owner).ConfigureAwait(false);
                    await ShowSlashFailureAsync(
                        $"{result.FailureReason ?? "The review did not start."} The new conversation was kept in the history, and nothing was resent.").ConfigureAwait(false);
                    return false;
                case ReviewStartOutcome.NotCreated:
                    await ShowSlashFailureAsync(result.FailureReason ?? "The review did not start, and no conversation was created.").ConfigureAwait(false);
                    return false;
                default:
                    await AddThreadRowAsync(result.CreatedThread, owner).ConfigureAwait(false);
                    await ShowSlashFailureAsync(
                        "The review outcome is unknown, and it was not resent. Check the history before starting it again.").ConfigureAwait(false);
                    return false;
            }
        }
        finally
        {
            Volatile.Write(ref reviewThreadStartInFlight, 0);
        }
    }

    private Task AddThreadRowAsync(ThreadSummary? thread, OwnerSnapshot owner)
        => thread is null
            ? Task.CompletedTask
            : OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner)
                    && IsInHistoryScope(thread)
                    && string.IsNullOrWhiteSpace(thread.LinkedParentThreadId)
                    && !Threads.Any(existing => string.Equals(existing.Id, thread.Id, StringComparison.Ordinal)))
                {
                    Threads.Insert(0, thread);
                }
            });

    private async Task<bool> AdoptReviewThreadAsync(ThreadSummary thread, string sourceThreadId, OwnerSnapshot owner)
    {
        await AddThreadRowAsync(thread, owner).ConfigureAwait(false);
        bool adopted = false;
        await OnUiAsync(() =>
        {
            // A user who moved away during the start keeps their selection.
            if (!IsCurrentOwner(owner) || !string.Equals(SelectedThread?.Id, sourceThreadId, StringComparison.Ordinal))
            {
                return;
            }

            ResetTranscriptSearchForThreadChange();
            string? previousProviderId = CurrentModelProviderId;
            CancellationTokenSource? previousWorktreeRequest;
            lock (worktreeChangesRequestGate)
            {
                lock (usageScopeGate)
                {
                    lock (threadHistoryStateGate)
                    {
                        selectedThread = thread;
                        selectedThreadGeneration++;
                    }

                    InvalidateUsageForSelectionCore();
                }

                previousWorktreeRequest = InvalidateWorktreeChangesForThreadChangeCore();
            }

            CancelWorktreeChangesRequest(previousWorktreeRequest);
            RemovePlanImplementationOffers(owner, sourceThreadId);
            RefreshInteractionProjection();
            OnSelectedThreadProviderChanged(previousProviderId);
            if (IsWorktreeChangesOpen)
            {
                _ = RefreshWorktreeChangesAsync();
            }
            OnPropertyChanged(nameof(PlanModeEnabled));
            OnGoalThreadChanged(thread.Id);
            SetOriginConfirmation(null);
            IsThreadJoined = true;
            NotifyOriginBanner();
            OnPropertyChanged(nameof(SelectedThread));
            OnPropertyChanged(nameof(ShowHistoryDetails));
            NotifyModelProviderPresentationChanged();
            ThreadReadStateStatusText = string.Empty;
            NotifySelectedThreadReadStateChanged();
            OnPropertyChanged(nameof(IsHistoryOnly));
            OnPropertyChanged(nameof(EffectiveApprovalModeText));
            ResetSelectedHistoryState(thread);
            RefreshThreadApprovalSelection();
            adopted = true;
        }).ConfigureAwait(false);
        if (!adopted)
        {
            await ShowSlashStatusAsync("Code review started in a new conversation. Select it in the history to follow it.").ConfigureAwait(false);
            return true;
        }

        // Events raised before the switch were not shown, so the history read restores them.
        await ReadSelectedThreadHistoryAsync(thread, "Code review started in a new conversation.").ConfigureAwait(false);
        await RefreshThreadReadStateAfterLifecycleAsync(thread.Id, owner).ConfigureAwait(false);
        await ShowSlashStatusAsync("Code review started in a new conversation.").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecuteFastAsync(string threadId)
    {
        ServiceTierInfo? fastTier = GetSelectedModelInfo()?.ServiceTiers.FirstOrDefault(
            tier => string.Equals(tier.Id, "fast", StringComparison.OrdinalIgnoreCase));
        if (fastTier is null)
        {
            await ShowSlashFailureAsync("The selected model does not support the fast service tier.").ConfigureAwait(false);
            return false;
        }

        string? restoreTier;
        if (pendingServiceTierByThread.TryGetValue(threadId, out PendingServiceTierOverride? existing))
        {
            restoreTier = existing.RestoreTier;
        }
        else if (serviceTierRestoreByThread.TryGetValue(threadId, out string? queuedRestore))
        {
            restoreTier = queuedRestore;
        }
        else
        {
            ServiceTierOption? configured = ServiceTiers.FirstOrDefault(option =>
                option.Id.Length > 0
                && string.Equals(option.Id, settings.ServiceTierId, StringComparison.OrdinalIgnoreCase));
            restoreTier = modelCommandServiceTier ?? configured?.Id ?? GetEffectiveServiceTier(threadId);
        }

        pendingServiceTierByThread[threadId] = new PendingServiceTierOverride(fastTier.Id, restoreTier);
        await ShowSlashStatusAsync("Fast service tier will be used for the next turn.").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecuteModelAsync(string arguments)
    {
        if (!ModelCommandArgumentParser.TryParse(arguments, out ModelCommandArguments? parsed, out string? syntaxError))
        {
            await ShowSlashFailureAsync(syntaxError!).ConfigureAwait(false);
            return false;
        }

        if (parsed!.Model is null && !parsed.HasSettings)
        {
            await ShowSlashStatusAsync(
                $"Model: {SelectedModel ?? "(default)"}\r\nAvailable: {string.Join(", ", Models)}\r\n"
                + "Use /model [model] [--reasoning <level>] [--speed <tier>].").ConfigureAwait(false);
            return true;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        ModelCommandResolution? resolution = null;
        string? error = null;
        bool applied = false;
        // Resolution and application run in one UI step, so every setting changes together or none does.
        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            if (TryResolveModelCommand(parsed, out resolution, out error))
            {
                ApplyModelCommand(resolution!);
                applied = true;
            }
        }).ConfigureAwait(false);
        if (!applied)
        {
            if (error is not null)
            {
                await ShowSlashFailureAsync(error).ConfigureAwait(false);
            }

            return false;
        }

        string message = $"Model set to {resolution!.Model} for the next turn.";
        if (resolution.ReasoningEffort is { } effort)
        {
            message += effort.Length == 0 ? " Reasoning effort: model default." : $" Reasoning effort: {effort}.";
        }

        if (resolution.ServiceTierDisplay is { } speed)
        {
            message += $" Speed: {speed}.";
        }

        if (resolution.Notice is { } notice)
        {
            message += " " + notice;
        }

        await ShowSlashStatusAsync(message).ConfigureAwait(false);
        return true;
    }

    // Mirrors the Codex CLI 0.164.0 /model resolution. A null ReasoningEffort or ServiceTier keeps the
    // current setting. ServiceTierOverride carries a request value that is not a picker option.
    private sealed record ModelCommandResolution(
        string Model,
        string? ReasoningEffort,
        string? ServiceTierOptionId,
        string? ServiceTierOverride,
        string? ServiceTierDisplay,
        string? Notice);

    private const string StandardSpeed = "standard";
    private const string FlexSpeed = "flex";
    // The CLI's "no service tier" request value; every supported app-server accepts it.
    private const string DefaultServiceTierRequestValue = "default";

    private bool TryResolveModelCommand(
        ModelCommandArguments arguments,
        out ModelCommandResolution? resolution,
        out string? error)
    {
        resolution = null;
        string? model;
        if (arguments.Model is null)
        {
            model = SelectedModel;
            if (model is null)
            {
                error = "Select a model before changing its reasoning effort or speed.";
                return false;
            }
        }
        else
        {
            model = Models.FirstOrDefault(candidate => string.Equals(candidate, arguments.Model, StringComparison.Ordinal));
            if (model is null)
            {
                string[] caseInsensitive = Models
                    .Where(candidate => string.Equals(candidate, arguments.Model, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                model = caseInsensitive.Length == 1 ? caseInsensitive[0] : null;
            }

            if (model is null)
            {
                error = $"Model '{arguments.Model}' is unavailable. Use /model to see available models.";
                return false;
            }
        }

        ModelInfo? info = FindModelInfo(model);
        string? effort = null;
        if (arguments.Reasoning is { } requestedEffort)
        {
            IReadOnlyList<ReasoningEffortInfo> supported = info?.SupportedReasoningEfforts ?? Array.Empty<ReasoningEffortInfo>();
            bool matches = supported.Count == 0
                ? string.Equals(info?.DefaultReasoningEffort, requestedEffort, StringComparison.Ordinal)
                : supported.Any(option => string.Equals(option.Id, requestedEffort, StringComparison.Ordinal));
            if (!matches)
            {
                string available = supported.Count == 0
                    ? info?.DefaultReasoningEffort ?? "(none reported)"
                    : string.Join(", ", supported.Select(option => option.Id));
                error = $"Reasoning level '{requestedEffort}' is unavailable for {model}. Available: {available}.";
                return false;
            }

            // A model without a list accepts only its default, which needs no explicit request.
            effort = supported.Count == 0 ? ReasoningEffortCatalog.DefaultId : requestedEffort;
        }
        else if (arguments.Model is not null)
        {
            string? modelDefault = info?.DefaultReasoningEffort;
            effort = modelDefault is not null
                && info!.SupportedReasoningEfforts.Any(option => string.Equals(option.Id, modelDefault, StringComparison.Ordinal))
                    ? modelDefault
                    : ReasoningEffortCatalog.DefaultId;
        }

        string? tierOptionId = null;
        string? tierOverride = null;
        string? tierDisplay = null;
        string? notice = null;
        IReadOnlyList<ServiceTierInfo> tiers = info?.ServiceTiers ?? Array.Empty<ServiceTierInfo>();
        if (arguments.Speed is { } speed)
        {
            ServiceTierInfo? catalogTier = tiers.FirstOrDefault(tier => string.Equals(tier.Id, speed, StringComparison.Ordinal))
                ?? tiers.FirstOrDefault(tier => string.Equals(tier.Name, speed, StringComparison.OrdinalIgnoreCase));
            if (speed == StandardSpeed)
            {
                tierOverride = DefaultServiceTierRequestValue;
                tierDisplay = "standard";
            }
            else if (speed == FlexSpeed && catalogTier is null)
            {
                tierOverride = FlexSpeed;
                tierDisplay = FlexSpeed;
            }
            else if (catalogTier is not null)
            {
                tierOptionId = catalogTier.Id;
                tierDisplay = catalogTier.Id;
            }
            else
            {
                string available = string.Join(", ", new[] { StandardSpeed, FlexSpeed }.Concat(tiers.Select(tier => tier.Id)).Distinct(StringComparer.Ordinal));
                error = $"Speed '{speed}' is unavailable for {model}. Available: {available}.";
                return false;
            }
        }
        else if (GetCurrentRequestedServiceTier() is { } current
            && !string.Equals(current, DefaultServiceTierRequestValue, StringComparison.Ordinal)
            && !string.Equals(current, FlexSpeed, StringComparison.Ordinal)
            && !tiers.Any(tier => string.Equals(tier.Id, current, StringComparison.OrdinalIgnoreCase)))
        {
            // Unlike the CLI, which then sends no tier, fall back to an explicit normal speed.
            tierOverride = DefaultServiceTierRequestValue;
            tierDisplay = "standard";
            notice = $"{model} does not support the {current} speed, so standard speed is used.";
        }

        resolution = new ModelCommandResolution(model, effort, tierOptionId, tierOverride, tierDisplay, notice);
        error = null;
        return true;
    }

    // The tier the next turn would use apart from one-turn overrides; null when none is in effect.
    // Without an explicit extension setting the tier is inherited from config.toml, so the current
    // conversation's effective tier stands in for it.
    private string? GetCurrentRequestedServiceTier()
    {
        if (modelCommandServiceTier is not null)
        {
            return modelCommandServiceTier;
        }

        if (!string.IsNullOrEmpty(settings.ServiceTierId))
        {
            return settings.ServiceTierId;
        }

        string? threadId = SelectedThread?.Id ?? Status.ThreadId;
        string? effective = threadId is null ? null : GetEffectiveServiceTier(threadId);
        return string.IsNullOrWhiteSpace(effective) ? null : effective;
    }

    private ModelInfo? FindModelInfo(string model)
        => string.Equals(modelCatalog.DefaultModelInfo?.Id, model, StringComparison.Ordinal)
            ? modelCatalog.DefaultModelInfo
            : modelCatalog.Models.FirstOrDefault(candidate => string.Equals(candidate.Id, model, StringComparison.Ordinal));

    // Applies a 0.164.0+ resume's saved model, effort, and tier to the composer together. A null
    // effort means the model default and a null tier means normal speed. Returns a notice, or null.
    private string? ApplyResumedTurnSettings(ThreadSummary resumed)
    {
        string? model = resumed.EffectiveModelId is { } resumedModel
            ? Models.FirstOrDefault(candidate => string.Equals(candidate, resumedModel, StringComparison.Ordinal))
            : SelectedModel;
        string? notice = null;
        if (model is null)
        {
            model = SelectedModel;
            notice = $"The conversation's model {markdown.ToSafeText(resumed.EffectiveModelId ?? string.Empty).Trim()} is not in the model list, so the selected model is kept.";
            if (model is null)
            {
                return notice;
            }
        }

        ModelInfo? info = FindModelInfo(model);
        string effort = resumed.EffectiveReasoningEffort is { } savedEffort
            && info?.SupportedReasoningEfforts.Any(option => string.Equals(option.Id, savedEffort, StringComparison.Ordinal)) == true
                ? savedEffort
                : ReasoningEffortCatalog.DefaultId;
        string? tier = resumed.EffectiveServiceTier;
        bool catalogTier = tier is not null
            && info?.ServiceTiers.Any(option => string.Equals(option.Id, tier, StringComparison.OrdinalIgnoreCase)) == true;
        ApplyModelCommand(new ModelCommandResolution(
            model,
            effort,
            catalogTier ? tier : null,
            catalogTier ? null : tier ?? DefaultServiceTierRequestValue,
            null,
            null));
        return notice;
    }

    private void ApplyModelCommand(ModelCommandResolution resolution)
    {
        SelectedModel = resolution.Model;
        // /model supersedes every unsent one-turn /fast or /reasoning override. A restore entry
        // for an override that was already sent stays unless the field is set explicitly below,
        // so the conversation still returns to its earlier setting.
        pendingReasoningByThread.Clear();
        pendingServiceTierByThread.Clear();
        if (resolution.ReasoningEffort is { } effort)
        {
            settings.ReasoningEffortId = effort;
            selectedReasoningEffortId = FindReasoningEffort(effort)?.Id ?? ReasoningEffortCatalog.DefaultId;
            // A new persistent choice also supersedes the restore values.
            reasoningRestoreByThread.Clear();
            OnPropertyChanged(nameof(SelectedReasoningEffortId));
            OnPropertyChanged(nameof(ReasoningEffortHelpText));
        }

        if (resolution.ServiceTierOptionId is not null || resolution.ServiceTierOverride is not null)
        {
            settings.ServiceTierId = resolution.ServiceTierOptionId ?? ServiceTierCatalog.DefaultId;
            selectedServiceTierId = ServiceTiers.FirstOrDefault(option =>
                string.Equals(option.Id, settings.ServiceTierId, StringComparison.OrdinalIgnoreCase))?.Id
                ?? ServiceTierCatalog.DefaultId;
            modelCommandServiceTier = resolution.ServiceTierOverride;
            serviceTierRestoreByThread.Clear();
            OnPropertyChanged(nameof(SelectedServiceTierId));
            OnPropertyChanged(nameof(ServiceTierHelpText));
        }

        settingsStore.Save(settings);
    }

    // Argumentless /plan needs no conversation: a null target enables the threadless composer,
    // whose selection moves to the conversation created from it. /plan <prompt> always has one.
    private async Task<bool> ExecutePlanAsync(string? threadId, SlashCommandInvocation invocation, long goalStopFence)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        IWorkerBridge turnBridge = bridge;
        if (!await VerifyWorkspaceForSendAsync().ConfigureAwait(false) || !ReferenceEquals(turnBridge, bridge))
        {
            return false;
        }
        string prompt = invocation.Arguments.Trim();
        string? blocker = prompt.Length > 0 && threadId is not null
            ? GetCollaborationModeBlocker(threadId, forcePlanMode: true)
            : IsPlanModeAvailable ? null : PlanModeHelpText;
        if (blocker is not null)
        {
            await ShowSlashFailureAsync(blocker).ConfigureAwait(false);
            return false;
        }

        bool enabled = false;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                if (threadId is null)
                {
                    SetUnassignedPlanMode(true);
                }
                else
                {
                    SetPlanModeForThread(threadId, true);
                }

                enabled = true;
            }
        }).ConfigureAwait(false);
        if (!enabled)
        {
            return false;
        }

        if (prompt.Length == 0 || threadId is null)
        {
            await ShowSlashStatusAsync("Plan mode is enabled until you turn it off in the composer.").ConfigureAwait(false);
            return true;
        }

        ChatItemViewModel? planPrompt = null;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner) && !IsRecovering && ReferenceEquals(bridge, turnBridge))
            {
                planPrompt = new ChatItemViewModel("You", markdown.ToSafeText(prompt), ConversationEventKind.ItemStarted);
                Items.Add(planPrompt);
            }
        }).ConfigureAwait(false);
        if (planPrompt is null)
        {
            return false;
        }

        long modeRevision = Interlocked.Read(ref selectedModeRevision);
        (StartTurnRequest request, ThreadApprovalDispatchFence? approvalFence) =
            await CreateStartTurnRequestAsync(threadId, prompt, forcePlanMode: true).ConfigureAwait(false);
        if (!IsCurrentOwner(owner)
            || IsRecovering
            || !ReferenceEquals(bridge, turnBridge)
            || !await EnsureGoalStopFenceAsync(goalStopFence, threadId).ConfigureAwait(false)
            || !IsCurrentOwner(owner)
            || IsRecovering
            || !ReferenceEquals(bridge, turnBridge))
        {
            await OnUiAsync(() => Items.Remove(planPrompt)).ConfigureAwait(false);
            return false;
        }

        StampOwner(request, owner);
        Guid operationId = Guid.NewGuid();
        bool dispatchAllowed = false;
        bool restoreBeforeDispatch = false;
        await OnUiAsync(() =>
        {
            lock (permissionRecoveryGate)
            {
                if (WorkspaceChanging || !IsCurrentOwner(owner) || IsRecovering || !ReferenceEquals(bridge, turnBridge))
                {
                    return;
                }

                if (approvalFence is null || !CanDispatchThreadApproval(approvalFence)
                    || modeRevision != Interlocked.Read(ref selectedModeRevision))
                {
                    restoreBeforeDispatch = true;
                    return;
                }

                if (!TryBeginPermissionRecovery(operationId, threadId, request))
                {
                    restoreBeforeDispatch = HasPermissionRecoverySnapshotOrHold(threadId);
                    return;
                }

                RecordThreadApprovalDispatch(request);
                BeginLocalTurnStart(operationId, owner, threadId);
                dispatchAllowed = true;
            }
        }).ConfigureAwait(false);
        if (!dispatchAllowed)
        {
            await OnUiAsync(() => Items.Remove(planPrompt)).ConfigureAwait(false);
            if (restoreBeforeDispatch)
            {
                bool restored = false;
                await OnUiAsync(() =>
                {
                    if (IsCurrentOwner(owner))
                    {
                        restored = slashCommandCoordinator.TryRestoreFront(threadId, invocation);
                    }
                }).ConfigureAwait(false);
                await ShowSlashStatusAsync(restored
                    ? modeRevision != Interlocked.Read(ref selectedModeRevision)
                        ? "Plan prompt held because the conversation mode changed while it was being prepared."
                        : "Plan prompt held until the reported permissions are reviewed."
                    : "The Plan prompt was not dispatched because permissions changed, and the queue is full.").ConfigureAwait(false);
            }
            else
            {
                await ShowThreadApprovalDispatchBlockedAsync(owner, threadId).ConfigureAwait(false);
            }
            return false;
        }

        try
        {
            string planTurnId = await turnBridge.StartTurnAsync(request, lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                    EndPermissionRecovery(operationId, outcomeUnknown: false);
                if (!IsCurrentOwner(owner))
                {
                    return;
                }

                RecordStartedTurnMode(request, planTurnId);
                AcknowledgeLocalTurnStart(operationId, owner, threadId, planTurnId);
                ClearSentAttachments(request.Attachments);
                ConsumeNextTurnSettings(request);
            }).ConfigureAwait(false);
        }
        catch (WorkerRpcUnavailableException)
        {
            await OnUiAsync(() => Items.Remove(planPrompt)).ConfigureAwait(false);
            if (IsCurrentOwner(owner))
            {
                await ShowSlashFailureAsync("The Plan prompt was not sent because the Worker connection is restarting. Wait for it to reconnect, then try again.").ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && ex is not StreamJsonRpc.RemoteInvocationException { ErrorCode: WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected })
        {
            // Same as a composer send: a request that may have been dispatched keeps its pending start
            // so the turn/started notification can identify the turn.
            await OnUiAsync(() =>
            {
                EndPermissionRecovery(operationId, outcomeUnknown: true);
                NotifyPermissionRecoveryChanged();
                MarkLocalTurnStartOutcomeUnknown(operationId);
            }).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await OnUiAsync(() =>
            {
                EndPermissionRecovery(operationId, outcomeUnknown: false);
                CompletePendingLocalTurnStart(operationId);
            }).ConfigureAwait(false);
        }
        return true;
    }

    private async Task<bool> ExecuteReasoningAsync(string threadId, string arguments)
    {
        string effort = arguments.Trim();
        ModelInfo? model = GetSelectedModelInfo();
        ReasoningEffortInfo? matched = model?.SupportedReasoningEfforts.FirstOrDefault(
            option => string.Equals(option.Id, effort, StringComparison.OrdinalIgnoreCase));
        if (effort.Length == 0 || matched is null)
        {
            await ShowSlashFailureAsync("Select a reasoning effort supported by the current model.").ConfigureAwait(false);
            return false;
        }

        string? restoreEffort;
        if (pendingReasoningByThread.TryGetValue(threadId, out PendingReasoningOverride existing))
        {
            restoreEffort = existing.RestoreEffort;
        }
        else if (reasoningRestoreByThread.TryGetValue(threadId, out string? queuedRestore))
        {
            restoreEffort = queuedRestore;
        }
        else
        {
            ReasoningEffortOption? persistent = FindReasoningEffort(settings.ReasoningEffortId);
            restoreEffort = persistent is null || persistent.Id.Length == 0
                ? GetEffectiveReasoningEffort(threadId)
                : persistent.Id;
        }

        pendingReasoningByThread[threadId] = new PendingReasoningOverride(matched.Id, restoreEffort);
        await ShowSlashStatusAsync($"Reasoning effort set to {matched.Id} for the next turn in this thread.").ConfigureAwait(false);
        return true;
    }

    private string? GetEffectiveReasoningEffort(string threadId)
    {
        ThreadSummary? thread = SelectedThread;
        if (thread is not null && string.Equals(thread.Id, threadId, StringComparison.Ordinal))
        {
            return thread.EffectiveReasoningEffort;
        }

        return string.Equals(Status.ThreadId, threadId, StringComparison.Ordinal)
            ? Status.EffectiveReasoningEffort
            : null;
    }

    private async Task<bool> ExecuteIdeContextAsync()
    {
        ideContextEnabled = !ideContextEnabled;
        await ShowSlashStatusAsync(
            ideContextEnabled
                ? "IDE context is enabled for future turns."
                : "IDE context is disabled for future turns.").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecuteInitAsync()
    {
        string? root = workingDirectory
            ?? await workspaceDirectoryResolver.TryResolveFromWorkspaceAsync(lifetime.Token).ConfigureAwait(false);
        AgentsFileInitializationResult result = await agentsFileInitializer.InitializeAsync(root, lifetime.Token).ConfigureAwait(false);
        if (result.Status is AgentsFileInitializationStatus.Failed or AgentsFileInitializationStatus.InvalidWorkspace)
        {
            await ShowSlashFailureAsync(result.Message).ConfigureAwait(false);
            return false;
        }

        await ShowSlashStatusAsync(result.Message).ConfigureAwait(false);
        return result.Status is AgentsFileInitializationStatus.Created or AgentsFileInitializationStatus.AlreadyExists;
    }

    private async Task<bool> ExecuteStatusAsync(string? threadId)
    {
        if (IsUsageAvailable)
        {
            await RefreshUsageAsync(force: true).ConfigureAwait(false);
        }

        string usage = Usage.SlashStatusText;
        string desiredReasoning = string.IsNullOrEmpty(settings.ReasoningEffortId)
            ? "(config.toml)"
            : markdown.ToSafeText(settings.ReasoningEffortId);
        TurnSettingResolution nextReasoning = threadId is null
            ? new TurnSettingResolution(false, null)
            : ResolveReasoningSetting(threadId);
        string nextReasoningText = nextReasoning.HasValue
            ? nextReasoning.Value ?? "(explicit null)"
            : "(config.toml)";
        string desiredServiceTier = string.IsNullOrEmpty(settings.ServiceTierId)
            ? "(config.toml)"
            : markdown.ToSafeText(settings.ServiceTierId);
        string effectiveServiceTier = threadId is null
            ? Status.EffectiveServiceTier ?? "(unknown)"
            : GetEffectiveServiceTier(threadId) ?? "(config/default)";
        TurnSettingResolution nextServiceTier = threadId is null
            ? new TurnSettingResolution(false, null)
            : ResolveServiceTierSetting(threadId);
        string pendingServiceTier = threadId is not null
            && pendingServiceTierByThread.TryGetValue(threadId, out PendingServiceTierOverride? pending)
                ? pending.Tier
                : "(none)";
        string nextServiceTierText = nextServiceTier.HasValue
            ? nextServiceTier.Value ?? "(explicit null)"
            : "(config.toml)";
        string message = string.Join(
            "\r\n",
            $"Connection: {Status.State}",
            $"Thread: {threadId ?? "(none)"}",
            $"Model: {SelectedModel ?? "(default)"}",
            $"Desired reasoning effort: {desiredReasoning}",
            $"Effective reasoning effort: {GetEffectiveReasoningEffort(threadId ?? string.Empty) ?? "(not reported)"}",
            $"Next-turn reasoning effort: {nextReasoningText}",
            $"Desired service tier: {desiredServiceTier}",
            $"Effective service tier: {effectiveServiceTier}",
            $"Pending service-tier override: {pendingServiceTier}",
            $"Next-turn service tier: {nextServiceTierText}",
            $"Collaboration mode: {(GetPlanModeForThread(threadId) ? "plan" : "default")}",
            $"Desired permissions: {DesiredApprovalModeText}",
            $"Effective permissions: {EffectiveApprovalModeText}",
            FormatServerConfirmedPermissionStatus(threadId),
            $"Active model provider: {GetStatusProviderDisplayText()}",
            $"Next-turn approval policy: {GetTurnApprovalPolicy() ?? "(config.toml)"}",
            $"Next-turn sandbox: {GetTurnSandboxMode() ?? "(config.toml)"}",
            $"IDE context: {(ideContextEnabled ? "enabled" : "disabled")}",
            $"Queued commands: {slashCommandCoordinator.GetQueueCount(threadId)}",
            $"Usage: {usage}");
        await OnUiAsync(() =>
        {
            // Repeat the live-region announcement when /status is run again.
            SlashCommands.ClearStatusAnnouncement();
            ShowSlashStatusOnUi(message, LocalizedStrings.Get("SlashCommand.StatusDisplayed"));
        }).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExecutePermissionsAsync(string arguments)
    {
        string requested = arguments.Trim();
        if (requested.Length == 0)
        {
            string choices = string.Join(", ", ApprovalModes.Select(mode => $"{mode.Id} ({mode.DisplayText})"));
            await ShowSlashStatusAsync(
                $"Desired permissions: {DesiredApprovalModeText}\r\nEffective permissions: {EffectiveApprovalModeText}\r\nAvailable: {choices}").ConfigureAwait(false);
            return true;
        }

        ApprovalModeOption? option = ApprovalModes.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, requested, StringComparison.OrdinalIgnoreCase));
        if (option is null)
        {
            ApprovalModeOption[] displayMatches = ApprovalModes
                .Where(candidate => string.Equals(candidate.DisplayText, requested, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (displayMatches.Length > 1)
            {
                await ShowSlashFailureAsync("That display name is ambiguous. Select a mode by stable ID.").ConfigureAwait(false);
                return false;
            }

            option = displayMatches.SingleOrDefault();
        }

        if (option is null)
        {
            string availableIds = string.Join(", ", ApprovalModes.Select(mode => mode.Id));
            await ShowSlashFailureAsync($"Select a permission mode by stable ID. Available: {availableIds}.").ConfigureAwait(false);
            return false;
        }

        if (!IsApprovalModeEnabled)
        {
            await ShowSlashStatusAsync("Chat mode is fixed to a read-only sandbox without approval prompts. Switch to Agent mode to select permissions.").ConfigureAwait(false);
            return true;
        }

        RequestApprovalMode(option);
        await ShowSlashStatusAsync(HasApprovalModeConfirmation
            ? ApprovalModeConfirmationText
            : $"Permissions set to {option.DisplayText}.").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleOperationResultAsync(
        SlashCommandId commandId,
        AppServerOperationResult result,
        string successMessage)
    {
        if (!await EnsureOperationSupportedAsync(commandId, result).ConfigureAwait(false))
        {
            return false;
        }

        await ShowSlashStatusAsync(successMessage).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> EnsureOperationSupportedAsync(
        SlashCommandId commandId,
        AppServerOperationResult result,
        Func<bool>? isCurrent = null)
    {
        if (result.IsSupported)
        {
            return true;
        }

        string reason = string.IsNullOrWhiteSpace(result.UnavailableReason)
            ? "The app-server does not support this command."
            : result.UnavailableReason;

        await OnUiAsync(() =>
        {
            if (isCurrent is not null && !isCurrent())
            {
                return;
            }

            unavailableSlashCommands.Add(commandId);
            ShowSlashFailureOnUi(reason);
            UpdateComposerSuggestions(ComposerText);
        }).ConfigureAwait(false);
        return false;
    }

    private static string FormatGoal(ThreadGoalResult result)
    {
        if (result.Cleared)
        {
            return "The thread goal was cleared.";
        }

        return result.Goal is null
            ? "No goal is set for this thread."
            : $"Goal: {result.Goal.Objective}\r\nStatus: {result.Goal.Status}\r\nTokens used: {result.Goal.TokensUsed}";
    }

    private Task ShowSlashStatusAsync(string message)
        => OnUiAsync(() => ShowSlashStatusOnUi(message));

    private void ShowSlashStatusOnUi(string message, string? composerAnnouncement = null)
    {
        string safeMessage = markdown.ToSafeText(message);
        SlashCommands.ShowStatus(composerAnnouncement ?? safeMessage);
        Items.Add(new ChatItemViewModel("Status", safeMessage, ConversationEventKind.ItemCompleted));
    }

    private Task ShowSlashFailureAsync(string message)
        => OnUiAsync(() => ShowSlashFailureOnUi(message));

    private void ShowSlashFailureOnUi(string message)
    {
        string safeMessage = markdown.ToSafeText(message);
        SlashCommands.ShowFailure(safeMessage);
        Items.Add(new ChatItemViewModel("Error", safeMessage, ConversationEventKind.Error));
    }

    // Drains the given thread queues followed by the session-scoped queue (commands queued
    // before any thread existed). A failed command has already been surfaced to the user, so
    // draining continues past it; only a successfully started turn pauses the drain, and the
    // next turn-completed state change resumes it.
    private async Task DrainSlashQueuesAsync(params string?[] threadIds)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long goalFenceVersion = CaptureGoalStopFenceVersion();
        // A pending /permissions confirmation holds the queue: queued commands must not run under
        // the permissions the user is still deciding to change.
        if ((SelectedThread is not null && (!IsThreadJoined || !IsThreadApprovalAccountResolved
                || threadApprovalSelectionLoading || pendingThreadApprovalSave is not null))
            || IsGoalStopUnresolved
            || HasPermissionRecoverySnapshotOrHold(SelectedThread?.Id)
            || pendingApprovalMode is not null
            || Status.TurnId is not null
            || Interlocked.CompareExchange(ref drainingSlashQueue, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var queueKeys = new List<string?>();
            foreach (string? threadId in threadIds)
            {
                if (!string.IsNullOrWhiteSpace(threadId) && !queueKeys.Contains(threadId))
                {
                    queueKeys.Add(threadId);
                }
            }

            queueKeys.Add(null);
            foreach (string? queueKey in queueKeys)
            {
                // Thread-scoped queues belong to that selected, explicitly joined conversation.
                // Session commands remain drainable when no conversation is selected.
                if (queueKey is not null
                    && (!IsThreadJoined || !string.Equals(SelectedThread?.Id, queueKey, StringComparison.Ordinal)))
                {
                    continue;
                }

                // The session queue (queueKey null) holds commands issued before any thread
                // existed. By drain time a thread may already be selected, so target that
                // thread instead of leaving thread-optional commands (e.g. /status) contextless.
                string? executionThreadId = queueKey ?? SelectedThread?.Id;
                while (IsCurrentOwner(owner)
                    && goalFenceVersion == CaptureGoalStopFenceVersion()
                    && !IsGoalStopUnresolved
                    && !HasPermissionRecoverySnapshotOrHold(executionThreadId)
                    && await CanSendWithRecoveredPermissionsAsync(executionThreadId).ConfigureAwait(false)
                    && pendingApprovalMode is null
                    && (SelectedThread is null || (IsThreadJoined && IsThreadApprovalAccountResolved
                        && !threadApprovalSelectionLoading && pendingThreadApprovalSave is null))
                    && Status.TurnId is null
                    && slashCommandCoordinator.TryDequeue(queueKey, out SlashCommandInvocation? invocation)
                    && invocation is not null)
                {
                    bool succeeded = await ExecuteSlashCommandAsync(invocation, executionThreadId, owner, goalFenceVersion).ConfigureAwait(false);
                    if (succeeded && invocation.StartsTurn)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref drainingSlashQueue, 0);
        }
    }

    private enum FeedbackSubmissionChoice
    {
        Cancel,
        Send,
    }

    private Task UseSuggestionAsync(string text)
    {
        SetComposerText(text);
        return Task.CompletedTask;
    }

    // Agent/Chat mode is a per-turn preset over the codex app-server approval policy and sandbox.
    // Chat: conversation only (read-only sandbox, approvals never prompted so no edits run).
    // Agent/unknown: omit the overrides so the app-server defaults apply to the turn.
    internal static string? MapModeToApprovalPolicy(string? mode)
        => string.Equals(mode, "Chat", StringComparison.Ordinal) ? "never" : null;

    internal static string? MapModeToSandbox(string? mode)
        => string.Equals(mode, "Chat", StringComparison.Ordinal) ? "readOnly" : null;

    private string? GetTurnApprovalPolicy()
        => string.Equals(SelectedMode, "Chat", StringComparison.Ordinal) ? "never" : SelectedApprovalMode?.ApprovalPolicy;

    private string? GetTurnSandboxMode()
        => string.Equals(SelectedMode, "Chat", StringComparison.Ordinal) ? "readOnly" : SelectedApprovalMode?.SandboxMode;

    private string? GetTurnApprovalsReviewer()
        => string.Equals(SelectedMode, "Chat", StringComparison.Ordinal) ? "user" : SelectedApprovalMode?.ApprovalsReviewer;

    private string? GetTurnPermissions()
        => string.Equals(SelectedMode, "Chat", StringComparison.Ordinal) ? null : SelectedApprovalMode?.Permissions;

    private ApprovalModeOption? FindApprovalMode(string? id)
        => ApprovalModes.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));

    private void RequestApprovalMode(ApprovalModeOption option)
    {
        lock (threadApprovalSelectionGate)
        {
            RequestApprovalModeCore(option);
        }
    }

    private void RequestApprovalModeCore(ApprovalModeOption option)
    {
        if (HasPermissionRecoveryHold)
        {
            _ = ShowSlashStatusAsync("Review the effective permissions before changing permission mode.");
            return;
        }

        if (SelectedThread is not null && !IsThreadApprovalAccountResolved)
        {
            _ = ShowSlashStatusAsync("Wait for the account to be verified before selecting permissions.");
            return;
        }

        if (option.Source == "Loading" || (option.Source == "PermissionProfile" && !IsCurrentPermissionProfile(option.Id)))
        {
            _ = PopulatePermissionProfilesAsync();
            _ = ShowSlashStatusAsync("Wait for the permission profile catalog to finish loading.");
            return;
        }

        bool alreadyExplicit = SelectedThread is { } selected
            ? explicitThreadApprovalSelections.TryGetValue(selected.Id, out string? explicitId) && explicitId == option.Id
            : threadlessApprovalSelection == option.Id;
        bool usesReported = SelectedThread is { } current
            && permissionRecovery.UsesReported(current.Id, GetSelectedEffectivePermissions());
        bool selectionConfirmed = option.Id != ApprovalModeCatalog.FullAccessId
            || confirmedFullApprovalThreads.Contains(CurrentApprovalThreadKey);
        bool customClean = option.Id != ApprovalModeCatalog.CustomId || SelectedThread is null
            || cleanApprovalThreads.Contains(SelectedThread.Id);
        if (selectedApprovalMode?.Id == option.Id && alreadyExplicit && !usesReported
            && pendingApprovalMode is null && selectionConfirmed && customClean)
        {
            return;
        }

        userThreadApprovalSelectionRevision++;
        threadApprovalSelectionRevision++;
        threadApprovalSelectionLoading = false;
        ClearApprovalModeConfirmation();
        bool requiresFullAccessConfirmation = option.Id == ApprovalModeCatalog.FullAccessId
            && !confirmedFullApprovalThreads.Contains(CurrentApprovalThreadKey);
        bool requiresNewThread = option.Id == ApprovalModeCatalog.CustomId
            && SelectedThread is { } thread && !cleanApprovalThreads.Contains(thread.Id);
        if (requiresFullAccessConfirmation || requiresNewThread)
        {
            BeginApprovalModeConfirmation(option, requiresNewThread);
            NotifyThreadApprovalPresentation();
            return;
        }

        ApplyApprovalMode(option);
    }

    private void BeginApprovalModeConfirmation(ApprovalModeOption option, bool startsNewThread)
    {
        pendingApprovalMode = option;
        confirmationStartsNewThread = startsNewThread;
        threadApprovalConfirmationFence = new ThreadApprovalConfirmationFence(
            CaptureOwnerSnapshot(), SelectedThread?.Id, Interlocked.Read(ref selectedThreadGeneration),
            threadApprovalSelectionRevision);
        ApprovalModeConfirmationText = startsNewThread
            ? "Custom cannot reset approval overrides already applied to this thread. Start a new thread and use config.toml settings?"
            : "Full access disables the Codex sandbox and normal approval prompts. Operations may run without any request reaching the extension approval policy. Continue?";
        OnPropertyChanged(nameof(HasApprovalModeConfirmation));
        ConfirmApprovalModeCommand.RaiseCanExecuteChanged();
        CancelApprovalModeCommand.RaiseCanExecuteChanged();
    }

    private async Task ConfirmApprovalModeAsync()
    {
        ApprovalModeOption? option = pendingApprovalMode;
        ThreadApprovalConfirmationFence? fence = threadApprovalConfirmationFence;
        if (option is null || fence is null || !IsThreadApprovalConfirmationCurrent())
        {
            return;
        }

        if (pendingReportedPermissionConfirmation is { } reportedConfirmation)
        {
            await OnUiAsync(() =>
            {
                if (!ReferenceEquals(fence, threadApprovalConfirmationFence) || !IsThreadApprovalConfirmationCurrent())
                {
                    return;
                }

                EffectiveApprovalState? effective = GetSelectedEffectivePermissions();
                if (CanUseReportedPermissions() && SelectedThread is { } thread && effective is not null
                    && ReportedPermissionConfirmation.From(effective) == reportedConfirmation
                    && permissionRecovery.UseReported(thread.Id, effective))
                {
                    ClearApprovalModeConfirmation();
                    NotifyPermissionRecoveryChanged();
                }
                else
                {
                    ClearApprovalModeConfirmation();
                    ShowSlashStatusOnUi("Reported permissions changed. Review them again before continuing.");
                }
            }).ConfigureAwait(false);
        }
        else if (confirmationStartsNewThread)
        {
            if (Status.State != WorkerConnectionState.Ready)
            {
                ApprovalModeConfirmationText = "Finish or interrupt the active turn before starting a new thread with Custom settings.";
                return;
            }

            await CreateThreadAsync(option, fence).ConfigureAwait(false);
        }
        else
        {
            await OnUiAsync(() =>
            {
                if (ReferenceEquals(fence, threadApprovalConfirmationFence) && IsThreadApprovalConfirmationCurrent())
                {
                    ApplyApprovalMode(option, fullConfirmed: true);
                }
            }).ConfigureAwait(false);
        }

        await DrainSlashQueuesAsync(SelectedThread?.Id).ConfigureAwait(false);
    }

    private Task CancelApprovalModeAsync()
    {
        if (!IsThreadApprovalConfirmationCurrent())
        {
            ClearApprovalModeConfirmation();
            RefreshThreadApprovalSelection();
            return DrainSlashQueuesAsync(SelectedThread?.Id);
        }

        if (pendingReportedPermissionConfirmation is not null)
        {
            threadApprovalSelectionRevision++;
            ClearApprovalModeConfirmation();
            return Task.CompletedTask;
        }

        // Keep the saved selection intact when a restored selection is cancelled.
        if (selectedApprovalMode is { } active && ReferenceEquals(active, pendingApprovalMode))
        {
            if (lastNonFullThreadApprovalSelections.TryGetValue(CurrentApprovalThreadKey, out string? previous)
                && FindApprovalMode(previous) is { } fallback
                && fallback.Id != ApprovalModeCatalog.FullAccessId
                && (fallback.Id != ApprovalModeCatalog.CustomId || SelectedThread is null || cleanApprovalThreads.Contains(SelectedThread.Id)))
            {
                selectedApprovalMode = fallback;
                threadApprovalSelectionRequiresChoice = false;
            }
            else
            {
                selectedApprovalMode = null;
                threadApprovalSelectionRequiresChoice = true;
                threadApprovalSelectionWarning = "Select a permission mode before sending.";
            }
        }

        if (selectedApprovalMode is null)
        {
            threadApprovalSelectionRequiresChoice = true;
            threadApprovalSelectionWarning = "Select a permission mode before sending.";
        }
        threadApprovalSelectionRevision++;
        ClearApprovalModeConfirmation();
        NotifyThreadApprovalPresentation();
        return DrainSlashQueuesAsync(SelectedThread?.Id);
    }

    private void ApplyApprovalMode(ApprovalModeOption option, bool fullConfirmed = false)
    {
        lock (threadApprovalSelectionGate)
        {
            ApplyApprovalModeCore(option, fullConfirmed);
        }
    }

    private void ApplyApprovalModeCore(ApprovalModeOption option, bool fullConfirmed = false)
    {
        string scope = CurrentApprovalThreadKey;
        threadApprovalSelectionWarning = null;
        unresolvedThreadApprovalModeId = null;
        threadApprovalSelectionRevision++;
        ClearApprovalModeConfirmation();
        threadApprovalSelectionRequiresChoice = false;
        threadApprovalSelectionLoading = false;
        selectedApprovalMode = option;

        if (option.Id == ApprovalModeCatalog.FullAccessId && fullConfirmed)
        {
            confirmedFullApprovalThreads.Add(scope);
        }
        else if (option.Id != ApprovalModeCatalog.FullAccessId)
        {
            confirmedFullApprovalThreads.Remove(scope);
            lastNonFullThreadApprovalSelections[scope] = option.Id;
        }

        if (SelectedThread is { } thread)
        {
            permissionRecovery.SelectMode(thread.Id);
            SaveThreadApprovalSelection(thread.Id, option.Id);
            NotifyPermissionRecoveryChanged();
        }
        else
        {
            threadlessApprovalSelection = option.Id;
        }

        NotifyThreadApprovalPresentation();
    }

    private void ClearApprovalModeConfirmationState()
    {
        pendingApprovalMode = null;
        confirmationStartsNewThread = false;
        threadApprovalConfirmationFence = null;
        pendingReportedPermissionConfirmation = null;
        approvalModeConfirmationText = string.Empty;
    }

    private void NotifyApprovalModeConfirmationChanged()
    {
        OnPropertyChanged(nameof(ApprovalModeConfirmationText));
        OnPropertyChanged(nameof(HasApprovalModeConfirmation));
        ConfirmApprovalModeCommand.RaiseCanExecuteChanged();
        CancelApprovalModeCommand.RaiseCanExecuteChanged();
    }

    private void ClearApprovalModeConfirmation()
    {
        ClearApprovalModeConfirmationState();
        NotifyApprovalModeConfirmationChanged();
    }

    private async Task AttachAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        IReadOnlyList<string> selectedFiles = await filePickerService
            .PickFilesAsync(workingDirectory, lifetime.Token)
            .ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            foreach (string path in selectedFiles)
            {
                if (PendingAttachments.Count >= 10)
                {
                    break;
                }

                TryAddPendingAttachment(path);
            }
        }).ConfigureAwait(false);
    }

    private bool TryAddPendingAttachment(string path)
    {
        if (PendingAttachments.Count >= 10)
        {
            return false;
        }

        string fullPath;
        try
        {
            string absolutePath = Path.GetFullPath(path);
            if (!LocalPath.TryCreate(absolutePath, out LocalPath localPath))
            {
                ExtensionDiagnostics.Write("Ignoring an attachment path outside the supported local path domain");
                return false;
            }

            fullPath = localPath.Value;
        }

        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ExtensionDiagnostics.Write("Ignoring an invalid attachment path", ex);
            return false;
        }

        if (!File.Exists(fullPath)
            || protectedDirectoryPolicy.IsProtected(fullPath)
            || PendingAttachments.Any(
                attachment => string.Equals(attachment.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        PendingAttachments.Add(new AttachmentChipViewModel(fullPath, markdown, RemovePendingAttachmentAsync, SavePendingAsThreadAttachmentAsync));
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(ComposerAdmissionReason));
        OnPropertyChanged(nameof(HasComposerAdmissionReason));
        RaiseCommandStates();
        return true;
    }

    private Task RemovePendingAttachmentAsync(AttachmentChipViewModel attachment)
    {
        PendingAttachments.Remove(attachment);
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(ComposerAdmissionReason));
        OnPropertyChanged(nameof(HasComposerAdmissionReason));
        RaiseCommandStates();
        return Task.CompletedTask;
    }

    private void ClearSentAttachments(IReadOnlyList<AttachmentInfo> sentAttachments)
    {
        if (PendingAttachments.Count == 0 || sentAttachments.Count == 0)
        {
            return;
        }

        var sentPaths = new HashSet<string>(
            sentAttachments.Select(attachment => attachment.Path),
            StringComparer.OrdinalIgnoreCase);
        for (int index = PendingAttachments.Count - 1; index >= 0; index--)
        {
            if (sentPaths.Contains(PendingAttachments[index].FullPath))
            {
                PendingAttachments.RemoveAt(index);
            }
        }

        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(ComposerAdmissionReason));
        OnPropertyChanged(nameof(HasComposerAdmissionReason));
        RaiseCommandStates();
    }

    private static bool IsImageAttachment(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";

    private async Task InterruptAsync()
    {
        if (IsGoalPrimaryMode || !CanInterruptSelectedThread() || Status.ThreadId is null || Status.TurnId is null)
        {
            return;
        }

        // The click time anchors the Worker's interrupt timings in the shared diagnostics log.
        ExtensionDiagnostics.Write($"Interrupt requested by user thread={Status.ThreadId} turn={Status.TurnId}");
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        await RunTrackedMutationAsync("Interrupt request", owner, () => bridge.InterruptTurnAsync(
            StampOwner(new InterruptTurnRequest { ThreadId = Status.ThreadId, TurnId = Status.TurnId }),
            lifetime.Token)).ConfigureAwait(false);
    }

    private async Task OnStateChangedAsync(IWorkerBridge statusBridge, WorkerNotification<WorkerStatus> notification)
    {
        WorkerStatus value = notification.Value;
        bool applied = false;
        bool reconnected = false;
        bool refreshThreadManagementData = false;
        await OnUiAsync(() =>
        {
            if (!ReferenceEquals(statusBridge, bridge) || !CanApplyStatusNotification(notification))
            {
                return;
            }

            WorkerStatus previousStatus = Status;
            WorkerConnectionState previous = previousStatus.State;
            reconnected = value.State == WorkerConnectionState.Ready
                && previous is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval);
            Status = value;
            _ = OnThreadManagementOwnerChanged();
            refreshThreadManagementData = value.State == WorkerConnectionState.Ready && threadManagementOwnerDataRefreshPending;
            NotifyThreadManagementCanExecuteChanged();
            ReadGatewayOAuthCommand.RaiseCanExecuteChanged();
            LoginGatewayOAuthCommand.RaiseCanExecuteChanged();
            CancelGatewayOAuthCommand.RaiseCanExecuteChanged();
            OpenGatewayAuthorizationCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(ShowGatewayOAuthLogin));
            OnPropertyChanged(nameof(ShowGatewayOAuthCancel));
            applied = true;
            if (SelectedThread is not null
                && string.Equals(SelectedThread.Id, value.ThreadId, StringComparison.Ordinal))
            {
                SelectedThread.EffectiveReasoningEffort = value.EffectiveReasoningEffort;
                SelectedThread.EffectiveServiceTier = value.EffectiveServiceTier;
                if (string.Equals(value.EffectiveApprovalState?.ThreadId, SelectedThread.Id, StringComparison.Ordinal))
                {
                    ApplyPermissionEvidence(SelectedThread, value.EffectiveApprovalState, isResume: false);
                    NotifyPermissionRecoveryChanged();
                }
            }
            if (value.State is WorkerConnectionState.Disconnected or WorkerConnectionState.Degraded)
            {
                IReadOnlyList<SlashCommandInvocation> canceled = slashCommandCoordinator.CancelAll();
                if (canceled.Count > 0)
                {
                    string cancellationMessage = markdown.ToSafeText(
                        $"Canceled {canceled.Count} queued slash commands because the worker connection ended.");
                    SlashCommands.ShowFailure(cancellationMessage);
                    Items.Add(new ChatItemViewModel("Status", cancellationMessage, ConversationEventKind.ItemCompleted));
                }
            }
            else if (previousStatus.TurnId is not null && value.TurnId is null)
            {
                // Drain the completed turn's queue and the selected thread's queue: the user
                // may have queued commands for a different thread while the turn was running.
                _ = DrainSlashQueuesAsync(previousStatus.ThreadId ?? value.ThreadId, SelectedThread?.Id);
            }

            if (value.State == previous)
            {
                return;
            }

            // Connection open/close/degraded transitions are diagnostics, not transcript content —
            // log them to the Output channel (issue #17). The status chip in the panel header still
            // reflects the current state through the Status binding.
            string? connectionLine = value.State switch
            {
                WorkerConnectionState.Connecting => "[connection] Connecting to codex app-server...",
                WorkerConnectionState.Ready => "[connection] Connected to codex app-server.",
                WorkerConnectionState.Degraded => $"[connection] Connection degraded: {value.Message}",
                WorkerConnectionState.Disconnected => $"[connection] Disconnected: {value.Message}",
                _ => null,
            };
            if (connectionLine is not null)
            {
                _ = ExtensionDiagnostics.WriteOutputAsync(outputChannel, connectionLine);
            }

            // Surface the worker's curated, user-actionable message (network failure, connect
            // failure, app-server exit) in the panel as a concise error item — never raw JSON. The
            // worker only sets Degraded with such a message, so this is the panel's actionable-error
            // path now that raw Error events are routed to Output.
            if (value.State == WorkerConnectionState.Degraded && !string.IsNullOrWhiteSpace(value.Message))
            {
                string errorText = markdown.ToSafeText(value.Message);
                ChatItemViewModel? last = Items.LastOrDefault();
                if (last is null
                    || last.Kind != ConversationEventKind.Error
                    || !string.Equals(last.Text, errorText, StringComparison.Ordinal))
                {
                    Items.Add(new ChatItemViewModel("Error", errorText, ConversationEventKind.Error));
                }
            }
        }).ConfigureAwait(false);

        if (applied && reconnected && IsNotificationCurrent(notification) && HasPermissionRecoverySnapshot)
        {
            await RefreshPermissionRecoveryOwnerAsync(NotificationOwner(notification)).ConfigureAwait(false);
        }

        if (applied && refreshThreadManagementData)
        {
            bool refreshIsCurrent = false;
            await OnUiAsync(() =>
            {
                refreshIsCurrent = IsNotificationCurrent(notification)
                    && Status.State == WorkerConnectionState.Ready
                    && threadManagementOwnerDataRefreshPending;
                if (refreshIsCurrent)
                {
                    threadManagementOwnerDataRefreshPending = false;
                }
            }).ConfigureAwait(false);
            if (refreshIsCurrent)
            {
                await RefreshThreadManagementOwnerDataAsync().ConfigureAwait(false);
            }
        }

        // Only a reconnect refreshes the goal read-only; turn boundaries are covered by goal
        // notifications. No stop or other goal mutation is ever replayed.
        if (applied
            && reconnected
            && IsNotificationCurrent(notification)
            && SelectedThread is not null
            && IsThreadJoined)
        {
            _ = LoadSelectedThreadGoalAsync(SelectedThread.Id);
        }

        if (applied
            && IsNotificationCurrent(notification)
            && value.State == WorkerConnectionState.Ready
            && IsUsageAvailable
            && usageFetchedGeneration != usageConnectionGeneration)
        {
            await RefreshUsageAsync(force: false).ConfigureAwait(false);
        }

        if (applied && value.State == WorkerConnectionState.Degraded)
        {
            IWorkerBridge source = bridge;
            if (ConnectionRecoveryCoordinator.IsTransient(value.RecoveryFailureKind))
            {
                _ = HandleConnectionLostAsync(source, value.RecoveryFailureKind);
            }
            else
            {
                // A newer Ready may have been applied concurrently; the gate orders the decision against it.
                await OnUiAsync(() => TryShowConnectionFailureStatus(
                    value.RecoveryFailureKind,
                    () => ReferenceEquals(source, bridge)
                        && IsNotificationCurrent(notification)
                        && Status.State == WorkerConnectionState.Degraded)).ConfigureAwait(false);
            }
        }
    }

    private async Task OnAccountChangedAsync(IWorkerBridge eventBridge, WorkerNotification<AccountStatus> notification)
    {
        AccountStatus value = notification.Value;
        await OnUiAsync(() =>
        {
            if (ReferenceEquals(eventBridge, bridge) && IsNotificationCurrent(notification))
            {
                ExtensionDiagnostics.Write($"Account status notification received state={value.State} plan={value.PlanType ?? "none"}");
                UpdateAccount(value);
            }
        }).ConfigureAwait(false);
        if (ReferenceEquals(eventBridge, bridge) && IsNotificationCurrent(notification)
            && value.State == AccountState.SignedIn
            && Status.State == WorkerConnectionState.Ready)
        {
            await RefreshUsageAsync(force: false).ConfigureAwait(false);
        }
    }

    private bool IsFileSuggestionRefreshCurrent(CancellationTokenSource refresh, OwnerSnapshot owner)
        => ReferenceEquals(fileSuggestionRefresh, refresh)
            && !refresh.IsCancellationRequested
            && IsCurrentOwner(owner);

    private async Task OnContextCompactedAsync(WorkerNotification<ContextCompactionEvent> notification)
    {
        ContextCompactionEvent value = notification.Value;
        if (!value.IsCompleted)
        {
            return;
        }

        await OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                CompleteCompactionTracking(value.ThreadId);
                if (IsCompactionThreadSelected(value.ThreadId))
                {
                    string message = markdown.ToSafeText("Context compaction completed.");
                    SlashCommands.ShowStatus(message);
                    Items.Add(new ChatItemViewModel("Status", message, ConversationEventKind.ItemCompleted));
                }
            }
        }).ConfigureAwait(false);

        // Compaction consumes model calls but the app-server does not always follow it with a
        // turn/completed notification (see WorkerRpcService.PublishContextCompactedAsync). Treat
        // completed compaction as its own usage-consumption boundary so the header and flyout do
        // not go stale until the next turn or TTL-driven refresh.
        if (IsNotificationCurrent(notification))
        {
            await RefreshUsageAsync(force: true).ConfigureAwait(false);
        }
    }

    private Task OnReviewModeChangedAsync(WorkerNotification<ReviewModeEvent> notification)
    {
        ReviewModeEvent value = notification.Value;
        string message = value.ChangeKind == ReviewModeChangeKind.Entered
            ? "Code review mode started."
            : string.IsNullOrWhiteSpace(value.Review)
                ? "Code review mode completed."
                : $"Code review completed.\r\n{value.Review}";
        return OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                string safeMessage = markdown.ToSafeText(message);
                SlashCommands.ShowStatus(safeMessage);
                Items.Add(new ChatItemViewModel("Status", safeMessage, ConversationEventKind.ItemCompleted));
            }
        });
    }

    private async Task OnThreadGoalChangedAsync(WorkerNotification<ThreadGoalEvent> notification)
    {
        ThreadGoalEvent value = notification.Value;
        var result = new ThreadGoalResult
        {
            Goal = value.Goal,
            Cleared = value.IsCleared,
        };
        await ApplyThreadGoalNotificationAsync(notification, result).ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                string safeMessage = markdown.ToSafeText(FormatGoal(result));
                SlashCommands.ShowStatus(safeMessage);
                Items.Add(new ChatItemViewModel("Status", safeMessage, ConversationEventKind.ItemCompleted));
            }
        }).ConfigureAwait(false);
    }

    private Task OnRateLimitsChangedAsync(WorkerNotification<RateLimitsResult> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                long generation = Volatile.Read(ref usageConnectionGeneration);
                lock (usageScopeGate)
                {
                    ApplyRateLimitsPush(notification.Value, generation, Volatile.Read(ref rateLimitPushVersion));
                }
            }
        });

    private void ApplyRateLimitsPush(RateLimitsResult value, long generation, long pushVersion)
    {
        if (!IsUsageAvailable || pushVersion != rateLimitPushVersion
            || generation != Volatile.Read(ref usageConnectionGeneration))
        {
            return;
        }

        DateTimeOffset refreshedAt = timeProvider.GetUtcNow();
        string? threadId = SelectedThread?.Id;
        string? providerId = CurrentModelProviderId;
        string? pushedId = value.RateLimits?.LimitId;
        bool activeProviderIsCodex = UsagePresentation.IsCodexProvider(providerId);
        bool pushedProviderIsCodex = UsagePresentation.IsCodexProvider(pushedId);
        bool hasActiveProviderLimits = !string.IsNullOrWhiteSpace(providerId)
            && value.RateLimitsByLimitId.Any(pair =>
                string.Equals(pair.Key, providerId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Value.LimitId, providerId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(providerId)
            && !string.Equals(providerId, pushedId, StringComparison.OrdinalIgnoreCase)
            && !hasActiveProviderLimits
            && !(activeProviderIsCodex && (string.IsNullOrWhiteSpace(pushedId) || pushedProviderIsCodex)))
        {
            if (IsUsageOpen && string.IsNullOrWhiteSpace(pushedId) && !activeProviderIsCodex)
            {
                _ = RefreshUsageAsync(force: true);
            }

            return;
        }

        Interlocked.Increment(ref rateLimitPushVersion);
        bool sameScopeSnapshot = latestRateLimits is not null
            && latestRateLimitsAt.HasValue
            && string.Equals(usageRateLimitsThreadId, threadId, StringComparison.Ordinal)
            && string.Equals(usageRateLimitsProviderId, providerId, StringComparison.Ordinal);
        RateLimitsResult pushedRateLimits = MergeRateLimitsPush(
            sameScopeSnapshot ? latestRateLimits : null,
            value,
            providerId ?? Status.ModelProviderId);
        latestRateLimits = MergeRateLimits(
            sameScopeSnapshot ? latestRateLimits : null,
            pushedRateLimits,
            refreshedAt);
        latestRateLimitsAt = refreshedAt;
        usageRateLimitsThreadId = threadId;
        usageRateLimitsProviderId = providerId;
        // Push notifications do not establish freshness for a full account read.
        usageFetchedGeneration = -1;
        Usage.Update(
            latestRateLimits,
            refreshedAt,
            markdown,
            providerId ?? Status.ModelProviderId,
            string.IsNullOrWhiteSpace(CurrentModelProviderName) ? Status.ModelProviderName : CurrentModelProviderName);
    }

    private static RateLimitsResult MergeRateLimitsPush(
        RateLimitsResult? previous,
        RateLimitsResult push,
        string? activeProviderId)
    {
        var limitsById = new Dictionary<string, RateLimitInfo>(StringComparer.OrdinalIgnoreCase);
        if (previous is not null)
        {
            foreach ((string key, RateLimitInfo limit) in previous.RateLimitsByLimitId)
            {
                string? id = string.IsNullOrWhiteSpace(limit.LimitId) ? key : limit.LimitId;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    limitsById.TryAdd(id, limit);
                }
            }

            if (previous.RateLimits is { LimitId: { Length: > 0 } previousId } previousLimit)
            {
                limitsById.TryAdd(previousId, previousLimit);
            }
        }

        foreach ((string key, RateLimitInfo limit) in push.RateLimitsByLimitId)
        {
            string? id = string.IsNullOrWhiteSpace(limit.LimitId) ? key : limit.LimitId;
            if (!string.IsNullOrWhiteSpace(id))
            {
                limitsById[id] = limit;
            }
        }

        RateLimitInfo? singular = previous?.RateLimits;
        if (push.RateLimits is { } pushedLimit)
        {
            if (!string.IsNullOrWhiteSpace(pushedLimit.LimitId))
            {
                limitsById[pushedLimit.LimitId] = pushedLimit;
                if (singular is null
                    || string.Equals(singular.LimitId, pushedLimit.LimitId, StringComparison.OrdinalIgnoreCase))
                {
                    singular = pushedLimit;
                }
            }
            else if (UsagePresentation.IsCodexProvider(activeProviderId)
                && (singular?.LimitId is null || UsagePresentation.IsCodexProvider(singular.LimitId)))
            {
                singular = pushedLimit;
                if (!string.IsNullOrWhiteSpace(activeProviderId))
                {
                    // A providerless push is still authoritative for the active Codex scope.
                    // Replace its cached keyed entry too, or SelectRateLimit will keep showing
                    // the older dictionary value ahead of this fresh singular snapshot.
                    limitsById[activeProviderId] = pushedLimit;
                }
            }
        }

        return new RateLimitsResult
        {
            IsSupported = push.IsSupported || previous?.IsSupported == true,
            RateLimits = singular,
            RateLimitsByLimitId = limitsById,
        };
    }

    private Task OnConversationEventAsync(WorkerNotification<ConversationEvent> notification)
        => ApplyConversationEventAsync(bridge, notification);

    private async Task ApplyConversationEventAsync(IWorkerBridge eventBridge, WorkerNotification<ConversationEvent> notification)
    {
        ConversationEvent value = notification.Value;
        bool isTurnCompleted = value.Kind == ConversationEventKind.TurnCompleted;
        await OnUiAsync(() =>
        {
            if (!ReferenceEquals(eventBridge, bridge) || !IsNotificationCurrent(notification))
            {
                return;
            }

            OwnerSnapshot eventOwner = NotificationOwner(notification);
            CaptureMessageFileEnvironment(value, notification);
            if (value.Kind == ConversationEventKind.TurnStarted)
            {
                ClearPartialChoicePromptTurnScopesForStartedTurn(eventOwner, value.ThreadId, value.TurnId);
                TrackChoicePromptTurn(eventOwner, value.ThreadId, value.TurnId, isActive: true);
            }
            else if (value.Kind is ConversationEventKind.AgentMessageDelta or ConversationEventKind.ItemCompleted)
            {
                TrackChoicePromptTurn(eventOwner, value.ThreadId, value.TurnId, isActive: true);
            }
            ObservePlanQuestionState(value);
            if (value.Kind is ConversationEventKind.AgentMessageDelta or ConversationEventKind.ItemCompleted
                && IsAgentRawTurnConsumed(value))
            {
                DiscardChoicePromptAgentMessage(eventOwner, value.ThreadId, value.TurnId, value.ItemId);
            }
            else if (value.Kind == ConversationEventKind.AgentMessageDelta && !string.IsNullOrEmpty(value.Text))
            {
                CaptureChoicePromptAgentDelta(eventOwner, value);
            }
            else if (value.Kind == ConversationEventKind.ItemCompleted && value.IsAgentMessage)
            {
                AgentMessageDisplayDecision? decision = ResolveAgentMessageDisplayDecision(
                    value.AgentMessageDisplayDecision,
                    GetRestrictedAgentDisplayDecision(eventOwner, value.ThreadId, value.TurnId, value.ItemId));
                if (IsFallbackOnly(value.Parts, value.Text)
                    || decision is { Mode: not AgentMessageDisplayMode.Show })
                {
                    DiscardChoicePromptAgentMessage(
                        eventOwner,
                        value.ThreadId,
                        value.TurnId,
                        value.ItemId,
                        hasDisplayText: !string.IsNullOrWhiteSpace(value.Text)
                            || (!string.IsNullOrWhiteSpace(decision?.DisplayText)
                                && !string.Equals(
                                    decision.DisplayText,
                                    DefaultHiddenAgentMessageDisplayText,
                                    StringComparison.Ordinal)));
                }
                else
                {
                    CompleteChoicePromptAgentMessage(eventOwner, value);
                }
            }

            if (isTurnCompleted)
            {
                RetireCompletedLocalTurn(eventOwner, value);
                MarkAgentRawTurnConsumed(value);
                if (TryResolveChoicePromptTurn(eventOwner, value, out ChoicePromptTurnKey completedChoicePromptTurn))
                {
                    TrackChoicePromptTurn(eventOwner, completedChoicePromptTurn.ThreadId, completedChoicePromptTurn.TurnId, isActive: false);
                    activeChoicePromptTurns.Remove(completedChoicePromptTurn);
                    partiallyCompletedTurns.Remove(completedChoicePromptTurn);
                    RetireChoicePromptTurnScope(
                        eventOwner,
                        completedChoicePromptTurn.ThreadId,
                        completedChoicePromptTurn.TurnId);
                    TryDetectChoicePrompt(completedChoicePromptTurn);
                }
                TryOfferPlanImplementation(value, eventOwner);
            }
            else if (value.Kind == ConversationEventKind.TurnStarted)
            {
                ObserveStartedTurn(eventOwner, value);
                string? startedThreadId = !string.IsNullOrWhiteSpace(value.ThreadId)
                    ? value.ThreadId
                    : !string.IsNullOrWhiteSpace(value.TurnId)
                        && string.Equals(Status.TurnId, value.TurnId, StringComparison.Ordinal)
                        ? Status.ThreadId
                        : null;
                if (!string.IsNullOrWhiteSpace(startedThreadId))
                {
                    RemoveSyntheticQuestionOffers(eventOwner, startedThreadId);
                }
            }

            ObserveCompactionOutcome(value);

            if (string.IsNullOrWhiteSpace(value.ThreadId))
            {
                if (value.Kind != ConversationEventKind.Error)
                {
                    return;
                }

                string errorText = markdown.ToSafeText(string.IsNullOrWhiteSpace(value.Text)
                    ? "The app-server reported an error without a conversation context."
                    : value.Text);
                Items.Add(new ChatItemViewModel("Error", errorText, ConversationEventKind.Error));
                return;
            }
            else if (SelectedThread is null || !string.Equals(SelectedThread.Id, value.ThreadId, StringComparison.Ordinal))
            {
                return;
            }

            if (value.Kind == ConversationEventKind.ThreadClosed)
            {
                ClearMcpToolCallProgress(notification, value.ThreadId, turnId: null);
                IsThreadJoined = false;
                providerRejectedThreadId = null;
                HistoryStatusText = "The conversation was closed by the app-server and is available to join again.";
                NotifyInterruptibilityChanged();
                RaiseCommandStates();
                return;
            }

            if (isTurnCompleted)
            {
                OnGoalConversationCompleted(value);
            }

            ApplyItemTiming(value);

            if (value.Kind == ConversationEventKind.AgentMessageDelta
                && value.IsAgentMessage
                && IsAgentMessageCompleted(value))
            {
                return;
            }

            if (isHistoryLoading && !string.IsNullOrWhiteSpace(value.ThreadId))
            {
                long eventBytes = GetConversationEventBytes(value);
                if (bufferedEventCount + 1 > MaximumBufferedHistoryEvents
                    || bufferedEventBytes + eventBytes > MaximumBufferedHistoryBytes)
                {
                    pendingHistoryEvents.Clear();
                    bufferedEventCount = 0;
                    bufferedEventBytes = 0;
                    MarkHistoryStale("Live updates exceeded the synchronization buffer. Refresh history before continuing.");
                    return;
                }

                pendingHistoryEvents.Enqueue(notification);
                bufferedEventCount++;
                bufferedEventBytes += eventBytes;
                return;
            }

            // The error notification and turn/completed can report the same failure; one row shows it.
            if (value.Kind is ConversationEventKind.Error or ConversationEventKind.TurnCompleted
                && (value.ErrorReason is not null || value.WillRetry == true)
                && !string.IsNullOrWhiteSpace(value.Text))
            {
                ShowTurnError(value, notification);
            }
            else if (isTurnCompleted)
            {
                ResolveRetriedTurnError(value, notification);
            }

            if (RequiresBufferedAgentMessageDisplay()
                && value.Kind == ConversationEventKind.ItemCompleted
                && value.IsAgentMessage)
            {
                RenderCompletedAgentMessage(value, notification);
                return;
            }

            if (ApplyDailyUseEvent(value, notification))
            {
                return;
            }

            if (RequiresBufferedAgentMessageDisplay())
            {
                if (value.Kind == ConversationEventKind.AgentMessageDelta)
                {
                    if (!string.IsNullOrEmpty(value.Text)
                        && FindCurrentTranscriptItem(value, notification)?.IsHistoryCompleted != true)
                    {
                        string key = GetAgentRawKey(value);
                        AppendAgentRaw(key, value.Text);
                        pendingAgentRawKeys.Add(key);
                    }

                    return;
                }
            }

            // Plan events carry a full replacement payload — handle separately to avoid text append.
            if (value.Kind == ConversationEventKind.PlanUpdated)
            {
                ChatItemViewModel? planItem = FindCurrentTranscriptItem(value, notification);
                IReadOnlyList<string> steps = ChatItemViewModel.ParsePlanSteps(value.PayloadJson);
                if (planItem is null)
                {
                    planItem = new ChatItemViewModel("Plan", string.Empty, ConversationEventKind.PlanUpdated)
                    {
                        ItemId = value.ItemId,
                        ThreadId = value.ThreadId,
                        TurnId = value.TurnId,
                        StatePartitionFingerprint = notification.StatePartitionFingerprint,
                        OwnerGeneration = notification.OwnerGeneration,
                        ConnectionGeneration = notification.ConnectionGeneration,
                    };
                    Items.Add(planItem);
                }

                planItem.UpdatePlanSteps(steps);
                ApplyDailyUsePlanSnapshot(planItem, value.Plan, notification);
                return;
            }

            // Track the agent message text across a turn so a completed message can be scanned for a
            // prose choice prompt (codex doesn't emit the structured tool in Agent mode).
            switch (value.Kind)
            {
                case ConversationEventKind.TurnStarted:
                    agentRawText.Clear();
                    pendingAgentRawKeys.Clear();
                    itemRawText.Clear();
                    lastAgentRawKey = null;
                    break;
                case ConversationEventKind.AgentMessageDelta when !string.IsNullOrEmpty(value.Text):
                    AppendAgentRaw(GetAgentRawKey(value), value.Text);
                    break;
                case ConversationEventKind.TurnCompleted:
                    DiscardPendingAgentRawText();
                    itemRawText.Clear();
                    break;
            }

            // A command-output overflow notification can carry only truncation metadata after the
            // visible 2 MiB buffer is full. Apply that metadata to the existing item even though
            // there is no text delta to render.
            if (value.Kind == ConversationEventKind.CommandOutputDelta && string.IsNullOrEmpty(value.Text))
            {
                ChatItemViewModel? commandItem = FindCurrentTranscriptItem(value, notification);
                if (commandItem is not null)
                {
                    commandItem.IsTruncated |= value.Truncated;
                    commandItem.OverflowFile = value.OverflowFile ?? commandItem.OverflowFile;
                    return;
                }
            }

            // Only user-facing Codex content reaches the panel. Lifecycle, protocol, error, and
            // unknown events — and any user-facing kind that arrived without rendered Text (carrying
            // only raw/structured PayloadJson) — are routed to the Output channel so the transcript
            // never shows raw JSON or internal event names. See issue #17.
            bool isDeliveredPrompt = value.PromptKind != ThreadHistoryPromptKind.None;
            if ((!ConversationEventPresentation.IsPanelContent(value.Kind) || string.IsNullOrEmpty(value.Text))
                && !isDeliveredPrompt)
            {
                _ = ExtensionDiagnostics.WriteOutputAsync(outputChannel, ConversationEventPresentation.FormatDiagnostic(value));
                return;
            }

            string text = value.Text ?? string.Empty;
            string role = isDeliveredPrompt
                ? GetHistoryRole(
                    new ThreadHistoryItem
                    {
                        PromptKind = value.PromptKind,
                        PromptSourceThreadId = value.PromptSourceThreadId,
                    },
                    IsJapaneseUi)
                : value.Kind switch
            {
                ConversationEventKind.AgentMessageDelta => "Codex",
                ConversationEventKind.ReasoningSummaryDelta => "Reasoning",
                ConversationEventKind.CommandOutputDelta => "Command",
                ConversationEventKind.DiffUpdated => "Diff",
                _ => "Codex",
            };
            string? deliveredPromptHistoryKey = null;
            if (isDeliveredPrompt
                && value.ThreadId is { Length: > 0 } deliveredPromptThreadId
                && value.TurnId is { Length: > 0 } deliveredPromptTurnId
                && value.ItemId is { Length: > 0 } deliveredPromptItemId)
            {
                deliveredPromptHistoryKey = string.Concat(
                    notification.StatePartitionFingerprint,
                    ":",
                    notification.OwnerGeneration,
                    ":",
                    notification.ConnectionGeneration,
                    ":",
                    deliveredPromptThreadId,
                    ":",
                    deliveredPromptTurnId,
                    ":",
                    deliveredPromptItemId);
                if (!historyItemKeys.Add(deliveredPromptHistoryKey))
                {
                    return;
                }
            }

            bool renderFromAccumulatedText = ShouldRenderFromAccumulatedText(value.Kind);
            string renderedText;
            IReadOnlyList<ChatBlockViewModel> renderedBlocks = [];
            if (renderFromAccumulatedText)
            {
                string rawText = AppendAccumulatedText(value, text);
                SafeMarkdownService renderer = value.Kind == ConversationEventKind.AgentMessageDelta
                    ? inertAgentMarkdown
                    : markdown;
                SafeMarkdownRenderResult rendered = renderer.ToSafeTextAndBlocks(rawText);
                renderedText = rendered.Text;
                renderedBlocks = rendered.Blocks;
            }
            else
            {
                renderedText = markdown.ToSafeText(text);
            }

            ChatItemViewModel? existing = FindCurrentTranscriptItem(value, notification);
            if (existing?.IsHistoryCompleted == true)
            {
                return;
            }
            if (existing is null)
            {
                var item = new ChatItemViewModel(role, renderedText, value.Kind)
                {
                    ItemId = value.ItemId,
                    ThreadId = value.ThreadId,
                    TurnId = value.TurnId,
                    StatePartitionFingerprint = notification.StatePartitionFingerprint,
                    OwnerGeneration = notification.OwnerGeneration,
                    ConnectionGeneration = notification.ConnectionGeneration,
                    HistoryKey = deliveredPromptHistoryKey,
                    IsHistoryCompleted = isDeliveredPrompt,
                    IsTruncated = value.Truncated,
                    OverflowFile = value.OverflowFile,
                };
                item.ApplyTiming(value.StartedAtMs, value.CompletedAtMs);
                if (value.IsAgentMessage && value.Kind == ConversationEventKind.ItemCompleted)
                {
                    item.ApplyContentTokenCount(value.ContentTokenCount);
                }
                if (renderFromAccumulatedText)
                {
                    item.UpdateBlocks(renderedBlocks);
                }

                Items.Add(item);
                TrimHistoryWindow();
            }
            else
            {
                if (value.Kind == ConversationEventKind.CommandOutputDelta)
                {
                    historyBytes += existing.AppendCommandOutput(renderedText);
                }
                else
                {
                    SetTranscriptText(existing, renderFromAccumulatedText ? renderedText : existing.Text + renderedText);
                }
                if (renderFromAccumulatedText)
                {
                    existing.UpdateBlocks(renderedBlocks);
                }

                existing.IsTruncated |= value.Truncated;
                existing.OverflowFile = value.OverflowFile ?? existing.OverflowFile;
                if (value.IsAgentMessage && value.Kind == ConversationEventKind.ItemCompleted)
                {
                    existing.ApplyContentTokenCount(value.ContentTokenCount);
                }
                TrimHistoryWindow();
            }
        }).ConfigureAwait(false);

        // A completed turn is an explicit usage-consumption boundary. Refresh after the
        // transcript projection so the header and flyout show the post-turn snapshot without
        // blocking UI-bound collection updates on the rate-limit RPC.
        if (isTurnCompleted && ReferenceEquals(eventBridge, bridge) && IsNotificationCurrent(notification))
        {
            await RefreshUsageAsync(force: true).ConfigureAwait(false);
        }
    }

    private string AppendAccumulatedText(ConversationEvent value, string text)
    {
        string key = string.Concat(value.Kind.ToString(), ":", value.ItemId ?? string.Empty);
        if (!itemRawText.TryGetValue(key, out StringBuilder? rawText))
        {
            rawText = new StringBuilder();
            itemRawText[key] = rawText;
        }

        rawText.Append(text);
        return rawText.ToString();
    }

    private static bool ShouldRenderFromAccumulatedText(ConversationEventKind kind)
        => kind is ConversationEventKind.AgentMessageDelta or ConversationEventKind.ReasoningSummaryDelta;

    private void ApplyItemTiming(ConversationEvent value)
    {
        if (string.IsNullOrWhiteSpace(value.ItemId) || (value.StartedAtMs is null && value.CompletedAtMs is null))
        {
            return;
        }

        // The lifecycle events and the delta rows have different kinds, so only the item identity matches.
        Items.LastOrDefault(item =>
            string.Equals(item.ItemId, value.ItemId, StringComparison.Ordinal)
            && string.Equals(item.ThreadId, value.ThreadId, StringComparison.Ordinal))?.ApplyTiming(value.StartedAtMs, value.CompletedAtMs);
    }

    private ChatItemViewModel? FindCurrentTranscriptItem(ConversationEvent value, WorkerNotification<ConversationEvent> notification)
    {
        if (string.IsNullOrWhiteSpace(value.ThreadId) || string.IsNullOrWhiteSpace(value.TurnId) || string.IsNullOrWhiteSpace(value.ItemId))
        {
            return null;
        }

        return Items.LastOrDefault(item =>
            string.Equals(item.ThreadId, value.ThreadId, StringComparison.Ordinal)
            && string.Equals(item.TurnId, value.TurnId, StringComparison.Ordinal)
            && string.Equals(item.ItemId, value.ItemId, StringComparison.Ordinal)
            && (item.Kind == value.Kind
                || (value.Kind == ConversationEventKind.ItemCompleted
                    && value.IsAgentMessage
                    && item.Kind == ConversationEventKind.AgentMessageDelta))
            && string.Equals(item.StatePartitionFingerprint, notification.StatePartitionFingerprint, StringComparison.Ordinal)
            && item.OwnerGeneration == notification.OwnerGeneration
            && item.ConnectionGeneration == notification.ConnectionGeneration);
    }

    private static long GetConversationEventBytes(ConversationEvent value)
        => Encoding.UTF8.GetByteCount(value.Text ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.PayloadJson ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.ThreadId ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.TurnId ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.ItemId ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.McpToolCallProgressText ?? string.Empty)
            + Encoding.UTF8.GetByteCount(value.OverflowFile ?? string.Empty)
            + 64;

    private Task OnApprovalRequestedAsync(WorkerNotification<ApprovalRequest> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            OwnerSnapshot owner = NotificationOwner(notification);
            ApprovalRequest approval = notification.Value;
            string? threadId = ResolveQuestionThreadId(approval.ThreadId, owner, approval.RequestId, "Approval");
            if (threadId is null)
            {
                return;
            }

            var key = new InteractionCardKey(
                QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, "Approval", approval.RequestId);
            _ = ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[AUDIT] Approval requested: {approval.Risk} — {approval.DisplayText}");
            InteractionCardViewModel? card = null;
            var approvalViewModel = new ApprovalViewModel(
                approval,
                (requestId, decision, choiceId) => ResolveApprovalCardAsync(
                    requestId, decision, choiceId, owner, key, card!),
                markdown,
                timeProvider);
            card = new InteractionCardViewModel("Approval", approval.RequestId, approval: approvalViewModel,
                selectGroup: selected => OnUiAsync(() => SelectApprovalGroupCard(selected)));
            AddPendingInteraction(owner, threadId, card);
        });

    private Task OnApprovalAuditReceivedAsync(WorkerNotification<ApprovalAuditRecord> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            ApprovalAuditRecord record = notification.Value;
            _ = ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[AUDIT] Approval {record.Action}: request={record.RequestId}, scope={record.Scope}, risk={record.Risk}, target={record.DisplayText}");
        });

    private Task OnApprovalResolvedAsync(WorkerNotification<string> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                RemoveApproval(notification.Value, NotificationOwner(notification), notification.ThreadId);
            }
        });

    private void RemoveApproval(string requestId, OwnerSnapshot owner, string? threadId = null)
    {
        RemovePendingInteraction(owner, requestId, "Approval", threadId);
    }

    private void AddPendingInteraction(OwnerSnapshot owner, string threadId, InteractionCardViewModel card)
    {
        var key = new InteractionCardKey(
            QuestionOwnerKey.From(owner),
            owner.ConnectionGeneration,
            threadId,
            card.Kind,
            card.RequestId);
        lock (interactionPresentationGate)
        {
            card.ThreadId = threadId;
            if (Volatile.Read(ref disposed) != 0 || !IsCurrentOwner(owner))
            {
                card.MarkResolved();
                return;
            }

            if (interactionCards.TryGetValue(key, out InteractionCardViewModel? previous))
            {
                if (previous.Approval?.IsResolved == true
                    || previous.Permission?.IsResolved == true
                    || previous.Elicitation?.IsResolved == true)
                {
                    // A local resolve is already in flight (or its delivery is uncertain).
                    // Replayed request notifications must not install a second answerable card.
                    card.MarkResolved();
                    return;
                }

                card.QuestionOrder = previous.QuestionOrder;
                previous.MarkResolved();
            }
            else
            {
                card.QuestionOrder = ++questionInteractionSequence;
            }

            interactionCards[key] = card;
            RefreshInteractionProjection();
        }
    }

    private void AddPendingQuestionInteraction(OwnerSnapshot owner, UserInputViewModel userInput)
    {
        var key = new QuestionInteractionKey(
            QuestionOwnerKey.From(owner), owner.ConnectionGeneration, userInput.ThreadId, userInput.RequestId);
        var card = new InteractionCardViewModel("Question", userInput.RequestId, userInput: userInput);
        lock (interactionPresentationGate)
        {
            if (Volatile.Read(ref disposed) != 0 || !IsCurrentOwner(owner))
            {
                card.MarkResolved();
                return;
            }

            int previousIndex = -1;
            if (questionInteractions.TryGetValue(key, out InteractionCardViewModel? previous))
            {
                if (previous.UserInput?.IsResolved == true)
                {
                    // A Submit/Cancel already owns this request's in-flight response. A duplicate
                    // notification must not install a second answerable card under the same key.
                    card.MarkResolved();
                    return;
                }

                previousIndex = PendingInteractions.IndexOf(previous);
                if (previousIndex >= 0)
                {
                    PendingInteractions.RemoveAt(previousIndex);
                }
                card.QuestionOrder = previous.QuestionOrder;
                previous.MarkResolved();
            }
            else
            {
                card.QuestionOrder = ++questionInteractionSequence;
            }

            questionInteractions[key] = card;
            if (IsQuestionConversationSelected(
                QuestionOwnerKey.From(owner), userInput.ThreadId, allowUnassignedServerRequest: !userInput.IsSynthetic))
            {
                if (previousIndex >= 0)
                {
                    PendingInteractions.Insert(Math.Min(previousIndex, PendingInteractions.Count), card);
                }
                else
                {
                    PendingInteractions.Add(card);
                }
            }

            RefreshInteractionProjection();
        }
    }

    private void AssignUnownedServerInteractionsToThread(string threadId)
    {
        lock (interactionPresentationGate)
        {
            OwnerSnapshot currentOwner = CaptureOwnerSnapshot();
            QuestionOwnerKey owner = QuestionOwnerKey.From(currentOwner);
            long generation = currentOwner.ConnectionGeneration;
            foreach (KeyValuePair<InteractionCardKey, InteractionCardViewModel> pair in interactionCards
                .Where(pair => pair.Key.Owner == owner
                    && pair.Key.ConnectionGeneration == generation
                    && string.IsNullOrWhiteSpace(pair.Key.ThreadId))
                .ToArray())
            {
                var destination = pair.Key with { ThreadId = threadId };
                if (interactionCards.ContainsKey(destination))
                {
                    interactionCards.Remove(pair.Key);
                    pair.Value.MarkResolved();
                    continue;
                }

                interactionCards.Remove(pair.Key);
                pair.Value.ThreadId = threadId;
                interactionCards[destination] = pair.Value;
                adoptedInteractionCards.Add(destination);
            }

            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => pair.Key.Owner == owner
                    && pair.Key.ConnectionGeneration == generation
                    && string.IsNullOrWhiteSpace(pair.Key.ThreadId)
                    && pair.Value.UserInput?.IsSynthetic != true)
                .ToArray())
            {
                var destination = pair.Key with { ThreadId = threadId };
                if (questionInteractions.ContainsKey(destination))
                {
                    questionInteractions.Remove(pair.Key);
                    pair.Value.MarkResolved();
                    continue;
                }

                questionInteractions.Remove(pair.Key);
                pair.Value.UserInput!.ThreadId = threadId;
                questionInteractions[destination] = pair.Value;
                adoptedQuestionInteractions.Add(destination);
            }
        }
    }

    private void RefreshInteractionProjection()
    {
        lock (interactionPresentationGate)
        {
            PruneResolvedInteractionTombstones(key => !IsCurrentQuestionOwner(key.Owner)
                || key.ConnectionGeneration != (Status.Target?.Generation ?? 0));

            foreach (KeyValuePair<InteractionCardKey, InteractionCardViewModel> pair in interactionCards
                .Where(pair => !IsCurrentQuestionOwner(pair.Key.Owner)
                    || pair.Key.ConnectionGeneration != (Status.Target?.Generation ?? 0))
                .ToArray())
            {
                interactionCards.Remove(pair.Key);
                pair.Value.MarkResolved();
            }

            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => !IsCurrentQuestionOwner(pair.Key.Owner)
                    || (pair.Value.UserInput?.IsSynthetic != true
                        && pair.Key.ConnectionGeneration != (Status.Target?.Generation ?? 0)))
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
            }

            adoptedInteractionCards.RemoveWhere(key => !interactionCards.ContainsKey(key));
            adoptedQuestionInteractions.RemoveWhere(key => !questionInteractions.ContainsKey(key));

            InteractionCardViewModel[] visibleInteractions = interactionCards
                .Where(pair => IsQuestionConversationSelected(
                    pair.Key.Owner, pair.Key.ThreadId, allowUnassignedServerRequest: true))
                .Select(pair => pair.Value)
                .Concat(questionInteractions
                    .Where(pair => IsQuestionConversationSelected(
                        pair.Key.Owner,
                        pair.Key.ThreadId,
                        allowUnassignedServerRequest: pair.Value.UserInput?.IsSynthetic != true))
                    .Select(pair => pair.Value))
                .OrderBy(card => card.QuestionOrder)
                .ToArray();
            var orderedInteractions = new List<InteractionCardViewModel>(visibleInteractions.Length);
            var projectedApprovalGroups = new HashSet<(string Thread, string Turn, string Item)>();
            foreach (InteractionCardViewModel card in visibleInteractions)
            {
                (string Thread, string Turn, string Item)? groupKey = card.Approval?.GroupKey;
                if (groupKey is null)
                {
                    orderedInteractions.Add(card);
                }
                else if (projectedApprovalGroups.Add(groupKey.Value))
                {
                    orderedInteractions.AddRange(visibleInteractions
                        .Where(candidate => candidate.Approval?.GroupKey == groupKey)
                        .OrderBy(candidate => candidate.QuestionOrder));
                }
            }

            if (!PendingInteractions.SequenceEqual(orderedInteractions))
            {
                for (int index = 0; index < orderedInteractions.Count; index++)
                {
                    InteractionCardViewModel desired = orderedInteractions[index];
                    if (index < PendingInteractions.Count && ReferenceEquals(PendingInteractions[index], desired))
                    {
                        continue;
                    }

                    int existingIndex = PendingInteractions.IndexOf(desired);
                    if (existingIndex >= 0)
                    {
                        PendingInteractions.Move(existingIndex, index);
                    }
                    else
                    {
                        PendingInteractions.Insert(index, desired);
                    }
                }

                while (PendingInteractions.Count > orderedInteractions.Count)
                {
                    PendingInteractions.RemoveAt(PendingInteractions.Count - 1);
                }
            }

            RefreshApprovalGroups();
        }
    }

    private bool IsCurrentQuestionOwner(QuestionOwnerKey owner)
    {
        ConnectionTargetSnapshot? target = Status.Target;
        return owner.OwnerGeneration == (target?.OwnerGeneration ?? 0)
            && string.Equals(owner.StatePartitionFingerprint, target?.StatePartitionFingerprint, StringComparison.Ordinal);
    }

    // Requests without a source conversation stay in the unassigned view only while no thread is
    // selected. Local synthetic questions remain attached to the conversation that produced them.
    private bool IsQuestionConversationSelected(
        QuestionOwnerKey owner,
        string threadId,
        bool allowUnassignedServerRequest = false)
        => IsCurrentQuestionOwner(owner)
            && !IsHistoryOnly
            && ((allowUnassignedServerRequest && selectedThread is null && string.IsNullOrWhiteSpace(threadId))
                || string.Equals(CurrentInteractionThreadId, threadId, StringComparison.Ordinal));

    private string CurrentInteractionThreadId
        => selectedThread?.Id
            ?? Status.ThreadId
            ?? string.Empty;

    private QuestionInteractionKey MoveQuestionInteractionToThread(
        QuestionInteractionKey currentKey,
        UserInputViewModel? expectedUserInput,
        string threadId)
    {
        lock (interactionPresentationGate)
        {
            if (!questionInteractions.TryGetValue(currentKey, out InteractionCardViewModel? card)
                || (expectedUserInput is not null && !ReferenceEquals(card.UserInput, expectedUserInput)))
            {
                return currentKey;
            }

            var newKey = new QuestionInteractionKey(
                currentKey.Owner, currentKey.ConnectionGeneration, threadId, currentKey.RequestId);
            if (questionInteractions.TryGetValue(newKey, out InteractionCardViewModel? existing)
                && !ReferenceEquals(existing, card))
            {
                questionInteractions.Remove(newKey);
                existing.MarkResolved();
                PendingInteractions.Remove(existing);
            }

            questionInteractions.Remove(currentKey);
            questionInteractions[newKey] = card;
            if (card.UserInput is not null)
            {
                card.UserInput.ThreadId = threadId;
            }

            RefreshInteractionProjection();
            return newKey;
        }
    }

    private bool IsQuestionInteractionCurrent(QuestionInteractionKey key, UserInputViewModel? expectedUserInput)
    {
        if (!IsQuestionConversationSelected(
            key.Owner, key.ThreadId, allowUnassignedServerRequest: expectedUserInput?.IsSynthetic != true))
        {
            return false;
        }

        lock (interactionPresentationGate)
        {
            return questionInteractions.TryGetValue(key, out InteractionCardViewModel? card)
                && (expectedUserInput is null || ReferenceEquals(card.UserInput, expectedUserInput));
        }
    }

    private void RestoreQuestionInteraction(QuestionInteractionKey key, UserInputViewModel? expectedUserInput)
    {
        lock (interactionPresentationGate)
        {
            if (!TryFindQuestionInteraction(expectedUserInput, key, out QuestionInteractionKey currentKey, out InteractionCardViewModel card))
            {
                return;
            }

            card.UserInput?.RestorePendingAfterRejectedResolve();
            if (IsQuestionConversationSelected(
                currentKey.Owner,
                currentKey.ThreadId,
                allowUnassignedServerRequest: card.UserInput?.IsSynthetic != true)
                && !PendingInteractions.Contains(card))
            {
                PendingInteractions.Add(card);
            }

            RefreshApprovalGroups();
        }
    }

    private void RemoveQuestionInteraction(QuestionInteractionKey key, UserInputViewModel? expectedUserInput)
    {
        lock (interactionPresentationGate)
        {
            if (!TryFindQuestionInteraction(expectedUserInput, key, out QuestionInteractionKey currentKey, out InteractionCardViewModel card))
            {
                return;
            }

            if (card.UserInput?.IsSynthetic != true)
            {
                RecordResolvedInteractionTombstone(
                    new InteractionCardKey(
                        currentKey.Owner,
                        currentKey.ConnectionGeneration,
                        currentKey.ThreadId,
                        "Question",
                        currentKey.RequestId));
            }

            questionInteractions.Remove(currentKey);
            adoptedQuestionInteractions.Remove(currentKey);
            card.MarkResolved();
            PendingInteractions.Remove(card);
            RefreshApprovalGroups();
        }
    }

    private bool TryFindQuestionInteraction(
        UserInputViewModel? expectedUserInput,
        QuestionInteractionKey fallbackKey,
        out QuestionInteractionKey currentKey,
        out InteractionCardViewModel card)
    {
        lock (interactionPresentationGate)
        {
            if (expectedUserInput is null)
            {
                currentKey = fallbackKey;
                if (questionInteractions.TryGetValue(currentKey, out InteractionCardViewModel? current))
                {
                    card = current;
                    return true;
                }

                card = null!;
                return false;
            }

            KeyValuePair<QuestionInteractionKey, InteractionCardViewModel>[] matches = questionInteractions
                .Where(pair => ReferenceEquals(pair.Value.UserInput, expectedUserInput))
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                currentKey = matches[0].Key;
                card = matches[0].Value;
                return true;
            }

            currentKey = fallbackKey;
            card = null!;
            return false;
        }
    }

    private void SelectApprovalGroupCard(InteractionCardViewModel selected)
    {
        lock (interactionPresentationGate)
        {
            var key = selected.Approval?.GroupKey;
            if (key is null || !PendingInteractions.Contains(selected))
            {
                return;
            }

            var group = PendingInteractions.Where(card => card.Approval?.GroupKey == key).ToArray();
            for (int i = 0; i < group.Length; i++)
            {
                group[i].SetGroupPresentation(i + 1, group.Length, ReferenceEquals(group[i], selected));
            }
        }
    }

    private void RefreshApprovalGroups()
    {
        var groups = PendingInteractions.Where(card => card.Approval?.GroupKey is not null)
            .GroupBy(card => card.Approval!.GroupKey);
        foreach (var group in groups)
        {
            var cards = group.ToArray();
            InteractionCardViewModel selected = cards.FirstOrDefault(card => card.IsGroupExpanded) ?? cards[0];
            for (int i = 0; i < cards.Length; i++)
            {
                cards[i].SetGroupPresentation(i + 1, cards.Length, ReferenceEquals(cards[i], selected));
            }
        }
    }

    private bool IsPendingInteractionCurrent(InteractionCardKey key, InteractionCardViewModel expected)
    {
        lock (interactionPresentationGate)
        {
            KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] matches = interactionCards
                .Where(pair => ReferenceEquals(pair.Value, expected))
                .Take(2)
                .ToArray();
            return matches.Length == 1
                && IsCurrentQuestionOwner(matches[0].Key.Owner)
                && matches[0].Key.ConnectionGeneration == (Status.Target?.Generation ?? 0)
                && IsQuestionConversationSelected(
                    matches[0].Key.Owner, matches[0].Key.ThreadId, allowUnassignedServerRequest: true);
        }
    }

    private bool RemovePendingInteraction(InteractionCardKey key, InteractionCardViewModel expected)
    {
        lock (interactionPresentationGate)
        {
            KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] matches = interactionCards
                .Where(pair => ReferenceEquals(pair.Value, expected))
                .Take(2)
                .ToArray();
            if (matches.Length != 1)
            {
                return false;
            }

            InteractionCardKey currentKey = matches[0].Key;
            RecordResolvedInteractionTombstone(currentKey);
            interactionCards.Remove(currentKey);
            adoptedInteractionCards.Remove(currentKey);
            matches[0].Value.MarkResolved();
            RefreshInteractionProjection();
            return true;
        }
    }

    private void RestorePendingInteraction(InteractionCardKey key, InteractionCardViewModel expected)
    {
        lock (interactionPresentationGate)
        {
            KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] matches = interactionCards
                .Where(pair => ReferenceEquals(pair.Value, expected))
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                matches[0].Value.Approval?.RestorePendingAfterRejectedResolve();
                matches[0].Value.Permission?.RestorePendingAfterRejectedResolve();
                matches[0].Value.Elicitation?.RestorePendingAfterRejectedResolve();
            }
        }
    }

    private static bool IsDefinitelyRejectedInteractionResponse(Exception exception)
        => exception is WorkerRpcUnavailableException
            || exception is StreamJsonRpc.RemoteInvocationException
            {
                ErrorCode: WorkerErrorCodes.ConnectionOperationRejected or WorkerErrorCodes.PreDispatchRejected,
            };

    // Resolved notifications include the originating thread when available. Older or threadless
    // notifications are applied only when the id maps to one pending card in this owner/connection.
    private bool RemovePendingInteraction(OwnerSnapshot owner, string requestId, string kind, string? threadId = null)
    {
        lock (interactionPresentationGate)
        {
            bool usedUnassignedFallback = false;
            IEnumerable<KeyValuePair<InteractionCardKey, InteractionCardViewModel>> candidates = interactionCards
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && pair.Key.ConnectionGeneration == owner.ConnectionGeneration
                    && string.Equals(pair.Key.RequestId, requestId, StringComparison.Ordinal)
                    && string.Equals(pair.Key.Kind, kind, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] exactMatches = candidates
                    .Where(pair => string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal))
                    .ToArray();
                candidates = exactMatches.Length > 0
                    ? exactMatches
                    : candidates.Where(pair => string.IsNullOrWhiteSpace(pair.Key.ThreadId)
                        || adoptedInteractionCards.Contains(pair.Key));
                usedUnassignedFallback = exactMatches.Length == 0;
            }

            KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] matches = candidates.ToArray();
            bool hasResolvedMatch = HasResolvedInteractionTombstone(
                QuestionOwnerKey.From(owner), owner.ConnectionGeneration, requestId, kind, threadId, usedUnassignedFallback);
            return matches.Length == 1
                && !hasResolvedMatch
                && RemovePendingInteraction(matches[0].Key, matches[0].Value);
        }
    }

    private bool HasResolvedInteractionTombstone(
        QuestionOwnerKey owner,
        long connectionGeneration,
        string requestId,
        string kind,
        string? threadId,
        bool usedUnassignedFallback)
        => resolvedInteractionTombstones.Any(key =>
            key.Owner == owner
            && key.ConnectionGeneration == connectionGeneration
            && string.Equals(key.RequestId, requestId, StringComparison.Ordinal)
            && string.Equals(key.Kind, kind, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(threadId)
                || string.IsNullOrWhiteSpace(key.ThreadId)
                || usedUnassignedFallback
                || string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)));

    private void RecordResolvedInteractionTombstone(InteractionCardKey key)
    {
        // Worker interaction ids are generated once per pending request. A resolved id stays
        // fenced so delayed notifications cannot act on a later card that reuses the id.
        if (resolvedInteractionTombstones.Add(key))
        {
            resolvedInteractionTombstoneOrder.Enqueue(key);
        }

        while (resolvedInteractionTombstoneOrder.Count > MaxResolvedInteractionTombstones)
        {
            resolvedInteractionTombstones.Remove(resolvedInteractionTombstoneOrder.Dequeue());
        }
    }

    private void PruneResolvedInteractionTombstones(Predicate<InteractionCardKey> shouldRemove)
    {
        if (resolvedInteractionTombstones.RemoveWhere(shouldRemove) > 0)
        {
            InteractionCardKey[] retained = resolvedInteractionTombstoneOrder
                .Where(resolvedInteractionTombstones.Contains)
                .ToArray();
            resolvedInteractionTombstoneOrder.Clear();
            foreach (InteractionCardKey key in retained)
            {
                resolvedInteractionTombstoneOrder.Enqueue(key);
            }
        }
    }

    private void NotifyPendingInteractionProperties()
    {
        OnPropertyChanged(nameof(ActiveApproval));
        OnPropertyChanged(nameof(HasActiveApproval));
        OnPropertyChanged(nameof(ApprovalQueueText));
        OnPropertyChanged(nameof(ActiveUserInput));
        OnPropertyChanged(nameof(HasActiveUserInput));
        OnPropertyChanged(nameof(UserInputQueueText));
    }

    private Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? choiceId, OwnerSnapshot owner)
    {
        KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] matches;
        lock (interactionPresentationGate)
        {
            matches = interactionCards
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && pair.Key.ConnectionGeneration == owner.ConnectionGeneration
                    && string.Equals(pair.Key.RequestId, requestId, StringComparison.Ordinal)
                    && string.Equals(pair.Key.Kind, "Approval", StringComparison.Ordinal)
                    && IsQuestionConversationSelected(
                        pair.Key.Owner, pair.Key.ThreadId, allowUnassignedServerRequest: true))
                .ToArray();
        }

        return matches.Length == 1
            ? ResolveApprovalCardAsync(requestId, decision, choiceId, owner, matches[0].Key, matches[0].Value)
            : Task.CompletedTask;
    }

    private async Task ResolveApprovalCardAsync(
        string requestId,
        ApprovalDecision decision,
        string? choiceId,
        OwnerSnapshot owner,
        InteractionCardKey key,
        InteractionCardViewModel card)
    {
        bool canResolve = false;
        long selectedThreadAtStart = 0;
        string interactionThreadIdAtStart = string.Empty;
        await OnUiAsync(() =>
        {
            KeyValuePair<InteractionCardKey, InteractionCardViewModel>[] currentMatches;
            lock (interactionPresentationGate)
            {
                currentMatches = interactionCards
                    .Where(pair => ReferenceEquals(pair.Value, card))
                    .Take(2)
                    .ToArray();
            }
            if (currentMatches.Length == 1)
            {
                key = currentMatches[0].Key;
            }

            canResolve = IsPendingInteractionCurrent(key, card);
            if (canResolve)
            {
                selectedThreadAtStart = Interlocked.Read(ref selectedThreadGeneration);
                interactionThreadIdAtStart = CurrentInteractionThreadId;
            }
        }).ConfigureAwait(false);
        if (!canResolve || !IsCurrentOwner(owner))
        {
            await OnUiAsync(() => RestorePendingInteraction(key, card)).ConfigureAwait(false);
            return;
        }

        _ = outputChannel?.WriteLineAsync($"[AUDIT] Approval resolved: {requestId} → {decision}");
        string summary = BuildDecisionSummary(card.Approval, decision);
        bool definitelyRejected = false;
        bool delivered = await RunTrackedMutationAsync("Approval response", owner, () => bridge.ResolveApprovalAsync(
            StampOwner(new ResolveApprovalRequest { RequestId = requestId, Decision = decision, ChoiceId = choiceId }, owner),
            lifetime.Token),
            IsDefinitelyRejectedInteractionResponse,
            certainty => definitelyRejected = certainty).ConfigureAwait(false);
        if (!delivered)
        {
            await OnUiAsync(() =>
            {
                if (definitelyRejected)
                {
                    RestorePendingInteraction(key, card);
                }
                else
                {
                    card.Approval?.Dispose();
                }
            }).ConfigureAwait(false);
            return;
        }
        // Copilot Chat parity: the card disappears (via the worker's approvalResolved echo) and the
        // transcript keeps a single, safe result line so the outcome stays visible in context. Only
        // appended once the RPC has actually succeeded, so a failed resolve doesn't leave a
        // misleading "Accepted" line for a decision the worker never received.
        await OnUiAsync(() =>
        {
            string resultThreadId = card.ThreadId;
            RemovePendingInteraction(key, card);
            if (IsCurrentOwner(owner)
                && (string.IsNullOrWhiteSpace(resultThreadId)
                    ? selectedThreadAtStart == Interlocked.Read(ref selectedThreadGeneration)
                        && string.IsNullOrWhiteSpace(interactionThreadIdAtStart)
                        && IsQuestionConversationSelected(key.Owner, resultThreadId, allowUnassignedServerRequest: true)
                    : IsQuestionConversationSelected(key.Owner, resultThreadId)))
            {
                AppendDecisionResultItem(summary);
            }
        }).ConfigureAwait(false);
    }

    // Builds the result-only transcript summary for a user-resolved approval. The DisplayText was
    // already redacted by the worker, but it is still routed through SafeMarkdownService before
    // display because everything shown in the panel must pass the same sanitization path.
    // Internal: exercised directly by the UI test assembly (InternalsVisibleTo).
    internal string BuildDecisionSummary(string requestId, ApprovalDecision decision)
    {
        ApprovalViewModel? approval = PendingInteractions
            .FirstOrDefault(card => string.Equals(card.RequestId, requestId, StringComparison.Ordinal)
                && card.Approval is not null)
            ?.Approval;
        return BuildDecisionSummary(approval, decision);
    }

    private static string BuildDecisionSummary(ApprovalViewModel? approval, ApprovalDecision decision)
    {
        return approval is null
            ? DescribeDecision(decision)
            : string.Concat(DescribeDecision(decision), " — ", approval.DisplayText);
    }

    // Internal: exercised directly by the UI test assembly (InternalsVisibleTo).
    internal void AppendDecisionResultItem(string summary)
        => Items.Add(new ChatItemViewModel("Decision", markdown.ToSafeText(summary), ConversationEventKind.ItemCompleted));

    // Human-readable decision labels for the transcript result line.
    internal static string DescribeDecision(ApprovalDecision decision) => decision switch
    {
        ApprovalDecision.Accept => "Accepted",
        ApprovalDecision.AcceptForTurn => "Accepted for turn",
        ApprovalDecision.AcceptForThread => "Accepted for thread",
        ApprovalDecision.AcceptForSession => "Accepted for session",
        ApprovalDecision.Decline => "Declined",
        ApprovalDecision.Cancel => "Cancelled",
        _ => decision.ToString(),
    };

    private Task OnUserInputRequestedAsync(WorkerNotification<UserInputRequest> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            OwnerSnapshot owner = NotificationOwner(notification);
            string? threadId = ResolveQuestionThreadId(
                notification.Value.ThreadId, owner, notification.Value.RequestId, "Question");
            if (threadId is null)
            {
                return;
            }

            UserInputViewModel? userInput = null;
            userInput = new UserInputViewModel(
                notification.Value,
                (requestId, answers, action) => ResolveUserInputAsync(requestId, answers, action, owner, threadId, userInput),
                markdown,
                threadId,
                owner.ConnectionGeneration);
            AddPendingQuestionInteraction(owner, userInput);
        });

    private Task OnPermissionRequestedAsync(WorkerNotification<PermissionRequest> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            OwnerSnapshot owner = NotificationOwner(notification);
            string? threadId = ResolveQuestionThreadId(
                notification.Value.ThreadId, owner, notification.Value.RequestId, "Permission");
            if (threadId is null)
            {
                return;
            }

            var key = new InteractionCardKey(
                QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, "Permission", notification.Value.RequestId);
            InteractionCardViewModel? card = null;
            var permission = new PermissionSelectionViewModel(
                notification.Value,
                (requestId, selectedPermissionIds, scope) => ResolvePermissionSelectionAsync(
                    requestId, selectedPermissionIds, scope, owner, key, card!),
                markdown);
            card = new InteractionCardViewModel("Permission", notification.Value.RequestId, permission: permission);
            AddPendingInteraction(owner, threadId, card);
        });

    private Task OnPermissionResolvedAsync(WorkerNotification<string> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                RemovePendingInteraction(NotificationOwner(notification), notification.Value, "Permission", notification.ThreadId);
            }
        });

    private Task OnMcpElicitationRequestedAsync(WorkerNotification<McpElicitationRequest> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            OwnerSnapshot owner = NotificationOwner(notification);
            string? threadId = ResolveQuestionThreadId(
                notification.Value.ThreadId, owner, notification.Value.RequestId, "MCP input");
            if (threadId is null)
            {
                return;
            }

            var key = new InteractionCardKey(
                QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, "MCP input", notification.Value.RequestId);
            InteractionCardViewModel? card = null;
            var elicitation = new McpElicitationViewModel(
                notification.Value,
                (requestId, action, values) => ResolveMcpElicitationAsync(
                    requestId, action, values, owner, key, card!),
                markdown);
            elicitation.ConfigureOpenAuthorization(actionId => OpenAuthorizationUrlAsync(actionId, owner));
            card = new InteractionCardViewModel("MCP input", notification.Value.RequestId, elicitation: elicitation);
            AddPendingInteraction(owner, threadId, card);
        });

    private Task OnMcpElicitationResolvedAsync(WorkerNotification<string> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                RemovePendingInteraction(NotificationOwner(notification), notification.Value, "MCP input", notification.ThreadId);
            }
        });

    private Task OnUnsupportedInteractionReceivedAsync(WorkerNotification<UnsupportedInteractionNotice> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            UnsupportedInteractionNotice notice = notification.Value;
            string reason = markdown.ToSafeText(notice.Message).Trim();
            string title = notice.Kind switch
            {
                UnsupportedInteractionKind.SecretInput => "Secret input request declined",
                UnsupportedInteractionKind.UserVerification => "Identity verification unavailable",
                _ => "MCP input unavailable",
            };
            string noticeId = Guid.NewGuid().ToString("N");
            string? threadId = ResolveQuestionThreadId(
                notice.ThreadId, NotificationOwner(notification), noticeId, title);
            if (threadId is null)
            {
                return;
            }

            var key = new InteractionCardKey(
                QuestionOwnerKey.From(NotificationOwner(notification)),
                notification.ConnectionGeneration,
                threadId,
                title,
                noticeId);
            InteractionCardViewModel? card = null;
            card = new InteractionCardViewModel(
                title,
                noticeId,
                message: reason,
                dismiss: () => OnUiAsync(() =>
                {
                    if (IsPendingInteractionCurrent(key, card!))
                    {
                        RemovePendingInteraction(key, card!);
                    }
                }));
            AddPendingInteraction(NotificationOwner(notification), threadId, card);
        });

    private Task OnInteractionAuthStatusChangedAsync(WorkerNotification<InteractionAuthStatus> notification)
        => OnUiAsync(() =>
        {
            if (!IsNotificationCurrent(notification))
            {
                return;
            }

            SetInteractionAuthStatus(notification.Value, NotificationOwner(notification));
        });

    private void SetInteractionAuthStatus(InteractionAuthStatus status, OwnerSnapshot owner)
    {
        lock (interactionAuthSnapshotGate)
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            if (status.SnapshotRevision > 0)
            {
                bool gatewayCurrent = status.SnapshotRevision >= lastGatewayAuthSnapshotRevision;
                bool mcpCurrent = status.SnapshotRevision >= lastMcpAuthSnapshotRevision;
                if (!gatewayCurrent && !mcpCurrent)
                {
                    return;
                }

                if (gatewayCurrent)
                {
                    lastGatewayAuthSnapshotRevision = status.SnapshotRevision;
                }

                if (mcpCurrent)
                {
                    lastMcpAuthSnapshotRevision = status.SnapshotRevision;
                }

                if (interactionAuthStatus is { } current && (!gatewayCurrent || !mcpCurrent))
                {
                    status = CombineInteractionAuthStatus(gatewayCurrent ? status : current, mcpCurrent ? status : current);
                }
            }

            interactionAuthStatus = status;
            if (InteractionAuthStatus is null)
            {
                InteractionAuthStatus = new InteractionAuthStatusPresentationViewModel(
                    status,
                    markdown,
                    server => StartMcpOAuthLoginAsync(server, owner),
                    operationId => DismissMcpOAuthLoginAsync(operationId, owner),
                    actionId => OpenAuthorizationUrlAsync(actionId, owner),
                    threadId => IsCurrentMcpThread(threadId, owner));
            }
            else
            {
                InteractionAuthStatus.Update(status);
            }

            OnPropertyChanged(nameof(InteractionAuthStatus));
            OnPropertyChanged(nameof(HasInteractionAuthStatus));
            ReadGatewayOAuthCommand.RaiseCanExecuteChanged();
            LoginGatewayOAuthCommand.RaiseCanExecuteChanged();
            CancelGatewayOAuthCommand.RaiseCanExecuteChanged();
            OpenGatewayAuthorizationCommand.RaiseCanExecuteChanged();
        }
    }

    private bool CanReadGatewayOAuth()
        => Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;

    private bool CanLoginGatewayOAuth()
        => CanReadGatewayOAuth()
            && !IsRemoteTarget
            && interactionAuthStatus is { IsLocal: true, IsSupported: true }
            && (CurrentModelProviderId is not { } providerId
                || string.Equals(interactionAuthStatus.ModelProviderId, providerId, StringComparison.Ordinal))
            // Ready means the effective provider does not use gateway OAuth; the Worker rejects login.
            && interactionAuthStatus.State is not (InteractionAuthState.Checking or InteractionAuthState.Ready);

    private bool CanCancelGatewayOAuth()
        => CanReadGatewayOAuth()
            && !IsRemoteTarget
            && interactionAuthStatus is { IsLocal: true, IsSupported: true, State: InteractionAuthState.LoginPending };

    private bool CanOpenGatewayAuthorization()
        => CanReadGatewayOAuth()
            && !string.IsNullOrWhiteSpace(interactionAuthStatus?.OpenAuthorizationActionId);

    private async Task ReadGatewayOAuthAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        string? providerId = CurrentModelProviderId;
        long providerSelectionGeneration = Interlocked.Read(ref modelProviderSelectionGeneration);
        string? selectedThreadId = null;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                IsInteractionAuthStatusExpanded = true;
                selectedThreadId = SelectedThread?.Id;
            }
        }).ConfigureAwait(false);

        try
        {
            InteractionAuthStatus result = await bridge.ReadGatewayOAuthAsync(
                StampOwner(new ReadGatewayOAuthRequest { ProviderId = providerId }, owner),
                lifetime.Token).ConfigureAwait(false);
            if (!IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
            {
                return;
            }
            McpServerAuthStatus[] unresolvedServers = result.McpServers
                .Where(server => result.McpEnvironmentIdentityEnabled
                    && !server.HasRegistrationIdentity
                    && !server.IsRegistrationAmbiguous)
                .ToArray();
            foreach (McpServerAuthStatus server in unresolvedServers)
            {
                server.ThreadId ??= selectedThreadId;
                server.IsRegistrationAmbiguous = true;
            }

            if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
            {
                await OnUiAsync(() =>
                {
                    if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                    {
                        SetInteractionAuthStatus(result, owner);
                    }
                }).ConfigureAwait(false);
            }

            foreach (IGrouping<string?, McpServerAuthStatus> threadGroup in unresolvedServers
                    .GroupBy(server => server.ThreadId))
            {
                    McpServerListResult inventory;
                    try
                    {
                        inventory = await ReadMcpInventoryForHydrationAsync(threadGroup.Key, owner).ConfigureAwait(false);
                        if (!IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                        {
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        ExtensionDiagnostics.Write("MCP sign-in disabled because registration identity hydration failed.");
                        foreach (McpServerAuthStatus server in threadGroup)
                        {
                            server.IsRegistrationAmbiguous = true;
                            server.Message = "Registration identity could not be verified. Sign-in is disabled.";
                        }

                        continue;
                    }

                    if (inventory.IsPartial)
                    {
                        foreach (McpServerAuthStatus server in threadGroup)
                        {
                            server.IsRegistrationAmbiguous = true;
                            server.Message = "MCP server list retrieval timed out. Refresh /mcp before signing in.";
                        }

                        continue;
                    }

                    Dictionary<string, int> unresolvedNameCounts = threadGroup
                        .GroupBy(server => server.ServerName, StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                    foreach (McpServerAuthStatus server in threadGroup)
                    {
                        if (unresolvedNameCounts[server.ServerName] > 1)
                        {
                            server.IsRegistrationAmbiguous = true;
                            server.Message = "Multiple sign-in requests for this server are unresolved. Refresh status before signing in.";
                            ExtensionDiagnostics.Write("MCP sign-in disabled because multiple unresolved rows share a server name.");
                            continue;
                        }

                        McpServerStatusInfo[] candidates = inventory.Servers
                            .Where(candidate => string.Equals(candidate.Name, server.ServerName, StringComparison.Ordinal))
                            .ToArray();
                        if (candidates.Length == 1)
                        {
                            server.HasRegistrationIdentity = candidates[0].HasRegistrationIdentity;
                            server.EnvironmentId = candidates[0].EnvironmentId;
                            server.DisplayEnvironmentId = candidates[0].DisplayEnvironmentId;
                            server.IsRegistrationAmbiguous = false;
                        }
                        else
                        {
                            server.IsRegistrationAmbiguous = true;
                            ExtensionDiagnostics.Write(candidates.Length == 0
                                ? "MCP sign-in disabled because identity hydration found no matching registration."
                                : "MCP sign-in disabled because identity hydration found multiple matching registrations.");
                            server.Message = candidates.Length == 0
                                ? "No matching registration was found. Refresh status before signing in."
                                : "Multiple matching registrations were found. Choose a specific registration before signing in.";
                        }
                    }
            }
            if (unresolvedServers.Length > 0 && IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
            {
                await OnUiAsync(() =>
                {
                    if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                    {
                        ApplyMcpIdentityHydrationToCurrentPresentation(unresolvedServers);
                    }
                }).ConfigureAwait(false);
            }

        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                {
                    SetInteractionAuthStatus(new InteractionAuthStatus
                    {
                        IsLocal = !IsRemoteTarget,
                        IsSupported = false,
                        ModelProviderId = providerId,
                        State = InteractionAuthState.Failed,
                        Message = LocalizedStrings.Get("Provider.GatewayOAuthReadFailed"),
                    }, owner);
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyMcpIdentityHydrationToCurrentPresentation(IReadOnlyList<McpServerAuthStatus> hydratedServers)
    {
        if (InteractionAuthStatus is null)
        {
            return;
        }

        foreach (McpServerAuthStatus hydratedServer in hydratedServers)
        {
            McpServerAuthPresentationViewModel[] matchingRows = InteractionAuthStatus.McpServers
                .Where(row => row.MatchesServerForHydration(hydratedServer))
                .ToArray();
            if (matchingRows.Length == 1)
            {
                McpServerAuthPresentationViewModel unresolvedRow = matchingRows[0];
                McpServerAuthPresentationViewModel[] resolvedRows = InteractionAuthStatus.McpServers
                    .Where(row => row.HasRegistrationIdentity && row.MatchesServer(hydratedServer))
                    .ToArray();
                if (resolvedRows.Length == 1 && !ReferenceEquals(resolvedRows[0], unresolvedRow))
                {
                    resolvedRows[0].MergeHydratedRegistrationIdentityFrom(unresolvedRow, hydratedServer, markdown);
                    InteractionAuthStatus.RemoveMcpServer(unresolvedRow);
                }
                else
                {
                    unresolvedRow.ApplyHydratedRegistrationIdentity(hydratedServer, markdown);
                }
            }
            else if (matchingRows.Length > 1)
            {
                foreach (McpServerAuthPresentationViewModel matchingRow in matchingRows)
                {
                    matchingRow.SetHydrationAmbiguous(hydratedServer.Message ?? "Multiple matching registrations were found. Choose a specific registration before signing in.", markdown);
                }
            }
        }
    }

    private async Task<McpServerListResult> ReadMcpInventoryForHydrationAsync(string? threadId, OwnerSnapshot owner)
    {
        var scope = new McpInventoryScope(owner, threadId);
        while (true)
        {
            if (mcpInventoryReadsInFlight.TryGetValue(scope, out Task<McpServerListResult>? existing))
            {
#pragma warning disable VSTHRD003 // This task is the shared completion for the inventory request started by this ViewModel.
                return await existing.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }

            var completion = new TaskCompletionSource<McpServerListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!mcpInventoryReadsInFlight.TryAdd(scope, completion.Task))
            {
                continue;
            }

            try
            {
                try
                {
                    McpServerListResult result = await bridge.ListMcpServersAsync(
                        StampOwner(new ListMcpServersRequest { ThreadId = threadId }, owner),
                        lifetime.Token).ConfigureAwait(false);
                    completion.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }

#pragma warning disable VSTHRD003 // The task is completed by the RPC awaited immediately above.
                return await completion.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            finally
            {
                mcpInventoryReadsInFlight.TryRemove(new KeyValuePair<McpInventoryScope, Task<McpServerListResult>>(scope, completion.Task));
            }
        }
    }

    private Task LoginGatewayOAuthAsync()
        => UpdateGatewayOAuthAsync((owner, providerId) => bridge.LoginGatewayOAuthAsync(
            StampOwner(new LoginGatewayOAuthRequest { ProviderId = providerId }, owner), lifetime.Token));

    private async Task CancelGatewayOAuthAsync()
    {
        if (!CanCancelGatewayOAuth())
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        string? pendingProviderId = interactionAuthStatus?.ModelProviderId;
        try
        {
            await bridge.CancelGatewayOAuthAsync(
                StampOwner(new CancelGatewayOAuthRequest(), owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner)
                    && interactionAuthStatus is
                    {
                        IsLocal: true,
                        IsSupported: true,
                        State: InteractionAuthState.LoginPending,
                    } currentStatus
                    && string.Equals(currentStatus.ModelProviderId, pendingProviderId, StringComparison.Ordinal))
                {
                    SetGatewayOAuthStatusPreservingMcpRows(new InteractionAuthStatus
                    {
                        IsLocal = currentStatus.IsLocal,
                        IsSupported = currentStatus.IsSupported,
                        ModelProviderId = currentStatus.ModelProviderId,
                        ModelProviderName = currentStatus.ModelProviderName,
                        // A failed cancel request does not prove that the server stopped the
                        // pending flow. Keep it cancellable unless a newer status already says
                        // the flow is no longer pending.
                        State = InteractionAuthState.LoginPending,
                        Message = LocalizedStrings.Get("Provider.GatewayOAuthOperationFailed"),
                    }, owner);
                }
            }).ConfigureAwait(false);
            return;
        }

        // The cancellation belongs to the pending Gateway OAuth flow, which may be for the
        // provider selected before the user changed the selector. Re-read the currently selected
        // provider instead of applying a potentially stale cancellation response.
        if (IsCurrentOwner(owner))
        {
            await ReadGatewayOAuthAsync().ConfigureAwait(false);
        }
    }

    private async Task UpdateGatewayOAuthAsync(Func<OwnerSnapshot, string?, Task<InteractionAuthStatus>> operation)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        string? providerId = CurrentModelProviderId;
        long providerSelectionGeneration = Interlocked.Read(ref modelProviderSelectionGeneration);
        if (!CanLoginGatewayOAuth())
        {
            return;
        }

        try
        {
            InteractionAuthStatus result = await operation(owner, providerId).ConfigureAwait(false);
            if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
            {
                await OnUiAsync(() =>
                {
                    if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                    {
                        SetGatewayOAuthStatusPreservingMcpRows(result, owner);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentModelProviderRequest(owner, providerId, providerSelectionGeneration))
                {
                    SetGatewayOAuthStatusPreservingMcpRows(new InteractionAuthStatus
                    {
                        IsLocal = true,
                        IsSupported = interactionAuthStatus is { IsLocal: true, IsSupported: true },
                        ModelProviderId = providerId,
                        ModelProviderName = interactionAuthStatus?.ModelProviderName,
                        State = InteractionAuthState.Failed,
                        Message = LocalizedStrings.Get("Provider.GatewayOAuthOperationFailed"),
                    }, owner);
                }
            }).ConfigureAwait(false);
        }
    }

    // Gateway login/cancel responses update gateway state only. MCP rows are updated by the
    // dedicated status read and Worker status notifications, which also perform identity hydration.
    private static InteractionAuthStatus CombineInteractionAuthStatus(InteractionAuthStatus gateway, InteractionAuthStatus mcp)
        => new()
        {
            IsLocal = gateway.IsLocal,
            IsSupported = gateway.IsSupported,
            ModelProviderId = gateway.ModelProviderId,
            ModelProviderName = gateway.ModelProviderName,
            McpEnvironmentIdentityEnabled = mcp.McpEnvironmentIdentityEnabled,
            State = gateway.State,
            Message = gateway.Message,
            OriginDisplay = gateway.OriginDisplay,
            OpenAuthorizationActionId = gateway.OpenAuthorizationActionId,
            McpServers = mcp.McpServers,
        };

    private void SetGatewayOAuthStatusPreservingMcpRows(InteractionAuthStatus gatewayStatus, OwnerSnapshot owner)
    {
        lock (interactionAuthSnapshotGate)
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            if (gatewayStatus.SnapshotRevision > 0)
            {
                if (gatewayStatus.SnapshotRevision < lastGatewayAuthSnapshotRevision)
                {
                    return;
                }

                lastGatewayAuthSnapshotRevision = gatewayStatus.SnapshotRevision;
            }

            InteractionAuthStatus merged = CombineInteractionAuthStatus(gatewayStatus, interactionAuthStatus ?? gatewayStatus);
            interactionAuthStatus = merged;
            if (InteractionAuthStatus is null)
            {
                SetInteractionAuthStatus(merged, owner);
                return;
            }

            InteractionAuthStatus.UpdateGatewayStatus(merged);
            OnPropertyChanged(nameof(InteractionAuthStatus));
            OnPropertyChanged(nameof(HasInteractionAuthStatus));
            ReadGatewayOAuthCommand.RaiseCanExecuteChanged();
            LoginGatewayOAuthCommand.RaiseCanExecuteChanged();
            CancelGatewayOAuthCommand.RaiseCanExecuteChanged();
            OpenGatewayAuthorizationCommand.RaiseCanExecuteChanged();
        }
    }

    private Task OpenGatewayAuthorizationAsync()
        => interactionAuthStatus?.OpenAuthorizationActionId is { Length: > 0 } actionId
            ? OpenAuthorizationUrlAsync(actionId, CaptureOwnerSnapshot())
            : Task.CompletedTask;

    private async Task<bool> StartMcpOAuthLoginAsync(McpServerAuthStatus server, OwnerSnapshot owner)
    {
        if (!IsCurrentMcpThread(server.ThreadId, owner) || server.IsRegistrationAmbiguous || string.IsNullOrWhiteSpace(server.ServerName))
        {
            return false;
        }

        if (!CanStartMcpLogin())
        {
            await ShowSlashFailureAsync("Wait for the active turn to finish and connect before starting MCP sign-in.").ConfigureAwait(false);
            return false;
        }

        string? expectedThreadId = server.ThreadId ?? SelectedThread?.Id ?? Status.ThreadId;
        long selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
        McpServerAuthPresentationViewModel? previous = null;
        long previousRevision = 0;
        await OnUiAsync(() =>
        {
            if (IsCurrentOwner(owner))
            {
                previous = InteractionAuthStatus?.McpServers.FirstOrDefault(item => item.MatchesServer(server));
                previousRevision = previous?.StatusRevision ?? 0;
            }
        }).ConfigureAwait(false);
        try
        {
            Task<McpOAuthLoginStatus>? login = null;
            await OnUiAsync(() =>
            {
                if (IsCurrentMcpThread(expectedThreadId, owner) && CanStartMcpLogin()
                    && selectionGeneration == Interlocked.Read(ref selectedThreadGeneration))
                {
                    // The Worker notification may beat the RPC response. Expand before
                    // dispatch so an early status update cannot leave its action hidden.
                    IsInteractionAuthStatusExpanded = true;
                    login = bridge.StartMcpOAuthLoginAsync(
                        StampOwner(new StartMcpOAuthLoginRequest
                        {
                            ServerName = server.ServerName,
                            HasRegistrationIdentity = server.HasRegistrationIdentity,
                            EnvironmentId = server.EnvironmentId,
                            ThreadId = expectedThreadId,
                        }, owner),
                        lifetime.Token);
                }
            }).ConfigureAwait(false);
            if (login is null)
            {
                return false;
            }

            McpOAuthLoginStatus result = await login.ConfigureAwait(false);
            bool accepted = false;
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner)
                    || !string.Equals(result.ServerName, server.ServerName, StringComparison.Ordinal)
                    || (server.HasRegistrationIdentity
                        && (!result.HasRegistrationIdentity || !string.Equals(result.EnvironmentId, server.EnvironmentId, StringComparison.Ordinal)))
                    || (result.ThreadId is not null && !string.Equals(result.ThreadId, expectedThreadId, StringComparison.Ordinal)))
                {
                    return;
                }

                McpServerAuthPresentationViewModel? serverPresentation = InteractionAuthStatus?.McpServers
                    .FirstOrDefault(item => item.MatchesServer(server));
                if (serverPresentation is not null
                    && (!ReferenceEquals(serverPresentation, previous) || serverPresentation.StatusRevision != previousRevision))
                {
                    // A notification or a newer action superseded the RPC response.
                    serverPresentation.MergeMatchingLoginOperation(result);
                    accepted = serverPresentation.HasLiveLoginOperation
                        || serverPresentation.State is InteractionAuthState.LoginPending or InteractionAuthState.Authenticated;
                    return;
                }

                if (previous is not null && serverPresentation is null)
                {
                    return;
                }

                if (InteractionAuthStatus is null)
                {
                    SetInteractionAuthStatus(new InteractionAuthStatus
                    {
                        IsLocal = !IsRemoteTarget,
                        State = InteractionAuthState.Unavailable,
                        Message = "MCP sign-in status.",
                    }, owner);
                }

                if (InteractionAuthStatus is null)
                {
                    return;
                }

                if (serverPresentation is null)
                {
                    InteractionAuthStatus.ShowMcpLoginChoices([server]);
                    serverPresentation = InteractionAuthStatus.McpServers
                        .FirstOrDefault(item => item.MatchesServer(server));
                }

                serverPresentation?.Update(result, markdown);
                IsInteractionAuthStatusExpanded = true;
                accepted = result.State is InteractionAuthState.LoginPending or InteractionAuthState.Authenticated;
            }).ConfigureAwait(false);
            return accepted && IsCurrentOwner(owner);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    Items.Add(new ChatItemViewModel(
                        "Status",
                        "MCP sign-in could not start. Refresh MCP status before retrying. A previous CLI sign-in may still be active.",
                        ConversationEventKind.ItemCompleted));
                }
            }).ConfigureAwait(false);
            return false;
        }
    }

    private async Task DismissMcpOAuthLoginAsync(string operationId, OwnerSnapshot owner)
    {
        if (!IsCurrentOwner(owner) || string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        try
        {
            await bridge.DismissMcpOAuthLoginAsync(
                StampOwner(new DismissMcpOAuthLoginRequest { OperationId = operationId }, owner),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    Items.Add(new ChatItemViewModel(
                        "Status",
                        "The sign-in prompt was dismissed. Server authentication may continue.",
                        ConversationEventKind.ItemCompleted));
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    Items.Add(new ChatItemViewModel(
                        "Status",
                        markdown.ToSafeText("MCP sign-in prompt could not be dismissed (" + ex.GetType().Name + ")."),
                        ConversationEventKind.ItemCompleted));
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task ResolvePermissionSelectionAsync(
        string requestId,
        IReadOnlyList<string> selectedPermissionIds,
        PermissionScope scope,
        OwnerSnapshot owner,
        InteractionCardKey key,
        InteractionCardViewModel card)
    {
        bool canResolve = false;
        await OnUiAsync(() => canResolve = IsCurrentOwner(owner) && IsPendingInteractionCurrent(key, card))
            .ConfigureAwait(false);
        if (!canResolve)
        {
            await OnUiAsync(() => RestorePendingInteraction(key, card)).ConfigureAwait(false);
            return;
        }

        bool definitelyRejected = false;
        bool delivered = await RunTrackedMutationAsync("Permission response", owner, () => bridge.ResolvePermissionSelectionAsync(
            StampOwner(new ResolvePermissionSelectionRequest
            {
                RequestId = requestId,
                SelectedPermissionIds = selectedPermissionIds,
                Scope = scope,
            }, owner),
            lifetime.Token),
            IsDefinitelyRejectedInteractionResponse,
            certainty => definitelyRejected = certainty).ConfigureAwait(false);
        if (delivered)
        {
            await OnUiAsync(() => RemovePendingInteraction(key, card)).ConfigureAwait(false);
        }
        else if (definitelyRejected)
        {
            await OnUiAsync(() => RestorePendingInteraction(key, card)).ConfigureAwait(false);
        }
    }

    private async Task ResolveMcpElicitationAsync(
        string requestId,
        McpElicitationAction action,
        IReadOnlyList<McpElicitationValue> values,
        OwnerSnapshot owner,
        InteractionCardKey key,
        InteractionCardViewModel card)
    {
        bool canResolve = false;
        await OnUiAsync(() => canResolve = IsCurrentOwner(owner) && IsPendingInteractionCurrent(key, card))
            .ConfigureAwait(false);
        if (!canResolve)
        {
            await OnUiAsync(() => RestorePendingInteraction(key, card)).ConfigureAwait(false);
            return;
        }

        bool definitelyRejected = false;
        bool delivered = await RunTrackedMutationAsync("MCP input response", owner, () => bridge.ResolveMcpElicitationAsync(
            StampOwner(new ResolveMcpElicitationRequest
            {
                RequestId = requestId,
                Action = action,
                Values = values,
            }, owner),
            lifetime.Token),
            IsDefinitelyRejectedInteractionResponse,
            certainty => definitelyRejected = certainty).ConfigureAwait(false);
        if (delivered)
        {
            await OnUiAsync(() => RemovePendingInteraction(key, card)).ConfigureAwait(false);
        }
        else if (definitelyRejected)
        {
            await OnUiAsync(() => RestorePendingInteraction(key, card)).ConfigureAwait(false);
        }
    }

    private async Task OpenAuthorizationUrlAsync(string actionId, OwnerSnapshot owner)
    {
        if (!IsCurrentOwner(owner) || string.IsNullOrWhiteSpace(actionId))
        {
            return;
        }

        await RunTrackedMutationAsync("Open authorization page", owner, () => bridge.OpenAuthorizationUrlAsync(
            StampOwner(new OpenAuthorizationUrlRequest { ActionId = actionId }, owner),
            lifetime.Token)).ConfigureAwait(false);
    }

    private void EnqueueUserInput(OwnerSnapshot owner, UserInputViewModel userInput)
        => AddPendingQuestionInteraction(owner, userInput);

    private Task OnUserInputResolvedAsync(WorkerNotification<string> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                RemoveServerUserInput(notification.Value, NotificationOwner(notification), notification.ThreadId);
            }
        });

    // A resolved notification identifies a server request by owner, request id, and (when
    // available) its source conversation. A threadless legacy notification must be unambiguous.
    private void RemoveServerUserInput(string requestId, OwnerSnapshot owner, string? threadId = null)
    {
        lock (interactionPresentationGate)
        {
            bool usedUnassignedFallback = false;
            IEnumerable<KeyValuePair<QuestionInteractionKey, InteractionCardViewModel>> candidates = questionInteractions
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && pair.Key.ConnectionGeneration == owner.ConnectionGeneration
                    && string.Equals(pair.Key.RequestId, requestId, StringComparison.Ordinal)
                    && pair.Value.UserInput?.IsSynthetic != true);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                KeyValuePair<QuestionInteractionKey, InteractionCardViewModel>[] exactMatches = candidates
                    .Where(pair => string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal))
                    .ToArray();
                candidates = exactMatches.Length > 0
                    ? exactMatches
                    : candidates.Where(pair => string.IsNullOrWhiteSpace(pair.Key.ThreadId)
                        || adoptedQuestionInteractions.Contains(pair.Key));
                usedUnassignedFallback = exactMatches.Length == 0;
            }

            KeyValuePair<QuestionInteractionKey, InteractionCardViewModel>[] matches = candidates.ToArray();
            bool hasResolvedMatch = HasResolvedInteractionTombstone(
                QuestionOwnerKey.From(owner), owner.ConnectionGeneration, requestId, "Question", threadId, usedUnassignedFallback);
            if (matches.Length == 1 && !hasResolvedMatch)
            {
                RecordResolvedInteractionTombstone(
                    new InteractionCardKey(
                        matches[0].Key.Owner,
                        matches[0].Key.ConnectionGeneration,
                        matches[0].Key.ThreadId,
                        "Question",
                        matches[0].Key.RequestId));
                questionInteractions.Remove(matches[0].Key);
                adoptedQuestionInteractions.Remove(matches[0].Key);
                matches[0].Value.MarkResolved();
            }

            RefreshInteractionProjection();
        }
    }

    // User edits and message-display decisions can supersede a synthetic card even when its
    // conversation is hidden, so removal searches the conversation-owned store rather than the
    // currently visible projection.
    private void RemoveUserInput(UserInputViewModel expectedUserInput)
    {
        lock (interactionPresentationGate)
        {
            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => ReferenceEquals(pair.Value.UserInput, expectedUserInput))
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
            }

            RefreshInteractionProjection();
        }
    }

    private void RemoveSyntheticUserInputForAgentMessage(OwnerSnapshot owner, string? threadId, string? turnId, string? itemId)
    {
        DiscardChoicePromptAgentMessage(owner, threadId, turnId, itemId);
        lock (interactionPresentationGate)
        {
            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && (string.IsNullOrWhiteSpace(threadId)
                        || string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal))
                    && pair.Value.UserInput is
                    {
                        IsSynthetic: true,
                        SourceAgentMessageThreadId: var sourceThreadId,
                        SourceAgentMessageTurnId: var sourceTurnId,
                        SourceAgentMessageItemId: var sourceItemId,
                    }
                    && (string.IsNullOrWhiteSpace(threadId)
                        || string.Equals(sourceThreadId, threadId, StringComparison.Ordinal))
                    && (string.IsNullOrWhiteSpace(turnId)
                        || string.Equals(sourceTurnId, turnId, StringComparison.Ordinal))
                    && (string.IsNullOrWhiteSpace(itemId)
                        || string.Equals(sourceItemId, itemId, StringComparison.Ordinal)))
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
                PendingInteractions.Remove(pair.Value);
            }

            RefreshApprovalGroups();
        }
    }

    private void RemoveSyntheticUserInputsForOwner(OwnerSnapshot owner)
    {
        ClearChoicePromptCapturesForOwner(owner);
        lock (interactionPresentationGate)
        {
            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner) && pair.Value.UserInput?.IsSynthetic == true)
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
                PendingInteractions.Remove(pair.Value);
            }

            RefreshApprovalGroups();
        }
    }

    private string? ResolveQuestionThreadId(
        string? requestedThreadId,
        OwnerSnapshot owner,
        string requestId,
        string kind)
    {
        if (!string.IsNullOrWhiteSpace(requestedThreadId))
        {
            return requestedThreadId;
        }

        // A repeated threadless notification for a known request must keep the original card's
        // conversation. Otherwise, browsing another conversation could create a second card for
        // the same pending request and leave it impossible to resolve from a threadless echo.
        string[] knownThreadIds;
        lock (interactionPresentationGate)
        {
            IEnumerable<string> knownQuestionThreadIds = kind == "Question"
                ? questionInteractions
                    .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                        && pair.Key.ConnectionGeneration == owner.ConnectionGeneration
                        && string.Equals(pair.Key.RequestId, requestId, StringComparison.Ordinal)
                        && pair.Value.UserInput?.IsSynthetic != true)
                    .Select(pair => pair.Key.ThreadId)
                : Enumerable.Empty<string>();
            knownThreadIds = interactionCards.Keys
                .Where(key => key.Owner == QuestionOwnerKey.From(owner)
                    && key.ConnectionGeneration == owner.ConnectionGeneration
                    && string.Equals(key.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(key.RequestId, requestId, StringComparison.Ordinal))
                .Select(key => key.ThreadId)
                .Concat(knownQuestionThreadIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        if (knownThreadIds.Length == 1)
        {
            return knownThreadIds[0];
        }

        // A threadless event during an active turn belongs to that turn when it can disambiguate
        // multiple same-id cards. If it cannot, ignore the ambiguous duplicate request.
        bool activeTurnIsKnown = !string.IsNullOrWhiteSpace(Status.TurnId)
            || pendingLocalTurnStarts.Entries.Any(entry => entry.Value.Owner == owner
                && string.Equals(entry.Value.ThreadId, Status.ThreadId, StringComparison.Ordinal));
        if ((Status.State is WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
            && activeTurnIsKnown
            && !string.IsNullOrWhiteSpace(Status.ThreadId))
        {
            if (knownThreadIds.Length == 0 || knownThreadIds.Contains(Status.ThreadId!, StringComparer.Ordinal))
            {
                return Status.ThreadId!;
            }
        }

        if (knownThreadIds.Length > 1)
        {
            return selectedThread is not null
                && knownThreadIds.Contains(selectedThread.Id, StringComparer.Ordinal)
                    ? selectedThread.Id
                    : null;
        }

        // A threadless request outside an active turn belongs to the conversation the user is
        // currently working in. Ready status can retain an older thread id, so do not use it here.
        return selectedThread?.Id ?? string.Empty;
    }

    // Structured answers may contain user-entered text, so the transcript records only that a
    // response was submitted instead of copying answer content into conversation history.
    private async Task ResolveUserInputAsync(
        string requestId,
        IReadOnlyDictionary<string, UserInputAnswer> answers,
        UserInputAction action,
        OwnerSnapshot owner,
        string threadId,
        UserInputViewModel? expectedUserInput)
    {
        var key = new QuestionInteractionKey(
            QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, requestId);
        OwnerSnapshot? responseOwner = null;
        bool canResolve = false;
        await OnUiAsync(() =>
        {
            if (expectedUserInput is not null)
            {
                lock (interactionPresentationGate)
                {
                    QuestionInteractionKey[] currentKeys = questionInteractions
                        .Where(pair => ReferenceEquals(pair.Value.UserInput, expectedUserInput))
                        .Select(pair => pair.Key)
                        .Take(2)
                        .ToArray();
                    if (currentKeys.Length == 1)
                    {
                        key = currentKeys[0];
                    }
                }
            }

            canResolve = IsQuestionInteractionCurrent(key, expectedUserInput);
            if (canResolve)
            {
                responseOwner = CaptureOwnerSnapshot();
            }
            else
            {
                RestoreQuestionInteraction(key, expectedUserInput);
            }
        }).ConfigureAwait(false);
        if (!canResolve || responseOwner is not { } currentOwner)
        {
            return;
        }

        bool definitelyRejected = false;
        bool dispatchInvoked = false;
        bool delivered = await RunTrackedMutationAsync("Choice response", currentOwner, () =>
        {
            Task response = bridge.ResolveUserInputAsync(
                StampOwner(new ResolveUserInputRequest
                {
                    RequestId = requestId,
                    Action = action,
                    Answers = answers.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                }, currentOwner),
                lifetime.Token);
            dispatchInvoked = true;
            return response;
        },
            isDefiniteFailure: IsDefinitelyRejectedInteractionResponse,
            reportFailureCertainty: definite => definitelyRejected = definite).ConfigureAwait(false);
        if (!delivered)
        {
            await OnUiAsync(() =>
            {
                if (definitelyRejected || !dispatchInvoked)
                {
                    RestoreQuestionInteraction(key, expectedUserInput);
                }
                else
                {
                    RemoveQuestionInteraction(key, expectedUserInput);
                }
            }).ConfigureAwait(false);
            return;
        }

        // The request id is routed by the app-server to its original conversation. Avoid appending
        // a result line to a different conversation if the user navigated while the RPC completed.
        await OnUiAsync(() =>
        {
            string resultThreadId = expectedUserInput?.ThreadId ?? key.ThreadId;
            if (TryFindQuestionInteraction(
                expectedUserInput, key, out QuestionInteractionKey currentKey, out _))
            {
                key = currentKey;
                resultThreadId = currentKey.ThreadId;
            }

            RemoveQuestionInteraction(key, expectedUserInput);
            if (IsCurrentQuestionOwner(key.Owner)
                && string.Equals(CurrentInteractionThreadId, resultThreadId, StringComparison.Ordinal))
            {
                AppendUserInputResultItem(answers);
            }
        }).ConfigureAwait(false);
    }
    // Internal: exercised directly by the UI test assembly (InternalsVisibleTo).
    internal void AppendUserInputResultItem(IReadOnlyDictionary<string, UserInputAnswer> answers)
    {
        if (answers.Count == 0)
        {
            return;
        }

        Items.Add(new ChatItemViewModel("Decision", "Response submitted", ConversationEventKind.ItemCompleted));
    }

    // Prose-detected choice: there is no pending server request, so the picked option is sent as the
    // next turn (it also shows in the transcript as the user's message), then the card is removed.
    private async Task ResolveSyntheticUserInputAsync(
        UserInputRequest request,
        string requestId,
        IReadOnlyDictionary<string, UserInputAnswer> answers,
        UserInputAction action,
        OwnerSnapshot owner,
        UserInputViewModel? expectedUserInput)
    {
        string threadId = expectedUserInput?.ThreadId ?? request.ThreadId;
        var key = new QuestionInteractionKey(
            QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, requestId);
        OwnerSnapshot? sendOwner = null;
        long selectionGeneration = 0;
        bool canResolve = false;
        await OnUiAsync(() =>
        {
            canResolve = IsQuestionInteractionCurrent(key, expectedUserInput);
            if (canResolve)
            {
                sendOwner = CaptureOwnerSnapshot();
                selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
            }
            else
            {
                RestoreQuestionInteraction(key, expectedUserInput);
            }
        }).ConfigureAwait(false);
        if (!canResolve || sendOwner is not { } currentOwner)
        {
            return;
        }

        string? choice = FormatSyntheticAnswers(request, answers);
        if (action == UserInputAction.Submit && !string.IsNullOrWhiteSpace(choice))
        {
            string? expectedThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
            string? createdThreadId = null;
            bool? sent = await SendMessageCoreAsync(
                choice!,
                clearComposer: false,
                currentOwner,
                expectedThreadId,
                selectionGeneration,
                onThreadCreated: threadId => createdThreadId = threadId)
                .ConfigureAwait(false);
            if (sent == false)
            {
                await OnUiAsync(() =>
                {
                    if (string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(createdThreadId))
                    {
                        key = MoveQuestionInteractionToThread(key, expectedUserInput, createdThreadId);
                    }

                    RestoreQuestionInteraction(key, expectedUserInput);
                }).ConfigureAwait(false);
                return;
            }
        }

        await OnUiAsync(() => RemoveQuestionInteraction(key, expectedUserInput)).ConfigureAwait(false);
    }
    // A single prose question echoes the chosen option as the reply. Several questions reply with each
    // answered question followed by its answer, in the order codex asked them.
    private static string? FormatSyntheticAnswers(UserInputRequest request, IReadOnlyDictionary<string, UserInputAnswer> answers)
    {
        if (request.Questions.Count <= 1)
        {
            return answers.Values.SelectMany(answer => answer.OptionIds).FirstOrDefault();
        }

        var reply = new StringBuilder();
        foreach (UserInputQuestion question in request.Questions)
        {
            if (!answers.TryGetValue(question.Id, out UserInputAnswer? answer))
            {
                continue;
            }

            string text = answer.Kind == UserInputAnswerKind.SelectedOptions
                ? string.Join(", ", answer.OptionIds)
                : answer.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (reply.Length > 0)
            {
                reply.Append("\n\n");
            }

            reply.Append(question.Question).Append('\n').Append("- ").Append(text.Trim());
        }

        return reply.Length == 0 ? null : reply.ToString();
    }

    // Accumulate the raw (pre-markdown-stripping) agent text per item so a completed message can be
    // inspected for a choice prompt. This is local-only; the experimental flag controls only server
    // request_user_input capability negotiation.
    private void AppendAgentRaw(string key, string rawChunk)
    {
        lastAgentRawKey = key;
        if (!agentRawText.TryGetValue(key, out StringBuilder? builder) || builder is null)
        {
            builder = new StringBuilder();
            agentRawText.TryAdd(key, builder);
        }

        // Choice prompts are small; cap accumulation so a long message can't grow memory unbounded.
        if (builder.Length < 16 * 1024)
        {
            builder.Append(rawChunk);
        }
    }

    // Codex parity: a completed Plan-mode turn that produced a proposed plan offers to implement
    // it. The offer is local (no server request) and expires with its conversation or turn.
    private void TryOfferPlanImplementation(ConversationEvent value, OwnerSnapshot owner)
    {
        // Eligibility comes from the mode the completed turn was started with: unchecking Plan
        // while the turn runs affects only later turns.
        string? turnId = !string.IsNullOrWhiteSpace(value.TurnId) ? value.TurnId : value.Plan?.TurnId;
        string? threadId = !string.IsNullOrWhiteSpace(value.ThreadId) ? value.ThreadId : value.Plan?.ThreadId;
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        var planTurnKey = new PlanTurnKey(threadId, turnId);
        bool startedInPlan = planModeTurnIds.Remove(planTurnKey);
        bool hadStructuredPlanTurn = structuredPlanTurns.Remove(planTurnKey);
        bool hadItemlessStructuredPlanTurn = itemlessStructuredPlanTurns.Remove(planTurnKey);
        bool reportedCompletedProposedPlan = completedProposedPlanTurns.Remove(planTurnKey);
        bool explicitlyCompletedProposedPlan = explicitlyCompletedProposedPlanTurns.Remove(planTurnKey);
        bool hasCompletedProposedPlan = explicitlyCompletedProposedPlan
            || (!hadItemlessStructuredPlanTurn
                && (reportedCompletedProposedPlan
                    || (!hadStructuredPlanTurn && Items.Any(item => item.IsProposedPlan
                        && item.IsPlanComplete
                        && string.Equals(item.ThreadId, threadId, StringComparison.Ordinal)
                        && string.Equals(item.TurnId, turnId, StringComparison.Ordinal)))));
        if (!string.IsNullOrWhiteSpace(value.ItemId))
        {
            var planItemKey = new PlanItemKey(threadId, turnId, value.ItemId);
            structuredPlanItems.Remove(planItemKey);
            proposedPlanItems.Remove(planItemKey);
        }
        if (!startedInPlan || !hasCompletedProposedPlan)
        {
            return;
        }

        var request = new UserInputRequest
        {
            RequestId = ImplementPlanRequestPrefix + turnId,
            ThreadId = threadId,
            TurnId = turnId,
            IsBlocking = true,
            Questions =
            [
                new UserInputQuestion
                {
                    Id = "implement-plan",
                    Header = "Implement this plan?",
                    Options =
                    [
                        new UserInputOption
                        {
                            OptionId = ImplementPlanOptionId,
                            Label = "Yes, implement this plan",
                            Description = "Switch to Default mode and start coding.",
                        },
                        new UserInputOption
                        {
                            OptionId = "stay",
                            Label = "No, stay in Plan mode",
                            Description = "Continue planning with the model.",
                        },
                    ],
                },
            ],
        };
        UserInputViewModel? userInput = null;
        userInput = new UserInputViewModel(
            request,
            (requestId, answers, action) => ResolvePlanImplementationAsync(
                requestId, userInput, threadId, answers, action, owner),
            markdown,
            threadId,
            owner.ConnectionGeneration) { IsSynthetic = true };
        EnqueueUserInput(owner, userInput);
    }

    private async Task ResolvePlanImplementationAsync(
        string requestId,
        UserInputViewModel? userInput,
        string threadId,
        IReadOnlyDictionary<string, UserInputAnswer> answers,
        UserInputAction action,
        OwnerSnapshot owner)
    {
        var key = new QuestionInteractionKey(
            QuestionOwnerKey.From(owner), owner.ConnectionGeneration, threadId, requestId);
        bool implement = action == UserInputAction.Submit
            && answers.Values.Any(answer => answer.OptionIds.Contains(ImplementPlanOptionId, StringComparer.Ordinal));
        OwnerSnapshot? sendOwner = null;
        long selectionGeneration = 0;
        bool canResolve = false;
        await OnUiAsync(() =>
        {
            canResolve = IsQuestionInteractionCurrent(key, userInput);
            if (canResolve)
            {
                sendOwner = CaptureOwnerSnapshot();
                if (implement)
                {
                    selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
                }
            }
            else
            {
                RestoreQuestionInteraction(key, userInput);
            }
        }).ConfigureAwait(false);
        if (!canResolve || sendOwner is not { } currentOwner)
        {
            return;
        }

        if (implement)
        {
            bool? sent = await SendMessageCoreAsync(
                ImplementPlanPrompt,
                clearComposer: false,
                currentOwner,
                threadId,
                selectionGeneration,
                implementPlan: true,
                forceStartTurn: true).ConfigureAwait(false);
            if (sent == false)
            {
                await OnUiAsync(() => RestoreQuestionInteraction(key, userInput)).ConfigureAwait(false);
                return;
            }
        }

        await OnUiAsync(() => RemoveQuestionInteraction(key, userInput)).ConfigureAwait(false);
    }
    private void RecordStartedTurnMode(StartTurnRequest request, string turnId)
    {
        if (string.Equals(request.CollaborationMode?.Mode, "plan", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(request.ThreadId)
            && !string.IsNullOrWhiteSpace(turnId))
        {
            planModeTurnIds.Add(new PlanTurnKey(request.ThreadId, turnId));
        }
    }

    private void RemoveSyntheticQuestionOffers(OwnerSnapshot owner, string threadId)
    {
        lock (interactionPresentationGate)
        {
            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal)
                    && pair.Value.UserInput?.IsSynthetic == true)
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
                PendingInteractions.Remove(pair.Value);
            }

            RefreshApprovalGroups();
        }
    }

    private void RemovePlanImplementationOffers(OwnerSnapshot owner, string threadId)
    {
        lock (interactionPresentationGate)
        {
            foreach (KeyValuePair<QuestionInteractionKey, InteractionCardViewModel> pair in questionInteractions
                .Where(pair => pair.Key.Owner == QuestionOwnerKey.From(owner)
                    && string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal)
                    && pair.Value.UserInput?.IsSynthetic == true
                    && pair.Key.RequestId.StartsWith(ImplementPlanRequestPrefix, StringComparison.Ordinal))
                .ToArray())
            {
                questionInteractions.Remove(pair.Key);
                pair.Value.MarkResolved();
            }

            RefreshInteractionProjection();
        }
    }

    private static string GetAgentRawKey(ConversationEvent value)
        => value.ItemId ?? value.TurnId ?? "global-agent-message";

    private async Task SignInAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        StartAccountLoginRequest request = StampOwner(new StartAccountLoginRequest(), owner);
        await ExtensionDiagnostics.WriteOutputAsync(outputChannel, "[CODEX AUTH] Extension login command started.").ConfigureAwait(false);
        try
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            StartAccountLoginResult result = await bridge.StartAccountLoginAsync(request, lifetime.Token).ConfigureAwait(false);
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    UpdateAccount(result.Status);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[CODEX AUTH] Extension login command completed state={result.Status.State}.").ConfigureAwait(false);
            if (result.Status.State == AccountState.Unavailable)
            {
                await ExtensionDiagnostics.WriteOutputAsync(
                    outputChannel,
                    $"[CODEX] Sign in failed: {result.Status.Message ?? "Unknown error."}").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var unavailable = new AccountStatus
            {
                State = AccountState.Unavailable,
                Message = "Codex Worker did not complete the sign-in request.",
            };
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    UpdateAccount(unavailable);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[CODEX] Sign in RPC failed ({ex.GetType().Name}).").ConfigureAwait(false);
        }
    }

    private async Task SignOutAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        LogoutAccountRequest request = StampOwner(new LogoutAccountRequest(), owner);
        await ExtensionDiagnostics.WriteOutputAsync(outputChannel, "[CODEX AUTH] Extension logout command started.").ConfigureAwait(false);
        try
        {
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            AccountStatus result = await bridge.LogoutAccountAsync(request, lifetime.Token).ConfigureAwait(false);
            if (!IsCurrentOwner(owner))
            {
                return;
            }

            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    UpdateAccount(result);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[CODEX AUTH] Extension logout command completed state={result.State}.").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var unavailable = new AccountStatus
            {
                State = AccountState.Unavailable,
                Message = "Codex Worker did not complete the sign-out request.",
            };
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    UpdateAccount(unavailable);
                }
            }).ConfigureAwait(false);
            await ExtensionDiagnostics.WriteOutputAsync(
                outputChannel,
                $"[CODEX] Sign out RPC failed ({ex.GetType().Name}).").ConfigureAwait(false);
        }
    }

    private Task ExecuteAccountActionAsync()
        => Account.IsSignedIn ? SignOutAsync() : SignInAsync();

    private bool CanExecuteAccountAction()
        => (Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
        && Account.ShowAction;

    private async Task ToggleUsageAsync()
    {
        bool opening = !IsUsageOpen;
        await OnUiAsync(() => IsUsageOpen = opening).ConfigureAwait(false);
        if (opening)
        {
            await RefreshUsageAsync(force: false).ConfigureAwait(false);
        }
    }

    private async Task OpenExternalLinkAsync(ExternalLinkTarget target)
    {
        try
        {
            await externalLinkOpener.OpenAsync(target, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Opening an approved usage link failed ({ex.GetType().Name}).");
        }
    }

    private Task DismissAccountSecuritySetupAsync()
    {
        bool dismissed;
        lock (accountStatusUpdateGate)
        {
            dismissed = Account.DismissSecuritySetupNotice(deferNotifications: true);
        }

        if (dismissed)
        {
            Account.NotifySecuritySetupNoticeDismissed();
            OnPropertyChanged(nameof(HasAccountSecuritySetupNotice));
            OnPropertyChanged(nameof(HasAccountSecuritySetupAction));
            DismissAccountSecuritySetupCommand.RaiseCanExecuteChanged();
            OpenAccountSecuritySetupCommand.RaiseCanExecuteChanged();
        }

        return Task.CompletedTask;
    }

    private async Task OpenAccountSecuritySetupAsync()
    {
        if (!Account.HasSecuritySetupAction || Account.SecuritySetupActionUrl is not { } url)
        {
            return;
        }

        try
        {
            await externalLinkOpener.OpenSecureUriAsync(url, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write($"Opening the account security action failed ({ex.GetType().Name}).");
        }
    }

    // A failed read only clears the amounts, so stale values never stay beside a new conversation.
    private async Task RefreshThreadUsageAsync(long generation, long scopeGeneration, string? threadId, OwnerSnapshot owner)
    {
        ThreadUsageResult? result = null;
        if (threadId is not null)
        {
            try
            {
                result = await bridge.GetThreadUsageAsync(
                    StampOwner(new GetThreadUsageRequest { ThreadId = threadId }, owner),
                    lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                ExtensionDiagnostics.Write($"Conversation usage lookup failed ({ex.GetType().Name}).");
            }
        }

        await OnUiAsync(() =>
        {
            lock (usageScopeGate)
            {
                if (generation == Volatile.Read(ref usageConnectionGeneration)
                    && scopeGeneration == usageScopeGeneration
                    && IsCurrentOwner(owner)
                    && string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal))
                {
                    usageThreadId = threadId;
                    Usage.UpdateThreadUsage(result);
                }
            }
        }).ConfigureAwait(false);
    }

    internal async Task RefreshUsageAsync(bool force)
    {
        try
        {
            await usageRefreshGate.ExecuteAsync(async () =>
            {
                long generation = Volatile.Read(ref usageConnectionGeneration);
                long scopeGeneration = Volatile.Read(ref usageScopeGeneration);
                try
                {
                    if (!IsUsageAvailable)
                    {
                        return;
                    }

                    generation = Volatile.Read(ref usageConnectionGeneration);
                    OwnerSnapshot usageOwner = CaptureOwnerSnapshot();
                    string? threadId;
                    string? providerId;
                    lock (usageScopeGate)
                    {
                        scopeGeneration = usageScopeGeneration;
                        threadId = SelectedThread?.Id;
                        providerId = CurrentModelProviderId;
                    }
                    DateTimeOffset requestedAt = timeProvider.GetUtcNow();
                    if (!force
                        && usageFetchedGeneration == generation
                        && string.Equals(usageRateLimitsThreadId, threadId, StringComparison.Ordinal)
                        && string.Equals(usageRateLimitsProviderId, providerId, StringComparison.Ordinal)
                        && latestRateLimitsAt.HasValue
                        && requestedAt - latestRateLimitsAt.Value < TimeSpan.FromSeconds(60))
                    {
                        // Account limits may be cached, but amounts belong to one conversation.
                        if (!string.Equals(usageThreadId, SelectedThread?.Id, StringComparison.Ordinal))
                        {
                            await RefreshThreadUsageAsync(generation, scopeGeneration, threadId, usageOwner).ConfigureAwait(false);
                        }

                        return;
                    }

                    long pushVersion = Volatile.Read(ref rateLimitPushVersion);
                    await OnUiAsync(() =>
                    {
                        lock (usageScopeGate)
                        {
                            if (generation == Volatile.Read(ref usageConnectionGeneration)
                                && scopeGeneration == usageScopeGeneration
                                && IsUsageAvailable)
                            {
                                Usage.SetLoading(true);
                            }
                        }
                    }).ConfigureAwait(false);
                    RateLimitsResult result;
                    try
                    {
                        result = await bridge.GetRateLimitsAsync(
                            StampOwner(new GetRateLimitsRequest { ThreadId = threadId, ModelProviderId = providerId }, usageOwner), lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        ExtensionDiagnostics.Write($"Usage lookup failed ({ex.GetType().Name}).");
                        await OnUiAsync(() =>
                        {
                            lock (usageScopeGate)
                            {
                                if (generation == Volatile.Read(ref usageConnectionGeneration)
                                    && scopeGeneration == usageScopeGeneration
                                    && pushVersion == Volatile.Read(ref rateLimitPushVersion)
                                    && IsCurrentOwner(usageOwner)
                                    && string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
                                    && string.Equals(CurrentModelProviderId, providerId, StringComparison.Ordinal))
                                {
                                    InvalidateRateLimitsCacheCore();
                                    Usage.Update(new RateLimitsResult { UsageUnavailable = true }, timeProvider.GetUtcNow(), markdown,
                                        providerId, CurrentModelProviderName);
                                }
                            }
                        }).ConfigureAwait(false);
                        return;
                    }

                    await OnUiAsync(() =>
                    {
                        lock (usageScopeGate)
                        {
                            if (generation != Volatile.Read(ref usageConnectionGeneration)
                                || scopeGeneration != usageScopeGeneration
                                || !IsUsageAvailable
                                || pushVersion != Volatile.Read(ref rateLimitPushVersion)
                                || !IsCurrentOwner(usageOwner)
                                || !string.Equals(SelectedThread?.Id, threadId, StringComparison.Ordinal)
                                || !string.Equals(CurrentModelProviderId, providerId, StringComparison.Ordinal))
                            {
                                return;
                            }

                            DateTimeOffset refreshedAt = timeProvider.GetUtcNow();
                            // Reads are complete snapshots. Only incremental notifications merge
                            // with the previous response; removed windows and providers must expire.
                            latestRateLimits = result;
                            latestRateLimitsAt = refreshedAt;
                            usageRateLimitsThreadId = threadId;
                            usageRateLimitsProviderId = providerId;
                            usageFetchedGeneration = generation;
                            Usage.Update(
                                result,
                                refreshedAt,
                                markdown,
                                providerId ?? Status.ModelProviderId,
                                string.IsNullOrWhiteSpace(CurrentModelProviderName) ? Status.ModelProviderName : CurrentModelProviderName);
                        }
                    }).ConfigureAwait(false);
                    await RefreshThreadUsageAsync(generation, scopeGeneration, threadId, usageOwner).ConfigureAwait(false);
                }
                finally
                {
                    await OnUiAsync(() =>
                    {
                        if (generation == Volatile.Read(ref usageConnectionGeneration)
                            && scopeGeneration == Volatile.Read(ref usageScopeGeneration))
                        {
                            Usage.SetLoading(false);
                        }
                    }).ConfigureAwait(false);
                }
            }, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
    }

    private static bool IsConnectedState(WorkerConnectionState state)
        => state is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;

    private void UpdateUsageConnectionLifecycle(WorkerConnectionState state)
    {
        bool isConnected = IsConnectedState(state);
        if (isConnected && !usageConnectionActive)
        {
            usageConnectionActive = true;
            Interlocked.Increment(ref usageConnectionGeneration);
            usageFetchedGeneration = -1;
            latestRateLimits = null;
            latestRateLimitsAt = null;
            usageRateLimitsThreadId = null;
            usageRateLimitsProviderId = null;
            Usage.Clear();
        }
        else if (!isConnected && usageConnectionActive)
        {
            usageConnectionActive = false;
            Interlocked.Increment(ref usageConnectionGeneration);
            InvalidateUsage();
        }
    }

    private void InvalidateUsage()
    {
        lock (usageScopeGate)
        {
            InvalidateUsageForSelectionCore();
        }

        IsUsageOpen = false;
        Usage.Clear();
    }

    private void InvalidateUsageForSelection()
    {
        lock (usageScopeGate)
        {
            InvalidateUsageForSelectionCore();
        }

        Usage.Clear();
    }

    private void InvalidateRateLimitsCache()
    {
        lock (usageScopeGate)
        {
            InvalidateRateLimitsCacheCore();
        }
    }

    private void InvalidateUsageForSelectionCore()
    {
        usageScopeGeneration++;
        InvalidateRateLimitsCacheCore();
        usageThreadId = null;
        Usage.Clear();
    }

    private void InvalidateRateLimitsCacheCore()
    {
        usageFetchedGeneration = -1;
        latestRateLimits = null;
        latestRateLimitsAt = null;
        usageRateLimitsThreadId = null;
        usageRateLimitsProviderId = null;
        Interlocked.Increment(ref rateLimitPushVersion);
    }

    private static RateLimitsResult MergeRateLimits(RateLimitsResult? previous, RateLimitsResult incoming, DateTimeOffset now)
    {
        if (previous is null || incoming.UsageUnavailable)
        {
            return incoming;
        }

        var byLimitId = new Dictionary<string, RateLimitInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in previous.RateLimitsByLimitId)
        {
            byLimitId.TryAdd(pair.Key, pair.Value);
        }

        if (incoming.RateLimits?.LimitId is { Length: > 0 } id)
        {
            byLimitId[id] = MergeRateLimit(byLimitId.GetValueOrDefault(id), incoming.RateLimits, now);
        }

        foreach ((string key, RateLimitInfo value) in incoming.RateLimitsByLimitId)
        {
            byLimitId[key] = MergeRateLimit(byLimitId.GetValueOrDefault(key), value, now);
        }

        return new RateLimitsResult
        {
            IsSupported = incoming.IsSupported,
            UnavailableReason = incoming.UnavailableReason,
            UsageUnavailable = incoming.UsageUnavailable,
            RateLimits = incoming.RateLimits is null
                ? previous.RateLimits
                : MergeRateLimit(previous.RateLimits, incoming.RateLimits, now),
            RateLimitsByLimitId = byLimitId,
        };
    }

    private static RateLimitInfo MergeRateLimit(RateLimitInfo? previous, RateLimitInfo incoming, DateTimeOffset now)
    {
        if (previous is null || !string.Equals(previous.LimitId, incoming.LimitId, StringComparison.OrdinalIgnoreCase))
        {
            return incoming;
        }

        return new RateLimitInfo
        {
            LimitId = incoming.LimitId ?? previous.LimitId,
            LimitName = incoming.LimitName ?? previous.LimitName,
            PlanType = incoming.PlanType ?? previous.PlanType,
            ReachedType = incoming.ReachedType ?? previous.ReachedType,
            Primary = MergeWindow(previous.Primary, incoming.Primary, now),
            Secondary = MergeWindow(previous.Secondary, incoming.Secondary, now),
            Credits = incoming.Credits ?? previous.Credits,
            SpendControlReached = incoming.SpendControlReached ?? previous.SpendControlReached,
            IndividualLimit = MergeIndividualLimit(previous.IndividualLimit, incoming.IndividualLimit),
        };
    }

    private static RateLimitWindowInfo? MergeWindow(RateLimitWindowInfo? previous, RateLimitWindowInfo? incoming, DateTimeOffset now)
    {
        if (incoming is null)
        {
            return previous;
        }

        long? reset = incoming.ResetsAt;
        long? windowDuration = incoming.WindowDurationMinutes ?? previous?.WindowDurationMinutes;
        if (!reset.HasValue
            && previous?.ResetsAt is long previousReset
            && previousReset > now.ToUnixTimeSeconds()
            && windowDuration == previous.WindowDurationMinutes)
        {
            reset = previousReset;
        }

        return new RateLimitWindowInfo
        {
            UsedPercent = incoming.UsedPercent ?? previous?.UsedPercent,
            ResetsAt = reset,
            WindowDurationMinutes = windowDuration,
        };
    }

    private static IndividualRateLimitInfo? MergeIndividualLimit(IndividualRateLimitInfo? previous, IndividualRateLimitInfo? incoming)
    {
        if (incoming is null)
        {
            return previous;
        }

        return new IndividualRateLimitInfo
        {
            Unit = incoming.Unit ?? previous?.Unit,
            Limit = incoming.Limit ?? previous?.Limit,
            Used = incoming.Used ?? previous?.Used,
            RemainingPercent = incoming.RemainingPercent ?? previous?.RemainingPercent,
            ResetsAt = incoming.ResetsAt ?? previous?.ResetsAt,
        };
    }

    private void UpdateAccount(AccountStatus value)
    {
        lock (accountStatusUpdateGate)
        {
            if (IsStaleAccountStatusSnapshot(value))
            {
                return;
            }

            latestAccountStatusSnapshotRevision = Math.Max(latestAccountStatusSnapshotRevision, value.SnapshotRevision);
            // The app-server emits Checking as part of the catalog's own account/read. That
            // transient state belongs to the snapshot captured above. A later Checking event
            // (for example, account/updated during model discovery) is independent and must
            // invalidate that snapshot just like any other account update.
            if (value.State != AccountState.Checking
                || Volatile.Read(ref catalogAccountReadPendingCount) == 0)
            {
                accountStatusUpdateRevision++;
            }

            UpdateAccountCore(value);
        }
    }

    private bool UpdateAccountIfRevision(AccountStatus value, long expectedRevision)
    {
        lock (accountStatusUpdateGate)
        {
            if (accountStatusUpdateRevision != expectedRevision || IsStaleAccountStatusSnapshot(value))
            {
                return false;
            }

            latestAccountStatusSnapshotRevision = Math.Max(latestAccountStatusSnapshotRevision, value.SnapshotRevision);
            accountStatusUpdateRevision++;
            UpdateAccountCore(value);
            return true;
        }
    }

    private bool IsStaleAccountStatusSnapshot(AccountStatus value)
        => value.SnapshotRevision > 0 && value.SnapshotRevision < latestAccountStatusSnapshotRevision;

    private void UpdateAccountCore(AccountStatus value)
    {
        bool refreshWorkspaceAnnouncements;
        lock (announcementStateGate)
        {
            bool wasSuspended = announcementsSuspended;
            announcementsSuspended = value.State != AccountState.SignedIn;
            if (announcementsSuspended && (!wasSuspended || value.State is AccountState.SignedOut or AccountState.SigningIn))
            {
                InvalidateWorkspaceAnnouncements();
            }

            refreshWorkspaceAnnouncements = !announcementsSuspended && wasSuspended
                && Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval;
        }

        if (refreshWorkspaceAnnouncements)
        {
            _ = RefreshWorkspaceAnnouncementsAsync();
        }

        bool wasSignedIn = Account.IsSignedIn;
        string? previousWorkspaceId = Account.WorkspaceId;
        // The workspace name comes from the app-server and is shown in the account header.
        // Sanitize a copy once here; readers use Account.WorkspaceName as is.
        TryRestorePermissionRecovery(value);
        // Resolve account-sensitive state before publishing the new account, but defer history
        // refreshes until Account.Update has made its state and workspace ID visible.
        bool refreshOriginHistory = OnThreadApprovalAccountChanged(value);
        Account.Update(new AccountStatus
        {
            State = value.State,
            PlanType = value.PlanType,
            Message = value.Message,
            WorkspaceId = value.WorkspaceId,
            RecoveryOwnerIdentity = value.RecoveryOwnerIdentity,
            WorkspaceName = string.IsNullOrWhiteSpace(value.WorkspaceName)
                ? value.WorkspaceName
                : ToSafeHeaderText(value.WorkspaceName),
            SecuritySetupNotice = value.SecuritySetupNotice is { } notice
                ? new AccountSecuritySetupNotice
                {
                    AccountId = notice.AccountId,
                    UserId = notice.UserId,
                    Title = SafeMarkdownService.ToSafeLiteralText(notice.Title),
                    Description = SafeMarkdownService.ToSafeLiteralText(notice.Description),
                    ActionLabel = SafeMarkdownService.ToSafeLiteralText(notice.ActionLabel),
                    ActionUrl = notice.ActionUrl,
                }
                : null,
        });
        if (refreshOriginHistory)
        {
            RefreshOriginHistory();
        }
        OnPropertyChanged(nameof(CurrentWorkspaceText));
        OnPropertyChanged(nameof(ShowWorkspaceSwitcher));
        OnPropertyChanged(nameof(ShowWorkspaceSwitcherButton));
        if (!string.Equals(previousWorkspaceId, Account.WorkspaceId, StringComparison.Ordinal))
        {
            workspaces.Clear();
            SelectedWorkspace = null;
            workspaceSessionId = null;
            pendingWorkspaceLoginId = null;
            OnPropertyChanged(nameof(IsWorkspaceLoginPending));
            if (!Account.IsSignedIn)
            {
                IsWorkspacePickerOpen = false;
            }
        }
        if (!Account.IsSignedIn && !IsUsageAvailable)
        {
            if (wasSignedIn)
            {
                Interlocked.Increment(ref usageConnectionGeneration);
            }

            InvalidateUsage();
        }
        OnPropertyChanged(nameof(StatusDetailText));
        OnPropertyChanged(nameof(ShowAccountAction));
        OnPropertyChanged(nameof(AccountActionText));
        OnPropertyChanged(nameof(HasAccountSecuritySetupNotice));
        OnPropertyChanged(nameof(HasAccountSecuritySetupAction));
        OnPropertyChanged(nameof(AccountSecuritySetupTitle));
        OnPropertyChanged(nameof(AccountSecuritySetupDescription));
        OnPropertyChanged(nameof(AccountSecuritySetupActionLabel));
        OnPropertyChanged(nameof(DismissAccountSecuritySetupText));
        DismissAccountSecuritySetupCommand.RaiseCanExecuteChanged();
        OpenAccountSecuritySetupCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsUsageAvailable));
        AccountCommand.RaiseCanExecuteChanged();
        OpenWorkspacePickerCommand?.RaiseCanExecuteChanged();
        RefreshWorkspacesCommand?.RaiseCanExecuteChanged();
        SwitchWorkspaceCommand?.RaiseCanExecuteChanged();
        CancelWorkspaceLoginCommand?.RaiseCanExecuteChanged();
        ToggleUsageCommand.RaiseCanExecuteChanged();
    }

    // Disconnected is allowed so the user can send with no solution/folder open: SendAsync
    // performs a lazy interactive connect (prompting for a working directory) before sending.
    // Connecting and Degraded are excluded — Connecting is transient and Degraded requires
    // Restart. Disconnected is also gated on connecting == 0: if ConnectWithDirectoryAsync has
    // already started (and will reject a second attempt), disable Send until that attempt settles.
    private bool CanSend()
        => IsGoalPrimaryMode
            ? CanStopThreadGoal()
            : (!string.IsNullOrWhiteSpace(ComposerText) || (Status.TurnId is null && (HasPendingAttachments || HasPendingSkill)))
        && !IsRecovering
        && !WorkspaceChanging
        && !HasPermissionRecoveryHold
        && (SelectedThread is null || IsThreadJoined || IsProviderGoalRecoveryComposerText())
        && !HasComposerAdmissionReason
        && !(HasPendingSkill && (Status.State is WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        && (Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy
                or WorkerConnectionState.WaitingForApproval
            || (Status.State is WorkerConnectionState.Disconnected && Volatile.Read(ref connecting) == 0));

    private bool CanInterruptSelectedThread()
    {
        if (IsGoalPrimaryMode
            || IsRecovering
            || SelectedThread is null
            || (!IsThreadJoined && !IsProviderRejectedThread(SelectedThread.Id))
            || Status.State is not (WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
            || string.IsNullOrWhiteSpace(Status.ThreadId)
            || string.IsNullOrWhiteSpace(Status.TurnId)
            || !string.Equals(SelectedThread.Id, Status.ThreadId, StringComparison.Ordinal))
        {
            return false;
        }

        // A typed provider rejection prevents resume and keeps the selected transcript read-only.
        // If the app-server still reports an active turn on that exact thread, Interrupt remains
        // available as the recovery action even though this view did not start the turn.
        return IsProviderRejectedThread(SelectedThread.Id) || IsStatusTurnLocallyStarted();
    }

    private void RaiseCommandStates()
    {
        managedStartupSignInCommand?.RaiseCanExecuteChanged();
        managedStartupCancelCommand?.RaiseCanExecuteChanged();
        OpenWorkspacePickerCommand?.RaiseCanExecuteChanged();
        RefreshWorkspacesCommand?.RaiseCanExecuteChanged();
        SwitchWorkspaceCommand?.RaiseCanExecuteChanged();
        CancelWorkspaceLoginCommand?.RaiseCanExecuteChanged();
        ConnectCommand.RaiseCanExecuteChanged();
        RestartCommand.RaiseCanExecuteChanged();
        NewThreadCommand.RaiseCanExecuteChanged();
        LoadMoreCommand.RaiseCanExecuteChanged();
        SendCommand.RaiseCanExecuteChanged();
        SendKeyCommand.RaiseCanExecuteChanged();
        InterruptCommand.RaiseCanExecuteChanged();
        AccountCommand.RaiseCanExecuteChanged();
        ToggleUsageCommand.RaiseCanExecuteChanged();
        ApplyRemoteProfileCommand.RaiseCanExecuteChanged();
        UseLocalAppServerCommand.RaiseCanExecuteChanged();

        // A connection generation change can clear an in-flight health check.
        CheckProfileHealthCommand?.RaiseCanExecuteChanged();
        JoinThreadCommand?.RaiseCanExecuteChanged();
        OriginNewCommand?.RaiseCanExecuteChanged();
        OpenConversationTextCommand?.RaiseCanExecuteChanged();
        LoadOlderHistoryCommand?.RaiseCanExecuteChanged();
        RefreshHistoryCommand?.RaiseCanExecuteChanged();
        UseReportedPermissionsCommand?.RaiseCanExecuteChanged();
        RefreshPermissionRecoveryCommand?.RaiseCanExecuteChanged();
        DiscardPermissionRecoveryCommand?.RaiseCanExecuteChanged();
        RefreshAttachmentsCommand?.RaiseCanExecuteChanged();
        RaiseThreadReadStateCommandStates();
        RestoreQuarantinedDraftCommand?.RaiseCanExecuteChanged();
        DiscardQuarantinedDraftCommand?.RaiseCanExecuteChanged();
        NotifyThreadManagementCanExecuteChanged();
    }

    private void RaiseThreadReadStateCommandStates()
    {
        MarkSelectedThreadReadCommand?.RaiseCanExecuteChanged();
        MarkSelectedThreadUnreadCommand?.RaiseCanExecuteChanged();
    }

    // In the OOP extension process, Application.Current is null so the null-conditional
    // falls through to the inline call. RemoteUI marshals property/collection changes
    // to VS's UI thread automatically via its proxy mechanism.
    private static async Task OnUiAsync(Action action)
    {
        try
        {
            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            {
                await dispatcher.InvokeAsync(action).Task.ConfigureAwait(false);
                return;
            }

            action();
        }
        catch (Exception ex)
        {
            // These updates run inline on the StreamJsonRpc dispatch thread. A synchronous
            // throw (e.g. from a Remote UI change-notification subscriber) would unwind into
            // the dispatch loop and silently stop all further worker notifications and
            // responses — the tool window then freezes at its last rendered state.
            ExtensionDiagnostics.Write("UI state update failed", ex);
        }
    }
}

public sealed class AccountPanelViewModel : ObservableObject
{
    private AccountStatus status = new();
    private AccountSecuritySetupNotice? securitySetupNotice;
    private AccountSecuritySetupNotice? dismissedSecuritySetupNotice;

    public AccountState State => status.State;

    public string? WorkspaceId => status.WorkspaceId;

    public string? WorkspaceName => status.WorkspaceName;

    public string DisplayText => status.State switch
    {
        AccountState.SignedOut => "Not signed in",
        AccountState.SigningIn => "Signing in...",
        AccountState.SignedIn when !string.IsNullOrWhiteSpace(status.WorkspaceName) && !string.IsNullOrWhiteSpace(status.PlanType)
            => $"{status.WorkspaceName} \u00b7 {status.PlanType}",
        AccountState.SignedIn when !string.IsNullOrWhiteSpace(status.WorkspaceName) => status.WorkspaceName,
        AccountState.SignedIn when !string.IsNullOrWhiteSpace(status.PlanType) => $"Signed in \u00b7 {status.PlanType}",
        AccountState.SignedIn => "Signed in",
        AccountState.Unavailable when !string.IsNullOrWhiteSpace(status.Message) => $"Account status unavailable \u00b7 {status.Message}",
        AccountState.Unavailable => "Account status unavailable",
        _ => "Checking account...",
    };

    public bool ShowSignIn => status.State is AccountState.SignedOut or AccountState.Unavailable;

    public bool IsSignedIn => status.State == AccountState.SignedIn;

    public bool ShowAction => status.State is AccountState.SignedOut or AccountState.SignedIn or AccountState.Unavailable;

    public string ActionText => IsSignedIn ? "Sign out" : "Sign in";

    public bool HasSecuritySetupNotice
        => IsSignedIn
            && securitySetupNotice is not null
            && (!string.IsNullOrWhiteSpace(securitySetupNotice.Title)
                || !string.IsNullOrWhiteSpace(securitySetupNotice.Description))
            && !SecurityNoticesMatch(dismissedSecuritySetupNotice, securitySetupNotice);

    public bool HasSecuritySetupAction => GetSafeSecuritySetupActionUri() is not null;

    public string SecuritySetupTitle => securitySetupNotice?.Title ?? string.Empty;

    public string SecuritySetupDescription => securitySetupNotice?.Description ?? string.Empty;

    public string SecuritySetupActionLabel => securitySetupNotice?.ActionLabel ?? string.Empty;

    public string SecuritySetupDismissText => IsSignedIn
        ? LocalizedStrings.Get("Account.SecurityNotice.Dismiss")
        : string.Empty;

    internal string? SecuritySetupActionUrl => GetSafeSecuritySetupActionUri()?.AbsoluteUri;

    public void Update(AccountStatus value)
    {
        if (value.State != AccountState.Checking)
        {
            securitySetupNotice = value.SecuritySetupNotice;
        }

        status = value;
        OnPropertyChanged(nameof(WorkspaceId));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(ShowSignIn));
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(ShowAction));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(HasSecuritySetupNotice));
        OnPropertyChanged(nameof(HasSecuritySetupAction));
        OnPropertyChanged(nameof(SecuritySetupTitle));
        OnPropertyChanged(nameof(SecuritySetupDescription));
        OnPropertyChanged(nameof(SecuritySetupActionLabel));
        OnPropertyChanged(nameof(SecuritySetupDismissText));
        OnPropertyChanged(nameof(SecuritySetupActionUrl));
    }

    public bool DismissSecuritySetupNotice(bool deferNotifications = false)
    {
        if (!HasSecuritySetupNotice)
        {
            return false;
        }

        dismissedSecuritySetupNotice = new AccountSecuritySetupNotice
        {
            AccountId = securitySetupNotice!.AccountId,
            UserId = securitySetupNotice.UserId,
            Title = securitySetupNotice.Title,
            Description = securitySetupNotice.Description,
            ActionLabel = securitySetupNotice.ActionLabel,
            ActionUrl = securitySetupNotice.ActionUrl,
        };
        if (!deferNotifications)
        {
            NotifySecuritySetupNoticeDismissed();
        }

        return true;
    }

    internal void NotifySecuritySetupNoticeDismissed()
    {
        OnPropertyChanged(nameof(HasSecuritySetupNotice));
        OnPropertyChanged(nameof(HasSecuritySetupAction));
        OnPropertyChanged(nameof(SecuritySetupActionUrl));
    }

    private Uri? GetSafeSecuritySetupActionUri()
    {
        string? value = securitySetupNotice?.ActionUrl;
        if (!HasSecuritySetupNotice
            || string.IsNullOrWhiteSpace(value)
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Uri.IsWellFormedUriString(value, UriKind.Absolute)
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || !ExternalLinkOpener.IsSecureHttpsUri(uri))
        {
            return null;
        }

        return uri;
    }

    private static bool SecurityNoticesMatch(AccountSecuritySetupNotice? left, AccountSecuritySetupNotice? right)
        => left is not null && right is not null
            && string.Equals(left.AccountId, right.AccountId, StringComparison.Ordinal)
            && string.Equals(left.UserId, right.UserId, StringComparison.Ordinal)
            && string.Equals(left.Title, right.Title, StringComparison.Ordinal)
            && string.Equals(left.Description, right.Description, StringComparison.Ordinal)
            && string.Equals(left.ActionLabel, right.ActionLabel, StringComparison.Ordinal)
            && string.Equals(left.ActionUrl, right.ActionUrl, StringComparison.Ordinal);
}

// A clickable suggestion shown in the empty/welcome state. Selecting it populates the
// composer with its text (the user then presses Send). [DataContract]/[DataMember] are
// required so Remote UI replicates Text and the command into the VS-side proxy.
[DataContract]
public sealed class SuggestionChip
{
    public SuggestionChip(string text, Func<string, Task> use)
    {
        Text = text;
        UseCommand = new AsyncCommand(() => use(text));
    }

    [DataMember]
    public string Text { get; }

    [DataMember]
    public AsyncCommand UseCommand { get; }
}

[DataContract]
public sealed partial class ChatItemViewModel : ObservableObject
{
    internal const int CommandPreviewLineLimit = 3;
    internal const int CommandPreviewCharacterLimit = 4 * 1024;
    internal const int CommandBufferCharacterLimit = 2 * 1024 * 1024;

    private readonly StringBuilder? commandOutputBuffer;
    private string text = string.Empty;
    private long? startedAtMs;
    private long? completedAtMs;
    private bool isCollapsed;
    private bool usesBufferedAgentMessageDisplay;
    private int commandLineBreakCount;
    private bool commandEndsWithLineBreak;
    private int planDeltaBytes;
    private bool isPlanComplete;
    private long? contentTokenCount;

    public ChatItemViewModel(string role, string text, ConversationEventKind kind)
    {
        Role = role;
        Kind = kind;
        isCollapsed = kind == ConversationEventKind.ReasoningSummaryDelta;
        if (kind == ConversationEventKind.CommandOutputDelta)
        {
            commandOutputBuffer = new StringBuilder(Math.Min(text.Length, CommandBufferCharacterLimit));
            AppendCommandOutput(text);
        }
        else
        {
            this.text = text;
        }

        ToggleCollapseCommand = new AsyncCommand(() =>
        {
            IsCollapsed = !IsCollapsed;
            return Task.CompletedTask;
        });
    }

    internal static ChatItemViewModel CreateWindowsSandboxPanelHeader(
        WindowsSandboxTranscriptHeaderPresentationViewModel presentation)
        => new("Windows sandbox", string.Empty, ConversationEventKind.ItemCompleted)
        {
            IsWindowsSandboxPanelHeader = true,
            TranscriptHeaderPresentation = presentation,
        };

    [DataMember]
    public string Role { get; }

    [DataMember]
    public string DisplayRole => IsProposedPlan ? "Proposed plan" : Role;

    [DataMember]
    public bool IsWindowsSandboxPanelHeader { get; private set; }

    [DataMember(EmitDefaultValue = false)]
    public WindowsSandboxTranscriptHeaderPresentationViewModel? TranscriptHeaderPresentation { get; private set; }

    public ConversationEventKind Kind { get; }

    public string? ItemId { get; set; }

    [DataMember]
    public string? ThreadId { get; set; }

    [DataMember]
    public string? TurnId { get; set; }

    [DataMember]
    public string? StatePartitionFingerprint { get; set; }

    [DataMember]
    public long OwnerGeneration { get; set; }

    [DataMember]
    public long ConnectionGeneration { get; set; }

    [DataMember]
    public string TimingText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasTiming));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool HasTiming => TimingText.Length > 0;

    [DataMember]
    public string ContentTokenCountText => contentTokenCount is long count
        ? LocalizedStrings.Format("Diagnostics.ContentTokenCount", count)
        : string.Empty;

    [DataMember]
    public bool HasContentTokenCount => contentTokenCount.HasValue;

    internal void ApplyContentTokenCount(long? value)
    {
        if (value is >= 0 && contentTokenCount != value)
        {
            contentTokenCount = value;
            OnPropertyChanged(nameof(ContentTokenCountText));
            OnPropertyChanged(nameof(HasContentTokenCount));
        }
    }

    // Either time may be missing, and a later event never erases one already known.
    internal void ApplyTiming(long? started, long? completed)
    {
        startedAtMs = started ?? startedAtMs;
        completedAtMs = completed ?? completedAtMs;
        TimingText = FormatTiming(startedAtMs, completedAtMs);
    }

    internal static string FormatTiming(long? started, long? completed)
    {
        var parts = new List<string>();
        if (FormatTime(started) is { } startedText)
        {
            parts.Add($"Started {startedText}");
        }

        if (FormatTime(completed) is { } completedText)
        {
            parts.Add($"Completed {completedText}");
        }

        if (started is long from && completed is long to && parts.Count == 2 && to >= from)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{(to - from) / 1000d:0.#}s"));
        }

        return string.Join(" · ", parts);
    }

    private static string? FormatTime(long? unixMilliseconds)
    {
        if (unixMilliseconds is not long value)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal string? HistoryKey { get; set; }

    internal AgentMessageDisplayDecision? AgentDisplayDecision { get; set; }

    internal MessageFileEnvironment? FileEnvironment { get; set; }

    internal bool UsesBufferedAgentMessageDisplay
    {
        get => usesBufferedAgentMessageDisplay;
        set
        {
            if (usesBufferedAgentMessageDisplay != value)
            {
                usesBufferedAgentMessageDisplay = value;
                OnPropertyChanged(nameof(TruncationNotice));
            }
        }
    }

    internal bool IsHistoryCompleted
    {
        get;
        set;
    }

    [DataMember]
    public string Text
    {
        get => text;
        set => SetProperty(ref text, value);
    }

    [DataMember]
    public bool IsRetryingTurnError { get; set; }

    [DataMember]
    public bool IsDeliveryUnknown
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string DeliveryStatusText => IsDeliveryUnknown
        ? "Delivery is unknown. This message was not retried; review it before sending again."
        : string.Empty;

    internal void MarkDeliveryUnknown()
    {
        if (IsDeliveryUnknown)
        {
            return;
        }

        IsDeliveryUnknown = true;
        OnPropertyChanged(nameof(DeliveryStatusText));
    }

    [DataMember]
    public bool IsTruncated
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                RefreshCommandOutputPresentation();
                OnPropertyChanged(nameof(TruncationNotice));
            }
        }
    }

    public string? OverflowFile
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(TruncationNotice));
            }
        }
    }

    [DataMember]
    public bool IsCollapsed
    {
        get => isCollapsed;
        set
        {
            if (SetProperty(ref isCollapsed, value))
                OnPropertyChanged(nameof(CollapseButtonText));
        }
    }

    [DataMember]
    public string CollapseButtonText => isCollapsed ? "▶ Reasoning" : "▼ Reasoning";

    [DataMember]
    public bool IsCommandOutputExpanded
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                RefreshCommandOutputPresentation();
            }
        }
    }

    [DataMember]
    public bool IsCommandOutputCollapsible
        => IsCommandItem
            && (BufferedCommandLineCount > CommandPreviewLineLimit
                || BufferedCommandCharacterCount > CommandPreviewCharacterLimit
                || IsTruncated);

    [DataMember]
    public string CommandOutputExpansionLabel
    {
        get
        {
            if (IsCommandOutputExpanded)
            {
                return IsTruncated ? "Hide buffered command output (truncated)" : "Hide command output";
            }

            if (IsTruncated)
            {
                return "Show buffered command output (truncated)";
            }

            int hiddenLineCount = Math.Max(0, BufferedCommandLineCount - CommandPreviewLineLimit);
            return hiddenLineCount switch
            {
                0 => "Show remaining buffered command output",
                1 => "Show 1 more line",
                _ => $"Show {hiddenLineCount.ToString(CultureInfo.InvariantCulture)} more lines",
            };
        }
    }

    [DataMember]
    public string CommandOutputAutomationName
        => IsCommandOutputExpanded ? "Collapse command output" : "Expand command output";

    [DataMember]
    public string CommandOutputAutomationHelpText => CommandOutputExpansionLabel;

    [DataMember]
    public string TruncationNotice
        => !IsTruncated
            ? string.Empty
            : UsesBufferedAgentMessageDisplay
                ? "The response exceeded the display size limit and was shortened."
            : IsCommandItem && string.IsNullOrEmpty(OverflowFile)
            ? "Command output was truncated to the buffered limit."
            : "Output truncated; additional output is stored in a temporary file.";

    // Computed kind helpers — used by XAML DataTriggers (bool avoids enum reference in remote XAML).
    [DataMember]
    public bool IsReasoningItem => Kind == ConversationEventKind.ReasoningSummaryDelta;
    [DataMember]
    public bool IsCommandItem => Kind == ConversationEventKind.CommandOutputDelta;
    [DataMember]
    public bool IsDiffItem => Kind == ConversationEventKind.DiffUpdated;
    [DataMember]
    public bool IsPlanItem => Kind == ConversationEventKind.PlanUpdated;

    [DataMember]
    public bool UsesBlockRendering => Kind is ConversationEventKind.AgentMessageDelta or ConversationEventKind.ReasoningSummaryDelta
        || IsProposedPlan;

    // A plan item's proposed plan is Markdown, rendered like an agent message. Structured
    // turn/plan/updated steps keep their own step list.
    [DataMember]
    public bool IsProposedPlan
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(UsesBlockRendering));
                OnPropertyChanged(nameof(DisplayRole));
                OnPropertyChanged(nameof(ShowPlanDeltaText));
            }
        }
    }

    [DataMember]
    public ObservableCollection<ChatBlockViewModel> Blocks { get; } = [];

    [DataMember]
    public ObservableCollection<string> PlanSteps { get; } = [];

    [DataMember]
    public ObservableCollection<PlanStepPresentationViewModel> StructuredPlanSteps { get; } = [];

    [DataMember]
    public bool HasStructuredPlanSteps => StructuredPlanSteps.Count > 0;

    [DataMember]
    public string PlanDeltaText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasPlanDeltaText));
                OnPropertyChanged(nameof(ShowPlanDeltaText));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool HasPlanDeltaText => !string.IsNullOrEmpty(PlanDeltaText);

    [DataMember]
    public bool ShowPlanDeltaText => HasPlanDeltaText && !IsProposedPlan;

    [DataMember]
    public bool PlanWasTruncated
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsPlanComplete
    {
        get => isPlanComplete;
        private set => SetProperty(ref isPlanComplete, value);
    }

    [DataMember]
    public ObservableCollection<ArtifactPartPresentationViewModel> ArtifactParts { get; } = [];

    [DataMember]
    public AsyncCommand ToggleCollapseCommand { get; }

    internal int BufferedCommandCharacterCount => commandOutputBuffer?.Length ?? 0;

    internal int BufferedCommandLineCount
        => BufferedCommandCharacterCount == 0
            ? 0
            : commandLineBreakCount + (commandEndsWithLineBreak ? 0 : 1);

    internal int AppendCommandOutput(string value)
    {
        if (!IsCommandItem || string.IsNullOrEmpty(value))
        {
            return 0;
        }

        StringBuilder buffer = commandOutputBuffer!;
        int remaining = Math.Max(0, CommandBufferCharacterLimit - buffer.Length);
        int acceptedLength = Math.Min(remaining, value.Length);
        int startIndex = buffer.Length;
        if (acceptedLength > 0)
        {
            buffer.Append(value.AsSpan(0, acceptedLength));
            UpdateCommandLineState(startIndex);
        }

        if (acceptedLength < value.Length)
        {
            IsTruncated = true;
        }

        RefreshCommandOutputPresentation();
        return Encoding.UTF8.GetByteCount(value.AsSpan(0, acceptedLength));
    }

    private void UpdateCommandLineState(int startIndex)
    {
        StringBuilder buffer = commandOutputBuffer!;
        for (int index = startIndex; index < buffer.Length; index++)
        {
            char current = buffer[index];
            if (current == '\r')
            {
                commandLineBreakCount++;
                commandEndsWithLineBreak = true;
            }
            else if (current == '\n')
            {
                if (index == 0 || buffer[index - 1] != '\r')
                {
                    commandLineBreakCount++;
                }

                commandEndsWithLineBreak = true;
            }
            else
            {
                commandEndsWithLineBreak = false;
            }
        }
    }

    private void RefreshCommandOutputPresentation()
    {
        if (!IsCommandItem)
        {
            return;
        }

        string projectedText = IsCommandOutputCollapsible && !IsCommandOutputExpanded
            ? CreateCommandPreview()
            : commandOutputBuffer!.ToString();
        SetProperty(ref text, projectedText, nameof(Text));
        OnPropertyChanged(nameof(IsCommandOutputCollapsible));
        OnPropertyChanged(nameof(CommandOutputExpansionLabel));
        OnPropertyChanged(nameof(CommandOutputAutomationName));
        OnPropertyChanged(nameof(CommandOutputAutomationHelpText));
    }

    private string CreateCommandPreview()
    {
        StringBuilder buffer = commandOutputBuffer!;
        int previewLength = Math.Min(buffer.Length, CommandPreviewCharacterLimit);
        int lineBreakCount = 0;
        for (int index = 0; index < previewLength; index++)
        {
            char current = buffer[index];
            bool isLineBreak = current == '\r'
                || (current == '\n' && (index == 0 || buffer[index - 1] != '\r'));
            if (!isLineBreak)
            {
                continue;
            }

            lineBreakCount++;
            if (lineBreakCount == CommandPreviewLineLimit)
            {
                previewLength = index;
                break;
            }
        }

        // Do not split a CRLF pair when the character limit lands between its two characters.
        if (previewLength > 0
            && previewLength < buffer.Length
            && buffer[previewLength - 1] == '\r'
            && buffer[previewLength] == '\n')
        {
            previewLength--;
        }

        return buffer.ToString(0, previewLength);
    }

    public void UpdatePlanSteps(IReadOnlyList<string> steps)
    {
        PlanSteps.Clear();
        foreach (string step in steps)
            PlanSteps.Add("• " + step);
    }

    internal void AppendPlanDelta(string text, int maximumUtf8Bytes, SafeMarkdownService markdown)
    {
        if (isPlanComplete || string.IsNullOrEmpty(text))
        {
            return;
        }

        int remaining = Math.Max(0, maximumUtf8Bytes - planDeltaBytes);
        if (remaining == 0)
        {
            PlanWasTruncated = true;
            return;
        }

        int appendLength = 0;
        int appendBytes = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (appendBytes + rune.Utf8SequenceLength > remaining)
            {
                break;
            }

            appendBytes += rune.Utf8SequenceLength;
            appendLength += rune.Utf16SequenceLength;
        }

        if (appendLength < text.Length)
        {
            PlanWasTruncated = true;
        }

        if (appendLength > 0)
        {
            planDeltaBytes += appendBytes;
            PlanDeltaText = string.Concat(PlanDeltaText, text.AsSpan(0, appendLength));
            IsProposedPlan = true;
            UpdateBlocks(markdown.ToBlocks(PlanDeltaText));
        }
    }

    internal void SetPlanSnapshot(
        TurnPlanSnapshot snapshot,
        SafeMarkdownService markdown,
        bool wasTruncated = false,
        string? finalText = null)
    {
        // A completed plan item carries its authoritative content as text, not steps; keep the
        // structured steps already shown from turn/plan/updated instead of erasing them.
        bool keepSteps = snapshot.IsComplete && snapshot.Steps.Count == 0 && StructuredPlanSteps.Count > 0;
        if (!keepSteps)
        {
            PlanSteps.Clear();
            StructuredPlanSteps.Clear();
            foreach (PlanStepInfo step in snapshot.Steps.Take(200))
            {
                PlanSteps.Add("• " + markdown.ToSafeText(step.Text).Trim());
                StructuredPlanSteps.Add(new PlanStepPresentationViewModel(step, markdown));
            }

            OnPropertyChanged(nameof(HasStructuredPlanSteps));
        }

        string? completedText = snapshot.IsComplete ? finalText ?? snapshot.Explanation : null;
        PlanDeltaText = string.IsNullOrWhiteSpace(completedText) ? string.Empty : markdown.ToSafeText(completedText).Trim();
        planDeltaBytes = Encoding.UTF8.GetByteCount(PlanDeltaText);
        // A completed plan item (live or from history) carries only its proposed plan text.
        IsProposedPlan = HasPlanDeltaText && !HasStructuredPlanSteps;
        UpdateBlocks(IsProposedPlan ? markdown.ToBlocks(completedText!) : []);
        IsPlanComplete = snapshot.IsComplete;
        PlanWasTruncated = wasTruncated || (!keepSteps && snapshot.Steps.Count > 200);
    }

    internal void ReplaceArtifactParts(IReadOnlyList<ArtifactPartPresentationViewModel> parts)
    {
        ArtifactParts.Clear();
        foreach (ArtifactPartPresentationViewModel part in parts.Take(50))
        {
            ArtifactParts.Add(part);
        }
    }

    public void UpdateBlocks(IReadOnlyList<ChatBlockViewModel> blocks)
    {
        int sharedCount = Math.Min(Blocks.Count, blocks.Count);
        for (int index = 0; index < sharedCount; index++)
        {
            Blocks[index].CopyFrom(blocks[index]);
        }

        while (Blocks.Count > blocks.Count)
        {
            Blocks.RemoveAt(Blocks.Count - 1);
        }

        for (int index = Blocks.Count; index < blocks.Count; index++)
        {
            Blocks.Add(blocks[index]);
        }
    }

    // Matches a JSON string property: "fieldName":"value" (handles \" and \\ escapes inside value).
    private static readonly Regex[] StepFieldPatterns = [TitlePattern(), DescriptionPattern(), TextFieldPattern()];

    public static IReadOnlyList<string> ParsePlanSteps(string? payloadJson)
    {
        if (string.IsNullOrEmpty(payloadJson))
            return [];

        foreach (Regex pattern in StepFieldPatterns)
        {
            MatchCollection matches = pattern.Matches(payloadJson);
            if (matches.Count > 0)
            {
                var result = new List<string>(matches.Count);
                foreach (Match m in matches)
                    result.Add(m.Groups[1].Value);
                return result;
            }
        }
        return [];
    }

    [GeneratedRegex(@"""title""\s*:\s*""((?:[^\\""]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex TitlePattern();

    [GeneratedRegex(@"""description""\s*:\s*""((?:[^\\""]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionPattern();

    [GeneratedRegex(@"""text""\s*:\s*""((?:[^\\""]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex TextFieldPattern();
}

[DataContract]
public sealed partial class ChatBlockViewModel : ObservableObject
{
    private string text = string.Empty;
    private string code = string.Empty;
    private string language = string.Empty;

    [DataMember]
    public string Text
    {
        get => text;
        set => SetProperty(ref text, value);
    }

    [DataMember]
    public string Code
    {
        get => code;
        set => SetProperty(ref code, value);
    }

    [DataMember]
    public string Language
    {
        get => language;
        set
        {
            if (SetProperty(ref language, value))
            {
                OnPropertyChanged(nameof(CodeBlockAutomationName));
            }
        }
    }

    [DataMember]
    public bool IsParagraph
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsHeading
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsCodeBlock
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(CodeBlockAutomationName));
            }
        }
    }

    [DataMember]
    public bool IsListItem
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    // Precomputed indent flags (Remote UI cannot use value converters, so the XAML maps each
    // flag to a fixed Margin via DataTriggers). Depth 2 gets one extra indent step; depth 3 and
    // beyond are capped at a second step so pathological nesting can't push text off-panel.
    [DataMember]
    public bool IsNestedListItem
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsDeeplyNestedListItem
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsSeparator
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsH1
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsH2
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool IsH3
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    [DataMember]
    public string CodeBlockAutomationName
        => string.IsNullOrWhiteSpace(Language) ? "Code block" : $"Code block: {Language}";

    public static ChatBlockViewModel Paragraph(string text) => new()
    {
        Text = text,
        IsParagraph = true,
    };

    public static ChatBlockViewModel Heading(string text, int level) => new()
    {
        Text = text,
        IsHeading = true,
        IsH1 = level <= 1,
        IsH2 = level == 2,
        IsH3 = level >= 3,
    };

    public static ChatBlockViewModel CodeBlock(string code, string language) => new()
    {
        Code = code,
        Language = language,
        IsCodeBlock = true,
    };

    public static ChatBlockViewModel ListItem(string text) => ListItem(text, "•", 1);

    public static ChatBlockViewModel ListItem(string text, string marker, int depth) => new()
    {
        Text = string.IsNullOrEmpty(marker) ? text : string.Concat(marker, " ", text),
        IsListItem = true,
        IsNestedListItem = depth == 2,
        IsDeeplyNestedListItem = depth >= 3,
    };

    public static ChatBlockViewModel Separator() => new()
    {
        IsSeparator = true,
    };

    public void CopyFrom(ChatBlockViewModel other)
    {
        Text = other.Text;
        Code = other.Code;
        Language = other.Language;
        IsParagraph = other.IsParagraph;
        IsHeading = other.IsHeading;
        IsCodeBlock = other.IsCodeBlock;
        IsListItem = other.IsListItem;
        IsNestedListItem = other.IsNestedListItem;
        IsDeeplyNestedListItem = other.IsDeeplyNestedListItem;
        IsSeparator = other.IsSeparator;
        IsH1 = other.IsH1;
        IsH2 = other.IsH2;
        IsH3 = other.IsH3;
        Actions.Clear();
        foreach (MarkdownActionViewModel action in other.Actions)
        {
            Actions.Add(action);
        }
    }
}

[DataContract]
public sealed class ApprovalViewModel : ObservableObject, IDisposable
{
    private readonly Func<string, ApprovalDecision, string?, Task> resolver;
    private ITimer? deadlineTimer;
    private const int DeadlinePending = 0;
    private const int DeadlineWarning = 1;
    private const int DeadlineStopped = 2;
    private int deadlineState;
    private int resolving;

    internal (string Thread, string Turn, string Item)? GroupKey { get; }

    [DataMember]
    public bool IsAdditionalApproval { get; }

    [DataMember]
    public bool ShowTitle => IsHumanCommand || IsAdditionalApproval;

    [DataMember]
    public bool IsDeadlineWarning => Volatile.Read(ref deadlineState) == DeadlineWarning;

    public ApprovalViewModel(
        ApprovalRequest request,
        Func<string, ApprovalDecision, string?, Task> resolver,
        SafeMarkdownService markdown,
        TimeProvider? timeProvider = null)
    {
        this.resolver = resolver;
        TimeProvider clock = timeProvider ?? TimeProvider.System;
        RequestId = request.RequestId;
        IsHumanCommand = request.IsHumanCommand;
        IsAdditionalApproval = request.IsAdditionalApproval;
        GroupKey = request.Method == "item/commandExecution/requestApproval" && !string.IsNullOrWhiteSpace(request.ItemId)
            ? (request.ThreadId, request.TurnId, request.ItemId)
            : null;
        if (request.ExpiresAtUtc is DateTimeOffset expires)
        {
            TimeSpan untilWarning = expires - clock.GetUtcNow() - TimeSpan.FromMinutes(1);
            if (untilWarning <= TimeSpan.Zero)
            {
                deadlineState = DeadlineWarning;
            }
            else
            {
                deadlineTimer = clock.CreateTimer(_ =>
                {
                    // Stopping is terminal, even if disposal races an in-flight notification.
                    if (Interlocked.CompareExchange(ref deadlineState, DeadlineWarning, DeadlinePending) == DeadlinePending)
                    {
                        OnPropertyChanged(nameof(IsDeadlineWarning));
                    }
                    Interlocked.Exchange(ref deadlineTimer, null)?.Dispose();
                }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                deadlineTimer.Change(untilWarning, Timeout.InfiniteTimeSpan);
            }
        }
        bool isJapanese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
        Title = request.IsAdditionalApproval
            ? isJapanese ? "追加の承認が必要です" : "Additional approval required"
            : request.IsHumanCommand
                ? isJapanese ? "組織ポリシーによる承認が必要です" : "Approval required by your organization"
                : string.Empty;
        ApproveLabel = request.IsHumanCommand ? (isJapanese ? "承認" : "Approve") : "Accept";
        DeclineLabel = request.IsHumanCommand ? (isJapanese ? "拒否" : "Decline") : "Decline";
        CancelLabel = request.IsHumanCommand ? (isJapanese ? "キャンセル" : "Cancel") : "Cancel";
        // App-server strings are untrusted; sanitize them before they reach Remote UI.
        DisplayText = markdown.ToSafeText(request.DisplayText).Trim();
        Reason = request.Reason is null ? null : markdown.ToSafeText(request.Reason).Trim();
        Risk = request.Risk;
        IsPolicyBlocked = request.IsPolicyBlocked;
        PolicyBlockReason = request.PolicyBlockReason;

        ShowAccept = request.AvailableDecisions.Contains(ApprovalDecision.Accept);
        ShowAcceptForTurn = request.AvailableDecisions.Contains(ApprovalDecision.AcceptForTurn);
        ShowAcceptForThread = request.AvailableDecisions.Contains(ApprovalDecision.AcceptForThread);
        ShowAcceptForSession = request.AvailableDecisions.Contains(ApprovalDecision.AcceptForSession);
        ShowDecline = request.AvailableDecisions.Contains(ApprovalDecision.Decline);
        ShowCancel = request.AvailableDecisions.Contains(ApprovalDecision.Cancel);
        Choices = new ObservableCollection<ApprovalChoiceViewModel>(request.Choices.Select(choice =>
            new ApprovalChoiceViewModel(choice, markdown, choiceId => ResolveOnceAsync(ApprovalDecision.Accept, choiceId), () => CanResolve)));
        HasExactChoices = Choices.Count > 0;

        if (request.Risk == ApprovalRiskCategory.Network)
        {
            IsNetworkApproval = true;
            // RiskKey format: "network:host:port"
            string[] parts = request.RiskKey.Split(':');
            NetworkHost = parts.Length > 1 ? parts[1] : null;
            NetworkPort = parts.Length > 2 ? parts[2] : null;
        }

        AcceptCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.Accept, null), () => CanResolve && !HasExactChoices);
        AcceptForTurnCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.AcceptForTurn, null), () => CanResolve && !HasExactChoices);
        AcceptForThreadCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.AcceptForThread, null), () => CanResolve && !HasExactChoices);
        AcceptForSessionCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.AcceptForSession, null), () => CanResolve && !HasExactChoices);
        DeclineCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.Decline, null), () => CanResolve && !HasExactChoices);
        CancelCommand = new AsyncCommand(() => ResolveOnceAsync(ApprovalDecision.Cancel, null), () => CanResolve && !HasExactChoices);
    }

    public string RequestId { get; }

    [DataMember]
    public bool IsHumanCommand { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string ApproveLabel { get; }

    [DataMember]
    public string DeclineLabel { get; }

    [DataMember]
    public string CancelLabel { get; }

    [DataMember]
    public string DisplayText { get; }

    [DataMember]
    public string? Reason { get; }

    [DataMember]
    public ApprovalRiskCategory Risk { get; }

    [DataMember]
    public bool IsPolicyBlocked { get; }

    [DataMember]
    public string? PolicyBlockReason { get; }

    [DataMember]
    public bool ShowAccept { get; }

    [DataMember]
    public bool ShowAcceptForSession { get; }

    [DataMember]
    public bool ShowAcceptForTurn { get; }

    [DataMember]
    public bool ShowAcceptForThread { get; }

    [DataMember]
    public bool ShowDecline { get; }

    [DataMember]
    public bool ShowCancel { get; }

    [DataMember]
    public bool IsNetworkApproval { get; }

    [DataMember]
    public string? NetworkHost { get; }

    [DataMember]
    public string? NetworkPort { get; }

    [DataMember]
    public ObservableCollection<ApprovalChoiceViewModel> Choices { get; }

    [DataMember]
    public bool HasExactChoices { get; }

    [DataMember]
    public bool ShowLegacyDecisions => !HasExactChoices;

    public bool IsResolved
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                foreach (ApprovalChoiceViewModel choice in Choices)
                {
                    choice.NotifyCanExecuteChanged();
                }

                AcceptCommand.RaiseCanExecuteChanged();
                AcceptForTurnCommand.RaiseCanExecuteChanged();
                AcceptForThreadCommand.RaiseCanExecuteChanged();
                AcceptForSessionCommand.RaiseCanExecuteChanged();
                DeclineCommand.RaiseCanExecuteChanged();
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanResolve => !IsResolved && !IsPolicyBlocked;

    [DataMember]
    public AsyncCommand AcceptCommand { get; }

    [DataMember]
    public AsyncCommand AcceptForSessionCommand { get; }

    [DataMember]
    public AsyncCommand AcceptForTurnCommand { get; }

    [DataMember]
    public AsyncCommand AcceptForThreadCommand { get; }

    [DataMember]
    public AsyncCommand DeclineCommand { get; }

    [DataMember]
    public AsyncCommand CancelCommand { get; }

    public void MarkResolved()
    {
        Dispose();
        IsResolved = true;
    }

    internal void RestorePendingAfterRejectedResolve()
    {
        Interlocked.Exchange(ref resolving, 0);
        IsResolved = false;
    }

    public void Dispose()
    {
        int previous = Interlocked.Exchange(ref deadlineState, DeadlineStopped);
        Interlocked.Exchange(ref deadlineTimer, null)?.Dispose();
        if (previous == DeadlineWarning)
        {
            OnPropertyChanged(nameof(IsDeadlineWarning));
        }
        GC.SuppressFinalize(this);
    }

    internal Task ResolveChoiceAsync(string choiceId)
        => ResolveOnceAsync(ApprovalDecision.Accept, choiceId);

    private async Task ResolveOnceAsync(ApprovalDecision decision, string? choiceId)
    {
        if (Interlocked.Exchange(ref resolving, 1) != 0 || !CanResolve)
        {
            return;
        }

        // Keep the expiry timer alive until the Worker confirms delivery. A rejected response
        // can then restore this card to its pending state without losing the deadline.
        IsResolved = true;
        await resolver(RequestId, decision, choiceId).ConfigureAwait(false);
    }
}

// An interactive choice prompt (request_user_input) surfaced as a card with one radio group per
// question and a Submit button. [DataContract]/[DataMember] are required so Remote UI replicates
// the questions, options, and command into the VS-side proxy.
[DataContract]
public sealed class UserInputViewModel : ObservableObject
{
    private readonly Func<string, IReadOnlyDictionary<string, UserInputAnswer>, UserInputAction, Task> resolver;
    private int resolving;
    private string? validationText;
    private int currentIndex;

    public UserInputViewModel(
        UserInputRequest request,
        Func<string, IReadOnlyDictionary<string, UserInputAnswer>, UserInputAction, Task> resolver,
        SafeMarkdownService markdown,
        string? threadId = null,
        long? connectionGeneration = null)
    {
        this.resolver = resolver;
        RequestId = request.RequestId;
        ThreadId = threadId ?? request.ThreadId;
        ConnectionGeneration = connectionGeneration;
        IsBlocking = request.IsBlocking;
        Questions = new ObservableCollection<UserInputQuestionViewModel>(
            request.Questions.Select(question => new UserInputQuestionViewModel(question, markdown)));
        foreach (UserInputQuestionViewModel question in Questions)
        {
            question.PropertyChanged += OnQuestionChanged;
            foreach (UserInputOptionViewModel option in question.Options)
            {
                option.PropertyChanged += OnQuestionChanged;
            }
        }
        CurrentQuestions = Questions.Count == 0 ? [] : [Questions[0]];
        SubmitCommand = new AsyncCommand(SubmitOnceAsync, () => CanSubmit);
        CancelCommand = new AsyncCommand(CancelOnceAsync, () => !IsResolved);
        BackCommand = new AsyncCommand(() => MoveToAsync(currentIndex - 1), () => !IsResolved && currentIndex > 0);
        NextCommand = new AsyncCommand(() => MoveToAsync(currentIndex + 1), () => CanGoNext);
    }

    public string RequestId { get; }

    internal string ThreadId { get; set; }

    internal long? ConnectionGeneration { get; }

    // True when synthesized from a detected prose choice (no pending server request); drives
    // ChatViewModel's "send the picked option as the next turn" resolution path.
    public bool IsSynthetic { get; init; }

    internal string? SourceAgentMessageThreadId { get; init; }

    internal string? SourceAgentMessageTurnId { get; init; }

    internal string? SourceAgentMessageItemId { get; init; }

    [DataMember]
    public bool IsBlocking { get; }

    [DataMember]
    public ObservableCollection<UserInputQuestionViewModel> Questions { get; }

    // Questions are answered one at a time; only the current one is rendered so a long request
    // never pushes its actions out of the bounded card surface. All answers still go back in a
    // single response, as the protocol requires.
    [DataMember]
    public ObservableCollection<UserInputQuestionViewModel> CurrentQuestions { get; }

    [DataMember]
    public bool IsMultiStep => Questions.Count > 1;

    [DataMember]
    public string StepText => $"Question {currentIndex + 1} of {Questions.Count}";

    [DataMember]
    public bool IsLastStep => currentIndex >= Questions.Count - 1;

    [DataMember]
    public bool ShowNext => !IsLastStep;

    public int CurrentIndex => currentIndex;

    [DataMember]
    public AsyncCommand SubmitCommand { get; }

    [DataMember]
    public AsyncCommand CancelCommand { get; }

    [DataMember]
    public AsyncCommand BackCommand { get; }

    [DataMember]
    public AsyncCommand NextCommand { get; }

    public bool CanGoNext => !IsResolved && !IsLastStep && (!IsBlocking || Questions[currentIndex].CreateAnswer() is not null);

    [DataMember]
    public string? ValidationText
    {
        get => validationText ?? (IsBlocking && IsLastStep && !CanSubmit ? "Answer each question before submitting." : null);
        private set => SetProperty(ref validationText, value);
    }

    [DataMember]
    public bool IsResolved
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RaiseStepCommandStates();
            }
        }
    }

    public bool CanSubmit => !IsResolved && (!IsBlocking || Questions.All(question => question.CreateAnswer() is not null));

    public void MarkResolved() => IsResolved = true;

    internal void RestorePendingAfterRejectedResolve()
    {
        if (!IsResolved)
        {
            return;
        }

        Interlocked.Exchange(ref resolving, 0);
        IsResolved = false;
    }

    private async Task SubmitOnceAsync()
    {
        // Validate before claiming the resolve slot so a rejected submit leaves Submit/Cancel usable.
        if (!CanSubmit)
        {
            ValidationText = "Answer each question before submitting.";
            return;
        }

        if (Interlocked.Exchange(ref resolving, 1) != 0)
        {
            return;
        }

        IsResolved = true;
        var answers = new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal);
        foreach (UserInputQuestionViewModel question in Questions)
        {
            if (question.CreateAnswer() is { } answer)
            {
                answers[question.Id] = answer;
            }
        }

        ValidationText = null;
        await resolver(RequestId, answers, UserInputAction.Submit).ConfigureAwait(false);
    }

    private async Task CancelOnceAsync()
    {
        if (Interlocked.Exchange(ref resolving, 1) != 0 || IsResolved)
        {
            return;
        }

        IsResolved = true;
        await resolver(RequestId, new Dictionary<string, UserInputAnswer>(StringComparer.Ordinal), UserInputAction.Cancel).ConfigureAwait(false);
    }

    private Task MoveToAsync(int index)
    {
        if (IsResolved || index < 0 || index >= Questions.Count || index == currentIndex)
        {
            return Task.CompletedTask;
        }

        if (index > currentIndex && !CanGoNext)
        {
            ValidationText = "Answer this question before continuing.";
            return Task.CompletedTask;
        }

        currentIndex = index;
        CurrentQuestions[0] = Questions[index];
        validationText = null;
        OnPropertyChanged(nameof(ValidationText));
        OnPropertyChanged(nameof(StepText));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(ShowNext));
        RaiseStepCommandStates();
        return Task.CompletedTask;
    }

    private void RaiseStepCommandStates()
    {
        SubmitCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        BackCommand.RaiseCanExecuteChanged();
        NextCommand.RaiseCanExecuteChanged();
    }

    private void OnQuestionChanged(object? sender, PropertyChangedEventArgs args)
    {
        RaiseStepCommandStates();
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(ValidationText));
    }
}

[DataContract]
public sealed class UserInputQuestionViewModel : ObservableObject
{
    public UserInputQuestionViewModel(UserInputQuestion question, SafeMarkdownService markdown)
    {
        Id = question.Id;
        Header = markdown.ToSafeText(question.Header).Trim();
        SafeMarkdownRenderResult rendered = markdown.ToSafeTextAndBlocks(question.Question);
        Question = rendered.Text.Trim();
        QuestionBlocks = rendered.Blocks;
        IsOther = question.IsOther;
        Options = new ObservableCollection<UserInputOptionViewModel>(
            question.Options.Select(option => new UserInputOptionViewModel(option, markdown, OnOptionSelected)));
    }

    // Not a DataMember: used only to key the answer sent back to the app-server.
    public string Id { get; }

    [DataMember]
    public string Header { get; }

    [DataMember]
    public string Question { get; }

    [DataMember]
    public IReadOnlyList<ChatBlockViewModel> QuestionBlocks { get; }

    [DataMember]
    public bool HasQuestion => Question.Length > 0;

    [DataMember]
    public bool IsOther { get; }

    [DataMember]
    public bool HasOptions => Options.Count > 0;

    [DataMember]
    public bool IsFreeText => Options.Count == 0;

    [DataMember]
    public ObservableCollection<UserInputOptionViewModel> Options { get; }

    [DataMember]
    public bool IsOtherSelected
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value) && value)
            {
                foreach (UserInputOptionViewModel option in Options)
                {
                    option.SetSelectedSilently(false);
                }
            }
        }
    }

    [DataMember]
    public string FreeText
    {
        get => field;
        set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public string OtherText
    {
        get => field;
        set => SetProperty(ref field, value);
    } = string.Empty;

    public UserInputAnswer? CreateAnswer()
    {
        if (!HasOptions)
        {
            return string.IsNullOrWhiteSpace(FreeText)
                ? null
                : new UserInputAnswer { Kind = UserInputAnswerKind.FreeText, Text = FreeText };
        }

        if (IsOtherSelected)
        {
            return string.IsNullOrWhiteSpace(OtherText)
                ? null
                : new UserInputAnswer { Kind = UserInputAnswerKind.Other, Text = OtherText };
        }

        string[] optionIds = Options.Where(option => option.IsSelected).Select(option => option.OptionId).ToArray();
        return optionIds.Length == 0
            ? null
            : new UserInputAnswer { Kind = UserInputAnswerKind.SelectedOptions, OptionIds = optionIds };
    }

    // Single-select: selecting one option clears the rest of this question's group.
    private void OnOptionSelected(UserInputOptionViewModel selected)
    {
        foreach (UserInputOptionViewModel option in Options)
        {
            if (!ReferenceEquals(option, selected))
                option.SetSelectedSilently(false);
        }

        IsOtherSelected = false;
    }
}

[DataContract]
public sealed class UserInputOptionViewModel : ObservableObject
{
    private readonly Action<UserInputOptionViewModel> onSelected;
    private bool isSelected;

    public UserInputOptionViewModel(UserInputOption option, SafeMarkdownService markdown, Action<UserInputOptionViewModel> onSelected)
    {
        this.onSelected = onSelected;
        // Opaque option IDs remain inside the Extension and are never rendered in Remote UI.
        OptionId = string.IsNullOrEmpty(option.OptionId) ? option.Label : option.OptionId;
        DisplayLabel = markdown.ToSafeText(option.Label).Trim();
        SafeMarkdownRenderResult rendered = markdown.ToSafeTextAndBlocks(option.Description);
        Description = rendered.Text.Trim();
        DescriptionBlocks = rendered.Blocks;
    }

    public string OptionId { get; }

    [DataMember]
    public string DisplayLabel { get; }

    [DataMember]
    public string Description { get; }

    [DataMember]
    public IReadOnlyList<ChatBlockViewModel> DescriptionBlocks { get; }

    [DataMember]
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (SetProperty(ref isSelected, value) && value)
                onSelected(this);
        }
    }

    internal void SetSelectedSilently(bool value) => SetProperty(ref isSelected, value, nameof(IsSelected));
}

[DataContract]
public sealed partial class ThreadHistoryRowViewModel : ObservableObject
{
    private readonly SafeMarkdownService markdown = new();
    private ThreadSummary thread;
    private string searchSnippet;
    private string currentId;
    private string currentPreview;
    private string currentCwd;
    private string currentSectionName;
    private bool currentHasSectionName;
    private ThreadReadStateSnapshot readState = new() { Kind = ThreadReadStateKind.Unavailable };

    internal ThreadHistoryRowViewModel(ThreadSummary thread)
    {
        this.thread = thread;
        searchSnippet = SafeMarkdownService.ToSafeLiteralText(thread.SearchSnippet ?? string.Empty);
        currentId = Id;
        currentPreview = Preview;
        currentCwd = Cwd;
        currentSectionName = SectionName;
        currentHasSectionName = HasSectionName;
    }

    internal ThreadSummary Thread => thread;

    [DataMember]
    public string Id => thread.Id;

    [DataMember]
    public string Preview
    {
        get
        {
            string name = SafeMarkdownService.ToSafeLiteralText(thread.Name ?? string.Empty).Trim();
            return name.Length > 0 ? name : markdown.ToSafeText(thread.Preview ?? string.Empty);
        }
    }

    [DataMember]
    public string Cwd => markdown.ToSafeText(thread.Cwd ?? string.Empty);

    [DataMember]
    public string SearchSnippet => searchSnippet;

    [DataMember]
    public string SectionName => markdown.ToSafeText(thread.SectionName ?? string.Empty);

    [DataMember]
    public bool HasSectionName => !string.IsNullOrWhiteSpace(thread.SectionName);

    [DataMember]
    public bool HasSearchSnippet => !string.IsNullOrWhiteSpace(searchSnippet);

    [DataMember]
    public bool IsUnread => readState.Kind is ThreadReadStateKind.UnreadThreadStart or ThreadReadStateKind.UnreadTurn;

    [DataMember]
    public string ReadStateBadgeText => IsUnread ? "Unread" : string.Empty;

    [DataMember]
    public string AccessibilityName => IsUnread
        ? $"{Preview}, unread conversation"
        : Preview;

    internal ThreadReadStateSnapshot ReadState => readState;

    internal bool HasSameThreadSummary(ThreadSummary value)
        => ReferenceEquals(thread, value)
            || (string.Equals(thread.Id, value.Id, StringComparison.Ordinal)
                && string.Equals(thread.Name, value.Name, StringComparison.Ordinal)
                && string.Equals(thread.Preview, value.Preview, StringComparison.Ordinal)
                && string.Equals(thread.Cwd, value.Cwd, StringComparison.Ordinal)
                && thread.UpdatedAt == value.UpdatedAt
                && HasSameEffectiveApprovalState(thread.EffectiveApprovalState, value.EffectiveApprovalState)
                && string.Equals(thread.EffectiveReasoningEffort, value.EffectiveReasoningEffort, StringComparison.Ordinal)
                && string.Equals(thread.EffectiveServiceTier, value.EffectiveServiceTier, StringComparison.Ordinal)
                && string.Equals(thread.EffectiveModelId, value.EffectiveModelId, StringComparison.Ordinal)
                && string.Equals(thread.ModelProviderId, value.ModelProviderId, StringComparison.Ordinal)
                && string.Equals(thread.ModelProviderName, value.ModelProviderName, StringComparison.Ordinal)
                && string.Equals(thread.LinkedParentThreadId, value.LinkedParentThreadId, StringComparison.Ordinal)
                && string.Equals(thread.ParentThreadId, value.ParentThreadId, StringComparison.Ordinal)
                && thread.Archived == value.Archived
                && string.Equals(thread.SectionId, value.SectionId, StringComparison.Ordinal)
                && string.Equals(thread.SectionName, value.SectionName, StringComparison.Ordinal)
                && string.Equals(thread.SearchSnippet, value.SearchSnippet, StringComparison.Ordinal)
                && string.Equals(thread.Status, value.Status, StringComparison.Ordinal)
                && thread.HasAuthoritativeTurnSettings == value.HasAuthoritativeTurnSettings
                && (thread.DisabledPluginIds ?? Array.Empty<string>())
                    .SequenceEqual(value.DisabledPluginIds ?? Array.Empty<string>(), StringComparer.Ordinal));

    private static bool HasSameEffectiveApprovalState(EffectiveApprovalState? left, EffectiveApprovalState? right)
        => ReferenceEquals(left, right)
            || (left is not null && right is not null
                && string.Equals(left.ActivePermissionProfile, right.ActivePermissionProfile, StringComparison.Ordinal)
                && string.Equals(left.ApprovalPolicy, right.ApprovalPolicy, StringComparison.Ordinal)
                && string.Equals(left.ApprovalsReviewer, right.ApprovalsReviewer, StringComparison.Ordinal)
                && string.Equals(left.SandboxMode, right.SandboxMode, StringComparison.Ordinal)
                && string.Equals(left.ApprovalPolicyDetails, right.ApprovalPolicyDetails, StringComparison.Ordinal)
                && string.Equals(left.SandboxPolicyDetails, right.SandboxPolicyDetails, StringComparison.Ordinal)
                && string.Equals(left.ScopeFingerprint, right.ScopeFingerprint, StringComparison.Ordinal)
                && string.Equals(left.ThreadId, right.ThreadId, StringComparison.Ordinal)
                && left.Revision == right.Revision
                && string.Equals(left.WorkspaceRoot, right.WorkspaceRoot, StringComparison.Ordinal)
                && (left.WritableRoots ?? Array.Empty<string>())
                    .SequenceEqual(right.WritableRoots ?? Array.Empty<string>(), StringComparer.Ordinal)
                && left.IsConfirmed == right.IsConfirmed);

    internal void UpdateThread(ThreadSummary value)
    {
        string previousId = currentId;
        string previousPreview = currentPreview;
        string previousCwd = currentCwd;
        string previousSectionName = currentSectionName;
        bool previousHasSectionName = currentHasSectionName;
        string previousSearchSnippet = searchSnippet;
        bool previousHasSearchSnippet = !string.IsNullOrWhiteSpace(previousSearchSnippet);
        string previousAccessibilityName = IsUnread
            ? $"{previousPreview}, unread conversation"
            : previousPreview;

        thread = value;
        searchSnippet = SafeMarkdownService.ToSafeLiteralText(value.SearchSnippet ?? string.Empty);
        currentId = Id;
        currentPreview = Preview;
        currentCwd = Cwd;
        currentSectionName = SectionName;
        currentHasSectionName = HasSectionName;

        if (!string.Equals(previousId, currentId, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Id));
        }
        if (!string.Equals(previousPreview, currentPreview, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Preview));
        }
        if (!string.Equals(previousCwd, currentCwd, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Cwd));
        }
        if (!string.Equals(previousSearchSnippet, searchSnippet, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(SearchSnippet));
        }
        if (!string.Equals(previousSectionName, currentSectionName, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(SectionName));
        }
        if (previousHasSectionName != currentHasSectionName)
        {
            OnPropertyChanged(nameof(HasSectionName));
        }
        if (previousHasSearchSnippet != HasSearchSnippet)
        {
            OnPropertyChanged(nameof(HasSearchSnippet));
        }
        if (!string.Equals(previousAccessibilityName, AccessibilityName, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(AccessibilityName));
        }
    }

    internal void UpdateReadState(ThreadReadStateSnapshot? value)
    {
        if (readState.Kind == (value?.Kind ?? ThreadReadStateKind.Unavailable)
            && readState.Revision == value?.Revision && readState.TurnId == value?.TurnId)
        {
            return;
        }
        bool wasUnread = IsUnread;
        readState = value is null
            ? new ThreadReadStateSnapshot { Kind = ThreadReadStateKind.Unavailable }
            : new ThreadReadStateSnapshot { Kind = value.Kind, Revision = value.Revision, TurnId = value.TurnId };
        if (wasUnread != IsUnread)
        {
            OnPropertyChanged(nameof(IsUnread));
            OnPropertyChanged(nameof(ReadStateBadgeText));
            OnPropertyChanged(nameof(AccessibilityName));
        }
    }
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

// Remote UI rejects plain ICommand values at serialization time ("ICommand is not supported,
// please implement Microsoft.VisualStudio.Extensibility.UI.IAsyncCommand instead"), so this
// command implements IAsyncCommand for the VS-side proxy and keeps ICommand for local WPF use
// and unit tests. The proxy reads the IAsyncCommand.CanExecute property and listens to
// INotifyPropertyChanged("CanExecute") to drive Button.IsEnabled across the process boundary.
[DataContract]
public sealed class RecoveryDraftViewModel
{
    private readonly string[] attachmentPaths;

    internal RecoveryDraftViewModel(
        string text,
        string[] attachmentNames,
        string[] attachmentPaths,
        string? model,
        string? reasoningEffort,
        string? serviceTier,
        bool planModeEnabled,
        SkillInvocationInfo? skill,
        bool hasUncertainDelivery,
        AsyncCommand restoreCommand,
        AsyncCommand discardCommand,
        SafeMarkdownService markdown)
    {
        Text = text;
        string safeText = markdown.ToSafeText(text);
        TextPreview = safeText.Length > 512 ? string.Concat(safeText.AsSpan(0, 512), "…") : safeText;
        AttachmentSummary = attachmentNames.Length == 0 ? "No file attachments" : string.Join(", ", attachmentNames.Select(markdown.ToSafeText));
        string? skillSummary = skill is null ? null : $"Skill: {skill.Name} ({skill.Scope})";
        SettingsSummary = markdown.ToSafeText(string.Join(" · ", new[] { model, reasoningEffort, serviceTier, planModeEnabled ? "Plan mode" : null, skillSummary }.Where(static value => !string.IsNullOrWhiteSpace(value))));
        this.attachmentPaths = attachmentPaths;
        Model = model;
        ReasoningEffort = reasoningEffort;
        ServiceTier = serviceTier;
        PlanModeEnabled = planModeEnabled;
        Skill = skill;
        HasUncertainDelivery = hasUncertainDelivery;
        RestoreCommand = restoreCommand;
        DiscardCommand = discardCommand;
    }

    [DataMember]
    public string TextPreview { get; }

    internal string Text { get; }

    [DataMember]
    public string AttachmentSummary { get; }

    [DataMember]
    public string SettingsSummary { get; }

    [DataMember]
    public bool HasUncertainDelivery { get; }

    [DataMember]
    public AsyncCommand RestoreCommand { get; }

    [DataMember]
    public AsyncCommand DiscardCommand { get; }

    internal IReadOnlyList<string> AttachmentPaths => attachmentPaths;

    internal string? Model { get; }

    internal string? ReasoningEffort { get; }

    internal string? ServiceTier { get; }

    internal bool PlanModeEnabled { get; }

    internal SkillInvocationInfo? Skill { get; }
}

[DataContract]
internal readonly record struct AttachmentMembershipKey(string AttachmentType, string IdentityKey);

[DataContract]
public sealed class ThreadAttachmentPresentationViewModel : ObservableObject
{
    internal ThreadAttachmentPresentationViewModel(
        ThreadAttachmentMetadata metadata,
        SafeMarkdownService markdown,
        Func<ThreadAttachmentPresentationViewModel, Task>? remove = null,
        ArtifactPartPresentationViewModel? fileActions = null)
    {
        Id = metadata.Id;
        MembershipKey = new AttachmentMembershipKey(metadata.AttachmentType, metadata.IdentityKey);
        CreatedAt = metadata.CreatedAt;
        FileActions = fileActions;
        IsKnownPayload = metadata.IsKnownPayload;
        CanRemove = metadata.CanRemove && IsKnownPayload;
        DisplayText = IsKnownPayload && !string.IsNullOrWhiteSpace(metadata.DisplayName)
            ? markdown.ToSafeText(metadata.DisplayName).Trim()
            : $"{markdown.ToSafeText(metadata.AttachmentType)} · {markdown.ToSafeText(metadata.IdentityKey)}";
        MimeType = markdown.ToSafeText(metadata.MimeType ?? string.Empty).Trim();
        StatusText = string.IsNullOrWhiteSpace(metadata.UnavailableReason)
            ? IsKnownPayload ? $"Saved attachment · {MimeType}" : "Metadata only; payload type is not recognized"
            : markdown.ToSafeText(metadata.UnavailableReason).Trim();
        RemoveCommand = new AsyncCommand(() => { IsRemovalConfirmationOpen = true; return Task.CompletedTask; }, () => CanRemove && !IsRemovalConfirmationOpen);
        ConfirmRemoveCommand = new AsyncCommand(
            () => remove?.Invoke(this) ?? Task.CompletedTask,
            () => CanRemove && IsRemovalConfirmationOpen);
        CancelRemoveCommand = new AsyncCommand(() => { IsRemovalConfirmationOpen = false; return Task.CompletedTask; }, () => IsRemovalConfirmationOpen);
    }

    [DataMember]
    public string Id { get; }

    [DataMember]
    public string DisplayText { get; }

    [DataMember]
    public string StatusText { get; }

    [DataMember]
    public string MimeType { get; }

    [DataMember]
    public bool IsKnownPayload { get; }

    [DataMember]
    public bool CanRemove { get; }

    [DataMember]
    public bool IsRemovalConfirmationOpen
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RemoveCommand.RaiseCanExecuteChanged();
                ConfirmRemoveCommand.RaiseCanExecuteChanged();
                CancelRemoveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public AsyncCommand RemoveCommand { get; }

    [DataMember]
    public AsyncCommand ConfirmRemoveCommand { get; }

    [DataMember]
    public AsyncCommand CancelRemoveCommand { get; }

    [DataMember]
    public ArtifactPartPresentationViewModel? FileActions { get; }

    internal string IdentityKey => MembershipKey.IdentityKey;

    internal void CloseRemovalConfirmation() => IsRemovalConfirmationOpen = false;

    internal AttachmentMembershipKey MembershipKey { get; }

    internal long CreatedAt { get; }
}

public sealed class AsyncCommand : ICommand, VSUI.IAsyncCommand, INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs CanExecuteChangedArgs = new(nameof(CanExecute));
    private static readonly AsyncLocal<Microsoft.VisualStudio.Extensibility.IClientContext?> ActiveClientContext = new();

    private readonly Func<object?, Task> execute;
    private readonly Func<bool>? canExecute;
    private int running;

    public AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute)
    {
    }

    public AsyncCommand(Func<object?, Task> execute, Func<bool>? canExecute = null)
    {
        this.execute = execute;
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal static Microsoft.VisualStudio.Extensibility.IClientContext? CurrentClientContext
        => ActiveClientContext.Value;

    // CanExecute must be a PUBLIC property (not an explicit interface implementation):
    // when PropertyChanged("CanExecute") fires, the SDK's NotificationsDispatcher resolves
    // it via GetType().GetProperty("CanExecute") and THROWS ArgumentException when the
    // lookup fails — the exception unwinds into the StreamJsonRpc dispatch loop and
    // silently stops all further worker notifications (tool window freezes mid-state).
    public bool CanExecute => Volatile.Read(ref running) == 0 && (canExecute?.Invoke() ?? true);

    bool ICommand.CanExecute(object? parameter) => CanExecute;

    public async void Execute(object? parameter)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
        {
            return;
        }

        RaiseCanExecuteChanged();
        try
        {
            await execute(parameter).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Async command execution failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
            RaiseCanExecuteChanged();
        }
    }

    async Task VSUI.IAsyncCommand.ExecuteAsync(object? parameter, Microsoft.VisualStudio.Extensibility.IClientContext clientContext, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
        {
            return;
        }

        RaiseCanExecuteChanged();
        Microsoft.VisualStudio.Extensibility.IClientContext? previousClientContext = ActiveClientContext.Value;
        ActiveClientContext.Value = clientContext;
        try
        {
            await execute(parameter).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Async command execution failed", ex);
        }
        finally
        {
            ActiveClientContext.Value = previousClientContext;
            Interlocked.Exchange(ref running, 0);
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged()
    {
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, CanExecuteChangedArgs);
    }
}

internal enum WorkspaceSwitchConfirmationChoice
{
    Continue,
    Cancel,
}
