using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

internal sealed class CallbackScope(Action callback) : IDisposable
{
    private Action? release = callback;

    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}

public partial interface ICodexSessionService : IAsyncDisposable
{
    AppServerInitializationMetadata? InitializationMetadata { get; }
    string? StatePartitionFingerprint => null;
    long OwnerGeneration => 0;
    string? EmittingStatePartitionFingerprint => StatePartitionFingerprint;
    long EmittingOwnerGeneration => OwnerGeneration;
    AccountState? InvalidatedAccountState => null;
    bool InvalidatedByOwnerAction => false;
    IDisposable SuppressEmissionOwnerContext() => new CallbackScope(static () => { });
    bool CanPersistOwnerState => false;
    bool IsConnectionActive => true;
    bool GatewayOAuthRequired => false;
    int PendingInteractionCount => 0;
    void BeginOwnerPartition(WorkerOptions options, string workerInstanceId, long ownerGeneration, string? credentialFingerprint)
    {
    }

    event Func<IJsonRpcConnection, CancellationToken, Task>? OwnerInvalidated
    {
        add { }
        remove { }
    }
    event Func<ConversationEvent, CancellationToken, Task>? ConversationEventReceived;

    event Func<ThreadReadStateChangedEvent, CancellationToken, Task>? ThreadReadStateChanged
    {
        add { }
        remove { }
    }

    event Func<ThreadSearchPartialEvent, CancellationToken, Task>? ThreadSearchPartial
    {
        add { }
        remove { }
    }

    event Func<ThreadHistoryChangedEvent, CancellationToken, Task>? ThreadHistoryChanged
    {
        add { }
        remove { }
    }

    event Func<ApprovalRequest, CancellationToken, Task>? ApprovalRequested;

    event Func<InteractionResolution, CancellationToken, Task>? ApprovalResolved;

    event Func<AccountStatus, CancellationToken, Task>? AccountStatusChanged;

    event Func<ApprovalAuditRecord, CancellationToken, Task>? ApprovalAuditRecorded;

    event Func<UserInputRequest, CancellationToken, Task>? UserInputRequested;

    event Func<InteractionResolution, CancellationToken, Task>? UserInputResolved;

    event Func<PermissionRequest, CancellationToken, Task>? PermissionRequested
    {
        add { }
        remove { }
    }

    event Func<InteractionResolution, CancellationToken, Task>? PermissionResolved
    {
        add { }
        remove { }
    }

    event Func<McpElicitationRequest, CancellationToken, Task>? McpElicitationRequested
    {
        add { }
        remove { }
    }

    event Func<InteractionResolution, CancellationToken, Task>? McpElicitationResolved
    {
        add { }
        remove { }
    }

    event Func<UnsupportedInteractionNotice, CancellationToken, Task>? UnsupportedInteraction
    {
        add { }
        remove { }
    }

    event Func<InteractionAuthStatus, CancellationToken, Task>? InteractionAuthStatusChanged
    {
        add { }
        remove { }
    }

    event Func<ManagedWorkspaceAnnouncements, CancellationToken, Task>? WorkspaceAnnouncementsChanged
    {
        add { }
        remove { }
    }

    bool IsCurrentWorkspaceAnnouncement(string actionId) => false;

    ManagedWorkspaceAnnouncements GetWorkspaceAnnouncements() => new();

    Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(CancellationToken cancellationToken)
        => Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot());

    Task<bool> DismissGatewayWorkspaceAnnouncementAsync(string scopeId, string messageId, CancellationToken cancellationToken)
        => Task.FromResult(false);

    event Func<ContextCompactionEvent, CancellationToken, Task>? ContextCompacted;

    event Func<ReviewModeEvent, CancellationToken, Task>? ReviewModeChanged;

    event Func<ThreadGoalEvent, CancellationToken, Task>? ThreadGoalChanged;

    event Func<RateLimitsResult, CancellationToken, Task>? RateLimitsChanged;

    event Func<EffectiveApprovalState, CancellationToken, Task>? EffectiveApprovalStateChanged;

    event Func<SkillsChangedEvent, CancellationToken, Task>? SkillsChanged;

    event Func<ThreadAttachmentUpdatedEvent, CancellationToken, Task>? ThreadAttachmentUpdated;

    string? ActiveThreadId { get; }
    string? ActiveModelProviderId => null;
    string? ActiveModelProviderName => null;

    string? EffectiveModelId => null;

    string? ActiveTurnId { get; }

    string? CodexVersion { get; }

    CodexFeatureTier FeatureTier => CodexFeatureTier.Unsupported;

    bool IsNewerThanVerifiedVersion => false;

    EffectiveApprovalState? EffectiveApprovalState { get; }

    string? EffectiveReasoningEffort { get; }

    string? EffectiveServiceTier { get; }

    Task InitializeAsync(IJsonRpcConnection connection, WorkerOptions options, CancellationToken cancellationToken);

    Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken);

    Task<ListWorkspacesResult> ListWorkspacesAsync(CancellationToken cancellationToken)
        => Task.FromResult(new ListWorkspacesResult { IsSupported = false, UnavailableReason = "Workspace switching is not supported by this session." });

    Task<SwitchWorkspaceResult> SwitchWorkspaceAsync(SwitchWorkspaceRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SwitchWorkspaceResult { State = WorkspaceSwitchState.Failed, Message = "Workspace switching is not supported by this session." });

    Task<SwitchWorkspaceResult> CancelWorkspaceLoginAsync(string loginId, CancellationToken cancellationToken)
        => Task.FromResult(new SwitchWorkspaceResult { State = WorkspaceSwitchState.Failed, Message = "Workspace login cancellation is not supported by this session." });

    Task<StartAccountLoginResult> StartAccountLoginAsync(CancellationToken cancellationToken);

    Task<AccountStatus> LogoutAccountAsync(CancellationToken cancellationToken);

    Task<ThreadSummary> StartThreadAsync(CancellationToken cancellationToken);

    Task<ThreadSummary> StartThreadAsync(string? modelProviderId, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(modelProviderId)
            ? StartThreadAsync(cancellationToken)
            : throw new NotSupportedException("Provider-scoped thread start is not supported by this session.");

    Task<ListModelProvidersResult> ListModelProvidersAsync(CancellationToken cancellationToken)
        => Task.FromResult(new ListModelProvidersResult());

    Task<ListModelProvidersResult> SetDefaultModelProviderAsync(string providerId, CancellationToken cancellationToken)
        => throw new NotSupportedException("Changing the default model provider is not supported by this session.");

    Task<ThreadSummary> ResumeThreadAsync(string threadId, CancellationToken cancellationToken);

    Task<ThreadSummary> ResumeThreadAsync(string threadId, string? modelProviderId, CancellationToken cancellationToken);

    Task<ThreadPage> ListThreadsAsync(string? cursor, CancellationToken cancellationToken);

    Task<ThreadPage> ListThreadsAsync(string? cursor, IReadOnlyList<string>? workingDirectories, CancellationToken cancellationToken);

    Task<ThreadPage> ListThreadsAsync(string? cursor, IReadOnlyList<string>? workingDirectories, bool archived, string? searchTerm, string? sectionId, CancellationToken cancellationToken)
        => ListThreadsAsync(cursor, workingDirectories, cancellationToken);

    Task<ThreadPage> ListThreadsAsync(string? cursor, IReadOnlyList<string>? workingDirectories, bool archived, string? searchTerm, string? sectionId, bool includeAttachedThreads, CancellationToken cancellationToken)
        => includeAttachedThreads
            ? Task.FromException<ThreadPage>(new NotSupportedException("This session cannot request attached conversations in a complete thread list."))
            : ListThreadsAsync(cursor, workingDirectories, archived, searchTerm, sectionId, cancellationToken);

    Task<ThreadSectionsResult> ListThreadSectionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> ArchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> UnarchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> DeleteThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> RevertThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadSearchResult> SearchThreadsAsync(ThreadSearchRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    Task<ThreadListScopesResult> GetThreadListScopesAsync(CancellationToken cancellationToken);

    Task<ThreadSummary> ReadThreadAsync(string threadId, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    async Task<ThreadReadResult> ReadThreadWithStateAsync(string threadId, CancellationToken cancellationToken)
        => new() { Thread = await ReadThreadAsync(threadId, cancellationToken).ConfigureAwait(false) };

    Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(
        string threadId,
        string expectedRevision,
        bool markRead,
        CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<ThreadTurnsPage> ListThreadTurnsAsync(string threadId, string? cursor, int limit, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<ThreadItemsPage> ListThreadItemsAsync(
        string threadId,
        string? turnId,
        ThreadItemCursor? cursor,
        int limit,
        CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(
        string threadId,
        string? cursor,
        int limit,
        CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<ListModelsResult> ListModelsAsync(CancellationToken cancellationToken);

    Task<ListModelsResult> ListModelsAsync(string? modelProviderId, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(modelProviderId)
            ? ListModelsAsync(cancellationToken)
            : throw new NotSupportedException("Provider-scoped model discovery is not supported by this session.");

    Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(CancellationToken cancellationToken);

    Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken);

    Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken);

    Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken);

    Task<CompactThreadResult> CompactThreadAsync(CompactThreadRequest request, CancellationToken cancellationToken);

    Task<StartReviewResult> StartReviewAsync(StartReviewRequest request, CancellationToken cancellationToken);

    Task<ForkThreadResult> ForkThreadAsync(ForkThreadRequest request, CancellationToken cancellationToken);

    Task<ThreadGoalResult> GetThreadGoalAsync(string threadId, CancellationToken cancellationToken);

    Task<StopThreadGoalResult> StopThreadGoalAsync(StopThreadGoalRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new StopThreadGoalResult
        {
            IsSupported = false,
            UnavailableReason = "Stopping thread goals is not supported by this session."
        });

    Task<ThreadGoalResult> SetThreadGoalAsync(SetThreadGoalRequest request, CancellationToken cancellationToken);

    Task<ThreadGoalResult> ClearThreadGoalAsync(string threadId, CancellationToken cancellationToken);

    Task<McpServerListResult> ListMcpServersAsync(ListMcpServersRequest request, CancellationToken cancellationToken);

    Task<ListSkillsResult> ListSkillsAsync(bool forceReload, CancellationToken cancellationToken);

    Task<UploadFeedbackResult> UploadFeedbackAsync(UploadFeedbackRequest request, CancellationToken cancellationToken);

    Task<RateLimitsResult> GetRateLimitsAsync(string? threadId, CancellationToken cancellationToken, string? modelProviderId = null);

    Task<ReasoningSummarySettingResult> ReadReasoningSummaryAsync(CancellationToken cancellationToken);

    Task<ReasoningSummarySettingResult> SetReasoningSummaryAsync(string mode, CancellationToken cancellationToken);

    Task<ThreadUsageResult> GetThreadUsageAsync(string threadId, CancellationToken cancellationToken);

    Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(CancellationToken cancellationToken);

    Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken);

    Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken);

    Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<InteractionAuthStatus> ReadGatewayOAuthAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<InteractionAuthStatus> ReadGatewayOAuthAsync(string? providerId, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(providerId)
            ? ReadGatewayOAuthAsync(cancellationToken)
            : throw new NotSupportedException("Provider-scoped gateway OAuth is not supported by this session.");

    Task<InteractionAuthStatus> LoginGatewayOAuthAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<InteractionAuthStatus> LoginGatewayOAuthAsync(string? providerId, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(providerId)
            ? LoginGatewayOAuthAsync(cancellationToken)
            : throw new NotSupportedException("Provider-scoped gateway OAuth is not supported by this session.");

    Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(StartMcpOAuthLoginRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}

/// <summary>An explicit turn attachment that the connected app-server cannot read.</summary>
public sealed class AttachmentRejectedException : InvalidOperationException
{
    public AttachmentRejectedException(string message)
        : base(message)
    {
    }
}

public sealed class SkillInvocationRejectedException : InvalidOperationException
{
    public SkillInvocationRejectedException(string message)
        : base(message)
    {
    }
}

public sealed class TurnStartOutcomeUnknownException : Exception
{
    public TurnStartOutcomeUnknownException(Exception innerException)
        : base("The turn/start request was dispatched, but its result could not be confirmed.", innerException)
    {
    }
}

public sealed record AppServerInitializationMetadata(
    string? CodexHome,
    string? PlatformFamily,
    string? PlatformOs,
    string? UserAgent);

public sealed partial class CodexSessionService : ICodexSessionService, IAsyncDisposable
{
    private const int MaxHistoryPageTurns = 50;
    private const int MaxHistoryPageItems = 100;
    private const int MaxAttachmentPageSize = 50;
    private const int MaxAttachmentsPerThread = 100;
    private const int MaxAttachmentPayloadBytes = 64 * 1024;
    private const int MaxAttachmentIdentityBytes = 256;
    private const int MaxMessageFileEnvironmentPathBytes = 32 * 1024;
    private const int MaxMessageFileEnvironmentRoots = 16;
    private const int MaxThreadPreviewBytes = 8 * 1024;
    private const int MaxHistoryTextBytes = 64 * 1024;
    private const int MaxCompletedAgentMessageTextBytes = StreamingBuffer.CommandOutputLimit;

    private static readonly SearchValues<char> ControlCharacters = CreateControlCharacterSearchValues();
    private static readonly SearchValues<char> WireIdentifierCharacters =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-");
    private static readonly FrozenDictionary<string, ConversationEventKind> NotificationKinds =
        new Dictionary<string, ConversationEventKind>(StringComparer.Ordinal)
        {
            ["item/started"] = ConversationEventKind.ItemStarted,
            ["item/completed"] = ConversationEventKind.ItemCompleted,
            ["item/agentMessage/delta"] = ConversationEventKind.AgentMessageDelta,
            ["item/reasoning/summaryTextDelta"] = ConversationEventKind.ReasoningSummaryDelta,
            ["item/commandExecution/outputDelta"] = ConversationEventKind.CommandOutputDelta,
            ["turn/diff/updated"] = ConversationEventKind.DiffUpdated,
            ["turn/plan/updated"] = ConversationEventKind.PlanUpdated,
            ["turn/started"] = ConversationEventKind.TurnStarted,
            ["turn/completed"] = ConversationEventKind.TurnCompleted,
            ["error"] = ConversationEventKind.Error,
            ["thread/closed"] = ConversationEventKind.ThreadClosed,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly string[] ThreadSourceKinds = ["cli", "vscode", "appServer"];
    private static readonly string[] ArchivedThreadSourceKinds = [.. ThreadSourceKinds, "unknown"];
    private const int PermissionProfilePageSize = 100;
    private const int MaxPermissionProfilePages = 10;
    private const int MaxPermissionProfiles = 500;
    private const int MaxPermissionProfileIdLength = 256;
    private const int MaxSecuritySetupReadAttemptsPerIdentity = 2;

    private sealed record SecuritySetupReadRequest(
        ConnectionContext Context,
        string AccountId,
        string UserId,
        long Generation);

    private sealed class AccountStatusObserverInvocation
    {
        public volatile bool IsSynchronousInvocationActive = true;
    }

    private readonly record struct AccountStatusReadLease(ConnectionContext? Context, long Generation);
    private readonly record struct McpStartupRuntimeStatusSnapshot(
        McpRuntimeStatus? Status, DateTimeOffset UpdatedAt, long? DurationMs, long Revision = 0);

    // skills/list has no pagination cursor (unlike model/list and permissionProfile/list), so the
    // array is server-supplied and unbounded. Cap it instead of trusting the server to be small.
    private const int MaxSkills = 200;
    private const int MaxSkillErrors = 50;
    private const int MaxSkillNameLength = 128;
    private const int MaxSkillTextLength = 512;
    private const int MaxSkillDefaultPromptLength = 4096;
    private const int MaxSkillDependencyCount = 16;
    private const int MaxSkillDependencyTypeLength = 64;
    private const int MaxSkillDependencyValueLength = 256;
    private const int MaxSkillDependencyDescriptionLength = 512;

    // Not the legacy Windows MAX_PATH (260): that limit only applies without the long-paths
    // opt-in and would silently drop valid skills under deep workspaces or long user-profile
    // paths. 1024 is a generous display/memory bound while still rejecting pathological input.
    private const int MaxSkillPathLength = 1024;

    private readonly IApprovalPolicyEngine approvalPolicy;
    private readonly ISecretRedactor redactor;
    private readonly IPathAccessPolicy pathAccessPolicy;
    private readonly LocalPathBoundary localPathBoundary;
    private readonly IProtectedDirectoryPolicy protectedDirectoryPolicy;
    private readonly PendingInteractionRegistry pendingInteractions;
    private readonly ProtectedAuthorizationUrlStore authorizationUrls = new();
    private readonly AsyncLocal<ConnectionContext?> emittingContext = new();
    private static readonly string[] NetworkDiagnosticsArguments = ["doctor", "--network-only", "--no-color", "--ascii"];
    private static readonly TimeSpan NetworkDiagnosticsTimeout = TimeSpan.FromSeconds(60);
    private readonly GitWorktreeScope gitWorktreeScope = new();
    private readonly Lock turnStateLock = new();
    private readonly HashSet<TurnKey> completedTurnIds = new();
    private readonly Dictionary<(long ConnectionGeneration, string ThreadId), HashSet<BusyTurnIdentity>> knownBusyTurnsByThread = [];
    private string? activeRootTurnId;
    // Thread whose turn/start request is in flight. Its turn notifications can arrive before the
    // response updates ActiveThreadId, so they must not be treated as another thread's events.
    private string? pendingTurnThreadId;
    private bool pendingTurnCompletionObserved;
    private bool pendingTurnStartsWithUnconfirmedTurn;
    private readonly HashSet<BusyTurnIdentity> pendingTurnPreexistingBusyTurns = [];
    // A turn/start whose outcome is unknown (for example a timeout) may still have started a
    // server turn whose turn/started notification has not arrived. Kept until a definitive
    // turn/started or turn/completed for that thread, so Goal Stop never reports "no turn".
    private string? unconfirmedTurnThreadId;
    // Stop requests keyed by turn, used only to log how long a turn took to end after the request.
    private readonly Dictionary<TurnKey, long> interruptRequestedAt = new();
    private long connectionGeneration;
    private readonly McpToolCallProgressTracker mcpToolCallProgress = new();
    private readonly SemaphoreSlim accountStatusReadGate = new(1, 1);
    private readonly SemaphoreSlim accountStatusPublicationGate = new(1, 1);
    private readonly AsyncLocal<AccountStatusObserverInvocation?> accountStatusObserverInvocation = new();
    private long accountStatusReadGeneration;
    private long accountStatusSnapshotRevision;
    private readonly SemaphoreSlim skillsCacheGate = new(1, 1);
    private readonly TimeProvider timeProvider;
    private readonly ISkillCatalogStore skillCatalogStore;
    private readonly Action<Uri> authorizationUrlOpener;
    private readonly Lock skillsBackgroundRefreshLock = new();
    private CancellationTokenSource skillsBackgroundRefreshCancellation = new();
    private Task? skillsBackgroundRefreshTask;
    private ListSkillsResult? skillsSnapshot;
    private DateTimeOffset skillsSnapshotExpiresAt;
    private long skillsGeneration;
    private ConnectionContext? connectionContext;
    private WorkerOptions options = new();
    private RemotePathMapper? remotePathMapper;
    private StreamingBuffer? streamingBuffer;
    private string workerInstanceId = Guid.NewGuid().ToString("N");
    private string? credentialFingerprint;
    private string? statePartitionFingerprint;
    private long ownerGeneration;
    private bool ownerPartitionPrepared;
    private AccountState? invalidatedAccountState;
    private bool invalidatedByOwnerAction;
    private const int MaxTurnAttachments = 10;
    public const string RemoteWorkingDirectoryLabel = "(remote working directory)";

    public CodexSessionService(
        IApprovalPolicyEngine approvalPolicy,
        ISecretRedactor redactor,
        IPathAccessPolicy? pathAccessPolicy = null,
        IProtectedDirectoryPolicy? protectedDirectoryPolicy = null,
        TimeProvider? timeProvider = null)
        : this(approvalPolicy, redactor, pathAccessPolicy, protectedDirectoryPolicy, timeProvider, null, null)
    {
    }

    internal CodexSessionService(
        IApprovalPolicyEngine approvalPolicy,
        ISecretRedactor redactor,
        IPathAccessPolicy? pathAccessPolicy,
        IProtectedDirectoryPolicy? protectedDirectoryPolicy,
        TimeProvider? timeProvider,
        ISkillCatalogStore? skillCatalogStore,
        Action<Uri>? authorizationUrlOpener = null)
    {
        this.approvalPolicy = approvalPolicy;
        this.redactor = redactor;
        this.pathAccessPolicy = pathAccessPolicy ?? new PathAccessPolicy();
        this.localPathBoundary = new LocalPathBoundary(this.pathAccessPolicy);
        this.protectedDirectoryPolicy = protectedDirectoryPolicy ?? new ProtectedDirectoryPolicy();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.skillCatalogStore = skillCatalogStore ?? new FileSkillCatalogStore(redactor);
        this.authorizationUrlOpener = authorizationUrlOpener ?? OpenWithDefaultBrowser;
        pendingInteractions = new PendingInteractionRegistry(this.timeProvider);
    }

    public event Func<ConversationEvent, CancellationToken, Task>? ConversationEventReceived;

    public event Func<ThreadReadStateChangedEvent, CancellationToken, Task>? ThreadReadStateChanged;

    public event Func<ThreadSearchPartialEvent, CancellationToken, Task>? ThreadSearchPartial;

    public event Func<ThreadHistoryChangedEvent, CancellationToken, Task>? ThreadHistoryChanged;

    public event Func<ApprovalRequest, CancellationToken, Task>? ApprovalRequested;

    public event Func<InteractionResolution, CancellationToken, Task>? ApprovalResolved;

    public event Func<AccountStatus, CancellationToken, Task>? AccountStatusChanged;

    public event Func<ApprovalAuditRecord, CancellationToken, Task>? ApprovalAuditRecorded;

    public event Func<UserInputRequest, CancellationToken, Task>? UserInputRequested;

    public event Func<InteractionResolution, CancellationToken, Task>? UserInputResolved;

    public event Func<PermissionRequest, CancellationToken, Task>? PermissionRequested;

    public event Func<InteractionResolution, CancellationToken, Task>? PermissionResolved;

    public event Func<McpElicitationRequest, CancellationToken, Task>? McpElicitationRequested;

    public event Func<InteractionResolution, CancellationToken, Task>? McpElicitationResolved;

    public event Func<UnsupportedInteractionNotice, CancellationToken, Task>? UnsupportedInteraction;

    public event Func<InteractionAuthStatus, CancellationToken, Task>? InteractionAuthStatusChanged;

    public bool GatewayOAuthRequired => Volatile.Read(ref connectionContext)?.GatewayOAuthRequired ?? false;

    public int PendingInteractionCount
        => Volatile.Read(ref connectionContext) is { } context ? pendingInteractions.CountPending(context.Generation) : 0;

    public event Func<ContextCompactionEvent, CancellationToken, Task>? ContextCompacted;

    public event Func<ReviewModeEvent, CancellationToken, Task>? ReviewModeChanged;

    public event Func<ThreadGoalEvent, CancellationToken, Task>? ThreadGoalChanged;

    public event Func<RateLimitsResult, CancellationToken, Task>? RateLimitsChanged;

    public event Func<EffectiveApprovalState, CancellationToken, Task>? EffectiveApprovalStateChanged;

    public event Func<SkillsChangedEvent, CancellationToken, Task>? SkillsChanged;

    public event Func<ThreadAttachmentUpdatedEvent, CancellationToken, Task>? ThreadAttachmentUpdated;

    public string? ActiveThreadId { get; private set; }
    private ThreadSummary? activeProviderThread;
    public string? ActiveModelProviderId => activeProviderThread?.Id == ActiveThreadId ? activeProviderThread?.ModelProviderId : null;
    public string? ActiveModelProviderName => activeProviderThread?.Id == ActiveThreadId ? activeProviderThread?.ModelProviderName : null;

    public string? EffectiveModelId => effectiveThreadModelId;

    // Tests replace the process start; production runs the resolved CLI.
    internal BoundedProcessRun NetworkDiagnosticsRun { get; set; } = BoundedProcessRunner.RunAsync;

    internal long ConnectionGeneration => Interlocked.Read(ref connectionGeneration);

    private string? effectiveThreadModelId;

    private bool activeThreadInheritsDefaultModel;

    public string? ActiveTurnId { get; private set; }

    public string? CodexVersion { get; private set; }

    public CodexFeatureTier FeatureTier { get; private set; }

    public bool IsNewerThanVerifiedVersion { get; private set; }

    public EffectiveApprovalState? EffectiveApprovalState
        => effectiveThreadPermissions?.Approval is { } approval
            && string.Equals(approval.ThreadId, ActiveThreadId, StringComparison.Ordinal)
                ? approval : null;

    public string? EffectiveReasoningEffort { get; private set; }

    public string? EffectiveServiceTier { get; private set; }

    public AppServerInitializationMetadata? InitializationMetadata { get; private set; }

    public string? StatePartitionFingerprint => Volatile.Read(ref statePartitionFingerprint);

    public long OwnerGeneration => Interlocked.Read(ref ownerGeneration);

    public string? EmittingStatePartitionFingerprint
        => emittingContext.Value?.StatePartitionFingerprint ?? StatePartitionFingerprint;

    public long EmittingOwnerGeneration => emittingContext.Value?.OwnerGeneration ?? OwnerGeneration;
    public AccountState? InvalidatedAccountState => invalidatedAccountState;

    // True when the current owner itself requested the change (its own logout or the completion of
    // the sign-in it started), so the Worker may activate a new owner without a manual reconnect.
    public bool InvalidatedByOwnerAction => invalidatedByOwnerAction;

    public IDisposable SuppressEmissionOwnerContext()
    {
        ConnectionContext? previous = emittingContext.Value;
        emittingContext.Value = null;
        return new CallbackScope(() => emittingContext.Value = previous);
    }

    // The pinned account/read contract does not identify an account authoritatively. No state
    // partition is eligible for cross-instance disk-cache reuse.
    public bool CanPersistOwnerState => false;

    public bool IsConnectionActive => Volatile.Read(ref connectionContext) is not null;

    public event Func<IJsonRpcConnection, CancellationToken, Task>? OwnerInvalidated;

    public void BeginOwnerPartition(
        WorkerOptions options,
        string workerInstanceId,
        long ownerGeneration,
        string? credentialFingerprint)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.workerInstanceId = workerInstanceId;
        this.credentialFingerprint = credentialFingerprint;
        this.ownerGeneration = ownerGeneration;
        invalidatedAccountState = null;
        invalidatedByOwnerAction = false;
        statePartitionFingerprint = ConnectionStatePartition.Create(
            options,
            workerInstanceId,
            ownerGeneration,
            credentialFingerprint);
        ownerPartitionPrepared = true;
    }

    public async Task InitializeAsync(IJsonRpcConnection connection, WorkerOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        if (!ownerPartitionPrepared)
        {
            BeginOwnerPartition(options, workerInstanceId, Interlocked.Increment(ref ownerGeneration), credentialFingerprint);
        }

        ownerPartitionPrepared = false;

        ConnectionContext? previous = Interlocked.Exchange(ref connectionContext, null);
        if (previous is not null)
        {
            mcpToolCallProgress.ResetConnection(previous.Generation);
            previous.Detach();
            CancelPending(previous.Generation);
            pendingInteractions.RetireGeneration(previous.Generation);
            authorizationUrls.RetireGeneration(previous.Generation);
            await RetireStreamingBufferAsync().ConfigureAwait(false);
        }
        lock (dailyUseStateLock)
        {
            threadStatuses.Clear();
            planDeltaStates.Clear();
            finalizedPlanTurns.Clear();
        }
        await ResetSkillsBackgroundRefreshAsync().ConfigureAwait(false);
        InvalidateSkillsCache();
        CodexVersion = null;
        FeatureTier = CodexFeatureTier.Unsupported;
        IsNewerThanVerifiedVersion = false;
        effectiveThreadPermissions = null;
        EffectiveReasoningEffort = null;
        EffectiveServiceTier = null;
        effectiveThreadModelId = null;
        activeThreadInheritsDefaultModel = false;
        InitializationMetadata = null;
        CancelPending(null);
        this.options = options;
        LocalPath? parsedLocalRoot = LocalPath.TryCreate(options.LocalRoot, out LocalPath localPath)
            ? localPath
            : null;
        ServerPath? parsedServerRoot = ServerPath.TryCreate(options.ServerRoot, out ServerPath serverPath)
            ? serverPath
            : null;
        if (!string.IsNullOrWhiteSpace(options.RemoteEndpoint)
            && (parsedLocalRoot is null || parsedServerRoot is null))
        {
            throw new InvalidOperationException("Remote connection roots must be valid absolute local and server paths.");
        }

        remotePathMapper = parsedLocalRoot is not null && parsedServerRoot is not null
                ? new RemotePathMapper(parsedLocalRoot, parsedServerRoot)
                : null;
        long generation = Interlocked.Increment(ref connectionGeneration);
        var context = new ConnectionContext(
            this,
            connection,
            generation,
            StatePartitionFingerprint,
            OwnerGeneration,
            string.IsNullOrWhiteSpace(options.RemoteEndpoint),
            timeProvider);
        context.SandboxBackend = context.IsLocal ? options.WindowsSandboxBackend : WindowsSandboxBackendPreference.FollowCodexConfig;
        context.Announcements = CreateWorkspaceAnnouncements(context, options);
        connectionContext = context;
        connection.NotificationReceived += context.NotificationHandler;
        connection.RequestReceived += context.RequestHandler;
        connection.Closed += context.ClosedHandler;
        lock (turnStateLock)
        {
            completedTurnIds.Clear();
            interruptRequestedAt.Clear();
            threadMutationsInFlight.Clear();
            knownBusyTurnsByThread.Clear();
            knownBusyThreadIds.Clear();
            pendingTurnThreadId = null;
            pendingTurnCompletionObserved = false;
            pendingTurnStartsWithUnconfirmedTurn = false;
            pendingTurnPreexistingBusyTurns.Clear();
            unconfirmedTurnThreadId = null;
            ActiveThreadId = null;
            ActiveTurnId = null;
            activeRootTurnId = null;
        }
        string overflowDirectory = Path.Combine(
            Path.GetTempPath(),
            "Kkamegawa.CodexForVisualStudio",
            Guid.NewGuid().ToString("N"));
        streamingBuffer = new StreamingBuffer(
            (value, token) => EmitBufferedEventAsync(context, value, token),
            overflowDirectory,
            timeProvider);

        JsonElement initResponse = await connection.SendRequestAsync(
            "initialize",
            new
            {
                clientInfo = new
                {
                    name = "codex_visual_studio",
                    title = "Codex for Visual Studio",
                    version = options.ExtensionVersion,
                },
                capabilities = CreateClientCapabilities(options),
            },
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context))
        {
            return;
        }
        CodexCliVersion? detectedVersion = ReadCodexVersion(initResponse);
        CodexFeatureTier featureTier = CodexCliVersion.GetFeatureTier(detectedVersion);
        if (featureTier == CodexFeatureTier.Unsupported)
        {
            // The rejected server is stopped by the caller; retire its context first so neither
            // the context nor its version and metadata stay observable after the failure.
            await RetireRejectedConnectionAsync(context).ConfigureAwait(false);
            throw new UnsupportedCodexVersionException(DescribeUnsupportedVersion(detectedVersion, context.IsLocal));
        }

        context.FeatureTier = featureTier;
        context.PeerVersion = detectedVersion;
        FeatureTier = featureTier;
        IsNewerThanVerifiedVersion = detectedVersion!.IsNewerThanTarget;
        CodexVersion = detectedVersion.Text;
        InitializationMetadata = new(
            GetString(initResponse, "codexHome"),
            GetString(initResponse, "platformFamily"),
            GetString(initResponse, "platformOs"),
            GetString(initResponse, "userAgent"));
        context.ExperimentalApi = options.ExperimentalApi;

        await connection.SendNotificationAsync("initialized", new { }, cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(context))
        {
            return;
        }

        string? serverName = null;
        if (initResponse.TryGetProperty("serverInfo", out JsonElement serverInfo)
            && serverInfo.ValueKind == JsonValueKind.Object)
        {
            serverName = GetString(serverInfo, "name");
        }

        if (CodexVersion is not null || serverName is not null)
        {
            await EmitAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.Unknown,
                Text = $"Connected to {serverName ?? "codex"} app-server v{CodexVersion ?? "unknown"}.",
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Read the effective gateway policy after initialized on every connection. A malformed
        // or failed response leaves the connection recoverable but gates credential-dependent RPCs.
        await ReadGatewayOAuthCoreAsync(context, cancellationToken).ConfigureAwait(false);
        if (IsCurrent(context))
        {
            context.Announcements.Refresh();
        }
    }

    private static Dictionary<string, object> CreateClientCapabilities(WorkerOptions options)
    {
        var capabilities = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["experimentalApi"] = options.ExperimentalApi,
        };
        if (options.ExperimentalApi)
        {
            capabilities["requiredHumanApproval"] = true;
        }
        if (string.IsNullOrWhiteSpace(options.RemoteEndpoint))
        {
            capabilities["explicitGatewayOauth"] = true;
        }

        return capabilities;
    }

    public Task<InteractionAuthStatus> ReadGatewayOAuthAsync(CancellationToken cancellationToken)
        => ReadGatewayOAuthAsync(null, cancellationToken);

    public async Task<InteractionAuthStatus> ReadGatewayOAuthAsync(string? providerId, CancellationToken cancellationToken)
    {
        string? normalizedProviderId = NormalizeOptionalProviderId(providerId);
        ConnectionContext context = RequireContext();
        await ReadGatewayOAuthCoreAsync(context, normalizedProviderId, cancellationToken).ConfigureAwait(false);
        return CreateInteractionAuthStatus(context);
    }

    public Task<InteractionAuthStatus> LoginGatewayOAuthAsync(CancellationToken cancellationToken)
        => LoginGatewayOAuthAsync(null, cancellationToken);

    public async Task<InteractionAuthStatus> LoginGatewayOAuthAsync(string? providerId, CancellationToken cancellationToken)
    {
        string? normalizedProviderId = NormalizeOptionalProviderId(providerId);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        if (!context.IsLocal)
        {
            throw new InvalidOperationException("Gateway OAuth login is available only for a local app-server connection.");
        }

        if (!context.GatewayOAuthReadSucceeded || !context.GatewayOAuthRequired)
        {
            throw new InvalidOperationException("Gateway OAuth status must be read successfully before login.");
        }

        if (!string.Equals(normalizedProviderId, context.GatewayOAuthRequestProviderId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Gateway OAuth status must be checked for the selected model provider before login.");
        }

        RevokeGatewayAuthorizationAction(context);
        context.GatewayOAuthReady = false;
        context.GatewayOAuthMessage = "Waiting for gateway authorization.";
        string attemptId = Guid.NewGuid().ToString("N");
        context.GatewayLoginAttemptId = attemptId;
        SetGatewayState(context, InteractionAuthState.LoginPending, context.GatewayOAuthMessage);
        context.GatewayLoginTask = CompleteGatewayOAuthLoginAsync(context, attemptId, normalizedProviderId);
        await EmitInteractionAuthStatusAsync(context, cancellationToken).ConfigureAwait(false);
        return CreateInteractionAuthStatus(context);
    }

    private async Task CompleteGatewayOAuthLoginAsync(ConnectionContext context, string attemptId, string? providerId)
    {
        try
        {
            JsonElement result = await context.Connection.SendRequestAsync(
                "account/gatewayOAuth/login",
                GatewayOAuthParameters(providerId),
                TimeSpan.FromMinutes(10),
                context.Lifetime.Token).ConfigureAwait(false);
            EnsureCurrent(context);
            if (result.ValueKind != JsonValueKind.Object)
            {
                throw new JsonRpcRemoteException(-32603, "Gateway login returned an invalid response.");
            }

            if (string.Equals(context.GatewayLoginAttemptId, attemptId, StringComparison.Ordinal)
                && context.GatewayOAuthState == InteractionAuthState.LoginPending)
            {
                context.GatewayOAuthMessage = "Gateway authorization completed. Refresh the status before continuing.";
                SetGatewayState(context, InteractionAuthState.Authenticated, context.GatewayOAuthMessage);
                context.GatewayOAuthReady = true;
                context.GatewayLoginAttemptId = null;
                await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (IsCurrent(context)
                && string.Equals(context.GatewayLoginAttemptId, attemptId, StringComparison.Ordinal)
                && context.GatewayOAuthState == InteractionAuthState.LoginPending)
            {
                context.GatewayOAuthReady = false;
                context.GatewayOAuthMessage = "Gateway authorization did not complete. Check the status and try again.";
                SetGatewayState(context, InteractionAuthState.Failed, context.GatewayOAuthMessage);
                context.GatewayLoginAttemptId = null;
                await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public async Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        if (!context.IsLocal)
        {
            throw new InvalidOperationException("Gateway OAuth cancellation is available only for a local app-server connection.");
        }

        if (!context.GatewayOAuthReadSucceeded || !context.GatewayOAuthRequired)
        {
            throw new InvalidOperationException("Gateway OAuth status must be read successfully before cancellation.");
        }

        RevokeGatewayAuthorizationAction(context);
        context.GatewayLoginAttemptId = null;
        try
        {
            await context.Connection.SendRequestAsync(
                "account/gatewayOAuth/cancel",
                new { },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            context.GatewayOAuthReady = false;
            context.GatewayOAuthMessage = "Gateway authorization was canceled.";
            SetGatewayState(context, InteractionAuthState.Failed, context.GatewayOAuthMessage);
            await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            context.GatewayOAuthReady = false;
            context.GatewayOAuthMessage = "Gateway authorization could not be canceled. Read the status before continuing.";
            SetGatewayState(context, InteractionAuthState.Unavailable, context.GatewayOAuthMessage);
            await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
        }

        return CreateInteractionAuthStatus(context);
    }

    public Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        cancellationToken.ThrowIfCancellationRequested();
        Uri? uri;
        string? actionOwner;
        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            if (!context.AuthorizationActionOwners.TryRemove(request.ActionId, out actionOwner)
                || !authorizationUrls.TryTake(context.Generation, request.ActionId, out uri)
                || uri is null)
            {
                throw new InvalidOperationException("This authorization link is no longer available. Read the authentication status and try again.");
            }
        }

        try
        {
            authorizationUrlOpener(uri);
        }
        catch (Exception)
        {
            bool restored = false;
            lock (context.McpOAuthCompletionLock)
            {
                PurgeExpiredMcpOAuthOperationsLocked(context);
                if (IsCurrent(context) && actionOwner is not null
                    && context.McpOAuthOperations.TryGetValue(actionOwner, out McpOAuthOperation? operation)
                    && string.Equals(operation.ActionId, request.ActionId, StringComparison.Ordinal)
                    && authorizationUrls.TryRestore(context.Generation, request.ActionId, uri))
                {
                    context.AuthorizationActionOwners[request.ActionId] = actionOwner;
                    restored = true;
                }
            }

            throw new InvalidOperationException(restored
                ? "The default browser could not be opened. Retry opening the existing authorization link."
                : "The default browser could not be opened. Refresh authorization status before retrying.");
        }

        return Task.CompletedTask;
    }

    private static void OpenWithDefaultBrowser(Uri uri)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    private static bool TryStoreMcpAuthStatus(ConnectionContext context, McpRegistrationKey key, McpServerAuthStatus status)
    {
        // Callers hold McpOAuthCompletionLock so capacity and overflow publication are atomic.
        if (context.McpAuthStatuses.ContainsKey(key))
        {
            context.McpAuthStatuses[key] = status;
            context.McpAuthStatusLru.Remove(key);
            context.McpAuthStatusLru.AddLast(key);
            return true;
        }

        if (context.McpAuthStatuses.Count >= MaximumMcpAuthStatuses
            && !TryEvictMcpAuthStatus(context))
        {
            context.McpAuthStatusOverflow = true;
            WorkerDiagnostics.Write("MCP authentication status capacity reached; identity-free routing disabled until reconnect");
            return false;
        }

        context.McpAuthStatuses[key] = status;
        context.McpAuthStatusLru.AddLast(key);
        return true;
    }

    private static bool TryEvictMcpAuthStatus(ConnectionContext context)
    {
        foreach (McpRegistrationKey candidate in context.McpAuthStatusLru.ToArray())
        {
            if (IsMcpAuthStatusKeyInUse(context, candidate))
            {
                continue;
            }

            context.McpAuthStatuses.TryRemove(candidate, out _);
            context.McpStartupRuntimeStatuses.TryRemove(candidate, out _);
            context.McpAuthStatusLru.Remove(candidate);
            context.McpAuthStatusOverflow = true;
            return true;
        }

        return false;
    }

    private static bool IsMcpAuthStatusKeyInUse(ConnectionContext context, McpRegistrationKey key)
        => context.McpAuthStatuses.TryGetValue(key, out McpServerAuthStatus? status)
                && !string.IsNullOrWhiteSpace(status?.OpenAuthorizationActionId)
            || context.McpOAuthOperations.Values.Any(operation => operation.RegistrationKey == key && !operation.Completed && !operation.RequestCanceled)
            || context.McpElicitations.Values.Any(form =>
                GetMcpRegistrationKey(
                    form.Request.ServerName,
                    form.Request.ThreadId,
                    IsMcpEnvironmentIdentityEnabled(context) && form.Request.HasRegistrationIdentity,
                    form.Request.EnvironmentId) == key);

    private static McpRegistrationKey GetMcpRegistrationKey(string serverName, string? threadId, bool hasRegistrationIdentity, string? environmentId)
        => new(serverName, threadId, hasRegistrationIdentity, hasRegistrationIdentity ? environmentId : null);

    private static bool TryResolveMcpRegistrationKey(
        ConnectionContext context,
        string serverName,
        string? threadId,
        bool hasRegistrationIdentity,
        string? environmentId,
        out McpRegistrationKey registrationKey)
    {
        lock (context.McpOAuthCompletionLock)
        {
            if (!hasRegistrationIdentity && IsMcpEnvironmentIdentityEnabled(context) && context.McpAuthStatusOverflow)
            {
                registrationKey = default;
                return false;
            }

            return TryResolveMcpRegistrationKeyCore(
                context, serverName, threadId, hasRegistrationIdentity, environmentId, out registrationKey);
        }
    }

    private static bool TryResolveMcpRegistrationKeyCore(
        ConnectionContext context,
        string serverName,
        string? threadId,
        bool hasRegistrationIdentity,
        string? environmentId,
        out McpRegistrationKey registrationKey)
    {
        // The protocol's thread and environment fields are part of the registration identity.
        // An unscoped registration cannot stand in for a thread-scoped registration.
        registrationKey = GetMcpRegistrationKey(serverName, threadId, hasRegistrationIdentity, environmentId);
        return true;
    }

    private static bool MatchesMcpRegistrationKey(
        McpRegistrationKey key,
        string serverName,
        string? threadId,
        bool hasRegistrationIdentity,
        string? environmentId)
        => string.Equals(key.ServerName, serverName, StringComparison.Ordinal)
            && string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)
            && key.HasRegistrationIdentity == hasRegistrationIdentity
            && (!hasRegistrationIdentity || string.Equals(key.EnvironmentId, environmentId, StringComparison.Ordinal));

    private McpOAuthLoginStatus GetMcpOAuthLoginStatus(ConnectionContext context, McpOAuthOperation operation)
    {
        lock (context.McpOAuthCompletionLock)
        {
            if (context.McpOAuthOperationsByServer.TryGetValue(operation.RegistrationKey, out string? currentId)
                && !string.Equals(currentId, operation.OperationId, StringComparison.Ordinal))
            {
                return CreateUnavailableMcpOAuthStatus(context, operation, "The local authorization wait has ended.");
            }

            if (context.McpAuthStatuses.TryGetValue(operation.RegistrationKey, out McpServerAuthStatus? status))
            {
                return new McpOAuthLoginStatus
                {
                    OperationId = operation.OperationId,
                    ServerName = GetMcpServerNameForOutput(context, status.ServerName),
                    DisplayServerName = status.DisplayServerName,
                    HasRegistrationIdentity = status.HasRegistrationIdentity,
                    EnvironmentId = status.EnvironmentId,
                    DisplayEnvironmentId = status.DisplayEnvironmentId,
                    ThreadId = status.ThreadId,
                    State = status.State,
                    Message = status.Message,
                    OriginDisplay = status.OriginDisplay,
                    OpenAuthorizationActionId = status.OpenAuthorizationActionId,
                };
            }

            return CreateUnavailableMcpOAuthStatus(context, operation, "MCP server authorization status is unavailable.");
        }
    }

    private Task ReadGatewayOAuthCoreAsync(ConnectionContext context, CancellationToken cancellationToken)
        => ReadGatewayOAuthCoreAsync(context, null, cancellationToken);

    private bool IsCurrentGatewayOAuthRead(ConnectionContext context, long requestGeneration)
        => IsCurrent(context)
            && Interlocked.Read(ref context.GatewayOAuthReadGeneration) == requestGeneration;

    private async Task ReadGatewayOAuthCoreAsync(ConnectionContext context, string? providerId, CancellationToken cancellationToken)
    {
        EnsureCurrent(context);
        long requestGeneration = Interlocked.Increment(ref context.GatewayOAuthReadGeneration);
        lock (context.GatewayOAuthReadLock)
        {
            if (!IsCurrentGatewayOAuthRead(context, requestGeneration))
            {
                return;
            }

            RevokeGatewayAuthorizationAction(context);
            context.GatewayOAuthReadSucceeded = false;
            context.GatewayOAuthReady = false;
            context.GatewayOAuthRequired = true;
            context.GatewayOAuthProviderId = null;
            context.GatewayOAuthProviderName = null;
            context.GatewayOAuthRequestProviderId = providerId;
            context.GatewayOAuthMessage = "Gateway authorization status is unavailable. Retry the status check before continuing.";
            SetGatewayState(context, InteractionAuthState.Unavailable, context.GatewayOAuthMessage);
        }

        try
        {
            JsonElement result = await context.Connection.SendRequestAsync(
                "account/gatewayOAuth/read",
                GatewayOAuthParameters(providerId),
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            if (!IsCurrentGatewayOAuthRead(context, requestGeneration))
            {
                return;
            }

            if (!TryReadGatewayOAuthResponse(result, out string? responseProviderId, out string? providerName, out bool required, out string? wireStatus, out string? safeError)
                || (providerId is not null && !string.Equals(responseProviderId, providerId, StringComparison.Ordinal)))
            {
                lock (context.GatewayOAuthReadLock)
                {
                    if (!IsCurrentGatewayOAuthRead(context, requestGeneration))
                    {
                        return;
                    }

                    WorkerDiagnostics.Write("gateway OAuth status response rejected");
                    context.GatewayOAuthMessage = "Gateway authorization status is invalid. Retry the status check before continuing.";
                    SetGatewayState(context, InteractionAuthState.Unavailable, context.GatewayOAuthMessage);
                }

                if (IsCurrentGatewayOAuthRead(context, requestGeneration))
                {
                    await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            lock (context.GatewayOAuthReadLock)
            {
                if (!IsCurrentGatewayOAuthRead(context, requestGeneration))
                {
                    return;
                }

                context.GatewayOAuthReadSucceeded = true;
                context.GatewayOAuthProviderId = redactor.Redact(responseProviderId);
                context.GatewayOAuthProviderName = redactor.Redact(providerName);
                context.GatewayOAuthRequired = required;
                context.GatewayOAuthMessage = safeError is null ? null : "Gateway authorization needs attention.";
                context.GatewayOAuthReady = safeError is null
                    && (!required || string.Equals(wireStatus, "succeeded", StringComparison.Ordinal));
                SetGatewayState(context, MapGatewayOAuthState(required, wireStatus, safeError), context.GatewayOAuthMessage);
            }

            WorkerDiagnostics.Write($"gateway OAuth status read completed required={required} state={wireStatus ?? "none"}");
            if (IsCurrentGatewayOAuthRead(context, requestGeneration))
            {
                await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            lock (context.GatewayOAuthReadLock)
            {
                if (!IsCurrentGatewayOAuthRead(context, requestGeneration))
                {
                    return;
                }

                WorkerDiagnostics.Write("gateway OAuth status read failed");
                context.GatewayOAuthMessage = "Gateway authorization status is unavailable. Retry the status check before continuing.";
                SetGatewayState(context, InteractionAuthState.Unavailable, context.GatewayOAuthMessage);
            }

            if (IsCurrentGatewayOAuthRead(context, requestGeneration))
            {
                await EmitInteractionAuthStatusAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static bool TryReadGatewayOAuthResponse(
        JsonElement result,
        out string? providerId,
        out string? providerName,
        out bool required,
        out string? status,
        out string? safeError)
    {
        providerId = GetBoundedString(result, "providerId", 256);
        providerName = GetBoundedString(result, "providerName", 256);
        required = false;
        status = null;
        safeError = null;
        if (result.ValueKind != JsonValueKind.Object
            || providerId is null
            || providerName is null
            || !HasBoolean(result, "required"))
        {
            return false;
        }

        required = result.GetProperty("required").GetBoolean();
        if (result.TryGetProperty("error", out JsonElement error))
        {
            if (error.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            {
                return false;
            }

            if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
            {
                safeError = "error";
            }
        }

        if (!result.TryGetProperty("status", out JsonElement statusElement)
            || statusElement.ValueKind == JsonValueKind.Null)
        {
            return !required;
        }

        if (statusElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        status = statusElement.GetString();
        return required && status is "notReady" or "started" or "succeeded" or "failed";
    }

    private static InteractionAuthState MapGatewayOAuthState(bool required, string? status, string? error)
    {
        if (error is not null)
        {
            return InteractionAuthState.Failed;
        }

        if (!required)
        {
            return InteractionAuthState.Ready;
        }

        if (status == "failed")
        {
            return InteractionAuthState.Failed;
        }

        return status switch
        {
            "started" => InteractionAuthState.LoginPending,
            "succeeded" => InteractionAuthState.Authenticated,
            _ => InteractionAuthState.ReauthenticationRequired,
        };
    }

    private static void SetGatewayState(ConnectionContext context, InteractionAuthState state, string? message)
    {
        lock (context.InteractionAuthLock)
        {
            context.GatewayOAuthState = state;
            context.GatewayOAuthMessage = message;
        }
    }

    private void RevokeGatewayAuthorizationAction(ConnectionContext context)
    {
        string? actionId = context.GatewayOAuthActionId;
        context.GatewayOAuthActionId = null;
        RevokeAuthorizationAction(context, actionId);
    }

    private void RevokeAuthorizationAction(ConnectionContext context, string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return;
        }

        context.AuthorizationActionOwners.TryRemove(actionId, out _);
        authorizationUrls.Remove(context.Generation, actionId);
    }

    private void RevokeAuthorizationActionsForOwner(ConnectionContext context, string ownerId)
    {
        foreach ((string actionId, string owner) in context.AuthorizationActionOwners)
        {
            if (string.Equals(owner, ownerId, StringComparison.Ordinal))
            {
                RevokeAuthorizationAction(context, actionId);
            }
        }
    }

    private InteractionAuthStatus CreateInteractionAuthStatus(ConnectionContext context)
    {
        lock (context.InteractionAuthLock)
        lock (context.McpOAuthCompletionLock)
        {
            return new InteractionAuthStatus
            {
                SnapshotRevision = ++context.InteractionAuthSnapshotRevision,
                IsLocal = context.IsLocal,
                IsSupported = context.GatewayOAuthReadSucceeded,
                ModelProviderId = context.GatewayOAuthProviderId ?? context.GatewayOAuthRequestProviderId,
                ModelProviderName = context.GatewayOAuthProviderName,
                McpEnvironmentIdentityEnabled = IsMcpEnvironmentIdentityEnabled(context),
                State = context.GatewayOAuthState,
                Message = context.GatewayOAuthMessage,
                OriginDisplay = context.GatewayOAuthOriginDisplay,
                OpenAuthorizationActionId = context.GatewayOAuthActionId,
                McpServers = context.McpAuthStatuses.Values
                    .OrderBy(item => item.ServerName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.ThreadId, StringComparer.Ordinal)
                    .ThenBy(item => item.EnvironmentId, StringComparer.Ordinal)
                    .Select(item => CreateMcpServerAuthStatusForOutput(context, item))
                    .ToArray(),
            };
        }
    }

    private string GetMcpServerNameForOutput(ConnectionContext context, string rawServerName)
        => IsMcpEnvironmentIdentityEnabled(context)
            ? rawServerName
            : redactor.Redact(rawServerName) ?? string.Empty;

    private McpServerAuthStatus CreateMcpServerAuthStatusForOutput(ConnectionContext context, McpServerAuthStatus status)
    {
        McpRegistrationKey key = GetMcpRegistrationKey(status.ServerName, status.ThreadId, status.HasRegistrationIdentity, status.EnvironmentId);
        lock (context.McpOAuthCompletionLock)
        {
            McpOAuthOperation? operation = null;
            if (context.McpOAuthOperationsByServer.TryGetValue(key, out string? id))
            {
                context.McpOAuthOperations.TryGetValue(id, out operation);
            }

            bool ownsAction = operation?.ActionId is not null
                && string.Equals(operation.ActionId, status.OpenAuthorizationActionId, StringComparison.Ordinal);
            return new McpServerAuthStatus
            {
                OperationId = operation?.OperationId,
                ServerName = GetMcpServerNameForOutput(context, status.ServerName),
                DisplayServerName = status.DisplayServerName,
                DisplayEnvironmentId = status.DisplayEnvironmentId,
                IsRegistrationAmbiguous = status.IsRegistrationAmbiguous,
                HasRegistrationIdentity = status.HasRegistrationIdentity,
                EnvironmentId = status.EnvironmentId,
                ThreadId = status.ThreadId,
                State = status.State,
                Message = status.Message,
                OriginDisplay = ownsAction ? status.OriginDisplay : null,
                OpenAuthorizationActionId = ownsAction ? status.OpenAuthorizationActionId : null,
            };
        }
    }

    private async Task EmitInteractionAuthStatusAsync(ConnectionContext context, CancellationToken cancellationToken)
    {
        if (IsCurrent(context) && InteractionAuthStatusChanged is not null)
        {
            await InteractionAuthStatusChanged(CreateInteractionAuthStatus(context), cancellationToken).ConfigureAwait(false);
        }
    }

    // The only version source is the first product of the initialize userAgent,
    // "<originator>/<version> (<os>; <arch>) ...", which every supported server returns. The
    // originator may contain spaces (for example "Codex Desktop") but no '/', so the version
    // runs from the first '/' to the next whitespace.
    internal static CodexCliVersion? ReadCodexVersion(JsonElement initResponse)
    {
        string? userAgent = GetString(initResponse, "userAgent");
        if (userAgent is null)
        {
            return null;
        }

        int slash = userAgent.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        int end = slash + 1;
        while (end < userAgent.Length && !char.IsWhiteSpace(userAgent[end]))
        {
            end++;
        }

        return CodexCliVersion.TryParse(userAgent[(slash + 1)..end], out CodexCliVersion? version) ? version : null;
    }

    internal static string DescribeUnsupportedVersion(CodexCliVersion? version, bool isLocal)
    {
        string detected = version is null ? "an unknown version" : $"version {version}";
        string action = isLocal
            ? $"Install Codex CLI {SupportedCodexVersions.Recommended} as described in the CLI setup guide, or select a supported executable, then connect again."
            : $"Update the remote app-server to Codex CLI {SupportedCodexVersions.Recommended}, then connect again. The extension does not update a server.";
        return $"This extension requires Codex CLI {SupportedCodexVersions.Minimum} or later (recommended {SupportedCodexVersions.Recommended}); the app-server reported {detected}. {action}";
    }

    private static ThreadReadStateSnapshot ReadThreadReadState(JsonElement container, string propertyName)
        => container.TryGetProperty(propertyName, out JsonElement value)
            ? ReadThreadReadState(value)
            : new() { Kind = ThreadReadStateKind.Unavailable };

    private static ThreadReadStateSnapshot ReadThreadReadState(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new() { Kind = ThreadReadStateKind.Unavailable };
        }

        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("revision", out JsonElement revisionValue)
            || GetBoundedString(revisionValue, MaxAttachmentIdentityBytes) is not { } revision
            || !value.TryGetProperty("firstUnread", out JsonElement firstUnread))
        {
            return new() { Kind = ThreadReadStateKind.Invalid };
        }

        if (firstUnread.ValueKind == JsonValueKind.Null)
        {
            return new() { Kind = ThreadReadStateKind.Read, Revision = revision };
        }

        if (firstUnread.ValueKind != JsonValueKind.Object
            || !firstUnread.TryGetProperty("type", out JsonElement typeValue)
            || typeValue.ValueKind != JsonValueKind.String)
        {
            return new() { Kind = ThreadReadStateKind.Invalid };
        }

        return typeValue.GetString() switch
        {
            "threadStart" => new() { Kind = ThreadReadStateKind.UnreadThreadStart, Revision = revision },
            "turn" when GetBoundedString(firstUnread, "turnId", MaxAttachmentIdentityBytes) is { } turnId
                => new() { Kind = ThreadReadStateKind.UnreadTurn, Revision = revision, TurnId = turnId },
            _ => new() { Kind = ThreadReadStateKind.Invalid },
        };
    }

    private static bool TryReadThreadReadStateConflict(JsonElement? errorData, out ThreadReadStateSnapshot state)
    {
        state = new() { Kind = ThreadReadStateKind.Unavailable };
        if (errorData is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("reason", out JsonElement reason)
            || reason.ValueKind != JsonValueKind.String
            || !string.Equals(reason.GetString(), "readStateConflict", StringComparison.Ordinal))
        {
            return false;
        }

        state = ReadThreadReadState(data, "readState");
        return true;
    }

    public Task<ThreadSummary> StartThreadAsync(CancellationToken cancellationToken)
        => StartThreadAsync(null, cancellationToken);

    public async Task<ThreadSummary> StartThreadAsync(string? modelProviderId, CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        string? normalizedProviderId = NormalizeOptionalProviderId(modelProviderId);
        await EnsureCredentialReadyForProviderAsync(context, normalizedProviderId, cancellationToken).ConfigureAwait(false);
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["cwd"] = MapLocalPathForServer(options.WorkingDirectory),
        };
        if (context.ExperimentalApi)
        {
            parameters["historyMode"] = "paginated";
        }
        if (normalizedProviderId is not null)
        {
            parameters["modelProvider"] = normalizedProviderId;
        }
        using ThreadSelectionLease permissionSelection = BeginThreadSelection(context);
        JsonElement result = await SendAsync("thread/start", parameters, cancellationToken, credentialAlreadyChecked: true).ConfigureAwait(false);
        ReadEffectiveTurnSettings(result, out string? reasoningEffort, out string? serviceTier);
        string? threadId = GetString(result.GetProperty("thread"), "id");
        if (!IsValidPermissionThreadId(threadId))
        {
            throw new InvalidOperationException("The new conversation reported an invalid ID.");
        }
        lock (turnStateLock)
        {
            EffectiveThreadPermissions permissions = CompleteThreadSelectionLocked(context, threadId, result, permissionSelection.Revision);
            ThreadSummary summary = ReadThread(result.GetProperty("thread"), permissions.Approval, reasoningEffort, serviceTier);
            ResetTurnStateForThread(summary.Id);
            activeProviderThread = summary;
            ActiveThreadId = summary.Id;
            effectiveThreadPermissions = permissions;
            EffectiveReasoningEffort = reasoningEffort;
            EffectiveServiceTier = serviceTier;
            effectiveThreadModelId = summary.EffectiveModelId ?? ReadEffectiveModelId(result);
            activeThreadInheritsDefaultModel = effectiveThreadModelId is null;
            return summary;
        }
    }

    public async Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken)
    {
        AccountStatusReadLease readLease = BeginAccountStatusRead();
        try
        {
            var checking = new AccountStatus { State = AccountState.Checking };
            await EmitAccountStatusAsync(
                checking,
                cancellationToken,
                () => IsLatestAccountStatusRead(readLease)).ConfigureAwait(false);

            await accountStatusReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            (AccountStatus Status, SecuritySetupReadRequest? PendingRead, bool IsCurrentResult, bool AllowRetiredContext) result;
            bool shouldPublish;
            try
            {
                result = await GetAccountStatusCoreAsync(readLease.Generation, cancellationToken).ConfigureAwait(false);

                if (result.PendingRead is { } pendingRead)
                {
                    Task completion = CompleteAccountSecuritySetupNoticeReadAsync(
                        pendingRead.Context,
                        pendingRead.AccountId,
                        pendingRead.UserId,
                        pendingRead.Generation);
                    lock (pendingRead.Context.SecuritySetupGate)
                    {
                        pendingRead.Context.SecuritySetupReadTask = completion;
                    }
                }

                shouldPublish = result.IsCurrentResult
                    && IsAccountStatusPublicationCurrent(readLease, result.AllowRetiredContext);

                result.Status = GetLatestAccountStatusSnapshot(readLease, result.Status);
            }
            finally
            {
                accountStatusReadGate.Release();
            }

            if (shouldPublish)
            {
                await EmitAccountStatusAsync(
                    result.Status,
                    cancellationToken,
                    () => IsAccountStatusPublicationCurrent(
                        readLease,
                        result.AllowRetiredContext,
                        result.Status.SnapshotRevision)).ConfigureAwait(false);
            }

            result.Status = GetLatestAccountStatusSnapshot(readLease, result.Status);
            return result.Status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkAccountStatusRestorePending(readLease);
            if (ExecutionContext.IsFlowSuppressed())
            {
                _ = Task.Run(
                    () => RestoreAccountStatusAfterCanceledReadSafelyAsync(readLease),
                    CancellationToken.None);
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(
                        () => RestoreAccountStatusAfterCanceledReadSafelyAsync(readLease),
                        CancellationToken.None);
                }
            }

            throw;
        }
        finally
        {
            EndAccountStatusRead(readLease);
        }
    }

    private async Task<(AccountStatus Status, SecuritySetupReadRequest? PendingRead, bool IsCurrentResult, bool AllowRetiredContext)> GetAccountStatusCoreAsync(long readGeneration, CancellationToken cancellationToken)
    {
        ConnectionContext? observedContext = null;
        try
        {
            ConnectionContext context = RequireContext();
            observedContext = context;
            long announcementAccountEpoch;
            lock (context.SecuritySetupGate)
            {
                announcementAccountEpoch = context.AnnouncementAccountEpoch;
            }

            JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
                "account/read",
                new { refreshToken = false },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            AccountStatus status = ReadAccountStatus(result);
            if (context.ExperimentalApi)
            {
                status = await PopulateWorkspaceNameAsync(context, status, cancellationToken).ConfigureAwait(false);
                EnsureCurrent(context);
            }
            WorkerDiagnostics.Write($"account status read completed state={status.State} plan={status.PlanType ?? "none"}");

            // The owner's first read records its account fingerprint. A later read that returns a
            // different account is an owner boundary: the new account's status is never published
            // under the old owner.
            status.RecoveryOwnerIdentity = ComputeRecoveryOwnerIdentity(result);
            string fingerprint = ComputeAccountFingerprint(result, context);
            string? recorded = context.AccountFingerprint;
            if (recorded is null)
            {
                context.AccountFingerprint = fingerprint;
            }
            else if (!string.Equals(recorded, fingerprint, StringComparison.Ordinal))
            {
                WorkerDiagnostics.Write("account identity changed; retiring the owner");
                bool confirmedLogout = context.LogoutRequested && status.State == AccountState.SignedOut;
                if (confirmedLogout)
                {
                    context.ConfirmLogout();
                }

                invalidatedAccountState = confirmedLogout ? AccountState.SignedOut : AccountState.Unavailable;
                invalidatedByOwnerAction = confirmedLogout || context.WorkspaceSwitchRequested;
                await InvalidateOwnerPartitionAsync(context, cancellationToken).ConfigureAwait(false);
                var changed = new AccountStatus
                {
                    State = AccountState.Unavailable,
                    Message = "The account changed. Reconnect to confirm the active account.",
                };
                bool changedStatusAccepted = TryUpdateLatestAccountStatus(context, changed, readGeneration, out AccountStatus currentStatus);
                return (currentStatus, null, changedStatusAccepted, true);
            }

            string? currentAccountId = ReadWorkspaceAccountId(result);
            if (string.IsNullOrWhiteSpace(currentAccountId))
            {
                currentAccountId = null;
            }

            string? currentUserId = GetString(result, "userId");
            if (string.IsNullOrWhiteSpace(currentUserId))
            {
                currentUserId = null;
            }
            bool startSecuritySetupRead;
            long securitySetupReadGeneration = 0;
            lock (context.SecuritySetupGate)
            {
                bool securityIdentityChanged = !string.Equals(context.SecuritySetupAccountId, currentAccountId, StringComparison.Ordinal)
                    || !string.Equals(context.SecuritySetupUserId, currentUserId, StringComparison.Ordinal);
                if (securityIdentityChanged)
                {
                    Interlocked.Increment(ref context.SecuritySetupReadGeneration);
                    context.SecuritySetupAccountId = currentAccountId;
                    context.SecuritySetupUserId = currentUserId;
                    context.SecuritySetupNotice = null;
                    context.PendingSecuritySetupNotice = null;
                    context.SecuritySetupReadAttempted = false;
                    context.SecuritySetupReadAttemptCount = 0;
                    context.SecuritySetupReadInProgress = false;
                }

                startSecuritySetupRead = status.State == AccountState.SignedIn
                    && context.FeatureTier >= CodexFeatureTier.Baseline
                    && currentAccountId is not null
                    && currentUserId is not null
                    && !context.SecuritySetupReadAttempted
                    && context.SecuritySetupReadAttemptCount < MaxSecuritySetupReadAttemptsPerIdentity;
                if (startSecuritySetupRead)
                {
                    context.SecuritySetupReadAttempted = true;
                    context.SecuritySetupReadAttemptCount++;
                    context.SecuritySetupReadInProgress = true;
                    securitySetupReadGeneration = Interlocked.Increment(ref context.SecuritySetupReadGeneration);
                }

                status.SecuritySetupNotice = status.State == AccountState.SignedIn
                    ? context.SecuritySetupNotice
                    : null;
            }

            SecuritySetupReadRequest? pendingRead = startSecuritySetupRead
                && currentAccountId is { } expectedAccountId
                && currentUserId is { } expectedUserId
                    ? new SecuritySetupReadRequest(
                        context,
                        expectedAccountId,
                        expectedUserId,
                        securitySetupReadGeneration)
                    : null;

            bool accepted = TryUpdateLatestAccountStatus(context, status, readGeneration, out AccountStatus updatedStatus);
            bool followUpWorkspaceAccountRead = false;
            if (accepted)
            {
                lock (context.SecuritySetupGate)
                {
                    if (IsCurrent(context) && announcementAccountEpoch == context.AnnouncementAccountEpoch
                        && readGeneration == Interlocked.Read(ref accountStatusReadGeneration))
                    {
                        if (status.State == AccountState.SignedIn)
                        {
                            // A missing identity permits session-only dismissal.
                            context.Announcements.SetOwner(status.RecoveryOwnerIdentity, suspend: false);
                        }
                        else if (status.State == AccountState.SignedOut)
                        {
                            context.Announcements.SetOwner(null, suspend: true);
                        }
                    }
                    else if (IsCurrent(context)
                        && status.State == AccountState.SignedIn
                        && announcementAccountEpoch != context.AnnouncementAccountEpoch
                        && readGeneration == Interlocked.Read(ref accountStatusReadGeneration))
                    {
                        // account/updated can arrive before the first account/read records the
                        // fingerprint. That notification cannot start its own verification read,
                        // so queue one after this read releases accountStatusReadGate.
                        followUpWorkspaceAccountRead = true;
                    }
                }
            }

            if (followUpWorkspaceAccountRead)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await GetAccountStatusAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        WorkerDiagnostics.Write("follow-up account read after an update failed", ex);
                    }
                }, CancellationToken.None);
            }

            return (updatedStatus, pendingRead, accepted, false);
        }
        catch (JsonRpcConnectionClosedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A request timeout also surfaces as OperationCanceledException; only the caller's own
            // cancellation may leave the status at Checking.
            var status = new AccountStatus
            {
                State = AccountState.Unavailable,
                Message = "Codex could not read the account status.",
            };
            bool accepted;
            if (observedContext is not null && IsCurrent(observedContext))
            {
                accepted = TryUpdateLatestAccountStatus(observedContext, status, readGeneration, out AccountStatus currentStatus);
                status = currentStatus;
            }
            else
            {
                accepted = readGeneration == Interlocked.Read(ref accountStatusReadGeneration);
            }

            return (status, null, accepted, false);
        }
    }

    public async Task<StartAccountLoginResult> StartAccountLoginAsync(CancellationToken cancellationToken)
    {
        WorkerDiagnostics.Write("app-server login request starting");
        ConnectionContext? context = null;
        var signingIn = new AccountStatus { State = AccountState.SigningIn };
        try
        {
            ConnectionContext activeContext = RequireContext();
            context = activeContext;
            SuspendWorkspaceAnnouncements(activeContext);
            await accountStatusReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureCurrent(activeContext);
                InvalidatePendingSecuritySetupRead(activeContext);
            }
            finally
            {
                accountStatusReadGate.Release();
            }

            await EmitAccountStatusAsync(signingIn, cancellationToken, () => IsCurrent(activeContext)).ConfigureAwait(false);
            EnsureCurrent(activeContext);

            JsonElement result = await activeContext.Connection.SendRequestAsync(
                "account/login/start",
                new { type = "chatgpt" },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(activeContext);
            string? loginId = GetString(result, "loginId");
            string? authUrl = GetString(result, "authUrl");
            if (!string.Equals(GetString(result, "type"), "chatgpt", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(loginId)
                || !IsSecureAbsoluteUrl(authUrl))
            {
                var unavailable = new AccountStatus
                {
                    State = AccountState.Unavailable,
                    Message = "Codex returned an invalid ChatGPT sign-in response.",
                };
                await EmitAccountStatusAsync(unavailable, CancellationToken.None, () => IsCurrent(activeContext)).ConfigureAwait(false);
                WorkerDiagnostics.Write("app-server login response rejected");
                return new StartAccountLoginResult { Status = unavailable };
            }

            activeContext.PendingLoginId = loginId;
            WorkerDiagnostics.Write("app-server login response accepted");
            return new StartAccountLoginResult
            {
                Status = signingIn,
                LoginId = loginId,
                AuthUrl = authUrl,
            };
        }
        catch (JsonRpcConnectionClosedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (context is not null && !IsCurrent(context))
            {
                throw;
            }

            WorkerDiagnostics.Write("app-server login request failed", ex);
            var unavailable = new AccountStatus
            {
                State = AccountState.Unavailable,
                Message = "Codex could not start ChatGPT sign-in.",
            };
            Func<bool>? shouldPublish = context is { } currentContext
                ? () => IsCurrent(currentContext)
                : null;
            await EmitAccountStatusAsync(unavailable, CancellationToken.None, shouldPublish).ConfigureAwait(false);
            return new StartAccountLoginResult { Status = unavailable };
        }
    }

    public async Task<AccountStatus> LogoutAccountAsync(CancellationToken cancellationToken)
    {
        WorkerDiagnostics.Write("app-server logout request starting");
        ConnectionContext? logoutContext = null;
        bool logoutRequestStarted = false;
        try
        {
            ConnectionContext context = RequireContext();
            logoutContext = context;
            SuspendWorkspaceAnnouncements(context);

            // An account notification for this logout can be processed before the response. Marking
            // the request first lets that path retire the owner as the owner's own logout.
            await accountStatusReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureCurrent(context);
                InvalidatePendingSecuritySetupRead(context);
                context.BeginLogoutRequest();
            }
            finally
            {
                accountStatusReadGate.Release();
            }
            logoutRequestStarted = true;
            EnsureCurrent(context);
            await context.Connection.SendRequestAsync(
                "account/logout",
                new { },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            // A replacement connection can clear the session-wide flags before this response arrives.
            if (!IsCurrent(context) && context.OwnerInvalidated && context.LogoutConfirmed)
            {
                WorkerDiagnostics.Write("app-server logout request completed after its notification");
                return new AccountStatus { State = AccountState.SignedOut };
            }

            EnsureCurrent(context);
            context.ConfirmLogout();
            invalidatedAccountState = AccountState.SignedOut;
            invalidatedByOwnerAction = true;
            await InvalidateOwnerPartitionAsync(context, cancellationToken).ConfigureAwait(false);
            WorkerDiagnostics.Write("app-server logout request completed");
            var signedOut = new AccountStatus { State = AccountState.SignedOut };
            await EmitAccountStatusAsync(signedOut, CancellationToken.None).ConfigureAwait(false);
            return signedOut;
        }
        catch (JsonRpcConnectionClosedException) when (
            logoutContext is { LogoutConfirmed: true })
        {
            WorkerDiagnostics.Write("app-server logout request closed after its notification");
            return new AccountStatus { State = AccountState.SignedOut };
        }
        catch (JsonRpcConnectionClosedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logoutContext is { LogoutConfirmed: true })
            {
                WorkerDiagnostics.Write("app-server logout request failed after its notification", ex);
                return new AccountStatus { State = AccountState.SignedOut };
            }

            if (logoutContext is not null && !IsCurrent(logoutContext))
            {
                throw;
            }

            WorkerDiagnostics.Write("app-server logout request failed", ex);
            var unavailable = new AccountStatus
            {
                State = AccountState.Unavailable,
                Message = "Codex could not sign out.",
            };
            await EmitAccountStatusAsync(
                unavailable,
                CancellationToken.None,
                () => logoutContext is { } currentLogoutContext && IsCurrent(currentLogoutContext)).ConfigureAwait(false);
            return unavailable;
        }
        finally
        {
            if (logoutRequestStarted)
            {
                logoutContext!.EndLogoutRequest();
            }
        }
    }

    public Task<ThreadSummary> ResumeThreadAsync(string threadId, CancellationToken cancellationToken)
        => ResumeThreadAsync(threadId, null, cancellationToken);

    public async Task<ThreadSummary> ResumeThreadAsync(string threadId, string? modelProviderId, CancellationToken cancellationToken)
    {
        if (!IsValidPermissionThreadId(threadId))
        {
            throw new ArgumentException("The conversation ID is invalid.", nameof(threadId));
        }

        ConnectionContext context = RequireContext();
        string? normalizedProviderId = NormalizeOptionalProviderId(modelProviderId);
        await EnsureCredentialReadyForProviderAsync(context, normalizedProviderId, cancellationToken).ConfigureAwait(false);
        using ThreadSelectionLease permissionSelection = BeginThreadSelection(context);
        JsonElement result = await SendAsync(
            "thread/resume",
            new { threadId, excludeTurns = true },
            cancellationToken,
            credentialAlreadyChecked: true).ConfigureAwait(false);
        ReadEffectiveTurnSettings(result, out string? reasoningEffort, out string? serviceTier);
        string? returnedThreadId = GetString(result.GetProperty("thread"), "id");
        if (!string.Equals(returnedThreadId, threadId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The resumed conversation did not match the requested conversation.");
        }

        lock (turnStateLock)
        {
            EffectiveThreadPermissions permissions = CompleteThreadSelectionLocked(context, threadId, result, permissionSelection.Revision);
            ThreadSummary summary = ReadThread(result.GetProperty("thread"), permissions.Approval, reasoningEffort, serviceTier);
            ResetTurnStateForThread(summary.Id);
            activeProviderThread = summary;
            ActiveThreadId = summary.Id;
            effectiveThreadPermissions = permissions;
            EffectiveReasoningEffort = reasoningEffort;
            EffectiveServiceTier = serviceTier;
            effectiveThreadModelId = summary.EffectiveModelId ?? ReadEffectiveModelId(result);
            summary.EffectiveModelId = effectiveThreadModelId;
            activeThreadInheritsDefaultModel = false;
            summary.HasAuthoritativeTurnSettings = true;
            return summary;
        }
    }

    public Task<ThreadPage> ListThreadsAsync(string? cursor, CancellationToken cancellationToken)
        => ListThreadsAsync(cursor, null, false, null, null, cancellationToken);

    public Task<ThreadPage> ListThreadsAsync(string? cursor, IReadOnlyList<string>? workingDirectories, CancellationToken cancellationToken)
        => ListThreadsAsync(cursor, workingDirectories, false, null, null, cancellationToken);

    public async Task<ThreadListScopesResult> GetThreadListScopesAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        var result = new ThreadListScopesResult
        {
            CurrentFolder = TryMapLocalPathForServer(options.WorkingDirectory, out string serverPath) ? serverPath : null,
        };
        if (context.IsLocal)
        {
            result.WorktreeFolders = await gitWorktreeScope.ResolveAsync(options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
        }

        return result;
    }

    public Task<ThreadPage> ListThreadsAsync(
        string? cursor,
        IReadOnlyList<string>? workingDirectories,
        bool archived,
        string? searchTerm,
        string? sectionId,
        CancellationToken cancellationToken)
        => ListThreadsAsync(cursor, workingDirectories, archived, searchTerm, sectionId, includeAttachedThreads: false, cancellationToken);

    public async Task<ThreadPage> ListThreadsAsync(
        string? cursor,
        IReadOnlyList<string>? workingDirectories,
        bool archived,
        string? searchTerm,
        string? sectionId,
        bool includeAttachedThreads,
        CancellationToken cancellationToken)
    {
        if (cursor is { Length: > 256 }) throw new ArgumentException("Thread list cursor exceeds 256 characters.", nameof(cursor));
        if (searchTerm is { Length: > 512 }) throw new ArgumentException("Thread search term exceeds 512 characters.", nameof(searchTerm));
        if (sectionId is { Length: > 256 }) throw new ArgumentException("Thread section ID exceeds 256 characters.", nameof(sectionId));
        ConnectionContext context = RequireContext();
        var parameters = new Dictionary<string, object?>
        {
            ["cursor"] = cursor,
            ["limit"] = 25,
            ["sourceKinds"] = archived ? ArchivedThreadSourceKinds : ThreadSourceKinds,
            ["archived"] = archived,
        };
        if (!string.IsNullOrWhiteSpace(searchTerm)) parameters["searchTerm"] = searchTerm.Trim();
        if (!string.IsNullOrWhiteSpace(sectionId)) parameters["sectionId"] = sectionId;
        if (includeAttachedThreads)
        {
            if (!context.ExperimentalApi || context.FeatureTier == CodexFeatureTier.Unsupported)
            {
                throw new NotSupportedException("This Codex app-server session cannot include attached conversations in a thread list.");
            }

            parameters["includeAttachedThreads"] = true;
        }

        if (workingDirectories is not null)
        {
            parameters["cwd"] = workingDirectories;
        }

        JsonElement result = await SendReadOnlyAsync("thread/list", parameters, cancellationToken).ConfigureAwait(false);
        var threads = new List<ThreadSummary>();
        if (result.TryGetProperty("data", out JsonElement data))
        {
            foreach (JsonElement thread in data.EnumerateArray())
            {
                threads.Add(ReadThread(thread));
            }
        }

        bool readStatesAvailable = false;
        var readStates = new Dictionary<string, ThreadReadStateSnapshot>(StringComparer.Ordinal);
        if (context.ExperimentalApi
            && result.TryGetProperty("readStates", out JsonElement readStatesElement)
            && readStatesElement.ValueKind == JsonValueKind.Object)
        {
            readStatesAvailable = true;
            foreach (ThreadSummary thread in threads)
            {
                if (readStatesElement.TryGetProperty(thread.Id, out JsonElement state))
                {
                    readStates[thread.Id] = ReadThreadReadState(state);
                }
                else
                {
                    readStates[thread.Id] = new() { Kind = ThreadReadStateKind.NotApplicable };
                }
            }
        }
        else if (context.ExperimentalApi
            && result.TryGetProperty("readStates", out JsonElement malformedReadStates)
            && malformedReadStates.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            readStatesAvailable = true;
            foreach (ThreadSummary thread in threads)
            {
                readStates[thread.Id] = new() { Kind = ThreadReadStateKind.Invalid };
            }
        }
        else
        {
            foreach (ThreadSummary thread in threads)
            {
                readStates[thread.Id] = new() { Kind = ThreadReadStateKind.Unavailable };
            }
        }

        return new ThreadPage
        {
            Threads = threads,
            NextCursor = GetString(result, "nextCursor"),
            ReadStatesAvailable = readStatesAvailable,
            ReadStates = readStates,
        };
    }

    public async Task<ThreadSummary> ReadThreadAsync(string threadId, CancellationToken cancellationToken)
        => (await ReadThreadWithStateAsync(threadId, cancellationToken).ConfigureAwait(false)).Thread;

    public async Task<ThreadReadResult> ReadThreadWithStateAsync(string threadId, CancellationToken cancellationToken)
    {
        ValidateHistoryId(threadId, nameof(threadId));
        ConnectionContext context = RequireContext();
        JsonElement result = await SendReadOnlyAsync(
            "thread/read",
            new { threadId, includeTurns = false },
            cancellationToken).ConfigureAwait(false);
        if (!result.TryGetProperty("thread", out JsonElement thread) || thread.ValueKind != JsonValueKind.Object)
        {
            throw InvalidHistoryResponse();
        }

        ThreadSummary summary = ReadThread(thread);
        if (!string.Equals(summary.Id, threadId, StringComparison.Ordinal))
        {
            throw InvalidHistoryResponse();
        }

        return new ThreadReadResult
        {
            Thread = summary,
            ReadState = context.ExperimentalApi
                ? ReadThreadReadState(result, "readState")
                : new() { Kind = ThreadReadStateKind.Unavailable },
        };
    }

    public async Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(
        string threadId,
        string expectedRevision,
        bool markRead,
        CancellationToken cancellationToken)
    {
        ValidateHistoryId(threadId, nameof(threadId));
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRevision);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        if (!context.ExperimentalApi)
        {
            throw new InvalidOperationException("Thread read-state operations require the experimental API connection.");
        }

        JsonElement response;
        try
        {
            response = await context.Connection.SendRequestAsync(
                "thread/readState/update",
                new
                {
                    threadId,
                    expectedRevision,
                    operation = new { type = markRead ? "read" : "unread" },
                },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is JsonRpcConnectionClosedException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A timeout or disconnect leaves the commit unknown. The update is never resent; the
            // client rereads the current receipt instead.
            WorkerDiagnostics.Write("thread/readState/update outcome unknown", exception);
            return new UpdateThreadReadStateResult
            {
                ThreadId = threadId,
                OutcomeUnknown = true,
            };
        }
        catch (JsonRpcRemoteException exception) when (
            exception.Code == -32600
            && TryReadThreadReadStateConflict(exception.ErrorData, out ThreadReadStateSnapshot conflictState))
        {
            EnsureCurrent(context);
            if (conflictState.Kind is ThreadReadStateKind.Invalid or ThreadReadStateKind.Unavailable)
            {
                conflictState = (await ReadThreadWithStateAsync(threadId, cancellationToken).ConfigureAwait(false)).ReadState;
            }

            return new UpdateThreadReadStateResult
            {
                ThreadId = threadId,
                Conflict = true,
                State = conflictState,
            };
        }

        EnsureCurrent(context);
        ThreadReadStateSnapshot state = ReadThreadReadState(response, "readState");
        if (state.Kind is ThreadReadStateKind.Invalid or ThreadReadStateKind.Unavailable)
        {
            state = (await ReadThreadWithStateAsync(threadId, cancellationToken).ConfigureAwait(false)).ReadState;
        }

        return new UpdateThreadReadStateResult
        {
            ThreadId = threadId,
            Succeeded = true,
            State = state,
        };
    }

    public async Task<ThreadTurnsPage> ListThreadTurnsAsync(
        string threadId,
        string? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ValidateHistoryId(threadId, nameof(threadId));
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        int boundedLimit = Math.Clamp(limit, 1, MaxHistoryPageTurns);
        JsonElement result = await SendReadOnlyAsync(
            "thread/turns/list",
            new { threadId, cursor, limit = boundedLimit, itemsView = "summary", sortDirection = "desc" },
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        JsonElement data = RequireArray(result, "data");
        var turns = new List<ThreadTurnSummary>(Math.Min(data.GetArrayLength(), boundedLimit));
        foreach (JsonElement turn in data.EnumerateArray())
        {
            string? id = GetBoundedString(turn, "id", MaxAttachmentIdentityBytes);
            string? status = GetBoundedString(turn, "status", 64);
            if (id is null || status is null)
            {
                continue;
            }

            string? errorReason = ReadTurnErrorReason(turn, FeatureTier);
            bool hasError = turn.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.Object;
            turns.Add(new ThreadTurnSummary
            {
                Id = id,
                Status = status,
                StartedAt = GetInt64(turn, "startedAt"),
                CompletedAt = GetInt64(turn, "completedAt"),
                ErrorReason = errorReason,
                ErrorText = status == "failed" || hasError ? BuildTurnErrorText(turn, errorReason) : null,
            });
            if (IsBusyTurnStatus(status))
            {
                mcpToolCallProgress.OnTurnStarted(context.Generation, context.OwnerGeneration, threadId, id);
            }
            else if (status is "completed" or "interrupted" or "failed")
            {
                mcpToolCallProgress.OnTurnCompleted(context.Generation, context.OwnerGeneration, threadId, id);
            }

            if (turns.Count == boundedLimit)
            {
                break;
            }
        }

        return new ThreadTurnsPage
        {
            Turns = turns,
            NextCursor = ReadOptionalCursor(result),
        };
    }

    public async Task<ThreadItemsPage> ListThreadItemsAsync(
        string threadId,
        string? turnId,
        ThreadItemCursor? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ValidateHistoryId(threadId, nameof(threadId));
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        int boundedLimit = Math.Clamp(limit, 1, MaxHistoryPageItems);
        object? wireCursor = cursor?.Kind switch
        {
            null => null,
            ThreadItemCursorKind.Opaque => ValidateCursor(cursor.Value),
            ThreadItemCursorKind.ExclusiveItem => CreateItemAnchor(cursor, turnId),
            _ => throw new ArgumentOutOfRangeException(nameof(cursor)),
        };
        if (cursor?.Kind == ThreadItemCursorKind.ExclusiveItem
            && (string.IsNullOrWhiteSpace(turnId) || !string.Equals(cursor.TurnId, turnId, StringComparison.Ordinal)))
        {
            throw new ArgumentException("An item anchor requires the matching turnId.", nameof(cursor));
        }

        JsonElement result = await SendReadOnlyAsync(
            "thread/items/list",
            new { threadId, turnId, cursor = wireCursor, limit = boundedLimit, sortDirection = "desc" },
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        JsonElement data = RequireArray(result, "data");
        var items = new List<ThreadHistoryItem>(Math.Min(data.GetArrayLength(), boundedLimit));
        foreach (JsonElement entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("item", out JsonElement item)
                || item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? id = GetBoundedString(item, "id", MaxAttachmentIdentityBytes);
            string? itemType = GetBoundedString(item, "type", 64);
            string? itemTurnId = GetBoundedString(entry, "turnId", MaxAttachmentIdentityBytes);
            if (id is null || itemType is null || itemTurnId is null)
            {
                continue;
            }

            // A per-turn page must only contain items for the requested turn. Mismatched
            // entries are untrusted server data and must not leak into another turn.
            if (turnId is not null && !string.Equals(itemTurnId, turnId, StringComparison.Ordinal))
            {
                continue;
            }

            DeliveredPromptHistoryProjection? deliveredPrompt = itemType == "functionCallOutput"
                ? DeliveredPromptHistoryProjectionReader.Read(item, GetBoundedString(item, "output", MaxHistoryTextBytes))
                : null;
            AgentMessageDisplayDecision? displayDecision = itemType == "agentMessage"
                ? ReadAgentMessageDisplayDecision(item, context.FeatureTier)
                : null;
            string? rawHistoryText = deliveredPrompt is { } promptProjection
                ? promptProjection.Text
                : ReadHistoryText(item, itemType);
            string? displayHistoryText = rawHistoryText is null
                ? null
                : ProjectHistoryDisplayText(itemType, rawHistoryText, displayDecision);
            var historyItem = new ThreadHistoryItem
            {
                Id = id,
                TurnId = itemTurnId,
                Type = itemType,
                Text = displayHistoryText is null ? null : redactor.Redact(displayHistoryText),
                AgentMessageDisplayDecision = displayDecision,
                FileEnvironment = itemType == "agentMessage" ? ReadMessageFileEnvironment(item) : null,
                PromptKind = deliveredPrompt?.Kind ?? ThreadHistoryPromptKind.None,
                PromptSourceThreadId = deliveredPrompt?.SourceThreadId is { } historySourceThreadId
                    && Encoding.UTF8.GetByteCount(historySourceThreadId) <= MaxAttachmentIdentityBytes
                        ? redactor.Redact(historySourceThreadId)
                        : null,
                IsSteer = GetBoolean(item, "isSteer") == true,
                StartedAtMs = GetInt64(item, "startedAtMs") ?? GetInt64(entry, "startedAtMs"),
                CompletedAtMs = GetInt64(item, "completedAtMs") ?? GetInt64(entry, "completedAtMs"),
            };
            if (itemType == "mcpToolCall")
            {
                string? toolStatus = GetBoundedString(item, "status", 64);
                if (toolStatus == "inProgress")
                {
                    historyItem.IsActiveMcpToolCall = mcpToolCallProgress.TryRestoreActiveMcpToolCall(
                        context.Generation,
                        context.OwnerGeneration,
                        threadId,
                        itemTurnId,
                        id,
                        out string? progressText);
                    historyItem.McpToolCallProgressText = progressText;
                    if (historyItem.IsActiveMcpToolCall)
                    {
                        historyItem.Text = LocalizedStrings.Get("McpTool.Started");
                    }
                }
                else if (toolStatus is "completed" or "failed")
                {
                    mcpToolCallProgress.OnItemCompleted(
                        context.Generation,
                        context.OwnerGeneration,
                        threadId,
                        itemTurnId,
                        id);
                }
            }

            if (itemType == "plan")
            {
                MarkPlanFinalized(context.Generation, threadId, itemTurnId, id);
                historyItem.Plan = new TurnPlanSnapshot
                {
                    ThreadId = threadId,
                    TurnId = itemTurnId,
                    Steps = Array.Empty<PlanStepInfo>(),
                    Explanation = historyItem.Text,
                    IsComplete = true,
                };
            }

            historyItem.Parts = deliveredPrompt is not null || displayDecision is { Mode: not AgentMessageDisplayMode.Show }
                ? []
                : await ProjectHistoryPartsAsync(context, item, itemType, rawHistoryText, cancellationToken).ConfigureAwait(false);
            items.Add(historyItem);
            if (items.Count == boundedLimit)
            {
                break;
            }
        }

        return new ThreadItemsPage
        {
            Items = items,
            NextCursor = ReadOptionalCursor(result),
        };
    }

    public async Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(
        string threadId,
        string? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ValidateHistoryId(threadId, nameof(threadId));
        int boundedLimit = Math.Clamp(limit, 1, MaxAttachmentPageSize);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        JsonElement result = await SendReadOnlyAsync(
            "thread/attachment/list",
            new { threadId, cursor, limit = boundedLimit },
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        JsonElement data = RequireArray(result, "data");
        var attachments = new List<ThreadAttachmentMetadata>(Math.Min(data.GetArrayLength(), boundedLimit));
        int rejectedEntryCount = 0;
        foreach (JsonElement attachment in data.EnumerateArray())
        {
            if (attachment.ValueKind != JsonValueKind.Object)
            {
                rejectedEntryCount++;
                continue;
            }

            string? id = GetBoundedString(attachment, "id", MaxAttachmentIdentityBytes);
            string? attachmentType = GetBoundedString(attachment, "attachmentType", MaxAttachmentIdentityBytes);
            string? identityKey = GetBoundedString(attachment, "identityKey", MaxAttachmentIdentityBytes);
            long? createdAt = GetInt64(attachment, "createdAt");
            if (id is null || attachmentType is null || identityKey is null || createdAt is null)
            {
                rejectedEntryCount++;
                continue;
            }

            ThreadAttachmentMetadata projected = ProjectSavedAttachment(context, attachment);
            projected.Id = id;
            projected.AttachmentType = attachmentType;
            projected.IdentityKey = identityKey;
            projected.CreatedAt = createdAt.Value;
            projected.UnavailableReason = projected.IsKnownPayload
                ? projected.UnavailableReason
                : "The saved attachment payload is unknown or cannot be safely mapped for this connection.";
            attachments.Add(projected);
            if (attachments.Count == boundedLimit || attachments.Count == MaxAttachmentsPerThread)
            {
                break;
            }
        }

        return new ThreadAttachmentsPage
        {
            Attachments = attachments,
            NextCursor = ReadOptionalCursor(result),
            RejectedEntryCount = rejectedEntryCount,
        };
    }

    public Task<ListModelsResult> ListModelsAsync(CancellationToken cancellationToken)
        => ListModelsAsync(null, cancellationToken);

    public async Task<ListModelsResult> ListModelsAsync(string? modelProviderId, CancellationToken cancellationToken)
    {
        WorkerDiagnostics.Write("app-server model list request starting");
        string? normalizedProviderId = NormalizeOptionalProviderId(modelProviderId);
        try
        {
            ConnectionContext context = RequireContext();
            await EnsureCredentialReadyForProviderAsync(context, normalizedProviderId, cancellationToken).ConfigureAwait(false);
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal) { ["includeHidden"] = true };
            if (normalizedProviderId is not null)
            {
                parameters["modelProvider"] = normalizedProviderId;
            }
            JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
                "model/list",
                parameters,
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            ListModelsResult models = ReadModelsResult(result);
            WorkerDiagnostics.Write($"app-server model list request completed count={models.Models.Count}");
            return models;
        }
        catch (OperationCanceledException ex)
        {
            WorkerDiagnostics.Write("app-server model list request canceled", ex);
            throw;
        }
        catch (JsonRpcConnectionClosedException)
        {
            throw;
        }
    }

    public async Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(CancellationToken cancellationToken)
    {
        const string method = "permissionProfile/list";
        if (!options.ExperimentalApi)
        {
            return Unsupported<ListPermissionProfilesResult>(
                "Permission profiles require the experimental app-server API.");
        }

        var profiles = new List<PermissionProfileInfo>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        bool truncated = false;

        for (int page = 0; page < MaxPermissionProfilePages; page++)
        {
            JsonElement result = await SendRequiredOperationAsync(
                method,
                new { cwd = MapLocalPathForServer(options.WorkingDirectory), cursor, limit = PermissionProfilePageSize },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);

            bool pageWasTruncated = ReadPermissionProfiles(result, profiles, seenIds);
            if (profiles.Count >= MaxPermissionProfiles)
            {
                truncated = pageWasTruncated || GetString(result, "nextCursor") is not null;
                break;
            }

            string? rawNextCursor = GetString(result, "nextCursor");
            if (rawNextCursor is null)
            {
                break;
            }

            string? nextCursor = NormalizeCursor(rawNextCursor);
            if (nextCursor is null)
            {
                truncated = true;
                break;
            }

            if (!seenCursors.Add(nextCursor))
            {
                truncated = true;
                break;
            }

            cursor = nextCursor;
            if (page == MaxPermissionProfilePages - 1)
            {
                truncated = true;
            }
        }

        return new ListPermissionProfilesResult
        {
            Profiles = profiles,
            IsTruncated = truncated,
        };
    }

    public async Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        string? normalizedProviderId = NormalizeOptionalProviderId(request.ModelProviderId);
        await EnsureCredentialReadyForProviderAsync(context, normalizedProviderId, cancellationToken).ConfigureAwait(false);
        ValidateTurnApprovalOverrides(request);
        if (request.Skill is not null)
        {
            await ValidateSkillInvocationAsync(request.Skill, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
        }

        await ValidateTurnInputModelAsync(context, request, cancellationToken).ConfigureAwait(false);
        List<object> input = BuildTurnInput(request);
        var parameters = new Dictionary<string, object?>
        {
            ["threadId"] = request.ThreadId,
            ["input"] = input,
        };
        AddOptional(parameters, "model", request.Model);
        AddOptional(parameters, "approvalPolicy", request.ApprovalPolicy);
        AddOptional(parameters, "approvalsReviewer", request.ApprovalsReviewer);
        if (request.SandboxMode is not null)
        {
            parameters["sandboxPolicy"] = new { type = request.SandboxMode };
        }

        AddOptional(parameters, "permissions", request.Permissions);
        if (request.HasEffort)
        {
            parameters["effort"] = request.Effort;
        }

        if (request.HasServiceTier)
        {
            parameters["serviceTier"] = request.ServiceTier;
        }

        // turn/start.collaborationMode is experimental: the app-server rejects it unless the
        // connection negotiated experimentalApi. Default mode needs no override there.
        if (request.CollaborationMode is not null && !options.ExperimentalApi)
        {
            if (!string.Equals(request.CollaborationMode.Mode, "default", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Plan mode requires the experimental app-server API. Enable Experimental API and reconnect.");
            }
        }
        else if (request.CollaborationMode is not null)
        {
            var collaborationSettings = new Dictionary<string, object?>
            {
                ["model"] = request.CollaborationMode.Model,
            };
            if (request.HasEffort)
            {
                collaborationSettings["reasoning_effort"] = request.CollaborationMode.ReasoningEffort;
            }

            AddOptional(
                collaborationSettings,
                "developer_instructions",
                request.CollaborationMode.DeveloperInstructions);
            parameters["collaborationMode"] = new Dictionary<string, object?>
            {
                ["mode"] = request.CollaborationMode.Mode,
                ["settings"] = collaborationSettings,
            };
        }

        lock (turnStateLock)
        {
            EnsureCurrent(context);
            if (pendingTurnThreadId is not null || threadMutationsInFlight.Contains((context.Generation, request.ThreadId)))
            {
                throw new InvalidOperationException("A turn start is in progress or a conversation operation is running.");
            }

            if (IsMcpLoginStartingLocked(context))
            {
                throw new InvalidOperationException("MCP sign-in is starting. Wait for it to finish before starting a turn.");
            }

            pendingTurnThreadId = request.ThreadId;
            pendingTurnCompletionObserved = false;
            pendingTurnStartsWithUnconfirmedTurn = string.Equals(
                unconfirmedTurnThreadId, request.ThreadId, StringComparison.Ordinal);
            pendingTurnPreexistingBusyTurns.Clear();
            if (knownBusyTurnsByThread.TryGetValue((context.Generation, request.ThreadId), out HashSet<BusyTurnIdentity>? knownBusyTurns))
            {
                pendingTurnPreexistingBusyTurns.UnionWith(knownBusyTurns);
            }
        }

        string? startedTurnId;
        bool requestMayHaveBeenDispatched = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EffectiveApprovalState? invalidatedPermissions = null;
            if (request.ApprovalPolicy is not null || request.ApprovalsReviewer is not null
                || request.SandboxMode is not null || request.Permissions is not null)
            {
                lock (turnStateLock)
                {
                    EnsureCurrent(context);
                    invalidatedPermissions = InvalidateThreadPermissionsForDispatchLocked(context, request.ThreadId);
                }
            }

            requestMayHaveBeenDispatched = true;
            Task<JsonElement> responseTask = context.Connection.SendRequestAsync(
                "turn/start",
                parameters,
                TimeSpan.FromSeconds(60),
                cancellationToken);
            if (invalidatedPermissions is not null && EffectiveApprovalStateChanged is not null)
            {
                try
                {
                    await EffectiveApprovalStateChanged(invalidatedPermissions, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    WorkerDiagnostics.Write("effective approval invalidation observer failed after turn dispatch", exception);
                }
            }

            JsonElement result = await responseTask.ConfigureAwait(false);
            if (!IsCurrent(context))
            {
                throw new JsonRpcConnectionClosedException("The app-server connection generation changed while starting the turn.");
            }

            startedTurnId = result.GetProperty("turn").GetProperty("id").GetString();
            lock (turnStateLock)
            {
                if (!IsCurrent(context))
                {
                    throw new JsonRpcConnectionClosedException("The app-server connection generation changed while starting the turn.");
                }

                ActiveThreadId = request.ThreadId;
                ActivateThreadPermissionsLocked(context, request.ThreadId);
                ClearUnconfirmedTurnLocked(request.ThreadId);
                // A completion notification may legally race the response to turn/start.
                // Never resurrect a turn that the server has already completed.
                string? startedRootTurnId = GetString(result.GetProperty("turn"), "rootTurnId");
                if (startedTurnId is not null
                    && !IsTurnCompletedLocked(context.Generation, request.ThreadId, startedTurnId, startedRootTurnId))
                {
                    ActiveTurnId = startedTurnId;
                    activeRootTurnId = startedRootTurnId;
                }
                else
                {
                    ActiveTurnId = null;
                    activeRootTurnId = null;
                }
            }
        }
        catch (JsonRpcRemoteException)
        {
            // The server explicitly rejected the turn.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (requestMayHaveBeenDispatched)
            {
                lock (turnStateLock)
                {
                    bool targetTurnIsActive = ActiveTurnId is not null
                        && string.Equals(ActiveThreadId, request.ThreadId, StringComparison.Ordinal);
                    bool completedDuringDispatch = pendingTurnCompletionObserved
                        && string.Equals(pendingTurnThreadId, request.ThreadId, StringComparison.Ordinal);
                    if (IsCurrent(context) && !targetTurnIsActive && !completedDuringDispatch)
                    {
                        unconfirmedTurnThreadId = request.ThreadId;
                    }
                }
            }

            throw;
        }
        catch (Exception ex)
        {
            lock (turnStateLock)
            {
                bool targetTurnIsActive = ActiveTurnId is not null
                    && string.Equals(ActiveThreadId, request.ThreadId, StringComparison.Ordinal);
                bool completedDuringDispatch = pendingTurnCompletionObserved
                    && string.Equals(pendingTurnThreadId, request.ThreadId, StringComparison.Ordinal);
                if (IsCurrent(context) && !targetTurnIsActive && !completedDuringDispatch)
                {
                    unconfirmedTurnThreadId = request.ThreadId;
                }
            }

            throw new TurnStartOutcomeUnknownException(ex);
        }
        finally
        {
            lock (turnStateLock)
            {
                if (IsCurrent(context) && string.Equals(pendingTurnThreadId, request.ThreadId, StringComparison.Ordinal))
                {
                    pendingTurnThreadId = null;
                    pendingTurnCompletionObserved = false;
                    pendingTurnStartsWithUnconfirmedTurn = false;
                    pendingTurnPreexistingBusyTurns.Clear();
                }
            }
        }

        if (request.HasEffort)
        {
            EffectiveReasoningEffort = request.Effort;
        }

        if (request.HasServiceTier)
        {
            EffectiveServiceTier = request.ServiceTier;
        }

        return startedTurnId ?? string.Empty;
    }

    private static void AddOptional(Dictionary<string, object?> values, string name, object? value)
    {
        if (value is not null)
        {
            values[name] = value;
        }
    }

    public async Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken)
    {
        if (!string.Equals(ActiveTurnId, request.ExpectedTurnId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The expected turn is no longer active.");
        }

        JsonElement result = await SendAsync(
            "turn/steer",
            new
            {
                threadId = request.ThreadId,
                expectedTurnId = request.ExpectedTurnId,
                input = new[] { new { type = "text", text = request.Text } },
            },
            cancellationToken).ConfigureAwait(false);
        return GetString(result, "turnId") ?? request.ExpectedTurnId;
    }

    public async Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken)
    {
        // Not credential-gated: a turn already running must stay stoppable when gateway
        // authorization lapses mid-turn.
        ConnectionContext context = RequireContext();

        // Record when the user asked to stop, so the diagnostics log shows how long the server took
        // to acknowledge the request and to actually end the turn.
        long requestedAt = timeProvider.GetTimestamp();
        var key = new TurnKey(context.Generation, request.ThreadId, request.TurnId);
        lock (turnStateLock)
        {
            interruptRequestedAt[key] = requestedAt;
        }

        WorkerDiagnostics.Write($"turn/interrupt requested thread={request.ThreadId} turn={request.TurnId}");
        try
        {
            await context.Connection.SendRequestAsync(
                "turn/interrupt",
                new { threadId = request.ThreadId, turnId = request.TurnId },
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write(
                $"turn/interrupt failed turn={request.TurnId} elapsedMs={ElapsedMilliseconds(requestedAt)}",
                ex);
            throw;
        }

        WorkerDiagnostics.Write(
            $"turn/interrupt acknowledged turn={request.TurnId} elapsedMs={ElapsedMilliseconds(requestedAt)}");
        EnsureCurrent(context);
    }

    private long ElapsedMilliseconds(long startTimestamp)
        => (long)timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;

    public async Task<CompactThreadResult> CompactThreadAsync(
        CompactThreadRequest request,
        CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        await SendRequiredOperationAsync(
            "thread/compact/start",
            new { threadId = request.ThreadId },
            TimeSpan.FromSeconds(60),
            cancellationToken).ConfigureAwait(false);

        lock (turnStateLock)
        {
            EnsureCurrent(context);
            ActiveThreadId = request.ThreadId;
            ActivateThreadPermissionsLocked(context, request.ThreadId);
        }
        return new CompactThreadResult();
    }

    public async Task<StartReviewResult> StartReviewAsync(
        StartReviewRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Placement == ReviewPlacement.NewThread)
        {
            return await StartReviewInNewThreadAsync(request, cancellationToken).ConfigureAwait(false);
        }

        ConnectionContext context = RequireContext();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ThreadId);
        object target = CreateReviewTarget(request.Target);
        EnsureCurrent(context);
        EnsureCredentialReady(context);
        cancellationToken.ThrowIfCancellationRequested();

        var reservationKey = (context.Generation, request.ThreadId);
        lock (turnStateLock)
        {
            if (!IsCurrent(context))
            {
                throw new InvalidOperationException("The connection changed before the review could start.");
            }

            if (pendingTurnThreadId is not null || IsMcpLoginStartingLocked(context)
                || !threadMutationsInFlight.Add(reservationKey))
            {
                throw new InvalidOperationException("A turn start is in progress or a conversation operation is running.");
            }

            pendingTurnThreadId = request.ThreadId;
        }

        bool requestMayHaveBeenDispatched = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            requestMayHaveBeenDispatched = true;
            JsonElement result = await SendRequiredOperationAsync(
                context,
                "review/start",
                new
                {
                    threadId = request.ThreadId,
                    target,
                    delivery = "inline",
                },
                TimeSpan.FromSeconds(60),
                cancellationToken).ConfigureAwait(false);
            string? reviewThreadId = GetString(result, "reviewThreadId");
            string? turnId = result.TryGetProperty("turn", out JsonElement turn)
                ? GetString(turn, "id")
                : null;
            string? rootTurnId = result.TryGetProperty("turn", out turn)
                ? GetString(turn, "rootTurnId")
                : null;
            string targetThreadId = reviewThreadId ?? request.ThreadId;
            lock (turnStateLock)
            {
                if (!IsCurrent(context))
                {
                    throw new JsonRpcConnectionClosedException("The app-server connection generation changed while starting the review.");
                }

                ResetTurnStateForThread(targetThreadId);
                ClearUnconfirmedTurnLocked(targetThreadId);
                ActiveThreadId = targetThreadId;
                ActivateThreadPermissionsLocked(context, targetThreadId);
                ActiveTurnId = null;
                activeRootTurnId = null;
                if (turnId is not null
                    && !IsTurnCompletedLocked(context.Generation, targetThreadId, turnId, rootTurnId)
                    && !IsTurnCompletedLocked(context.Generation, request.ThreadId, turnId, rootTurnId))
                {
                    ActiveTurnId = turnId;
                    activeRootTurnId = rootTurnId;
                }
            }

            return new StartReviewResult
            {
                ReviewThreadId = reviewThreadId,
                TurnId = turnId,
            };
        }
        catch (JsonRpcRemoteException)
        {
            // The app-server explicitly rejected the operation; no review turn was started.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (requestMayHaveBeenDispatched)
            {
                lock (turnStateLock)
                {
                    bool targetTurnIsActive = ActiveTurnId is not null
                        && string.Equals(ActiveThreadId, request.ThreadId, StringComparison.Ordinal);
                    if (IsCurrent(context) && !targetTurnIsActive)
                    {
                        unconfirmedTurnThreadId = request.ThreadId;
                    }
                }
            }

            // Preserve caller cancellation. If dispatch may have happened, the unconfirmed
            // state above still prevents an unsafe conversation mutation until completion.
            throw;
        }
        catch (Exception exception)
        {
            lock (turnStateLock)
            {
                bool targetTurnIsActive = ActiveTurnId is not null
                    && string.Equals(ActiveThreadId, request.ThreadId, StringComparison.Ordinal);
                if (IsCurrent(context) && !targetTurnIsActive)
                {
                    unconfirmedTurnThreadId = request.ThreadId;
                }
            }

            throw new TurnStartOutcomeUnknownException(exception);
        }
        finally
        {
            lock (turnStateLock)
            {
                if (IsCurrent(context) && string.Equals(pendingTurnThreadId, request.ThreadId, StringComparison.Ordinal))
                {
                    pendingTurnThreadId = null;
                }

                threadMutationsInFlight.Remove(reservationKey);
            }
        }
    }

    public async Task<ForkThreadResult> ForkThreadAsync(
        ForkThreadRequest request,
        CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        bool linkedForkAvailable = context.ExperimentalApi;
        if ((request.CreateLinkedFork || request.ListLinkedForks) && !linkedForkAvailable)
        {
            return new ForkThreadResult
            {
                IsSupported = false,
                UnavailableReason = "Linked conversations require Experimental API to be enabled.",
            };
        }

        if (request.CreateLinkedFork && request.ListLinkedForks)
        {
            return new ForkThreadResult
            {
                IsSupported = false,
                UnavailableReason = "Choose either Create linked fork or list related conversations.",
            };
        }

        if (request.ListLinkedForks)
        {
            var listParameters = new Dictionary<string, object?>
            {
                ["attachedToThreadId"] = request.ThreadId,
                ["cursor"] = request.Cursor,
                ["limit"] = 25,
            };
            JsonElement listResult = await SendReadOnlyAsync(
                "thread/list",
                listParameters,
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);

            var relatedThreads = new List<ThreadSummary>();
            if (listResult.TryGetProperty("data", out JsonElement listData)
                && listData.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in listData.EnumerateArray())
                {
                    ThreadSummary related = ReadThread(item);
                    related.LinkedParentThreadId = request.ThreadId;
                    relatedThreads.Add(related);
                }
            }

            return new ForkThreadResult
            {
                RelatedThreads = relatedThreads,
                NextCursor = GetString(listResult, "nextCursor"),
                ParentThreadId = request.ThreadId,
            };
        }

        using ThreadSelectionLease permissionSelection = BeginThreadSelection(context);
        object parameters = request.CreateLinkedFork
            ? new { threadId = request.ThreadId, attachToSource = true, excludeTurns = true }
            : new { threadId = request.ThreadId };
        JsonElement result;
        try
        {
            result = await SendRequiredOperationAsync(
                "thread/fork",
                parameters,
                TimeSpan.FromSeconds(60),
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcRemoteException ex) when (request.CreateLinkedFork)
        {
            WorkerDiagnostics.Write("linked fork was rejected", ex);
            return new ForkThreadResult
            {
                UnavailableReason = redactor.Redact($"The app-server refused the linked fork: {BoundMessage(ex.Message)}"),
            };
        }

        ReadEffectiveTurnSettings(result, out string? reasoningEffort, out string? serviceTier);
        if (!result.TryGetProperty("thread", out JsonElement threadElement)
            || !IsValidPermissionThreadId(GetString(threadElement, "id")))
        {
            throw new InvalidOperationException("The fork did not report a conversation.");
        }

        string forkedThreadId = GetString(threadElement, "id")!;
        lock (turnStateLock)
        {
            EffectiveThreadPermissions permissions = CompleteThreadSelectionLocked(context, forkedThreadId, result, permissionSelection.Revision);
            ThreadSummary thread = ReadThread(threadElement, permissions.Approval, reasoningEffort, serviceTier);
            if (request.CreateLinkedFork)
            {
                thread.LinkedParentThreadId = request.ThreadId;
            }

            ResetTurnStateForThread(thread.Id);
            activeProviderThread = thread;
            ActiveThreadId = thread.Id;
            effectiveThreadPermissions = permissions;
            EffectiveReasoningEffort = reasoningEffort;
            EffectiveServiceTier = serviceTier;
            effectiveThreadModelId = thread.EffectiveModelId ?? ReadEffectiveModelId(result) ?? effectiveThreadModelId;
            activeThreadInheritsDefaultModel = false;
            ActiveTurnId = null;
            activeRootTurnId = null;
            return new ForkThreadResult { Thread = thread };
        }
    }
    // Every goal mutation the extension sends comes from an explicit user action. 0.162.1 treats a
    // missing origin as "no user authorization", and older servers ignore the unknown field.
    private const string UserGoalMutationOrigin = "user";

    public async Task<ThreadGoalResult> GetThreadGoalAsync(string threadId, CancellationToken cancellationToken)
    {
        JsonElement result = await SendRequiredOperationAsync(
            "thread/goal/get",
            new { threadId },
            TimeSpan.FromSeconds(15),
            cancellationToken,
            allowUncredentialed: true).ConfigureAwait(false);

        return new ThreadGoalResult { Goal = ReadOptionalGoal(result) };
    }

    public async Task<ThreadGoalResult> SetThreadGoalAsync(
        SetThreadGoalRequest request,
        CancellationToken cancellationToken)
    {
        ValidateGoalRequest(request);
        JsonElement result = await SendRequiredOperationAsync(
            "thread/goal/set",
            new
            {
                threadId = request.ThreadId,
                objective = request.Objective,
                status = request.Status.HasValue ? ToWireGoalStatus(request.Status.Value) : null,
                tokenBudget = request.TokenBudget,
                origin = UserGoalMutationOrigin,
            },
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        return new ThreadGoalResult { Goal = ReadOptionalGoal(result) };
    }

    public async Task<ThreadGoalResult> ClearThreadGoalAsync(string threadId, CancellationToken cancellationToken)
    {
        JsonElement result = await SendRequiredOperationAsync(
            "thread/goal/clear",
            new { threadId, origin = UserGoalMutationOrigin },
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        return new ThreadGoalResult
        {
            Cleared = GetBool(result, "cleared") == true,
        };
    }

    public async Task<McpServerListResult> ListMcpServersAsync(
        ListMcpServersRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        bool environmentIdentityEnabled = IsMcpEnvironmentIdentityEnabled(context);
        string? serverName = string.IsNullOrWhiteSpace(request.ServerName) ? null : request.ServerName.Trim();
        if (!IsValidOptionalMcpIdentityComponent(request.ThreadId)
            || !IsValidOptionalMcpIdentityComponent(request.EnvironmentId)
            || (serverName is not null && !IsValidOptionalMcpIdentityComponent(serverName)))
        {
            throw new ArgumentException("The MCP status filter is invalid.", nameof(request));
        }
        if (environmentIdentityEnabled && request.HasRegistrationIdentity
            && (serverName is null || string.IsNullOrWhiteSpace(request.ThreadId)))
        {
            throw new ArgumentException("Environment-scoped MCP status requires both a thread ID and server name.", nameof(request));
        }

        bool filterByEnvironment = environmentIdentityEnabled && request.HasRegistrationIdentity;
        return await ReadMcpInventoryAsync(
            context,
            request.ThreadId,
            environmentIdentityEnabled ? serverName : null,
            filterByEnvironment,
            request.EnvironmentId,
            markFailureUncertain: false,
            cancellationToken,
            allowPartial: request.IsInventoryDisplay && serverName is null && !request.HasRegistrationIdentity).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<McpServerStatusInfo>> ReadAllMcpServersAsync(
        ConnectionContext context,
        string? threadId,
        string? serverName,
        bool hasRegistrationIdentity,
        string? environmentId,
        bool markFailureUncertain,
        CancellationToken cancellationToken,
        McpRegistrationKey? ambiguousRefreshKey = null,
        string? expectedOperationId = null)
        => (await ReadMcpInventoryAsync(context, threadId, serverName, hasRegistrationIdentity,
            environmentId, markFailureUncertain, cancellationToken, ambiguousRefreshKey, expectedOperationId,
            allowPartial: false).ConfigureAwait(false)).Servers;

    private async Task<McpServerListResult> ReadMcpInventoryAsync(
        ConnectionContext context,
        string? threadId,
        string? serverName,
        bool hasRegistrationIdentity,
        string? environmentId,
        bool markFailureUncertain,
        CancellationToken cancellationToken,
        McpRegistrationKey? ambiguousRefreshKey = null,
        string? expectedOperationId = null,
        bool allowPartial = false)
    {
        bool environmentIdentityEnabled = IsMcpEnvironmentIdentityEnabled(context);
        SemaphoreSlim readGate = context.GetMcpStatusReadGate(threadId);
        await readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            McpStatusReadOrder.Query query;
            lock (context.McpOAuthCompletionLock)
            {
                // A queued refresh belongs to the operation that requested it. Do not
                // dispatch it after that operation has completed or been replaced.
                if (ambiguousRefreshKey is McpRegistrationKey refreshKey
                    && (!IsCurrent(context)
                        || (context.McpOAuthOperationsByServer.TryGetValue(refreshKey, out string? currentOperationId)
                            ? !string.Equals(currentOperationId, expectedOperationId, StringComparison.Ordinal)
                            : expectedOperationId is not null)))
                {
                    return new McpServerListResult();
                }

                query = context.McpStatusOrder.Begin(key =>
                    string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)
                    && (serverName is null || !environmentIdentityEnabled || string.Equals(key.ServerName, serverName, StringComparison.Ordinal))
                    && (!markFailureUncertain || key.HasRegistrationIdentity == hasRegistrationIdentity)
                    && (!hasRegistrationIdentity || (key.HasRegistrationIdentity && string.Equals(key.EnvironmentId, environmentId, StringComparison.Ordinal))));
                if (allowPartial)
                {
                    context.McpDisplayStartupObservations.Add(query, []);
                }
            }

            try
            {
                return await ReadAllMcpServersCoreAsync(
                    context, threadId, serverName, hasRegistrationIdentity, environmentId, query,
                    markFailureUncertain, allowPartial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (markFailureUncertain && IsCurrent(context) && !context.Lifetime.IsCancellationRequested)
            {
                if (serverName is not null)
                {
                    McpRegistrationKey key = GetMcpRegistrationKey(serverName, threadId, hasRegistrationIdentity, environmentId);
                    lock (context.McpOAuthCompletionLock)
                    {
                        if (context.McpStatusOrder.TryMarkQueryUncertain(query, key))
                        {
                            SetMcpStatusUncertainLocked(context, key);
                        }
                    }
                }

                throw;
            }
            finally
            {
                lock (context.McpOAuthCompletionLock)
                {
                    context.McpStatusOrder.Complete(query);
                    context.McpDisplayStartupObservations.Remove(query);
                }
            }
        }
        finally
        {
            readGate.Release();
        }
    }

    private async Task<McpServerListResult> ReadAllMcpServersCoreAsync(
        ConnectionContext context,
        string? threadId,
        string? serverName,
        bool hasRegistrationIdentity,
        string? environmentId,
        McpStatusReadOrder.Query query,
        bool requireAuthoritativeStatus,
        bool allowPartial,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maximumPages = 100;
        const int maximumServers = pageSize * maximumPages;
        TimeSpan budget = allowPartial ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
        long started = timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(budget, timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, context.Lifetime.Token, timeout.Token);
        bool environmentIdentityEnabled = IsMcpEnvironmentIdentityEnabled(context);
        var pages = new List<JsonElement>();
        int itemCount = 0;
        var stagedLegacyNames = new List<(string RawName, string DisplayName)>();
        var observedCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        TimeSpan Remaining() => budget - timeProvider.GetElapsedTime(started);

        void CheckInventoryOwner()
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(context);
            context.Lifetime.Token.ThrowIfCancellationRequested();
        }

        bool IsInventoryExpired() => timeout.IsCancellationRequested || Remaining() <= TimeSpan.Zero;

        McpServerListResult FinishExpiredInventory()
        {
            CheckInventoryOwner();
            timeout.Cancel();
            if (!allowPartial)
            {
                throw new TimeoutException("The MCP server inventory exceeded its total time limit.");
            }

            return CreatePartialMcpInventory(context, threadId, environmentIdentityEnabled, pages, query, cancellationToken);
        }

        for (int pageNumber = 0; pageNumber < maximumPages; pageNumber++)
        {
            CheckInventoryOwner();
            if (IsInventoryExpired())
            {
                return FinishExpiredInventory();
            }
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cursor"] = cursor,
                ["limit"] = pageSize,
                ["detail"] = "toolsAndAuthOnly",
                ["threadId"] = threadId,
            };
            if (environmentIdentityEnabled && serverName is not null)
            {
                parameters["serverName"] = serverName;
            }

            if (environmentIdentityEnabled && hasRegistrationIdentity)
            {
                parameters["environmentId"] = environmentId;
            }

            JsonElement page;
            try
            {
                // Inventory display must not retry an overloaded server or initiate authentication.
                // The credential gate only checks the existing app-server connection state.
                TimeSpan credentialBudget = Remaining();
                if (IsInventoryExpired() || credentialBudget <= TimeSpan.Zero)
                {
                    return FinishExpiredInventory();
                }

                credentialBudget = credentialBudget < TimeSpan.FromSeconds(30)
                    ? credentialBudget : TimeSpan.FromSeconds(30);
                long credentialStarted = timeProvider.GetTimestamp();
                using (var credentialTimeout = new CancellationTokenSource(credentialBudget, timeProvider))
                using (var credentialDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, credentialTimeout.Token))
                {
                    Task credentialCheck = EnsureCredentialReadyForProviderAsync(context, null, credentialDeadline.Token);
                    try
                    {
                        await credentialCheck.WaitAsync(credentialDeadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ObserveLateMcpInventoryTask(credentialCheck);
                        CheckInventoryOwner();
                        if (ex is JsonRpcConnectionClosedException)
                        {
                            throw;
                        }

                        if (IsInventoryExpired())
                        {
                            return FinishExpiredInventory();
                        }

                        bool timedOut = ex is TimeoutException or OperationCanceledException
                            || credentialTimeout.IsCancellationRequested
                            || timeProvider.GetElapsedTime(credentialStarted) >= credentialBudget;
                        if (allowPartial)
                        {
                            return new McpServerListResult
                            {
                                CredentialFailure = timedOut ? McpCredentialFailure.TimedOut : McpCredentialFailure.Failed,
                            };
                        }

                        if (credentialTimeout.IsCancellationRequested
                            || timeProvider.GetElapsedTime(credentialStarted) >= credentialBudget)
                        {
                            throw new TimeoutException("MCP inventory credential readiness timed out.");
                        }

                        throw;
                    }

                    CheckInventoryOwner();
                    if (IsInventoryExpired())
                    {
                        return FinishExpiredInventory();
                    }

                    if (credentialTimeout.IsCancellationRequested
                        || timeProvider.GetElapsedTime(credentialStarted) >= credentialBudget)
                    {
                        if (allowPartial)
                        {
                            return new McpServerListResult { CredentialFailure = McpCredentialFailure.TimedOut };
                        }

                        throw new TimeoutException("MCP inventory credential readiness timed out.");
                    }
                }

                CheckInventoryOwner();
                TimeSpan remaining = Remaining();
                if (IsInventoryExpired() || remaining <= TimeSpan.Zero)
                {
                    return FinishExpiredInventory();
                }

                Task<JsonElement> request = allowPartial
                    ? context.Connection.SendRequestAsync("mcpServerStatus/list", parameters, remaining, deadline.Token)
                    : context.Connection.SendReadOnlyRequestAsync("mcpServerStatus/list", parameters, remaining, deadline.Token);
                try
                {
                    page = await request.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A transport may complete after cancellation. Observe its fault and
                    // discard its result without touching connection state.
                    ObserveLateMcpInventoryTask(request);
                    CheckInventoryOwner();
                    if (ex is JsonRpcConnectionClosedException)
                    {
                        throw;
                    }

                    if (IsInventoryExpired())
                    {
                        return FinishExpiredInventory();
                    }

                    throw;
                }
            }
            catch (Exception ex)
            {
                CheckInventoryOwner();
                if (ex is JsonRpcConnectionClosedException)
                {
                    throw;
                }

                if (IsInventoryExpired())
                {
                    return FinishExpiredInventory();
                }

                throw;
            }
            CheckInventoryOwner();
            if (IsInventoryExpired())
            {
                return FinishExpiredInventory();
            }
            if (page.ValueKind != JsonValueKind.Object
                || !page.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Array)
            {
                WorkerDiagnostics.Write("MCP server status inventory response was incomplete");
                throw new InvalidOperationException("The MCP server inventory response was incomplete.");
            }

            if (environmentIdentityEnabled && data.EnumerateArray().Any(server =>
                    server.ValueKind == JsonValueKind.Object
                    && server.TryGetProperty("environmentId", out JsonElement environmentIdValue)
                    && environmentIdValue.ValueKind != JsonValueKind.Null
                    && !TryReadMcpEnvironmentId(server, out _)))
            {
                WorkerDiagnostics.Write("MCP server status inventory contained an invalid registration identity");
                throw new InvalidOperationException("The MCP server inventory contained an invalid registration identity.");
            }

            if (!environmentIdentityEnabled)
            {
                StageLegacyMcpServerNames(data, stagedLegacyNames);
            }

            pages.Add(page.Clone());
            itemCount += data.GetArrayLength();
            if (itemCount > maximumServers)
            {
                WorkerDiagnostics.Write("MCP server status inventory exceeded the supported item limit");
                throw new InvalidOperationException("The MCP server inventory exceeded the supported limit.");
            }

            if (!page.TryGetProperty("nextCursor", out JsonElement nextCursor)
                || nextCursor.ValueKind == JsonValueKind.Null)
            {
                CheckInventoryOwner();
                if (IsInventoryExpired())
                {
                    return FinishExpiredInventory();
                }

                var servers = new List<McpServerStatusInfo>();
                HashSet<McpRegistrationKey>? observedStatuses = requireAuthoritativeStatus ? [] : null;
                lock (context.McpOAuthCompletionLock)
                {
                    EnsureCurrent(context);
                    foreach (JsonElement stagedPage in pages)
                    {
                        servers.AddRange(ReadMcpServers(stagedPage, environmentIdentityEnabled, context, threadId, query, observedStatuses));
                    }

                    if (observedStatuses is not null && serverName is not null)
                    {
                        McpRegistrationKey target = GetMcpRegistrationKey(serverName, threadId, hasRegistrationIdentity, environmentId);
                        if (!observedStatuses.Contains(target) && context.McpStatusOrder.TryMarkQueryUncertain(query, target))
                        {
                            SetMcpStatusUncertainLocked(context, target);
                        }
                    }
                }

                RememberLegacyMcpServerNames(context, stagedLegacyNames, threadId);
                return new McpServerListResult { Servers = servers };
            }

            if (nextCursor.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(nextCursor.GetString()))
            {
                WorkerDiagnostics.Write("MCP server status inventory cursor was invalid");
                throw new InvalidOperationException("The MCP server inventory cursor was invalid.");
            }

            cursor = nextCursor.GetString();
            if (cursor is null || !observedCursors.Add(cursor))
            {
                WorkerDiagnostics.Write("MCP server status inventory pagination did not advance");
                throw new InvalidOperationException("The MCP server inventory pagination did not advance.");
            }
        }

        WorkerDiagnostics.Write("MCP server status inventory exceeded the supported page limit");
        throw new InvalidOperationException("The MCP server inventory exceeded the supported page limit.");
    }

    private static void ObserveLateMcpInventoryTask(Task task)
    {
        _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool TryGetPartialMcpStartupObservation(
        ConnectionContext context,
        McpStatusReadOrder.Query query,
        McpRegistrationKey key,
        out McpStartupRuntimeStatusSnapshot snapshot)
    {
        // A notification received during this display remains available for its duration.
        // A newer query, login, or notification can still fence it out.
        if (context.McpDisplayStartupObservations.TryGetValue(query, out var observations)
            && observations.TryGetValue(key, out snapshot)
            && context.McpStatusOrder.IsLatestObservation(key, snapshot.Revision)
            && context.McpStatusOrder.Latest(key).Status == snapshot.Status)
        {
            return true;
        }

        if (context.McpStartupRuntimeStatuses.TryGetValue(key, out snapshot)
            && timeProvider.GetUtcNow() - snapshot.UpdatedAt <= McpStartupRuntimeStatusLifetime
            && (context.McpStatusOrder.IsCurrent(query, key)
                || (snapshot.Revision > query.Revision && context.McpStatusOrder.IsLatestObservation(key, snapshot.Revision)))
            && context.McpStatusOrder.Latest(key).Status == snapshot.Status)
        {
            return true;
        }

        snapshot = default;
        return false;
    }

    private McpServerListResult CreatePartialMcpInventory(
        ConnectionContext context,
        string? threadId,
        bool environmentIdentityEnabled,
        IReadOnlyList<JsonElement> pages,
        McpStatusReadOrder.Query query,
        CancellationToken cancellationToken)
    {
        var servers = new List<McpServerStatusInfo>();
        var seen = new Dictionary<McpRegistrationKey, (McpServerStatusInfo Entry, JsonElement Wire)>();
        lock (context.McpOAuthCompletionLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(context);
            context.Lifetime.Token.ThrowIfCancellationRequested();

            // Project validated pages without applying them to the authentication state.
            foreach (JsonElement page in pages)
            {
                IReadOnlyList<McpServerStatusInfo> entries = ReadMcpServers(
                    page, environmentIdentityEnabled, context, threadId, query, observedStatuses: null, isPartial: true);
                int entryIndex = 0;
                foreach (JsonElement server in page.GetProperty("data").EnumerateArray())
                {
                    if (server.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? name = GetString(server, "name");
                    if (string.IsNullOrWhiteSpace(name) || !IsValidOptionalMcpIdentityComponent(name))
                    {
                        continue;
                    }

                    string? environmentId = null;
                    bool hasIdentity = environmentIdentityEnabled && TryReadMcpEnvironmentId(server, out environmentId);
                    McpRegistrationKey key = GetMcpRegistrationKey(name, threadId, hasIdentity, environmentId);
                    McpServerStatusInfo entry = entries[entryIndex++];
                    entry.IsRuntimeStatusConfirmed = false;
                    entry.AuthStatus = string.Empty;
                    entry.CanInsertServerName = false;
                    if (seen.TryGetValue(key, out var previous))
                    {
                        // Different observations of the same registration cannot establish
                        // current status or inventory details.
                        if (!JsonElement.DeepEquals(previous.Wire, server))
                        {
                            McpServerStatusInfo conflicting = previous.Entry;
                            conflicting.RuntimeStatus = McpRuntimeStatus.Unknown;
                            conflicting.StartupDurationMs = null;
                            conflicting.HasInventoryDetails = false;
                            conflicting.HasRuntimeDetails = true;
                            conflicting.DisplayName = conflicting.DisplayServerName;
                            conflicting.ToolNames = Array.Empty<string>();
                            conflicting.ToolCount = 0;
                            conflicting.ResourceCount = 0;
                            conflicting.ResourceTemplateCount = 0;
                            conflicting.HttpOrigin = null;
                            conflicting.ServerCapabilities = Array.Empty<string>();
                            conflicting.ToolsError = null;
                        }

                        continue;
                    }

                    seen.Add(key, (entry, server));
                    servers.Add(entry);
                }
            }

            // Startup notifications belong to this connection and carry the same thread and
            // environment identity as the inventory. Ignore expired or superseded observations.
            IEnumerable<McpRegistrationKey> observationKeys = context.McpStartupRuntimeStatuses.Keys;
            if (context.McpDisplayStartupObservations.TryGetValue(query, out var displayObservations))
            {
                observationKeys = observationKeys.Concat(displayObservations.Keys);
            }

            foreach (McpRegistrationKey key in observationKeys.Distinct())
            {
                if (!string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)
                    || (!environmentIdentityEnabled && key.HasRegistrationIdentity)
                    || seen.ContainsKey(key)
                    || context.McpOAuthOperationsByServer.ContainsKey(key)
                    || !TryGetPartialMcpStartupObservation(context, query, key, out McpStartupRuntimeStatusSnapshot snapshot)
                    || snapshot.Status is not McpRuntimeStatus status
                    || status == McpRuntimeStatus.Unknown)
                {
                    continue;
                }

                string displayName = redactor.Redact(key.ServerName) ?? string.Empty;
                servers.Add(new McpServerStatusInfo
                {
                    Name = GetMcpServerNameForOutput(context, key.ServerName),
                    HasRegistrationIdentity = key.HasRegistrationIdentity,
                    EnvironmentId = key.EnvironmentId,
                    DisplayEnvironmentId = key.EnvironmentId is null ? null : redactor.Redact(key.EnvironmentId),
                    DisplayName = displayName,
                    DisplayServerName = displayName,
                    HasRuntimeDetails = true,
                    RuntimeStatus = status,
                    StartupDurationMs = snapshot.DurationMs,
                });
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(context);
            context.Lifetime.Token.ThrowIfCancellationRequested();
        }

        return new McpServerListResult { Servers = servers, IsPartial = true };
    }

    private void StageLegacyMcpServerNames(JsonElement data, List<(string RawName, string DisplayName)> stagedNames)
    {
        foreach (JsonElement server in data.EnumerateArray())
        {
            string? rawName = GetString(server, "name");
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Length > 256 || !IsValidOptionalMcpIdentityComponent(rawName))
            {
                continue;
            }

            string displayName = redactor.Redact(rawName) ?? string.Empty;
            stagedNames.Add((rawName, displayName));
        }
    }

    private void RememberLegacyMcpServerNames(
        ConnectionContext context,
        IReadOnlyList<(string RawName, string DisplayName)> stagedNames,
        string? threadId)
    {
        lock (context.McpLegacyDisplayNamesLock)
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            PurgeLegacyMcpServerNames(context, now);
            foreach ((string rawName, string displayName) in stagedNames)
            {
                var key = new McpLegacyDisplayNameKey(displayName, threadId);
                if (!context.McpLegacyDisplayNames.TryGetValue(key, out ConcurrentDictionary<string, DateTimeOffset>? rawNames))
                {
                    EnsureLegacyMcpDisplayNameCapacity(context);
                    rawNames = context.McpLegacyDisplayNames.GetOrAdd(
                        key,
                        static _ => new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal));
                }

                if (!rawNames.ContainsKey(rawName) && rawNames.Count >= MaximumLegacyMcpRawNamesPerDisplayName)
                {
                    continue;
                }

                rawNames[rawName] = now;
            }
        }
    }

    private static void PurgeLegacyMcpServerNames(ConnectionContext context, DateTimeOffset now)
    {
        DateTimeOffset expiration = now - LegacyMcpDisplayNameLifetime;
        foreach ((McpLegacyDisplayNameKey key, ConcurrentDictionary<string, DateTimeOffset> rawNames) in context.McpLegacyDisplayNames)
        {
            foreach ((string rawName, DateTimeOffset observedAt) in rawNames)
            {
                if (observedAt <= expiration)
                {
                    rawNames.TryRemove(rawName, out _);
                }
            }

            if (rawNames.IsEmpty)
            {
                context.McpLegacyDisplayNames.TryRemove(new KeyValuePair<McpLegacyDisplayNameKey, ConcurrentDictionary<string, DateTimeOffset>>(key, rawNames));
            }
        }
    }

    private static void EnsureLegacyMcpDisplayNameCapacity(ConnectionContext context)
    {
        if (context.McpLegacyDisplayNames.Count < MaximumLegacyMcpDisplayNameKeys)
        {
            return;
        }

        foreach ((McpLegacyDisplayNameKey key, ConcurrentDictionary<string, DateTimeOffset> rawNames) in context.McpLegacyDisplayNames
            .OrderBy(entry => entry.Value.Values.DefaultIfEmpty(DateTimeOffset.MinValue).Max())
            .Take(context.McpLegacyDisplayNames.Count - (MaximumLegacyMcpDisplayNameKeys - 1)))
        {
            context.McpLegacyDisplayNames.TryRemove(new KeyValuePair<McpLegacyDisplayNameKey, ConcurrentDictionary<string, DateTimeOffset>>(key, rawNames));
        }
    }

    private string ResolveLegacyMcpServerName(ConnectionContext context, string requestedName, string? threadId)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        lock (context.McpLegacyDisplayNamesLock)
        {
            PurgeLegacyMcpServerNames(context, timeProvider.GetUtcNow());
            foreach (KeyValuePair<McpLegacyDisplayNameKey, ConcurrentDictionary<string, DateTimeOffset>> entry in context.McpLegacyDisplayNames)
            {
                if (string.Equals(entry.Key.DisplayName, requestedName, StringComparison.Ordinal)
                    && (threadId is null || entry.Key.ThreadId is null || string.Equals(entry.Key.ThreadId, threadId, StringComparison.Ordinal)))
                {
                    candidates.UnionWith(entry.Value.Keys);
                }
            }

            foreach (McpServerAuthStatus status in context.McpAuthStatuses.Values)
            {
                if (string.Equals(status.DisplayServerName, requestedName, StringComparison.Ordinal)
                    && (threadId is null || status.ThreadId is null || string.Equals(status.ThreadId, threadId, StringComparison.Ordinal)))
                {
                    candidates.Add(status.ServerName);
                }
            }
        }

        // A literal legacy name that the configured redactor leaves unchanged is already a wire-safe value.
        // A redacted display placeholder must resolve through the internal map and never reach the CLI.
        if (context.McpAuthStatusOverflow
            && (string.Equals(requestedName, "[REDACTED]", StringComparison.Ordinal)
                || !string.Equals(redactor.Redact(requestedName), requestedName, StringComparison.Ordinal)))
        {
            WorkerDiagnostics.Write("MCP authentication status capacity reached; redacted legacy name routing disabled until reconnect");
            throw new InvalidOperationException("MCP authentication status capacity was reached. Reconnect the app-server connection to continue signing in; refreshing status cannot restore routing certainty.");
        }

        if (candidates.Count == 0
            && !IsMcpEnvironmentIdentityEnabled(context)
            && !string.Equals(requestedName, "[REDACTED]", StringComparison.Ordinal)
            && string.Equals(redactor.Redact(requestedName), requestedName, StringComparison.Ordinal))
        {
            return requestedName;
        }

        if (candidates.Count != 1)
        {
            WorkerDiagnostics.Write(candidates.Count == 0
                ? "MCP OAuth legacy server-name redaction could not be resolved; login rejected"
                : "MCP OAuth legacy server-name redaction resolved to multiple registrations; login rejected");
            throw new InvalidOperationException(candidates.Count == 0
                ? "The MCP server name could not be resolved. Refresh the server status before signing in."
                : "The MCP server name is ambiguous after redaction. Refresh status and choose a unique registration.");
        }

        return candidates.Single();
    }

    public async Task<ListSkillsResult> ListSkillsAsync(bool forceReload, CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (!forceReload && skillsSnapshot is not null && now < skillsSnapshotExpiresAt)
        {
            return CloneSkillsResult(skillsSnapshot);
        }

        bool startBackgroundRefresh = false;
        long backgroundGeneration = 0;
        ListSkillsResult result;
        await skillsCacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = timeProvider.GetUtcNow();
            if (!forceReload && skillsSnapshot is not null && now < skillsSnapshotExpiresAt)
            {
                result = CloneSkillsResult(skillsSnapshot);
            }
            else if (CanPersistOwnerState
                && !string.IsNullOrWhiteSpace(StatePartitionFingerprint)
                && !forceReload
                && await skillCatalogStore.TryReadAsync(
                    options.WorkingDirectory,
                    StatePartitionFingerprint,
                    GetSkillsCacheIdentity(),
                    now,
                    cancellationToken).ConfigureAwait(false) is { } persisted)
            {
                backgroundGeneration = Volatile.Read(ref skillsGeneration);
                persisted.Generation = backgroundGeneration;
                persisted.IsStale = true;
                skillsSnapshot = CloneSkillsResult(persisted);
                skillsSnapshotExpiresAt = now.AddSeconds(60);
                result = CloneSkillsResult(persisted);
                startBackgroundRefresh = true;
            }
            else
            {
                result = await LoadLiveSkillsAsync(forceReload, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            skillsCacheGate.Release();
        }

        if (startBackgroundRefresh)
        {
            StartSkillsBackgroundRefresh(backgroundGeneration);
        }

        return result;
    }

    private async Task<ListSkillsResult> LoadLiveSkillsAsync(bool forceReload, CancellationToken cancellationToken)
    {
        const int maximumAttempts = 2;
        for (int attempt = 0; attempt < maximumAttempts; attempt++)
        {
            long generation = Volatile.Read(ref skillsGeneration);
            ListSkillsResult loaded = await ReadSkillsFromServerAsync(
                forceReload || attempt > 0,
                cancellationToken).ConfigureAwait(false);
            loaded = CloneSkillsResult(loaded, isStale: false, generation);
            if (generation != Volatile.Read(ref skillsGeneration))
            {
                continue;
            }

            if (loaded.IsSupported && CanPersistOwnerState && !string.IsNullOrWhiteSpace(StatePartitionFingerprint))
            {
                try
                {
                    await skillCatalogStore.WriteAsync(
                        options.WorkingDirectory,
                        StatePartitionFingerprint,
                        GetSkillsCacheIdentity(),
                        loaded,
                        timeProvider.GetUtcNow(),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    WorkerDiagnostics.Write("skill catalog cache write failed", ex);
                }
            }

            if (generation != Volatile.Read(ref skillsGeneration))
            {
                await DeletePersistedSkillsAsync(CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            skillsSnapshot = CloneSkillsResult(loaded);
            skillsSnapshotExpiresAt = timeProvider.GetUtcNow().AddSeconds(60);
            return CloneSkillsResult(loaded);
        }

        throw new InvalidOperationException("The skill catalog changed repeatedly while it was loading.");
    }

    private void StartSkillsBackgroundRefresh(long expectedGeneration)
    {
        lock (skillsBackgroundRefreshLock)
        {
            if (skillsBackgroundRefreshTask is { IsCompleted: false })
            {
                return;
            }

            skillsBackgroundRefreshTask = RefreshSkillsInBackgroundAsync(
                expectedGeneration,
                skillsBackgroundRefreshCancellation.Token);
        }
    }

    private async Task RefreshSkillsInBackgroundAsync(long expectedGeneration, CancellationToken cancellationToken)
    {
        try
        {
            // Do not let an in-memory/test connection that completes synchronously turn the
            // display-only cache path back into a blocking live scan.
            await Task.Yield();
            await skillsCacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            ListSkillsResult loaded;
            try
            {
                if (expectedGeneration != Volatile.Read(ref skillsGeneration))
                {
                    return;
                }

                loaded = await LoadLiveSkillsAsync(forceReload: false, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                skillsCacheGate.Release();
            }

            if (SkillsChanged is not null)
            {
                await SkillsChanged(
                    new SkillsChangedEvent { Generation = loaded.Generation },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write("skill catalog background refresh failed", ex);
        }
    }

    private async Task<ListSkillsResult> ReadSkillsFromServerAsync(bool forceReload, CancellationToken cancellationToken)
    {
        JsonElement result = await SendRequiredOperationAsync(
            "skills/list",
            new { cwds = Array.Empty<string>(), forceReload },
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        return ReadSkills(result);
    }

    public async Task<UploadFeedbackResult> UploadFeedbackAsync(
        UploadFeedbackRequest request,
        CancellationToken cancellationToken)
    {
        ValidateFeedbackRequest(request);
        JsonElement result = await SendRequiredOperationAsync(
            "feedback/upload",
            new
            {
                classification = request.Classification,
                reason = request.Reason,
                includeLogs = request.IncludeLogs,
                threadId = request.ThreadId,
                tags = request.Tags.Count == 0 ? null : request.Tags,
                extraLogFiles = (string[]?)null,
            },
            TimeSpan.FromSeconds(60),
            cancellationToken).ConfigureAwait(false);
        return new UploadFeedbackResult { ThreadId = GetString(result, "threadId") };
    }

    public async Task<RateLimitsResult> GetRateLimitsAsync(string? threadId, CancellationToken cancellationToken, string? modelProviderId = null)
    {
        var parameters = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            parameters["threadId"] = threadId;
        }

        JsonElement result = await SendRequiredOperationAsync(
            "account/rateLimits/read",
            parameters,
            TimeSpan.FromSeconds(15),
            cancellationToken,
            modelProviderId: modelProviderId).ConfigureAwait(false);
        return ReadRateLimitsResult(result);
    }

    public async Task<ThreadUsageResult> GetThreadUsageAsync(string threadId, CancellationToken cancellationToken)
    {
        JsonElement usageResult = await SendRequiredOperationAsync(
            "account/usage/read",
            new { threadId },
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        var result = new ThreadUsageResult { ThreadId = threadId };
        if (usageResult.ValueKind == JsonValueKind.Object
            && usageResult.TryGetProperty("threadUsage", out JsonElement usage)
            && usage.ValueKind == JsonValueKind.Object)
        {
            result.NativeUsageUsdMicros = GetInt64(usage, "nativeUsageUsdMicros");
            result.EstimatedUsageUsdMicros = GetInt64(usage, "estimatedUsageUsdMicros");
            result.EstimatedUsageCreditsMicros = GetInt64(usage, "estimatedUsageCreditsMicros");
        }

        return result;
    }

    public async Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        if (!context.IsLocal)
        {
            return new NetworkDiagnosticsResult { RequiresServerRun = true };
        }

        string codexPath = CodexExecutableResolver.Resolve(options.CodexPath);
        (string fileName, string[] arguments) = CodexProcessHost.IsCommandScript(codexPath)
            ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                ["/d", "/s", "/c", $"\"\"{codexPath}\" {string.Join(' ', NetworkDiagnosticsArguments)}\""])
            : (codexPath, NetworkDiagnosticsArguments);
        string workingDirectory = Directory.Exists(options.WorkingDirectory)
            ? options.WorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            BoundedProcessResult result = await NetworkDiagnosticsRun(
                fileName,
                arguments,
                workingDirectory,
                NetworkDiagnosticsTimeout,
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            return new NetworkDiagnosticsResult
            {
                ExitCode = result.ExitCode,
                TimedOut = result.TimedOut,
                Output = CodexErrorClassifier.FormatDiagnosticReport(
                    redactor.Redact(string.Join("\n", new[] { result.StandardOutput, result.StandardError }.Where(text => text.Length > 0)))),
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            WorkerDiagnostics.Write($"Network diagnostics could not start ({ex.GetType().Name}).");
            return new NetworkDiagnosticsResult { Output = "The Codex CLI could not be started for network diagnostics." };
        }
    }

    public async Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken)
    {
        ConnectionContext? context = Volatile.Read(ref connectionContext);
        ConnectionContext? previous = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            await ResolveApprovalCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            emittingContext.Value = previous;
        }
    }

    private async Task ResolveApprovalCoreAsync(ResolveApprovalRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref connectionContext) is not { } context
            || !pendingInteractions.TryGetByInteractionId(context.Generation, request.RequestId, out PendingInteractionEntry entry)
            || entry.Method is not ("item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
            || !context.CommandChoices.TryGetValue(entry.InteractionId, out OfferedCommandChoiceSet? choices))
        {
            return;
        }

        CommandApprovalClassification classification = CommandApprovalClassification.Classify(entry.Parameters);
        bool isCommand = entry.Method == "item/commandExecution/requestApproval";
        JsonElement response = default;
        bool valid = !string.IsNullOrWhiteSpace(request.ChoiceId)
            ? choices.TryResolve(request.ChoiceId, out response)
            : request.Decision is ApprovalDecision.Accept or ApprovalDecision.AcceptForSession or ApprovalDecision.Decline or ApprovalDecision.Cancel
                && choices.TryResolveDecision(ToWireDecision(request.Decision), out response);
        if (valid && isCommand)
        {
            valid = classification.IsValid;
            if (valid && !classification.AllowsSessionReuse)
            {
                valid = TryReadApprovalDecision(response, out string? selected)
                    && selected is "accept" or "decline" or "cancel";
            }
        }

        if (!valid)
        {
            if (!isCommand)
            {
                throw new ArgumentException("The selected command-approval option is invalid.", nameof(request));
            }

            try
            {
                response = CommandApprovalClassification.Refusal(entry.Parameters);
            }
            catch (JsonRpcRemoteException)
            {
                pendingInteractions.TryComplete(entry.Key, entry, JsonSerializer.SerializeToElement<object?>(null),
                    PendingInteractionCompletionKind.InvalidRequest);
                context.CommandChoices.TryRemove(entry.InteractionId, out _);
                return;
            }
        }

        if (!pendingInteractions.TryComplete(entry.Key, entry, response))
        {
            return;
        }

        if (TryReadApprovalDecision(response, out string? wireDecision))
        {
            if (wireDecision == "acceptForSession" && CanReuseSessionApproval(entry.Parameters))
            {
                ApprovalRequest approval = CreateApprovalRequest(entry.InteractionId, entry.Method, entry.Parameters);
                ApprovalScope grantScope = ApprovalScope.Session;
                context.ApprovalGrants.Add(approval, grantScope);
                await EmitApprovalAuditAsync(approval, ApprovalAuditAction.GrantCreated, grantScope, cancellationToken).ConfigureAwait(false);
            }
        }

        context.CommandChoices.TryRemove(entry.InteractionId, out _);
    }

    public async Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken)
    {
        ConnectionContext? context = Volatile.Read(ref connectionContext);
        ConnectionContext? previous = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            await ResolveUserInputCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            emittingContext.Value = previous;
        }
    }

    private async Task ResolveUserInputCoreAsync(ResolveUserInputRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref connectionContext) is not { } context
            || !pendingInteractions.TryGetByInteractionId(context.Generation, request.RequestId, out PendingInteractionEntry entry)
            || entry.Method != "item/tool/requestUserInput")
        {
            return;
        }

        if (!context.UserInputProjections.TryGetValue(entry.InteractionId, out UserInputProjection? projection))
        {
            return;
        }
        UserInputRequest projected = projection.Request;
        JsonElement response;
        if (request.Action == UserInputAction.Cancel)
        {
            if (request.Answers.Count != 0)
            {
                throw new ArgumentException("A canceled user-input request cannot contain answers.", nameof(request));
            }

            response = EmptyUserInputResponse();
        }
        else if (request.Action == UserInputAction.Submit)
        {
            response = ValidateAnswers(projection, request.Answers);
        }
        else
        {
            throw new ArgumentException("The user-input action is invalid.", nameof(request));
        }
        if (!pendingInteractions.TryComplete(entry.Key, entry, response))
        {
            return;
        }

        context.UserInputProjections.TryRemove(entry.InteractionId, out _);
    }

    public async Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken)
    {
        ConnectionContext? context = Volatile.Read(ref connectionContext);
        if (context is null
            || !pendingInteractions.TryGetByInteractionId(context.Generation, request.RequestId, out PendingInteractionEntry entry)
            || entry.Method != "item/permissions/requestApproval"
            || !context.PermissionSelections.TryGetValue(entry.InteractionId, out PermissionSelectionSet? selection)
            || !selection.TryBuild(request.SelectedPermissionIds, request.Scope, out JsonElement response, out string safeError))
        {
            throw new ArgumentException("The permission selection is invalid or no longer active.", nameof(request));
        }

        pendingInteractions.TryComplete(entry.Key, entry, response);
    }

    public async Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken)
    {
        ConnectionContext? context = Volatile.Read(ref connectionContext);
        if (context is null
            || !pendingInteractions.TryGetByInteractionId(context.Generation, request.RequestId, out PendingInteractionEntry entry)
            || entry.Method != "mcpServer/elicitation/request"
            || !context.McpElicitations.TryGetValue(entry.InteractionId, out McpElicitationForm? form))
        {
            return;
        }

        if (request.Values.Count != 0 && (form.Request.Kind == McpElicitationKind.Url
            || request.Action is McpElicitationAction.Decline or McpElicitationAction.Cancel))
        {
            throw new ArgumentException("Values are not allowed for this MCP elicitation response.", nameof(request));
        }

        JsonElement response;
        switch (request.Action)
        {
            case McpElicitationAction.Accept when form.Request.Kind == McpElicitationKind.Form:
                if (!form.TryValidateValues(request.Values, out JsonElement content, out string safeError))
                {
                    throw new ArgumentException(safeError, nameof(request));
                }

                response = JsonSerializer.SerializeToElement(new { action = "accept", content });
                break;
            case McpElicitationAction.Accept when form.Request.Kind == McpElicitationKind.Url:
                response = JsonSerializer.SerializeToElement(new { action = "accept" });
                break;
            case McpElicitationAction.Decline:
                response = JsonSerializer.SerializeToElement(new { action = "decline" });
                break;
            case McpElicitationAction.Cancel:
                response = JsonSerializer.SerializeToElement(new { action = "cancel" });
                break;
            default:
                throw new ArgumentException("The MCP elicitation response is invalid.", nameof(request));
        }

        if (pendingInteractions.TryComplete(entry.Key, entry, response))
        {
            RevokeAuthorizationActionsForOwner(context, entry.InteractionId);
        }
    }

    private async Task<JsonElement> HandleUserInputRequestAsync(ConnectionContext context, JsonElement originalRequestId, string requestId, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (parameters.GetProperty("questions").EnumerateArray().Any(question => GetBoolean(question, "isSecret") == true))
        {
            await EmitUnsupportedInteractionAsync(new UnsupportedInteractionNotice
            {
                Kind = UnsupportedInteractionKind.SecretInput,
                Message = "This request asks for secret input, which this extension cannot collect safely.",
                ThreadId = GetString(parameters, "threadId"),
                TurnId = GetString(parameters, "turnId"),
            }, cancellationToken).ConfigureAwait(false);
            return EmptyUserInputResponse();
        }

        var key = new PendingInteractionKey(context.Generation, requestId);
        JsonElement timeoutResponse = EmptyUserInputResponse();
        if (!pendingInteractions.TryAdd(key, "item/tool/requestUserInput", originalRequestId, parameters,
                TimeSpan.FromMinutes(5), timeoutResponse, out PendingInteractionEntry entry))
        {
            throw new JsonRpcRemoteException(-32600, "The user-input request is no longer active.");
        }

        if (entry.Completion.IsCompleted)
        {
            PendingInteractionResult earlyResult = await entry.Completion.ConfigureAwait(false);
            if (earlyResult.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
            {
                throw new JsonRpcRequestResolvedException();
            }

            return earlyResult.Response;
        }

        UserInputRequest request = CreateUserInputRequest(entry.InteractionId, parameters, out Dictionary<string, Dictionary<string, string>> optionLabels);
        context.UserInputProjections[entry.InteractionId] = new UserInputProjection(request, optionLabels);
        if (UserInputRequested is not null)
        {
            await UserInputRequested(request, cancellationToken).ConfigureAwait(false);
        }

        PendingInteractionResult result = await entry.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        context.UserInputProjections.TryRemove(entry.InteractionId, out _);
        RevokeAuthorizationActionsForOwner(context, entry.InteractionId);
        if (ShouldNotifyPendingResolution(context))
        {
            await EmitUserInputResolvedAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }

        if (result.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
        {
            throw new JsonRpcRequestResolvedException();
        }

        return result.Response;
    }

    private async Task<JsonElement> HandlePermissionSelectionRequestAsync(
        ConnectionContext context,
        JsonElement originalRequestId,
        string requestId,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        ValidateApprovalParameters("item/permissions/requestApproval", parameters);
        ApprovalRequest policyRequest = CreateApprovalRequest(requestId, "item/permissions/requestApproval", parameters);
        if (policyRequest.IsPolicyBlocked
            || !parameters.TryGetProperty("permissions", out JsonElement requestedPermissions)
            || !PermissionSelectionBuilder.TryCreate(requestedPermissions, value => redactor.Redact(value) ?? string.Empty,
                static () => Guid.NewGuid().ToString("N"), out PermissionSelectionSet? selection)
            || selection is null)
        {
            return JsonSerializer.SerializeToElement(new { permissions = new { }, scope = "turn" });
        }

        var key = new PendingInteractionKey(context.Generation, requestId);
        JsonElement timeoutResponse = JsonSerializer.SerializeToElement(new { permissions = new { }, scope = "turn" });
        if (!pendingInteractions.TryAdd(key, "item/permissions/requestApproval", originalRequestId, parameters,
                TimeSpan.FromMinutes(5), timeoutResponse, out PendingInteractionEntry entry))
        {
            return timeoutResponse;
        }

        if (entry.Completion.IsCompleted)
        {
            PendingInteractionResult earlyResult = await entry.Completion.ConfigureAwait(false);
            if (earlyResult.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
            {
                throw new JsonRpcRequestResolvedException();
            }

            return earlyResult.Response;
        }

        context.PermissionSelections[entry.InteractionId] = selection;
        var request = new PermissionRequest
        {
            RequestId = entry.InteractionId,
            ThreadId = GetBoundedString(parameters, "threadId", 256) ?? string.Empty,
            TurnId = GetString(parameters, "turnId") ?? string.Empty,
            ItemId = GetString(parameters, "itemId"),
            Reason = redactor.Redact(GetString(parameters, "reason")),
            RequestedPermissions = selection.RequestedPermissions,
        };
        if (PermissionRequested is not null)
        {
            await PermissionRequested(request, cancellationToken).ConfigureAwait(false);
        }

        PendingInteractionResult result = await entry.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        context.PermissionSelections.TryRemove(entry.InteractionId, out _);
        if (ShouldNotifyPendingResolution(context))
        {
            await EmitPermissionResolvedAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }

        if (result.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
        {
            throw new JsonRpcRequestResolvedException();
        }

        return result.Response;
    }

    private async Task<JsonElement> HandleMcpElicitationRequestAsync(
        ConnectionContext context,
        JsonElement originalRequestId,
        string requestId,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        string? incomingServerName = GetString(parameters, "serverName");
        string? incomingElicitationId = GetString(parameters, "elicitationId");
        if ((incomingServerName is not null && !IsValidOptionalMcpIdentityComponent(incomingServerName))
            || !IsValidOptionalMcpIdentityComponent(GetString(parameters, "threadId"))
            || (incomingElicitationId is not null && !IsValidOptionalMcpIdentityComponent(incomingElicitationId))
            || (parameters.TryGetProperty("environmentId", out JsonElement incomingEnvironmentId)
                && incomingEnvironmentId.ValueKind != JsonValueKind.Null
                && !TryReadMcpEnvironmentId(parameters, out _)))
        {
            throw new JsonRpcRemoteException(-32602, "The MCP elicitation request is invalid.");
        }

        ProtectedAuthorizationUrlInfo? protectedUrlInfo = null;
        if (!McpElicitationFormParser.TryParse(parameters, requestId, static () => Guid.NewGuid().ToString("N"),
                url => authorizationUrls.TryStore(context.Generation, url, out ProtectedAuthorizationUrlInfo info)
                    ? protectedUrlInfo = info
                    : null,
                out McpElicitationForm? form, out McpElicitationParseRefusal refusal)
            || form is null)
        {
            if (refusal.Status == McpElicitationParseStatus.Invalid)
            {
                throw new JsonRpcRemoteException(-32602, "The MCP elicitation request is invalid.");
            }

            await EmitUnsupportedInteractionAsync(new UnsupportedInteractionNotice
            {
                Kind = refusal.UnsupportedKind ?? UnsupportedInteractionKind.McpElicitationSchema,
                Message = refusal.SafeReason,
                ThreadId = GetString(parameters, "threadId"),
                TurnId = GetString(parameters, "turnId"),
            }, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(new { action = "cancel" });
        }

        string? rawEnvironmentId = null;
        bool hasRegistrationIdentity = IsMcpEnvironmentIdentityEnabled(context)
            && TryReadMcpEnvironmentId(parameters, out rawEnvironmentId);
        form.Request.HasRegistrationIdentity = hasRegistrationIdentity;
        form.Request.EnvironmentId = hasRegistrationIdentity ? rawEnvironmentId : null;
        form.Request.DisplayEnvironmentId = hasRegistrationIdentity && rawEnvironmentId is not null ? redactor.Redact(rawEnvironmentId) : null;
        form.Request.DisplayServerName = redactor.Redact(form.Request.ServerName) ?? string.Empty;
        ReadMcpToolApprovalMetadata(parameters, form.Request);
        form.Request.ThreadId = GetString(parameters, "threadId");

        var key = new PendingInteractionKey(context.Generation, requestId);
        JsonElement timeoutResponse = JsonSerializer.SerializeToElement(new { action = "cancel" });
        if (!pendingInteractions.TryAdd(key, "mcpServer/elicitation/request", originalRequestId, parameters,
                TimeSpan.FromMinutes(5), timeoutResponse, out PendingInteractionEntry entry))
        {
            if (protectedUrlInfo is not null)
            {
                authorizationUrls.Remove(context.Generation, protectedUrlInfo.ActionId);
            }

            return timeoutResponse;
        }

        if (entry.Completion.IsCompleted)
        {
            if (protectedUrlInfo is not null)
            {
                authorizationUrls.Remove(context.Generation, protectedUrlInfo.ActionId);
            }

            PendingInteractionResult earlyResult = await entry.Completion.ConfigureAwait(false);
            if (earlyResult.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
            {
                throw new JsonRpcRequestResolvedException();
            }

            return earlyResult.Response;
        }

        form.Request.RequestId = entry.InteractionId;
        context.McpElicitations[entry.InteractionId] = form;
        if (protectedUrlInfo is not null)
        {
            context.AuthorizationActionOwners[protectedUrlInfo.ActionId] = entry.InteractionId;
        }
        if (McpElicitationRequested is not null)
        {
            await McpElicitationRequested(form.Request, cancellationToken).ConfigureAwait(false);
        }

        PendingInteractionResult result = await entry.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        context.McpElicitations.TryRemove(entry.InteractionId, out _);
        RevokeAuthorizationActionsForOwner(context, entry.InteractionId);
        if (ShouldNotifyPendingResolution(context))
        {
            await EmitMcpElicitationResolvedAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }

        if (result.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
        {
            throw new JsonRpcRequestResolvedException();
        }

        return result.Response;
    }

    private UserInputRequest CreateUserInputRequest(
        string requestId,
        JsonElement parameters,
        out Dictionary<string, Dictionary<string, string>> optionLabelsByQuestion)
    {
        var questions = new List<UserInputQuestion>();
        optionLabelsByQuestion = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("questions", out JsonElement questionArray)
            && questionArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement question in questionArray.EnumerateArray())
            {
                if (question.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var options = new List<UserInputOption>();
                var optionLabels = new Dictionary<string, string>(StringComparer.Ordinal);
                if (question.TryGetProperty("options", out JsonElement optionArray)
                    && optionArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement option in optionArray.EnumerateArray())
                    {
                        if (option.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string optionId = Guid.NewGuid().ToString("N");
                        string rawLabel = GetString(option, "label") ?? string.Empty;
                        optionLabels[optionId] = rawLabel;
                        options.Add(new UserInputOption
                        {
                            OptionId = optionId,
                            Label = redactor.Redact(rawLabel) ?? string.Empty,
                            Description = redactor.Redact(GetString(option, "description")),
                        });
                    }
                }

                string questionId = GetString(question, "id") ?? string.Empty;
                optionLabelsByQuestion[questionId] = optionLabels;
                questions.Add(new UserInputQuestion
                {
                    Id = questionId,
                    Header = redactor.Redact(GetString(question, "header")),
                    Question = redactor.Redact(GetString(question, "question")),
                    IsOther = GetBoolean(question, "isOther") == true,
                    Options = options,
                });
            }
        }

        return new UserInputRequest
        {
            RequestId = requestId,
            ThreadId = GetBoundedString(parameters, "threadId", 256) ?? string.Empty,
            TurnId = GetString(parameters, "turnId") ?? string.Empty,
            ItemId = GetString(parameters, "itemId"),
            IsBlocking = GetBoolean(parameters, "isBlocking") == true,
            Questions = questions,
        };
    }

    private static JsonElement ValidateAnswers(
        UserInputProjection projection,
        IDictionary<string, UserInputAnswer> answers)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (answers.Keys.Any(key => !projection.Request.Questions.Any(question => string.Equals(question.Id, key, StringComparison.Ordinal)))
            || projection.Request.IsBlocking && projection.Request.Questions.Any(question => !answers.ContainsKey(question.Id)))
        {
            throw new ArgumentException("The submitted answers do not match this request.", nameof(answers));
        }

        foreach ((string questionId, UserInputAnswer? answer) in answers)
        {
            UserInputQuestion question = projection.Request.Questions.Single(question => string.Equals(question.Id, questionId, StringComparison.Ordinal));
            Dictionary<string, string> optionLabels = projection.OptionLabelsByQuestion[question.Id];
            if (answer is null)
            {
                throw new ArgumentException("An answer is invalid.", nameof(answers));
            }

            if (answer.Kind == UserInputAnswerKind.FreeText && question.Options.Count == 0 && !question.IsOther
                && answer.OptionIds.Count == 0 && answer.Text is not null && answer.Text.Length <= 65536)
            {
                result[question.Id] = new { answers = new[] { answer.Text } };
            }
            else if (answer.Kind == UserInputAnswerKind.Other && question.IsOther
                && answer.OptionIds.Count == 0 && answer.Text is not null && answer.Text.Length <= 65536)
            {
                result[question.Id] = new { answers = new[] { answer.Text } };
            }
            else if (answer.Kind == UserInputAnswerKind.SelectedOptions && answer.OptionIds.Count == 1
                && answer.Text is null
                && optionLabels.TryGetValue(answer.OptionIds[0], out string? rawLabel))
            {
                result[question.Id] = new { answers = new[] { rawLabel } };
            }
            else
            {
                throw new ArgumentException("An answer does not match the question options.", nameof(answers));
            }
        }

        return JsonSerializer.SerializeToElement(new { answers = result });
    }

    private List<object> BuildTurnInput(StartTurnRequest request)
    {
        var input = new List<object>();
        if (!string.IsNullOrEmpty(request.Text))
        {
            input.Add(new { type = "text", text = request.Text });
        }

        if (request.Skill is not null)
        {
            input.Add(new
            {
                type = "skill",
                name = request.Skill.Name,
                path = request.Skill.Path,
            });
        }

        var includedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int attachmentCount = 0;
        foreach (AttachmentInfo attachment in request.Attachments)
        {
            bool isImage = string.Equals(attachment.Kind, "image", StringComparison.OrdinalIgnoreCase);
            bool isMention = string.Equals(attachment.Kind, "mention", StringComparison.OrdinalIgnoreCase)
                || string.Equals(attachment.Kind, "file", StringComparison.OrdinalIgnoreCase);
            if (!isImage && !isMention)
            {
                continue;
            }

            // A partial attachment list must never be sent: a missing, unreadable, or protected
            // file rejects the whole turn, naming only the file.
            if (!TryNormalizeReadableFile(attachment.Path, allowOutsideWorkspace: true, out string normalizedPath))
            {
                throw new AttachmentRejectedException(
                    $"The attachment '{SafeAttachmentName(attachment.Path)}' is missing, unreadable, or protected. "
                    + "Remove it or attach a readable file.");
            }

            // An explicit attachment the remote server cannot see must never be dropped silently:
            // the user would believe the model received it. Reject the turn with a fixable reason.
            if (!TryMapLocalPathForServer(normalizedPath, out string serverPath))
            {
                throw new AttachmentRejectedException(
                    $"The attachment '{Path.GetFileName(normalizedPath)}' is outside the remote profile's local root, "
                    + "so the remote app-server cannot read it. Remove it or move it under the mapped local root.");
            }

            if (!includedPaths.Add(normalizedPath))
            {
                continue;
            }

            // Every entry is validated; an excess attachment rejects the turn instead of being
            // dropped from the list.
            if (++attachmentCount > MaxTurnAttachments)
            {
                throw new AttachmentRejectedException(
                    $"At most {MaxTurnAttachments} attachments can be sent in one turn. Remove some, then send again.");
            }

            if (isImage)
            {
                input.Add(new
                {
                    type = "localImage",
                    path = serverPath,
                });
            }
            else
            {
                input.Add(new
                {
                    type = "mention",
                    name = Path.GetFileName(normalizedPath),
                    path = serverPath,
                });
            }
        }

        if (request.IdeContext is null)
        {
            return input;
        }

        string? activeDocumentPath = request.IdeContext.ActiveDocumentPath;
        if (TryNormalizeReadableFile(activeDocumentPath, allowOutsideWorkspace: false, out string normalizedActivePath)
            && TryMapLocalPathForServer(normalizedActivePath, out string activeServerPath)
            && includedPaths.Add(normalizedActivePath))
        {
            input.Add(new
            {
                type = "mention",
                name = Path.GetFileName(normalizedActivePath),
                path = activeServerPath,
            });
        }

        foreach (string path in request.IdeContext.ReferencedFilePaths.Take(10))
        {
            if (!TryNormalizeReadableFile(path, allowOutsideWorkspace: false, out string normalizedPath)
                || !TryMapLocalPathForServer(normalizedPath, out string serverPath)
                || !includedPaths.Add(normalizedPath))
            {
                continue;
            }

            input.Add(new
            {
                type = "mention",
                name = Path.GetFileName(normalizedPath),
                path = serverPath,
            });
        }

        string? selection = LimitUtf8(request.IdeContext.SelectionText, 32 * 1024);
        if (!string.IsNullOrEmpty(selection))
        {
            string? selectionPath = request.IdeContext.SelectionFilePath;
            string? serverSelectionPath = selectionPath is not null
                && TryMapLocalPathForServer(selectionPath, out string mappedSelectionPath)
                ? mappedSelectionPath
                : null;
            string header = IsWorkspacePath(selectionPath)
                ? $"IDE selection from {serverSelectionPath ?? "the active document"}:"
                : "IDE selection:";
            input.Add(new
            {
                type = "text",
                text = $"{header}{Environment.NewLine}{selection}",
            });
        }

        return input;
    }

    private async Task ValidateSkillInvocationAsync(
        SkillInvocationInfo invocation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(invocation.Name)
            || string.IsNullOrWhiteSpace(invocation.Scope)
            || string.IsNullOrWhiteSpace(invocation.Path))
        {
            throw new SkillInvocationRejectedException("The selected skill identity is incomplete.");
        }

        ListSkillsResult catalog = await ListSkillsAsync(forceReload: true, cancellationToken).ConfigureAwait(false);
        bool exactEnabled = catalog.IsSupported
            && !catalog.IsStale
            && catalog.Skills.Any(skill =>
                skill.Enabled
                && string.Equals(skill.Name, invocation.Name, StringComparison.Ordinal)
                && string.Equals(skill.Scope, invocation.Scope, StringComparison.Ordinal)
                && string.Equals(skill.Path, invocation.Path, StringComparison.Ordinal));
        if (!exactEnabled)
        {
            throw new SkillInvocationRejectedException("The selected skill is stale, disabled, or unavailable.");
        }
    }

    private bool IsWorkspacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string workspace = Path.GetFullPath(options.WorkingDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(path);
            return candidate.StartsWith(workspace, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private string MapLocalPathForServer(string localPath)
    {
        if (remotePathMapper is null)
        {
            return localPath;
        }

        if (LocalPath.TryCreate(localPath, out LocalPath parsed)
            && remotePathMapper.TryMapLocalToServer(
                parsed,
                localPathBoundary,
                out ServerPath serverPath,
                out _))
        {
            return serverPath.Value;
        }

        throw new InvalidOperationException("The local path cannot be safely mapped to the remote working root.");
    }

    private bool TryMapLocalPathForServer(string localPath, out string serverPath)
    {
        if (remotePathMapper is null)
        {
            serverPath = localPath;
            return true;
        }

        serverPath = string.Empty;
        if (!LocalPath.TryCreate(localPath, out LocalPath parsed)
            || !remotePathMapper.TryMapLocalToServer(
                parsed,
                localPathBoundary,
                out ServerPath mapped,
                out _))
        {
            return false;
        }

        serverPath = mapped.Value;
        return true;
    }

    private string? MapServerPathToLocal(string? serverPath)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || remotePathMapper is null)
        {
            return serverPath;
        }

        return ServerPath.TryCreate(serverPath, out ServerPath parsed)
            && remotePathMapper.TryMapServerToLocal(
                parsed,
                localPathBoundary,
                out LocalPath localPath,
                out _)
                ? localPath.Value
            : null;
    }

    // A remote thread's working directory is a server path. It is shown only as its mapped local
    // path; an unmappable value becomes a fixed label so the raw server layout is not displayed.
    private string? DisplayThreadWorkingDirectory(string? serverCwd)
    {
        if (remotePathMapper is null || string.IsNullOrWhiteSpace(serverCwd))
        {
            return serverCwd;
        }

        return MapServerPathToLocal(serverCwd) ?? RemoteWorkingDirectoryLabel;
    }

    private static string SafeAttachmentName(string? path)
    {
        string name;
        try
        {
            name = Path.GetFileName(path ?? string.Empty);
        }
        catch (ArgumentException)
        {
            name = string.Empty;
        }

        name = new string(name.Where(static c => !char.IsControl(c)).Take(128).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    private bool TryNormalizeReadableFile(string? path, bool allowOutsideWorkspace, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        PathAccessResult result = pathAccessPolicy.Evaluate(path, options.WorkingDirectory);
        if (!result.IsValid
            || (!allowOutsideWorkspace && !result.IsWithinWorkspace)
            || protectedDirectoryPolicy.IsProtected(result.NormalizedPath)
            || !File.Exists(result.NormalizedPath))
        {
            return false;
        }

        normalizedPath = result.NormalizedPath;
        return true;
    }

    private static string? LimitUtf8(string? value, int maximumBytes)
    {
        if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) <= maximumBytes)
        {
            return value;
        }

        int low = 0;
        int high = value.Length;
        while (low < high)
        {
            int middle = low + ((high - low + 1) / 2);
            if (Encoding.UTF8.GetByteCount(value.AsSpan(0, middle)) <= maximumBytes)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        if (low > 0 && char.IsHighSurrogate(value[low - 1]))
        {
            low--;
        }

        return value[..low];
    }

    private static object CreateReviewTarget(ReviewTarget target)
    {
        string? value = string.IsNullOrWhiteSpace(target.Value) ? null : target.Value.Trim();
        return target.Kind switch
        {
            ReviewTargetKind.UncommittedChanges => new { type = "uncommittedChanges" },
            ReviewTargetKind.BaseBranch when value is not null => new { type = "baseBranch", branch = value },
            ReviewTargetKind.Commit when value is not null => new { type = "commit", sha = value, title = target.Title },
            ReviewTargetKind.Custom when value is not null => new { type = "custom", instructions = value },
            _ => throw new ArgumentException("The selected review target requires a value.", nameof(target)),
        };
    }

    private static void ValidateGoalRequest(SetThreadGoalRequest request)
    {
        ValidateGoalObjective(request.Objective);
        ValidateGoalTokenBudget(request.TokenBudget);
    }

    private static void ValidateFeedbackRequest(UploadFeedbackRequest request)
    {
        ValidateFeedbackClassification(request.Classification);
        ValidateFeedbackReason(request.Reason);
        ValidateFeedbackTags(request.Tags);
    }

    private static void ValidateGoalObjective(string? objective)
    {
        if (objective is not null && (string.IsNullOrWhiteSpace(objective) || objective.Length > 4_000))
        {
            throw new ArgumentOutOfRangeException(
                nameof(objective),
                "A goal objective must contain between 1 and 4,000 characters.");
        }
    }

    private static void ValidateGoalTokenBudget(long? tokenBudget)
    {
        if (tokenBudget is not null && tokenBudget <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tokenBudget), "A token budget must be greater than zero.");
        }
    }

    private static void ValidateFeedbackClassification(string classification)
    {
        if (string.IsNullOrWhiteSpace(classification) || classification.Length > 64)
        {
            throw new ArgumentOutOfRangeException(
                nameof(classification),
                "A feedback classification must contain between 1 and 64 characters.");
        }
    }

    private static void ValidateFeedbackReason(string? reason)
    {
        if (reason?.Length > 4_000)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "Feedback text cannot exceed 4,000 characters.");
        }
    }

    private static void ValidateFeedbackTags(IReadOnlyDictionary<string, string> tags)
    {
        if (tags.Count > 20
            || tags.Any(pair => pair.Key.Length > 128 || pair.Value.Length > 128))
        {
            throw new ArgumentOutOfRangeException(nameof(tags), "Feedback tags exceed the supported limits.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        ConnectionContext? context = Interlocked.Exchange(ref connectionContext, null);
        if (context is not null)
        {
            mcpToolCallProgress.ResetConnection(context.Generation);
            context.Detach();
            CancelPending(context.Generation);
        }
        await ResetSkillsBackgroundRefreshAsync().ConfigureAwait(false);
        skillsBackgroundRefreshCancellation.Cancel();
        skillsBackgroundRefreshCancellation.Dispose();
        await RetireStreamingBufferAsync().ConfigureAwait(false);

        pendingInteractions.Dispose();
        authorizationUrls.Dispose();
        skillsCacheGate.Dispose();
    }

    private async Task<JsonElement> OnServerRequestAsync(ConnectionContext context, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        ConnectionContext? previousContext = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            return await OnServerRequestCoreAsync(context, message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            emittingContext.Value = previousContext;

            // Requests answered without a registry entry (auto-approved, policy-declined, refused)
            // must still count as completed so a later serverRequest/resolved does not leave a
            // stale pre-registration marker behind.
            if (message.Id is { } id && JsonRpcRequestId.TryGetKey(id, out string requestKey))
            {
                pendingInteractions.MarkHandled(new PendingInteractionKey(context.Generation, requestKey));
            }
        }
    }

    private async Task<JsonElement> OnServerRequestCoreAsync(ConnectionContext context, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            throw new JsonRpcRemoteException(-32000, "The app-server connection generation is no longer active.");
        }
        JsonElement originalRequestId = message.Id
            ?? throw new JsonRpcRemoteException(-32600, "The server request has no JSON-RPC id.");
        if (!JsonRpcRequestId.TryGetKey(originalRequestId, out string requestId))
        {
            throw new JsonRpcRemoteException(-32600, "The server request id is invalid.");
        }
        JsonElement parameters = message.Params ?? JsonSerializer.SerializeToElement(new { });
        string method = message.Method ?? string.Empty;

        if (method == "item/tool/requestUserInput")
        {
            ValidateUserInputParameters(parameters);
            return await HandleUserInputRequestAsync(context, originalRequestId, requestId, parameters, cancellationToken).ConfigureAwait(false);
        }

        if (method == "item/permissions/requestApproval")
        {
            return await HandlePermissionSelectionRequestAsync(context, originalRequestId, requestId, parameters, cancellationToken).ConfigureAwait(false);
        }

        if (method == "mcpServer/elicitation/request")
        {
            return await HandleMcpElicitationRequestAsync(context, originalRequestId, requestId, parameters, cancellationToken).ConfigureAwait(false);
        }

        // Only known approval requests may enter the approval policy and grant store.  App
        // server requests are untrusted input; routing an unknown request to this path could
        // accidentally grant permissions for a future method with different semantics.
        if (!IsApprovalRequestMethod(method))
        {
            throw new JsonRpcRemoteException(-32601, $"Unsupported server request method '{method}'.");
        }

        ValidateApprovalParameters(method, parameters);

        if (IsHumanCommandRequest(method, parameters) && HasUnshownHumanCommandPermissions(parameters))
        {
            // These permissions are not shown on the organization checkpoint card. Decline until
            // the UI can present an accurate, redacted summary before offering approval.
            WorkerDiagnostics.Write(redactor.Redact(
                "organization checkpoint declined because requested permissions are not shown") ?? string.Empty);
            return CommandApprovalClassification.Refusal(parameters);
        }

        ApprovalRequest request = CreateApprovalRequest(requestId, method, parameters);
        bool isCommand = method == "item/commandExecution/requestApproval";
        CommandApprovalClassification classification = CommandApprovalClassification.Classify(parameters);
        if (request.IsPolicyBlocked)
        {
            return isCommand ? CommandApprovalClassification.Refusal(parameters) : ApprovalResponse("decline");
        }

        if (isCommand && !classification.IsValid)
        {
            return CommandApprovalClassification.Refusal(parameters);
        }

        bool isHumanCommand = request.IsHumanCommand;
        bool canOfferPersistentApprovals = isCommand
            ? classification.AllowsSessionReuse
            : CanOfferPersistentApprovals(parameters);
        request.IsAdditionalApproval = isCommand && classification.RequiresIndividualApproval;
        if (!(isHumanCommand
                ? OfferedCommandChoiceSet.TryCreateHumanCommand(parameters, value => redactor.Redact(value) ?? string.Empty,
                    static () => Guid.NewGuid().ToString("N"), out OfferedCommandChoiceSet? choices)
                : OfferedCommandChoiceSet.TryCreate(parameters, value => redactor.Redact(value) ?? string.Empty,
                    static () => Guid.NewGuid().ToString("N"), out choices,
                    allowPersistentApprovals: canOfferPersistentApprovals))
            || choices is null)
        {
            return isCommand
                ? CommandApprovalClassification.Refusal(parameters)
                : throw new JsonRpcRemoteException(-32602, "The command-approval choices are invalid.");
        }

        request.Choices = isHumanCommand ? Array.Empty<ApprovalChoice>() : choices.Choices;
        if (isCommand && classification.Kind == CommandApprovalKind.Command && !classification.HasCallback
            && choices.TryResolveDecision("acceptForSession", out _)
            && (context.PeerVersion is null
                || context.PeerVersion.CompareTo(CodexCliVersion.LegacyApprovalRetryWarningThreshold) < 0))
        {
            const string warning = "This server may execute retries without a separate approval prompt.";
            request.Reason = string.IsNullOrWhiteSpace(request.Reason) ? warning : request.Reason + "\n" + warning;
        }

        if (isHumanCommand)
        {
            request.AvailableDecisions = choices.AvailableDecisions;
        }
        else if (!canOfferPersistentApprovals)
        {
            request.AvailableDecisions = request.AvailableDecisions
                .Where(decision => decision is ApprovalDecision.Accept or ApprovalDecision.Decline or ApprovalDecision.Cancel)
                .ToArray();
        }
        if (!isHumanCommand
            && CanReuseSessionApproval(parameters)
            && context.ApprovalGrants.FindApproval(request) is { Scope: ApprovalScope.Session } sessionGrant
            && choices.TryResolveDecision("acceptForSession", out JsonElement automaticResponse))
        {
            await EmitApprovalAuditAsync(request, ApprovalAuditAction.AutoApproved, sessionGrant.Scope, cancellationToken).ConfigureAwait(false);
            return automaticResponse;
        }

        var key = new PendingInteractionKey(context.Generation, requestId);
        if (!pendingInteractions.TryAdd(key, method, originalRequestId, parameters, TimeSpan.FromMinutes(5),
                ApprovalResponse("cancel"), out PendingInteractionEntry entry))
        {
            throw new JsonRpcRemoteException(-32600, "The approval request is no longer active.");
        }

        if (entry.Completion.IsCompleted)
        {
            PendingInteractionResult earlyResult = await entry.Completion.ConfigureAwait(false);
            if (earlyResult.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
            {
                throw new JsonRpcRequestResolvedException();
            }

            return earlyResult.Response;
        }

        request.RequestId = entry.InteractionId;
        request.ExpiresAtUtc = timeProvider.GetUtcNow().AddMinutes(5);
        context.CommandChoices[entry.InteractionId] = choices;
        if (ApprovalRequested is not null)
        {
            await ApprovalRequested(request, cancellationToken).ConfigureAwait(false);
        }

        PendingInteractionResult result = await entry.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        context.CommandChoices.TryRemove(entry.InteractionId, out _);
        if (result.Kind is PendingInteractionCompletionKind.ExternallyResolved or PendingInteractionCompletionKind.GenerationRetired)
        {
            throw new JsonRpcRequestResolvedException();
        }

        if (ShouldNotifyPendingResolution(context))
        {
            await EmitApprovalResolvedAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }

        if (result.Kind == PendingInteractionCompletionKind.InvalidRequest)
        {
            throw new JsonRpcRemoteException(-32602, "The approval request offers no valid refusal.");
        }

        return result.Response;
    }

    private async Task OnNotificationAsync(ConnectionContext context, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        ConnectionContext? previousContext = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            await OnNotificationCoreAsync(context, message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            emittingContext.Value = previousContext;
        }
    }

    private async Task OnNotificationCoreAsync(ConnectionContext context, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            return;
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            context.Lifetime.Token);
        try
        {
            await DispatchNotificationAsync(context, message, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !linked.Token.IsCancellationRequested)
        {
            // Report request timeouts too; stay silent only when the notification or connection was canceled.
            await EmitAsync(new ConversationEvent
            {
                Kind = ConversationEventKind.Error,
                Text = $"Unhandled notification '{redactor.Redact(message.Method)}': {redactor.Redact(ex.Message)}",
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task DispatchNotificationAsync(ConnectionContext context, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        string method = message.Method ?? string.Empty;
        JsonElement parameters = message.Params ?? JsonSerializer.SerializeToElement(new { });
        EnsureCurrent(context);
        if (method == "account/gatewayOAuth/changed")
        {
            await HandleGatewayOAuthChangedAsync(context, parameters, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == "mcpServer/oauthLogin/completed")
        {
            await HandleMcpOAuthCompletedAsync(context, parameters, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == "mcpServer/startupStatus/updated")
        {
            await HandleMcpStartupStatusAsync(context, parameters, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == "skills/changed")
        {
            long generation = InvalidateSkillsCache();
            await DeletePersistedSkillsAsync(cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            if (SkillsChanged is not null)
            {
                await SkillsChanged(new SkillsChangedEvent { Generation = generation }, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (method == "thread/readState/changed")
        {
            if (context.ExperimentalApi && ThreadReadStateChanged is not null)
            {
                await ThreadReadStateChanged(
                    new ThreadReadStateChangedEvent
                    {
                        ThreadId = GetBoundedString(parameters, "threadId", 256) ?? string.Empty,
                        State = ReadThreadReadState(parameters, "readState"),
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (method is "thread/archived" or "thread/unarchived" or "thread/deleted" or "thread/reverted" or "thread/section/changed")
        {
            string? changedThreadId = GetBoundedString(parameters, "threadId", 256);
            Func<ThreadHistoryChangedEvent, CancellationToken, Task>? handlers = ThreadHistoryChanged;
            if (!string.IsNullOrWhiteSpace(changedThreadId) && handlers is not null)
            {
                var change = new ThreadHistoryChangedEvent
                {
                    ThreadId = changedThreadId,
                    ChangeKind = method,
                    SectionId = GetBoundedString(parameters, "sectionId", 256),
                    StatePartitionFingerprint = context.StatePartitionFingerprint,
                    OwnerGeneration = context.OwnerGeneration,
                    ConnectionGeneration = context.Generation,
                };
                foreach (Func<ThreadHistoryChangedEvent, CancellationToken, Task> handler in handlers.GetInvocationList()
                    .Cast<Func<ThreadHistoryChangedEvent, CancellationToken, Task>>())
                {
                    try
                    {
                        await handler(change, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        WorkerDiagnostics.Write("thread history notification subscriber failed", exception);
                    }
                }
            }

            return;
        }

        string? threadId = GetString(parameters, "threadId");
        if (method == "thread/attachment/updated")
        {
            ThreadAttachmentUpdatedEvent? attachmentEvent = ReadThreadAttachmentUpdated(parameters);
            if (attachmentEvent is not null && ThreadAttachmentUpdated is not null)
            {
                await ThreadAttachmentUpdated(attachmentEvent, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        string? turnId = GetString(parameters, "turnId");
        string? itemId = GetString(parameters, "itemId");
        bool suppressTurnEvent = false;
        if (method == "turn/started" && parameters.TryGetProperty("turn", out JsonElement startedTurn))
        {
            threadId ??= GetString(startedTurn, "threadId");
            string? startedTurnId = GetString(startedTurn, "id");
            string? startedRootTurnId = GetString(startedTurn, "rootTurnId");
            lock (turnStateLock)
            {
                bool trackedThread = IsTrackedTurnThreadLocked(threadId);
                // A late turn/started notification must not revive a completed turn.
                if (startedTurnId is not null
                    && !IsTurnCompletedLocked(context.Generation, threadId, startedTurnId, startedRootTurnId))
                {
                    if (threadId is not null)
                    {
                        RecordKnownBusyTurnLocked(context.Generation, threadId, startedTurnId, startedRootTurnId);
                    }

                    turnId = startedTurnId;
                    if (trackedThread)
                    {
                        ActiveTurnId = startedTurnId;
                        activeRootTurnId = startedRootTurnId;
                        ClearUnconfirmedTurnLocked(threadId);
                    }
                    else
                    {
                        suppressTurnEvent = true;
                    }
                }
                else
                {
                    suppressTurnEvent = true;
                }
            }

            if (!suppressTurnEvent)
            {
                mcpToolCallProgress.OnTurnStarted(context.Generation, context.OwnerGeneration, threadId, turnId);
            }
        }
        else if (method == "turn/completed")
        {
            // The wire shape is { threadId, turn: { id } }; a top-level turnId is accepted only as
            // a fallback so the (generation, thread, turn) key is never lost for a real completion.
            string? notifiedTurnId = turnId
                ?? (parameters.TryGetProperty("turn", out JsonElement completedTurn)
                    ? GetString(completedTurn, "id")
                    : null);
            string? completedId = notifiedTurnId;
            string? completedRootTurnId = parameters.TryGetProperty("turn", out JsonElement completedTurnForRoot)
                ? GetString(completedTurnForRoot, "rootTurnId")
                : null;
            bool otherThread;
            string? completedThreadId;
            lock (turnStateLock)
            {
                otherThread = !IsTrackedTurnThreadLocked(threadId);
                completedThreadId = threadId
                    ?? (otherThread ? null : ActiveThreadId ?? pendingTurnThreadId ?? unconfirmedTurnThreadId);
                completedId ??= otherThread ? null : ActiveTurnId;
                bool completionWasAlreadyRecorded = completedId is not null
                    && IsTurnCompletedLocked(context.Generation, completedThreadId, completedId, completedRootTurnId);
                bool matchesPreexistingTurn = string.Equals(pendingTurnThreadId, completedThreadId, StringComparison.Ordinal)
                    && (completedId is not null || completedRootTurnId is not null
                        ? pendingTurnPreexistingBusyTurns.Any(turn => MatchesTurnIdentity(turn, completedId, completedRootTurnId))
                        : pendingTurnPreexistingBusyTurns.Count > 0);
                if (completedThreadId is not null)
                {
                    CompleteKnownBusyTurnLocked(
                        context.Generation,
                        completedThreadId,
                        notifiedTurnId,
                        completedRootTurnId);
                }

                RecordCompletedTurnLocked(context.Generation, completedThreadId, completedId, completedRootTurnId);

                if (!otherThread
                    && (completedId is null && completedRootTurnId is null
                        || IsActiveTurnMatch(completedId, completedRootTurnId)))
                {
                    ActiveTurnId = null;
                    activeRootTurnId = null;
                }

                if (!otherThread)
                {
                    if (string.Equals(pendingTurnThreadId, completedThreadId, StringComparison.Ordinal)
                        && !completionWasAlreadyRecorded
                        && !matchesPreexistingTurn
                        && !pendingTurnStartsWithUnconfirmedTurn)
                    {
                        pendingTurnCompletionObserved = true;
                    }

                    ClearUnconfirmedTurnLocked(completedThreadId);
                }
            }

            turnId = completedId;
            mcpToolCallProgress.OnTurnCompleted(context.Generation, context.OwnerGeneration, completedThreadId, completedId);
            LogInterruptedTurnCompletion(context, completedThreadId, completedId, parameters);
            context.ApprovalGrants.EndTurn(completedThreadId, completedId);
            if (otherThread)
            {
                return;
            }
        }
        else if (method == "thread/closed")
        {
            mcpToolCallProgress.OnThreadClosed(context.Generation, context.OwnerGeneration, threadId);
            context.ApprovalGrants.EndThread(threadId);
            lock (turnStateLock)
            {
                if (threadId is not null)
                {
                    ClearKnownBusyTurnsLocked(context.Generation, threadId);
                }

                if (string.Equals(ActiveThreadId, threadId, StringComparison.Ordinal))
                {
                    ActiveThreadId = null;
                    effectiveThreadPermissions = null;
                    context.ThreadPermissions.Remove(threadId!);
                    ActiveTurnId = null;
                    activeRootTurnId = null;
                }
            }
        }

        if (method == "serverRequest/resolved")
        {
            if (parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("requestId", out JsonElement resolvedId)
                && JsonRpcRequestId.TryGetKey(resolvedId, out string requestId))
            {
                var key = new PendingInteractionKey(context.Generation, requestId);
                pendingInteractions.TryGet(key, out PendingInteractionEntry? entry);
                if (pendingInteractions.TryResolveExternally(key, entry))
                {
                    if (entry is not null && ShouldNotifyPendingResolution(context))
                    {
                        await EmitInteractionResolvedAsync(entry, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return;
        }

        if (method is "account/login/completed" or "account/updated")
        {
            SuspendWorkspaceAnnouncements(context);
            InvalidatePendingSecuritySetupRead(context);

            // The pinned notification carries only auth mode and plan, so it cannot prove that
            // the authenticated owner is unchanged. Retire the old generation before accepting
            // any later account-scoped result, even when email and plan appear unchanged.
            // Only a completion for the sign-in this owner started counts as an owner action. Any
            // other notification is verified by reading the account again: the app-server also
            // sends account/updated without an account change (for example shortly after startup).
            string? completedLoginId = method == "account/login/completed" ? GetString(parameters, "loginId") : null;
            bool loginCompleted = completedLoginId is not null
                && string.Equals(completedLoginId, context.PendingLoginId, StringComparison.Ordinal);
            bool explicitSignOutNotification = method == "account/updated"
                && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("authMode", out JsonElement authMode)
                && authMode.ValueKind == JsonValueKind.Null;
            if (context.LogoutRequested && explicitSignOutNotification)
            {
                context.ConfirmLogout();
                invalidatedAccountState = AccountState.SignedOut;
                invalidatedByOwnerAction = true;
                await InvalidateOwnerPartitionAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "account/updated"
                && context.FeatureTier >= CodexFeatureTier.Tier171
                && string.Equals(GetString(parameters, "reason"), "workspaceRoutingReady", StringComparison.Ordinal))
            {
                EnsureCurrent(context);
                if (context.AccountFingerprint is not null)
                {
                    // This 0.171 signal is only a refresh hint. The account is reread and this
                    // owner is retired if the server now reports another one.
                    await GetAccountStatusAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (!loginCompleted)
            {
                EnsureCurrent(context);

                // Before the owner's first account read completes, that read covers the change.
                if (context.AccountFingerprint is not null)
                {
                    await GetAccountStatusAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            invalidatedAccountState = AccountState.Unavailable;
            invalidatedByOwnerAction = true;
            await InvalidateOwnerPartitionAsync(context, cancellationToken).ConfigureAwait(false);
            await EmitAccountStatusAsync(
                new AccountStatus
                {
                    State = AccountState.Unavailable,
                    Message = "The account changed. Reconnect to confirm the active account.",
                },
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (method == "thread/settings/updated")
        {
            bool hasSettings = (parameters.TryGetProperty("threadSettings", out JsonElement threadSettings)
                    || parameters.TryGetProperty("settings", out threadSettings))
                && threadSettings.ValueKind == JsonValueKind.Object;
            EffectiveApprovalState? changed = null;
            if (threadId is not null && IsValidPermissionThreadId(threadId) && hasSettings)
            {
                lock (turnStateLock)
                {
                    EnsureCurrent(context);
                    EffectiveThreadPermissions updated = ReadEffectiveThreadPermissions(threadSettings, threadId);
                    StoreThreadPermissionsLocked(context, threadId, ++context.PermissionRevision, updated);
                    if (string.Equals(threadId, ActiveThreadId, StringComparison.Ordinal))
                    {
                        effectiveThreadPermissions = updated;
                        changed = updated.Approval;
                        ReadEffectiveTurnSettings(threadSettings, out string? reasoningEffort, out string? serviceTier);
                        EffectiveReasoningEffort = reasoningEffort;
                        EffectiveServiceTier = serviceTier;
                        if (threadSettings.TryGetProperty("model", out JsonElement modelValue))
                        {
                            effectiveThreadModelId = modelValue.ValueKind == JsonValueKind.String
                                ? NormalizeModelId(modelValue.GetString()) : null;
                            activeThreadInheritsDefaultModel = modelValue.ValueKind == JsonValueKind.Null;
                        }
                    }
                }

                if (changed is not null && EffectiveApprovalStateChanged is not null)
                {
                    await EffectiveApprovalStateChanged(changed, cancellationToken).ConfigureAwait(false);
                    EnsureCurrent(context);
                }
            }

            return;
        }

        if (method == "account/rateLimits/updated"
            && parameters.TryGetProperty("rateLimits", out JsonElement updatedRateLimits))
        {
            EnsureCurrent(context);
            await EmitRateLimitsChangedAsync(
                ReadRateLimitsResult(parameters),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            return;
        }

        if (method == "thread/goal/updated")
        {
            EnsureCurrent(context);
            await EmitThreadGoalChangedAsync(
                new ThreadGoalEvent
                {
                    ThreadId = threadId ?? string.Empty,
                    TurnId = turnId,
                    Goal = parameters.TryGetProperty("goal", out JsonElement goal)
                        ? ReadGoal(goal)
                        : null,
                },
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            return;
        }

        if (method == "thread/goal/cleared")
        {
            EnsureCurrent(context);
            await EmitThreadGoalChangedAsync(
                new ThreadGoalEvent
                {
                    ThreadId = threadId ?? string.Empty,
                    TurnId = turnId,
                    IsCleared = true,
                },
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            return;
        }

        if (method == "thread/compacted")
        {
            EnsureCurrent(context);
            await EmitContextCompactedAsync(
                new ContextCompactionEvent
                {
                    ThreadId = threadId ?? string.Empty,
                    TurnId = turnId ?? string.Empty,
                    IsCompleted = true,
                },
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            return;
        }

        string? initialMcpToolCallProgress = null;
        if ((method is "item/started" or "item/completed")
            && parameters.TryGetProperty("item", out JsonElement specialItem)
            && specialItem.ValueKind == JsonValueKind.Object)
        {
            string? specialItemId = itemId ?? GetString(specialItem, "id");
            if (method == "item/started")
            {
                string? specialItemType = GetBoundedString(specialItem, "type", 64);
                initialMcpToolCallProgress = mcpToolCallProgress.OnItemStarted(
                    context.Generation,
                    context.OwnerGeneration,
                    threadId,
                    turnId,
                    specialItemId,
                    specialItemType);
            }
            else
            {
                mcpToolCallProgress.OnItemCompleted(
                    context.Generation,
                    context.OwnerGeneration,
                    threadId,
                    turnId,
                    specialItemId);
            }

            if (await TryEmitSpecialItemAsync(
                    specialItem,
                    threadId,
                    turnId,
                    method == "item/completed",
                    cancellationToken).ConfigureAwait(false))
            {
                EnsureCurrent(context);
                return;
            }
        }

        if (suppressTurnEvent)
        {
            return;
        }
        if (await TryHandleDailyUseNotificationAsync(context, method, parameters, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        ConversationEventKind kind = MapNotificationKind(method);
        if (kind == ConversationEventKind.Unknown)
        {
            WorkerDiagnostics.Write($"Ignoring unsupported app-server notification method={redactor.Redact(method)}");
            return;
        }

        if (method == "item/completed"
            && parameters.TryGetProperty("item", out JsonElement completedPlanItem)
            && string.Equals(GetString(completedPlanItem, "type"), "plan", StringComparison.Ordinal))
        {
            await EmitCompletedPlanItemAsync(context, completedPlanItem, threadId, turnId, cancellationToken).ConfigureAwait(false);
            return;
        }

        var output = new ConversationEvent
        {
            Kind = kind,
            CompletionStatus = method == "turn/completed"
                ? ReadTurnCompletionStatus(parameters)
                : TurnCompletionStatus.Unknown,
            ThreadId = threadId,
            TurnId = turnId,
            ItemId = itemId
                ?? (method is "item/started" or "item/completed"
                    && parameters.TryGetProperty("item", out JsonElement itemIdentity)
                    ? GetString(itemIdentity, "id")
                    : null),
            IsAgentMessage = method == "item/agentMessage/delta",
            PayloadJson = method is "item/agentMessage/delta" or "item/completed" or "turn/completed"
                ? null
                : redactor.Redact(parameters.GetRawText()),
            StartedAtMs = ReadItemTimestamp(parameters, "startedAtMs"),
            CompletedAtMs = ReadItemTimestamp(parameters, "completedAtMs"),
            ContentTokenCount = method == "item/completed"
                && parameters.TryGetProperty("item", out JsonElement completedTokenItem)
                && string.Equals(GetString(completedTokenItem, "type"), "agentMessage", StringComparison.Ordinal)
                && GetInt64(parameters, "contentTokenCount") is long tokenCount
                && tokenCount >= 0
                    ? tokenCount
                    : null,
        };
        if (method == "error")
        {
            output.ErrorReason = ReadTurnErrorReason(parameters, context.FeatureTier);
            output.WillRetry = GetBoolean(parameters, "willRetry");
            output.Text = BuildTurnErrorText(parameters, output.ErrorReason, output.WillRetry);
            output.PayloadJson = null;
        }
        else if (method == "thread/closed")
        {
            output.Kind = ConversationEventKind.ThreadClosed;
            output.Text = "The conversation was closed by the app-server and can be joined again.";
        }
        else if (method == "turn/completed")
        {
            string? turnErrorReason = ReadTurnErrorReason(parameters, context.FeatureTier);
            if (turnErrorReason is not null
                || ReadTurnCompletionStatus(parameters) is TurnCompletionStatus.Failed or TurnCompletionStatus.Interrupted)
            {
                output.ErrorReason = turnErrorReason;
                output.Text = BuildTurnErrorText(parameters, turnErrorReason);
            }
        }
        string? delta = GetString(parameters, "delta") ?? GetString(parameters, "text");
        if (delta is not null && streamingBuffer is not null)
        {
            int limit = kind switch
            {
                ConversationEventKind.ReasoningSummaryDelta => StreamingBuffer.ReasoningLimit,
                ConversationEventKind.CommandOutputDelta => StreamingBuffer.CommandOutputLimit,
                ConversationEventKind.DiffUpdated => StreamingBuffer.DiffLimit,
                _ => StreamingBuffer.CommandOutputLimit,
            };
            bool isBufferedAssistantMessage = method == "item/agentMessage/delta"
                && context.FeatureTier != CodexFeatureTier.Baseline;
            streamingBuffer.Append(
                $"{method}:{output.ItemId ?? turnId ?? "global"}",
                output,
                redactor.Redact(delta),
                limit,
                writeOverflowToDisk: !isBufferedAssistantMessage);
            return;
        }

        EnsureCurrent(context);
        if (method == "item/completed"
            && parameters.TryGetProperty("item", out JsonElement completedItem)
            && completedItem.ValueKind == JsonValueKind.Object)
        {
            await ValidateAndEmitTypedItemAsync(context, output, completedItem, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == "item/started"
            && parameters.TryGetProperty("item", out JsonElement startedItem)
            && startedItem.ValueKind == JsonValueKind.Object)
        {
            string? startedType = GetBoundedString(startedItem, "type", 64);
            output.ItemId ??= GetString(startedItem, "id");
            output.ItemType = startedType;
            output.IsAgentMessage = string.Equals(startedType, "agentMessage", StringComparison.Ordinal);
            output.FileEnvironment = output.IsAgentMessage ? ReadMessageFileEnvironment(startedItem) : null;
            output.PayloadJson = null;
            if (startedType == "mcpToolCall")
            {
                output.McpToolCallProgressText = initialMcpToolCallProgress;
                output.Text = LocalizedStrings.Get("McpTool.Started");
            }
            else
            {
                output.Text = startedType is null ? "An app-server item started." : $"App-server item started: {redactor.Redact(startedType)}.";
            }

            // Lifecycle only: the extension adds a transcript row only for MCP calls.
            await EmitForContextAsync(context, output, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == "item/completed")
        {
            mcpToolCallProgress.OnItemCompleted(
                context.Generation,
                context.OwnerGeneration,
                output.ThreadId,
                output.TurnId,
                output.ItemId);
        }

        await EmitAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static long? ReadItemTimestamp(JsonElement parameters, string propertyName)
        => (parameters.TryGetProperty("item", out JsonElement item) && item.ValueKind == JsonValueKind.Object
                ? GetInt64(item, propertyName)
                : null)
            ?? GetInt64(parameters, propertyName);

    private async Task HandleGatewayOAuthChangedAsync(
        ConnectionContext context,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        if (!context.IsLocal
            || !HasString(parameters, "providerId")
            || !HasString(parameters, "status")
            || !string.Equals(GetString(parameters, "providerId"), context.GatewayOAuthProviderId, StringComparison.Ordinal))
        {
            return;
        }

        string status = GetString(parameters, "status")!;
        if (status is not ("notReady" or "started" or "succeeded" or "failed"))
        {
            context.GatewayOAuthReady = false;
            context.GatewayOAuthMessage = "Gateway authorization status is invalid. Refresh the status before continuing.";
            SetGatewayState(context, InteractionAuthState.Unavailable, context.GatewayOAuthMessage);
            await EmitInteractionAuthStatusAsync(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        RevokeGatewayAuthorizationAction(context);
        string? error = GetString(parameters, "error");
        string? authUrl = GetString(parameters, "authUrl");
        if (status == "started" && authUrl is not null
            && authorizationUrls.TryStore(context.Generation, authUrl, out ProtectedAuthorizationUrlInfo urlInfo))
        {
            context.GatewayOAuthActionId = urlInfo.ActionId;
            context.GatewayOAuthOriginDisplay = redactor.Redact(urlInfo.OriginDisplay);
            context.AuthorizationActionOwners[urlInfo.ActionId] = "gateway";
        }
        else
        {
            context.GatewayOAuthOriginDisplay = null;
        }

        context.GatewayOAuthReady = status == "succeeded" && string.IsNullOrWhiteSpace(error);
        if (status is "succeeded" or "failed" or "notReady")
        {
            context.GatewayLoginAttemptId = null;
        }
        context.GatewayOAuthMessage = status switch
        {
            "notReady" => "Gateway authorization is required before using this app-server.",
            "started" => "Complete gateway authorization in the browser.",
            "succeeded" when context.GatewayOAuthReady => null,
            "succeeded" => "Gateway authorization needs attention. Refresh the status before continuing.",
            _ => "Gateway authorization failed. Retry the status check before continuing.",
        };
        SetGatewayState(context, status == "succeeded" && context.GatewayOAuthReady
            ? InteractionAuthState.Authenticated
            : MapGatewayOAuthState(required: true, status, error is null ? null : "error"), context.GatewayOAuthMessage);
        await EmitInteractionAuthStatusAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private static TurnCompletionStatus ReadTurnCompletionStatus(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("turn", out JsonElement turn)
            || turn.ValueKind != JsonValueKind.Object)
        {
            return TurnCompletionStatus.Unknown;
        }

        return GetString(turn, "status") switch
        {
            "completed" => TurnCompletionStatus.Completed,
            "interrupted" => TurnCompletionStatus.Interrupted,
            "failed" => TurnCompletionStatus.Failed,
            _ => TurnCompletionStatus.Unknown,
        };
    }

    private async Task HandleMcpOAuthCompletedAsync(
        ConnectionContext context, JsonElement parameters, CancellationToken cancellationToken)
    {
        string? name = GetString(parameters, "name");
        string? threadId = GetString(parameters, "threadId");
        if (string.IsNullOrWhiteSpace(name) || !IsValidOptionalMcpIdentityComponent(name)
            || !IsValidOptionalMcpIdentityComponent(threadId) || !HasBoolean(parameters, "success"))
        {
            return;
        }

        if (parameters.TryGetProperty("environmentId", out JsonElement environment)
            && environment.ValueKind != JsonValueKind.Null && !TryReadMcpEnvironmentId(parameters, out _))
        {
            return;
        }

        string? environmentId = null;
        bool hasIdentity = IsMcpEnvironmentIdentityEnabled(context) && TryReadMcpEnvironmentId(parameters, out environmentId);
        string? loginId = null;
        if (parameters.TryGetProperty("loginId", out JsonElement login)
            && login.ValueKind != JsonValueKind.Null
            && (!TryReadMcpOAuthLoginId(parameters, out loginId) || loginId is null))
        {
            return;
        }

        bool exactScope;
        bool ambiguousCorrelation;
        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            if (loginId is not null && !hasIdentity && IsMcpEnvironmentIdentityEnabled(context)
                && !context.McpOAuthCorrelationOverflow)
            {
                // Some server versions omit environmentId in completion notifications.
                // Infer it only when the operation is unique in the entire supplied scope
                // and no retired or unconfirmed dispatch can reuse the wire ID.
                McpOAuthOperation[] candidates = context.McpOAuthOperations.Values
                    .Where(operation => operation.Dispatched && string.Equals(operation.ServerName, name, StringComparison.Ordinal)
                        && (threadId is null || string.Equals(operation.ThreadId, threadId, StringComparison.Ordinal)))
                    .ToArray();
                bool retired = context.McpOAuthRetiredLoginIds.Any(item =>
                    string.Equals(item.Registration.ServerName, name, StringComparison.Ordinal)
                    && (threadId is null || string.Equals(item.Registration.ThreadId, threadId, StringComparison.Ordinal))
                    && string.Equals(item.LoginId, loginId, StringComparison.Ordinal));
                bool uncorrelated = context.McpOAuthUncorrelatedRegistrations.Any(item =>
                    string.Equals(item.ServerName, name, StringComparison.Ordinal)
                    && (threadId is null || string.Equals(item.ThreadId, threadId, StringComparison.Ordinal)));
                if (candidates.Length == 1 && candidates[0].HasRegistrationIdentity
                    && string.Equals(candidates[0].ThreadId, threadId, StringComparison.Ordinal)
                    && (!candidates[0].ResponseReceived || (!candidates[0].LoginIdInvalid
                        && string.Equals(candidates[0].LoginId, loginId, StringComparison.Ordinal)))
                    && !retired && !uncorrelated)
                {
                    hasIdentity = true;
                    environmentId = candidates[0].EnvironmentId;
                }
            }

            exactScope = context.McpOAuthOperations.Values.Any(operation =>
                operation.Dispatched && string.Equals(operation.ServerName, name, StringComparison.Ordinal)
                && operation.HasRegistrationIdentity == hasIdentity
                && (!hasIdentity || string.Equals(operation.EnvironmentId, environmentId, StringComparison.Ordinal))
                && string.Equals(operation.ThreadId, threadId, StringComparison.Ordinal));
            McpRegistrationKey key = GetMcpRegistrationKey(name, threadId, hasIdentity, environmentId);
            ambiguousCorrelation = context.McpOAuthCorrelationOverflow
                || context.McpOAuthUncorrelatedRegistrations.Contains(key)
                || (loginId is not null && context.McpOAuthRetiredLoginIds.Contains((key, loginId)));
        }

        if (loginId is null || !exactScope || ambiguousCorrelation)
        {
            // A callback lacking the registration or operation identity cannot complete
            // a local wait. Refresh matching registrations and let status establish the result.
            ScheduleAmbiguousMcpOAuthRefresh(context, name, threadId, hasIdentity, environmentId);
            return;
        }

        bool succeeded = GetBoolean(parameters, "success") == true;
        if (TryResolveMcpOAuthCompletionNotification(context, name, threadId, hasIdentity, environmentId,
            loginId, succeeded, out McpOAuthOperation? operation) && operation is not null)
        {
            await ApplyMcpOAuthCompletionAsync(context, operation, succeeded, cancellationToken).ConfigureAwait(false);
        }
    }

    private void ScheduleAmbiguousMcpOAuthRefresh(
        ConnectionContext context, string name, string? threadId, bool hasIdentity, string? environmentId)
    {
        List<McpRegistrationKey> keys;
        List<(McpRegistrationKey Key, string? OperationId)> refreshes = [];
        lock (context.McpOAuthCompletionLock)
        {
            keys = context.McpOAuthOperations.Values
                .Where(operation => string.Equals(operation.ServerName, name, StringComparison.Ordinal)
                    && (threadId is null || string.Equals(operation.ThreadId, threadId, StringComparison.Ordinal))
                    && (!hasIdentity || (operation.HasRegistrationIdentity && string.Equals(operation.EnvironmentId, environmentId, StringComparison.Ordinal))))
                .Select(operation => operation.RegistrationKey).Distinct().ToList();
            if (keys.Count == 0 && TryResolveMcpRegistrationKey(context, name, threadId, hasIdentity, environmentId, out McpRegistrationKey resolvedKey))
            {
                keys.Add(resolvedKey);
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            foreach (McpRegistrationKey key in keys.ToArray())
            {
                if (context.McpOAuthAmbiguousRefreshes.Contains(key)
                    || (context.McpOAuthAmbiguousRefreshAt.TryGetValue(key, out DateTimeOffset previous) && now - previous < TimeSpan.FromSeconds(30)))
                {
                    keys.Remove(key);
                    continue;
                }

                if (context.McpOAuthAmbiguousRefreshAt.Count >= MaximumMcpAuthStatuses)
                {
                    foreach (McpRegistrationKey expired in context.McpOAuthAmbiguousRefreshAt
                        .Where(pair => now - pair.Value >= TimeSpan.FromSeconds(30)).Select(pair => pair.Key).ToArray())
                    {
                        context.McpOAuthAmbiguousRefreshAt.Remove(expired);
                    }
                }

                if (context.McpOAuthAmbiguousRefreshAt.Count >= MaximumMcpAuthStatuses
                    && !context.McpOAuthAmbiguousRefreshAt.ContainsKey(key))
                {
                    keys.Remove(key);
                    continue;
                }

                context.McpOAuthAmbiguousRefreshes.Add(key);
                context.McpOAuthAmbiguousRefreshAt[key] = now;
                context.McpOAuthOperationsByServer.TryGetValue(key, out string? operationId);
                refreshes.Add((key, operationId));
            }
        }

        foreach ((McpRegistrationKey key, string? operationId) in refreshes)
        {
            _ = Task.Run(() => RefreshAmbiguousMcpOAuthStatusAsync(context, key, operationId), CancellationToken.None);
        }
    }

    private async Task RefreshAmbiguousMcpOAuthStatusAsync(ConnectionContext context, McpRegistrationKey key, string? operationId)
    {
        try
        {
            await ReadAllMcpServersAsync(context, key.ThreadId, key.ServerName, key.HasRegistrationIdentity,
                key.EnvironmentId, true, context.Lifetime.Token, key, operationId).ConfigureAwait(false);
            await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (IsCurrent(context))
        {
            WorkerDiagnostics.Write("MCP sign-in status refresh failed", ex);
        }
        finally
        {
            lock (context.McpOAuthCompletionLock)
            {
                context.McpOAuthAmbiguousRefreshes.Remove(key);
            }
        }
    }

    private bool TryResolveMcpOAuthCompletionNotification(
        ConnectionContext context,
        string serverName,
        string? threadId,
        bool hasRegistrationIdentity,
        string? environmentId,
        string loginId,
        bool succeeded,
        out McpOAuthOperation? matchedOperation)
    {
        matchedOperation = null;
        lock (context.McpOAuthCompletionLock)
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            PurgeExpiredMcpOAuthOperationsLocked(context);
            PurgeExpiredMcpOAuthCompletionsLocked(context, now);
            McpOAuthOperation[] matchingOperations = context.McpOAuthOperations.Values
                .Where(operation => string.Equals(operation.ServerName, serverName, StringComparison.Ordinal)
                    && operation.HasRegistrationIdentity == hasRegistrationIdentity
                    && (!hasRegistrationIdentity || string.Equals(operation.EnvironmentId, environmentId, StringComparison.Ordinal))
                    && string.Equals(operation.ThreadId, threadId, StringComparison.Ordinal))
                .ToArray();
            McpOAuthOperation[] identifiedOperations = matchingOperations
                .Where(operation => operation.ResponseReceived
                    && !operation.LoginIdInvalid
                    && !operation.CompletionClaimed
                    && string.Equals(operation.LoginId, loginId, StringComparison.Ordinal))
                .ToArray();
            if (identifiedOperations.Length == 1)
            {
                matchedOperation = identifiedOperations[0];
                matchedOperation.CompletionClaimed = true;
                return true;
            }

            if (identifiedOperations.Length > 1)
            {
                return false;
            }

            McpOAuthOperation[] awaitingResponse = matchingOperations
                .Where(operation => !operation.ResponseReceived && !operation.Completed && !operation.RequestCanceled)
                .ToArray();
            if (awaitingResponse.Length == 1)
            {
                // This write and the login response's ResponseReceived publication share the
                // same lock, so exactly one side observes the other's state.
                McpOAuthOperation operation = awaitingResponse[0];
                PurgeExpiredMcpOAuthEarlyCompletionsLocked(operation, now);
                if (operation.EarlyCompletions.Count < 128 || operation.EarlyCompletions.ContainsKey(loginId))
                {
                    operation.EarlyCompletions[loginId] = new McpOAuthEarlyCompletion(loginId, succeeded, now);
                }
            }
            else if (awaitingResponse.Length > 1)
            {
                var deferredKey = new McpOAuthDeferredCompletionKey(
                    GetMcpRegistrationKey(serverName, threadId, hasRegistrationIdentity, environmentId),
                    loginId);
                if (context.PendingMcpOAuthCompletions.Count < 128
                    || context.PendingMcpOAuthCompletions.ContainsKey(deferredKey))
                {
                    context.PendingMcpOAuthCompletions[deferredKey] = new McpOAuthDeferredCompletion(
                        serverName,
                        threadId,
                        hasRegistrationIdentity,
                        environmentId,
                        loginId,
                        succeeded,
                        now);
                }
            }

            return false;
        }
    }

    private static bool IsDeferredCompletionForOperation(McpOAuthDeferredCompletion completion, McpOAuthOperation operation)
        => string.Equals(completion.ServerName, operation.ServerName, StringComparison.Ordinal)
            && (!completion.HasRegistrationIdentity || (operation.HasRegistrationIdentity
                && string.Equals(completion.EnvironmentId, operation.EnvironmentId, StringComparison.Ordinal)))
            && (completion.ThreadId is null || operation.ThreadId is null || string.Equals(completion.ThreadId, operation.ThreadId, StringComparison.Ordinal));

    private static bool TryTakeDeferredMcpOAuthCompletionLocked(
        ConnectionContext context,
        McpOAuthOperation operation,
        string loginId,
        out McpOAuthDeferredCompletion? completion)
    {
        KeyValuePair<McpOAuthDeferredCompletionKey, McpOAuthDeferredCompletion>[] candidates = context.PendingMcpOAuthCompletions
            .Where(pair => string.Equals(pair.Key.LoginId, loginId, StringComparison.Ordinal)
                && IsDeferredCompletionForOperation(pair.Value, operation))
            .ToArray();
        if (candidates.Length == 1 && context.PendingMcpOAuthCompletions.TryRemove(candidates[0]))
        {
            completion = candidates[0].Value;
            return true;
        }

        completion = null;
        return false;
    }

    private static void PurgeExpiredMcpOAuthEarlyCompletionsLocked(McpOAuthOperation operation, DateTimeOffset now)
    {
        DateTimeOffset expiration = now - TimeSpan.FromMinutes(5);
        string[] expiredLoginIds = operation.EarlyCompletions
            .Where(pair => pair.Value.ReceivedAt <= expiration)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (string loginId in expiredLoginIds)
        {
            operation.EarlyCompletions.Remove(loginId);
        }
    }

    private static void PurgeExpiredMcpOAuthCompletionsLocked(ConnectionContext context, DateTimeOffset now)
    {
        DateTimeOffset expiration = now - TimeSpan.FromMinutes(5);
        foreach ((McpOAuthDeferredCompletionKey key, McpOAuthDeferredCompletion completion) in context.PendingMcpOAuthCompletions)
        {
            if (completion.ReceivedAt <= expiration)
            {
                context.PendingMcpOAuthCompletions.TryRemove(key, out _);
            }
        }
    }

    private async Task ApplyMcpOAuthCompletionAsync(
        ConnectionContext context, McpOAuthOperation operation, bool succeeded, CancellationToken cancellationToken)
    {
        bool changed;
        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            changed = IsCurrent(context) && ReleaseMcpOAuthOperationLocked(context, operation);
            if (changed)
            {
                context.McpStatusOrder.FenceLoginCompletion(operation.RegistrationKey);
                // A later inventory may omit runtime status. Do not reuse a startup
                // snapshot from before this login completed.
                context.McpStartupRuntimeStatuses.TryRemove(operation.RegistrationKey, out _);
            }

            if (changed && !operation.ReauthenticationRequiredObserved)
            {
                SetMcpOAuthWaitStatusLocked(context, operation,
                    succeeded ? InteractionAuthState.Authenticated : InteractionAuthState.Failed,
                    succeeded ? "MCP server authorization completed." : "MCP server authorization did not complete. Check status before retrying.");
            }
        }

        if (!changed)
        {
            return;
        }

        if (!succeeded)
        {
            RetireMcpElicitations(context, operation.ServerName, operation.EnvironmentId,
                operation.HasRegistrationIdentity, operation.ThreadId);
        }

        await PublishMcpOAuthStatusAsync(context).ConfigureAwait(false);
    }

    private async Task HandleMcpStartupStatusAsync(
        ConnectionContext context,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        string? rawName = GetString(parameters, "name");
        string? threadId = GetString(parameters, "threadId");
        string? wireStatus = GetString(parameters, "status");
        long? durationMs = GetInt64(parameters, "durationMs") is long elapsed && elapsed >= 0 ? elapsed : null;
        if (string.IsNullOrWhiteSpace(rawName)
            || !IsValidOptionalMcpIdentityComponent(rawName)
            || !IsValidOptionalMcpIdentityComponent(threadId)
            || wireStatus is not ("starting" or "ready" or "failed" or "cancelled"))
        {
            return;
        }

        if (parameters.TryGetProperty("environmentId", out JsonElement statusEnvironmentId)
            && statusEnvironmentId.ValueKind != JsonValueKind.Null
            && !TryReadMcpEnvironmentId(parameters, out _))
        {
            return;
        }

        string? environmentId = null;
        bool hasRegistrationIdentity = IsMcpEnvironmentIdentityEnabled(context)
            && TryReadMcpEnvironmentId(parameters, out environmentId);
        if (!TryResolveMcpRegistrationKey(context, rawName, threadId, hasRegistrationIdentity, hasRegistrationIdentity ? environmentId : null, out McpRegistrationKey registrationKey))
        {
            return;
        }

        if (!hasRegistrationIdentity && context.McpAuthStatuses.TryGetValue(registrationKey, out McpServerAuthStatus? scopedStatus)
            && scopedStatus.HasRegistrationIdentity)
        {
            hasRegistrationIdentity = true;
            environmentId = scopedStatus.EnvironmentId;
            threadId ??= scopedStatus.ThreadId;
        }

        string? failureReason = GetString(parameters, "failureReason");
        bool needsReauthentication = string.Equals(failureReason, "reauthenticationRequired", StringComparison.Ordinal);
        string? serverError = wireStatus == "failed"
            ? RedactAndBoundDisplayText(redactor, GetString(parameters, "error"))
            : null;
        InteractionAuthState state = needsReauthentication
            ? InteractionAuthState.ReauthenticationRequired
            : wireStatus switch
            {
                "ready" => InteractionAuthState.Authenticated,
                "starting" => InteractionAuthState.Checking,
                _ => InteractionAuthState.Failed,
            };
        string? message = needsReauthentication
            ? serverError is null
                ? LocalizedStrings.Get("Diagnostics.McpStartup.ReauthenticationRequired")
                : $"{LocalizedStrings.Get("Diagnostics.McpStartup.ReauthenticationRequired")}\n{LocalizedStrings.Format("Diagnostics.ServerMessage", serverError)}"
            : wireStatus switch
            {
                "ready" => null,
                "starting" => LocalizedStrings.Get("Diagnostics.McpStartup.Starting"),
                "cancelled" => LocalizedStrings.Get("Diagnostics.McpStartup.Cancelled"),
                _ => serverError is null
                    ? LocalizedStrings.Get("Diagnostics.McpStartup.Failed")
                    : $"{LocalizedStrings.Get("Diagnostics.McpStartup.Failed")}\n{LocalizedStrings.Format("Diagnostics.ServerMessage", serverError)}",
            };
        bool scheduleReconciliation;
        lock (context.McpOAuthCompletionLock)
        {
            McpRuntimeStatus runtimeStatus = (needsReauthentication, wireStatus) switch
            {
                (true, _) => McpRuntimeStatus.AuthenticationRequired,
                (_, "ready") => McpRuntimeStatus.Connected,
                (_, "starting") => McpRuntimeStatus.Starting,
                (_, "cancelled") => McpRuntimeStatus.Cancelled,
                _ => McpRuntimeStatus.Failed,
            };
            bool preservePending = wireStatus == "ready" && !needsReauthentication
                && context.McpOAuthOperationsByServer.ContainsKey(registrationKey);
            // An uncorrelated ready notification can predate the current login.
            // Fence older reads without confirming a connection for that login.
            scheduleReconciliation = context.McpStatusOrder.Observe(
                registrationKey, preservePending ? McpRuntimeStatus.Unknown : runtimeStatus, preservePending ? null : durationMs);
            if (preservePending)
            {
                context.McpStartupRuntimeStatuses.TryRemove(registrationKey, out _);
                foreach (Dictionary<McpRegistrationKey, McpStartupRuntimeStatusSnapshot> observations in context.McpDisplayStartupObservations.Values)
                {
                    observations.Remove(registrationKey);
                }
            }
            else
            {
                var snapshot = new McpStartupRuntimeStatusSnapshot(
                    runtimeStatus, timeProvider.GetUtcNow(), durationMs, context.McpStatusOrder.CurrentRevision);
                if (context.McpStartupRuntimeStatuses.ContainsKey(registrationKey)
                    || context.McpStartupRuntimeStatuses.Count < MaximumMcpAuthStatuses)
                {
                    context.McpStartupRuntimeStatuses[registrationKey] = snapshot;
                }

                // Display requests retain only observations made during their own lifetime.
                // The normal shared cache and authentication state keep their existing limits.
                foreach ((McpStatusReadOrder.Query displayQuery, Dictionary<McpRegistrationKey, McpStartupRuntimeStatusSnapshot> observations)
                    in context.McpDisplayStartupObservations)
                {
                    if (displayQuery.Matches(registrationKey)
                        && (observations.ContainsKey(registrationKey) || observations.Count < MaximumMcpAuthStatuses))
                    {
                        observations[registrationKey] = snapshot;
                    }
                }
            }

            context.McpAuthStatuses.TryGetValue(registrationKey, out McpServerAuthStatus? previousStatus);
            // A startup notification has no login identity and can be delayed.
            // Keep the current sign-in action until a correlated completion or a
            // post-dispatch inventory confirms the connection.
            if (!preservePending)
            {
                TryStoreMcpAuthStatus(context, registrationKey, new McpServerAuthStatus
                {
                    ServerName = rawName,
                    DisplayServerName = redactor.Redact(rawName) ?? string.Empty,
                    HasRegistrationIdentity = hasRegistrationIdentity,
                    EnvironmentId = hasRegistrationIdentity ? environmentId : null,
                    DisplayEnvironmentId = hasRegistrationIdentity && environmentId is not null ? redactor.Redact(environmentId) : null,
                    ThreadId = threadId,
                    State = state,
                    Message = message,
                    OriginDisplay = previousStatus?.OriginDisplay,
                    OpenAuthorizationActionId = previousStatus?.OpenAuthorizationActionId,
                });
            }

            if (!preservePending && context.McpOAuthOperationsByServer.TryGetValue(registrationKey, out string? operationId)
                && context.McpOAuthOperations.TryGetValue(operationId, out McpOAuthOperation? operation))
            {
                operation.NotificationObserved = true;
                if (needsReauthentication)
                {
                    operation.ReauthenticationRequiredObserved = true;
                }
                else if (wireStatus == "ready")
                {
                    operation.ReauthenticationRequiredObserved = false;
                }
            }
        }
        if (scheduleReconciliation)
        {
            // The notification reader must remain free to process the response to the status read.
            _ = Task.Run(() => ReconcileMcpStatusAsync(context, registrationKey), CancellationToken.None);
        }

        if (needsReauthentication || wireStatus is "failed" or "cancelled")
        {
            RetireMcpElicitations(context, rawName, environmentId, hasRegistrationIdentity, threadId);
        }

        await EmitInteractionAuthStatusAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconcileMcpStatusAsync(ConnectionContext context, McpRegistrationKey key)
    {
        try
        {
            while (IsCurrent(context))
            {
                Task? wait;
                bool read;
                bool uncertain;
                lock (context.McpOAuthCompletionLock)
                {
                    (wait, read, uncertain) = context.McpStatusOrder.ReserveFollowUp(key, timeProvider.GetUtcNow());
                    if (uncertain)
                    {
                        uncertain = context.McpStatusOrder.MarkUncertain(key);
                        if (uncertain)
                        {
                            SetMcpStatusUncertainLocked(context, key);
                        }
                    }
                }
                if (wait is not null)
                {
                    await wait.WaitAsync(context.Lifetime.Token).ConfigureAwait(false);
                    continue;
                }

                if (read)
                {
                    await ReadAllMcpServersAsync(context, key.ThreadId, key.ServerName, key.HasRegistrationIdentity,
                        key.EnvironmentId, markFailureUncertain: true, context.Lifetime.Token).ConfigureAwait(false);
                    await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
                }
                else if (uncertain)
                {
                    await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
                }

                return;
            }
        }
        catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!IsCurrent(context))
            {
                return;
            }

            WorkerDiagnostics.Write("MCP status reconciliation failed", ex);
            try
            {
                await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
            {
            }
            catch (Exception publishError)
            {
                WorkerDiagnostics.Write("MCP status publication failed", publishError);
            }
        }
    }

    private void SetMcpStatusUncertainLocked(ConnectionContext context, McpRegistrationKey key)
    {
        if (context.McpStartupRuntimeStatuses.ContainsKey(key) || context.McpStartupRuntimeStatuses.Count < MaximumMcpAuthStatuses)
        {
            context.McpStartupRuntimeStatuses[key] = new McpStartupRuntimeStatusSnapshot(
                McpRuntimeStatus.Unknown, timeProvider.GetUtcNow(), null);
        }
        if (!context.McpOAuthOperationsByServer.ContainsKey(key)
            && context.McpAuthStatuses.TryGetValue(key, out McpServerAuthStatus? status))
        {
            status.State = InteractionAuthState.Unavailable;
            status.Message = "MCP status is uncertain. Refresh status to confirm.";
        }
    }

    // loginId is an opaque attempt identifier. Absent or null reads as success with a null value;
    // callers treat that as unmatchable because every supported server returns it.
    private static bool TryReadMcpOAuthLoginId(JsonElement element, out string? loginId)
    {
        loginId = null;
        if (!element.TryGetProperty("loginId", out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string text = value.GetString() ?? string.Empty;
        if (text.Length is 0 or > 256 || text.Any(char.IsControl))
        {
            return false;
        }

        loginId = text;
        return true;
    }

    private static void PurgeOrphanedMcpOAuthCompletionsLocked(ConnectionContext context)
    {
        foreach ((McpOAuthDeferredCompletionKey key, McpOAuthDeferredCompletion completion) in context.PendingMcpOAuthCompletions)
        {
            bool hasMatchingOperation = context.McpOAuthOperations.Values.Any(operation =>
                string.Equals(operation.ServerName, completion.ServerName, StringComparison.Ordinal)
                && (!completion.HasRegistrationIdentity || (operation.HasRegistrationIdentity
                    && string.Equals(operation.EnvironmentId, completion.EnvironmentId, StringComparison.Ordinal)))
                && (completion.ThreadId is null || operation.ThreadId is null || string.Equals(completion.ThreadId, operation.ThreadId, StringComparison.Ordinal)));
            if (!hasMatchingOperation)
            {
                context.PendingMcpOAuthCompletions.TryRemove(key, out _);
            }
        }
    }

    private void RetireMcpElicitations(
        ConnectionContext context,
        string serverName,
        string? environmentId = null,
        bool hasRegistrationIdentity = false,
        string? threadId = null)
    {
        if (!IsMcpEnvironmentIdentityEnabled(context))
        {
            foreach ((string interactionId, McpElicitationForm form) in context.McpElicitations)
            {
                if (string.Equals(form.Request.ServerName, serverName, StringComparison.Ordinal)
                    && string.Equals(form.Request.ThreadId, threadId, StringComparison.Ordinal)
                    && pendingInteractions.TryGetByInteractionId(context.Generation, interactionId, out PendingInteractionEntry legacyEntry))
                {
                    RevokeAuthorizationActionsForOwner(context, interactionId);
                    pendingInteractions.TryComplete(
                        legacyEntry.Key,
                        legacyEntry,
                        JsonSerializer.SerializeToElement(new { action = "cancel" }));
                }
            }

            return;
        }

        // A missing environment identity can retire only an equally unscoped request.
        // Explicit thread-wide and environment-scoped registrations remain independent.
        if (!hasRegistrationIdentity)
        {
            foreach ((string interactionId, McpElicitationForm form) in context.McpElicitations)
            {
                if (form.Request.HasRegistrationIdentity
                    || !string.Equals(form.Request.ServerName, serverName, StringComparison.Ordinal)
                    || !string.Equals(form.Request.ThreadId, threadId, StringComparison.Ordinal)
                    || !pendingInteractions.TryGetByInteractionId(context.Generation, interactionId, out PendingInteractionEntry entry))
                {
                    continue;
                }

                RevokeAuthorizationActionsForOwner(context, interactionId);
                pendingInteractions.TryComplete(entry.Key, entry, JsonSerializer.SerializeToElement(new { action = "cancel" }));
            }

            return;
        }

        if (threadId is null)
        {
            return;
        }

        McpElicitationForm[] candidates = context.McpElicitations.Values
            .Where(form => string.Equals(form.Request.ServerName, serverName, StringComparison.Ordinal)
                && (!hasRegistrationIdentity
                    || (form.Request.HasRegistrationIdentity
                        && string.Equals(form.Request.EnvironmentId, environmentId, StringComparison.Ordinal)))
                && (threadId is null || string.Equals(form.Request.ThreadId, threadId, StringComparison.Ordinal)))
            .ToArray();
        McpRegistrationKey[] scopes = candidates
            .Select(form => GetMcpRegistrationKey(
                form.Request.ServerName,
                form.Request.ThreadId,
                form.Request.HasRegistrationIdentity,
                form.Request.EnvironmentId))
            .Distinct()
            .ToArray();
        if (scopes.Length != 1)
        {
            return;
        }

        McpRegistrationKey target = scopes[0];
        foreach ((string interactionId, McpElicitationForm form) in context.McpElicitations)
        {
            McpRegistrationKey formKey = GetMcpRegistrationKey(
                form.Request.ServerName,
                form.Request.ThreadId,
                form.Request.HasRegistrationIdentity,
                form.Request.EnvironmentId);
            if (!formKey.Equals(target)
                || !string.Equals(form.Request.ServerName, serverName, StringComparison.Ordinal)
                || !pendingInteractions.TryGetByInteractionId(context.Generation, interactionId, out PendingInteractionEntry entry))
            {
                continue;
            }

            RevokeAuthorizationActionsForOwner(context, interactionId);
            pendingInteractions.TryComplete(
                entry.Key,
                entry,
                JsonSerializer.SerializeToElement(new { action = "cancel" }));
        }
    }

    private ApprovalRequest CreateApprovalRequest(string requestId, string method, JsonElement parameters)
    {
        string? command = GetString(parameters, "command");
        string? serverCwd = GetString(parameters, "cwd");
        string? serverGrantRoot = GetString(parameters, "grantRoot");
        string? cwd = MapServerPathToLocal(serverCwd);
        string? grantRoot = MapServerPathToLocal(serverGrantRoot);
        string? networkHost = null;
        int? networkPort = null;
        if (parameters.TryGetProperty("networkApprovalContext", out JsonElement network))
        {
            networkHost = GetString(network, "host");
            if (network.TryGetProperty("port", out JsonElement port) && port.TryGetInt32(out int parsedPort))
            {
                networkPort = parsedPort;
            }
        }

        bool unmappablePath = remotePathMapper is not null
            && ((serverCwd is not null && cwd is null) || (serverGrantRoot is not null && grantRoot is null));
        ApprovalPolicyResult policy = unmappablePath
            ? new ApprovalPolicyResult(
                ApprovalRiskCategory.WorkspaceOutside,
                "remote-path-unmappable",
                true,
                "The remote path is outside the configured local root.")
            : method.Contains("fileChange", StringComparison.Ordinal)
                ? approvalPolicy.EvaluateFile(grantRoot, options.WorkingDirectory)
                : approvalPolicy.EvaluateCommand(command, cwd, options.WorkingDirectory, networkHost, networkPort);
        bool isHumanCommand = method == "item/commandExecution/requestApproval"
            && string.Equals(GetString(parameters, "kind"), "humanCommand", StringComparison.Ordinal);
        string riskKey = policy.RiskKey;
        if (method == "item/commandExecution/requestApproval")
        {
            string approvalKindScope = parameters.ValueKind != JsonValueKind.Object
                || !parameters.TryGetProperty("kind", out JsonElement approvalKindValue)
                || approvalKindValue.ValueKind == JsonValueKind.Null
                    ? "command"
                    : approvalKindValue.ValueKind == JsonValueKind.String
                        ? approvalKindValue.GetString() switch
                        {
                            "command" => "command",
                            "writeStdin" => "writeStdin",
                            _ => "other",
                        }
                        : "other";
            riskKey = $"{policy.RiskKey}:approval-kind:{approvalKindScope}";
        }
        return new ApprovalRequest
        {
            RequestId = requestId,
            Method = method,
            ThreadId = GetBoundedString(parameters, "threadId", 256) ?? string.Empty,
            TurnId = GetString(parameters, "turnId") ?? string.Empty,
            ItemId = GetString(parameters, "itemId"),
            Risk = policy.Risk,
            RiskKey = riskKey,
            DisplayText = redactor.Redact(command ?? grantRoot ?? networkHost ?? method),
            Reason = redactor.Redact(GetString(parameters, "reason")),
            IsHumanCommand = isHumanCommand,
            IsPolicyBlocked = policy.IsBlocked,
            PolicyBlockReason = policy.BlockReason,
            AvailableDecisions = policy.IsBlocked
                ? Array.Empty<ApprovalDecision>()
                : isHumanCommand
                ? [ApprovalDecision.Accept, ApprovalDecision.Decline, ApprovalDecision.Cancel]
                :
                [
                    ApprovalDecision.Accept,
                    ApprovalDecision.AcceptForTurn,
                    ApprovalDecision.AcceptForThread,
                    ApprovalDecision.AcceptForSession,
                    ApprovalDecision.Decline,
                    ApprovalDecision.Cancel,
                ],
        };
    }

    private void ReadMcpToolApprovalMetadata(JsonElement parameters, McpElicitationRequest request)
    {
        if (!parameters.TryGetProperty("_meta", out JsonElement metadata)
            || metadata.ValueKind != JsonValueKind.Object
            || !metadata.TryGetProperty("tool_name", out JsonElement toolName)
            || toolName.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? name = toolName.GetString();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256)
        {
            return;
        }

        request.DisplayToolName = redactor.Redact(name.Trim());
        if (!metadata.TryGetProperty("tool_annotations", out JsonElement annotations)
            || annotations.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        request.ReadOnlyHint = ReadNullableBoolean(annotations, "readOnlyHint");
        request.DestructiveHint = ReadNullableBoolean(annotations, "destructiveHint");
        request.IdempotentHint = ReadNullableBoolean(annotations, "idempotentHint");
        request.OpenWorldHint = ReadNullableBoolean(annotations, "openWorldHint");

        static bool? ReadNullableBoolean(JsonElement value, string propertyName)
            => value.TryGetProperty(propertyName, out JsonElement property)
                ? property.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                }
                : null;
    }

    // Logs the completion of a turn the user asked to stop: the final status (normally
    // "interrupted") and the time from the stop request to the end of the turn.
    private void LogInterruptedTurnCompletion(
        ConnectionContext context,
        string? threadId,
        string? completedId,
        JsonElement parameters)
    {
        if (completedId is null)
        {
            return;
        }

        long requestedAt;
        lock (turnStateLock)
        {
            if (!interruptRequestedAt.Remove(new TurnKey(context.Generation, threadId, completedId), out requestedAt))
            {
                return;
            }
        }

        string status = parameters.TryGetProperty("turn", out JsonElement turn)
            ? NormalizeWireIdentifier(GetString(turn, "status")) ?? "unknown"
            : "unknown";
        WorkerDiagnostics.Write(
            $"turn completed after interrupt request turn={completedId} status={status} elapsedMs={ElapsedMilliseconds(requestedAt)}");
    }

    // A turn event belongs to the tracked conversation when it names no thread, when no thread is
    // tracked yet, or when it names the active thread or the thread whose turn/start is in flight.
    private void RecordKnownBusyTurnLocked(long generation, string threadId, string turnId, string? rootTurnId)
    {
        var key = (generation, threadId);
        if (!knownBusyTurnsByThread.TryGetValue(key, out HashSet<BusyTurnIdentity>? turns))
        {
            turns = [];
            knownBusyTurnsByThread.Add(key, turns);
        }

        turns.Add(new BusyTurnIdentity(turnId, rootTurnId));
        knownBusyThreadIds.Add(key);
    }

    private void CompleteKnownBusyTurnLocked(
        long generation,
        string threadId,
        string? completedTurnId,
        string? completedRootTurnId)
    {
        var key = (generation, threadId);
        if (!knownBusyTurnsByThread.TryGetValue(key, out HashSet<BusyTurnIdentity>? turns))
        {
            // Also retire a legacy marker if it exists without per-turn identities.
            knownBusyThreadIds.Remove(key);
            return;
        }

        if (completedTurnId is null && completedRootTurnId is null)
        {
            // A thread-scoped completion without identity is the only completion signal for
            // this thread; retain the pre-identity behavior and avoid leaving it busy forever.
            ClearKnownBusyTurnsLocked(generation, threadId);
            return;
        }

        BusyTurnIdentity[] exactMatches = completedTurnId is null
            ? []
            : turns.Where(turn => string.Equals(turn.TurnId, completedTurnId, StringComparison.Ordinal)).ToArray();
        if (exactMatches.Length > 0)
        {
            foreach (BusyTurnIdentity match in exactMatches)
            {
                turns.Remove(match);
            }
        }
        else
        {
            BusyTurnIdentity[] aliases = turns.Where(turn =>
                    (completedTurnId is not null
                        && string.Equals(turn.RootTurnId, completedTurnId, StringComparison.Ordinal))
                    || (completedRootTurnId is not null
                        && (string.Equals(turn.TurnId, completedRootTurnId, StringComparison.Ordinal)
                            || string.Equals(turn.RootTurnId, completedRootTurnId, StringComparison.Ordinal))))
                .ToArray();
            // A root alias may be shared by several turns. If the completion names only that
            // root, it completes the root-scoped work as a unit; otherwise retain busy state
            // when the alias cannot identify one turn unambiguously.
            if (aliases.Length == 1)
            {
                turns.Remove(aliases[0]);
            }
            else if (aliases.Length > 1
                && completedTurnId is null
                && completedRootTurnId is not null)
            {
                foreach (BusyTurnIdentity alias in aliases)
                {
                    turns.Remove(alias);
                }
            }
            else if (aliases.Length > 1
                && completedRootTurnId is null
                && completedTurnId is not null
                && aliases.All(alias => string.Equals(alias.RootTurnId, completedTurnId, StringComparison.Ordinal)))
            {
                foreach (BusyTurnIdentity alias in aliases)
                {
                    turns.Remove(alias);
                }
            }
        }

        if (turns.Count == 0)
        {
            knownBusyTurnsByThread.Remove(key);
            knownBusyThreadIds.Remove(key);
        }
    }

    private void ClearKnownBusyTurnsLocked(long generation, string threadId)
    {
        var key = (generation, threadId);
        knownBusyTurnsByThread.Remove(key);
        knownBusyThreadIds.Remove(key);
    }

    private bool IsTrackedTurnThreadLocked(string? threadId)
        => threadId is null
            || (ActiveThreadId is null && pendingTurnThreadId is null && unconfirmedTurnThreadId is null)
            || string.Equals(ActiveThreadId, threadId, StringComparison.Ordinal)
            || string.Equals(pendingTurnThreadId, threadId, StringComparison.Ordinal)
            || string.Equals(unconfirmedTurnThreadId, threadId, StringComparison.Ordinal);

    private void ResetTurnStateForThread(string threadId)
    {
        lock (turnStateLock)
        {
            if (string.Equals(ActiveThreadId, threadId, StringComparison.Ordinal))
            {
                return;
            }

            ActiveTurnId = null;
            activeRootTurnId = null;
            pendingTurnThreadId = null;
            unconfirmedTurnThreadId = null;
        }
    }

    private bool IsTurnCompletedLocked(long generation, string? threadId, string turnId, string? rootTurnId)
        => completedTurnIds.Contains(new TurnKey(generation, threadId, turnId))
            || (rootTurnId is not null && completedTurnIds.Contains(new TurnKey(generation, threadId, rootTurnId)));

    private void RecordCompletedTurnLocked(long generation, string? threadId, string? turnId, string? rootTurnId)
    {
        if (turnId is not null)
        {
            completedTurnIds.Add(new TurnKey(generation, threadId, turnId));
        }

        if (rootTurnId is not null)
        {
            completedTurnIds.Add(new TurnKey(generation, threadId, rootTurnId));
        }

        if (IsTrackedTurnThreadLocked(threadId) && IsActiveTurnMatch(turnId, rootTurnId))
        {
            if (ActiveTurnId is not null)
            {
                completedTurnIds.Add(new TurnKey(generation, threadId, ActiveTurnId));
            }

            if (activeRootTurnId is not null)
            {
                completedTurnIds.Add(new TurnKey(generation, threadId, activeRootTurnId));
            }
        }
    }

    private bool IsActiveTurnMatch(string? turnId, string? rootTurnId)
        => (turnId is null && rootTurnId is null)
            || (turnId is not null
                && (string.Equals(ActiveTurnId, turnId, StringComparison.Ordinal)
                    || string.Equals(activeRootTurnId, turnId, StringComparison.Ordinal)))
            || (rootTurnId is not null
                && (string.Equals(ActiveTurnId, rootTurnId, StringComparison.Ordinal)
                    || string.Equals(activeRootTurnId, rootTurnId, StringComparison.Ordinal)));

    private void ClearUnconfirmedTurnLocked(string? threadId)
    {
        if (threadId is null || string.Equals(unconfirmedTurnThreadId, threadId, StringComparison.Ordinal))
        {
            unconfirmedTurnThreadId = null;
        }
    }

    private static bool MatchesTurnIdentity(BusyTurnIdentity turn, string? completedTurnId, string? completedRootTurnId)
        => (completedTurnId is not null
            && (string.Equals(turn.TurnId, completedTurnId, StringComparison.Ordinal)
                || string.Equals(turn.RootTurnId, completedTurnId, StringComparison.Ordinal)))
            || (completedRootTurnId is not null
                && (string.Equals(turn.TurnId, completedRootTurnId, StringComparison.Ordinal)
                    || string.Equals(turn.RootTurnId, completedRootTurnId, StringComparison.Ordinal)));

    private async Task<JsonElement> SendAsync(
        string method,
        object parameters,
        CancellationToken cancellationToken,
        bool credentialAlreadyChecked = false)
    {
        ConnectionContext context = RequireContext();
        if (!credentialAlreadyChecked && method is not ("account/read" or "account/login/start" or "account/logout"))
        {
            await EnsureCredentialReadyForProviderAsync(context, null, cancellationToken).ConfigureAwait(false);
        }
        JsonElement result = await context.Connection.SendRequestAsync(
            method,
            parameters,
            TimeSpan.FromSeconds(60),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return result;
    }

    private async Task<JsonElement> SendReadOnlyAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        if (method != "account/read")
        {
            await EnsureCredentialReadyForProviderAsync(context, null, cancellationToken).ConfigureAwait(false);
        }
        JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
            method,
            parameters,
            TimeSpan.FromSeconds(60),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return result;
    }

    private void EnsureCurrent(ConnectionContext context)
    {
        if (!IsCurrent(context))
        {
            throw new JsonRpcConnectionClosedException("The app-server connection generation changed.");
        }
    }

    private bool IsCurrent(ConnectionContext context)
        => ReferenceEquals(Volatile.Read(ref connectionContext), context);

    private void OnConnectionClosed(ConnectionContext context)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref connectionContext, null, context), context))
        {
            mcpToolCallProgress.ResetConnection(context.Generation);
            context.NotifyPendingResolution = true;
            context.Detach();
            CancelPending(context.Generation);
        }
    }

    private bool ShouldNotifyPendingResolution(ConnectionContext context)
        => IsCurrent(context)
            || (Volatile.Read(ref connectionContext) is null && context.NotifyPendingResolution);

    private void CancelPending(long? generation)
    {
        if (generation is long currentGeneration)
        {
            pendingInteractions.RetireGeneration(currentGeneration);
            authorizationUrls.RetireGeneration(currentGeneration);
            dailyUseArtifactStore.RetireGeneration(currentGeneration);
        }
        else if (Volatile.Read(ref connectionContext) is { } context)
        {
            pendingInteractions.RetireGeneration(context.Generation);
            authorizationUrls.RetireGeneration(context.Generation);
            dailyUseArtifactStore.RetireGeneration(context.Generation);
        }
    }

    private async Task<JsonElement> SendRequiredOperationAsync(
        string method,
        object parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool allowUncredentialed = false,
        string? modelProviderId = null)
        => await SendRequiredOperationAsync(RequireContext(), method, parameters, timeout, cancellationToken, allowUncredentialed, modelProviderId).ConfigureAwait(false);

    private async Task<JsonElement> SendRequiredOperationAsync(
        ConnectionContext context,
        string method,
        object parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool allowUncredentialed = false,
        string? modelProviderId = null)
    {
        EnsureCurrent(context);
        if (method != "account/read" && !allowUncredentialed)
        {
            await EnsureCredentialReadyForProviderAsync(context, modelProviderId, cancellationToken).ConfigureAwait(false);
        }
        // SendReadOnlyRequestAsync owns retry eligibility through its exact method
        // allowlist; every other method (including all mutations) is sent once.
        JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
            method,
            parameters,
            timeout,
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return result;
    }

    private static void EnsureCredentialReady(ConnectionContext context)
    {
        // The gateway OAuth gate applies to local stdio only; a remote peer owns its own
        // authentication and may not implement account/gatewayOAuth/read at all.
        if (!context.IsLocal)
        {
            return;
        }

        // A successful status read is required, and readiness gates only when the app-server requires OAuth.
        // The provider ID scopes login to a model provider; it does not gate unrelated operations.
        if (!context.GatewayOAuthReadSucceeded
            || (context.GatewayOAuthRequired && !context.GatewayOAuthReady))
        {
            throw new InvalidOperationException(
                context.GatewayOAuthReadSucceeded
                    ? "Complete gateway authorization or cancel it before using this app-server operation."
                    : "Gateway authorization status is unavailable. Retry the status check before using this app-server operation.");
        }
    }

    private long InvalidateSkillsCache()
    {
        long generation = Interlocked.Increment(ref skillsGeneration);
        skillsSnapshot = null;
        skillsSnapshotExpiresAt = default;
        return generation;
    }

    private async Task InvalidateOwnerPartitionAsync(ConnectionContext context, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context)
            || !ReferenceEquals(Interlocked.CompareExchange(ref connectionContext, null, context), context))
        {
            return;
        }

        context.OwnerInvalidated = true;
        mcpToolCallProgress.ResetConnection(context.Generation);
        context.NotifyPendingResolution = false;
        context.Detach();
        context.ApprovalGrants.Clear();
        dailyUseArtifactStore.RetireOwner(context.StatePartitionFingerprint, context.OwnerGeneration);
        lock (dailyUseStateLock)
        {
            foreach (ThreadStatusKey key in threadStatuses.Keys.Where(key => key.Generation == context.Generation).ToArray())
            {
                threadStatuses.Remove(key);
            }

            foreach (PlanItemKey key in planDeltaStates.Keys.Where(key => key.Generation == context.Generation).ToArray())
            {
                planDeltaStates.Remove(key);
            }

            finalizedPlanTurns.RemoveWhere(key => key.Generation == context.Generation);
        }
        await RetireStreamingBufferAsync().ConfigureAwait(false);
        CancelPending(context.Generation);
        await ResetSkillsBackgroundRefreshAsync().ConfigureAwait(false);
        await skillsCacheGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            InvalidateSkillsCache();
        }
        finally
        {
            skillsCacheGate.Release();
        }
        CodexVersion = null;
        FeatureTier = CodexFeatureTier.Unsupported;
        IsNewerThanVerifiedVersion = false;
        InitializationMetadata = null;
        effectiveThreadPermissions = null;
        EffectiveReasoningEffort = null;
        EffectiveServiceTier = null;
        effectiveThreadModelId = null;
        activeThreadInheritsDefaultModel = false;
        lock (turnStateLock)
        {
            completedTurnIds.Clear();
            interruptRequestedAt.Clear();
            threadMutationsInFlight.Clear();
            knownBusyTurnsByThread.Clear();
            knownBusyThreadIds.Clear();
            pendingTurnThreadId = null;
            unconfirmedTurnThreadId = null;
            ActiveThreadId = null;
            ActiveTurnId = null;
            activeRootTurnId = null;
        }

        long nextOwnerGeneration = Interlocked.Increment(ref ownerGeneration);
        statePartitionFingerprint = ConnectionStatePartition.Create(
            options,
            workerInstanceId,
            nextOwnerGeneration,
            credentialFingerprint);

        if (OwnerInvalidated is { } handlers)
        {
            foreach (Func<IJsonRpcConnection, CancellationToken, Task> handler in handlers.GetInvocationList())
            {
                try
                {
                    await handler(context.Connection, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    WorkerDiagnostics.Write("owner invalidation observer failed", ex);
                }
            }
        }
    }

    private async Task EmitForContextAsync(
        ConnectionContext context,
        ConversationEvent value,
        CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            return;
        }

        ConnectionContext? previousContext = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            if (IsCurrent(context))
            {
                await EmitAsync(value, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            emittingContext.Value = previousContext;
        }
    }

    // Retires a connection that initialize rejected before it became usable. A newer connection
    // that already replaced it is left untouched.
    private async Task RetireRejectedConnectionAsync(ConnectionContext context)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref connectionContext, null, context), context))
        {
            return;
        }

        context.Detach();
        mcpToolCallProgress.ResetConnection(context.Generation);
        CancelPending(context.Generation);
        pendingInteractions.RetireGeneration(context.Generation);
        authorizationUrls.RetireGeneration(context.Generation);
        CodexVersion = null;
        FeatureTier = CodexFeatureTier.Unsupported;
        IsNewerThanVerifiedVersion = false;
        InitializationMetadata = null;
        await RetireStreamingBufferAsync().ConfigureAwait(false);
    }

    private async Task RetireStreamingBufferAsync()
    {
        StreamingBuffer? retired = streamingBuffer;
        streamingBuffer = null;
        if (retired is not null)
        {
            await retired.DisposeAsync().ConfigureAwait(false);
        }
    }

    private string? GetSkillsCacheIdentity()
    {
        if (!CanPersistOwnerState || string.IsNullOrWhiteSpace(CodexVersion))
        {
            return null;
        }

        // A skill catalog is server-owned data. Include a stable hash of the endpoint and
        // mapping roots so a remote profile can never consume another server's catalog while
        // keeping sensitive endpoint/path values out of the persisted cache metadata.
        string identity = string.Join("\n", StatePartitionFingerprint, options.RemoteEndpoint, options.LocalRoot, options.ServerRoot);
        byte[] digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"{CodexVersion}:{Convert.ToHexString(digest)}";
    }

    private async Task DeletePersistedSkillsAsync(CancellationToken cancellationToken)
    {
        if (!CanPersistOwnerState || string.IsNullOrWhiteSpace(StatePartitionFingerprint))
        {
            return;
        }

        try
        {
            await skillCatalogStore.DeleteAsync(options.WorkingDirectory, StatePartitionFingerprint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WorkerDiagnostics.Write("skill catalog cache invalidation failed", ex);
        }
    }

    private async Task ResetSkillsBackgroundRefreshAsync()
    {
        Task? pending;
        CancellationTokenSource previousCancellation;
        lock (skillsBackgroundRefreshLock)
        {
            pending = skillsBackgroundRefreshTask;
            skillsBackgroundRefreshTask = null;
            previousCancellation = skillsBackgroundRefreshCancellation;
            skillsBackgroundRefreshCancellation = new CancellationTokenSource();
        }

        previousCancellation.Cancel();
        if (pending is not null)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (previousCancellation.IsCancellationRequested)
            {
            }
        }

        previousCancellation.Dispose();
    }

    private static ListSkillsResult CloneSkillsResult(
        ListSkillsResult source,
        bool? isStale = null,
        long? generation = null)
        => new()
        {
            IsSupported = source.IsSupported,
            UnavailableReason = source.UnavailableReason,
            IsTruncated = source.IsTruncated,
            IsStale = isStale ?? source.IsStale,
            Generation = generation ?? source.Generation,
            Skills = source.Skills.Select(skill => new SkillInfo
            {
                Name = skill.Name,
                Description = skill.Description,
                ShortDescription = skill.ShortDescription,
                DisplayName = skill.DisplayName,
                Scope = skill.Scope,
                Path = skill.Path,
                Enabled = skill.Enabled,
                Cwd = skill.Cwd,
                BrandColor = skill.BrandColor,
                DefaultPrompt = skill.DefaultPrompt,
                HasIconSmall = skill.HasIconSmall,
                ToolDependencies = skill.ToolDependencies.Select(dependency => new SkillToolDependencyInfo
                {
                    Type = dependency.Type,
                    Value = dependency.Value,
                    Description = dependency.Description,
                }).ToArray(),
            }).ToArray(),
            Errors = source.Errors.Select(error => new SkillLoadError
            {
                Cwd = error.Cwd,
                Path = error.Path,
                Message = error.Message,
            }).ToArray(),
        };

    private static T Unsupported<T>(string reason)
        where T : AppServerOperationResult, new()
        => new()
        {
            IsSupported = false,
            UnavailableReason = reason,
        };

    private async Task<bool> TryEmitSpecialItemAsync(
        JsonElement item,
        string? threadId,
        string? turnId,
        bool isCompleted,
        CancellationToken cancellationToken)
    {
        string? itemType = GetString(item, "type");
        string? itemId = GetString(item, "id");
        if (itemType == "functionCallOutput")
        {
            DeliveredPromptHistoryProjection? deliveredPrompt = DeliveredPromptHistoryProjectionReader.Read(
                item,
                GetBoundedString(item, "output", MaxHistoryTextBytes));
            if (!isCompleted)
            {
                // Only recognized scheduled or delegated deliveries need envelope suppression.
                // Ordinary tool results continue through their existing notification path.
                return deliveredPrompt is not null;
            }

            if (deliveredPrompt is { } prompt)
            {
                await EmitAsync(
                    new ConversationEvent
                    {
                        Kind = ConversationEventKind.ItemCompleted,
                        ThreadId = threadId,
                        TurnId = turnId,
                        ItemId = itemId,
                        Text = prompt.Text is null ? null : redactor.Redact(prompt.Text),
                        PromptKind = prompt.Kind,
                        PromptSourceThreadId = prompt.SourceThreadId is { } liveSourceThreadId
                            && Encoding.UTF8.GetByteCount(liveSourceThreadId) <= MaxAttachmentIdentityBytes
                                ? redactor.Redact(liveSourceThreadId)
                                : null,
                        IsSteer = GetBoolean(item, "isSteer") == true,
                        StartedAtMs = GetInt64(item, "startedAtMs"),
                        CompletedAtMs = GetInt64(item, "completedAtMs"),
                    },
                    cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        if (itemType == "contextCompaction")
        {
            await EmitContextCompactedAsync(
                new ContextCompactionEvent
                {
                    ThreadId = threadId ?? string.Empty,
                    TurnId = turnId ?? string.Empty,
                    ItemId = itemId,
                    IsCompleted = isCompleted,
                },
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (itemType is "enteredReviewMode" or "exitedReviewMode")
        {
            await EmitReviewModeChangedAsync(
                new ReviewModeEvent
                {
                    ThreadId = threadId ?? string.Empty,
                    TurnId = turnId ?? string.Empty,
                    ItemId = itemId,
                    ChangeKind = itemType == "enteredReviewMode"
                        ? ReviewModeChangeKind.Entered
                        : ReviewModeChangeKind.Exited,
                    Review = redactor.Redact(GetString(item, "review")),
                },
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private ConnectionContext RequireContext()
        => Volatile.Read(ref connectionContext) ?? throw new InvalidOperationException("The app-server is not initialized.");

    private Task EmitAsync(ConversationEvent value, CancellationToken cancellationToken)
        => ConversationEventReceived?.Invoke(value, cancellationToken) ?? Task.CompletedTask;

    private static InteractionResolution ToInteractionResolution(PendingInteractionEntry entry)
        => new() { RequestId = entry.InteractionId, ThreadId = entry.ThreadId };

    private Task EmitApprovalResolvedAsync(PendingInteractionEntry entry, CancellationToken cancellationToken)
        => ApprovalResolved?.Invoke(ToInteractionResolution(entry), cancellationToken) ?? Task.CompletedTask;

    private Task EmitUserInputResolvedAsync(PendingInteractionEntry entry, CancellationToken cancellationToken)
        => UserInputResolved?.Invoke(ToInteractionResolution(entry), cancellationToken) ?? Task.CompletedTask;

    private Task EmitPermissionResolvedAsync(PendingInteractionEntry entry, CancellationToken cancellationToken)
        => PermissionResolved?.Invoke(ToInteractionResolution(entry), cancellationToken) ?? Task.CompletedTask;

    private Task EmitMcpElicitationResolvedAsync(PendingInteractionEntry entry, CancellationToken cancellationToken)
        => McpElicitationResolved?.Invoke(ToInteractionResolution(entry), cancellationToken) ?? Task.CompletedTask;

    private Task EmitUnsupportedInteractionAsync(UnsupportedInteractionNotice notice, CancellationToken cancellationToken)
        => UnsupportedInteraction?.Invoke(notice, cancellationToken) ?? Task.CompletedTask;

    private Task EmitInteractionResolvedAsync(PendingInteractionEntry entry, CancellationToken cancellationToken)
        => entry.Method switch
        {
            "item/tool/requestUserInput" => EmitUserInputResolvedAsync(entry, cancellationToken),
            "item/permissions/requestApproval" => EmitPermissionResolvedAsync(entry, cancellationToken),
            "mcpServer/elicitation/request" => EmitMcpElicitationResolvedAsync(entry, cancellationToken),
            _ => EmitApprovalResolvedAsync(entry, cancellationToken),
        };

    private Task EmitContextCompactedAsync(ContextCompactionEvent value, CancellationToken cancellationToken)
        => ContextCompacted?.Invoke(value, cancellationToken) ?? Task.CompletedTask;

    private Task EmitReviewModeChangedAsync(ReviewModeEvent value, CancellationToken cancellationToken)
        => ReviewModeChanged?.Invoke(value, cancellationToken) ?? Task.CompletedTask;

    private Task EmitThreadGoalChangedAsync(ThreadGoalEvent value, CancellationToken cancellationToken)
        => ThreadGoalChanged?.Invoke(value, cancellationToken) ?? Task.CompletedTask;

    private Task EmitRateLimitsChangedAsync(RateLimitsResult value, CancellationToken cancellationToken)
        => RateLimitsChanged?.Invoke(value, cancellationToken) ?? Task.CompletedTask;

    private async Task EmitAccountStatusAsync(
        AccountStatus status,
        CancellationToken cancellationToken,
        Func<bool>? shouldPublish = null)
    {
        if (status.SnapshotRevision == 0)
        {
            status.SnapshotRevision = NextAccountStatusSnapshotRevision();
        }

        bool ownsPublicationGate = accountStatusObserverInvocation.Value?.IsSynchronousInvocationActive != true;
        if (ownsPublicationGate)
        {
            await accountStatusPublicationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        AccountStatusObserverInvocation? previousInvocation = accountStatusObserverInvocation.Value;
        var observerInvocation = new AccountStatusObserverInvocation();
        accountStatusObserverInvocation.Value = observerInvocation;
        Task[] observerTasks = Array.Empty<Task>();
        try
        {
            if (shouldPublish is not null && !shouldPublish())
            {
                return;
            }

            Func<AccountStatus, CancellationToken, Task>? observers = AccountStatusChanged;
            if (observers is null)
            {
                return;
            }

            var pending = new List<Task>();
            foreach (Delegate observer in observers.GetInvocationList())
            {
                try
                {
                    Task? task = ((Func<AccountStatus, CancellationToken, Task>)observer)(status, cancellationToken);
                    if (task is not null)
                    {
                        pending.Add(task);
                    }
                }
                catch (Exception ex)
                {
                    WorkerDiagnostics.Write("account status observer failed", ex);
                }
            }

            observerTasks = pending.ToArray();
        }
        finally
        {
            observerInvocation.IsSynchronousInvocationActive = false;
            accountStatusObserverInvocation.Value = previousInvocation;
            if (ownsPublicationGate)
            {
                accountStatusPublicationGate.Release();
            }
        }

        if (observerTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(observerTasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                WorkerDiagnostics.Write("account status observer failed", ex);
            }
        }
    }

    private Task EmitApprovalAuditAsync(
        ApprovalRequest request,
        ApprovalAuditAction action,
        ApprovalScope scope,
        CancellationToken cancellationToken)
        => ApprovalAuditRecorded?.Invoke(
            new ApprovalAuditRecord
            {
                RequestId = request.RequestId,
                Action = action,
                Risk = request.Risk,
                Scope = scope,
                DisplayText = request.DisplayText,
                ThreadId = request.ThreadId,
                TurnId = request.TurnId,
            },
            cancellationToken) ?? Task.CompletedTask;

    // A Worker-only digest of the account identity fields. It never leaves the Worker.
    internal static string? ComputeRecoveryOwnerIdentity(JsonElement result)
    {
        if (!result.TryGetProperty("account", out JsonElement account) || account.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? email = GetString(account, "email");
        string? userId = GetString(result, "userId");
        string? workspaceId = ReadWorkspaceAccountId(result);
        // A user can belong to multiple workspaces. An email alone cannot identify the owner.
        if (string.IsNullOrWhiteSpace(workspaceId)
            || (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(userId)))
        {
            return null;
        }

        var identity = new StringBuilder();
        foreach (string? part in new[] { GetString(account, "type"), email, userId, workspaceId })
        {
            string text = part ?? string.Empty;
            identity.Append(text.Length).Append(':').Append(text);
        }

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
    }

    private static string ComputeAccountFingerprint(JsonElement result, ConnectionContext context)
    {
        if (!result.TryGetProperty("account", out JsonElement account)
            || account.ValueKind != JsonValueKind.Object)
        {
            return "signed-out";
        }

        var builder = new StringBuilder();
        foreach (string? field in new[]
        {
            GetString(account, "type"),
            GetString(account, "email"),
            GetString(account, "planType") ?? GetString(account, "chatgptPlanType"),
        })
        {
            string value = field ?? string.Empty;
            builder.Append(value.Length).Append(':').Append(value).Append('\0');
        }

        string? workspaceId = context.ExperimentalApi
            ? ReadWorkspaceAccountId(result)
            : null;
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            builder.Append(workspaceId.Length).Append(':').Append(workspaceId).Append('\0');
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private async Task<AccountStatus> PopulateWorkspaceNameAsync(
        ConnectionContext context,
        AccountStatus status,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(status.WorkspaceId))
        {
            return status;
        }

        try
        {
            JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
                "accountSession/list",
                new { refreshWorkspaceMetadata = true },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            ListWorkspacesResult workspaces = ReadWorkspaces(result);
            AccountWorkspace? activeWorkspace = workspaces.Workspaces.FirstOrDefault(workspace =>
                string.Equals(workspace.AccountId, workspaces.SelectedWorkspaceAccountId, StringComparison.Ordinal)
                && string.Equals(workspace.AccountId, status.WorkspaceId, StringComparison.Ordinal));
            return activeWorkspace is null
                ? status
                : new AccountStatus
                {
                    State = status.State,
                    PlanType = status.PlanType,
                    WorkspaceId = status.WorkspaceId,
                    WorkspaceName = activeWorkspace.Name,
                    Message = status.Message,
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonRpcConnectionClosedException) when (!IsCurrent(context))
        {
            throw;
        }
        catch (Exception)
        {
            return status;
        }
    }
    private static AccountStatus ReadAccountStatus(JsonElement result)
    {
        if (!result.TryGetProperty("account", out JsonElement account)
            || account.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new AccountStatus { State = AccountState.SignedOut };
        }

        string? planType = NormalizePlanType(GetString(account, "planType")
            ?? GetString(account, "chatgptPlanType")
            ?? GetString(result, "planType")
            ?? GetString(result, "chatgptPlanType"));
        return new AccountStatus
        {
            State = AccountState.SignedIn,
            PlanType = planType,
            WorkspaceId = ReadWorkspaceAccountId(result),
            WorkspaceName = GetString(account, "workspaceName"),
        };
    }

    private static AccountStatus CopyAccountStatusSnapshot(AccountStatus status)
        => new()
        {
            State = status.State,
            SnapshotRevision = status.SnapshotRevision,
            PlanType = status.PlanType,
            Message = status.Message,
            WorkspaceId = status.WorkspaceId,
            WorkspaceName = status.WorkspaceName,
            RecoveryOwnerIdentity = status.RecoveryOwnerIdentity,
            SecuritySetupNotice = status.SecuritySetupNotice,
        };

    private bool TryUpdateLatestAccountStatus(
        ConnectionContext context,
        AccountStatus status,
        long readGeneration,
        out AccountStatus updatedStatus)
    {
        lock (context.SecuritySetupGate)
        {
            if (readGeneration != Interlocked.Read(ref accountStatusReadGeneration)
                || readGeneration != context.LatestAccountStatusReadGeneration)
            {
                if (readGeneration < context.LatestAccountStatusReadGeneration
                    && readGeneration >= context.LatestAccountStatusSnapshotGeneration
                    && readGeneration > context.SupersededAccountStatusGeneration
                    && IsCurrent(context))
                {
                    AccountStatus candidate = CopyAccountStatusSnapshot(status);
                    if (candidate.State == AccountState.SignedIn
                        && context.PendingSecuritySetupNotice is { } pendingNotice
                        && string.Equals(context.SecuritySetupAccountId, pendingNotice.AccountId, StringComparison.Ordinal)
                        && string.Equals(context.SecuritySetupUserId, pendingNotice.UserId, StringComparison.Ordinal)
                        && candidate.SecuritySetupNotice is null)
                    {
                        candidate.SecuritySetupNotice = pendingNotice;
                    }

                    context.SupersededAccountStatus = candidate;
                    context.SupersededAccountStatusGeneration = readGeneration;
                }

                updatedStatus = context.LatestAccountStatus is { } latestStatus
                    ? CopyAccountStatusSnapshot(latestStatus)
                    : new AccountStatus { State = AccountState.Checking };
                return false;
            }

            AccountStatus snapshot = CopyAccountStatusSnapshot(status);
            snapshot.SnapshotRevision = NextAccountStatusSnapshotRevision();
            if (snapshot.State != AccountState.SignedIn)
            {
                context.PendingSecuritySetupNotice = null;
                context.SecuritySetupReadAttempted = false;
            }
            else if (context.PendingSecuritySetupNotice is { } pendingNotice)
            {
                if (string.Equals(context.SecuritySetupAccountId, pendingNotice.AccountId, StringComparison.Ordinal)
                    && string.Equals(context.SecuritySetupUserId, pendingNotice.UserId, StringComparison.Ordinal)
                    && snapshot.SecuritySetupNotice is null)
                {
                    snapshot.SecuritySetupNotice = pendingNotice;
                    context.SecuritySetupNotice = pendingNotice;
                }

                context.PendingSecuritySetupNotice = null;
            }

            context.LatestAccountStatus = snapshot;
            context.LatestAccountStatusSnapshotGeneration = readGeneration;
            if (context.SupersededAccountStatusGeneration <= readGeneration)
            {
                context.SupersededAccountStatus = null;
                context.SupersededAccountStatusGeneration = 0;
            }

            updatedStatus = snapshot;
            return true;
        }
    }

    private long NextAccountStatusSnapshotRevision()
        => Interlocked.Increment(ref accountStatusSnapshotRevision);

    private AccountStatusReadLease BeginAccountStatusRead()
    {
        while (true)
        {
            ConnectionContext? context = Volatile.Read(ref connectionContext);
            if (context is null)
            {
                return new AccountStatusReadLease(null, Interlocked.Increment(ref accountStatusReadGeneration));
            }

            lock (context.SecuritySetupGate)
            {
                if (!ReferenceEquals(context, Volatile.Read(ref connectionContext)))
                {
                    continue;
                }

                long generation = Interlocked.Increment(ref accountStatusReadGeneration);
                context.LatestAccountStatusReadGeneration = generation;
                context.LatestAccountStatusReadInProgress = true;
                context.AccountStatusRestorePendingGeneration = 0;
                return new AccountStatusReadLease(context, generation);
            }
        }
    }

    private static void EndAccountStatusRead(AccountStatusReadLease readLease)
    {
        if (readLease.Context is not { } context)
        {
            return;
        }

        lock (context.SecuritySetupGate)
        {
            if (context.LatestAccountStatusReadGeneration != readLease.Generation)
            {
                return;
            }

            if (context.AccountStatusRestorePendingGeneration == readLease.Generation)
            {
                return;
            }

            context.LatestAccountStatusReadInProgress = false;
            if (context.LatestAccountStatusSnapshotGeneration != readLease.Generation)
            {
                if (context.SupersededAccountStatus is null)
                {
                    context.PendingSecuritySetupNotice = null;
                    context.SecuritySetupReadAttempted = false;
                }
            }
        }
    }

    private void MarkAccountStatusRestorePending(AccountStatusReadLease readLease)
    {
        if (readLease.Context is not { } context)
        {
            return;
        }

        lock (context.SecuritySetupGate)
        {
            if (context.LatestAccountStatusReadGeneration == readLease.Generation
                && readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration)
                && IsCurrent(context))
            {
                context.AccountStatusRestorePendingGeneration = readLease.Generation;
            }
        }
    }

    private bool IsAccountStatusPublicationCurrent(
        AccountStatusReadLease readLease,
        bool allowRetiredContext,
        long? expectedSnapshotRevision = null)
    {
        if (readLease.Context is not { } context)
        {
            return readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration);
        }

        lock (context.SecuritySetupGate)
        {
            if (readLease.Generation != Interlocked.Read(ref accountStatusReadGeneration)
                || readLease.Generation != context.LatestAccountStatusReadGeneration
                || readLease.Generation != context.LatestAccountStatusSnapshotGeneration
                || (expectedSnapshotRevision is { } revision
                    && context.LatestAccountStatus?.SnapshotRevision != revision)
                || (!allowRetiredContext && !IsCurrent(context))
                || (allowRetiredContext && Volatile.Read(ref connectionContext) is not null))
            {
                return false;
            }

            return true;
        }
    }

    private bool IsLatestAccountStatusRead(AccountStatusReadLease readLease)
    {
        if (readLease.Context is not { } context)
        {
            return readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration);
        }

        lock (context.SecuritySetupGate)
        {
            return readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration)
                && readLease.Generation == context.LatestAccountStatusReadGeneration
                && IsCurrent(context);
        }
    }

    private AccountStatus GetLatestAccountStatusSnapshot(AccountStatusReadLease readLease, AccountStatus fallback)
    {
        if (readLease.Context is not { } context)
        {
            return readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration)
                ? fallback
                : new AccountStatus { State = AccountState.Checking };
        }

        if (!IsCurrent(context))
        {
            return fallback;
        }

        lock (context.SecuritySetupGate)
        {
            if (!IsCurrent(context))
            {
                return fallback;
            }

            if (context.LatestAccountStatus is { } latestStatus)
            {
                return CopyAccountStatusSnapshot(latestStatus);
            }

            return readLease.Generation == context.LatestAccountStatusReadGeneration
                && readLease.Generation == Interlocked.Read(ref accountStatusReadGeneration)
                    ? fallback
                    : new AccountStatus { State = AccountState.Checking };
        }
    }

    private async Task RestoreAccountStatusAfterCanceledReadAsync(AccountStatusReadLease readLease)
    {
        if (readLease.Generation != Interlocked.Read(ref accountStatusReadGeneration))
        {
            return;
        }

        await accountStatusReadGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        AccountStatus status;
        AccountStatusReadLease publicationLease;
        bool allowRetiredContext = false;
        try
        {
            if (readLease.Generation != Interlocked.Read(ref accountStatusReadGeneration))
            {
                return;
            }

            ConnectionContext? currentContext = Volatile.Read(ref connectionContext);
            if (readLease.Context is { } context && ReferenceEquals(currentContext, context))
            {
                lock (context.SecuritySetupGate)
                {
                    if (context.LatestAccountStatusReadGeneration != readLease.Generation
                        || context.AccountStatusRestorePendingGeneration != readLease.Generation
                        || readLease.Generation != Interlocked.Read(ref accountStatusReadGeneration))
                    {
                        return;
                    }

                    if (context.LatestAccountStatusSnapshotGeneration != readLease.Generation)
                    {
                        if (context.SupersededAccountStatus is null)
                        {
                            context.PendingSecuritySetupNotice = null;
                            context.SecuritySetupReadAttempted = false;
                        }
                    }

                    status = context.SupersededAccountStatus is { } supersededStatus
                        && context.SupersededAccountStatusGeneration > context.LatestAccountStatusSnapshotGeneration
                            ? CopyAccountStatusSnapshot(supersededStatus)
                            : context.LatestAccountStatus is { } latestStatus
                                ? CopyAccountStatusSnapshot(latestStatus)
                                : new AccountStatus
                                {
                                    State = AccountState.Unavailable,
                                    Message = "Codex could not read the account status.",
                                };
                    if (status.State == AccountState.SignedIn
                        && context.PendingSecuritySetupNotice is { } pendingNotice
                        && string.Equals(context.SecuritySetupAccountId, pendingNotice.AccountId, StringComparison.Ordinal)
                        && string.Equals(context.SecuritySetupUserId, pendingNotice.UserId, StringComparison.Ordinal)
                        && status.SecuritySetupNotice is null)
                    {
                        status.SecuritySetupNotice = pendingNotice;
                        context.SecuritySetupNotice = pendingNotice;
                    }

                    context.SupersededAccountStatus = null;
                    context.SupersededAccountStatusGeneration = 0;
                    context.PendingSecuritySetupNotice = null;
                    if (status.State != AccountState.SignedIn)
                    {
                        context.SecuritySetupReadAttempted = false;
                    }

                    context.LatestAccountStatus = CopyAccountStatusSnapshot(status);
                    context.LatestAccountStatus.SnapshotRevision = NextAccountStatusSnapshotRevision();
                    status.SnapshotRevision = context.LatestAccountStatus.SnapshotRevision;
                    context.LatestAccountStatusSnapshotGeneration = readLease.Generation;
                    context.LatestAccountStatusReadInProgress = false;
                    context.AccountStatusRestorePendingGeneration = 0;
                }

                publicationLease = readLease;
            }
            else if (currentContext is null)
            {
                status = new AccountStatus
                {
                    State = AccountState.Unavailable,
                    Message = "Codex could not read the account status.",
                };
                publicationLease = new AccountStatusReadLease(null, readLease.Generation);
                allowRetiredContext = readLease.Context is not null;
            }
            else
            {
                return;
            }
        }
        finally
        {
            accountStatusReadGate.Release();
        }

        await EmitAccountStatusAsync(
            status,
            CancellationToken.None,
            () => IsAccountStatusPublicationCurrent(
                publicationLease,
                allowRetiredContext,
                status.SnapshotRevision)).ConfigureAwait(false);
    }

    private async Task RestoreAccountStatusAfterCanceledReadSafelyAsync(AccountStatusReadLease readLease)
    {
        try
        {
            await RestoreAccountStatusAfterCanceledReadAsync(readLease).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write("account status restore after canceled read failed", ex);
        }
    }

    private bool IsCurrentSignedInAccountStatusSnapshot(
        ConnectionContext context,
        long readGeneration,
        long expectedSnapshotRevision,
        string expectedAccountId,
        string expectedUserId,
        AccountSecuritySetupNotice? expectedNotice)
    {
        if (!IsCurrent(context))
        {
            return false;
        }

        lock (context.SecuritySetupGate)
        {
            return IsCurrent(context)
                && context.LatestAccountStatusReadGeneration == readGeneration
                && context.LatestAccountStatusSnapshotGeneration == readGeneration
                && context.LatestAccountStatus is { State: AccountState.SignedIn } latestStatus
                && latestStatus.SnapshotRevision == expectedSnapshotRevision
                && Equals(latestStatus.SecuritySetupNotice, expectedNotice)
                && string.Equals(context.SecuritySetupAccountId, expectedAccountId, StringComparison.Ordinal)
                && string.Equals(context.SecuritySetupUserId, expectedUserId, StringComparison.Ordinal);
        }
    }

    internal async Task WaitForAccountSecuritySetupReadCompletionAsync(CancellationToken cancellationToken)
    {
        ConnectionContext? context = Volatile.Read(ref connectionContext);
        if (context is null)
        {
            return;
        }

        Task? completion;
        lock (context.SecuritySetupGate)
        {
            completion = context.SecuritySetupReadTask;
        }

        if (completion is not null)
        {
            await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CompleteAccountSecuritySetupNoticeReadAsync(
        ConnectionContext context,
        string expectedAccountId,
        string expectedUserId,
        long requestGeneration)
    {
        await Task.Yield();
        try
        {
            lock (context.SecuritySetupGate)
            {
                if (!IsCurrentSecuritySetupRead(context, requestGeneration)
                    || !string.Equals(context.SecuritySetupAccountId, expectedAccountId, StringComparison.Ordinal)
                    || !string.Equals(context.SecuritySetupUserId, expectedUserId, StringComparison.Ordinal))
                {
                    return;
                }
            }

            AccountSecuritySetupNotice? notice = await ReadAccountSecuritySetupNoticeAsync(
                context,
                expectedAccountId,
                expectedUserId,
                requestGeneration,
                context.Lifetime.Token).ConfigureAwait(false);
            await accountStatusReadGate.WaitAsync(context.Lifetime.Token).ConfigureAwait(false);
            AccountStatus? statusToPublish = null;
            long statusReadGeneration = 0;
            bool shouldPublishStatus = false;
            try
            {
                lock (context.SecuritySetupGate)
                {
                    if (!IsCurrentSecuritySetupRead(context, requestGeneration)
                        || !string.Equals(context.SecuritySetupAccountId, expectedAccountId, StringComparison.Ordinal)
                        || !string.Equals(context.SecuritySetupUserId, expectedUserId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (context.LatestAccountStatus is { } latestStatus
                        && context.LatestAccountStatusSnapshotGeneration == context.LatestAccountStatusReadGeneration
                        && latestStatus.State == AccountState.SignedIn)
                    {
                        if (notice is null && latestStatus.SecuritySetupNotice is null
                            && context.PendingSecuritySetupNotice is null)
                        {
                            // An unchanged notice must not invalidate a pending status publication.
                            context.SecuritySetupNotice = null;
                        }
                        else
                        {
                            AccountStatus updatedStatus = CopyAccountStatusSnapshot(latestStatus);
                            updatedStatus.SecuritySetupNotice = notice;
                            if (TryUpdateLatestAccountStatus(
                                context,
                                updatedStatus,
                                context.LatestAccountStatusReadGeneration,
                                out AccountStatus mergedStatus))
                            {
                                context.SecuritySetupNotice = notice;
                                if (notice is not null || latestStatus.SecuritySetupNotice is not null)
                                {
                                    statusToPublish = mergedStatus;
                                    statusReadGeneration = context.LatestAccountStatusReadGeneration;
                                    shouldPublishStatus = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        bool newerStatusReadInProgress = (context.LatestAccountStatusReadInProgress
                                || context.AccountStatusRestorePendingGeneration == context.LatestAccountStatusReadGeneration)
                            && context.LatestAccountStatusSnapshotGeneration != context.LatestAccountStatusReadGeneration;
                        if (newerStatusReadInProgress && notice is not null)
                        {
                            context.PendingSecuritySetupNotice = notice;
                        }
                        else
                        {
                            context.PendingSecuritySetupNotice = null;
                            context.SecuritySetupReadAttempted = false;
                        }
                    }
                }
            }
            finally
            {
                accountStatusReadGate.Release();
            }

            if (shouldPublishStatus && statusToPublish is not null)
            {
                await EmitAccountStatusAsync(
                    statusToPublish,
                    context.Lifetime.Token,
                    () => IsCurrentSignedInAccountStatusSnapshot(
                        context,
                        statusReadGeneration,
                        statusToPublish.SnapshotRevision,
                        expectedAccountId,
                        expectedUserId,
                        statusToPublish.SecuritySetupNotice)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write($"account security reminder refresh failed error={ex.GetType().Name}");
        }
        finally
        {
            lock (context.SecuritySetupGate)
            {
                if (Interlocked.Read(ref context.SecuritySetupReadGeneration) == requestGeneration)
                {
                    context.SecuritySetupReadInProgress = false;
                }
            }
        }
    }

    private bool IsCurrentSecuritySetupRead(ConnectionContext context, long requestGeneration)
        => IsCurrent(context)
            && Interlocked.Read(ref context.SecuritySetupReadGeneration) == requestGeneration;

    private static void SuspendWorkspaceAnnouncements(ConnectionContext context)
    {
        lock (context.SecuritySetupGate)
        {
            context.AnnouncementAccountEpoch++;
            context.Announcements.Suspend();
        }
    }

    private static void InvalidatePendingSecuritySetupRead(ConnectionContext context)
    {
        lock (context.SecuritySetupGate)
        {
            if (!context.SecuritySetupReadInProgress)
            {
                return;
            }

            Interlocked.Increment(ref context.SecuritySetupReadGeneration);
            context.SecuritySetupReadInProgress = false;
            context.SecuritySetupReadAttemptCount = Math.Max(0, context.SecuritySetupReadAttemptCount - 1);
            context.SecuritySetupReadAttempted = false;
        }
    }

    private async Task<AccountSecuritySetupNotice?> ReadAccountSecuritySetupNoticeAsync(
        ConnectionContext context,
        string expectedAccountId,
        string expectedUserId,
        long requestGeneration,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonElement response = await context.Connection.SendReadOnlyRequestAsync(
                "account/securitySetup/read",
                new { },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            lock (context.SecuritySetupGate)
            {
                if (!IsCurrentSecuritySetupRead(context, requestGeneration))
                {
                    return null;
                }
            }

            if (!response.TryGetProperty("notice", out JsonElement notice)
                || notice.ValueKind != JsonValueKind.Object
                || !string.Equals(GetString(notice, "accountId"), expectedAccountId, StringComparison.Ordinal)
                || !string.Equals(GetString(notice, "userId"), expectedUserId, StringComparison.Ordinal)
                || !notice.TryGetProperty("action", out JsonElement action)
                || action.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? title = ReadSafeNoticeText(notice, "title", 256);
            string? description = ReadSafeNoticeText(notice, "description", 2_048);
            string? actionLabel = ReadSafeNoticeText(action, "label", 128);
            string? actionUrl = GetBoundedString(action, "url", 2_048);
            if (title is null || description is null || actionLabel is null || !IsSecureAbsoluteUrl(actionUrl))
            {
                return null;
            }

            return new AccountSecuritySetupNotice
            {
                AccountId = expectedAccountId,
                UserId = expectedUserId,
                Title = title,
                Description = description,
                ActionLabel = actionLabel,
                ActionUrl = actionUrl!,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonRpcConnectionClosedException) when (!IsCurrent(context))
        {
            throw;
        }
        catch (JsonRpcRemoteException ex)
        {
            WorkerDiagnostics.Write($"account security reminder rejected error={ex.GetType().Name}");
            return null;
        }
        catch (Exception ex)
        {
            lock (context.SecuritySetupGate)
            {
                if (IsCurrentSecuritySetupRead(context, requestGeneration))
                {
                    context.SecuritySetupReadAttempted = context.SecuritySetupReadAttemptCount >= MaxSecuritySetupReadAttemptsPerIdentity;
                }
            }

            WorkerDiagnostics.Write($"account security reminder unavailable error={ex.GetType().Name}");
            return null;
        }
    }

    private string? ReadSafeNoticeText(JsonElement value, string property, int maximumLength)
    {
        string? text = GetBoundedString(value, property, maximumLength);
        return RedactAndBoundDisplayText(redactor, text, maximumLength);
    }

    private static string? ReadWorkspaceAccountId(JsonElement account)
    {
        return account.TryGetProperty("workspaceRouting", out JsonElement workspaceRouting)
            && workspaceRouting.ValueKind == JsonValueKind.Object
                ? GetString(workspaceRouting, "chatgptAccountId")
                : null;
    }
    private static bool IsSecureAbsoluteUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizePlanType(string? value)
        => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 64
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            ? value
            : null;

    private ThreadSummary ReadThread(
        JsonElement thread,
        EffectiveApprovalState? effectiveApprovalState = null,
        string? effectiveReasoningEffort = null,
        string? effectiveServiceTier = null)
    {
        string? threadId = GetBoundedString(thread, "id", MaxAttachmentIdentityBytes);
        if (threadId is null)
        {
            throw InvalidHistoryResponse();
        }

        string? preview = DeliveredPromptHistoryProjectionReader.ProjectUnattributedText(
            GetBoundedString(thread, "preview", MaxThreadPreviewBytes));
        string? sectionId = null;
        string? sectionName = null;
        if (thread.TryGetProperty("section", out JsonElement section) && section.ValueKind == JsonValueKind.Object)
        {
            sectionId = GetBoundedString(section, "id", 256);
            sectionName = GetBoundedString(section, "name", 512);
        }
        return new ThreadSummary
        {
            Id = threadId,
            Name = DeliveredPromptHistoryProjectionReader.ProjectUnattributedText(
                GetBoundedString(thread, "name", MaxThreadPreviewBytes)),
            Preview = preview,
            Cwd = DisplayThreadWorkingDirectory(GetString(thread, "cwd")),
            UpdatedAt = thread.TryGetProperty("updatedAt", out JsonElement updated) && updated.TryGetInt64(out long value) ? value : null,
            EffectiveApprovalState = effectiveApprovalState,
            EffectiveReasoningEffort = effectiveReasoningEffort,
            EffectiveServiceTier = effectiveServiceTier,
            EffectiveModelId = ReadEffectiveModelId(thread),
            ModelProviderId = ReadModelProviderId(thread),
            ModelProviderName = ReadModelProviderName(thread),
            LinkedParentThreadId = GetBoundedString(thread, "attachedToThreadId", 256),
            ParentThreadId = NestedThreadMetadataParser.ReadParentThreadId(thread),
            Archived = GetBoolean(thread, "archived") == true,
            SectionId = sectionId,
            SectionName = sectionName,
            DisabledPluginIds = ReadStringArray(thread, "disabledPluginIds", 128),
        };
    }

    private static void ReadEffectiveTurnSettings(
        JsonElement value,
        out string? reasoningEffort,
        out string? serviceTier)
    {
        JsonElement settings = value;
        if ((value.TryGetProperty("threadSettings", out JsonElement nested)
                || value.TryGetProperty("settings", out nested))
            && nested.ValueKind == JsonValueKind.Object)
        {
            settings = nested;
        }
        else if (value.TryGetProperty("thread", out JsonElement thread)
            && thread.ValueKind == JsonValueKind.Object)
        {
            settings = thread;
            if ((thread.TryGetProperty("threadSettings", out nested)
                    || thread.TryGetProperty("settings", out nested))
                && nested.ValueKind == JsonValueKind.Object)
            {
                settings = nested;
            }
        }

        reasoningEffort = NormalizeWireIdentifier(
            GetString(settings, "effort")
            ?? GetString(settings, "reasoningEffort")
            ?? GetString(settings, "reasoning_effort")
            ?? GetString(value, "effort")
            ?? GetString(value, "reasoningEffort")
            ?? GetString(value, "reasoning_effort"));
        serviceTier = NormalizeWireIdentifier(
            GetString(settings, "serviceTier")
            ?? GetString(settings, "service_tier")
            ?? GetString(value, "serviceTier")
            ?? GetString(value, "service_tier"));
    }

    private EffectiveThreadPermissions ReadEffectiveThreadPermissions(JsonElement value, string? threadId = null)
    {
        string? activePermissionProfile = null;
        if (value.TryGetProperty("activePermissionProfile", out JsonElement activeProfile))
        {
            activePermissionProfile = activeProfile.ValueKind switch
            {
                JsonValueKind.Object => NormalizeEffectiveIdentifier(GetString(activeProfile, "id")),
                JsonValueKind.String => NormalizeEffectiveIdentifier(activeProfile.GetString()),
                _ => null,
            };
        }

        JsonElement sandbox = default;
        bool hasSandbox = (value.TryGetProperty("sandbox", out sandbox)
                || value.TryGetProperty("sandboxPolicy", out sandbox))
            && sandbox.ValueKind == JsonValueKind.Object;
        string? workspaceRoot = ReadServerPermissionPath(GetString(value, "cwd"));
        var roots = new List<string>();
        bool validRoots = true;
        if (hasSandbox && sandbox.TryGetProperty("writableRoots", out JsonElement writableRoots))
        {
            if (writableRoots.ValueKind != JsonValueKind.Array || writableRoots.GetArrayLength() > 1024)
            {
                validRoots = false;
            }
            else
            {
                foreach (JsonElement root in writableRoots.EnumerateArray())
                {
                    string? path = root.ValueKind == JsonValueKind.String ? ReadServerPermissionPath(root.GetString()) : null;
                    if (path is null)
                    {
                        validRoots = false;
                        break;
                    }

                    roots.Add(RedactAndBoundDisplayText(redactor, path) ?? string.Empty);
                }
            }
        }

        (string? policy, string? policyDetails) = ReadApprovalPolicy(value);
        string? sandboxMode = hasSandbox ? NormalizeWireIdentifier(GetString(sandbox, "type")) : null;
        string? reviewer = NormalizeWireIdentifier(GetString(value, "approvalsReviewer"));
        bool validSandbox = hasSandbox && IsCompleteSandboxPolicy(sandbox, sandboxMode);
        bool malformedProfile = activeProfile.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && activePermissionProfile is null;
        return new EffectiveThreadPermissions(
            new EffectiveApprovalState
            {
                ThreadId = threadId,
                WorkspaceRoot = workspaceRoot is null ? null : RedactAndBoundDisplayText(redactor, workspaceRoot),
                WritableRoots = validRoots ? roots : Array.Empty<string>(),
                IsConfirmed = threadId is not null && workspaceRoot is not null && validRoots && validSandbox && !malformedProfile
                    && policy is "untrusted" or "on-request" or "never" or "granular"
                    && reviewer is "user" or "auto_review" or "guardian_subagent",
                ApprovalPolicyDetails = policyDetails,
                SandboxPolicyDetails = validSandbox ? ReadSandboxPolicyDetails(sandbox, sandboxMode) : null,
                ScopeFingerprint = validSandbox && validRoots && workspaceRoot is not null
                    ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes(workspaceRoot.Length + ":" + workspaceRoot + CanonicalizeJson(sandbox))))
                    : null,
                ActivePermissionProfile = activePermissionProfile,
                ApprovalPolicy = policy,
                ApprovalsReviewer = reviewer,
                SandboxMode = sandboxMode,
            },
            hasSandbox ? sandbox.Clone() : null,
            malformedProfile,
            workspaceRoot);
    }

    private static string CanonicalizeJson(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonicalJson(writer, value);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJson(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in value.EnumerateArray())
                {
                    WriteCanonicalJson(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out long integer))
                {
                    writer.WriteNumberValue(integer);
                }
                else if (value.TryGetDecimal(out decimal decimalValue))
                {
                    writer.WriteNumberValue(decimalValue);
                }
                else
                {
                    writer.WriteNumberValue(value.GetDouble());
                }

                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidOperationException("A validated sandbox value contained unsupported JSON.");
        }
    }

    private static string? ReadSandboxPolicyDetails(JsonElement sandbox, string? mode)
    {
        if (mode == "dangerFullAccess")
        {
            return null;
        }

        if (mode == "externalSandbox")
        {
            return $"networkAccess={GetString(sandbox, "networkAccess")}";
        }

        var details = new List<string>();
        foreach (string name in new[] { "networkAccess", "excludeSlashTmp", "excludeTmpdirEnvVar" })
        {
            if (sandbox.TryGetProperty(name, out JsonElement value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                details.Add($"{name}={value.GetBoolean().ToString().ToLowerInvariant()}");
            }
        }

        return string.Join(", ", details);
    }

    private static bool IsCompleteSandboxPolicy(JsonElement sandbox, string? mode)
    {
        static bool HasBoolean(JsonElement value, string name)
            => value.TryGetProperty(name, out JsonElement property)
                && property.ValueKind is JsonValueKind.True or JsonValueKind.False;

        return mode switch
        {
            "dangerFullAccess" => true,
            "readOnly" => HasBoolean(sandbox, "networkAccess"),
            "externalSandbox" => GetString(sandbox, "networkAccess") is "restricted" or "enabled",
            "workspaceWrite" => HasBoolean(sandbox, "networkAccess")
                && HasBoolean(sandbox, "excludeSlashTmp")
                && HasBoolean(sandbox, "excludeTmpdirEnvVar")
                && sandbox.TryGetProperty("writableRoots", out JsonElement roots)
                && roots.ValueKind == JsonValueKind.Array,
            _ => false,
        };
    }

    private static (string? Policy, string? Details) ReadApprovalPolicy(JsonElement value)
    {
        if (!value.TryGetProperty("approvalPolicy", out JsonElement policy))
        {
            return (null, null);
        }

        if (policy.ValueKind == JsonValueKind.String)
        {
            return (NormalizeWireIdentifier(policy.GetString()), null);
        }

        if (policy.ValueKind != JsonValueKind.Object
            || !policy.TryGetProperty("granular", out JsonElement granular)
            || granular.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        string[] required = ["mcp_elicitations", "rules", "sandbox_approval"];
        string[] optional = ["request_permissions", "skill_approval"];
        var values = new List<string>();
        foreach (string name in required.Concat(optional))
        {
            bool exists = granular.TryGetProperty(name, out JsonElement setting);
            if ((!exists && required.Contains(name, StringComparer.Ordinal))
                || (exists && setting.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                return (null, null);
            }

            values.Add($"{name}={(exists && setting.GetBoolean() ? "true" : "false")}");
        }

        return ("granular", string.Join(", ", values));
    }

    private static string? ReadServerPermissionPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl))
        {
            return null;
        }

        // Paths belong to the server, which can use either Unix or Windows syntax.
        bool absolute = path.StartsWith('/')
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':'
                && path[2] is '/' or '\\');
        return absolute ? path : null;
    }

    private bool ReadPermissionProfiles(
        JsonElement result,
        List<PermissionProfileInfo> profiles,
        HashSet<string> seenIds)
    {
        if (!result.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement profile in data.EnumerateArray())
        {
            if (profiles.Count >= MaxPermissionProfiles)
            {
                return true;
            }

            if (profile.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? id = NormalizePermissionProfileId(GetString(profile, "id"));
            if (id is null || !seenIds.Add(id))
            {
                continue;
            }

            profiles.Add(new PermissionProfileInfo
            {
                Id = id,
                Description = SanitizePermissionProfileDescription(GetString(profile, "description")),
                Allowed = GetBool(profile, "allowed") == true,
            });
        }

        return false;
    }

    private string? SanitizePermissionProfileDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string redacted = redactor.Redact(value);
        string sanitized = new(redacted.Where(character => !char.IsControl(character)).Take(512).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized.Trim();
    }

    private static string? NormalizePermissionProfileId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= MaxPermissionProfileIdLength
            && trimmed.All(character => !char.IsControl(character))
                ? trimmed
                : null;
    }

    private static string? NormalizeEffectiveIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= 128 && trimmed.All(character => !char.IsControl(character))
            ? trimmed
            : null;
    }

    private static string? NormalizeCursor(string? value)
        => !string.IsNullOrEmpty(value)
            && value.Length <= 512
            && value.All(character => !char.IsControl(character))
                ? value
                : null;

    private static void ValidateTurnApprovalOverrides(StartTurnRequest request)
    {
        if (request.Permissions is not null)
        {
            if (request.ApprovalPolicy is not null
                || request.ApprovalsReviewer is not null
                || request.SandboxMode is not null)
            {
                throw new ArgumentException(
                    "A permissions profile cannot be combined with approval, reviewer, or sandbox overrides.",
                    nameof(request));
            }

            string? normalizedProfile = NormalizePermissionProfileId(request.Permissions);
            if (!string.Equals(normalizedProfile, request.Permissions, StringComparison.Ordinal))
            {
                throw new ArgumentException("The permissions profile id is invalid.", nameof(request));
            }
        }

        if (request.ApprovalPolicy is not null
            && request.ApprovalPolicy is not ("untrusted" or "on-request" or "never"))
        {
            throw new ArgumentException("The approval policy override is invalid.", nameof(request));
        }

        if (request.ApprovalsReviewer is not null
            && request.ApprovalsReviewer is not ("user" or "auto_review"))
        {
            throw new ArgumentException("The approvals reviewer override is invalid.", nameof(request));
        }

        if (request.SandboxMode is not null
            && request.SandboxMode is not ("readOnly" or "workspaceWrite" or "dangerFullAccess"))
        {
            throw new ArgumentException("The sandbox override is invalid.", nameof(request));
        }
    }

    private ListModelsResult ReadModelsResult(JsonElement result)
    {
        var models = new List<ModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var modelInfoById = new Dictionary<string, ModelInfo>(StringComparer.Ordinal);
        string? defaultModel = null;
        ModelInfo? defaultModelInfo = null;

        // The codex app-server model/list response uses "data".
        if (result.TryGetProperty("data", out JsonElement modelArray)
            && modelArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement model in modelArray.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // The "model" field carries the slug used for turn/start.
                string? id = NormalizeModelId(GetString(model, "model"));
                if (id is null)
                {
                    continue;
                }

                // Capture the catalog default even when it is hidden, so the picker can still offer it.
                if (defaultModel is null && GetBool(model, "isDefault") == true)
                {
                    defaultModel = id;
                }

                ModelInfo modelInfo = ReadModelInfo(model, id);
                modelInfoById.TryAdd(id, modelInfo);
                if (GetBool(model, "isDefault") == true)
                {
                    defaultModelInfo = modelInfo;
                }

                if (GetBool(model, "hidden") == true)
                {
                    continue;
                }

                if (!seen.Add(id))
                {
                    continue;
                }

                models.Add(modelInfo);
            }
        }

        // Fall back to a top-level "defaultModel" key when no entry was flagged as default.
        if (defaultModel is null)
        {
            string? topLevelDefault = NormalizeModelId(GetString(result, "defaultModel"));
            if (topLevelDefault is not null && modelInfoById.TryGetValue(topLevelDefault, out ModelInfo? modelInfo))
            {
                defaultModel = topLevelDefault;
                defaultModelInfo = modelInfo;
            }
        }

        WorkerDiagnostics.Write(
            $"app-server model list parsed; count={models.Count} default={redactor.Redact(defaultModel ?? "(none)")}");

        return new ListModelsResult
        {
            Models = models,
            DefaultModel = defaultModel,
            DefaultModelInfo = defaultModelInfo,
        };
    }

    private ModelInfo ReadModelInfo(JsonElement model, string id)
    {
        string? displayName = GetString(model, "displayName");
        return new ModelInfo
        {
            Id = id,
            DisplayName = displayName is null ? null : redactor.Redact(displayName),
            IsDefault = GetBool(model, "isDefault") == true,
            IsHidden = GetBool(model, "hidden") == true,
            InputModalities = ReadModelStringValues(model, "inputModalities", ["text", "image"]),
            AvailableAccessPrograms = ReadModelAccessPrograms(model),
            DefaultReasoningEffort = NormalizeWireIdentifier(GetString(model, "defaultReasoningEffort")),
            SupportedReasoningEfforts = ReadReasoningEfforts(model),
            DefaultServiceTier = NormalizeWireIdentifier(GetString(model, "defaultServiceTier")),
            ServiceTiers = ReadServiceTiers(model),
        };
    }

    private IReadOnlyList<ReasoningEffortInfo> ReadReasoningEfforts(JsonElement model)
    {
        if (!model.TryGetProperty("supportedReasoningEfforts", out JsonElement efforts)
            || efforts.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ReasoningEffortInfo>();
        }

        var result = new List<ReasoningEffortInfo>();
        foreach (JsonElement effort in efforts.EnumerateArray())
        {
            string? id = NormalizeWireIdentifier(GetString(effort, "reasoningEffort"));
            if (id is null)
            {
                continue;
            }

            result.Add(new ReasoningEffortInfo
            {
                Id = id,
                Description = redactor.Redact(GetString(effort, "description")),
            });
        }

        return result;
    }

    private IReadOnlyList<ServiceTierInfo> ReadServiceTiers(JsonElement model)
    {
        if (!model.TryGetProperty("serviceTiers", out JsonElement serviceTiers)
            || serviceTiers.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ServiceTierInfo>();
        }

        var result = new List<ServiceTierInfo>();
        foreach (JsonElement serviceTier in serviceTiers.EnumerateArray())
        {
            string? id = NormalizeWireIdentifier(GetString(serviceTier, "id"));
            if (id is null)
            {
                continue;
            }

            result.Add(new ServiceTierInfo
            {
                Id = id,
                Name = redactor.Redact(GetString(serviceTier, "name")),
                Description = redactor.Redact(GetString(serviceTier, "description")),
            });
        }

        return result;
    }

    private ThreadGoalInfo? ReadOptionalGoal(JsonElement result)
        => result.TryGetProperty("goal", out JsonElement goal)
        && goal.ValueKind == JsonValueKind.Object
            ? ReadGoal(goal)
            : null;

    private ThreadGoalInfo ReadGoal(JsonElement goal) => new()
    {
        ThreadId = GetString(goal, "threadId") ?? string.Empty,
        Objective = redactor.Redact(GetString(goal, "objective")) ?? string.Empty,
        Status = FromWireGoalStatus(GetString(goal, "status")),
        TokenBudget = GetInt64(goal, "tokenBudget"),
        TokensUsed = GetInt64(goal, "tokensUsed") ?? 0,
        TimeUsedSeconds = GetInt64(goal, "timeUsedSeconds") ?? 0,
        CreatedAt = GetInt64(goal, "createdAt") ?? 0,
        UpdatedAt = GetInt64(goal, "updatedAt") ?? 0,
    };

    // SkillsListResponse.data is SkillsListEntry[] (one entry per requested cwd). skills/list is
    // always called with cwds: [] in v1, so the app-server returns exactly one entry, but this
    // still walks the array defensively: the Fake app-server's unmatched-method fallback (`_ =>
    // new { }`) has no "data" property at all, and a naive result.GetProperty("data") would throw
    // KeyNotFoundException when that Fake response is used.
    private ListSkillsResult ReadSkills(JsonElement result)
    {
        var skills = new List<SkillInfo>();
        var errors = new List<SkillLoadError>();
        bool truncated = false;

        if (result.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in data.EnumerateArray())
            {
                if (skills.Count >= MaxSkills && errors.Count >= MaxSkillErrors)
                {
                    // Both caps were already reached by an earlier entry. skills/list is
                    // untrusted and unbounded, so stop enumerating remaining server-supplied
                    // entries entirely rather than paying per-entry sanitization and
                    // property-lookup cost on data that would be dropped anyway.
                    truncated = true;
                    break;
                }

                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // cwd is a filesystem path, not prose; cap it like path fields (MaxSkillPathLength)
                // rather than the shorter MaxSkillTextLength used for descriptions and messages,
                // or a long-but-valid working directory would be truncated to null.
                string? cwd = SanitizeSkillText(GetString(entry, "cwd"), MaxSkillPathLength);

                if (entry.TryGetProperty("errors", out JsonElement errorArray)
                    && errorArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement error in errorArray.EnumerateArray())
                    {
                        if (error.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (errors.Count >= MaxSkillErrors)
                        {
                            truncated = true;
                            break;
                        }

                        string? message = SanitizeSkillText(GetString(error, "message"));
                        if (message is null)
                        {
                            continue;
                        }

                        errors.Add(new SkillLoadError
                        {
                            Cwd = cwd,
                            // Same opaque-identifier validation as SkillInfo.Path (NormalizeSkillPath).
                            Path = NormalizeSkillPath(GetString(error, "path")),
                            Message = message,
                        });
                    }
                }

                if (entry.TryGetProperty("skills", out JsonElement skillArray)
                    && skillArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement skill in skillArray.EnumerateArray())
                    {
                        if (skill.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (skills.Count >= MaxSkills)
                        {
                            truncated = true;
                            break;
                        }

                        SkillInfo? info = ReadSkill(skill, cwd);
                        if (info is not null)
                        {
                            skills.Add(info);
                        }
                    }
                }
            }
        }

        return new ListSkillsResult
        {
            Skills = skills,
            Errors = errors,
            IsTruncated = truncated,
        };
    }

    private SkillInfo? ReadSkill(JsonElement skill, string? cwd)
    {
        // name/path/scope/enabled/description are all required by SkillMetadata
        // (schemas/v2/SkillsListResponse.json). A response missing any of them is treated as
        // malformed for that entry and the skill is dropped rather than surfaced half-populated.
        string? name = NormalizeSkillName(GetString(skill, "name"));
        string? path = NormalizeSkillPath(GetString(skill, "path"));
        string? scope = NormalizeWireIdentifier(GetString(skill, "scope"));
        bool? enabled = GetBool(skill, "enabled");
        string? rawDescription = GetString(skill, "description");
        if (name is null || path is null || scope is null || enabled is null || rawDescription is null)
        {
            return null;
        }

        string? shortDescription = SanitizeSkillText(GetString(skill, "shortDescription"));
        string? displayName = null;
        if (skill.TryGetProperty("interface", out JsonElement skillInterface)
            && skillInterface.ValueKind == JsonValueKind.Object)
        {
            displayName = SanitizeSkillText(GetString(skillInterface, "displayName"));
            shortDescription ??= SanitizeSkillText(GetString(skillInterface, "shortDescription"));
        }

        string? brandColor = null;
        string? defaultPrompt = null;
        bool hasIconSmall = false;
        var dependencies = new List<SkillToolDependencyInfo>();
        if (skill.TryGetProperty("interface", out skillInterface)
            && skillInterface.ValueKind == JsonValueKind.Object)
        {
            string? candidateColor = GetString(skillInterface, "brandColor");
            if (candidateColor is not null
                && candidateColor.Length == 7
                && candidateColor[0] == '#'
                && candidateColor.Skip(1).All(c => Uri.IsHexDigit(c)))
            {
                brandColor = candidateColor.ToUpperInvariant();
            }

            defaultPrompt = SanitizeSkillText(
                GetString(skillInterface, "defaultPrompt"),
                MaxSkillDefaultPromptLength);
            hasIconSmall = skillInterface.TryGetProperty("iconSmall", out JsonElement icon)
                && icon.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(icon.GetString());
        }

        if (skill.TryGetProperty("dependencies", out JsonElement dependenciesElement)
            && dependenciesElement.ValueKind == JsonValueKind.Object
            && dependenciesElement.TryGetProperty("tools", out JsonElement tools)
            && tools.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tool in tools.EnumerateArray().Take(MaxSkillDependencyCount))
            {
                if (tool.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? type = SanitizeSkillText(GetString(tool, "type"), MaxSkillDependencyTypeLength);
                string? value = SanitizeSkillText(GetString(tool, "value"), MaxSkillDependencyValueLength);
                if (type is null || value is null)
                {
                    continue;
                }

                dependencies.Add(new SkillToolDependencyInfo
                {
                    Type = type,
                    Value = value,
                    Description = SanitizeSkillText(GetString(tool, "description"), MaxSkillDependencyDescriptionLength),
                });
            }
        }

        return new SkillInfo
        {
            Name = name,
            Description = SanitizeSkillText(rawDescription) ?? string.Empty,
            ShortDescription = shortDescription,
            DisplayName = displayName,
            Scope = scope,
            Path = path,
            Enabled = enabled.Value,
            Cwd = cwd,
            BrandColor = brandColor,
            DefaultPrompt = defaultPrompt,
            HasIconSmall = hasIconSmall,
            ToolDependencies = dependencies,
        };
    }

    private string? SanitizeSkillText(string? value, int maxLength = MaxSkillTextLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        string redacted = redactor.Redact(value);
        string sanitized = new(redacted.Where(character => !char.IsControl(character)).Take(maxLength).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized.Trim();
    }

    private static string? NormalizeSkillName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Unlike NormalizeWireIdentifier, this does not restrict to [A-Za-z0-9_-]: real skill
        // names may legitimately contain other characters (spaces, dots, etc.), and applying that
        // narrower charset here would silently drop otherwise-valid skills.
        string trimmed = value.Trim();
        return trimmed.Length <= MaxSkillNameLength && trimmed.All(character => !char.IsControl(character))
            ? trimmed
            : null;
    }

    private static string? NormalizeSkillPath(string? value)
    {
        if (string.IsNullOrEmpty(value)
            || value.Length > MaxSkillPathLength
            || value.Any(char.IsControl))
        {
            return null;
        }

        // 0.162.1 types this as LegacyAppPathString, which need not be an absolute host path. The
        // value is only an app-server catalog identifier: it is echoed back unchanged in skill turn
        // input and compared ordinally, and the extension never opens it as a local file.
        return value;
    }

    private const int MaxMcpToolsErrorLength = 512;
    private const int MaximumMcpAuthStatuses = 1024;
    private static readonly TimeSpan McpStartupRuntimeStatusLifetime = TimeSpan.FromMinutes(2);

    // toolListMeta is opaque server metadata and is deliberately never read.
    internal IReadOnlyList<McpServerStatusInfo> ReadMcpServers(JsonElement result, bool environmentIdentityEnabled = false)
        => ReadMcpServers(result, environmentIdentityEnabled, null, null, null, null);

    private IReadOnlyList<McpServerStatusInfo> ReadMcpServers(
        JsonElement result,
        bool environmentIdentityEnabled,
        ConnectionContext? context,
        string? threadId,
        McpStatusReadOrder.Query? query,
        HashSet<McpRegistrationKey>? observedStatuses,
        bool isPartial = false)
    {
        if (!result.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<McpServerStatusInfo>();
        }

        var servers = new List<McpServerStatusInfo>();
        foreach (JsonElement server in data.EnumerateArray())
        {
            if (server.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var tools = new List<string>();
            if (server.TryGetProperty("tools", out JsonElement toolMap)
                && toolMap.ValueKind == JsonValueKind.Object)
            {
                tools.AddRange(toolMap.EnumerateObject().Select(tool => redactor.Redact(tool.Name)));
            }

            string rawName = GetString(server, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawName) || !IsValidOptionalMcpIdentityComponent(rawName))
            {
                continue;
            }

            string? displayName = null;
            if (server.TryGetProperty("serverInfo", out JsonElement serverInfo)
                && serverInfo.ValueKind == JsonValueKind.Object)
            {
                displayName = GetString(serverInfo, "title") ?? GetString(serverInfo, "name");
            }

            string? environmentId = null;
            bool hasEnvironmentIdValue = server.TryGetProperty("environmentId", out JsonElement environmentIdValue)
                && environmentIdValue.ValueKind != JsonValueKind.Null;
            bool hasRegistrationIdentity = environmentIdentityEnabled && TryReadMcpEnvironmentId(server, out environmentId);
            if (environmentIdentityEnabled && hasEnvironmentIdValue && !TryReadMcpEnvironmentId(server, out _))
            {
                continue;
            }

            string authStatus = NormalizeWireIdentifier(GetString(server, "authStatus")) ?? string.Empty;
            bool inventorySuperseded = false;
            bool hasRuntimeStatus = server.TryGetProperty("runtimeStatus", out JsonElement wireRuntimeStatus)
                && wireRuntimeStatus.ValueKind == JsonValueKind.String;
            McpRuntimeStatus runtimeStatus = ReadMcpRuntimeStatus(server);
            bool runtimeStatusConfirmed = hasRuntimeStatus && runtimeStatus != McpRuntimeStatus.Unknown;
            long? startupDurationMs = GetInt64(server, "durationMs") is long reportedDuration && reportedDuration >= 0
                ? reportedDuration
                : null;
            if (isPartial && context is not null && query is not null)
            {
                McpRegistrationKey key = GetMcpRegistrationKey(rawName, threadId, hasRegistrationIdentity, environmentId);
                lock (context.McpOAuthCompletionLock)
                {
                    authStatus = string.Empty;
                    runtimeStatusConfirmed = false;
                    if (!context.McpStatusOrder.IsCurrent(query, key)
                        || context.McpOAuthOperationsByServer.ContainsKey(key))
                    {
                        inventorySuperseded = true;
                        tools.Clear();
                        runtimeStatus = McpRuntimeStatus.Unknown;
                        startupDurationMs = null;
                        // A newer startup notification can replace an older page. Other
                        // superseded reads or login operations leave the status unknown.
                        if (!context.McpOAuthOperationsByServer.ContainsKey(key)
                            && TryGetPartialMcpStartupObservation(context, query, key, out McpStartupRuntimeStatusSnapshot snapshot)
                            && snapshot.Revision > query.Revision
                            && snapshot.Status is McpRuntimeStatus status)
                        {
                            runtimeStatus = status;
                            startupDurationMs = snapshot.DurationMs;
                        }
                    }
                }
            }

            if (!isPartial && context is not null
                && TryResolveMcpRegistrationKey(
                    context,
                    rawName,
                    threadId,
                    hasRegistrationIdentity,
                    hasRegistrationIdentity ? environmentId : null,
                    out McpRegistrationKey registrationKey))
            {
                lock (context.McpOAuthCompletionLock)
                {
                    bool matches = query?.Matches(registrationKey) ?? true;
                    bool canApply = matches && (query is null || context.McpStatusOrder.TryApply(
                        query, registrationKey, hasRuntimeStatus ? runtimeStatus : null, startupDurationMs));
                    if (!canApply && matches)
                    {
                        // A superseded inventory cannot confirm authentication or details.
                        // While login is active, a newer uncorrelated ready notification
                        // cannot confirm that login either.
                        inventorySuperseded = true;
                        authStatus = string.Empty;
                        tools.Clear();
                        if (context.McpOAuthOperationsByServer.ContainsKey(registrationKey))
                        {
                            runtimeStatus = McpRuntimeStatus.Unknown;
                            runtimeStatusConfirmed = false;
                            startupDurationMs = null;
                        }
                        else
                        {
                            (McpRuntimeStatus? latest, long? duration) = context.McpStatusOrder.Latest(registrationKey);
                            runtimeStatus = latest ?? McpRuntimeStatus.Unknown;
                            runtimeStatusConfirmed = latest is not null and not McpRuntimeStatus.Unknown;
                            startupDurationMs = duration;
                        }
                    }
                    else if (canApply)
                    {
                        if (hasRuntimeStatus)
                        {
                            if (runtimeStatus != McpRuntimeStatus.Unknown)
                            {
                                observedStatuses?.Add(registrationKey);
                            }
                            UpdateMcpAuthFromInventory(context, registrationKey, runtimeStatus, query?.Revision);
                        }
                    }

                    if (canApply && TryGetMcpStartupRuntimeStatus(context, registrationKey, out McpStartupRuntimeStatusSnapshot snapshot))
                    {
                        if (!hasRuntimeStatus && snapshot.Status is McpRuntimeStatus startupStatus)
                        {
                            runtimeStatus = startupStatus;
                            runtimeStatusConfirmed = startupStatus != McpRuntimeStatus.Unknown;
                        }
                        startupDurationMs = snapshot.DurationMs ?? startupDurationMs;
                        if (hasRuntimeStatus)
                        {
                            if (startupDurationMs is not null && GetInt64(server, "durationMs") is null)
                            {
                                // Inventory runtimeStatus is authoritative, but 0.174 does not
                                // return durationMs. Keep only the bounded notification duration
                                // so later inventory reads do not lose the measured startup time.
                                context.McpStartupRuntimeStatuses[registrationKey] = snapshot with { Status = null };
                            }
                            else
                            {
                                context.McpStartupRuntimeStatuses.TryRemove(registrationKey, out _);
                            }
                        }
                    }

                    if (canApply && threadId is null && !hasRuntimeStatus && authStatus is "notLoggedIn" or "oAuth")
                    {
                        observedStatuses?.Add(registrationKey);
                    }

                    // Threadless inventory can omit runtimeStatus. An OAuth credential
                    // appearing after a not-logged-in reservation confirms the sign-in
                    // without starting a lazy server.
                    if (canApply && query is not null && threadId is null && !hasRuntimeStatus && !runtimeStatusConfirmed
                        && string.Equals(authStatus, "oAuth", StringComparison.Ordinal)
                        && context.McpOAuthOperationsByServer.TryGetValue(registrationKey, out string? operationId)
                        && context.McpOAuthOperations.TryGetValue(operationId, out McpOAuthOperation? operation)
                        && operation.Dispatched && operation.CanConfirmThreadlessCredentialChange
                        && query.Revision > operation.DispatchRevision
                        && ReleaseMcpOAuthOperationLocked(context, operation))
                    {
                        SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.Authenticated,
                            "OAuth credentials are available. The server connection will be checked when it starts.");
                        _ = Task.Run(() => PublishMcpOAuthStatusAsync(context), CancellationToken.None);
                    }
                }
            }

            servers.Add(new McpServerStatusInfo
            {
                Name = environmentIdentityEnabled ? rawName : redactor.Redact(rawName),
                HasRegistrationIdentity = hasRegistrationIdentity,
                EnvironmentId = hasRegistrationIdentity ? environmentId : null,
                DisplayEnvironmentId = hasRegistrationIdentity && environmentId is not null ? redactor.Redact(environmentId) : null,
                DisplayName = redactor.Redact(inventorySuperseded ? rawName : displayName ?? rawName),
                DisplayServerName = redactor.Redact(rawName),
                CanInsertServerName = !isPartial && string.Equals(rawName, rawName.Trim(), StringComparison.Ordinal)
                    && string.Equals(rawName, redactor.Redact(rawName), StringComparison.Ordinal),
                IsRuntimeStatusConfirmed = runtimeStatusConfirmed,
                AuthStatus = authStatus,
                ToolNames = tools,
                ResourceCount = inventorySuperseded ? 0 : GetArrayLength(server, "resources"),
                ResourceTemplateCount = inventorySuperseded ? 0 : GetArrayLength(server, "resourceTemplates"),
                HttpOrigin = inventorySuperseded ? null : ReadHttpOrigin(server),
                ServerCapabilities = inventorySuperseded ? [] : ReadMcpServerCapabilities(server),
                HasInventoryDetails = !inventorySuperseded,
                HasRuntimeDetails = !inventorySuperseded || isPartial,
                RuntimeStatus = runtimeStatus,
                ToolCount = tools.Count,
                StartupDurationMs = startupDurationMs,
                ToolsError = inventorySuperseded ? null : ReadMcpToolsError(server),
            });
        }

        return servers;
    }

    private void UpdateMcpAuthFromInventory(
        ConnectionContext context, McpRegistrationKey key, McpRuntimeStatus runtime, long? queryRevision)
    {
        InteractionAuthState? state = runtime switch
        {
            McpRuntimeStatus.Connected => InteractionAuthState.Authenticated,
            McpRuntimeStatus.AuthenticationRequired => InteractionAuthState.ReauthenticationRequired,
            McpRuntimeStatus.Starting => InteractionAuthState.Checking,
            McpRuntimeStatus.Failed or McpRuntimeStatus.Cancelled => InteractionAuthState.Failed,
            _ => null,
        };
        if (state is null)
        {
            return;
        }

        context.McpAuthStatuses.TryGetValue(key, out McpServerAuthStatus? previousStatus);
        if (runtime == McpRuntimeStatus.Connected
            && queryRevision is long revision
            && context.McpOAuthOperationsByServer.TryGetValue(key, out string? operationId)
            && context.McpOAuthOperations.TryGetValue(operationId, out McpOAuthOperation? operation)
            && operation.Dispatched && revision > operation.DispatchRevision)
        {
            ReleaseMcpOAuthOperationLocked(context, operation);
        }

        bool hasActiveOperation = context.McpOAuthOperationsByServer.ContainsKey(key);
        if (hasActiveOperation && previousStatus is not null)
        {
            // An inventory read can describe the state before the local login
            // completes. Keep the live wait and its action until a definitive result.
            return;
        }

        TryStoreMcpAuthStatus(context, key, new McpServerAuthStatus
        {
            ServerName = key.ServerName,
            DisplayServerName = redactor.Redact(key.ServerName) ?? string.Empty,
            HasRegistrationIdentity = key.HasRegistrationIdentity,
            EnvironmentId = key.EnvironmentId,
            DisplayEnvironmentId = key.EnvironmentId is null ? null : redactor.Redact(key.EnvironmentId),
            ThreadId = key.ThreadId,
            State = state.Value,
            Message = state.Value == InteractionAuthState.ReauthenticationRequired
                ? LocalizedStrings.Get("Diagnostics.McpStartup.ReauthenticationRequired")
                : null,
            OriginDisplay = hasActiveOperation ? previousStatus?.OriginDisplay : null,
            OpenAuthorizationActionId = hasActiveOperation ? previousStatus?.OpenAuthorizationActionId : null,
        });
    }

    private static bool TryReadMcpEnvironmentId(JsonElement server, out string? environmentId)
    {
        environmentId = null;
        if (!server.TryGetProperty("environmentId", out JsonElement value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string candidate = value.GetString() ?? string.Empty;
        if (!IsValidOptionalMcpIdentityComponent(candidate))
        {
            return false;
        }

        environmentId = candidate;
        return true;
    }

    private static bool IsValidOptionalMcpIdentityComponent(string? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value.Length > 256 || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            if (char.IsControl(character)
                || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMcpEnvironmentIdentityEnabled(ConnectionContext context)
        => context.FeatureTier >= CodexFeatureTier.Tier171;

    private static McpRuntimeStatus ReadMcpRuntimeStatus(JsonElement server)
    {
        if (!server.TryGetProperty("runtimeStatus", out _))
        {
            return McpRuntimeStatus.NotStarted;
        }

        return GetString(server, "runtimeStatus") switch
        {
            "notStarted" => McpRuntimeStatus.NotStarted,
            "starting" => McpRuntimeStatus.Starting,
            "connected" => McpRuntimeStatus.Connected,
            "authenticationRequired" => McpRuntimeStatus.AuthenticationRequired,
            "failed" => McpRuntimeStatus.Failed,
            "cancelled" => McpRuntimeStatus.Cancelled,
            "disabled" => McpRuntimeStatus.Disabled,
            _ => McpRuntimeStatus.Unknown,
        };
    }

    private bool TryGetMcpStartupRuntimeStatus(
        ConnectionContext context,
        McpRegistrationKey registrationKey,
        out McpStartupRuntimeStatusSnapshot snapshot)
    {
        snapshot = default;
        if (!context.McpStartupRuntimeStatuses.TryGetValue(registrationKey, out snapshot))
        {
            return false;
        }

        if (timeProvider.GetUtcNow() - snapshot.UpdatedAt > McpStartupRuntimeStatusLifetime)
        {
            snapshot = new McpStartupRuntimeStatusSnapshot(McpRuntimeStatus.Unknown, timeProvider.GetUtcNow(), null);
            context.McpStartupRuntimeStatuses[registrationKey] = snapshot;
            return true;
        }

        return true;
    }

    private string? ReadMcpToolsError(JsonElement server)
    {
        string? error = GetString(server, "toolsError");
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        string singleLine = new(error.Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        string bounded = singleLine.Length > MaxMcpToolsErrorLength
            ? singleLine[..MaxMcpToolsErrorLength] + "..."
            : singleLine;
        return redactor.Redact(bounded.Trim());
    }

    private string? ReadHttpOrigin(JsonElement server)
    {
        string? rawOrigin = GetBoundedString(server, "httpOrigin", 1024);
        if (rawOrigin is null
            || !Uri.TryCreate(rawOrigin, UriKind.Absolute, out Uri? origin)
            || origin.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(origin.UserInfo)
            || origin.AbsolutePath != "/"
            || !string.IsNullOrEmpty(origin.Query)
            || !string.IsNullOrEmpty(origin.Fragment))
        {
            return null;
        }

        return redactor.Redact(origin.GetLeftPart(UriPartial.Authority));
    }

    private static string[] ReadMcpServerCapabilities(JsonElement server)
    {
        if (!server.TryGetProperty("serverCapabilities", out JsonElement capabilities)
            || capabilities.ValueKind != JsonValueKind.Object)
        {
            return Array.Empty<string>();
        }

        string[] allowed = ["tools", "resources", "prompts", "logging", "completions", "experimental"];
        return capabilities.EnumerateObject()
            .Where(property => allowed.Contains(property.Name, StringComparer.Ordinal)
                && property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.True)
            .Select(static property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private RateLimitsResult ReadRateLimitsResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return new RateLimitsResult { UsageUnavailable = true };
        }

        var byLimitId = new Dictionary<string, RateLimitInfo>(StringComparer.Ordinal);
        if (result.TryGetProperty("rateLimitsByLimitId", out JsonElement map)
            && map.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in map.EnumerateObject())
            {
                byLimitId[redactor.Redact(property.Name)] = ReadRateLimit(property.Value);
            }
        }

        return new RateLimitsResult
        {
            RateLimits = result.TryGetProperty("rateLimits", out JsonElement rateLimits)
                && rateLimits.ValueKind == JsonValueKind.Object
                    ? ReadRateLimit(rateLimits)
                    : null,
            RateLimitsByLimitId = byLimitId,
            UsageUnavailable = result.TryGetProperty("usageUnavailable", out JsonElement usageUnavailable)
                && usageUnavailable.ValueKind == JsonValueKind.True,
        };
    }

    private RateLimitInfo ReadRateLimit(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return new RateLimitInfo();
        }

        return new RateLimitInfo
        {
            LimitId = redactor.Redact(GetString(value, "limitId")),
            LimitName = redactor.Redact(GetString(value, "limitName")),
            PlanType = NormalizeWireIdentifier(GetString(value, "planType")),
            ReachedType = NormalizeWireIdentifier(GetString(value, "rateLimitReachedType")),
            Primary = ReadRateLimitWindow(value, "primary"),
            Secondary = ReadRateLimitWindow(value, "secondary"),
            Credits = ReadCredits(value),
            IndividualLimit = ReadIndividualRateLimit(value),
            SpendControlReached = GetBool(value, "spendControlReached"),
        };
    }

    private static IndividualRateLimitInfo? ReadIndividualRateLimit(JsonElement value)
    {
        if (!value.TryGetProperty("individualLimit", out JsonElement individualLimit)
            || individualLimit.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new IndividualRateLimitInfo
        {
            Unit = ReadExactValue(individualLimit, "unit"),
            Limit = ReadExactValue(individualLimit, "limit"),
            Used = ReadExactValue(individualLimit, "used"),
            RemainingPercent = GetInt32(individualLimit, "remainingPercent"),
            ResetsAt = GetInt64(individualLimit, "resetsAt"),
        };
    }

    private static string? ReadExactValue(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null,
        };
    }

    private static RateLimitWindowInfo? ReadRateLimitWindow(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out JsonElement window)
            || window.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new RateLimitWindowInfo
        {
            UsedPercent = GetInt32(window, "usedPercent"),
            ResetsAt = GetInt64(window, "resetsAt"),
            WindowDurationMinutes = GetInt64(window, "windowDurationMins"),
        };
    }

    private CreditsInfo? ReadCredits(JsonElement value)
    {
        if (!value.TryGetProperty("credits", out JsonElement credits)
            || credits.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new CreditsInfo
        {
            HasCredits = GetBool(credits, "hasCredits") == true,
            Unlimited = GetBool(credits, "unlimited") == true,
            Balance = redactor.Redact(GetString(credits, "balance")),
        };
    }

    private static string? NormalizeModelId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= 128 && !trimmed.AsSpan().ContainsAny(ControlCharacters)
            ? trimmed
            : null;
    }

    private static string? ReadEffectiveModelId(JsonElement value)
    {
        string? model = NormalizeModelId(
            GetString(value, "model")
            ?? GetString(value, "modelId")
            ?? GetString(value, "effectiveModelId"));
        if (model is not null)
        {
            return model;
        }

        JsonElement settings = value;
        if (value.TryGetProperty("thread", out JsonElement thread) && thread.ValueKind == JsonValueKind.Object)
        {
            model = NormalizeModelId(GetString(thread, "model") ?? GetString(thread, "modelId") ?? GetString(thread, "effectiveModelId"));
            if (model is not null)
            {
                return model;
            }

            settings = thread;
        }

        if ((settings.TryGetProperty("threadSettings", out JsonElement nested)
                || settings.TryGetProperty("settings", out nested))
            && nested.ValueKind == JsonValueKind.Object)
        {
            settings = nested;
        }

        return NormalizeModelId(GetString(settings, "model") ?? GetString(settings, "modelId"));
    }

    private IReadOnlyList<string> ReadStringArray(JsonElement value, string propertyName, int maximumCount)
    {
        if (!value.TryGetProperty(propertyName, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var values = new List<string>(Math.Min(array.GetArrayLength(), maximumCount));
        foreach (JsonElement item in array.EnumerateArray().Take(maximumCount))
        {
            string? text = GetBoundedString(item, MaxAttachmentIdentityBytes);
            if (text is not null && !values.Contains(text, StringComparer.Ordinal))
            {
                values.Add(redactor.Redact(text));
            }
        }

        return values;
    }

    private static SearchValues<char> CreateControlCharacterSearchValues()
    {
        // Unicode control characters are the C0 range, DEL, and the C1 range.
        Span<char> characters = stackalloc char[65];
        int index = 0;
        for (char value = '\u0000'; value <= '\u001F'; value++)
        {
            characters[index++] = value;
        }

        for (char value = '\u007F'; value <= '\u009F'; value++)
        {
            characters[index++] = value;
        }

        return SearchValues.Create(characters);
    }

    private static string? NormalizeWireIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= 128
            && !trimmed.AsSpan().ContainsAnyExcept(WireIdentifierCharacters)
                ? trimmed
                : null;
    }

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

    private static bool? GetBoolean(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? property.GetBoolean()
                : null;

    private static string? GetBoundedString(JsonElement element, string name, int maximumUtf8Bytes)
    {
        string? value = GetString(element, name);
        return !string.IsNullOrWhiteSpace(value)
            && Encoding.UTF8.GetByteCount(value) <= maximumUtf8Bytes
                ? value
                : null;
    }

    private static MessageFileEnvironment? ReadMessageFileEnvironment(JsonElement item)
    {
        if (!item.TryGetProperty("fileEnvironment", out JsonElement value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var snapshot = new MessageFileEnvironment { IsValid = false };
        if (value.ValueKind != JsonValueKind.Object)
        {
            return snapshot;
        }

        string? environmentId = null;
        if (value.TryGetProperty("environmentId", out JsonElement environmentIdValue)
            && environmentIdValue.ValueKind != JsonValueKind.Null)
        {
            if (environmentIdValue.ValueKind != JsonValueKind.String
                || GetBoundedString(environmentIdValue, MaxAttachmentIdentityBytes) is not { } parsedEnvironmentId)
            {
                return snapshot;
            }

            if (parsedEnvironmentId.Any(char.IsControl))
            {
                return snapshot;
            }

            environmentId = parsedEnvironmentId;
        }

        string? cwd = null;
        if (value.TryGetProperty("cwd", out JsonElement cwdValue)
            && cwdValue.ValueKind != JsonValueKind.Null)
        {
            if (cwdValue.ValueKind != JsonValueKind.String
                || GetBoundedString(cwdValue, MaxMessageFileEnvironmentPathBytes) is not { } parsedCwd
                || !ServerPath.TryCreate(parsedCwd, out ServerPath normalizedCwd))
            {
                return snapshot;
            }

            cwd = normalizedCwd.Value;
        }

        var workspaceRoots = new List<ServerPath>();
        if (!value.TryGetProperty("workspaceRoots", out JsonElement rootsValue)
            || rootsValue.ValueKind != JsonValueKind.Array
            || rootsValue.GetArrayLength() > MaxMessageFileEnvironmentRoots)
        {
            return snapshot;
        }

        foreach (JsonElement rootValue in rootsValue.EnumerateArray())
        {
            if (rootValue.ValueKind != JsonValueKind.String
                || GetBoundedString(rootValue, MaxMessageFileEnvironmentPathBytes) is not { } rootText
                || !ServerPath.TryCreate(rootText, out ServerPath normalizedRoot))
            {
                return snapshot;
            }

            workspaceRoots.Add(normalizedRoot);
        }

        snapshot.EnvironmentId = environmentId;
        snapshot.Cwd = cwd;
        snapshot.WorkspaceRoots = workspaceRoots
            .DistinctBy(static root => root.IdentityValue, StringComparer.Ordinal)
            .Select(static root => root.Value)
            .ToArray();
        snapshot.IsValid = true;
        return snapshot;
    }

    private static void ValidateHistoryId(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value)
            || Encoding.UTF8.GetByteCount(value) > MaxAttachmentIdentityBytes)
        {
            throw new ArgumentException("A non-empty history identifier within the byte limit is required.", parameterName);
        }
    }

    private static string ValidateCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor) || Encoding.UTF8.GetByteCount(cursor) > 4096)
        {
            throw new ArgumentException("The history cursor is invalid.", nameof(cursor));
        }

        return cursor;
    }

    private static object CreateItemAnchor(ThreadItemCursor cursor, string? turnId)
    {
        ValidateHistoryId(turnId ?? string.Empty, nameof(turnId));
        if (string.IsNullOrWhiteSpace(cursor.ItemId)
            || Encoding.UTF8.GetByteCount(cursor.ItemId) > MaxAttachmentIdentityBytes
            || !string.Equals(cursor.TurnId, turnId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The exclusive item anchor is invalid.", nameof(cursor));
        }

        return new { type = "item", itemId = cursor.ItemId };
    }

    private static JsonElement RequireArray(JsonElement result, string name)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.Array)
        {
            throw InvalidHistoryResponse();
        }

        return property;
    }

    private static string? ReadOptionalCursor(JsonElement result)
    {
        if (!result.TryGetProperty("nextCursor", out JsonElement cursor)
            || cursor.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (cursor.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(cursor.GetString())
            || Encoding.UTF8.GetByteCount(cursor.GetString()!) > 4096)
        {
            throw InvalidHistoryResponse();
        }

        return cursor.GetString();
    }

    private static AgentMessageDisplayDecision? ReadAgentMessageDisplayDecision(
        JsonElement item,
        CodexFeatureTier featureTier)
    {
        if (featureTier == CodexFeatureTier.Baseline)
        {
            return null;
        }

        if (!item.TryGetProperty("moderation", out JsonElement moderation))
        {
            return null;
        }

        if (moderation.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (moderation.ValueKind != JsonValueKind.Object
            || !moderation.TryGetProperty("moderated", out JsonElement moderated)
            || moderated.ValueKind != JsonValueKind.True && moderated.ValueKind != JsonValueKind.False)
        {
            return CreateSuppressedAgentMessageDecision();
        }

        if (moderated.ValueKind == JsonValueKind.False
            && (!moderation.TryGetProperty("display", out JsonElement unmoderatedDisplay)
                || unmoderatedDisplay.ValueKind == JsonValueKind.Null))
        {
            return null;
        }

        if (!moderation.TryGetProperty("display", out JsonElement display)
            || display.ValueKind != JsonValueKind.Object
            || !display.TryGetProperty("version", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int displayVersion)
            || displayVersion != 1
            || GetString(display, "mode") is not { } mode)
        {
            return CreateSuppressedAgentMessageDecision();
        }

        if (mode == "show"
            && IsValidTrustedContactsInstruction(display)
            && IsValidAnswerAnnotation(display))
        {
            if (display.TryGetProperty("trustedContacts", out JsonElement trustedContacts)
                && trustedContacts.GetString() == "check")
            {
                return CreateSuppressedAgentMessageDecision();
            }

            if (display.TryGetProperty("annotation", out JsonElement annotation)
                && annotation.ValueKind != JsonValueKind.Null)
            {
                return CreateSuppressedAgentMessageDecision();
            }

            return new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Show };
        }

        if (mode == "hide"
            && display.TryGetProperty("replacement", out JsonElement replacement)
            && replacement.ValueKind == JsonValueKind.Object
            && GetString(replacement, "kind") == "wellbeingPromptHelpline")
        {
            return new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Hide,
                DisplayText = "If you may be in immediate danger, contact your local emergency services now. You can also reach out to someone you trust. Find a crisis helpline in your country at https://findahelpline.com",
            };
        }

        if (mode == "block"
            && display.TryGetProperty("reason", out JsonElement reason)
            && IsValidBlockReason(reason))
        {
            return new AgentMessageDisplayDecision
            {
                Mode = AgentMessageDisplayMode.Block,
                DisplayText = "The answer was blocked by moderation.",
            };
        }

        return CreateSuppressedAgentMessageDecision();
    }

    private static bool IsValidTrustedContactsInstruction(JsonElement display)
        => display.TryGetProperty("trustedContacts", out JsonElement trustedContacts)
            && trustedContacts.ValueKind == JsonValueKind.String
            && trustedContacts.GetString() is "check" or "skip";

    private static string ProjectHistoryDisplayText(
        string? itemType,
        string historyText,
        AgentMessageDisplayDecision? decision)
    {
        if (itemType != "agentMessage")
        {
            return historyText;
        }

        return decision?.GetDisplayText(historyText) ?? historyText;
    }

    private static bool IsValidAnswerAnnotation(JsonElement display)
    {
        if (!display.TryGetProperty("annotation", out JsonElement annotation)
            || annotation.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        return annotation.ValueKind == JsonValueKind.Object
            && GetString(annotation, "kind") == "wellbeingHelpline"
            && GetString(annotation, "subject") is "answer" or "prompt";
    }

    private static bool IsValidBlockReason(JsonElement reason)
    {
        if (reason.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? kind = GetString(reason, "kind");
        if (kind == "protection")
        {
            return GetBoundedString(reason, "protectionType", 128) is not null;
        }

        if (kind != "cyber")
        {
            return false;
        }

        return !reason.TryGetProperty("trustedAccess", out JsonElement trustedAccess)
            || trustedAccess.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
    }

    private static AgentMessageDisplayDecision CreateSuppressedAgentMessageDecision()
        => new()
        {
            Mode = AgentMessageDisplayMode.Suppress,
            DisplayText = "This response was hidden because its display instructions could not be verified.",
        };

    private static string? ReadHistoryText(JsonElement item, string itemType)
    {
        if (itemType is not ("agentMessage" or "plan" or "reasoning" or "commandExecution" or "userMessage"))
        {
            return null;
        }

        var text = new StringBuilder();
        if (itemType is "agentMessage" or "plan" && GetString(item, "text") is { } agentText)
        {
            AppendBoundedHistoryText(text, agentText);
        }
        else if (itemType == "reasoning")
        {
            // The summary is the user-facing representation. The content field can
            // contain private reasoning and must not be exposed in restored history.
            AppendHistoryStringArray(text, item, "summary");
        }
        else if (itemType == "commandExecution")
        {
            if (GetString(item, "command") is { } command)
            {
                AppendBoundedHistoryText(text, command);
            }

            if (GetString(item, "aggregatedOutput") is { Length: > 0 } output)
            {
                if (text.Length > 0)
                {
                    AppendBoundedHistoryText(text, Environment.NewLine);
                }

                AppendBoundedHistoryText(text, output);
            }
        }
        else if (itemType == "userMessage"
            && item.TryGetProperty("content", out JsonElement content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement part in content.EnumerateArray().Take(512))
            {
                if (GetString(part, "type") is "text" or "inputText"
                    && GetString(part, "text") is { } userText)
                {
                    AppendBoundedHistoryText(text, userText);
                    if (Encoding.UTF8.GetByteCount(text.ToString()) >= MaxHistoryTextBytes)
                    {
                        break;
                    }
                }
            }
        }

        return text.ToString();
    }

    private static void AppendHistoryStringArray(StringBuilder target, JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out JsonElement values) || values.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement value in values.EnumerateArray().Take(512))
        {
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(value.GetString()))
            {
                continue;
            }

            if (target.Length > 0)
            {
                AppendBoundedHistoryText(target, Environment.NewLine);
            }

            AppendBoundedHistoryText(target, value.GetString()!);
            if (Encoding.UTF8.GetByteCount(target.ToString()) >= MaxHistoryTextBytes)
            {
                break;
            }
        }
    }

    private static void AppendBoundedHistoryText(StringBuilder target, string value)
    {
        int remaining = MaxHistoryTextBytes - Encoding.UTF8.GetByteCount(target.ToString());
        if (remaining > 0)
        {
            target.Append(ClipUtf8(value, remaining));
        }
    }

    private static ThreadAttachmentUpdatedEvent? ReadThreadAttachmentUpdated(JsonElement parameters)
    {
        string? threadId = GetBoundedString(parameters, "threadId", MaxAttachmentIdentityBytes);
        string? attachmentId = GetBoundedString(parameters, "attachmentId", MaxAttachmentIdentityBytes);
        string? attachmentType = GetBoundedString(parameters, "attachmentType", MaxAttachmentIdentityBytes);
        string? identityKey = GetBoundedString(parameters, "identityKey", MaxAttachmentIdentityBytes);
        string? operation = GetString(parameters, "operation");
        if (threadId is null || attachmentId is null || attachmentType is null || identityKey is null)
        {
            return null;
        }

        ThreadAttachmentOperation? parsedOperation = operation switch
        {
            "created" => ThreadAttachmentOperation.Created,
            "deleted" => ThreadAttachmentOperation.Deleted,
            _ => null,
        };
        return parsedOperation is null
            ? null
            : new ThreadAttachmentUpdatedEvent
            {
                ThreadId = threadId,
                AttachmentId = attachmentId,
                AttachmentType = attachmentType,
                IdentityKey = identityKey,
                Operation = parsedOperation.Value,
            };
    }

    private static InvalidDataException InvalidHistoryResponse()
        => new("The app-server returned an invalid history response.");

    private static bool? GetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && (property.ValueKind == JsonValueKind.True || property.ValueKind == JsonValueKind.False)
                ? property.GetBoolean()
                : null;

    private static long? GetInt64(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out long value)
                ? value
                : null;

    private static int? GetInt32(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out int value)
                ? value
                : null;

    private static int GetArrayLength(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.Array
                ? property.GetArrayLength()
                : 0;

    private static string ToWireDecision(ApprovalDecision decision) => decision switch
    {
        ApprovalDecision.Accept => "accept",
        ApprovalDecision.AcceptForSession => "acceptForSession",
        ApprovalDecision.Decline => "decline",
        ApprovalDecision.Cancel => "cancel",
        _ => string.Empty,
    };

    private static bool TryReadApprovalDecision(JsonElement response, out string? decision)
    {
        decision = response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("decision", out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        return decision is not null;
    }

    private static string ToWireGoalStatus(ThreadGoalStatus status) => status switch
    {
        ThreadGoalStatus.Active => "active",
        ThreadGoalStatus.Paused => "paused",
        ThreadGoalStatus.Blocked => "blocked",
        ThreadGoalStatus.UsageLimited => "usageLimited",
        ThreadGoalStatus.BudgetLimited => "budgetLimited",
        ThreadGoalStatus.Complete => "complete",
        _ => "active",
    };

    private static ThreadGoalStatus FromWireGoalStatus(string? status) => status switch
    {
        "paused" => ThreadGoalStatus.Paused,
        "blocked" => ThreadGoalStatus.Blocked,
        "usageLimited" => ThreadGoalStatus.UsageLimited,
        "budgetLimited" => ThreadGoalStatus.BudgetLimited,
        "complete" => ThreadGoalStatus.Complete,
        _ => ThreadGoalStatus.Active,
    };

    private static JsonElement ApprovalResponse(string decision)
        => JsonSerializer.SerializeToElement(new { decision });

    private static void ValidateApprovalParameters(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !HasString(parameters, "threadId")
            || !HasString(parameters, "turnId")
            || !HasString(parameters, "itemId"))
        {
            throw new JsonRpcRemoteException(-32602, "Approval request has invalid required fields.");
        }

        if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
        {
            if (!HasNumber(parameters, "startedAtMs"))
            {
                throw new JsonRpcRemoteException(-32602, "Approval request requires startedAtMs.");
            }

            if (IsHumanCommandRequest(method, parameters)
                && (!HasString(parameters, "command")
                    || string.IsNullOrWhiteSpace(GetString(parameters, "command"))))
            {
                throw new JsonRpcRemoteException(-32602, "Human-command approval requires a nonblank command.");
            }
        }
        else if (method == "item/permissions/requestApproval"
            && (!HasString(parameters, "cwd")
                || !HasObject(parameters, "permissions")
                || !HasNumber(parameters, "startedAtMs")))
        {
            throw new JsonRpcRemoteException(-32602, "Permission approval request has invalid required fields.");
        }
    }

    private static void ValidateUserInputParameters(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !HasString(parameters, "threadId")
            || !HasString(parameters, "turnId")
            || !HasString(parameters, "itemId")
            || !HasBoolean(parameters, "isBlocking")
            || !HasArray(parameters, "questions"))
        {
            throw new JsonRpcRemoteException(-32602, "User-input request has invalid required fields.");
        }

        foreach (JsonElement question in parameters.GetProperty("questions").EnumerateArray())
        {
            if (question.ValueKind != JsonValueKind.Object
                || !HasString(question, "id")
                || !HasString(question, "header")
                || !HasString(question, "question"))
            {
                throw new JsonRpcRemoteException(-32602, "User-input question has invalid required fields.");
            }

            if (question.TryGetProperty("options", out JsonElement options)
                && options.ValueKind != JsonValueKind.Null
                && options.ValueKind != JsonValueKind.Array)
            {
                throw new JsonRpcRemoteException(-32602, "User-input options must be an array or null.");
            }

            if (options.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement option in options.EnumerateArray())
                {
                    if (option.ValueKind != JsonValueKind.Object
                        || !HasString(option, "label")
                        || !HasString(option, "description"))
                    {
                        throw new JsonRpcRemoteException(-32602, "User-input option has invalid required fields.");
                    }
                }
            }
        }
    }

    private static bool HasString(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String;

    private static bool HasNumber(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.Number;

    private static bool HasBoolean(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property)
            && (property.ValueKind is JsonValueKind.True or JsonValueKind.False);

    private static bool HasObject(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.Object;

    private static bool HasArray(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.Array;

    private static bool IsApprovalRequestMethod(string method)
        => method is "item/commandExecution/requestApproval"
            or "item/fileChange/requestApproval"
            or "item/permissions/requestApproval";

    private static bool IsHumanCommandRequest(string method, JsonElement parameters)
        => method == "item/commandExecution/requestApproval"
            && string.Equals(GetString(parameters, "kind"), "humanCommand", StringComparison.Ordinal);

    private static bool HasUnshownHumanCommandPermissions(JsonElement parameters)
    {
        foreach (string name in new[] { "additionalPermissions", "proposedExecpolicyAmendment", "proposedNetworkPolicyAmendments" })
        {
            if (!parameters.TryGetProperty(name, out JsonElement value)
                || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            bool isEmpty = name == "additionalPermissions"
                ? value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any()
                : value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0;
            if (!isEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanReuseSessionApproval(JsonElement parameters)
    {
        if (!CommandApprovalClassification.Classify(parameters).AllowsSessionReuse)
        {
            return false;
        }

        foreach (string name in new[] { "additionalPermissions", "proposedExecpolicyAmendment", "proposedNetworkPolicyAmendments" })
        {
            if (parameters.TryGetProperty(name, out JsonElement value)
                && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 0))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanOfferPersistentApprovals(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("kind", out JsonElement kindValue)
            || kindValue.ValueKind == JsonValueKind.Null)
        {
            return parameters.ValueKind == JsonValueKind.Object;
        }

        if (kindValue.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return kindValue.GetString() is null or "command" or "writeStdin";
    }

    // The empty ToolRequestUserInputResponse used for cancel, timeout, and refused requests.
    // Submitted answers are serialized by ValidateAnswers as { answers: { <id>: { answers: [...] } } }.
    private static JsonElement EmptyUserInputResponse()
        => JsonSerializer.SerializeToElement(new { answers = new Dictionary<string, object>(StringComparer.Ordinal) });

    internal static ConversationEventKind MapNotificationKind(string method)
        => NotificationKinds.TryGetValue(method, out ConversationEventKind kind)
            ? kind
            : ConversationEventKind.Unknown;

    internal readonly record struct McpRegistrationKey(string ServerName, string? ThreadId, bool HasRegistrationIdentity, string? EnvironmentId);

    private readonly record struct McpLegacyDisplayNameKey(string DisplayName, string? ThreadId);

    private static readonly TimeSpan LegacyMcpDisplayNameLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumLegacyMcpDisplayNameKeys = 256;
    private const int MaximumLegacyMcpRawNamesPerDisplayName = 32;

    private sealed class McpOAuthOperation(
        string operationId,
        string serverName,
        string? threadId,
        bool hasRegistrationIdentity,
        string? environmentId,
        McpRegistrationKey registrationKey) : IDisposable
    {
        public string OperationId { get; } = operationId;

        public string ServerName { get; } = serverName;

        public string? ThreadId { get; } = threadId;

        public bool HasRegistrationIdentity { get; } = hasRegistrationIdentity;

        public string? EnvironmentId { get; } = environmentId;

        public McpRegistrationKey RegistrationKey { get; } = registrationKey;

        public string? ActionId { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }

        public ITimer? ExpiryTimer { get; set; }

        public void Dispose()
        {
            ExpiryTimer?.Dispose();
            ExpiryTimer = null;
        }

        public bool Dismissed { get; set; }

        public bool Completed { get; set; }

        public bool RequestCanceled { get; set; }

        public bool NotificationObserved { get; set; }

        public bool ReauthenticationRequiredObserved { get; set; }

        public string? LoginId { get; set; }

        public bool ResponseReceived { get; set; }

        public bool Dispatched { get; set; }

        public bool CanConfirmThreadlessCredentialChange { get; set; }

        public long DispatchRevision { get; set; }

        public Dictionary<string, McpOAuthEarlyCompletion> EarlyCompletions { get; } = new(StringComparer.Ordinal);

        public bool LoginIdInvalid { get; set; }

        // Guards LoginId, ResponseReceived and early completions between the login response and
        // the completion notification, which are processed on different tasks.
        public bool CompletionClaimed { get; set; }
    }

    private sealed record McpOAuthEarlyCompletion(string LoginId, bool Succeeded, DateTimeOffset ReceivedAt);

    private readonly record struct McpOAuthDeferredCompletionKey(McpRegistrationKey RegistrationKey, string LoginId);

    private sealed record McpOAuthDeferredCompletion(string ServerName, string? ThreadId, bool HasRegistrationIdentity, string? EnvironmentId, string LoginId, bool Succeeded, DateTimeOffset ReceivedAt);

    private sealed record UserInputProjection(
        UserInputRequest Request,
        IReadOnlyDictionary<string, Dictionary<string, string>> OptionLabelsByQuestion);

    private readonly record struct TurnKey(long Generation, string? ThreadId, string TurnId);

    private readonly record struct BusyTurnIdentity(string TurnId, string? RootTurnId);

    private sealed class ConnectionContext
    {
        private readonly CodexSessionService owner;

        public ConnectionContext(
            CodexSessionService owner,
            IJsonRpcConnection connection,
            long generation,
            string? statePartitionFingerprint,
            long ownerGeneration,
            bool isLocal,
            TimeProvider timeProvider)
        {
            this.owner = owner;
            Connection = connection;
            Generation = generation;
            StatePartitionFingerprint = statePartitionFingerprint;
            OwnerGeneration = ownerGeneration;
            IsLocal = isLocal;
            ApprovalGrants = new ApprovalGrantStore(timeProvider);
            NotificationHandler = (message, token) => owner.OnNotificationAsync(this, message, token);
            RequestHandler = (message, token) => owner.OnServerRequestAsync(this, message, token);
            ClosedHandler = (_, _) => owner.OnConnectionClosed(this);
        }

        public IJsonRpcConnection Connection { get; }
        public WindowsSandboxBackendPreference SandboxBackend { get; set; }
        public bool ExperimentalApi { get; set; }
        public CodexFeatureTier FeatureTier { get; set; }
        // 0 means unknown, 1 means supported, -1 means rejected, and 2 means the first probe is in flight.
        public int ExcludeOriginsSupport;
        public CodexCliVersion? PeerVersion { get; set; }
        public long Generation { get; }
        public string? StatePartitionFingerprint { get; }
        public long OwnerGeneration { get; }
        public ApprovalGrantStore ApprovalGrants { get; }
        public ManagedWorkspaceAnnouncementStore Announcements { get; set; } = null!;
        public long AnnouncementAccountEpoch { get; set; }
        public bool NotifyPendingResolution { get; set; }
        public bool OwnerInvalidated { get; set; }
        public string? PendingLoginId { get; set; }
        private int workspaceOperationInProgress;

        public bool TryBeginWorkspaceOperation()
            => Interlocked.CompareExchange(ref workspaceOperationInProgress, 1, 0) == 0;

        public void EndWorkspaceOperation()
            => Volatile.Write(ref workspaceOperationInProgress, 0);

        public string? AccountFingerprint { get; set; }
        public bool SecuritySetupReadAttempted { get; set; }
        public int SecuritySetupReadAttemptCount { get; set; }
        public bool SecuritySetupReadInProgress { get; set; }
        public long SecuritySetupReadGeneration;
        public object SecuritySetupGate { get; } = new();
        public string? SecuritySetupAccountId { get; set; }
        public string? SecuritySetupUserId { get; set; }
        public AccountSecuritySetupNotice? SecuritySetupNotice { get; set; }
        public AccountSecuritySetupNotice? PendingSecuritySetupNotice { get; set; }
        public AccountStatus? LatestAccountStatus { get; set; }
        public long LatestAccountStatusReadGeneration { get; set; }
        public long LatestAccountStatusSnapshotGeneration { get; set; }
        public bool LatestAccountStatusReadInProgress { get; set; }
        public long AccountStatusRestorePendingGeneration { get; set; }
        public AccountStatus? SupersededAccountStatus { get; set; }
        public long SupersededAccountStatusGeneration { get; set; }
        public Task? SecuritySetupReadTask { get; set; }
        private int pendingLogoutRequests;
        private int logoutConfirmed;

        public bool LogoutRequested => Volatile.Read(ref pendingLogoutRequests) > 0;
        public bool LogoutConfirmed => Volatile.Read(ref logoutConfirmed) != 0;

        public void BeginLogoutRequest()
            => Interlocked.Increment(ref pendingLogoutRequests);

        public void EndLogoutRequest()
            => Interlocked.Decrement(ref pendingLogoutRequests);

        public void ConfirmLogout()
            => Interlocked.Exchange(ref logoutConfirmed, 1);
        public bool WorkspaceSwitchRequested { get; set; }
        public bool GatewayOAuthRequired { get; set; }
        public bool GatewayOAuthReady { get; set; }
        public bool GatewayOAuthReadSucceeded { get; set; }
        public bool IsLocal { get; set; }
        public string? GatewayOAuthProviderId { get; set; }
        public string? GatewayOAuthProviderName { get; set; }
        public string? GatewayOAuthRequestProviderId { get; set; }
        public long GatewayOAuthReadGeneration;
        public object GatewayOAuthReadLock { get; } = new();
        public string? GatewayOAuthMessage { get; set; }
        public string? GatewayOAuthActionId { get; set; }
        public string? GatewayOAuthOriginDisplay { get; set; }
        public string? GatewayLoginAttemptId { get; set; }
        public InteractionAuthState GatewayOAuthState { get; set; } = InteractionAuthState.Checking;
        public Lock InteractionAuthLock { get; } = new();
        public long InteractionAuthSnapshotRevision;
        public Lock McpOAuthCompletionLock { get; } = new();
        public HashSet<McpRegistrationKey> McpOAuthDispatchesInFlight { get; } = [];
        public McpStatusReadOrder McpStatusOrder { get; } = new();
        private ConcurrentDictionary<string, SemaphoreSlim> McpStatusReadGates { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim GetMcpStatusReadGate(string? threadId)
            => McpStatusReadGates.GetOrAdd(threadId ?? string.Empty, static _ => new SemaphoreSlim(1, 1));
        public long PermissionRevision;
        public long ThreadSelectionRevision;
        public bool ThreadSelectionPending;
        public bool ThreadSelectionEvictionOverflow;
        public HashSet<string> ThreadSelectionEvictions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (long Revision, EffectiveThreadPermissions Permissions)> ThreadPermissions { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<McpRegistrationKey, McpServerAuthStatus> McpAuthStatuses { get; } = new();
        public ConcurrentDictionary<McpRegistrationKey, McpStartupRuntimeStatusSnapshot> McpStartupRuntimeStatuses { get; } = new();
        // Active display requests retain their own observations until the request ends.
        public Dictionary<McpStatusReadOrder.Query, Dictionary<McpRegistrationKey, McpStartupRuntimeStatusSnapshot>> McpDisplayStartupObservations { get; } = new();
        public LinkedList<McpRegistrationKey> McpAuthStatusLru { get; } = new();
        public bool McpAuthStatusOverflow { get; set; }
        public ConcurrentDictionary<McpLegacyDisplayNameKey, ConcurrentDictionary<string, DateTimeOffset>> McpLegacyDisplayNames { get; } = new();
        public object McpLegacyDisplayNamesLock { get; } = new();
        public ConcurrentDictionary<string, McpOAuthOperation> McpOAuthOperations { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<McpRegistrationKey, string> McpOAuthOperationsByServer { get; } = new();
        public HashSet<McpRegistrationKey> McpOAuthAmbiguousRefreshes { get; } = [];
        public Dictionary<McpRegistrationKey, DateTimeOffset> McpOAuthAmbiguousRefreshAt { get; } = [];
        public HashSet<(McpRegistrationKey Registration, string LoginId)> McpOAuthRetiredLoginIds { get; } = [];
        public HashSet<McpRegistrationKey> McpOAuthUncorrelatedRegistrations { get; } = [];
        public bool McpOAuthCorrelationOverflow { get; set; }

        public ConcurrentDictionary<McpOAuthDeferredCompletionKey, McpOAuthDeferredCompletion> PendingMcpOAuthCompletions { get; } = new();
        public ConcurrentDictionary<string, OfferedCommandChoiceSet> CommandChoices { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, PermissionSelectionSet> PermissionSelections { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, McpElicitationForm> McpElicitations { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, UserInputProjection> UserInputProjections { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> AuthorizationActionOwners { get; } = new(StringComparer.Ordinal);
        public Task? GatewayLoginTask { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
        public Func<JsonRpcMessage, CancellationToken, Task> NotificationHandler { get; }
        public Func<JsonRpcMessage, CancellationToken, Task<JsonElement>> RequestHandler { get; }
        public EventHandler<Exception?> ClosedHandler { get; }

        public void Detach()
        {
            Lifetime.Cancel();
            Announcements.Dispose();
            lock (McpOAuthCompletionLock)
            {
                foreach (McpOAuthOperation operation in McpOAuthOperations.Values.ToArray())
                {
                    owner.ReleaseMcpOAuthOperationLocked(this, operation);
                }
                PendingMcpOAuthCompletions.Clear();
                McpOAuthAmbiguousRefreshes.Clear();
                McpOAuthAmbiguousRefreshAt.Clear();
                McpOAuthRetiredLoginIds.Clear();
                McpOAuthUncorrelatedRegistrations.Clear();
                McpOAuthOperations.Clear();
                McpOAuthOperationsByServer.Clear();
                McpAuthStatuses.Clear();
                McpStartupRuntimeStatuses.Clear();
                McpDisplayStartupObservations.Clear();
                McpAuthStatusLru.Clear();
                McpAuthStatusOverflow = false;
                McpLegacyDisplayNames.Clear();
            }

            Connection.NotificationReceived -= NotificationHandler;
            Connection.RequestReceived -= RequestHandler;
            Connection.Closed -= ClosedHandler;
        }
    }

}
