using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    [DataRow("0.178.0", true, true)]
    [DataRow("0.179.0-alpha.1", true, true)]
    [DataRow("0.179.0", true, false)]
    [DataRow("0.179.1", true, false)]
    [DataRow("0.180.0", true, false)]
    [DataRow("0.178.0", false, false)]
    [DataRow("0.179.0", false, false)]
    public async Task LegacyPeerApprovalWarningPrecedesSessionGrant(
        string version, bool offersSession, bool expectsWarning)
    {
        var connection = CurrentTargetConnection(static (_, _) => null, version);
        await using var service = CreateService();
        ApprovalRequest? shown = null;
        service.ApprovalRequested += (request, cancellationToken) =>
        {
            shown = request;
            return service.ResolveApprovalAsync(new ResolveApprovalRequest
            {
                RequestId = request.RequestId,
                Decision = offersSession ? ApprovalDecision.AcceptForSession : ApprovalDecision.Accept,
            }, cancellationToken);
        };
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        JsonElement response = await connection.EmitRequestAsync(
            "warning",
            "item/commandExecution/requestApproval",
            new
            {
                command = "dotnet build",
                cwd = Options().WorkingDirectory,
                itemId = "item-1",
                threadId = "thread-1",
                turnId = "turn-1",
                startedAtMs = 1L,
                reason = "Original reason",
                availableDecisions = offersSession
                    ? new[] { "accept", "acceptForSession", "decline", "cancel" }
                    : new[] { "accept", "decline", "cancel" },
            });

        Assert.IsNotNull(shown);
        StringAssert.Contains(shown.Reason!, "Original reason");
        Assert.AreEqual(expectsWarning, shown.Reason!.Contains(
            "This server may execute retries without a separate approval prompt.", StringComparison.Ordinal));
        Assert.AreEqual(offersSession ? "acceptForSession" : "accept", response.GetProperty("decision").GetString());
    }

    [TestMethod]
    public async Task LegacyPeerApprovalWarningUnknownVersionCannotInitialize()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "initialize"
                ? JsonSerializer.SerializeToElement(new { userAgent = "unknown" })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();

        await Assert.ThrowsExactlyAsync<UnsupportedCodexVersionException>(
            () => service.InitializeAsync(connection, Options(), CancellationToken.None));

        Assert.IsFalse(connection.Notifications.Any(notification => notification.Method == "initialized"));
    }
}
