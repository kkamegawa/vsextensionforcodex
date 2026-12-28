using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility.Documents;
using StreamJsonRpc;
using JoinableTaskContext = Microsoft.VisualStudio.Threading.JoinableTaskContext;
using ReentrantSemaphore = Microsoft.VisualStudio.Threading.ReentrantSemaphore;

namespace Codex.VisualStudio.Extension;

internal static class ExtensionConcurrency
{
    // The OOP Remote UI host has no public Visual Studio main-thread JTF, so all extension gates
    // share the no-op context in production and in direct unit tests.
#pragma warning disable VSTHRD012
    private static readonly JoinableTaskContext joinableTaskContext = JoinableTaskContext.CreateNoOpContext();
#pragma warning restore VSTHRD012

    public static ReentrantSemaphore CreateSemaphore()
        => ReentrantSemaphore.Create(
            initialCount: 1,
            joinableTaskContext: joinableTaskContext,
            mode: ReentrantSemaphore.ReentrancyMode.NotRecognized);
}

internal partial interface IWorkerBridge : IAsyncDisposable
{
    event Action<WorkerRecoveryFailureKind>? ConnectionLost;

    event Func<WorkerNotification<WorkerStatus>, Task>? StateChanged;

    event Func<WorkerNotification<AccountStatus>, Task>? AccountChanged;

    event Func<WorkerNotification<ConversationEvent>, Task>? ConversationEventReceived;

    event Func<WorkerNotification<ThreadReadStateChangedEvent>, Task>? ThreadReadStateChanged;

    event Func<WorkerNotification<ThreadSearchPartialEvent>, Task>? ThreadSearchPartial
    {
        add { }
        remove { }
    }

    event Func<WorkerNotification<ThreadHistoryChangedEvent>, Task>? ThreadHistoryChanged
    {
        add { }
        remove { }
    }

    event Func<WorkerNotification<ThreadAttachmentUpdatedEvent>, Task>? ThreadAttachmentUpdated;

    event Func<WorkerNotification<WindowsSandboxSetupCompletedEvent>, Task>? WindowsSandboxSetupChanged;

    event Func<WorkerNotification<ApprovalRequest>, Task>? ApprovalRequested;

    event Func<WorkerNotification<string>, Task>? ApprovalResolved;

    event Func<WorkerNotification<UserInputRequest>, Task>? UserInputRequested;

    event Func<WorkerNotification<string>, Task>? UserInputResolved;

    event Func<WorkerNotification<PermissionRequest>, Task>? PermissionRequested;

    event Func<WorkerNotification<string>, Task>? PermissionResolved;

    event Func<WorkerNotification<McpElicitationRequest>, Task>? McpElicitationRequested;

    event Func<WorkerNotification<string>, Task>? McpElicitationResolved;

    event Func<WorkerNotification<UnsupportedInteractionNotice>, Task>? UnsupportedInteractionReceived;

    event Func<WorkerNotification<InteractionAuthStatus>, Task>? InteractionAuthStatusChanged;

    event Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task>? WorkspaceAnnouncementsChanged
    {
        add { }
        remove { }
    }

    Task<ManagedWorkspaceAnnouncements> GetWorkspaceAnnouncementsAsync(GetWorkspaceAnnouncementsRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ManagedWorkspaceAnnouncements());

    Task<bool> ValidateWorkspaceAnnouncementDismissalAsync(DismissWorkspaceAnnouncementRequest request, CancellationToken cancellationToken)
        => Task.FromResult(false);

    Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(
        GetGatewayWorkspaceAnnouncementRequest request,
        CancellationToken cancellationToken)
        => Task.FromResult(new GatewayWorkspaceAnnouncementSnapshot());

    Task<bool> DismissGatewayWorkspaceAnnouncementAsync(
        DismissGatewayWorkspaceAnnouncementRequest request,
        CancellationToken cancellationToken)
        => Task.FromResult(false);

    event Func<WorkerNotification<ContextCompactionEvent>, Task>? ContextCompacted;

    event Func<WorkerNotification<ReviewModeEvent>, Task>? ReviewModeChanged;

    event Func<WorkerNotification<ThreadGoalEvent>, Task>? ThreadGoalChanged;

    event Func<WorkerNotification<RateLimitsResult>, Task>? RateLimitsChanged;

    event Func<WorkerNotification<SkillsChangedEvent>, Task>? SkillsChanged;

    event Func<WorkerNotification<ApprovalAuditRecord>, Task>? ApprovalAuditReceived;

    Task<WorkerStatus> ConnectAsync(string workingDirectory, bool experimentalApi, CancellationToken cancellationToken);

    Task<WorkerStatus> StartManagedStartupLoginAsync(ManagedStartupRequest request, CancellationToken cancellationToken)
        => Task.FromException<WorkerStatus>(new NotSupportedException("Managed configuration sign-in is not supported by this Worker bridge."));

    Task<WorkerStatus> CancelManagedStartupLoginAsync(ManagedStartupRequest request, CancellationToken cancellationToken)
        => Task.FromException<WorkerStatus>(new NotSupportedException("Managed configuration sign-in cancellation is not supported by this Worker bridge."));

    Task<WorkerStatus> RestartAsync(LocalRestartRequest request, CancellationToken cancellationToken);

    Task<WorkerStatus> ReconnectAsync(RemoteReconnectRequest request, CancellationToken cancellationToken);

