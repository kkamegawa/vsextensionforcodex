using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using StreamJsonRpc;

namespace Codex.VisualStudio.Contracts;

public static class ContractVersions
{
    public const int Current = 33;
}

public enum GoalStopStepOutcome
{
    NotRequired,
    Succeeded,
    Failed,
    OutcomeUnknown,
}

public enum WorkerRecoveryFailureKind
{
    None,
    WorkerProcessExit,
    PipeClosed,
    TransportClosed,
    PeerUnresponsive,
    ServerUnavailable,
    AuthenticationRejected,
    TlsRejected,
    ProfileChanged,
    RootChanged,
    OwnerChanged,
    ConfigurationChanged,
    Cancelled,
    Unknown,
    // The server is older than the minimum supported version or its version cannot be determined.
    UnsupportedServerVersion,
}

public enum ThreadAttachmentOperation
{
    Created,
    Deleted,
}

public enum ThreadItemCursorKind
{
    Opaque,
    ExclusiveItem,
}

// The app-server's ModelProviderError types. The Worker sends one as the error data of a rejected
// resume, because a plain string survives the StreamJsonRpc formatter on both ends.
public static class ProviderErrorCodes
{
    public const string ModelProviderMismatch = "modelProviderMismatch";

    public const string ModelProviderNotConfigured = "modelProviderNotConfigured";

    public const string ModelProviderPolicyConflict = "modelProviderPolicyConflict";

    public static string? Normalize(string? value) => value switch
    {
        ModelProviderMismatch or ModelProviderNotConfigured or ModelProviderPolicyConflict => value,
        _ => null,
    };
}

// JSON-RPC error codes the Worker uses for failures the Extension presents specifically. They
// cross the StreamJsonRpc boundary as RemoteInvocationException.ErrorCode.
public static class WorkerErrorCodes
{
    // An explicit attachment cannot be read by the remote app-server (outside the mapped root).
    public const int AttachmentRejected = -32050;

    // A connection operation was refused before it stopped, read, or sent anything. The error
    // data carries one ConnectionOperationRejectionReason value.
    public const int ConnectionOperationRejected = -32051;

    // The selected skill identity failed local pre-dispatch validation. No turn/start was sent.
    public const int SkillRejected = -32052;

    // An app-server returned an error after the Worker dispatched a mutation. The outcome may be
    // unknown to the client and must not be treated as a local pre-dispatch rejection.
    public const int UpstreamOperationFailed = -32053;

    // Local or preflight validation rejected an operation before it was dispatched.
    public const int PreDispatchRejected = -32054;

    // The app-server returned a JSON-RPC error for the default-provider mutation; the write failed.
    public const int UpstreamOperationRejected = -32055;
}

public enum WorkerConnectionState
{
    Disconnected,
    Connecting,
    Ready,
    Busy,
    WaitingForApproval,
    Degraded,
    ManagedStartupSignInRequired,
    ManagedStartupSigningIn,
}

public enum AccountState
{
    Checking,
    SignedOut,
    SigningIn,
    SignedIn,
    Unavailable,
}

public enum ConversationEventKind
{
    ItemStarted,
    ItemCompleted,
    AgentMessageDelta,
    ReasoningSummaryDelta,
    CommandOutputDelta,
    DiffUpdated,
    PlanUpdated,
    PlanDelta,
    AppServerNotice,
    TurnStarted,
    TurnCompleted,
    Error,
    Unknown,
    ThreadClosed,
    McpToolCallProgress,
}

public enum TurnCompletionStatus
{
    Unknown,
    Completed,
    Interrupted,
    Failed,
}

public enum AgentMessageDisplayMode
{
    Suppress = 0,
    Show = 1,
    Hide = 2,
    Block = 3,
}

[DataContract]
public sealed class AgentMessageDisplayDecision
{
    [DataMember]
    public AgentMessageDisplayMode Mode { get; set; }

    [DataMember]
    public string DisplayText { get; set; } = "This response was hidden because its display instructions could not be verified.";

    public string? GetDisplayText(string? originalText)
        => Mode == AgentMessageDisplayMode.Show
            ? originalText
            : string.IsNullOrWhiteSpace(DisplayText)
                ? "This response was hidden because its display instructions could not be verified."
                : DisplayText;
}

public enum ApprovalRiskCategory
{
    ReadOnly,
    WorkspaceWrite,
    WorkspaceOutside,
    Network,
    Destructive,
    CredentialOAuth,
}

public enum ApprovalDecision
{
    Accept,
    AcceptForTurn,
    AcceptForThread,
    AcceptForSession,
    Decline,
    Cancel,
}

public enum ApprovalScope
{
    Once,
    Turn,
    Thread,
    Session,
}

public enum ApprovalAuditAction
{
    GrantCreated,
    AutoApproved,
}

public enum ReviewTargetKind
{
    UncommittedChanges,
    BaseBranch,
    Commit,
    Custom,
}

public enum ReviewPlacement
{
    CurrentThread,
    NewThread,
}

// How a review start ended. Anything but Started leaves the active conversation unchanged.
public enum ReviewStartOutcome
{
    Started,
    NotCreated,
    CreatedNotStarted,
    Unknown,
}

public enum ThreadGoalStatus
{
    Active,
    Paused,
    Blocked,
    UsageLimited,
    BudgetLimited,
    Complete,
}

public enum ReviewModeChangeKind
{
    Entered,
    Exited,
}

// A local restart starts a new app-server process, so it applies the currently saved backend
// instead of the one cached from the previous connect.
public sealed class LocalRestartRequest
{
    public WindowsSandboxBackendPreference WindowsSandboxBackend { get; set; }
}

public sealed class ManagedStartupRequest : OwnerScopedRequest
{
}

public sealed class WorkerOptions
{
    public int ContractVersion { get; set; } = ContractVersions.Current;

    public string CodexPath { get; set; } = "codex";

    public string WorkingDirectory { get; set; } = string.Empty;

    public string ExtensionVersion { get; set; } = "0.1.0";

    public bool ExperimentalApi { get; set; }

    // Applied only when the Worker starts a local stdio app-server. Remote servers keep their own
    // configuration and are never reconfigured from this side.
    public WindowsSandboxBackendPreference WindowsSandboxBackend { get; set; }

    // Remote profiles contain endpoint and token-file metadata only. The token value is read by
    // the Worker and is never sent across the Visual Studio Remote UI boundary.
    public string? RemoteEndpoint { get; set; }

    public string? RemoteTokenFilePath { get; set; }

    public string? LocalRoot { get; set; }

    public string? ServerRoot { get; set; }

    // Display name and RemoteProfileFingerprint of the applied remote profile. The Worker binds
    // them to the connection generation so a later reconnect can prove the profile is unchanged.
    public string? RemoteProfileName { get; set; }

    public string? RemoteProfileFingerprint { get; set; }
}

// DataContract/DataMember are required by Remote UI: the VS-side data context proxy only
// replicates DataMember properties of DataContract types. Every public property must stay
// a DataMember, since adding DataContract without it would drop that property from both
// the Remote UI proxy and the StreamJsonRpc payload.
[DataContract]
public sealed class WorkerStatus
{
    [DataMember]
    public int ContractVersion { get; set; } = ContractVersions.Current;

    [DataMember]
    public WorkerConnectionState State { get; set; }

    [DataMember]
    public string Message { get; set; } = string.Empty;

    [DataMember]
    public string? ThreadId { get; set; }

    [DataMember]
    public string? TurnId { get; set; }

    [DataMember]
    public int? ProcessId { get; set; }

    [DataMember]
    public string? CodexVersion { get; set; }

    // Unsupported until initialize confirms a supported version for this connection.
    [DataMember]
    public CodexFeatureTier FeatureTier { get; set; }

    [DataMember]
    public bool IsNewerThanVerifiedVersion { get; set; }

    [DataMember]
    public EffectiveApprovalState? EffectiveApprovalState { get; set; }

    [DataMember]
    public string? EffectiveReasoningEffort { get; set; }

