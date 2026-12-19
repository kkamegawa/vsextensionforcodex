using System.Net;
using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Unauthorized)]
    public async Task McpHttpFailureNotificationsDoNotReplayTurnsOrStartLogin(HttpStatusCode status)
    {
        // The CLI owns HTTP retries. Model the startup notifications it sends to the extension.
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "turn/start" => JsonSerializer.SerializeToElement(new { turn = new { id = "turn-1" } }),
                "mcpServerStatus/list" => JsonSerializer.SerializeToElement(new
                {
                    data = new[] { new { name = "docs", environmentId = "env-a" } },
                    nextCursor = (string?)null,
                }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.StartTurnAsync(
            new StartTurnRequest { ThreadId = "thread-1", Text = "first" }, CancellationToken.None);

        await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
        {
            name = "docs",
            environmentId = "env-a",
            threadId = "thread-1",
            status = "failed",
            failureReason = status == HttpStatusCode.Unauthorized ? "reauthenticationRequired" : null,
            error = $"HTTP {(int)status} {status}",
        });
        McpServerStatusInfo failed = (await service.ListMcpServersAsync(
            new ListMcpServersRequest { ThreadId = "thread-1" }, CancellationToken.None)).Servers.Single();
        Assert.AreEqual(
            status == HttpStatusCode.Unauthorized ? McpRuntimeStatus.AuthenticationRequired : McpRuntimeStatus.Failed,
            failed.RuntimeStatus);

        await connection.EmitNotificationAsync("turn/completed", new
        {
            threadId = "thread-1", turn = new { id = "turn-1", status = "completed" },
        });

        if (status == HttpStatusCode.ServiceUnavailable)
        {
            // A later turn can observe the CLI's recovery without a replay of the first turn.
            await service.StartTurnAsync(
                new StartTurnRequest { ThreadId = "thread-1", Text = "second" }, CancellationToken.None);
            await connection.EmitNotificationAsync("mcpServer/startupStatus/updated", new
            {
                name = "docs", environmentId = "env-a", threadId = "thread-1", status = "ready",
            });
            McpServerStatusInfo recovered = (await service.ListMcpServersAsync(
                new ListMcpServersRequest { ThreadId = "thread-1" }, CancellationToken.None)).Servers.Single();
            Assert.AreEqual(McpRuntimeStatus.Connected, recovered.RuntimeStatus);
        }

        Assert.AreEqual(status == HttpStatusCode.ServiceUnavailable ? 2 : 1,
            connection.Requests.Count(request => request.Method == "turn/start"));
        Assert.IsFalse(connection.Requests.Any(request => request.Method is "mcpServer/oauth/login" or "mcpServer/tools/call"),
            "Startup notifications must not start OAuth or replay tool calls.");
    }
}