    Task<ConnectionDiagnosticsResult> DiagnoseConnectionAsync(ConnectionDiagnosticsRequest request, CancellationToken cancellationToken);

    Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken);

    Task<ListWorkspacesResult> ListWorkspacesAsync(ListWorkspacesRequest request, CancellationToken cancellationToken);

    Task<SwitchWorkspaceResult> SwitchWorkspaceAsync(SwitchWorkspaceRequest request, CancellationToken cancellationToken);

    Task<SwitchWorkspaceResult> CancelWorkspaceLoginAsync(CancelWorkspaceLoginRequest request, CancellationToken cancellationToken);

    Task<ThreadMemoryResult> GetThreadMemoryAsync(GetThreadMemoryRequest request, CancellationToken cancellationToken);

    Task<StartAccountLoginResult> StartAccountLoginAsync(StartAccountLoginRequest request, CancellationToken cancellationToken);

    Task<AccountStatus> LogoutAccountAsync(LogoutAccountRequest request, CancellationToken cancellationToken);

    Task<ThreadPage> ListThreadsAsync(ListThreadsRequest request, CancellationToken cancellationToken);

    Task<ThreadSectionsResult> ListThreadSectionsAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> ArchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> UnarchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> DeleteThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadMutationResult> RevertThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ThreadSearchResult> SearchThreadsAsync(ThreadSearchRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    Task<ThreadListScopesResult> GetThreadListScopesAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken);

    Task<ThreadReadResult> ReadThreadAsync(ReadThreadRequest request, CancellationToken cancellationToken);

    Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(UpdateThreadReadStateRequest request, CancellationToken cancellationToken);

    Task<ThreadTurnsPage> ListThreadTurnsAsync(ListThreadTurnsRequest request, CancellationToken cancellationToken);

    Task<ThreadItemsPage> ListThreadItemsAsync(ListThreadItemsRequest request, CancellationToken cancellationToken);

    Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(ListThreadAttachmentsRequest request, CancellationToken cancellationToken);

    Task<ArtifactActionResult> ResolveArtifactActionAsync(ArtifactActionRequest request, CancellationToken cancellationToken);

    Task<ShellCommandPrepareResult> PrepareShellCommandAsync(ShellCommandPrepareRequest request, CancellationToken cancellationToken);

    Task<ShellCommandExecuteResult> ExecuteShellCommandAsync(ShellCommandExecuteRequest request, CancellationToken cancellationToken);

    Task<SavedAttachmentMutationResult> AddSavedAttachmentAsync(SavedAttachmentAddRequest request, CancellationToken cancellationToken);

    Task<SavedAttachmentMutationResult> RemoveSavedAttachmentAsync(SavedAttachmentRemoveRequest request, CancellationToken cancellationToken);

    Task<WindowsSandboxReadinessResult> GetWindowsSandboxReadinessAsync(WindowsSandboxReadinessRequest request, CancellationToken cancellationToken);

    Task<WindowsSandboxSetupStartResult> StartWindowsSandboxSetupAsync(WindowsSandboxSetupStartRequest request, CancellationToken cancellationToken);

    Task<ListModelsResult> ListModelsAsync(ListModelsRequest request, CancellationToken cancellationToken);

    Task<ListModelProvidersResult> ListModelProvidersAsync(ListModelProvidersRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ListModelProvidersResult());

    Task<ListModelProvidersResult> SetDefaultModelProviderAsync(SetDefaultModelProviderRequest request, CancellationToken cancellationToken)
        => Task.FromException<ListModelProvidersResult>(new NotSupportedException("Changing the default model provider is not supported by this bridge."));

    Task<ReasoningSummarySettingResult> ReadReasoningSummaryAsync(ReadReasoningSummaryRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ReasoningSummarySettingResult { IsSupported = false });

    Task<ReasoningSummarySettingResult> SetReasoningSummaryAsync(SetReasoningSummaryRequest request, CancellationToken cancellationToken)
        => Task.FromException<ReasoningSummarySettingResult>(new NotSupportedException("Reasoning summary settings are not supported by this bridge."));

    Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(ListPermissionProfilesRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ListPermissionProfilesResult
        {
            IsSupported = false,
            UnavailableReason = "Permission profiles are not available through this bridge.",
        });

    Task<ThreadSummary> StartThreadAsync(StartThreadRequest request, CancellationToken cancellationToken);

    Task<ThreadSummary> ResumeThreadAsync(ResumeThreadRequest request, CancellationToken cancellationToken);

    Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken);

    Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken);

    Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken);

    Task<CompactThreadResult> CompactThreadAsync(CompactThreadRequest request, CancellationToken cancellationToken);

    Task<StartReviewResult> StartReviewAsync(StartReviewRequest request, CancellationToken cancellationToken);

    Task<ForkThreadResult> ForkThreadAsync(ForkThreadRequest request, CancellationToken cancellationToken);

    Task<ThreadGoalResult> GetThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken);

    Task<ThreadGoalResult> SetThreadGoalAsync(SetThreadGoalRequest request, CancellationToken cancellationToken);

    Task<ThreadGoalResult> ClearThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken);

    Task<StopThreadGoalResult> StopThreadGoalAsync(StopThreadGoalRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new StopThreadGoalResult
        {
            IsSupported = false,
            UnavailableReason = "Stopping goals is not available through this bridge.",
        });

    Task<McpServerListResult> ListMcpServersAsync(ListMcpServersRequest request, CancellationToken cancellationToken);

    Task<ListSkillsResult> ListSkillsAsync(ListSkillsRequest request, CancellationToken cancellationToken);

    Task<UploadFeedbackResult> UploadFeedbackAsync(UploadFeedbackRequest request, CancellationToken cancellationToken);

    Task<SaveFeedbackResult> SaveFeedbackAsync(SaveFeedbackRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SaveFeedbackResult
        {
            IsSupported = false,
            UnavailableReason = "Saving a diagnostic ZIP is not available through this bridge.",
        });

    Task<ListPresetsResult> ListPresetsAsync(ListPresetsRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ListPresetsResult
        {
            IsSupported = false,
            UnavailableReason = "Presets are not available through this bridge.",
        });

    Task<WritePresetResult> WritePresetAsync(WritePresetRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new WritePresetResult
        {
            IsSupported = false,
            UnavailableReason = "Presets are not available through this bridge.",
        });

    Task<RateLimitsResult> GetRateLimitsAsync(GetRateLimitsRequest request, CancellationToken cancellationToken);

    Task<ThreadUsageResult> GetThreadUsageAsync(GetThreadUsageRequest request, CancellationToken cancellationToken);

    Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(RunNetworkDiagnosticsRequest request, CancellationToken cancellationToken);

    Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken);

    Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken);

    Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken);

    Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken);

    Task<InteractionAuthStatus> ReadGatewayOAuthAsync(ReadGatewayOAuthRequest request, CancellationToken cancellationToken);

    Task<InteractionAuthStatus> LoginGatewayOAuthAsync(LoginGatewayOAuthRequest request, CancellationToken cancellationToken);

    Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancelGatewayOAuthRequest request, CancellationToken cancellationToken);

    Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken);

    Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(StartMcpOAuthLoginRequest request, CancellationToken cancellationToken);

    Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken);
}