    [DataMember]
    public string? EffectiveServiceTier { get; set; }

    [DataMember]
    public string? EffectiveModelId { get; set; }

    [DataMember]
    public string? ModelProviderId { get; set; }

    [DataMember]
    public string? ModelProviderName { get; set; }

    // The local or remote target this status describes. ProcessId is set only for a Worker-owned
    // local process; a remote target never has one.
    [DataMember]
    public ConnectionTargetSnapshot? Target { get; set; }

    [DataMember]
    public WorkerRecoveryFailureKind RecoveryFailureKind { get; set; }

    [DataMember]
    public bool GatewayOAuthRequired { get; set; }

    [DataMember]
    public bool RequiresManagedStartupSignIn { get; set; }

    [DataMember]
    public bool IsManagedStartupSignInInProgress { get; set; }

    [DataMember]
    public bool CanStartManagedStartupSignIn { get; set; }
}

/// <summary>Generation-stamped Worker callback payload; consumers recheck ownership before applying it.</summary>
[DataContract]
public sealed class WorkerNotification<T>
{
    [DataMember]
    public T Value { get; set; } = default!;

    [DataMember]
    public string? StatePartitionFingerprint { get; set; }

    [DataMember]
    public long OwnerGeneration { get; set; }

    [DataMember]
    public long ConnectionGeneration { get; set; }

    // A resolved interaction also carries its originating conversation so duplicate request ids
    // from different threads can be retired without guessing from the active UI selection.
    [DataMember]
    public string? ThreadId { get; set; }
}

public sealed class StartThreadRequest : OwnerScopedRequest
{
    public string? ModelProviderId { get; set; }
}

public sealed class ResumeThreadRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? ModelProviderId { get; set; }

    [DataMember] public bool UserConfirmed { get; set; }
}

public sealed class ThreadGoalRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
}

public sealed class StartAccountLoginRequest : OwnerScopedRequest
{
}

public sealed class ListThreadsRequest : OwnerScopedRequest
{
    public string? Cursor { get; set; }

    public bool Archived { get; set; }

    public bool IncludeAttachedThreads { get; set; }

    public string? SearchTerm { get; set; }

    public string? SectionId { get; set; }

    // Server paths fixed when paging starts. Null lists every conversation.
    public IReadOnlyList<string>? WorkingDirectories { get; set; }
}

[DataContract]
public sealed class ThreadSectionInfo
{
    [DataMember] public string Id { get; set; } = string.Empty;
    [DataMember] public string Name { get; set; } = string.Empty;
}

[DataContract]
public sealed class ThreadSectionsResult : WorkerGenerationResult
{
    [DataMember] public IReadOnlyList<ThreadSectionInfo> Sections { get; set; } = Array.Empty<ThreadSectionInfo>();
}

[DataContract]
public sealed class ThreadMutationRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
    [DataMember] public string? BeforeTurnId { get; set; }
    [DataMember] public bool UserConfirmed { get; set; }
}

[DataContract]
public sealed class ThreadMutationResult : WorkerGenerationResult
{
    [DataMember] public bool Succeeded { get; set; }
    [DataMember] public bool OutcomeUnknown { get; set; }
    [DataMember] public string? Message { get; set; }
}

[DataContract]
public sealed class ThreadSearchRequest : OwnerScopedRequest
{
    [DataMember] public string SearchTerm { get; set; } = string.Empty;
    [DataMember] public bool Archived { get; set; }
    [DataMember] public string? Cursor { get; set; }
    [DataMember] public string? RequestId { get; set; }
}

[DataContract]
public sealed class ThreadSearchPartialEvent : WorkerGenerationResult
{
    [DataMember] public string RequestId { get; set; } = string.Empty;
    [DataMember] public IReadOnlyList<ThreadSearchHit> Results { get; set; } = Array.Empty<ThreadSearchHit>();
}

[DataContract]
public sealed class ThreadHistoryChangedEvent : WorkerGenerationResult
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
    [DataMember] public string ChangeKind { get; set; } = string.Empty;
    [DataMember] public string? SectionId { get; set; }
}

[DataContract]
public sealed class ThreadSearchResult : WorkerGenerationResult
{
    [DataMember] public bool IsSupported { get; set; } = true;
    [DataMember] public IReadOnlyList<ThreadSearchHit> Results { get; set; } = Array.Empty<ThreadSearchHit>();
    [DataMember] public string? NextCursor { get; set; }
}

[DataContract]
public sealed class ThreadSearchHit
{
    [DataMember] public ThreadSummary Thread { get; set; } = new();
    [DataMember] public string Snippet { get; set; } = string.Empty;
}

public sealed class GetThreadListScopesRequest : OwnerScopedRequest
{
}

public sealed class ThreadListScopesResult
{
    public string? CurrentFolder { get; set; }

    // Empty unless this is a local connection inside a Git repository.
    public IReadOnlyList<string> WorktreeFolders { get; set; } = [];
}

public sealed class ReadThreadRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
}

public sealed class UpdateThreadReadStateRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string ExpectedRevision { get; set; } = string.Empty;

    public bool MarkRead { get; set; }
}

public sealed class ListThreadTurnsRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? Cursor { get; set; }

    public int Limit { get; set; } = 50;
}

public sealed class ThreadItemCursor
{
    public ThreadItemCursorKind Kind { get; set; }

    public string? Value { get; set; }

    public string? TurnId { get; set; }

    public string? ItemId { get; set; }
}

public sealed class ListThreadItemsRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? TurnId { get; set; }

    public ThreadItemCursor? Cursor { get; set; }

    public int Limit { get; set; } = 100;
}

public sealed class ListThreadAttachmentsRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? Cursor { get; set; }

    public int Limit { get; set; } = 50;
}

public sealed class ListModelsRequest : OwnerScopedRequest
{
    public string? ModelProviderId { get; set; }
}

public sealed class ListPermissionProfilesRequest : OwnerScopedRequest
{
}

public sealed class ListMcpServersRequest : OwnerScopedRequest
{
    // Only the explicit inventory display may return an incomplete result.
    public bool IsInventoryDisplay { get; set; }

    public string? ThreadId { get; set; }

    public string? ServerName { get; set; }

    public bool HasRegistrationIdentity { get; set; }

    public string? EnvironmentId { get; set; }
}

public sealed class ListSkillsRequest : OwnerScopedRequest
{
    public bool ForceReload { get; set; }
}

public sealed class GetRateLimitsRequest : OwnerScopedRequest
{
    [DataMember]
    public string? ThreadId { get; set; }

    [DataMember]
    public string? ModelProviderId { get; set; }
}

public sealed class ReadReasoningSummaryRequest : OwnerScopedRequest
{
}

public sealed class SetReasoningSummaryRequest : OwnerScopedRequest
{
    public string Mode { get; set; } = string.Empty;
}

public sealed class ReasoningSummarySettingResult : AppServerOperationResult
{
    // Null means the connected app-server did not report an effective value.
    public string? EffectiveMode { get; set; }

    public string? RequestedMode { get; set; }

    public bool WasOverridden { get; set; }

}

public sealed class RunNetworkDiagnosticsRequest : OwnerScopedRequest
{
}

public sealed class NetworkDiagnosticsResult : AppServerOperationResult
{
    // A remote app-server cannot be diagnosed from here, so its procedure is shown instead.
    public bool RequiresServerRun { get; set; }

    public bool TimedOut { get; set; }

    public int? ExitCode { get; set; }

    public string Output { get; set; } = string.Empty;
}

public sealed class GetThreadUsageRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
}

public sealed class LogoutAccountRequest : OwnerScopedRequest
{
}

public sealed class AccountStatus
{
    public AccountState State { get; set; } = AccountState.Checking;

    // Worker-side snapshot ordering token. This is only used to reject stale account status
    // commits/notifications at the Worker RPC boundary; it is not an app-server contract field.
    public long SnapshotRevision { get; set; }

    public string? PlanType { get; set; }

    public string? Message { get; set; }

