namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    private static bool IsValidPermissionThreadId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? threadId)
        => threadId is not null && IsValidOptionalMcpIdentityComponent(threadId);

    private long BeginThreadSelection(ConnectionContext context)
    {
        lock (turnStateLock)
        {
            EnsureCurrent(context);
            context.ThreadSelectionRevision = ++context.PermissionRevision;
            return context.ThreadSelectionRevision;
        }
    }

    // Called under turnStateLock. A notification received after dispatch wins over the response.
    private EffectiveThreadPermissions CompleteThreadSelectionLocked(
        ConnectionContext context, string threadId, System.Text.Json.JsonElement result, long revision)
    {
        EnsureCurrent(context);
        if (context.ThreadSelectionRevision != revision || context.PermissionOverflowRevision > revision)
        {
            throw new InvalidOperationException("The selected conversation changed while the operation was running.");
        }

        if (context.ThreadPermissions.TryGetValue(threadId, out var existing) && existing.Revision > revision)
        {
            return existing.Permissions;
        }

        EffectiveThreadPermissions permissions = ReadEffectiveThreadPermissions(result, threadId);
        StoreThreadPermissionsLocked(context, threadId, revision, permissions);
        return permissions;
    }

    private void StoreThreadPermissionsLocked(
        ConnectionContext context, string threadId, long revision, EffectiveThreadPermissions permissions)
    {
        const int maximumThreads = 1024;
        if (!context.ThreadPermissions.ContainsKey(threadId) && context.ThreadPermissions.Count >= maximumThreads)
        {
            string? oldest = context.ThreadPermissions
                .Where(pair => !string.Equals(pair.Key, ActiveThreadId, StringComparison.Ordinal))
                .OrderBy(pair => pair.Value.Revision)
                .Select(pair => pair.Key).FirstOrDefault();
            if (oldest is null)
            {
                context.PermissionOverflowRevision = context.PermissionRevision;
                return;
            }

            context.ThreadPermissions.Remove(oldest);
            context.PermissionOverflowRevision = context.PermissionRevision;
        }

        permissions.Approval.Revision = revision;
        context.ThreadPermissions[threadId] = (revision, permissions);
    }

    private void ActivateThreadPermissionsLocked(ConnectionContext context, string threadId)
    {
        effectiveThreadPermissions = context.ThreadPermissions.TryGetValue(threadId, out var entry)
            ? entry.Permissions : null;
    }
}