public sealed partial class WorkerBridge : IWorkerBridge, ICodexWorkerObserver
{
    private static readonly TimeSpan ModelListTimeout = TimeSpan.FromSeconds(20);

    internal const int WorkerPipeConnectTimeoutMilliseconds = 30_000;

    private readonly OutputChannel? log;
    private readonly ReentrantSemaphore lifecycleGate = ExtensionConcurrency.CreateSemaphore();
    private Process? process;
    private NamedPipeClientStream? pipe;
    private JsonRpc? rpc;
    private ProcessJobObject? jobObject;
    private CancellationTokenSource? diagnosticsCancellation;
    private Task? diagnosticsTask;
    private int disposed;
    private int stopping;
    private int connectionLossReported;

    public WorkerBridge(OutputChannel? outputChannel = null)
    {
        log = outputChannel;
    }

    public event Action<WorkerRecoveryFailureKind>? ConnectionLost;

    public event Func<WorkerNotification<WorkerStatus>, Task>? StateChanged;

    public event Func<WorkerNotification<AccountStatus>, Task>? AccountChanged;

    public event Func<WorkerNotification<ConversationEvent>, Task>? ConversationEventReceived;

    public event Func<WorkerNotification<ThreadReadStateChangedEvent>, Task>? ThreadReadStateChanged;

    public event Func<WorkerNotification<ThreadSearchPartialEvent>, Task>? ThreadSearchPartial;

    public event Func<WorkerNotification<ThreadHistoryChangedEvent>, Task>? ThreadHistoryChanged;

    public event Func<WorkerNotification<ThreadAttachmentUpdatedEvent>, Task>? ThreadAttachmentUpdated;

    public event Func<WorkerNotification<WindowsSandboxSetupCompletedEvent>, Task>? WindowsSandboxSetupChanged;

    public event Func<WorkerNotification<ApprovalRequest>, Task>? ApprovalRequested;

    public event Func<WorkerNotification<string>, Task>? ApprovalResolved;

    public event Func<WorkerNotification<UserInputRequest>, Task>? UserInputRequested;

    public event Func<WorkerNotification<string>, Task>? UserInputResolved;

    public event Func<WorkerNotification<PermissionRequest>, Task>? PermissionRequested;

    public event Func<WorkerNotification<string>, Task>? PermissionResolved;

    public event Func<WorkerNotification<McpElicitationRequest>, Task>? McpElicitationRequested;

    public event Func<WorkerNotification<string>, Task>? McpElicitationResolved;

    public event Func<WorkerNotification<UnsupportedInteractionNotice>, Task>? UnsupportedInteractionReceived;

    public event Func<WorkerNotification<InteractionAuthStatus>, Task>? InteractionAuthStatusChanged;

    public event Func<WorkerNotification<ManagedWorkspaceAnnouncements>, Task>? WorkspaceAnnouncementsChanged;

    public event Func<WorkerNotification<ContextCompactionEvent>, Task>? ContextCompacted;

    public event Func<WorkerNotification<ReviewModeEvent>, Task>? ReviewModeChanged;

    public event Func<WorkerNotification<ThreadGoalEvent>, Task>? ThreadGoalChanged;

    public event Func<WorkerNotification<RateLimitsResult>, Task>? RateLimitsChanged;

    public event Func<WorkerNotification<SkillsChangedEvent>, Task>? SkillsChanged;

    public event Func<WorkerNotification<ApprovalAuditRecord>, Task>? ApprovalAuditReceived;

