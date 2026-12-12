using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

internal partial interface IWorkerBridge
{
    Task<WorktreeChangesResult> GetWorktreeChangesAsync(
        GetWorktreeChangesRequest request,
        CancellationToken cancellationToken)
        => Task.FromResult(new WorktreeChangesResult
        {
            Availability = WorktreeChangesAvailability.Unavailable,
            UnavailableReason = "Worktree changes are unavailable for this connection.",
        });
}

public sealed partial class WorkerBridge
{
    public Task<WorktreeChangesResult> GetWorktreeChangesAsync(
        GetWorktreeChangesRequest request,
        CancellationToken cancellationToken)
        => RequireRpc().InvokeWithCancellationAsync<WorktreeChangesResult>(
            "worker/worktree/changes",
            new object[] { request },
            cancellationToken);
}
