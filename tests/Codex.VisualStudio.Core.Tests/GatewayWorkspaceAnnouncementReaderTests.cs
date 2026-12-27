using System.Text.Json;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class GatewayWorkspaceAnnouncementReaderTests
{
    [TestMethod]
    public void Read_UsesUnarchivedAnnouncementAndIgnoresOtherTypes()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {
              "featureEnabled": true,
              "gateway": { "scopeId": "scope-1", "dismissedMessageId": "old" },
              "messages": [
                { "messageId": "headline", "messageType": "headline", "messageBody": "ignore", "archivedAt": null },
                { "messageId": "archived", "messageType": "announcement", "messageBody": "ignore", "archivedAt": 1 },
                { "messageId": "unknown", "messageType": "future", "messageBody": "ignore", "archivedAt": null },
                { "messageId": "new", "messageType": "announcement", "messageBody": "Visible notice", "archivedAt": null }
              ]
            }
            """);

        var snapshot = GatewayWorkspaceAnnouncementReader.Read(document.RootElement);

        Assert.AreEqual("scope-1", snapshot.ScopeId);
        Assert.AreEqual("old", snapshot.DismissedMessageId);
        Assert.AreEqual("new", snapshot.MessageId);
        Assert.AreEqual("Visible notice", snapshot.Message);
    }

    [TestMethod]
    public void Read_FiltersDismissedMessageOnlyAfterValidatingActiveAnnouncement()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {
              "featureEnabled": true,
              "gateway": { "scopeId": "scope-1", "dismissedMessageId": "same" },
              "messages": [
                { "messageId": "same", "messageType": "announcement", "messageBody": "Previously dismissed", "archivedAt": null }
              ]
            }
            """);

        var snapshot = GatewayWorkspaceAnnouncementReader.Read(document.RootElement);

        Assert.AreEqual("scope-1", snapshot.ScopeId);
        Assert.IsNull(snapshot.MessageId);
        Assert.IsNull(snapshot.Message);
    }

    [TestMethod]
    public void Read_RejectsMultipleActiveAnnouncementsBeforeDismissalFiltering()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {
              "featureEnabled": true,
              "gateway": { "scopeId": "scope-1", "dismissedMessageId": "first" },
              "messages": [
                { "messageId": "first", "messageType": "announcement", "messageBody": "Dismissed", "archivedAt": null },
                { "messageId": "second", "messageType": "announcement", "messageBody": "Current", "archivedAt": null }
              ]
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(() => GatewayWorkspaceAnnouncementReader.Read(document.RootElement));
    }

    [TestMethod]
    [DataRow("{\"messageId\":\" \",\"messageType\":\"announcement\",\"messageBody\":\"body\",\"archivedAt\":null}")]
    [DataRow("{\"messageId\":\"id\",\"messageType\":\"announcement\",\"messageBody\":\" \",\"archivedAt\":null}")]
    [DataRow("{\"messageId\":\"id\",\"messageType\":\"announcement\",\"messageBody\":\"body\"}")]
    public void Read_RejectsBlankOrMalformedActiveAnnouncements(string message)
    {
        using JsonDocument document = JsonDocument.Parse($"{{\"featureEnabled\":true,\"gateway\":{{\"scopeId\":\"scope-1\",\"dismissedMessageId\":null}},\"messages\":[{message}]}}");

        Assert.ThrowsExactly<InvalidDataException>(() => GatewayWorkspaceAnnouncementReader.Read(document.RootElement));
    }

    [TestMethod]
    [DataRow("{\"featureEnabled\":false,\"gateway\":null,\"messages\":[]}")]
    [DataRow("{\"featureEnabled\":true,\"gateway\":null,\"messages\":[]}")]
    public void Read_ReturnsEmptyWhenFeatureIsDisabledOrGatewayIsAbsent(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        var snapshot = GatewayWorkspaceAnnouncementReader.Read(document.RootElement);

        Assert.IsNull(snapshot.ScopeId);
        Assert.IsNull(snapshot.MessageId);
        Assert.IsNull(snapshot.Message);
    }

    [TestMethod]
    [DataRow("{\"featureEnabled\":true,\"gateway\":{},\"messages\":[]}")]
    [DataRow("{\"featureEnabled\":true,\"gateway\":{\"scopeId\":\" \",\"dismissedMessageId\":null},\"messages\":[]}")]
    [DataRow("{\"featureEnabled\":true,\"gateway\":{\"scopeId\":\"scope-1\",\"dismissedMessageId\":null},\"messages\":null}")]
    public void Read_RejectsMalformedEnabledSnapshots(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        Assert.ThrowsExactly<InvalidDataException>(() => GatewayWorkspaceAnnouncementReader.Read(document.RootElement));
    }
}
