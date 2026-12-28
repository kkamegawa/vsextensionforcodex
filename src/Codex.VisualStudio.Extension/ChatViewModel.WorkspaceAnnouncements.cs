using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using Codex.VisualStudio.Contracts;
using Microsoft.Win32;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private enum AnnouncementSource
    {
        Managed,
        Gateway,
    }

    private sealed record AnnouncementPresentation(
        AnnouncementSource Source,
        string ActionId,
        string SessionKey,
        string? PersistentKey,
        string Title,
        string Message,
        bool IsStale,
        string? GatewayScopeId = null,
        string? GatewayMessageId = null);

    private readonly object announcementStateGate = new();
    private List<AnnouncementPresentation> workspaceAnnouncements = [];
    private readonly HashSet<string> dismissedWorkspaceAnnouncements = new(StringComparer.Ordinal);
    private readonly HashSet<string> invalidatedPersistentDismissals = new(StringComparer.Ordinal);
    private readonly HashSet<string> knownAnnouncementSessionKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> knownAnnouncementPersistentKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ManagedWorkspaceAnnouncements> pendingAnnouncementSnapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> dismissedGatewayAnnouncements = new(StringComparer.Ordinal);
    private List<AnnouncementPresentation> managedWorkspaceAnnouncements = [];
    private AnnouncementPresentation? gatewayWorkspaceAnnouncement;
    private OwnerSnapshot? gatewayAnnouncementOwner;
    private long gatewayAnnouncementRequestRevision;
    private long gatewayAnnouncementLatestRequestRevision;
    private OwnerSnapshot? gatewayAnnouncementRequestedOwner;
    private DateTimeOffset? gatewayAnnouncementLastReadAt;
    private DateTimeOffset? gatewayAnnouncementFirstFailureAt;
    private int gatewayAnnouncementConsecutiveFailures;
    private int gatewayAnnouncementRefreshLoopStarted;
    private OwnerSnapshot? pendingAnnouncementOwner;
    private long announcementEpoch;
    private bool announcementAwaitingSnapshot;
    private bool announcementAccountRefreshRequired;
    private const int MaximumDismissedAnnouncementKeys = 1024;
    private bool announcementsSuspended = true;
    private bool announcementPresentationCleared = true;
    private OwnerSnapshot? announcementOwner;
    private string? announcementScope;
    private long announcementRevision;
    private int announcementIndex;
    private bool resumeRegistered;
    private AsyncCommand? dismissWorkspaceAnnouncementCommand;
    private AsyncCommand? nextWorkspaceAnnouncementCommand;

    [DataMember] public bool HasWorkspaceAnnouncement { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 0; } }
    [DataMember] public bool HasMultipleWorkspaceAnnouncements { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 1; } }
    [DataMember] public bool IsWorkspaceAnnouncementStale { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 0 && workspaceAnnouncements[announcementIndex].IsStale; } }
    [DataMember] public string WorkspaceAnnouncementActionId { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 0 ? workspaceAnnouncements[announcementIndex].ActionId : string.Empty; } }
    [DataMember] public string WorkspaceAnnouncementTitle { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 0 ? workspaceAnnouncements[announcementIndex].Title : string.Empty; } }
    [DataMember] public string WorkspaceAnnouncementMessage { get { lock (announcementStateGate) return workspaceAnnouncements.Count > 0 ? workspaceAnnouncements[announcementIndex].Message : string.Empty; } }
    [DataMember] public string WorkspaceAnnouncementCountText
    {
        get
        {
            lock (announcementStateGate)
            {
                return workspaceAnnouncements.Count > 0
                    ? LocalizedStrings.Format("WorkspaceAnnouncement.Count", announcementIndex + 1, workspaceAnnouncements.Count)
                    : string.Empty;
            }
        }
    }
    [DataMember] public string WorkspaceAnnouncementDismissText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Dismiss");
    [DataMember] public string WorkspaceAnnouncementNextText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Next");
    [DataMember] public string WorkspaceAnnouncementStaleText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Stale");

    [DataMember] public AsyncCommand DismissWorkspaceAnnouncementCommand => dismissWorkspaceAnnouncementCommand ??=
        new AsyncCommand(DismissWorkspaceAnnouncementAsync, () => HasWorkspaceAnnouncement);

    [DataMember] public AsyncCommand NextWorkspaceAnnouncementCommand => nextWorkspaceAnnouncementCommand ??=
        new AsyncCommand(() =>
        {
            lock (announcementStateGate)
            {
                if (workspaceAnnouncements.Count > 1)
                {
                    announcementIndex = (announcementIndex + 1) % workspaceAnnouncements.Count;
                    NotifyWorkspaceAnnouncements();
                }
            }

            return Task.CompletedTask;
        }, () => HasMultipleWorkspaceAnnouncements);

    private void RegisterWorkspaceAnnouncementResume()
    {
        if (!resumeRegistered && OperatingSystem.IsWindows())
        {
            try
            {
                SystemEvents.PowerModeChanged += OnWorkspaceAnnouncementPowerModeChanged;
                resumeRegistered = true;
            }
            catch (InvalidOperationException)
            {
                // A noninteractive host may not provide system power notifications.
            }
        }
    }

    private void UnregisterWorkspaceAnnouncementResume()
    {
        if (resumeRegistered)
        {
            SystemEvents.PowerModeChanged -= OnWorkspaceAnnouncementPowerModeChanged;
            resumeRegistered = false;
        }
    }

    private void OnWorkspaceAnnouncementPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume)
        {
            // Reading the snapshot also checks the Worker's wall-clock expiry.
            _ = RefreshWorkspaceAnnouncementsAsync();
        }
    }

    private Task OnWorkspaceAnnouncementsChangedAsync(IWorkerBridge eventBridge, WorkerNotification<ManagedWorkspaceAnnouncements> notification)
        => OnUiAsync(() =>
        {
            lock (announcementStateGate)
            {
                if (!ReferenceEquals(eventBridge, bridge) || !IsNotificationCurrent(notification))
                {
                    return;
                }

                OwnerSnapshot owner = NotificationOwner(notification);
                if (announcementAwaitingSnapshot)
                {
                    if (pendingAnnouncementOwner != owner)
                    {
                        pendingAnnouncementSnapshots.Clear();
                        pendingAnnouncementOwner = owner;
                    }

                    if (!string.IsNullOrWhiteSpace(notification.Value.ScopeId)
                        && notification.Value.Revision > 0
                        && (!pendingAnnouncementSnapshots.TryGetValue(notification.Value.ScopeId, out ManagedWorkspaceAnnouncements? current)
                            || notification.Value.Revision > current.Revision))
                    {
                        pendingAnnouncementSnapshots[notification.Value.ScopeId] = notification.Value;
                    }

                    return;
                }

                ApplyWorkspaceAnnouncements(notification.Value, owner);
            }
        });

    private async Task RefreshWorkspaceAnnouncementsAsync()
    {
        OwnerSnapshot owner = default;
        IWorkerBridge? source = null;
        long epoch = 0;
        long revisionAtStart = 0;
        try
        {
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (!announcementsSuspended)
                    {
                        owner = CaptureOwnerSnapshot();
                        source = bridge;
                        epoch = announcementEpoch;
                        revisionAtStart = announcementRevision;
                    }
                }
            }).ConfigureAwait(false);
            if (source is not { } currentSource)
            {
                return;
            }

            EnsureGatewayAnnouncementRefreshLoopStarted();
            _ = RefreshGatewayWorkspaceAnnouncementAsync();

            ManagedWorkspaceAnnouncements snapshot = await Task.Run(() =>
                currentSource.GetWorkspaceAnnouncementsAsync(
                    StampOwner(new GetWorkspaceAnnouncementsRequest(), owner), lifetime.Token),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (ReferenceEquals(currentSource, bridge) && IsCurrentOwner(owner) && epoch == announcementEpoch)
                    {
                        ManagedWorkspaceAnnouncements verified = ReconcileAnnouncementSnapshot(snapshot, owner);
                        if (verified.Revision == 0 && string.IsNullOrEmpty(verified.ScopeId) && verified.Items.Count == 0)
                        {
                            // An absent Worker snapshot cannot override a notification received
                            // after this read started.
                            if (announcementRevision == revisionAtStart)
                            {
                                announcementAwaitingSnapshot |= announcementRevision > 0;
                                ClearManagedWorkspaceAnnouncements();
                            }
                            return;
                        }

                        ApplyWorkspaceAnnouncements(verified, owner, authoritative: true);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Announcements are optional and cannot affect connection readiness.
        }
    }

    private void ApplyWorkspaceAnnouncements(ManagedWorkspaceAnnouncements snapshot, OwnerSnapshot owner, bool authoritative = false)
    {
        lock (announcementStateGate)
        {
            if (string.IsNullOrWhiteSpace(snapshot.ScopeId) || snapshot.Revision <= 0
                || announcementsSuspended || (announcementAwaitingSnapshot && !authoritative)
                || Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
            {
                return;
            }

            if (announcementOwner != owner)
            {
                managedWorkspaceAnnouncements.Clear();
                if (gatewayAnnouncementOwner != owner)
                {
                    gatewayWorkspaceAnnouncement = null;
                    dismissedGatewayAnnouncements.Clear();
                }
                announcementOwner = owner;
                announcementScope = null;
                announcementRevision = 0;
                dismissedWorkspaceAnnouncements.Clear();
                knownAnnouncementSessionKeys.Clear();
                knownAnnouncementPersistentKeys.Clear();
            }

            if (snapshot.Revision < announcementRevision
                || (snapshot.Revision == announcementRevision
                    && (!announcementPresentationCleared
                        || !string.Equals(snapshot.ScopeId, announcementScope, StringComparison.Ordinal))))
            {
                return;
            }

            string? selectedAction = workspaceAnnouncements.Count > 0 ? workspaceAnnouncements[announcementIndex].ActionId : null;
            bool scopeChanged = !string.Equals(announcementScope, snapshot.ScopeId, StringComparison.Ordinal);
            if (scopeChanged)
            {
                dismissedWorkspaceAnnouncements.Clear();
                // Session and comparison keys belong to the previous scope. Keep durable settings
                // intact and wait for this scope's own successful snapshots before comparing them.
                knownAnnouncementSessionKeys.Clear();
                knownAnnouncementPersistentKeys.Clear();
                announcementScope = snapshot.ScopeId;
            }

            announcementRevision = snapshot.Revision;
            announcementAwaitingSnapshot = false;
            pendingAnnouncementSnapshots.Clear();
            pendingAnnouncementOwner = null;
            announcementPresentationCleared = false;
            HashSet<string> persisted = new(
                (settings.DismissedWorkspaceAnnouncementKeys ?? []).TakeLast(MaximumDismissedAnnouncementKeys), StringComparer.Ordinal);
            List<AnnouncementPresentation> allAnnouncements = snapshot.Items.Select(item =>
            {
                string title = markdown.ToSafeText(item.Title).Trim();
                string message = markdown.ToSafeText(item.Message).Trim();
                return new AnnouncementPresentation(
                    AnnouncementSource.Managed,
                    item.ActionId,
                    ContentKey(item.SessionDismissalKey, title, message),
                    item.DismissalKey is null ? null : ContentKey(item.DismissalKey, title, message),
                    title,
                    message,
                    snapshot.IsStale);
            }).ToList();
            InvalidateDismissalsForConfirmedChanges(allAnnouncements, snapshot.IsStale);
            if (!snapshot.IsStale)
            {
                // The accepted snapshot confirms the new scope and replaces the old comparison
                // baseline. Persisted dismissal keys are removed only by the comparison above.
                knownAnnouncementSessionKeys.Clear();
                knownAnnouncementPersistentKeys.Clear();
                knownAnnouncementSessionKeys.UnionWith(allAnnouncements.Select(item => item.SessionKey));
                knownAnnouncementPersistentKeys.UnionWith(allAnnouncements.Where(item => item.PersistentKey is not null).Select(item => item.PersistentKey!));
            }

            persisted = new HashSet<string>(
                (settings.DismissedWorkspaceAnnouncementKeys ?? []).TakeLast(MaximumDismissedAnnouncementKeys)
                    .Where(key => !invalidatedPersistentDismissals.Contains(key)), StringComparer.Ordinal);
            managedWorkspaceAnnouncements = allAnnouncements.Where(item => !dismissedWorkspaceAnnouncements.Contains(item.SessionKey)
                && (item.PersistentKey is null || !persisted.Contains(item.PersistentKey))).ToList();
            RebuildWorkspaceAnnouncements(selectedAction);
        }
    }

    private async Task RefreshGatewayWorkspaceAnnouncementAsync(bool force = false, bool periodic = false)
    {
        OwnerSnapshot owner = default;
        IWorkerBridge? source = null;
        long epoch = 0;
        long requestRevision = 0;
        try
        {
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (!announcementsSuspended
                        && Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
                    {
                        owner = CaptureOwnerSnapshot();
                        bool ownerChanged = gatewayAnnouncementRequestedOwner != owner;
                        if (ownerChanged)
                        {
                            ResetGatewayAnnouncementRefreshState();
                        }

                        TimeSpan refreshInterval = periodic && gatewayWorkspaceAnnouncement is null
                            ? TimeSpan.FromMinutes(5)
                            : TimeSpan.FromMinutes(1);
                        if (!force && !ownerChanged && gatewayAnnouncementLastReadAt is { } lastRead
                            && DateTimeOffset.UtcNow - lastRead < refreshInterval)
                        {
                            return;
                        }

                        gatewayAnnouncementRequestedOwner = owner;
                        gatewayAnnouncementLastReadAt = DateTimeOffset.UtcNow;
                        source = bridge;
                        epoch = announcementEpoch;
                        requestRevision = ++gatewayAnnouncementRequestRevision;
                        gatewayAnnouncementLatestRequestRevision = requestRevision;
                    }
                }
            }).ConfigureAwait(false);
            if (source is not { } currentSource)
            {
                return;
            }

            GatewayWorkspaceAnnouncementSnapshot snapshot = await Task.Run(() =>
                currentSource.GetGatewayWorkspaceAnnouncementAsync(
                    StampOwner(new GetGatewayWorkspaceAnnouncementRequest(), owner), lifetime.Token),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (!ReferenceEquals(currentSource, bridge)
                        || !IsCurrentOwner(owner)
                        || epoch != announcementEpoch
                        || requestRevision != gatewayAnnouncementLatestRequestRevision
                        || Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
                    {
                        return;
                    }

                    string? selectedAction = workspaceAnnouncements.Count > 0
                        ? workspaceAnnouncements[announcementIndex].ActionId
                        : null;
                    if (gatewayAnnouncementOwner != owner)
                    {
                        gatewayAnnouncementOwner = owner;
                        gatewayWorkspaceAnnouncement = null;
                        dismissedGatewayAnnouncements.Clear();
                    }

                    if (string.IsNullOrWhiteSpace(snapshot.ScopeId))
                    {
                        gatewayWorkspaceAnnouncement = null;
                    }
                    else if (string.IsNullOrWhiteSpace(snapshot.MessageId) || string.IsNullOrWhiteSpace(snapshot.Message))
                    {
                        gatewayWorkspaceAnnouncement = null;
                    }
                    else
                    {
                        string dismissalKey = GatewayDismissalKey(snapshot.ScopeId, snapshot.MessageId);
                        gatewayWorkspaceAnnouncement = dismissedGatewayAnnouncements.Contains(dismissalKey)
                            ? null
                            : new AnnouncementPresentation(
                                AnnouncementSource.Gateway,
                                GatewayActionId(snapshot.ScopeId, snapshot.MessageId),
                                dismissalKey,
                                null,
                                LocalizedStrings.Get("WorkspaceAnnouncement.Title"),
                                markdown.ToSafeText(snapshot.Message).Trim(),
                                false,
                                snapshot.ScopeId,
                                snapshot.MessageId);
                    }

                    gatewayAnnouncementConsecutiveFailures = 0;
                    gatewayAnnouncementFirstFailureAt = null;

                    RebuildWorkspaceAnnouncements(selectedAction);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (source is not null
                        && ReferenceEquals(source, bridge)
                        && IsCurrentOwner(owner)
                        && epoch == announcementEpoch
                        && requestRevision == gatewayAnnouncementLatestRequestRevision
                        && Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval)
                    {
                        gatewayAnnouncementConsecutiveFailures++;
                        gatewayAnnouncementFirstFailureAt ??= DateTimeOffset.UtcNow;
                        if (gatewayAnnouncementConsecutiveFailures >= 3
                            || DateTimeOffset.UtcNow - gatewayAnnouncementFirstFailureAt >= TimeSpan.FromMinutes(15))
                        {
                            string? selectedAction = workspaceAnnouncements.Count > 0
                                ? workspaceAnnouncements[announcementIndex].ActionId
                                : null;
                            gatewayWorkspaceAnnouncement = null;
                            gatewayAnnouncementConsecutiveFailures = 0;
                            gatewayAnnouncementFirstFailureAt = null;
                            RebuildWorkspaceAnnouncements(selectedAction);
                        }
                        else if (gatewayWorkspaceAnnouncement is { } current)
                        {
                            string? selectedAction = workspaceAnnouncements.Count > 0
                                ? workspaceAnnouncements[announcementIndex].ActionId
                                : null;
                            gatewayWorkspaceAnnouncement = current with { IsStale = true };
                            RebuildWorkspaceAnnouncements(selectedAction);
                        }
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    private void EnsureGatewayAnnouncementRefreshLoopStarted()
    {
        if (Interlocked.CompareExchange(ref gatewayAnnouncementRefreshLoopStarted, 1, 0) == 0)
        {
            _ = RunGatewayAnnouncementRefreshLoopAsync(lifetime.Token);
        }
    }

    private async Task RunGatewayAnnouncementRefreshLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                await RefreshGatewayWorkspaceAnnouncementAsync(periodic: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void RebuildWorkspaceAnnouncements(string? selectedAction)
    {
        workspaceAnnouncements = [.. managedWorkspaceAnnouncements];
        if (gatewayWorkspaceAnnouncement is { } gateway)
        {
            workspaceAnnouncements.Add(gateway);
        }

        int index = workspaceAnnouncements.FindIndex(item => string.Equals(item.ActionId, selectedAction, StringComparison.Ordinal));
        announcementIndex = index < 0 ? 0 : index;
        NotifyWorkspaceAnnouncements();
    }

    private ManagedWorkspaceAnnouncements ReconcileAnnouncementSnapshot(ManagedWorkspaceAnnouncements snapshot, OwnerSnapshot owner)
    {
        if (pendingAnnouncementOwner != owner || pendingAnnouncementSnapshots.Count == 0)
        {
            return snapshot;
        }

        ManagedWorkspaceAnnouncements newest = pendingAnnouncementSnapshots.Values.MaxBy(item => item.Revision)!;
        return newest.Revision > snapshot.Revision ? newest : snapshot;
    }

    private void InvalidateDismissalsForConfirmedChanges(List<AnnouncementPresentation> current, bool stale)
    {
        if (stale || knownAnnouncementSessionKeys.Count == 0 && knownAnnouncementPersistentKeys.Count == 0)
        {
            return;
        }

        HashSet<string> currentSession = new(current.Select(item => item.SessionKey), StringComparer.Ordinal);
        dismissedWorkspaceAnnouncements.RemoveWhere(key => knownAnnouncementSessionKeys.Contains(key) && !currentSession.Contains(key));
        HashSet<string> currentPersistent = new(
            current.Where(item => item.PersistentKey is not null).Select(item => item.PersistentKey!), StringComparer.Ordinal);
        string[] removedPersistent = knownAnnouncementPersistentKeys.Where(key => !currentPersistent.Contains(key)).ToArray();
        if (removedPersistent.Length == 0)
        {
            return;
        }

        invalidatedPersistentDismissals.UnionWith(removedPersistent);

        List<string>? previous = settings.DismissedWorkspaceAnnouncementKeys;
        List<string> updated = (previous ?? []).Where(key => !removedPersistent.Contains(key, StringComparer.Ordinal)).ToList();
        if (updated.Count == (previous?.Count ?? 0))
        {
            return;
        }

        settings.DismissedWorkspaceAnnouncementKeys = updated;
        if (!settingsStore.TrySave(settings))
        {
            settings.DismissedWorkspaceAnnouncementKeys = previous ?? [];
        }
    }

    private async Task DismissWorkspaceAnnouncementAsync(object? actionId)
    {
        if (actionId is not string expectedActionId || string.IsNullOrWhiteSpace(expectedActionId))
        {
            return;
        }

        OwnerSnapshot owner = default;
        IWorkerBridge source = bridge;
        AnnouncementPresentation? selected = null;
        await OnUiAsync(() =>
        {
            lock (announcementStateGate)
            {
                owner = CaptureOwnerSnapshot();
                if (!announcementsSuspended && !announcementAwaitingSnapshot && workspaceAnnouncements.Count > 0
                    && string.Equals(workspaceAnnouncements[announcementIndex].ActionId, expectedActionId, StringComparison.Ordinal))
                {
                    selected = workspaceAnnouncements[announcementIndex];
                }
            }
        }).ConfigureAwait(false);
        if (selected is null || WorkspaceChanging || !ReferenceEquals(source, bridge) || !IsCurrentOwner(owner))
        {
            return;
        }

        if (selected.Source == AnnouncementSource.Gateway)
        {
            await DismissGatewayWorkspaceAnnouncementAsync(selected, owner, source).ConfigureAwait(false);
            return;
        }

        bool valid;
        try
        {
            valid = await source.ValidateWorkspaceAnnouncementDismissalAsync(
                StampOwner(new DismissWorkspaceAnnouncementRequest { ActionId = selected.ActionId }, owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        if (!ReferenceEquals(source, bridge) || !IsCurrentOwner(owner))
        {
            return;
        }

        if (!valid)
        {
            await RefreshWorkspaceAnnouncementsAsync().ConfigureAwait(false);
            return;
        }

        await OnUiAsync(() =>
        {
            lock (announcementStateGate)
            {
                if (!ReferenceEquals(source, bridge) || announcementsSuspended || announcementAwaitingSnapshot || !IsCurrentOwner(owner)
                    || workspaceAnnouncements.Count == 0
                    || !string.Equals(workspaceAnnouncements[announcementIndex].ActionId, selected.ActionId, StringComparison.Ordinal))
                {
                    return;
                }

                dismissedWorkspaceAnnouncements.Add(selected.SessionKey);
                if (selected.PersistentKey is { } key)
                {
                    invalidatedPersistentDismissals.Remove(key);
                    List<string>? previous = settings.DismissedWorkspaceAnnouncementKeys;
                    List<string> keys = (previous ?? []).TakeLast(MaximumDismissedAnnouncementKeys)
                        .Distinct(StringComparer.Ordinal).ToList();
                    keys.RemoveAll(item => string.Equals(item, key, StringComparison.Ordinal));
                    keys.Add(key);
                    settings.DismissedWorkspaceAnnouncementKeys = keys.TakeLast(MaximumDismissedAnnouncementKeys).ToList();
                    if (!settingsStore.TrySave(settings))
                    {
                        settings.DismissedWorkspaceAnnouncementKeys = previous ?? [];
                    }
                }

                string? nextAction = workspaceAnnouncements.Count > 1
                    ? workspaceAnnouncements[(announcementIndex + 1) % workspaceAnnouncements.Count].ActionId
                    : null;
                managedWorkspaceAnnouncements.RemoveAll(item => item.ActionId == selected.ActionId);
                RebuildWorkspaceAnnouncements(nextAction);
            }
        }).ConfigureAwait(false);
    }

    private async Task DismissGatewayWorkspaceAnnouncementAsync(AnnouncementPresentation selected, OwnerSnapshot owner, IWorkerBridge source)
    {
        bool dismissed;
        try
        {
            dismissed = await source.DismissGatewayWorkspaceAnnouncementAsync(
                StampOwner(new DismissGatewayWorkspaceAnnouncementRequest
                {
                    ScopeId = selected.GatewayScopeId!,
                    MessageId = selected.GatewayMessageId!,
                }, owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        if (!ReferenceEquals(source, bridge) || !IsCurrentOwner(owner))
        {
            return;
        }

        if (!dismissed)
        {
            await RefreshGatewayWorkspaceAnnouncementAsync(force: true).ConfigureAwait(false);
            return;
        }

        await OnUiAsync(() =>
        {
            lock (announcementStateGate)
            {
                if (!ReferenceEquals(source, bridge) || announcementsSuspended || !IsCurrentOwner(owner))
                {
                    return;
                }

                dismissedGatewayAnnouncements.Add(selected.SessionKey);
                string? selectedAction = workspaceAnnouncements.Count > 0
                    ? workspaceAnnouncements[announcementIndex].ActionId
                    : null;
                if (gatewayWorkspaceAnnouncement?.ActionId == selected.ActionId)
                {
                    gatewayWorkspaceAnnouncement = null;
                }

                RebuildWorkspaceAnnouncements(selectedAction == selected.ActionId ? null : selectedAction);
            }
        }).ConfigureAwait(false);

        await RefreshGatewayWorkspaceAnnouncementAsync(force: true).ConfigureAwait(false);
    }

    private void InvalidateWorkspaceAnnouncements()
    {
        lock (announcementStateGate)
        {
            // Wait for a fresh Worker snapshot after account verification before accepting notifications.
            announcementEpoch++;
            ResetGatewayAnnouncementRefreshState();
            announcementAwaitingSnapshot = true;
            pendingAnnouncementSnapshots.Clear();
            pendingAnnouncementOwner = CaptureOwnerSnapshot();
            ClearWorkspaceAnnouncements();
        }
    }

    private void ResetWorkspaceAnnouncementOwner()
    {
        lock (announcementStateGate)
        {
            announcementEpoch++;
            ResetGatewayAnnouncementRefreshState();
            announcementAwaitingSnapshot = false;
            pendingAnnouncementSnapshots.Clear();
            pendingAnnouncementOwner = null;
            announcementOwner = null;
            announcementScope = null;
            announcementRevision = 0;
            gatewayAnnouncementOwner = null;
            gatewayWorkspaceAnnouncement = null;
            dismissedGatewayAnnouncements.Clear();
            dismissedWorkspaceAnnouncements.Clear();
            knownAnnouncementSessionKeys.Clear();
            knownAnnouncementPersistentKeys.Clear();
            invalidatedPersistentDismissals.Clear();
            ClearWorkspaceAnnouncements();
        }
    }

    private void ResetGatewayAnnouncementRefreshState()
    {
        gatewayAnnouncementRequestedOwner = null;
        gatewayAnnouncementLastReadAt = null;
        gatewayAnnouncementConsecutiveFailures = 0;
        gatewayAnnouncementFirstFailureAt = null;
    }

    private async Task RefreshWorkspaceAnnouncementAccountAsync()
    {
        OwnerSnapshot owner = default;
        IWorkerBridge? source = null;
        long epoch = 0;
        long accountRevision = 0;
        try
        {
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    owner = CaptureOwnerSnapshot();
                    source = bridge;
                    epoch = announcementEpoch;
                    accountRevision = Interlocked.Read(ref accountStatusUpdateRevision);
                }
            }).ConfigureAwait(false);
            if (source is not { } currentSource)
            {
                return;
            }

            AccountStatus value;
            Interlocked.Increment(ref catalogAccountReadPendingCount);
            try
            {
                value = await Task.Run(() => currentSource.GetAccountStatusAsync(lifetime.Token),
                    lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref catalogAccountReadPendingCount);
            }

            await OnUiAsync(() =>
            {
                UpdateAccountIfAnnouncementSnapshot(value, accountRevision, currentSource, owner, epoch);
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                lock (announcementStateGate)
                {
                    if (source is not null && ReferenceEquals(source, bridge) && IsCurrentOwner(owner) && epoch == announcementEpoch)
                    {
                        announcementAccountRefreshRequired = true;
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    private bool UpdateAccountIfAnnouncementSnapshot(
        AccountStatus value,
        long expectedRevision,
        IWorkerBridge currentSource,
        OwnerSnapshot owner,
        long expectedEpoch)
    {
        // Keep the owner/epoch check and account update in the same callback. Acquire locks in the
        // same order as UpdateAccountIfRevision, which also enters the announcement state lock.
        lock (accountStatusUpdateGate)
        {
            lock (announcementStateGate)
            {
                if (!ReferenceEquals(currentSource, bridge) || !IsCurrentOwner(owner)
                    || expectedEpoch != announcementEpoch
                    || accountStatusUpdateRevision != expectedRevision
                    || IsStaleAccountStatusSnapshot(value))
                {
                    return false;
                }

                latestAccountStatusSnapshotRevision = Math.Max(latestAccountStatusSnapshotRevision, value.SnapshotRevision);
                accountStatusUpdateRevision++;
                UpdateAccountCore(value);
                return true;
            }
        }
    }

    private void ClearWorkspaceAnnouncements()
    {
        lock (announcementStateGate)
        {
            // A temporary connection state can recover with the same scope and revision.
            announcementPresentationCleared = true;
            announcementIndex = 0;
            managedWorkspaceAnnouncements.Clear();
            gatewayWorkspaceAnnouncement = null;
            workspaceAnnouncements.Clear();
            NotifyWorkspaceAnnouncements();
        }
    }

    private void ClearManagedWorkspaceAnnouncements()
    {
        announcementPresentationCleared = true;
        managedWorkspaceAnnouncements.Clear();
        RebuildWorkspaceAnnouncements(null);
    }

    private void NotifyWorkspaceAnnouncements()
    {
        OnPropertyChanged(nameof(HasWorkspaceAnnouncement));
        OnPropertyChanged(nameof(HasMultipleWorkspaceAnnouncements));
        OnPropertyChanged(nameof(IsWorkspaceAnnouncementStale));
        OnPropertyChanged(nameof(WorkspaceAnnouncementActionId));
        OnPropertyChanged(nameof(WorkspaceAnnouncementTitle));
        OnPropertyChanged(nameof(WorkspaceAnnouncementMessage));
        OnPropertyChanged(nameof(WorkspaceAnnouncementCountText));
        dismissWorkspaceAnnouncementCommand?.RaiseCanExecuteChanged();
        nextWorkspaceAnnouncementCommand?.RaiseCanExecuteChanged();
    }

    private static string ContentKey(string identity, string title, string message)
    {
        string input = FormattableString.Invariant($"{identity.Length}:{identity}{title.Length}:{title}{message.Length}:{message}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static string GatewayDismissalKey(string scopeId, string messageId)
        => ContentKey(scopeId, messageId, string.Empty);

    private static string GatewayActionId(string scopeId, string messageId)
        => "gateway:" + GatewayDismissalKey(scopeId, messageId);
}