    public string? WorkspaceId { get; set; }

    public string? WorkspaceName { get; set; }

    // A stable, opaque identity for isolating local recovery state across worker restarts.
    public string? RecoveryOwnerIdentity { get; set; }

    public AccountSecuritySetupNotice? SecuritySetupNotice { get; set; }
}

public sealed class AccountSecuritySetupNotice
{
    public string AccountId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string ActionLabel { get; set; } = string.Empty;

    public string ActionUrl { get; set; } = string.Empty;
}

public sealed class ListWorkspacesRequest : OwnerScopedRequest
{
}

public sealed class ListWorkspacesResult : WorkerGenerationResult
{
    public bool IsSupported { get; set; }

    public string? UnavailableReason { get; set; }

    public string? SessionId { get; set; }

    public string? SelectedWorkspaceAccountId { get; set; }

    public IReadOnlyList<AccountWorkspace> Workspaces { get; set; } = Array.Empty<AccountWorkspace>();
}

public sealed class AccountWorkspace
{
    public string AccountId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class SwitchWorkspaceRequest : OwnerScopedRequest
{
    public string SessionId { get; set; } = string.Empty;

    public string AccountId { get; set; } = string.Empty;

    [DataMember] public bool UserConfirmed { get; set; }
}

public enum WorkspaceSwitchState
{
    Switched,
    BrowserLoginRequired,
    Unknown,
    Failed,
}

public sealed class SwitchWorkspaceResult
{
    public WorkspaceSwitchState State { get; set; }

    public string? Message { get; set; }

    public string? LoginId { get; set; }

    public string? AuthUrl { get; set; }
}

public sealed class CancelWorkspaceLoginRequest : OwnerScopedRequest
{
    public string LoginId { get; set; } = string.Empty;
}

public sealed class StartAccountLoginResult
{
    public AccountStatus Status { get; set; } = new();

    public string? LoginId { get; set; }

    public string? AuthUrl { get; set; }
}

// DataContract/DataMember required by Remote UI (bound in the thread-history list).
[DataContract]
public sealed class ThreadSummary
{
    [DataMember]
    public string Id { get; set; } = string.Empty;

    [DataMember]
    public string? Name { get; set; }

    [DataMember]
    public string? Preview { get; set; }

    [DataMember]
    public string? Cwd { get; set; }

    [DataMember]
    public long? UpdatedAt { get; set; }

    [DataMember]
    public EffectiveApprovalState? EffectiveApprovalState { get; set; }

    [DataMember]
    public string? EffectiveReasoningEffort { get; set; }

    [DataMember]
    public string? EffectiveServiceTier { get; set; }

    [DataMember]
    public string? EffectiveModelId { get; set; }

    [DataMember]
    public string? ModelProviderId { get; set; }

    [DataMember]
    public string? ModelProviderName { get; set; }

    [DataMember]
    public string? LinkedParentThreadId { get; set; }

    // Parent thread for a nested agent conversation. Kept separate from LinkedParentThreadId,
    // which represents the attachedToThreadId relationship for linked conversations.
    [DataMember]
    public string? ParentThreadId { get; set; }

    [DataMember]
    public bool Archived { get; set; }

    [DataMember]
    public string? SectionId { get; set; }

    [DataMember]
    public string? SectionName { get; set; }

    [DataMember]
    public string? SearchSnippet { get; set; }

    [DataMember]
    public string? Status { get; set; }

    // True when a 0.164.0+ resume returned the thread's saved settings. Model, reasoning effort,
    // and service tier then replace the composer settings together; a null tier means normal
    // speed. Older servers return global defaults, so only their non-empty values are applied.
    [DataMember]
    public bool HasAuthoritativeTurnSettings { get; set; }

    [DataMember]
    public IReadOnlyList<string> DisabledPluginIds { get; set; } = Array.Empty<string>();
}

[DataContract]
public sealed class ThreadPage : WorkerGenerationResult
{
    [DataMember]
    public IReadOnlyList<ThreadSummary> Threads { get; set; } = Array.Empty<ThreadSummary>();

    [DataMember]
    public string? NextCursor { get; set; }

    [DataMember]
    public bool ReadStatesAvailable { get; set; }

    [DataMember]
    public IReadOnlyDictionary<string, ThreadReadStateSnapshot> ReadStates { get; set; } = new Dictionary<string, ThreadReadStateSnapshot>();
}

public enum ThreadReadStateKind
{
    Read,
    UnreadThreadStart,
    UnreadTurn,
    NotApplicable,
    Unavailable,
    Invalid,
}

[DataContract]
public sealed class ThreadReadStateSnapshot
{
    [DataMember]
    public ThreadReadStateKind Kind { get; set; }

    [DataMember]
    public string? Revision { get; set; }

    [DataMember]
    public string? TurnId { get; set; }
}

[DataContract]
public abstract class WorkerGenerationResult
{
    [DataMember]
    public string? StatePartitionFingerprint { get; set; }

    [DataMember]
    public long OwnerGeneration { get; set; }

    [DataMember]
    public long ConnectionGeneration { get; set; }
}

[DataContract]
public sealed class ThreadReadResult : WorkerGenerationResult
{
    [DataMember]
    public ThreadSummary Thread { get; set; } = new();

    [DataMember]
    public ThreadReadStateSnapshot ReadState { get; set; } = new() { Kind = ThreadReadStateKind.Unavailable };
}

[DataContract]
public sealed class UpdateThreadReadStateResult : WorkerGenerationResult
{
    [DataMember]
    public string ThreadId { get; set; } = string.Empty;

    [DataMember]
    public bool Succeeded { get; set; }

    [DataMember]
    public bool Conflict { get; set; }

    // The request may have reached the server, but no response confirmed whether it committed.
    // Clients reread the current receipt instead of resending the update.
    [DataMember]
    public bool OutcomeUnknown { get; set; }

    [DataMember]
    public ThreadReadStateSnapshot State { get; set; } = new() { Kind = ThreadReadStateKind.Unavailable };
}

[DataContract]
public sealed class ThreadReadStateChangedEvent
{
    [DataMember]
    public string ThreadId { get; set; } = string.Empty;

    [DataMember]
    public ThreadReadStateSnapshot State { get; set; } = new() { Kind = ThreadReadStateKind.Unavailable };
}

[DataContract]
public sealed class ThreadTurnSummary
{
    [DataMember]
    public string Id { get; set; } = string.Empty;

    [DataMember]
    public string Status { get; set; } = string.Empty;

    [DataMember]
    public long? StartedAt { get; set; }

    [DataMember]
    public long? CompletedAt { get; set; }

    [DataMember]
    public string? ErrorReason { get; set; }

    [DataMember]
    public string? ErrorText { get; set; }
}

[DataContract]
public sealed class ThreadTurnsPage : WorkerGenerationResult
{
    [DataMember]
    public IReadOnlyList<ThreadTurnSummary> Turns { get; set; } = Array.Empty<ThreadTurnSummary>();

    [DataMember]
    public string? NextCursor { get; set; }
}

[DataContract]
public sealed class ThreadHistoryItem
{
    [DataMember]
    public string Id { get; set; } = string.Empty;

    [DataMember]
    public string TurnId { get; set; } = string.Empty;

    [DataMember]
    public string Type { get; set; } = string.Empty;

    [DataMember]
    public string? Text { get; set; }

    [DataMember]
    public IReadOnlyList<ArtifactPart> Parts { get; set; } = Array.Empty<ArtifactPart>();

    [DataMember]
    public TurnPlanSnapshot? Plan { get; set; }

    [DataMember]
    public long? StartedAtMs { get; set; }

    [DataMember]
    public long? CompletedAtMs { get; set; }

    [DataMember]
    public string? ErrorReason { get; set; }

    [DataMember]
    public bool IsActiveMcpToolCall { get; set; }

    [DataMember]
    public string? McpToolCallProgressText { get; set; }

    [DataMember]
    public AgentMessageDisplayDecision? AgentMessageDisplayDecision { get; set; }

