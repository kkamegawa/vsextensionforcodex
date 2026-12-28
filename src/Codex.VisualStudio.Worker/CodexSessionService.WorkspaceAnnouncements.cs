using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    public event Func<ManagedWorkspaceAnnouncements, CancellationToken, Task>? WorkspaceAnnouncementsChanged;

    public async Task<GatewayWorkspaceAnnouncementSnapshot> GetGatewayWorkspaceAnnouncementAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        if (context.FeatureTier < CodexFeatureTier.Tier180)
        {
            return new();
        }

        JsonElement response = await ReadGatewayWorkspaceAnnouncementResponseAsync(context, cancellationToken).ConfigureAwait(false);
        return GatewayWorkspaceAnnouncementReader.Read(response);
    }

    public async Task<bool> DismissGatewayWorkspaceAnnouncementAsync(string scopeId, string messageId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(scopeId) || string.IsNullOrWhiteSpace(messageId))
        {
            return false;
        }

        ConnectionContext context = RequireContext();
        if (context.FeatureTier < CodexFeatureTier.Tier180)
        {
            return false;
        }

        JsonElement response = await ReadGatewayWorkspaceAnnouncementResponseAsync(context, cancellationToken).ConfigureAwait(false);
        GatewayWorkspaceAnnouncementSnapshot current = GatewayWorkspaceAnnouncementReader.Read(response);
        if (!string.Equals(current.ScopeId, scopeId, StringComparison.Ordinal)
            || !string.Equals(current.MessageId, messageId, StringComparison.Ordinal))
        {
            return false;
        }

        EnsureCurrent(context);
        await context.Connection.SendRequestAsync(
            "account/organizationMessages/dismiss",
            new { scopeId, messageId },
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return true;
    }

    private async Task<JsonElement> ReadGatewayWorkspaceAnnouncementResponseAsync(ConnectionContext context, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            EnsureCurrent(context);
        }

        await EnsureCredentialReadyForProviderAsync(context, null, cancellationToken).ConfigureAwait(false);
        JsonElement response = await context.Connection.SendReadOnlyRequestAsync(
            "account/workspaceMessages/read",
            null,
            TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return response;
    }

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
