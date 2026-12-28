namespace Codex.VisualStudio.Contracts;

public sealed class GatewayWorkspaceAnnouncementSnapshot
{
    public string? ScopeId { get; set; }
    public string? DismissedMessageId { get; set; }
    public string? MessageId { get; set; }
    public string? Message { get; set; }
}

public sealed class GetGatewayWorkspaceAnnouncementRequest : OwnerScopedRequest
{
}

public sealed class DismissGatewayWorkspaceAnnouncementRequest : OwnerScopedRequest
{
    public string ScopeId { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;
}