    [DataMember]
    public MessageFileEnvironment? FileEnvironment { get; set; }

    [DataMember]
    public ThreadHistoryPromptKind PromptKind { get; set; }

    [DataMember]
    public string? PromptSourceThreadId { get; set; }

    [DataMember]
    public bool IsSteer { get; set; }
}

[DataContract]
public enum ThreadHistoryPromptKind
{
    [EnumMember]
    None,

    [EnumMember]
    Scheduled,

    [EnumMember]
    Delegated,
}

[DataContract]
public sealed class MessageFileEnvironment
{
    [DataMember]
    public string? EnvironmentId { get; set; }

    [DataMember]
    public string? Cwd { get; set; }

    [DataMember]
    public IReadOnlyList<string> WorkspaceRoots { get; set; } = Array.Empty<string>();

    // A present but malformed app-server snapshot must not be confused with metadata that a
    // pre-0.180 server omitted. The UI treats invalid snapshots as non-navigable.
    [DataMember]
    public bool IsValid { get; set; } = true;
}

[DataContract]
public sealed class ThreadItemsPage : WorkerGenerationResult
{
    [DataMember]
    public IReadOnlyList<ThreadHistoryItem> Items { get; set; } = Array.Empty<ThreadHistoryItem>();

    [DataMember]
    public string? NextCursor { get; set; }
}

[DataContract]
public sealed class ThreadAttachmentMetadata
{
    [DataMember]
    public string Id { get; set; } = string.Empty;

    [DataMember]
    public string AttachmentType { get; set; } = string.Empty;

    [DataMember]
    public string IdentityKey { get; set; } = string.Empty;

    [DataMember]
    public long CreatedAt { get; set; }

    [DataMember]
    public string? UnavailableReason { get; set; }

    [DataMember]
    public string? DisplayName { get; set; }

    [DataMember]
    public string? MimeType { get; set; }

    [DataMember]
    public bool IsKnownPayload { get; set; }

    [DataMember]
    public bool CanRemove { get; set; }

    [DataMember]
    public string? ActionId { get; set; }

    [DataMember]
    public IReadOnlyList<ArtifactActionKind> AllowedActions { get; set; } = Array.Empty<ArtifactActionKind>();
}

[DataContract]
public sealed class ThreadAttachmentsPage : WorkerGenerationResult
{
    [DataMember]
    public IReadOnlyList<ThreadAttachmentMetadata> Attachments { get; set; } = Array.Empty<ThreadAttachmentMetadata>();

    [DataMember]
    public string? NextCursor { get; set; }

    [DataMember]
    public int RejectedEntryCount { get; set; }
}

[DataContract]
public sealed class ThreadAttachmentUpdatedEvent
{
    [DataMember]
    public string ThreadId { get; set; } = string.Empty;

    [DataMember]
    public string AttachmentId { get; set; } = string.Empty;

    [DataMember]
    public string AttachmentType { get; set; } = string.Empty;

    [DataMember]
    public string IdentityKey { get; set; } = string.Empty;

    [DataMember]
    public ThreadAttachmentOperation Operation { get; set; }
}

public sealed class ModelInfo
{
    public string Id { get; set; } = string.Empty;

    public string? DisplayName { get; set; }

    public bool IsDefault { get; set; }

    public bool IsHidden { get; set; }

    public IReadOnlyList<string> InputModalities { get; set; } = Array.Empty<string>();

    public ModelAccessPrograms? AvailableAccessPrograms { get; set; }

    public string? DefaultReasoningEffort { get; set; }

    public IReadOnlyList<ReasoningEffortInfo> SupportedReasoningEfforts { get; set; } = Array.Empty<ReasoningEffortInfo>();

    public string? DefaultServiceTier { get; set; }

    public IReadOnlyList<ServiceTierInfo> ServiceTiers { get; set; } = Array.Empty<ServiceTierInfo>();
}

public sealed class ModelAccessPrograms
{
    public IReadOnlyList<string> Cyber { get; set; } = Array.Empty<string>();
}

public sealed class ReasoningEffortInfo
{
    public string Id { get; set; } = string.Empty;

    public string? Description { get; set; }
}

public sealed class ServiceTierInfo
{
    public string Id { get; set; } = string.Empty;

    public string? Name { get; set; }

    public string? Description { get; set; }
}

public sealed class ListModelsResult
{
    public IReadOnlyList<ModelInfo> Models { get; set; } = Array.Empty<ModelInfo>();

    public string? DefaultModel { get; set; }

    // A default model can be hidden from the picker while still carrying the capabilities
    // needed by the reasoning and service-tier selectors.
    public ModelInfo? DefaultModelInfo { get; set; }
}


[DataContract]
public sealed class ModelProviderInfo : INotifyPropertyChanged
{
    private string id = string.Empty;
    private string name = string.Empty;
    private string? baseUrl;
    private string? type;
    private bool canChangeDefault;
    private bool isDefault;

    [DataMember]
    public string Id
    {
        get => id;
        set => SetProperty(ref id, value ?? string.Empty);
    }

    [DataMember]
    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    [DataMember]
    public string? BaseUrl
    {
        get => baseUrl;
        set
        {
            if (SetProperty(ref baseUrl, value))
            {
                OnPropertyChanged(nameof(HasBaseUrl));
            }
        }
    }

    // Remote UI data contracts require a setter even for values derived from other members.
    // Ignore the incoming copy so this stays derived from the local, current-culture values.
    [DataMember]
    public bool HasBaseUrl
    {
        get => !string.IsNullOrWhiteSpace(BaseUrl);
        private set { }
    }

    [DataMember]
    public string? Type
    {
        get => type;
        set
        {
            if (SetProperty(ref type, value))
            {
                OnPropertyChanged(nameof(DisplayType));
                OnPropertyChanged(nameof(HasDisplayType));
            }
        }
    }

    [DataMember]
    public bool CanChangeDefault
    {
        get => canChangeDefault;
        set => SetProperty(ref canChangeDefault, value);
    }

