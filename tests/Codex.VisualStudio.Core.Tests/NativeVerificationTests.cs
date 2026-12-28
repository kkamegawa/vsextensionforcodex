using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    private const string ElicitationMethod = "mcpServer/elicitation/request";

    [TestMethod]
    [DoNotParallelize]
    public async Task NativeVerificationRefusalKeepsPayloadOutOfProjectionsErrorsAndWorkerLogs()
    {
        var connection = new RecordingConnection();
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        var notices = new List<UnsupportedInteractionNotice>();
        var transcript = new List<ConversationEvent>();
        service.UnsupportedInteraction += (notice, _) => { notices.Add(notice); return Task.CompletedTask; };
        service.ConversationEventReceived += (item, _) => { transcript.Add(item); return Task.CompletedTask; };

        // WorkerDiagnostics sends the same redacted line to stderr and diagnostics.log.
        TextWriter previous = Console.Error;
        using var log = new StringWriter();
        try
        {
            Console.SetError(log);
            JsonElement result = await connection.EmitRequestAsync("verify", ElicitationMethod, VerificationPayload())
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("cancel", result.GetProperty("action").GetString());

            // A malformed routing field exercises the RPC exception path before form parsing.
            JsonRpcRemoteException error = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() =>
                connection.EmitRequestAsync("invalid", ElicitationMethod, VerificationPayload(new { invalid = true })));
            Assert.AreEqual(-32602, error.Code);
            AssertNoVerificationSecrets(error.ToString());
            Assert.IsNull(error.ErrorData);
            AssertNoVerificationSecrets(JsonSerializer.Serialize(new { result, notices, transcript }));
            AssertNoVerificationSecrets(log.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }

        UnsupportedInteractionNotice notice = notices.Single();
        Assert.AreEqual(UnsupportedInteractionKind.UserVerification, notice.Kind);
        Assert.AreEqual("Native user verification is not supported by this client.", notice.Message);
        Assert.AreEqual("verification-thread", notice.ThreadId);
        Assert.IsNull(notice.ServerName);
        Assert.AreEqual(0, service.PendingInteractionCount);
    }

    [TestMethod]
    public async Task NativeVerificationLateNotificationsDoNotResolveReusedIdAndOwnerChangeRetiresPendingForm()
    {
        string email = "first@example.test";
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "account/read"
                ? JsonSerializer.SerializeToElement(new { account = new { type = "chatgpt", email, planType = "plus" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);
        await service.GetAccountStatusAsync(CancellationToken.None);
        int notices = 0, forms = 0, resolutions = 0;
        service.UnsupportedInteraction += (_, _) => { notices++; return Task.CompletedTask; };
        service.McpElicitationRequested += (_, _) => { forms++; return Task.CompletedTask; };
        service.McpElicitationResolved += (_, _) => { resolutions++; return Task.CompletedTask; };

        JsonElement result = await connection.EmitRequestAsync(18, ElicitationMethod, VerificationPayload())
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("cancel", result.GetProperty("action").GetString());
        await connection.EmitNotificationAsync("serverRequest/resolved", new { requestId = 18 });
        await connection.EmitNotificationAsync("$/cancelRequest", new { id = 18 });
        Assert.AreEqual(0, service.PendingInteractionCount);
        Assert.AreEqual(1, notices);
        Assert.AreEqual(0, forms);
        Assert.AreEqual(0, resolutions);

        // Reuse the refused wire ID for a supported form. A stale resolution marker would consume it.
        Task<JsonElement> pending = connection.EmitRequestAsync(18, ElicitationMethod, new
        {
            serverName = "docs", threadId = "verification-thread", mode = "form", message = "Select a name.",
            requestedSchema = new { type = "object", properties = new { name = new { type = "string" } } },
        });
        Assert.AreEqual(1, forms);
        Assert.AreEqual(1, service.PendingInteractionCount);
        email = "second@example.test";
        await connection.EmitNotificationAsync("account/updated", new { authMode = "chatgpt", planType = "plus" });
        await Assert.ThrowsExactlyAsync<JsonRpcRequestResolvedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(service.IsConnectionActive);
        Assert.AreEqual(0, service.PendingInteractionCount);
        Assert.AreEqual(0, resolutions);
    }

    private static object VerificationPayload(object? environmentId = null) => new
    {
        serverName = "docs", threadId = "verification-thread", mode = "openai/userVerification",
        challenge = "fake-secret-challenge", proof = "fake-secret-proof", environmentId,
    };

    private static void AssertNoVerificationSecrets(string output)
    {
        Assert.IsFalse(output.Contains("fake-secret-challenge", StringComparison.Ordinal));
        Assert.IsFalse(output.Contains("fake-secret-proof", StringComparison.Ordinal));
    }
}
