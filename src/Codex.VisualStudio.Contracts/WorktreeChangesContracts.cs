using System.Runtime.Serialization;

namespace Codex.VisualStudio.Contracts;

public enum WorktreeChangeCategory
{
    Staged,
    Unstaged,
    Untracked,
}

public enum WorktreeChangesAvailability
{
    Available,
    Empty,
    Unavailable,
}

[DataContract]
public sealed class GetWorktreeChangesRequest : OwnerScopedRequest
{
    [DataMember]
    public string? ThreadId { get; set; }

    [DataMember]
    public WorktreeChangeCategory? Category { get; set; }

    // A path returned by the preceding read. The Worker verifies it against fresh Git status
    // before using it as a pathspec; callers cannot select a worktree root.
    [DataMember]
    public string? RelativePath { get; set; }
}

public sealed class WorktreeChangeItem
{
    public WorktreeChangeCategory Category { get; set; }

    public string RelativePath { get; set; } = string.Empty;

    public string? PreviousRelativePath { get; set; }

    public string ChangeKind { get; set; } = string.Empty;
}

public sealed class WorktreeChangesResult : AppServerOperationResult
{
    public WorktreeChangesAvailability Availability { get; set; }

    public IReadOnlyList<WorktreeChangeItem> Changes { get; set; } = Array.Empty<WorktreeChangeItem>();

    public string? SelectedRelativePath { get; set; }

    public string? SelectedDiff { get; set; }

    public int TotalCount { get; set; }

    public bool HasMoreChanges { get; set; }

    public bool DiffWasTruncated { get; set; }
}