    [DataMember]
    public bool IsDefault
    {
        get => isDefault;
        set
        {
            if (SetProperty(ref isDefault, value))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    [DataMember]
    public string DisplayName
    {
        get => IsDefault
            ? LocalizedStrings.Format("Provider.DisplayNameDefault", Name)
            : Name;
        private set { }
    }

    [DataMember]
    public string DisplayType
    {
        get => Type?.ToLowerInvariant() switch
        {
            "openai" => LocalizedStrings.Get("Provider.Type.OpenAI"),
            "custom" or "gateway" => LocalizedStrings.Get("Provider.Type.CustomGateway"),
            "bedrock" => LocalizedStrings.Get("Provider.Type.Bedrock"),
            "google" or "googlecloud" or "google_cloud" => LocalizedStrings.Get("Provider.Type.GoogleCloud"),
            _ => string.Empty,
        };
        private set { }
    }

    [DataMember]
    public bool HasDisplayType
    {
        get => !string.IsNullOrWhiteSpace(DisplayType);
        private set { }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed class ListModelProvidersRequest : OwnerScopedRequest
{
}

public sealed class SetDefaultModelProviderRequest : OwnerScopedRequest
{
    public string ProviderId { get; set; } = string.Empty;
}

public sealed class ListModelProvidersResult
{
    public IReadOnlyList<ModelProviderInfo> Providers { get; set; } = Array.Empty<ModelProviderInfo>();
    public string? DefaultProviderId { get; set; }
    public bool CanChangeDefault { get; set; }
    public bool DefaultWriteOutcomeUnknown { get; set; }
    public bool DefaultCatalogRefreshFailed { get; set; }
}

public sealed class PermissionProfileInfo
{
    public string Id { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool Allowed { get; set; }
}

public sealed class ListPermissionProfilesResult : AppServerOperationResult
{
    public IReadOnlyList<PermissionProfileInfo> Profiles { get; set; } = Array.Empty<PermissionProfileInfo>();

    public bool IsTruncated { get; set; }
}

[DataContract]
public sealed class EffectiveApprovalState
{
    [DataMember]
    public string? ActivePermissionProfile { get; set; }

    [DataMember]
    public string? ApprovalPolicy { get; set; }

    [DataMember]
    public string? ApprovalsReviewer { get; set; }

    [DataMember]
    public string? SandboxMode { get; set; }

    [DataMember]
    public string? ApprovalPolicyDetails { get; set; }

    [DataMember]
    public string? SandboxPolicyDetails { get; set; }

    // Identifies the complete server-reported workspace and sandbox scope.
    [DataMember]
    public string? ScopeFingerprint { get; set; }

    [DataMember]
    public string? ThreadId { get; set; }

    // Monotonic within a Worker connection generation.
    [DataMember]
    public long Revision { get; set; }

    // These are app-server paths. They must never be resolved against the client filesystem.
    [DataMember]
    public string? WorkspaceRoot { get; set; }

    [DataMember]
    public IReadOnlyList<string> WritableRoots { get; set; } = Array.Empty<string>();

    [DataMember]
    public bool IsConfirmed { get; set; }

    // A Worker-generated boundary recorded immediately before an approval override is dispatched.
    // It invalidates cached evidence but never confirms a server-reported permission value.
    [DataMember]
    public bool IsDispatchFence { get; set; }
}

public sealed class StartTurnRequest
    : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? ModelProviderId { get; set; }

    public string Text { get; set; } = string.Empty;

    public string? Model { get; set; }

    // Per-turn approval policy override mapped from the Agent/Chat mode preset.
    // Matches the codex app-server turn/start "approvalPolicy" field (for example "on-request" or "never").
    public string? ApprovalPolicy { get; set; }

    // Matches the codex app-server turn/start "approvalsReviewer" field ("user" or "auto_review").
    public string? ApprovalsReviewer { get; set; }

    // Per-turn sandbox policy type override mapped from the Agent/Chat mode preset.
    // Matches the codex app-server turn/start "sandboxPolicy.type" field (for example "workspaceWrite" or "readOnly").
    public string? SandboxMode { get; set; }

    // Selects a named app-server permissions profile. This is mutually exclusive with
    // ApprovalPolicy, ApprovalsReviewer, and SandboxMode.
    public string? Permissions { get; set; }

    // Distinguishes an omitted setting (inherit config), an explicit null (clear a sticky
    // app-server override), and a concrete value. The value property alone cannot represent
    // all three wire states.
    public bool HasEffort { get; set; }

    public string? Effort { get; set; }

    // Structured skill input. Scope is used only for Extension/Worker identity
    // validation; the app-server receives Name and Path in the input item.
    public SkillInvocationInfo? Skill { get; set; }

    public bool HasServiceTier { get; set; }

    public string? ServiceTier { get; set; }

    public CollaborationModeInfo? CollaborationMode { get; set; }

    public IdeContextInfo? IdeContext { get; set; }

    public IReadOnlyList<AttachmentInfo> Attachments { get; set; } = Array.Empty<AttachmentInfo>();
}

public sealed class AttachmentInfo
{
    public AttachmentInfo()
    {
    }

    public AttachmentInfo(string path, string kind)
    {
        Path = path;
        Kind = kind;
    }

    public string Path { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;
}

public sealed class CollaborationModeInfo
{
    public string Mode { get; set; } = "default";

    public string Model { get; set; } = string.Empty;

    public string? ReasoningEffort { get; set; }

    public string? DeveloperInstructions { get; set; }
}

public sealed class IdeContextInfo
{
    public string? ActiveDocumentPath { get; set; }

    public IReadOnlyList<string> ReferencedFilePaths { get; set; } = Array.Empty<string>();

    public string? SelectionFilePath { get; set; }

    public string? SelectionText { get; set; }
}

public sealed class SteerTurnRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string ExpectedTurnId { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

public sealed class InterruptTurnRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string TurnId { get; set; } = string.Empty;
}

public abstract class AppServerOperationResult
{
    public bool IsSupported { get; set; } = true;

    public string? UnavailableReason { get; set; }
}

/// <summary>Scope captured by the Extension when an owner-bound operation is dispatched.</summary>
[DataContract]
[JsonObject(MemberSerialization.OptOut)]
public abstract class OwnerScopedRequest
{
    [DataMember] public string? StatePartitionFingerprint { get; set; }

    [DataMember] public long OwnerGeneration { get; set; }

    [DataMember] public long ConnectionGeneration { get; set; }
}

public sealed class CompactThreadRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
}

public sealed class CompactThreadResult : AppServerOperationResult
{
}

public sealed class ReviewTarget
{
    public ReviewTargetKind Kind { get; set; }

    public string? Value { get; set; }

    public string? Title { get; set; }
}

public sealed class StartReviewRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public ReviewTarget Target { get; set; } = new();

    public ReviewPlacement Placement { get; set; } = ReviewPlacement.CurrentThread;
}

public sealed class StartReviewResult : AppServerOperationResult
{
    public string? ReviewThreadId { get; set; }

    public string? TurnId { get; set; }

    public ReviewStartOutcome Outcome { get; set; } = ReviewStartOutcome.Started;

    // The conversation created for a NewThread review, when one is known to exist.
    public ThreadSummary? CreatedThread { get; set; }

    public string? FailureReason { get; set; }
}

public sealed class ForkThreadRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
    public bool CreateLinkedFork { get; set; }

    // Lists the linked children of ThreadId through thread/list.attachedToThreadId instead of forking.
    public bool ListLinkedForks { get; set; }

    public string? Cursor { get; set; }
}

public sealed class ForkThreadResult : AppServerOperationResult
{
    public ThreadSummary? Thread { get; set; }

    public IReadOnlyList<ThreadSummary> RelatedThreads { get; set; } = Array.Empty<ThreadSummary>();

    public string? NextCursor { get; set; }

    public string? ParentThreadId { get; set; }
}

public sealed class ThreadGoalInfo
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string Objective { get; set; } = string.Empty;

    public ThreadGoalStatus Status { get; set; } = ThreadGoalStatus.Active;

    public long? TokenBudget { get; set; }

    public long TokensUsed { get; set; }

    public long TimeUsedSeconds { get; set; }

    public long CreatedAt { get; set; }

    public long UpdatedAt { get; set; }
}

public sealed class SetThreadGoalRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? Objective { get; set; }

    public ThreadGoalStatus? Status { get; set; }

    public long? TokenBudget { get; set; }
}

public sealed class ThreadGoalResult : AppServerOperationResult
{
    public ThreadGoalInfo? Goal { get; set; }

    public bool Cleared { get; set; }
}

public sealed class StopThreadGoalRequest : OwnerScopedRequest
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;
}

[DataContract]
public sealed class StopThreadGoalResult : WorkerGenerationResult
{
    [DataMember]
    public ThreadGoalInfo? Goal { get; set; }

    [DataMember]
    public GoalStopStepOutcome PauseOutcome { get; set; } = GoalStopStepOutcome.NotRequired;

    [DataMember]
    public GoalStopStepOutcome InterruptOutcome { get; set; } = GoalStopStepOutcome.NotRequired;

    [DataMember]
    public string? TurnId { get; set; }

    [DataMember]
    public bool IsSupported { get; set; } = true;

    [DataMember]
    public string? UnavailableReason { get; set; }

    [DataMember]
    public string? Message { get; set; }
}

public sealed class McpServerStatusInfo
{
    public string Name { get; set; } = string.Empty;

    // True when the 0.171 registration scope was present in the server response. A present null
    // EnvironmentId identifies a thread-wide registration; false means the scope is unknown.
    public bool HasRegistrationIdentity { get; set; }

    public string? EnvironmentId { get; set; }

    public string? DisplayEnvironmentId { get; set; }

    public string? DisplayName { get; set; }

    public string? DisplayServerName { get; set; }

    public bool CanInsertServerName { get; set; }

    public bool IsRuntimeStatusConfirmed { get; set; }

    public string AuthStatus { get; set; } = string.Empty;

