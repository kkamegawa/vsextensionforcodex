using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class CommandApprovalClassificationTests
{
    [TestMethod]
    [DataRow("""{}""", "Command", false, true, true)]
    [DataRow("""{"kind":null,"approvalId":null}""", "Command", false, true, true)]
    [DataRow("""{"kind":"command","approvalId":"opaque"}""", "Command", true, true, false)]
    [DataRow("""{"kind":"writeStdin","approvalId":"opaque"}""", "WriteStdin", true, true, true)]
    [DataRow("""{"kind":"humanCommand","approvalId":"opaque"}""", "HumanCommand", true, true, false)]
    [DataRow("""{"kind":"future","approvalId":"opaque"}""", "Unknown", true, true, false)]
    [DataRow("""{"kind":4,"approvalId":null}""", "Unknown", false, true, false)]
    [DataRow("""{"kind":"writeStdin","approvalId":1}""", "WriteStdin", true, false, false)]
    [DataRow("""{"approvalId":""}""", "Command", true, false, false)]
    [DataRow("""{"approvalId":"  "}""", "Command", true, false, false)]
    public void Classify_SeparatesKindsAndValidatesOpaqueIds(
        string json, string kind, bool hasCallback, bool valid, bool reuse)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        CommandApprovalClassification result = CommandApprovalClassification.Classify(document.RootElement);
        Assert.AreEqual(Enum.Parse<CommandApprovalKind>(kind), result.Kind);
        Assert.AreEqual(hasCallback, result.HasCallback);
        Assert.AreEqual(valid, result.IsValid);
        Assert.AreEqual(reuse, result.AllowsSessionReuse);
    }

    [TestMethod]
    [DataRow("""{}""", "decline")]
    [DataRow("""{"availableDecisions":null}""", "decline")]
    [DataRow("""{"availableDecisions":["cancel","decline"]}""", "decline")]
    [DataRow("""{"availableDecisions":["cancel"]}""", "cancel")]
    public void Refusal_UsesOnlyAnOfferedOrDefaultRefusal(string json, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.AreEqual(expected, CommandApprovalClassification.Refusal(document.RootElement).GetProperty("decision").GetString());
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("\"invalid\"")]
    public void Refusal_WithNonObjectParametersReturnsInvalidParams(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonRpcRemoteException error = Assert.ThrowsExactly<JsonRpcRemoteException>(
            () => CommandApprovalClassification.Refusal(document.RootElement));
        Assert.AreEqual(-32602, error.Code);
    }

    [TestMethod]
    public void Refusal_WithoutAnAllowedDecisionFails()
    {
        using JsonDocument document = JsonDocument.Parse("""{"availableDecisions":["acceptForSession"]}""");
        JsonRpcRemoteException error = Assert.ThrowsExactly<JsonRpcRemoteException>(
            () => CommandApprovalClassification.Refusal(document.RootElement));
        Assert.AreEqual(-32602, error.Code);
    }
}
