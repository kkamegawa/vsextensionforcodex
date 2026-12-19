using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    public event Func<ManagedWorkspaceAnnouncements, CancellationToken, Task>? WorkspaceAnnouncementsChanged;

    private ManagedWorkspaceAnnouncementStore CreateWorkspaceAnnouncements(ConnectionContext context, WorkerOptions connectionOptions)
        => new(
            token => context.Connection.SendRequestAsync("configRequirements/read", null, TimeSpan.FromSeconds(10), token),
            value => PublishWorkspaceAnnouncementsAsync(context, value),
            timeProvider,
            string.IsNullOrWhiteSpace(connectionOptions.RemoteEndpoint)
                ? "local:" + connectionOptions.WorkingDirectory
                : connectionOptions.RemoteEndpoint,
            context.Lifetime.Token);

    private async Task PublishWorkspaceAnnouncementsAsync(ConnectionContext context, ManagedWorkspaceAnnouncements value)
    {
        if (!IsCurrent(context) || WorkspaceAnnouncementsChanged is not { } handler)
        {
            return;
        }

        ConnectionContext? previous = emittingContext.Value;
        emittingContext.Value = context;
        try
        {
            await handler(value, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            emittingContext.Value = previous;
        }
    }

    public ManagedWorkspaceAnnouncements GetWorkspaceAnnouncements()
        => Volatile.Read(ref connectionContext)?.Announcements.GetSnapshot() ?? new();

    public bool IsCurrentWorkspaceAnnouncement(string actionId)
        => Volatile.Read(ref connectionContext) is { } context
            && context.Announcements.IsCurrentAction(actionId);
}
