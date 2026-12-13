using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public partial interface ICodexSessionService
{
    Task<WorktreeChangesResult> GetWorktreeChangesAsync(GetWorktreeChangesRequest request, CancellationToken cancellationToken);
}

public sealed partial class CodexSessionService
{
    private readonly GitWorktreeChangesReader gitWorktreeChangesReader = new();

    public async Task<WorktreeChangesResult> GetWorktreeChangesAsync(
        GetWorktreeChangesRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        ValidateDailyUseOwner(request, context);
        if (!context.IsLocal)
        {
            return new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Unavailable,
                UnavailableReason = "Worktree changes are unavailable for a remote app-server connection.",
            };
        }

        string workingDirectory = options.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(request.ThreadId))
        {
            ThreadSummary thread = await ReadThreadAsync(request.ThreadId, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            ValidateDailyUseOwner(request, context);
            if (!LocalPath.TryCreate(options.WorkingDirectory, out LocalPath root)
                || !LocalPath.TryCreate(thread.Cwd ?? string.Empty, out LocalPath cwd)
                || !localPathBoundary.IsWithinRoot(root, cwd)
                || !IsSafeLocalWorkingDirectory(thread.Cwd))
            {
                return new WorktreeChangesResult
                {
                    Availability = WorktreeChangesAvailability.Unavailable,
                    UnavailableReason = "The selected conversation working directory is unavailable for local Git review.",
                };
            }

            workingDirectory = cwd.Value;
        }
        else if (!IsSafeLocalWorkingDirectory(workingDirectory))
        {
            return new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Unavailable,
                UnavailableReason = "The active working directory is unavailable for local Git review.",
            };
        }

        WorktreeChangesResult result = await gitWorktreeChangesReader.ReadAsync(
            workingDirectory,
            request.Category,
            request.RelativePath,
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        ValidateDailyUseOwner(request, context);
        return result;
    }

    internal static bool IsSafeLocalWorkingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || string.Equals(path, RemoteWorkingDirectoryLabel, StringComparison.Ordinal)
            || path.Length > 4096
            || path.Contains('\0'))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path) && Directory.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

public sealed partial class WorkerRpcService
{
    public Task<WorktreeChangesResult> GetWorktreeChangesAsync(
        GetWorktreeChangesRequest request,
        CancellationToken cancellationToken)
        => ExecuteOwnerScopedAsync(
            request,
            async () =>
            {
                ValidateOwnerScope(request);
                WorktreeChangesResult result = await session.GetWorktreeChangesAsync(request, cancellationToken).ConfigureAwait(false);
                ValidateOwnerScope(request);
                return result;
            },
            cancellationToken);
}