    public IReadOnlyList<string> ToolNames { get; set; } = Array.Empty<string>();

    public int ResourceCount { get; set; }

    public int ResourceTemplateCount { get; set; }

    public string? HttpOrigin { get; set; }

    public IReadOnlyList<string> ServerCapabilities { get; set; } = Array.Empty<string>();

    // True when tool and resource counts come from an inventory page.
    public bool HasInventoryDetails { get; set; }

    // Set only for 0.164.0+ connections, which report runtime state and tool discovery separately
    // from authentication. Older connections keep the authentication-only presentation.
    public bool HasRuntimeDetails { get; set; }

    public McpRuntimeStatus RuntimeStatus { get; set; }

    public int ToolCount { get; set; }

    // Present only when the 0.174 app-server reported an elapsed startup duration.
    public long? StartupDurationMs { get; set; }

    // Bounded and redacted; set only when tool discovery failed and no catalog was returned.
    public string? ToolsError { get; set; }
}

public enum McpRuntimeStatus
{
    Unknown,
    NotStarted,
    Starting,
    Connected,
    AuthenticationRequired,
    Failed,
    Cancelled,
    Disabled,
}

public enum McpCredentialFailure
{
    None,
    Failed,
    TimedOut,
}

public sealed class McpServerListResult : AppServerOperationResult
{
    public McpCredentialFailure CredentialFailure { get; set; }

    public IReadOnlyList<McpServerStatusInfo> Servers { get; set; } = Array.Empty<McpServerStatusInfo>();

    // An incomplete inventory cannot establish authentication eligibility.
    public bool IsPartial { get; set; }
}

// SkillMetadata (schemas/v2/SkillsListResponse.json) has no id field; identity is the
// (Name, Scope, Path) tuple. Scope is a string, not an enum, both because Newtonsoft has no
// naming policy on this hop and because Remote-UI-bound presentation types built on top of
// this DTO cannot reference enums from XAML.
public sealed class SkillInfo
{
    public string Name { get; set; } = string.Empty;

    // Required by SkillMetadata (schemas/v2/SkillsListResponse.json). ReadSkill drops any skill
    // whose "description" property is absent and otherwise always assigns a non-null string
    // (falling back to string.Empty when the sanitized value is blank), so this stays non-nullable
    // to match actual producer/consumer behavior rather than introducing an unreachable null state.
    public string Description { get; set; } = string.Empty;

    // Legacy short_description from SKILL.md; prefer SKILL.json interface.short_description
    // when both are present. Kept as a single field since v1 does not surface the distinction.
    public string? ShortDescription { get; set; }

    public string? DisplayName { get; set; }

    public string Scope { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    // The cwd this skill was discovered under. Always the single session working directory in
    // v1 (skills/list is always called with cwds: []), but kept per-item so a future multi-root
    // change does not require another contract bump.
    public string? Cwd { get; set; }

    public string? BrandColor { get; set; }

    public string? DefaultPrompt { get; set; }

    public bool HasIconSmall { get; set; }

    public IReadOnlyList<SkillToolDependencyInfo> ToolDependencies { get; set; } = Array.Empty<SkillToolDependencyInfo>();
}

public sealed class SkillInvocationInfo
{
    public string Name { get; set; } = string.Empty;

    public string Scope { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;
}

public sealed class SkillToolDependencyInfo
{
    public string Type { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public string? Description { get; set; }
}

public sealed class SkillsChangedEvent
{
    public long Generation { get; set; }
}

public sealed class SkillLoadError
{
    public string? Cwd { get; set; }

    public string? Path { get; set; }

    public string Message { get; set; } = string.Empty;
}

// Flattened across every SkillsListEntry in SkillsListResponse.data. Lossless for v1 because
// skills/list is always called with cwds: [] and therefore always returns exactly one entry;
// SkillInfo.Cwd/SkillLoadError.Cwd preserve per-entry attribution if that ever changes.
public sealed class ListSkillsResult : AppServerOperationResult
{
    public IReadOnlyList<SkillInfo> Skills { get; set; } = Array.Empty<SkillInfo>();

    public IReadOnlyList<SkillLoadError> Errors { get; set; } = Array.Empty<SkillLoadError>();

    public bool IsTruncated { get; set; }

    public bool IsStale { get; set; }

    public long Generation { get; set; }
}

public sealed class UploadFeedbackRequest : OwnerScopedRequest
{
    public string Classification { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public bool IncludeLogs { get; set; }

    public string? ThreadId { get; set; }

    public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
}

public sealed class UploadFeedbackResult : AppServerOperationResult
{
    public string? ThreadId { get; set; }
}

// feedback/save (0.164.0+) writes a diagnostic ZIP on the app-server host. SavePath is an absolute
// path on that host that must not exist yet; the server never overwrites a file.
public sealed class SaveFeedbackRequest : OwnerScopedRequest
{
    public string Classification { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public bool IncludeLogs { get; set; }

    public string? ThreadId { get; set; }

    public string SavePath { get; set; } = string.Empty;
}

public enum SaveFeedbackOutcome
{
    Saved,
    Failed,
    // The connection ended or timed out after the request was sent; the file may or may not exist.
    Unconfirmed,
}

public sealed class SaveFeedbackResult : AppServerOperationResult
{
    public SaveFeedbackOutcome Outcome { get; set; }

    // The server-reported path; a server path that the Extension never opens as a local file.
    public string? SavedPath { get; set; }

    public string? Message { get; set; }
}

public sealed class RateLimitWindowInfo
{
    public int? UsedPercent { get; set; }

    public long? ResetsAt { get; set; }

    public long? WindowDurationMinutes { get; set; }
}

public sealed class CreditsInfo
{
    public bool HasCredits { get; set; }

    public bool Unlimited { get; set; }

    public string? Balance { get; set; }
}

public sealed class RateLimitInfo {
    public string? LimitId { get; set; }

    public string? LimitName { get; set; }

    public string? PlanType { get; set; }

    public string? ReachedType { get; set; }

    public bool? SpendControlReached { get; set; }

    public RateLimitWindowInfo? Primary { get; set; }

    public RateLimitWindowInfo? Secondary { get; set; }

    public CreditsInfo? Credits { get; set; }

    public IndividualRateLimitInfo? IndividualLimit { get; set; }
}

public sealed class IndividualRateLimitInfo
{
    public string? Unit { get; set; }

    // Preserve the app-server's decimal strings exactly; "unlimited" is a valid limit value.
    public string? Limit { get; set; }

    public string? Used { get; set; }

    public int? RemainingPercent { get; set; }

    public long? ResetsAt { get; set; }
}

// Integer micro-units as reported by the server. A null value is unknown and is never zero.
public sealed class ThreadUsageResult : AppServerOperationResult
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public long? NativeUsageUsdMicros { get; set; }

    public long? EstimatedUsageUsdMicros { get; set; }

    public long? EstimatedUsageCreditsMicros { get; set; }
}

public sealed class RateLimitsResult : AppServerOperationResult
{
    public RateLimitInfo? RateLimits { get; set; }

    public bool UsageUnavailable { get; set; }

    public IReadOnlyDictionary<string, RateLimitInfo> RateLimitsByLimitId { get; set; } =
        new Dictionary<string, RateLimitInfo>();
}

public sealed class ContextCompactionEvent
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string TurnId { get; set; } = string.Empty;

    public string? ItemId { get; set; }

    public bool IsCompleted { get; set; }
}

public sealed class ReviewModeEvent
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string TurnId { get; set; } = string.Empty;

    public string? ItemId { get; set; }

    public ReviewModeChangeKind ChangeKind { get; set; }

    public string? Review { get; set; }
}

public sealed class ThreadGoalEvent
{
    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string? TurnId { get; set; }

    public ThreadGoalInfo? Goal { get; set; }

    public bool IsCleared { get; set; }
}

public sealed class ConversationEvent
{
    public ConversationEventKind Kind { get; set; }

    public TurnCompletionStatus CompletionStatus { get; set; }

