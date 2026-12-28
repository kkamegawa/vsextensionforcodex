using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_ReadAndDismissUseThe180Contract()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.180.0" }),
                "account/workspaceMessages/read" => JsonSerializer.SerializeToElement(new
                {
                    featureEnabled = true,
                    gateway = new { scopeId = "gateway-scope", dismissedMessageId = (string?)null },
                    messages = new[]
                    {
                        new { messageId = "message-1", messageType = "announcement", messageBody = "Notice", createdAt = 1, archivedAt = (double?)null },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        GatewayWorkspaceAnnouncementSnapshot snapshot = await service.GetGatewayWorkspaceAnnouncementAsync(CancellationToken.None);
        bool dismissed = await service.DismissGatewayWorkspaceAnnouncementAsync("gateway-scope", "message-1", CancellationToken.None);

        Assert.AreEqual("gateway-scope", snapshot.ScopeId);
        Assert.AreEqual("message-1", snapshot.MessageId);
        Assert.AreEqual("Notice", snapshot.Message);
        Assert.IsTrue(dismissed);
        Assert.AreEqual(2, connection.Requests.Count(request => request.Method == "account/workspaceMessages/read"));
        Assert.IsTrue(connection.Requests.Where(request => request.Method == "account/workspaceMessages/read").All(request => request.Parameters is null),
            "The 0.180 read method omits params rather than sending an empty object.");
        Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "account/organizationMessages/dismiss"));
        JsonElement dismissParameters = ParametersFor(connection, "account/organizationMessages/dismiss");
        Assert.AreEqual("gateway-scope", dismissParameters.GetProperty("scopeId").GetString());
        Assert.AreEqual("message-1", dismissParameters.GetProperty("messageId").GetString());
    }

    [TestMethod]
    [DataRow("changed-scope", "message-1")]
    [DataRow("gateway-scope", "message-2")]
    public async Task GatewayWorkspaceAnnouncement_DismissRejectsChangedScopeOrPublication(string scopeId, string messageId)
    {
        int reads = 0;
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.180.0" }),
                "account/workspaceMessages/read" => JsonSerializer.SerializeToElement(new
                {
                    featureEnabled = true,
                    gateway = new { scopeId, dismissedMessageId = (string?)null },
                    messages = new[]
                    {
                        new
                        {
                            messageId,
                            messageType = "announcement",
                            messageBody = "Notice",
                            createdAt = ++reads,
                            archivedAt = (double?)null,
                        },
                    },
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        bool dismissed = await service.DismissGatewayWorkspaceAnnouncementAsync("gateway-scope", "message-1", CancellationToken.None);

        Assert.IsFalse(dismissed);
        Assert.AreEqual(1, reads);
        Assert.IsFalse(connection.Requests.Any(request => request.Method == "account/organizationMessages/dismiss"));
    }

    [TestMethod]
    public async Task GatewayWorkspaceAnnouncement_IsNotReadForLegacyPeer()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = "codex-cli/0.179.0" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        GatewayWorkspaceAnnouncementSnapshot snapshot = await service.GetGatewayWorkspaceAnnouncementAsync(CancellationToken.None);
        bool dismissed = await service.DismissGatewayWorkspaceAnnouncementAsync("gateway-scope", "message-1", CancellationToken.None);

        Assert.IsNull(snapshot.ScopeId);
        Assert.IsFalse(dismissed);
        Assert.IsFalse(connection.Requests.Any(request => request.Method is "account/workspaceMessages/read" or "account/organizationMessages/dismiss"));
    }
}
