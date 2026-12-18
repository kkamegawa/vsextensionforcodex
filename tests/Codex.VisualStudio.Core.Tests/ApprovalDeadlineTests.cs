using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.TestSupport;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class ApprovalDeadlineTests
{
    [TestMethod]
    public void QueuedApprovals_ExpireIndependentlyAndRejectLateReplies()
    {
        var clock = new ApprovalTestTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        using var registry = new PendingInteractionRegistry(clock);
        using JsonDocument firstId = JsonDocument.Parse("1");
        using JsonDocument secondId = JsonDocument.Parse("2");
        using JsonDocument parameters = JsonDocument.Parse("""{"itemId":"same-item","approvalId":"opaque"}""");
        using JsonDocument timeout = JsonDocument.Parse("""{"decision":"cancel"}""");
        using JsonDocument reply = JsonDocument.Parse("""{"decision":"accept"}""");
        var firstKey = new PendingInteractionKey(1, JsonRpcRequestId.GetKey(firstId.RootElement));
        var secondKey = new PendingInteractionKey(1, JsonRpcRequestId.GetKey(secondId.RootElement));
        Assert.IsTrue(registry.TryAdd(firstKey, "item/commandExecution/requestApproval", firstId.RootElement,
            parameters.RootElement, TimeSpan.FromMinutes(5), timeout.RootElement, out PendingInteractionEntry first));
        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.IsTrue(registry.TryAdd(secondKey, "item/commandExecution/requestApproval", secondId.RootElement,
            parameters.RootElement, TimeSpan.FromMinutes(5), timeout.RootElement, out PendingInteractionEntry second));
        Assert.AreNotEqual(first.InteractionId, second.InteractionId);

        clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(29));
        Assert.IsFalse(first.Completion.IsCompleted);
        Assert.IsFalse(second.Completion.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(PendingInteractionCompletionKind.TimedOut, first.Completion.Result.Kind);
        Assert.AreEqual("cancel", first.Completion.Result.Response.GetProperty("decision").GetString());
        Assert.IsFalse(registry.TryComplete(firstKey, first, reply.RootElement));
        Assert.IsFalse(second.Completion.IsCompleted);
        Assert.IsTrue(registry.TryGetByInteractionId(1, second.InteractionId, out _));

        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.AreEqual(PendingInteractionCompletionKind.TimedOut, second.Completion.Result.Kind);
        Assert.IsFalse(registry.TryComplete(secondKey, second, reply.RootElement));
        Assert.IsFalse(registry.TryGetByInteractionId(1, second.InteractionId, out _));
    }
}
