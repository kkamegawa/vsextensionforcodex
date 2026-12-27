namespace Codex.VisualStudio.Contracts;

public sealed class ManagedWorkspaceAnnouncement
{
    public string ActionId { get; set; } = string.Empty;
    public string? DismissalKey { get; set; }
    public string SessionDismissalKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class ManagedWorkspaceAnnouncements
{
    public long Revision { get; set; }
    public string ScopeId { get; set; } = string.Empty;
    public bool IsStale { get; set; }
    public List<ManagedWorkspaceAnnouncement> Items { get; set; } = [];
}

public sealed class GetWorkspaceAnnouncementsRequest : OwnerScopedRequest
{
}

public sealed class DismissWorkspaceAnnouncementRequest : OwnerScopedRequest
{
    public string ActionId { get; set; } = string.Empty;
}