    public string? ThreadId { get; set; }

    public string? TurnId { get; set; }

    public string? ItemId { get; set; }

    public string? ItemType { get; set; }

    public string? McpToolCallProgressText { get; set; }

    public string? Text { get; set; }

    public string? PayloadJson { get; set; }

    public bool Truncated { get; set; }

    public string? OverflowFile { get; set; }

    public string? ErrorReason { get; set; }

    public bool? WillRetry { get; set; }

    public long? StartedAtMs { get; set; }

    public long? CompletedAtMs { get; set; }

    public long? ContentTokenCount { get; set; }

    public TurnPlanSnapshot? Plan { get; set; }

    public TurnPlanDeltaEvent? PlanDelta { get; set; }

    public AppServerNotice? Notice { get; set; }

    public IReadOnlyList<ArtifactPart> Parts { get; set; } = Array.Empty<ArtifactPart>();

    public bool IsAgentMessage { get; set; }

    public AgentMessageDisplayDecision? AgentMessageDisplayDecision { get; set; }

    public MessageFileEnvironment? FileEnvironment { get; set; }
    public ThreadHistoryPromptKind PromptKind { get; set; }

    public string? PromptSourceThreadId { get; set; }

    public bool IsSteer { get; set; }
}

public sealed class ApprovalRequest
{
    public string RequestId { get; set; } = string.Empty;

    public string Method { get; set; } = string.Empty;

    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string TurnId { get; set; } = string.Empty;

    public string? ItemId { get; set; }

    public ApprovalRiskCategory Risk { get; set; }

    public string RiskKey { get; set; } = string.Empty;

    public string DisplayText { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public bool IsPolicyBlocked { get; set; }

    public string? PolicyBlockReason { get; set; }

    public IReadOnlyList<ApprovalDecision> AvailableDecisions { get; set; } = Array.Empty<ApprovalDecision>();

    public IReadOnlyList<ApprovalChoice> Choices { get; set; } = Array.Empty<ApprovalChoice>();

    public bool IsHumanCommand { get; set; }

    public bool IsAdditionalApproval { get; set; }

    public DateTimeOffset? ExpiresAtUtc { get; set; }
}

public sealed class ResolveApprovalRequest : OwnerScopedRequest
{
    public string RequestId { get; set; } = string.Empty;

    public ApprovalDecision Decision { get; set; }

    public string? ChoiceId { get; set; }
}

public sealed class ApprovalAuditRecord
{
    public string RequestId { get; set; } = string.Empty;

    public ApprovalAuditAction Action { get; set; }

    public ApprovalRiskCategory Risk { get; set; }

    public ApprovalScope Scope { get; set; }

    public string DisplayText { get; set; } = string.Empty;

    public string? ThreadId { get; set; }

    public string? TurnId { get; set; }
}

// Plain classes (no [DataContract]) so StreamJsonRpc/Newtonsoft serializes every public
// property by default, matching ApprovalRequest. These cross only the worker RPC boundary;
// the Remote-UI-bound types are the UserInput*ViewModel classes in the Extension project.
public sealed class UserInputRequest
{
    public string RequestId { get; set; } = string.Empty;

    [DataMember] public string ThreadId { get; set; } = string.Empty;

    public string TurnId { get; set; } = string.Empty;

    public string? ItemId { get; set; }

    public bool IsBlocking { get; set; }

    public IReadOnlyList<UserInputQuestion> Questions { get; set; } = Array.Empty<UserInputQuestion>();
}

public sealed class UserInputQuestion
{
    public string Id { get; set; } = string.Empty;

    public string Header { get; set; } = string.Empty;

    public string Question { get; set; } = string.Empty;

    public bool IsOther { get; set; }

    public IReadOnlyList<UserInputOption> Options { get; set; } = Array.Empty<UserInputOption>();
}

public sealed class UserInputOption
{
    public string OptionId { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;
}

public sealed class ResolveUserInputRequest : OwnerScopedRequest
{
    public string RequestId { get; set; } = string.Empty;

    public UserInputAction Action { get; set; } = UserInputAction.Submit;

