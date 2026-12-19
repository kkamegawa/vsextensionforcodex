using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using Codex.VisualStudio.Contracts;
using Microsoft.Win32;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private sealed record AnnouncementPresentation(string ActionId, string SessionKey, string? PersistentKey, string Title, string Message);

    private List<AnnouncementPresentation> workspaceAnnouncements = [];
    private readonly HashSet<string> dismissedWorkspaceAnnouncements = new(StringComparer.Ordinal);
    private readonly HashSet<string> retiredAnnouncementScopes = new(StringComparer.Ordinal);
    private bool announcementsSuspended;
    private OwnerSnapshot? announcementOwner;
    private string? announcementScope;
    private long announcementRevision;
    private int announcementIndex;
    private bool announcementStale;
    private bool resumeRegistered;
    private AsyncCommand? dismissWorkspaceAnnouncementCommand;
    private AsyncCommand? nextWorkspaceAnnouncementCommand;

    [DataMember] public bool HasWorkspaceAnnouncement => workspaceAnnouncements.Count > 0;
    [DataMember] public bool HasMultipleWorkspaceAnnouncements => workspaceAnnouncements.Count > 1;
    [DataMember] public bool IsWorkspaceAnnouncementStale => HasWorkspaceAnnouncement && announcementStale;
    [DataMember] public string WorkspaceAnnouncementTitle => HasWorkspaceAnnouncement ? workspaceAnnouncements[announcementIndex].Title : string.Empty;
    [DataMember] public string WorkspaceAnnouncementMessage => HasWorkspaceAnnouncement ? workspaceAnnouncements[announcementIndex].Message : string.Empty;
    [DataMember] public string WorkspaceAnnouncementCountText => HasWorkspaceAnnouncement
        ? LocalizedStrings.Format("WorkspaceAnnouncement.Count", announcementIndex + 1, workspaceAnnouncements.Count)
        : string.Empty;
    [DataMember] public string WorkspaceAnnouncementDismissText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Dismiss");
    [DataMember] public string WorkspaceAnnouncementNextText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Next");
    [DataMember] public string WorkspaceAnnouncementStaleText { get; } = LocalizedStrings.Get("WorkspaceAnnouncement.Stale");

    [DataMember] public AsyncCommand DismissWorkspaceAnnouncementCommand => dismissWorkspaceAnnouncementCommand ??=
        new AsyncCommand(DismissWorkspaceAnnouncementAsync, () => HasWorkspaceAnnouncement);

    [DataMember] public AsyncCommand NextWorkspaceAnnouncementCommand => nextWorkspaceAnnouncementCommand ??=
        new AsyncCommand(() =>
        {
            if (HasMultipleWorkspaceAnnouncements)
            {
                announcementIndex = (announcementIndex + 1) % workspaceAnnouncements.Count;
                NotifyWorkspaceAnnouncements();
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

    private Task OnWorkspaceAnnouncementsChangedAsync(WorkerNotification<ManagedWorkspaceAnnouncements> notification)
        => OnUiAsync(() =>
        {
            if (IsNotificationCurrent(notification))
            {
                ApplyWorkspaceAnnouncements(notification.Value, NotificationOwner(notification));
            }
        });

    private async Task RefreshWorkspaceAnnouncementsAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        IWorkerBridge source = bridge;
        try
        {
            ManagedWorkspaceAnnouncements snapshot = await source.GetWorkspaceAnnouncementsAsync(
                StampOwner(new GetWorkspaceAnnouncementsRequest(), owner), lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (ReferenceEquals(source, bridge) && IsCurrentOwner(owner))
                {
                    ApplyWorkspaceAnnouncements(snapshot, owner);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Announcements are optional and cannot affect connection readiness.
        }
    }

    private void ApplyWorkspaceAnnouncements(ManagedWorkspaceAnnouncements snapshot, OwnerSnapshot owner)
    {
        if (retiredAnnouncementScopes.Contains(snapshot.ScopeId)
            || (announcementsSuspended && snapshot.Items.Count > 0)
            || Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval))
        {
            return;
        }

        if (announcementOwner != owner)
        {
            ClearWorkspaceAnnouncements();
            announcementOwner = owner;
        }

        if (snapshot.Revision <= announcementRevision)
        {
            return;
        }

        string? selectedAction = HasWorkspaceAnnouncement ? workspaceAnnouncements[announcementIndex].ActionId : null;
        if (!string.Equals(announcementScope, snapshot.ScopeId, StringComparison.Ordinal))
        {
            if (announcementScope is { } previousScope)
            {
                retiredAnnouncementScopes.Add(previousScope);
            }

            dismissedWorkspaceAnnouncements.Clear();
            announcementScope = snapshot.ScopeId;
        }

        announcementRevision = snapshot.Revision;
        announcementStale = snapshot.IsStale;
        HashSet<string> persisted = new(settings.DismissedWorkspaceAnnouncementKeys ?? [], StringComparer.Ordinal);
        workspaceAnnouncements = snapshot.Items.Select(item =>
        {
            string title = markdown.ToSafeText(item.Title).Trim();
            string message = markdown.ToSafeText(item.Message).Trim();
            return new AnnouncementPresentation(
                item.ActionId,
                ContentKey(item.SessionDismissalKey, title, message),
                item.DismissalKey is null ? null : ContentKey(item.DismissalKey, title, message),
                title,
                message);
        }).Where(item => !dismissedWorkspaceAnnouncements.Contains(item.SessionKey)
            && (item.PersistentKey is null || !persisted.Contains(item.PersistentKey))).ToList();
        int index = workspaceAnnouncements.FindIndex(item => string.Equals(item.ActionId, selectedAction, StringComparison.Ordinal));
        announcementIndex = index < 0 ? 0 : index;
        NotifyWorkspaceAnnouncements();
    }

    private async Task DismissWorkspaceAnnouncementAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        AnnouncementPresentation? selected = HasWorkspaceAnnouncement ? workspaceAnnouncements[announcementIndex] : null;
        if (selected is null)
        {
            return;
        }

        bool valid;
        try
        {
            valid = await bridge.ValidateWorkspaceAnnouncementDismissalAsync(
                StampOwner(new DismissWorkspaceAnnouncementRequest { ActionId = selected.ActionId }, owner),
                lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception)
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
            if (!IsCurrentOwner(owner)
                || !workspaceAnnouncements.Any(item => item.ActionId == selected.ActionId))
            {
                return;
            }

            dismissedWorkspaceAnnouncements.Add(selected.SessionKey);
            if (selected.PersistentKey is { } key)
            {
                settings.DismissedWorkspaceAnnouncementKeys ??= [];
                if (!settings.DismissedWorkspaceAnnouncementKeys.Contains(key, StringComparer.Ordinal))
                {
                    settings.DismissedWorkspaceAnnouncementKeys.Add(key);
                    if (!settingsStore.TrySave(settings))
                    {
                        settings.DismissedWorkspaceAnnouncementKeys.Remove(key);
                    }
                }
            }

            workspaceAnnouncements.RemoveAll(item => item.ActionId == selected.ActionId);
            announcementIndex = workspaceAnnouncements.Count == 0 ? 0 : announcementIndex % workspaceAnnouncements.Count;
            NotifyWorkspaceAnnouncements();
        }).ConfigureAwait(false);
    }

    private void ClearWorkspaceAnnouncements()
    {
        if (announcementScope is { } scope)
        {
            retiredAnnouncementScopes.Add(scope);
        }

        announcementOwner = null;
        announcementScope = null;
        announcementRevision = 0;
        announcementIndex = 0;
        announcementStale = false;
        workspaceAnnouncements.Clear();
        dismissedWorkspaceAnnouncements.Clear();
        NotifyWorkspaceAnnouncements();
    }

    private void NotifyWorkspaceAnnouncements()
    {
        OnPropertyChanged(nameof(HasWorkspaceAnnouncement));
        OnPropertyChanged(nameof(HasMultipleWorkspaceAnnouncements));
        OnPropertyChanged(nameof(IsWorkspaceAnnouncementStale));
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
}