    public async Task<WorkerStatus> ConnectAsync(string workingDirectory, bool experimentalApi, CancellationToken cancellationToken)
    {
        ExtensionDiagnostics.Write("Worker connect invocation starting");
        await EnsureWorkerStartedAsync(cancellationToken).ConfigureAwait(false);

        ExtensionSettings settings = ExtensionSettings.Load();
        string[] duplicateNames = settings.RemoteProfiles
            .Where(static profile => profile.Enabled)
            .GroupBy(profile => profile.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToArray();
        if (duplicateNames.Length > 0)
        {
            throw new InvalidOperationException("Enabled remote profile names must be unique.");
        }

        RemoteConnectionProfile? remote = settings.RemoteProfiles
            .FirstOrDefault(profile => profile.Enabled
                && string.Equals(profile.Name, settings.SelectedRemoteProfileName, StringComparison.Ordinal));

        WorkerStatus result = await RequireRpc().InvokeWithCancellationAsync<WorkerStatus>(
            "worker/connect",
            new object[]
            {
                new WorkerOptions
                {
                    CodexPath = "codex",
                    WorkingDirectory = workingDirectory,
                    ExtensionVersion = "0.1.0",
                    ExperimentalApi = experimentalApi,
                    WindowsSandboxBackend = remote is null
                        ? WindowsSandboxBackendCatalog.Find(settings.WindowsSandboxBackendId).Preference
                        : WindowsSandboxBackendPreference.FollowCodexConfig,
                    RemoteEndpoint = remote?.Endpoint,
                    RemoteTokenFilePath = remote?.TokenFilePath,
                    LocalRoot = remote?.LocalRoot,
                    ServerRoot = remote?.ServerRoot,
                    RemoteProfileName = remote?.Name,
                    RemoteProfileFingerprint = remote?.ComputeFingerprint(),
                },
            },
            cancellationToken).ConfigureAwait(false);
        ExtensionDiagnostics.Write($"Worker connect invocation completed state={result.State}");
        return result;
    }

    public Task<WorkerStatus> StartManagedStartupLoginAsync(
        ManagedStartupRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WorkerStatus>(
            "worker/managed-startup/login",
            new object[] { request },
            cancellationToken);

    public Task<WorkerStatus> CancelManagedStartupLoginAsync(
        ManagedStartupRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WorkerStatus>(
            "worker/managed-startup/cancel",
            new object[] { request },
            cancellationToken);

    public Task<WorkerStatus> RestartAsync(LocalRestartRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WorkerStatus>("worker/restart", new object[] { request }, cancellationToken);

    public Task<WorkerStatus> ReconnectAsync(RemoteReconnectRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WorkerStatus>("worker/reconnect", new object[] { request }, cancellationToken);

    // Health diagnosis is available before the first connection, so it starts the Worker if
    // needed. It never connects the app-server or reads a token.
    public async Task<ConnectionDiagnosticsResult> DiagnoseConnectionAsync(
        ConnectionDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureWorkerStartedAsync(cancellationToken).ConfigureAwait(false);
        return await RequireRpc().InvokeWithCancellationAsync<ConnectionDiagnosticsResult>(
            "worker/connection/diagnose",
            new object[] { request },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ManagedWorkspaceAnnouncements> GetWorkspaceAnnouncementsAsync(GetWorkspaceAnnouncementsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ManagedWorkspaceAnnouncements>("worker/workspaceAnnouncements/read", new object[] { request }, cancellationToken);

    public Task<bool> ValidateWorkspaceAnnouncementDismissalAsync(DismissWorkspaceAnnouncementRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<bool>("worker/workspaceAnnouncements/validateDismissal", new object[] { request }, cancellationToken);

    public Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(
        GetGatewayWorkspaceAnnouncementRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<GatewayWorkspaceAnnouncementSnapshot>(
            "worker/gatewayWorkspaceAnnouncement/read",
            new object[] { request },
            cancellationToken);

    public Task<bool> DismissGatewayWorkspaceAnnouncementAsync(
        DismissGatewayWorkspaceAnnouncementRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<bool>(
            "worker/gatewayWorkspaceAnnouncement/dismiss",
            new object[] { request },
            cancellationToken);

    public Task<AccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<AccountStatus>("worker/account/status", Array.Empty<object>(), cancellationToken);

    public async Task<StartAccountLoginResult> StartAccountLoginAsync(StartAccountLoginRequest request, CancellationToken cancellationToken)
    {
        ExtensionDiagnostics.Write("worker/account/login/start invocation starting");
        try
        {
            StartAccountLoginResult result = await RequireRpc().InvokeWithCancellationAsync<StartAccountLoginResult>(
                "worker/account/login/start",
                new object[] { request },
                cancellationToken).ConfigureAwait(false);
            ExtensionDiagnostics.Write($"worker/account/login/start invocation completed state={result.Status.State}");
            return result;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("worker/account/login/start invocation failed", ex);
            throw;
        }
    }

    public async Task<AccountStatus> LogoutAccountAsync(LogoutAccountRequest request, CancellationToken cancellationToken)
    {
        ExtensionDiagnostics.Write("worker/account/logout invocation starting");
        try
        {
            AccountStatus result = await RequireRpc().InvokeWithCancellationAsync<AccountStatus>(
                "worker/account/logout",
                new object[] { request },
                cancellationToken).ConfigureAwait(false);
            ExtensionDiagnostics.Write($"worker/account/logout invocation completed state={result.State}");
            return result;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("worker/account/logout invocation failed", ex);
            throw;
        }
    }

    public Task<ThreadPage> ListThreadsAsync(ListThreadsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadPage>("worker/thread/list", new object[] { request }, cancellationToken);

    public Task<ThreadSectionsResult> ListThreadSectionsAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadSectionsResult>("worker/thread/sections/list", new object[] { request }, cancellationToken);

    public Task<ThreadMutationResult> ArchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadMutationResult>("worker/thread/archive", new object[] { request }, cancellationToken);

    public Task<ThreadMutationResult> UnarchiveThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadMutationResult>("worker/thread/unarchive", new object[] { request }, cancellationToken);

    public Task<ThreadMutationResult> DeleteThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadMutationResult>("worker/thread/delete", new object[] { request }, cancellationToken);

    public Task<ThreadMutationResult> RevertThreadAsync(ThreadMutationRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadMutationResult>("worker/thread/revert", new object[] { request }, cancellationToken);

    public Task<ThreadSearchResult> SearchThreadsAsync(ThreadSearchRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadSearchResult>("worker/thread/search", new object[] { request }, cancellationToken);

    public Task<ThreadListScopesResult> GetThreadListScopesAsync(GetThreadListScopesRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadListScopesResult>("worker/threads/scopes", new object[] { request }, cancellationToken);

    public Task<ThreadReadResult> ReadThreadAsync(ReadThreadRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadReadResult>(
            "worker/thread/read",
            new object[] { request },
            cancellationToken);

    public Task<UpdateThreadReadStateResult> UpdateThreadReadStateAsync(
        UpdateThreadReadStateRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<UpdateThreadReadStateResult>(
            "worker/thread/readState/update",
            new object[] { request },
            cancellationToken);

    public Task<ThreadTurnsPage> ListThreadTurnsAsync(ListThreadTurnsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadTurnsPage>(
            "worker/thread/turns/list",
            new object[] { request },
            cancellationToken);

    public Task<ThreadItemsPage> ListThreadItemsAsync(ListThreadItemsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadItemsPage>(
            "worker/thread/items/list",
            new object[] { request },
            cancellationToken);

    public Task<ThreadAttachmentsPage> ListThreadAttachmentsAsync(ListThreadAttachmentsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadAttachmentsPage>(
            "worker/thread/attachments/list",
            new object[] { request },
            cancellationToken);

    public Task<ArtifactActionResult> ResolveArtifactActionAsync(ArtifactActionRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ArtifactActionResult>("worker/artifact/action", new object[] { request }, cancellationToken);

    public Task<ShellCommandPrepareResult> PrepareShellCommandAsync(ShellCommandPrepareRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ShellCommandPrepareResult>("worker/command/prepare", new object[] { request }, cancellationToken);

    public Task<ShellCommandExecuteResult> ExecuteShellCommandAsync(ShellCommandExecuteRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ShellCommandExecuteResult>("worker/command/execute", new object[] { request }, cancellationToken);

    public Task<SavedAttachmentMutationResult> AddSavedAttachmentAsync(SavedAttachmentAddRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<SavedAttachmentMutationResult>("worker/thread/attachments/add", new object[] { request }, cancellationToken);

    public Task<SavedAttachmentMutationResult> RemoveSavedAttachmentAsync(SavedAttachmentRemoveRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<SavedAttachmentMutationResult>("worker/thread/attachments/remove", new object[] { request }, cancellationToken);

    public Task<WindowsSandboxReadinessResult> GetWindowsSandboxReadinessAsync(WindowsSandboxReadinessRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WindowsSandboxReadinessResult>("worker/windowsSandbox/readiness", new object[] { request }, cancellationToken);

    public Task<WindowsSandboxSetupStartResult> StartWindowsSandboxSetupAsync(WindowsSandboxSetupStartRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WindowsSandboxSetupStartResult>("worker/windowsSandbox/setup/start", new object[] { request }, cancellationToken);

    public async Task<ListModelsResult> ListModelsAsync(ListModelsRequest request, CancellationToken cancellationToken)
    {
        ExtensionDiagnostics.Write("worker/models/list invocation starting");
        using var timeout = new CancellationTokenSource(ModelListTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            ListModelsResult result = await RequireRpc().InvokeWithCancellationAsync<ListModelsResult>(
                "worker/models/list",
                new object[] { request },
                linked.Token).ConfigureAwait(false);
            ExtensionDiagnostics.Write($"worker/models/list invocation completed count={result.Models.Count}");
            return result;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            ExtensionDiagnostics.Write("worker/models/list invocation timed out", ex);
            throw new TimeoutException("The Codex Worker did not complete model discovery in time.", ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            ExtensionDiagnostics.Write("worker/models/list invocation canceled", ex);
            throw;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("worker/models/list invocation failed", ex);
            throw;
        }
    }

    public Task<ListModelProvidersResult> ListModelProvidersAsync(ListModelProvidersRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ListModelProvidersResult>(
            "worker/modelProviders/list",
            new object[] { request },
            cancellationToken);

    public Task<ListModelProvidersResult> SetDefaultModelProviderAsync(SetDefaultModelProviderRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ListModelProvidersResult>(
            "worker/modelProviders/default/set",
            new object[] { request },
            cancellationToken);

    public Task<ReasoningSummarySettingResult> ReadReasoningSummaryAsync(ReadReasoningSummaryRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ReasoningSummarySettingResult>(
            "worker/config/reasoningSummary/read",
            new object[] { request },
            cancellationToken);

    public Task<ReasoningSummarySettingResult> SetReasoningSummaryAsync(SetReasoningSummaryRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ReasoningSummarySettingResult>(
            "worker/config/reasoningSummary/write",
            new object[] { request },
            cancellationToken);

    public Task<ListPermissionProfilesResult> ListPermissionProfilesAsync(ListPermissionProfilesRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ListPermissionProfilesResult>(
            "worker/permissionProfiles/list",
            new object[] { request },
            cancellationToken);

    public Task<ThreadSummary> StartThreadAsync(StartThreadRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadSummary>("worker/thread/start", new object[] { request }, cancellationToken);

    public Task<ThreadSummary> ResumeThreadAsync(ResumeThreadRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadSummary>("worker/thread/resume", new object[] { request }, cancellationToken);

    public Task<string> StartTurnAsync(StartTurnRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<string>("worker/turn/start", new object[] { request }, cancellationToken);

    public Task<string> SteerTurnAsync(SteerTurnRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<string>("worker/turn/steer", new object[] { request }, cancellationToken);

    public Task InterruptTurnAsync(InterruptTurnRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync("worker/turn/interrupt", new object[] { request }, cancellationToken);

    public Task<CompactThreadResult> CompactThreadAsync(CompactThreadRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<CompactThreadResult>(
            "worker/thread/compact",
            new object[] { request },
            cancellationToken);

    public Task<StartReviewResult> StartReviewAsync(StartReviewRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<StartReviewResult>(
            "worker/review/start",
            new object[] { request },
            cancellationToken);

    public Task<ListSkillsResult> ListSkillsAsync(ListSkillsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ListSkillsResult>(
            "worker/skills/list",
            new object[] { request },
            cancellationToken);

    public Task<ForkThreadResult> ForkThreadAsync(ForkThreadRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ForkThreadResult>(
            "worker/thread/fork",
            new object[] { request },
            cancellationToken);

    public Task<ThreadGoalResult> GetThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadGoalResult>(
            "worker/thread/goal/get",
            new object[] { request },
            cancellationToken);

    public Task<ThreadGoalResult> SetThreadGoalAsync(SetThreadGoalRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadGoalResult>(
            "worker/thread/goal/set",
            new object[] { request },
            cancellationToken);

    public Task<ThreadGoalResult> ClearThreadGoalAsync(ThreadGoalRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadGoalResult>(
            "worker/thread/goal/clear",
            new object[] { request },
            cancellationToken);

    public Task<StopThreadGoalResult> StopThreadGoalAsync(StopThreadGoalRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<StopThreadGoalResult>(
            "worker/thread/goal/stop",
            new object[] { request },
            cancellationToken);

    public Task<McpServerListResult> ListMcpServersAsync(ListMcpServersRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<McpServerListResult>(
            "worker/mcp/list",
            new object[] { request },
            cancellationToken);

    public Task<UploadFeedbackResult> UploadFeedbackAsync(UploadFeedbackRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<UploadFeedbackResult>(
            "worker/feedback/upload",
            new object[] { request },
            cancellationToken);

    public Task<SaveFeedbackResult> SaveFeedbackAsync(SaveFeedbackRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<SaveFeedbackResult>(
            "worker/feedback/save",
            new object[] { request },
            cancellationToken);

    public Task<ListPresetsResult> ListPresetsAsync(ListPresetsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ListPresetsResult>(
            "worker/presets/list",
            new object[] { request },
            cancellationToken);

    public Task<WritePresetResult> WritePresetAsync(WritePresetRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WritePresetResult>(
            "worker/presets/write",
            new object[] { request },
            cancellationToken);

    public Task<RateLimitsResult> GetRateLimitsAsync(GetRateLimitsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<RateLimitsResult>(
            "worker/account/rateLimits",
            new object[] { request },
            cancellationToken);

    public Task<NetworkDiagnosticsResult> RunNetworkDiagnosticsAsync(RunNetworkDiagnosticsRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<NetworkDiagnosticsResult>(
            "worker/diagnostics/network",
            new object[] { request },
            cancellationToken);

    public Task<ThreadUsageResult> GetThreadUsageAsync(GetThreadUsageRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<ThreadUsageResult>(
            "worker/account/threadUsage",
            new object[] { request },
            cancellationToken);

    public Task ResolveApprovalAsync(ResolveApprovalRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync("worker/approval/resolve", new object[] { request }, cancellationToken);

    public Task ResolveUserInputAsync(ResolveUserInputRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync("worker/userInput/resolve", new object[] { request }, cancellationToken);

    public Task ResolvePermissionSelectionAsync(ResolvePermissionSelectionRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync("worker/permissionSelection/resolve", new object[] { request }, cancellationToken);

    public Task ResolveMcpElicitationAsync(ResolveMcpElicitationRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync("worker/mcpElicitation/resolve", new object[] { request }, cancellationToken);

    public Task<InteractionAuthStatus> ReadGatewayOAuthAsync(ReadGatewayOAuthRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<InteractionAuthStatus>(
            "worker/gatewayOAuth/read",
            new object[] { request },
            cancellationToken);

    public Task<InteractionAuthStatus> LoginGatewayOAuthAsync(LoginGatewayOAuthRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<InteractionAuthStatus>(
            "worker/gatewayOAuth/login",
            new object[] { request },
            cancellationToken);

    public Task<InteractionAuthStatus> CancelGatewayOAuthAsync(CancelGatewayOAuthRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<InteractionAuthStatus>(
            "worker/gatewayOAuth/cancel",
            new object[] { request },
            cancellationToken);

    public Task OpenAuthorizationUrlAsync(OpenAuthorizationUrlRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync(
            "worker/authorizationUrl/open",
            new object[] { request },
            cancellationToken);

    public Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(StartMcpOAuthLoginRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<McpOAuthLoginStatus>(
            "worker/mcpOAuth/start",
            new object[] { request },
            cancellationToken);

    public Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync(
            "worker/mcpOAuth/dismiss",
            new object[] { request },
            cancellationToken);

    public Task OnStateChangedAsync(WorkerNotification<WorkerStatus> notification, CancellationToken cancellationToken)
        => StateChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnAccountChangedAsync(WorkerNotification<AccountStatus> notification, CancellationToken cancellationToken)
        => AccountChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnConversationEventAsync(WorkerNotification<ConversationEvent> notification, CancellationToken cancellationToken)
        => ConversationEventReceived?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnThreadReadStateChangedAsync(
        WorkerNotification<ThreadReadStateChangedEvent> notification,
        CancellationToken cancellationToken)
        => ThreadReadStateChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnThreadSearchPartialAsync(
        WorkerNotification<ThreadSearchPartialEvent> notification,
        CancellationToken cancellationToken)
        => ThreadSearchPartial?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnThreadHistoryChangedAsync(
        WorkerNotification<ThreadHistoryChangedEvent> notification,
        CancellationToken cancellationToken)
        => ThreadHistoryChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnThreadAttachmentUpdatedAsync(
        WorkerNotification<ThreadAttachmentUpdatedEvent> notification,
        CancellationToken cancellationToken)
        => ThreadAttachmentUpdated?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnWindowsSandboxSetupChangedAsync(
        WorkerNotification<WindowsSandboxSetupCompletedEvent> notification,
        CancellationToken cancellationToken)
        => WindowsSandboxSetupChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnApprovalRequestedAsync(WorkerNotification<ApprovalRequest> notification, CancellationToken cancellationToken)
    {
        return ApprovalRequested?.Invoke(notification) ?? Task.CompletedTask;
    }

    public Task OnApprovalResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken)
        => ApprovalResolved?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnUserInputRequestedAsync(WorkerNotification<UserInputRequest> notification, CancellationToken cancellationToken)
        => UserInputRequested?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnUserInputResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken)
        => UserInputResolved?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnPermissionRequestedAsync(WorkerNotification<PermissionRequest> notification, CancellationToken cancellationToken)
        => PermissionRequested?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnPermissionResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken)
        => PermissionResolved?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnMcpElicitationRequestedAsync(WorkerNotification<McpElicitationRequest> notification, CancellationToken cancellationToken)
        => McpElicitationRequested?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnMcpElicitationResolvedAsync(WorkerNotification<string> notification, CancellationToken cancellationToken)
        => McpElicitationResolved?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnUnsupportedInteractionAsync(WorkerNotification<UnsupportedInteractionNotice> notification, CancellationToken cancellationToken)
        => UnsupportedInteractionReceived?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnWorkspaceAnnouncementsChangedAsync(WorkerNotification<ManagedWorkspaceAnnouncements> notification, CancellationToken cancellationToken)
        => WorkspaceAnnouncementsChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnInteractionAuthStatusChangedAsync(WorkerNotification<InteractionAuthStatus> notification, CancellationToken cancellationToken)
        => InteractionAuthStatusChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnContextCompactedAsync(WorkerNotification<ContextCompactionEvent> notification, CancellationToken cancellationToken)
        => ContextCompacted?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnReviewModeChangedAsync(WorkerNotification<ReviewModeEvent> notification, CancellationToken cancellationToken)
        => ReviewModeChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnThreadGoalChangedAsync(WorkerNotification<ThreadGoalEvent> notification, CancellationToken cancellationToken)
        => ThreadGoalChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnRateLimitsChangedAsync(WorkerNotification<RateLimitsResult> notification, CancellationToken cancellationToken)
        => RateLimitsChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnSkillsChangedAsync(WorkerNotification<SkillsChangedEvent> notification, CancellationToken cancellationToken)
        => SkillsChanged?.Invoke(notification) ?? Task.CompletedTask;

    public Task OnApprovalAuditAsync(WorkerNotification<ApprovalAuditRecord> notification, CancellationToken cancellationToken)
        => ApprovalAuditReceived?.Invoke(notification) ?? Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await lifecycleGate.ExecuteAsync(async () =>
        {
            await StopWorkerCoreAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task StopWorkerCoreAsync()
    {
        Interlocked.Exchange(ref stopping, 1);
        ExtensionDiagnostics.WriteEvent("worker/connection", "close_requested", "local");
        CancellationTokenSource? diagnosticsLifetime = Interlocked.Exchange(ref diagnosticsCancellation, null);
        Task? diagnosticsReader = Interlocked.Exchange(ref diagnosticsTask, null);
        JsonRpc? workerRpc = Interlocked.Exchange(ref rpc, null);
        NamedPipeClientStream? workerPipe = Interlocked.Exchange(ref pipe, null);
        Process? workerProcess = Interlocked.Exchange(ref process, null);
        ProcessJobObject? workerJobObject = Interlocked.Exchange(ref jobObject, null);

        try
        {
            if (diagnosticsLifetime is not null)
            {
                await diagnosticsLifetime.CancelAsync().ConfigureAwait(false);
            }

            if (workerRpc is not null)
            {
                workerRpc.Disconnected -= OnRpcDisconnected;
                await Task.Run(workerRpc.Dispose).ConfigureAwait(false);
            }

            if (workerPipe is not null)
            {
                await workerPipe.DisposeAsync().ConfigureAwait(false);
            }
            if (workerProcess is not null)
            {
                workerProcess.Exited -= OnWorkerProcessExited;
                try
                {
                    if (!workerProcess.HasExited)
                    {
                        // Kill the worker together with its descendants (codex app-server and any
                        // cmd.exe processes it spawned) on the normal shutdown path. The job object
                        // assigned in StartWorkerAsync is the safety net for abnormal termination.
                        workerProcess.Kill(entireProcessTree: true);
                        await Task.Run(workerProcess.WaitForExit).ConfigureAwait(false);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    // The process exited between the HasExited check and Kill/WaitForExit.
                    ExtensionDiagnostics.Write("Worker process already exited during disposal", ex);
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    // Kill failed (e.g. the process was already terminating). Disposal must
                    // continue so the process handle and job object are still released.
                    ExtensionDiagnostics.Write("Failed to kill worker process during disposal", ex);
                }
            }

            if (diagnosticsReader is not null)
            {
                await diagnosticsReader.ConfigureAwait(false);
            }
        }
        finally
        {
            diagnosticsLifetime?.Dispose();
            workerProcess?.Dispose();
            workerJobObject?.Dispose();
        }
    }

    private async Task EnsureWorkerStartedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (IsWorkerUsable())
        {
            return;
        }

        await lifecycleGate.ExecuteAsync(async () =>
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (IsWorkerUsable())
            {
                return;
            }

            if (Volatile.Read(ref rpc) is not null)
            {
                // The Worker process exited or its RPC transport closed. Retire the dead
                // transport so an explicit Connect starts a new Worker instead of invoking
                // the stale proxy.
                ExtensionDiagnostics.Write("Retiring stale Worker transport before restart");
                await StopWorkerCoreAsync().ConfigureAwait(false);
            }

            await StartWorkerAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task StartWorkerAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Interlocked.Exchange(ref stopping, 0);
        Interlocked.Exchange(ref connectionLossReported, 0);
        string pipeName = $"Kkamegawa.CodexForVisualStudio.{Guid.NewGuid():N}";
        string assemblyDirectory = Path.GetDirectoryName(typeof(WorkerBridge).Assembly.Location) ?? string.Empty;
        ProcessStartInfo startInfo = CreateWorkerStartInfo(
            assemblyDirectory,
            pipeName,
            RuntimeEnvironment.GetRuntimeDirectory());
        EventDiagnosticsWriter? eventWriter = ExtensionDiagnostics.EventWriter;
        string? correlationKey = null;
        if (eventWriter is not null)
        {
            correlationKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            startInfo.Environment[EventDiagnosticsWriter.CorrelationKeyEnvironmentVariableName] = correlationKey;
        }

        ExtensionDiagnostics.Write($"Worker start requested launcher={Path.GetFileName(startInfo.FileName)} exists={File.Exists(startInfo.FileName)}");
        ExtensionDiagnostics.WriteEvent("worker/connection", "process_start_requested", "outbound");
        process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the Codex worker.");
        process.EnableRaisingEvents = true;
        process.Exited += OnWorkerProcessExited;
        ExtensionDiagnostics.Write($"Worker process started pid={process.Id}");
        ExtensionDiagnostics.WriteEvent("worker/connection", "process_started", "outbound", outcome: "success");

        // Assign the worker (and, implicitly, every descendant process it spawns - codex
        // app-server and any cmd.exe processes) to a job object with
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. This guarantees the whole process tree is
        // terminated when the extension process exits or is force-closed, even if the
        // graceful shutdown in DisposeAsync never runs.
        jobObject = ProcessJobObject.CreateKillOnCloseJob();
        if (jobObject is not null && !jobObject.Assign(process))
        {
            ExtensionDiagnostics.Write("Failed to assign worker process to job object");
            jobObject.Dispose();
            jobObject = null;
        }
        diagnosticsCancellation = new CancellationTokenSource();
        diagnosticsTask = ReadWorkerDiagnosticsAsync(process, diagnosticsCancellation.Token);
        try
        {
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            // A newly installed Worker can start slowly while Visual Studio loads a solution.
            await pipe.ConnectAsync(WorkerPipeConnectTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            ExtensionDiagnostics.Write("Worker pipe connected");
            ExtensionDiagnostics.WriteEvent("worker/connection", "pipe_connected", "local", outcome: "success");
            var workerRpc = eventWriter is null
                ? new JsonRpc(pipe)
                : new JsonRpc(EventDiagnosticsJsonRpcMessageHandler.CreateForStream(pipe, eventWriter, correlationKey, "extension"));
            workerRpc.AddLocalRpcTarget<ICodexWorkerObserver>(this, null);
            workerRpc.Disconnected += OnRpcDisconnected;
            workerRpc.StartListening();
            Volatile.Write(ref rpc, workerRpc);
            ExtensionDiagnostics.Write("Worker RPC listening");
            ExtensionDiagnostics.WriteEvent("worker/connection", "rpc_listening", "local", outcome: "success");
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.WriteEvent("worker/connection", "rpc_setup_failed", "local", outcome: "failed");
            // Connecting to the worker or starting RPC failed after the process (and its
            // job object) were already created. Tear down the partially-started worker so
            // it doesn't linger, then surface the failure to the caller.
            ExtensionDiagnostics.Write("Worker pipe/RPC setup failed; disposing partially-started worker", ex);
            await StopWorkerCoreAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static ProcessStartInfo CreateWorkerStartInfo(
        string assemblyDirectory,
        string pipeName,
        string runtimeDirectory)
    {
        string workerDirectory = Path.Combine(assemblyDirectory, "Worker");
        string workerDll = Path.Combine(workerDirectory, "Codex.VisualStudio.Worker.dll");
        string workerAppHost = Path.Combine(workerDirectory, "Codex.VisualStudio.Worker.exe");
        string dotnetHost = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", "dotnet.exe"));
        bool useDotnetHost = File.Exists(dotnetHost) && File.Exists(workerDll);
        var startInfo = new ProcessStartInfo
        {
            FileName = useDotnetHost ? dotnetHost : workerAppHost,
            UseShellExecute = false,

            // CREATE_NO_WINDOW gives the worker a console that has no window at all (rather
            // than allocating a visible console and hiding it afterwards, which can flash or
            // linger if the hide runs late). codex app-server - and the cmd.exe processes it
            // spawns to run shell commands - inherit this windowless console, so the OS never
            // allocates a new visible console window for any of them. Codex.VisualStudio.Worker
            // also hides its console window at startup as a defensive measure (see HiddenConsole).
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true,
        };
        if (useDotnetHost)
        {
            startInfo.ArgumentList.Add(workerDll);
        }

        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.Environment["CODEX_WORKER_UI_CULTURE"] = CultureInfo.CurrentUICulture.Name;
        return startInfo;
    }

    private async Task ReadWorkerDiagnosticsAsync(Process source, CancellationToken cancellationToken)
    {
        try
        {
            while (await source.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ExtensionDiagnostics.WriteOutputAsync(log, ExtensionDiagnostics.Sanitize(line)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ExtensionDiagnostics.Write("Worker diagnostics stream canceled");
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("Worker diagnostics stream ended", ex);
        }
    }

    private bool IsWorkerUsable()
        => Volatile.Read(ref rpc) is { } current
            && !current.Completion.IsCompleted
            && Volatile.Read(ref connectionLossReported) == 0;

    private JsonRpc RequireRpc()
        => Volatile.Read(ref rpc) ?? throw new WorkerRpcUnavailableException();

    private void OnWorkerProcessExited(object? sender, EventArgs eventArgs)
        => ReportConnectionLost(WorkerRecoveryFailureKind.WorkerProcessExit);

    private void OnRpcDisconnected(object? sender, EventArgs eventArgs)
        => ReportConnectionLost(WorkerRecoveryFailureKind.TransportClosed);

    private void ReportConnectionLost(WorkerRecoveryFailureKind failureKind)
    {
        if (Volatile.Read(ref stopping) != 0 || Interlocked.Exchange(ref connectionLossReported, 1) != 0)
        {
            return;
        }

        ExtensionDiagnostics.Write($"Worker connection lost kind={failureKind}");
        try
        {
            ConnectionLost?.Invoke(failureKind);
        }
        catch (Exception)
        {
            // Connection recovery is best effort; an event consumer must not escape onto
            // the process or JSON-RPC callback thread.
            ExtensionDiagnostics.Write("Worker connection-loss event handler failed");
        }
    }
}

internal sealed class WorkerRpcUnavailableException : InvalidOperationException
{
    public WorkerRpcUnavailableException()
        : base("The Codex Worker RPC connection is unavailable. The request was not dispatched.")
    {
    }
}