    public IDictionary<string, UserInputAnswer> Answers { get; set; } = new Dictionary<string, UserInputAnswer>();
}

public interface ICodexWorkerObserver
{
    [JsonRpcMethod("observer/stateChanged")]
    Task OnStateChangedAsync(WorkerNotification<WorkerStatus> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/accountChanged")]
    Task OnAccountChangedAsync(WorkerNotification<AccountStatus> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/conversationEvent")]
    Task OnConversationEventAsync(WorkerNotification<ConversationEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/threadReadStateChanged")]
    Task OnThreadReadStateChangedAsync(WorkerNotification<ThreadReadStateChangedEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/threadHistoryChanged")]
    Task OnThreadHistoryChangedAsync(WorkerNotification<ThreadHistoryChangedEvent> notification, CancellationToken cancellationToken)
        => Task.CompletedTask;

    [JsonRpcMethod("observer/threadSearchPartial")]
    Task OnThreadSearchPartialAsync(WorkerNotification<ThreadSearchPartialEvent> notification, CancellationToken cancellationToken)
        => Task.CompletedTask;

    [JsonRpcMethod("observer/approvalRequested")]
    Task OnApprovalRequestedAsync(WorkerNotification<ApprovalRequest> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/approvalResolved")]
    Task OnApprovalResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/approvalAudit")]
    Task OnApprovalAuditAsync(WorkerNotification<ApprovalAuditRecord> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/userInputRequested")]
    Task OnUserInputRequestedAsync(WorkerNotification<UserInputRequest> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/userInputResolved")]
    Task OnUserInputResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/permissionRequested")]
    Task OnPermissionRequestedAsync(WorkerNotification<PermissionRequest> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/permissionResolved")]
    Task OnPermissionResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/mcpElicitationRequested")]
    Task OnMcpElicitationRequestedAsync(WorkerNotification<McpElicitationRequest> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/mcpElicitationResolved")]
    Task OnMcpElicitationResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/unsupportedInteraction")]
    Task OnUnsupportedInteractionAsync(WorkerNotification<UnsupportedInteractionNotice> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/workspaceAnnouncementsChanged")]
    Task OnWorkspaceAnnouncementsChangedAsync(WorkerNotification<ManagedWorkspaceAnnouncements> notification, CancellationToken cancellationToken)
        => Task.CompletedTask;

    [JsonRpcMethod("observer/interactionAuthStatusChanged")]
    Task OnInteractionAuthStatusChangedAsync(WorkerNotification<InteractionAuthStatus> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/contextCompacted")]
    Task OnContextCompactedAsync(WorkerNotification<ContextCompactionEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/reviewModeChanged")]
    Task OnReviewModeChangedAsync(WorkerNotification<ReviewModeEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/threadGoalChanged")]
    Task OnThreadGoalChangedAsync(WorkerNotification<ThreadGoalEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/rateLimitsChanged")]
    Task OnRateLimitsChangedAsync(WorkerNotification<RateLimitsResult> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/skillsChanged")]
    Task OnSkillsChangedAsync(WorkerNotification<SkillsChangedEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/threadAttachmentUpdated")]
    Task OnThreadAttachmentUpdatedAsync(WorkerNotification<ThreadAttachmentUpdatedEvent> notification, CancellationToken cancellationToken);

    [JsonRpcMethod("observer/windowsSandboxSetupChanged")]
    Task OnWindowsSandboxSetupChangedAsync(WorkerNotification<WindowsSandboxSetupCompletedEvent> notification, CancellationToken cancellationToken);
}

public interface ICodexWorkerClient
{
    [JsonRpcMethod("worker/connect")]
    Task<WorkerStatus> ConnectAsync(WorkerOptions options, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/managed-startup/login")]
    Task<WorkerStatus> StartManagedStartupLoginAsync(ManagedStartupRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/managed-startup/cancel")]
    Task<WorkerStatus> CancelManagedStartupLoginAsync(ManagedStartupRequest request, CancellationToken cancellationToken);

    // Restarts the Worker-owned local app-server process. Refused for a remote target.
    [JsonRpcMethod("worker/restart")]
    Task<WorkerStatus> RestartAsync(LocalRestartRequest request, CancellationToken cancellationToken);

    // Closes and reopens only the Worker-owned remote socket. Never stops the external server.
    [JsonRpcMethod("worker/reconnect")]
    Task<WorkerStatus> ReconnectAsync(RemoteReconnectRequest request, CancellationToken cancellationToken);

    // Unauthenticated root health/ready probes. Never changes connection state.
    [JsonRpcMethod("worker/connection/diagnose")]
    Task<ConnectionDiagnosticsResult> DiagnoseConnectionAsync(ConnectionDiagnosticsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/status")]
    Task<WorkerStatus> GetStatusAsync(CancellationToken cancellationToken);

    [JsonRpcMethod("worker/workspaceAnnouncements/read")]
    Task<ManagedWorkspaceAnnouncements> GetWorkspaceAnnouncementsAsync(GetWorkspaceAnnouncementsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/workspaceAnnouncements/validateDismissal")]
    Task<bool> ValidateWorkspaceAnnouncementDismissalAsync(DismissWorkspaceAnnouncementRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/gatewayWorkspaceAnnouncement/read")]
    Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(GetGatewayWorkspaceAnnouncementRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/gatewayWorkspaceAnnouncement/dismiss")]
    Task<bool> DismissGatewayWorkspaceAnnouncementAsync(DismissGatewayWorkspaceAnnouncementRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/status")]
    Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/login/start")]
    Task<StartAccountLoginResult> StartAccountLoginAsync(StartAccountLoginRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/logout")]
    Task<AccountStatus> LogoutAccountAsync(LogoutAccountRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/workspaces/list")]
    Task<ListWorkspacesResult> ListWorkspacesAsync(ListWorkspacesRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/workspace/switch")]
    Task<SwitchWorkspaceResult> SwitchWorkspaceAsync(SwitchWorkspaceRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/workspace/cancelLogin")]
    Task<SwitchWorkspaceResult> CancelWorkspaceLoginAsync(CancelWorkspaceLoginRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/memory/read")]
    Task<ThreadMemoryResult> GetThreadMemoryAsync(GetThreadMemoryRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/start")]
    Task<ThreadSummary> StartThreadAsync(StartThreadRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/resume")]
    Task<ThreadSummary> ResumeThreadAsync(ResumeThreadRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/list")]
    Task<ThreadPage> ListThreadsAsync(ListThreadsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/sections/list")]
    Task<ThreadSectionsResult> ListThreadSectionsAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ThreadSectionsResult());

    [JsonRpcMethod("worker/thread/archive")]
    Task<ThreadMutationResult> ArchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    [JsonRpcMethod("worker/thread/unarchive")]
    Task<ThreadMutationResult> UnarchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    [JsonRpcMethod("worker/thread/delete")]
    Task<ThreadMutationResult> DeleteThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    [JsonRpcMethod("worker/thread/revert")]
    Task<ThreadMutationResult> RevertThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    [JsonRpcMethod("worker/thread/search")]
    Task<ThreadSearchResult> SearchThreadsAsync(ThreadSearchRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ThreadSearchResult { IsSupported = false });

    [JsonRpcMethod("worker/threads/scopes")]
    Task<ThreadListScopesResult> GetThreadListScopesAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/read")]
    Task<ThreadReadResult> ReadThreadAsync(ReadThreadRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/readState/update")]
    Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(UpdateThreadReadStateRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/turns/list")]
    Task<ThreadTurnsPage> ListThreadTurnsAsync(ListThreadTurnsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/items/list")]
    Task<ThreadItemsPage> ListThreadItemsAsync(ListThreadItemsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/attachments/list")]
    Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(ListThreadAttachmentsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/attachments/add")]
    Task<SavedAttachmentMutationResult> AddSavedAttachmentAsync(SavedAttachmentAddRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/attachments/remove")]
    Task<SavedAttachmentMutationResult> RemoveSavedAttachmentAsync(SavedAttachmentRemoveRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/models/list")]
    Task<ListModelsResult> ListModelsAsync(ListModelsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/modelProviders/list")]
    Task<ListModelProvidersResult> ListModelProvidersAsync(ListModelProvidersRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/modelProviders/default/set")]
    Task<ListModelProvidersResult> SetDefaultModelProviderAsync(SetDefaultModelProviderRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/permissionProfiles/list")]
    Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(ListPermissionProfilesRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/artifact/action")]
    Task<ArtifactActionResult> ResolveArtifactActionAsync(ArtifactActionRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/command/prepare")]
    Task<ShellCommandPrepareResult> PrepareShellCommandAsync(ShellCommandPrepareRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/command/execute")]
    Task<ShellCommandExecuteResult> ExecuteShellCommandAsync(ShellCommandExecuteRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/windowsSandbox/readiness")]
    Task<WindowsSandboxReadinessResult> GetWindowsSandboxReadinessAsync(WindowsSandboxReadinessRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/windowsSandbox/setup/start")]
    Task<WindowsSandboxSetupStartResult> StartWindowsSandboxSetupAsync(WindowsSandboxSetupStartRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/turn/start")]
    Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/turn/steer")]
    Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/turn/interrupt")]
    Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/compact")]
    Task<CompactThreadResult> CompactThreadAsync(CompactThreadRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/review/start")]
    Task<StartReviewResult> StartReviewAsync(StartReviewRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/fork")]
    Task<ForkThreadResult> ForkThreadAsync(ForkThreadRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/goal/get")]
    Task<ThreadGoalResult> GetThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/goal/set")]
    Task<ThreadGoalResult> SetThreadGoalAsync(SetThreadGoalRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/goal/clear")]
    Task<ThreadGoalResult> ClearThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/thread/goal/stop")]
    Task<StopThreadGoalResult> StopThreadGoalAsync(StopThreadGoalRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/mcp/list")]
    Task<McpServerListResult> ListMcpServersAsync(ListMcpServersRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/skills/list")]
    Task<ListSkillsResult> ListSkillsAsync(ListSkillsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/feedback/upload")]
    Task<UploadFeedbackResult> UploadFeedbackAsync(UploadFeedbackRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/feedback/save")]
    Task<SaveFeedbackResult> SaveFeedbackAsync(SaveFeedbackRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/presets/list")]
    Task<ListPresetsResult> ListPresetsAsync(ListPresetsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/presets/write")]
    Task<WritePresetResult> WritePresetAsync(WritePresetRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/config/reasoningSummary/read")]
    Task<ReasoningSummarySettingResult> ReadReasoningSummaryAsync(ReadReasoningSummaryRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/config/reasoningSummary/write")]
    Task<ReasoningSummarySettingResult> SetReasoningSummaryAsync(SetReasoningSummaryRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/rateLimits")]
    Task<RateLimitsResult> GetRateLimitsAsync(GetRateLimitsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/worktree/changes")]
    Task<WorktreeChangesResult> GetWorktreeChangesAsync(GetWorktreeChangesRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/diagnostics/network")]
    Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(RunNetworkDiagnosticsRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/account/threadUsage")]
    Task<ThreadUsageResult> GetThreadUsageAsync(GetThreadUsageRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/approval/resolve")]
    Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/userInput/resolve")]
    Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/permissionSelection/resolve")]
    Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/mcpElicitation/resolve")]
    Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/gatewayOAuth/read")]
    Task<InteractionAuthStatus> ReadGatewayOAuthAsync(ReadGatewayOAuthRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/gatewayOAuth/login")]
    Task<InteractionAuthStatus> LoginGatewayOAuthAsync(LoginGatewayOAuthRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/gatewayOAuth/cancel")]
    Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancelGatewayOAuthRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/authorizationUrl/open")]
    Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/mcpOAuth/start")]
    Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(StartMcpOAuthLoginRequest request, CancellationToken cancellationToken);

    [JsonRpcMethod("worker/mcpOAuth/dismiss")]
    Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken);
}
