using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using McpRegistrationKey = Codex.VisualStudio.Worker.CodexSessionService.McpRegistrationKey;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class McpStatusReadOrderTests
{
    private static readonly McpRegistrationKey Registration = new("docs", "thread-a", true, "environment-a");
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task NotificationDuringQuery_RejectsStaleResponseAndWaitsForReconciliation()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query query = order.Begin(key => key == Registration);

        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        Assert.IsFalse(order.Observe(Registration, McpRuntimeStatus.Connected, 1250));
        Assert.IsFalse(order.TryApply(query, Registration, McpRuntimeStatus.Failed, null));
        Assert.AreEqual((McpRuntimeStatus.Connected, 1250L), order.Latest(Registration));

        (Task? wait, bool read, bool uncertain) = order.ReserveFollowUp(Registration, Now);
        Assert.IsNotNull(wait);
        Assert.IsFalse(wait.IsCompleted);
        Assert.IsFalse(read);
        Assert.IsFalse(uncertain);

        order.Complete(query);
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        (wait, read, uncertain) = order.ReserveFollowUp(Registration, Now);
        Assert.IsNull(wait);
        Assert.IsTrue(read);
        Assert.IsFalse(uncertain);

        McpStatusReadOrder.Query followUp = order.Begin(key => key == Registration);
        Assert.IsTrue(order.TryApply(followUp, Registration, McpRuntimeStatus.Connected, 1250));
        order.Complete(followUp);
        Assert.AreEqual((McpRuntimeStatus.Connected, 1250L), order.Latest(Registration));
        Assert.AreEqual((null as Task, false, false), order.ReserveFollowUp(Registration, Now));
    }

    [TestMethod]
    public void NewerQueryCompletedFirst_PreventsOlderQueryFromOverwritingIt()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query older = order.Begin(key => key == Registration);
        McpStatusReadOrder.Query newer = order.Begin(key => key == Registration);

        Assert.IsTrue(order.TryApply(newer, Registration, McpRuntimeStatus.Connected, 42));
        order.Complete(newer);
        Assert.IsFalse(order.TryApply(older, Registration, McpRuntimeStatus.Failed, null));
        Assert.AreEqual((McpRuntimeStatus.Connected, 42L), order.Latest(Registration));
        order.Complete(older);

        // A stale response alone does not schedule another read.
        Assert.AreEqual((null as Task, false, false), order.ReserveFollowUp(Registration, Now));
    }

    [TestMethod]
    public void SameNameDifferentEnvironmentOrThread_UpdatesRemainIndependent()
    {
        var order = new McpStatusReadOrder();
        McpRegistrationKey otherEnvironment = Registration with { EnvironmentId = "environment-b" };
        McpRegistrationKey otherThread = Registration with { ThreadId = "thread-b" };
        McpStatusReadOrder.Query query = order.Begin(key => key == Registration);

        Assert.IsFalse(order.Observe(otherEnvironment, McpRuntimeStatus.Failed, null));
        Assert.IsFalse(order.Observe(otherThread, McpRuntimeStatus.Starting, null));
        Assert.IsTrue(order.TryApply(query, Registration, McpRuntimeStatus.Connected, 10));
        order.Complete(query);

        Assert.AreEqual((McpRuntimeStatus.Connected, 10L), order.Latest(Registration));
        Assert.AreEqual((McpRuntimeStatus.Failed, null as long?), order.Latest(otherEnvironment));
        Assert.AreEqual((McpRuntimeStatus.Starting, null as long?), order.Latest(otherThread));
        Assert.AreEqual((null as Task, false, false), order.ReserveFollowUp(otherEnvironment, Now));

        // Separate connection generations use separate order instances.
        var nextConnection = new McpStatusReadOrder();
        Assert.AreEqual((null as McpRuntimeStatus?, null as long?), nextConnection.Latest(Registration));
    }

    [TestMethod]
    public void AmbiguousEvents_CoalesceAndLimitFollowUpsPerRegistration()
    {
        var order = new McpStatusReadOrder();
        McpRegistrationKey other = Registration with { EnvironmentId = "environment-b" };
        McpStatusReadOrder.Query initial = order.Begin(_ => true);

        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        Assert.IsFalse(order.Observe(Registration, McpRuntimeStatus.Starting, null));
        Assert.IsTrue(order.Observe(other, McpRuntimeStatus.Failed, null));
        Assert.IsNotNull(order.ReserveFollowUp(Registration, Now).Wait);
        order.Complete(initial);

        Assert.IsTrue(order.ReserveFollowUp(Registration, Now).Read);
        Assert.IsFalse(order.ReserveFollowUp(Registration, Now).Read);
        Assert.IsTrue(order.ReserveFollowUp(other, Now).Read);

        McpStatusReadOrder.Query followUp = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        Assert.IsFalse(order.Observe(Registration, McpRuntimeStatus.Starting, null));
        Assert.IsNotNull(order.ReserveFollowUp(Registration, Now.AddSeconds(29)).Wait);
        Assert.IsFalse(order.TryApply(followUp, Registration, McpRuntimeStatus.Connected, 100));
        order.Complete(followUp);

        (Task? wait, bool read, bool uncertain) = order.ReserveFollowUp(Registration, Now.AddSeconds(29));
        Assert.IsNull(wait);
        Assert.IsFalse(read);
        Assert.IsTrue(uncertain);
        Assert.IsTrue(order.MarkUncertain(Registration));
        Assert.AreEqual((McpRuntimeStatus.Unknown, null as long?), order.Latest(Registration));

        // A definitive notification restores a known state without another query.
        Assert.IsFalse(order.Observe(Registration, McpRuntimeStatus.Connected, 50));
        Assert.AreEqual((McpRuntimeStatus.Connected, 50L), order.Latest(Registration));

        McpStatusReadOrder.Query later = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Starting, null));
        order.Complete(later);
        Assert.IsTrue(order.ReserveFollowUp(Registration, Now.AddSeconds(30)).Read);
    }

    [TestMethod]
    public void NewQueryAfterNotification_MakesScheduledFollowUpUnnecessary()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query old = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Starting, null));
        McpStatusReadOrder.Query manual = order.Begin(key => key == Registration);
        order.Complete(old);
        Assert.IsTrue(order.TryApply(manual, Registration, McpRuntimeStatus.Connected, 20));
        order.Complete(manual);

        Assert.AreEqual((null as Task, false, false), order.ReserveFollowUp(Registration, Now));
        Assert.AreEqual((McpRuntimeStatus.Connected, 20L), order.Latest(Registration));
    }

    [TestMethod]
    public void UncertaintyReservation_CannotOverwriteNewerNotificationOrQuery()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query initial = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        order.Complete(initial);
        Assert.IsTrue(order.ReserveFollowUp(Registration, Now).Read);

        McpStatusReadOrder.Query followUp = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Starting, null));
        order.Complete(followUp);
        Assert.IsTrue(order.ReserveFollowUp(Registration, Now.AddSeconds(1)).Uncertain);

        Assert.IsFalse(order.Observe(Registration, McpRuntimeStatus.Connected, 75));
        Assert.IsFalse(order.MarkUncertain(Registration));
        Assert.AreEqual((McpRuntimeStatus.Connected, 75L), order.Latest(Registration));

        McpStatusReadOrder.Query retry = order.Begin(key => key == Registration);
        Assert.IsFalse(order.TryMarkQueryUncertain(followUp, Registration));
        Assert.IsTrue(order.TryMarkQueryUncertain(retry, Registration));
        Assert.IsFalse(order.TryApply(retry, Registration, McpRuntimeStatus.Failed, null));
        order.Complete(retry);
    }

    [TestMethod]
    public void StagedPages_AreRevalidatedBeforePublication()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query query = order.Begin(key => key == Registration);
        Assert.IsTrue(order.IsCurrent(query, Registration));
        Assert.IsNull(order.Latest(Registration).Status);

        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Connected, 100));
        Assert.IsFalse(order.IsCurrent(query, Registration));
        Assert.IsFalse(order.TryApply(query, Registration, McpRuntimeStatus.Failed, null));
        Assert.IsFalse(order.TryMarkQueryUncertain(query, Registration));
        Assert.AreEqual((McpRuntimeStatus.Connected, 100L), order.Latest(Registration));
        order.Complete(query);
    }

    [TestMethod]
    public void EntryEviction_InvalidatesMatchingQueriesWithoutDroppingLiveQueries()
    {
        var order = new McpStatusReadOrder();
        McpRegistrationKey other = Registration with { ServerName = "other" };
        McpStatusReadOrder.Query query = order.Begin(key => key == Registration);
        McpStatusReadOrder.Query independent = order.Begin(key => key == other);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Connected, 20));

        for (int index = 0; index < McpStatusReadOrder.MaximumEntries; index++)
        {
            var noise = new McpRegistrationKey("server-" + index, "thread-a", true, "environment-a");
            Assert.IsFalse(order.Observe(noise, McpRuntimeStatus.Starting, null));
        }

        Assert.IsNull(order.Latest(Registration).Status);
        Assert.IsFalse(order.IsCurrent(query, Registration));
        Assert.IsFalse(order.TryApply(query, Registration, McpRuntimeStatus.Failed, null));
        Assert.IsTrue(order.TryApply(independent, other, McpRuntimeStatus.Connected, 10));
        order.Complete(query);
        order.Complete(independent);
    }

    [TestMethod]
    public void EvictedRegistration_CannotBypassFollowUpCooldown()
    {
        var order = new McpStatusReadOrder();
        McpStatusReadOrder.Query initial = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        order.Complete(initial);
        Assert.IsTrue(order.ReserveFollowUp(Registration, Now).Read);

        for (int index = 0; index < McpStatusReadOrder.MaximumEntries; index++)
        {
            var noise = new McpRegistrationKey("server-" + index, "thread-a", true, "environment-a");
            Assert.IsFalse(order.Observe(noise, McpRuntimeStatus.Starting, null));
        }

        McpStatusReadOrder.Query next = order.Begin(key => key == Registration);
        Assert.IsTrue(order.Observe(Registration, McpRuntimeStatus.Failed, null));
        order.Complete(next);
        Assert.IsTrue(order.ReserveFollowUp(Registration, Now.AddSeconds(1)).Uncertain);
    }
}
