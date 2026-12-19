namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    private static bool IsValidPermissionThreadId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? threadId)
        => threadId is not null && IsValidOptionalMcpIdentityComponent(threadId);

    private sealed class ThreadSelectionLease(CodexSessionService service, ConnectionContext context, long revision) : IDisposable
    {
        public long Revision { get; } = revision;

        public void Dispose()
        {
            lock (service.turnStateLock)
            {
                if (context.ThreadSelectionRevision == Revision)
                {
                    context.ThreadSelectionPending = false;
                    context.ThreadSelectionEvictions.Clear();
                    context.ThreadSelectionEvictionOverflow = false;
                }
            }
        }
    }

    private ThreadSelectionLease BeginThreadSelection(ConnectionContext context)
    {
        lock (turnStateLock)
        {
            EnsureCurrent(context);
            context.ThreadSelectionRevision = ++context.PermissionRevision;
            context.ThreadSelectionPending = true;
            context.ThreadSelectionEvictions.Clear();
            context.ThreadSelectionEvictionOverflow = false;
            return new ThreadSelectionLease(this, context, context.ThreadSelectionRevision);
        }
    }

    // Called under turnStateLock. A notification received after dispatch wins over the response.
    private EffectiveThreadPermissions CompleteThreadSelectionLocked(
        ConnectionContext context, string threadId, System.Text.Json.JsonElement result, long revision)
    {
        EnsureCurrent(context);
        if (context.ThreadSelectionRevision != revision)
        {
            throw new InvalidOperationException("The selected conversation changed while the operation was running.");
        }

        context.ThreadSelectionPending = false;
        bool evicted = context.ThreadSelectionEvictionOverflow || context.ThreadSelectionEvictions.Contains(threadId);
        context.ThreadSelectionEvictions.Clear();
        if (evicted)
        {
            throw new InvalidOperationException("The selected conversation permissions changed while the operation was running.");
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
                context.ThreadSelectionEvictionOverflow |= context.ThreadSelectionPending;
                return;
            }

            context.ThreadPermissions.Remove(oldest);
            if (context.ThreadSelectionPending)
            {
                // Fence only the evicted registration while a selection is outstanding.
                if (context.ThreadSelectionEvictions.Count < maximumThreads)
                {
                    context.ThreadSelectionEvictions.Add(oldest);
                }
                else
                {
                    context.ThreadSelectionEvictionOverflow = true;
                }
            }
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
