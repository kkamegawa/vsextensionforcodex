using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class PermissionRecoveryStateTests
{
    [TestMethod]
    [DataRow("owner-a", "owner-a", true, true)]
    [DataRow("owner-a", "owner-b", true, false)]
    [DataRow("owner-a", "owner-a", false, false)]
    [DataRow(null, "owner-a", true, false)]
    [DataRow("owner-a", null, true, false)]
    [DataRow(null, null, true, false)]
    public void RecoveryRequiresKnownMatchingOwnerAndTarget(string? saved, string? current, bool targetMatches, bool expected)
    {
        Assert.AreEqual(expected, PermissionRecoveryState.CanRestoreOwner(saved, current, targetMatches));
    }

    [TestMethod]
    public void ReconcileRequiresMatchingThreadAndWorkspaceScope()
    {
        var recovery = new PermissionRecoveryState();
        EffectiveApprovalState previous = Permissions("thread-1", "root-a");
        recovery.Begin(Guid.Empty, "thread-1", new StartTurnRequest
        {
            ThreadId = "thread-1",
            ApprovalPolicy = "on-request",
        }, previous);
        recovery.Disconnected();

        Assert.IsTrue(recovery.IsHeld("thread-1"));
        Assert.IsFalse(recovery.Reconcile("thread-1", Permissions("thread-2", "root-a")));
        Assert.IsFalse(recovery.Reconcile("thread-1", Permissions("thread-1", "root-b")));
        Assert.IsTrue(recovery.IsHeld("thread-1"));
        Assert.IsTrue(recovery.Reconcile("thread-1", Permissions("thread-1", "root-a")));
        Assert.IsFalse(recovery.IsHeld("thread-1"));
    }

    [TestMethod]
    public void ExplicitReviewCannotAuthorizeAChangedScope()
    {
        var recovery = new PermissionRecoveryState();
        recovery.Hold("thread-1");
        Assert.IsFalse(recovery.UseReported("thread-1", Permissions("thread-2", "root-a")));
        Assert.IsTrue(recovery.UseReported("thread-1", Permissions("thread-1", "root-a")));
        Assert.IsTrue(recovery.CanSend("thread-1", Permissions("thread-1", "root-a")));
        Assert.IsFalse(recovery.CanSend("thread-1", Permissions("thread-1", "root-b")));
        Assert.IsTrue(recovery.IsHeld("thread-1"));
    }

    [TestMethod]
    public void SelectingModeClearsPreviouslyAcceptedReportedPermissions()
    {
        var recovery = new PermissionRecoveryState();
        EffectiveApprovalState permissions = Permissions("thread-1", "root-a");
        recovery.Hold("thread-1");

        Assert.IsTrue(recovery.UseReported("thread-1", permissions));
        Assert.IsTrue(recovery.UsesReported("thread-1", permissions));

        recovery.SelectMode("thread-1");

        Assert.IsFalse(recovery.UsesReported("thread-1", permissions));
        Assert.IsTrue(recovery.CanSend("thread-1", permissions));
    }

    [TestMethod]
    public async Task ConcurrentRecoveryTransitionsRemainSafe()
    {
        var recovery = new PermissionRecoveryState();
        EffectiveApprovalState permissions = Permissions("thread-1", "root-a");
        StartTurnRequest request = new() { ThreadId = "thread-1", ApprovalPolicy = "on-request" };
        Task[] transitions = Enumerable.Range(0, 12).Select(worker => Task.Run(() =>
        {
            for (int index = 0; index < 250; index++)
            {
                var operation = Guid.NewGuid();
                recovery.Begin(operation, "thread-1", request, permissions);
                _ = recovery.IsHeld("thread-1");
                if ((index & 1) == 0)
                {
                    recovery.Disconnected();
                }

                recovery.End(operation, outcomeUnknown: true);
                _ = recovery.CanSend("thread-1", permissions);
                _ = recovery.UseReported("thread-1", permissions);
                _ = recovery.Reconcile("thread-1", permissions);
                if ((index & 3) == 0)
                {
                    _ = recovery.DiscardHolds();
                }
            }
        })).ToArray();

        await Task.WhenAll(transitions);
    }

    [TestMethod]
    public void AutomaticallyReconciledPermissionsAreCheckedAgainBeforeSending()
    {
        var recovery = new PermissionRecoveryState();
        EffectiveApprovalState previous = Permissions("thread-1", "root-a");
        recovery.Begin(Guid.NewGuid(), "thread-1", new StartTurnRequest
        {
            ThreadId = "thread-1",
            ApprovalPolicy = "on-request",
        }, previous);
        recovery.Disconnected();
        Assert.IsTrue(recovery.Reconcile("thread-1", previous));
        Assert.IsTrue(recovery.CanSend("thread-1", previous));
        Assert.IsFalse(recovery.CanSend("thread-1", Permissions("thread-1", "root-b")));
        Assert.IsTrue(recovery.IsHeld("thread-1"));
    }

    [TestMethod]
    public void HoldPreservesAnExistingExpectation()
    {
        var recovery = new PermissionRecoveryState();
        EffectiveApprovalState previous = Permissions("thread-1", "root-a");
        recovery.Begin(Guid.NewGuid(), "thread-1", new StartTurnRequest
        {
            ThreadId = "thread-1",
            ApprovalPolicy = "on-request",
        }, previous);
        recovery.Disconnected();
        recovery.Hold("thread-1");

        Assert.IsFalse(recovery.Reconcile("thread-1", Permissions("thread-1", "root-b")));
        Assert.IsTrue(recovery.Reconcile("thread-1", previous));
    }

    [TestMethod]
    public void NullWritableRootsCannotConfirmPermissions()
    {
        EffectiveApprovalState state = Permissions("thread-1", "root-a");
        state.WritableRoots = null!;
        Assert.IsFalse(PermissionRecoveryState.IsConfirmedFor("thread-1", state));
    }

    [TestMethod]
    public void QueueRecoveryMergesWithoutDroppingOrReorderingCommands()
    {
        var coordinator = new SlashCommandCoordinator();
        var definition = new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, false, true);
        var first = new SlashCommandInvocation(definition, "first", "/plan first");
        var second = new SlashCommandInvocation(definition, "second", "/plan second");
        coordinator.Schedule(first, "thread-1", turnActive: true);
        var held = coordinator.TakeForRecovery();
        coordinator.Schedule(second, "thread-1", turnActive: true);

        Assert.IsTrue(coordinator.TryRestoreAfterRecovery(held));
        Assert.IsTrue(coordinator.TryDequeue("thread-1", out var restoredFirst));
        Assert.IsTrue(coordinator.TryDequeue("thread-1", out var restoredSecond));
        Assert.AreEqual(first, restoredFirst);
        Assert.AreEqual(second, restoredSecond);
    }

    [TestMethod]
    public void QueueRecoveryKeepsPlanTurnsWhenASettingUsesTheSameCommand()
    {
        var coordinator = new SlashCommandCoordinator();
        var definition = new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, true, false);
        var turn = new SlashCommandInvocation(definition, "work", "/plan work");
        var setting = new SlashCommandInvocation(definition, "", "/plan");
        coordinator.Schedule(turn, "thread-1", turnActive: true);
        var held = coordinator.TakeForRecovery();
        coordinator.Schedule(setting, "thread-1", turnActive: true);

        Assert.IsTrue(coordinator.TryRestoreAfterRecovery(held));
        Assert.IsTrue(coordinator.TryDequeue("thread-1", out var restoredTurn));
        Assert.IsTrue(coordinator.TryDequeue("thread-1", out var restoredSetting));
        Assert.AreEqual(turn, restoredTurn);
        Assert.AreEqual(setting, restoredSetting);
    }

    [TestMethod]
    public void QueueRecoveryKeepsSnapshotWhenMergedQueueWouldOverflow()
    {
        var coordinator = new SlashCommandCoordinator();
        var definition = new SlashCommandDefinition(SlashCommandId.Plan, "plan", "Plan", SlashCommandArgumentKind.OptionalText, true, false, true);
        var command = new SlashCommandInvocation(definition, "work", "/plan work");
        coordinator.Schedule(command, "thread-1", turnActive: true);
        var held = coordinator.TakeForRecovery();
        for (int index = 0; index < SlashCommandCoordinator.MaximumQueuedCommands; index++)
        {
            coordinator.Schedule(command, "thread-1", turnActive: true);
        }

        Assert.IsFalse(coordinator.TryRestoreAfterRecovery(held));
        Assert.AreEqual(SlashCommandCoordinator.MaximumQueuedCommands, coordinator.GetQueueCount("thread-1"));
        Assert.AreEqual(1, held["thread-1"].Length);
    }

    private static EffectiveApprovalState Permissions(string thread, string scope)
        => new()
        {
            ThreadId = thread,
            ScopeFingerprint = scope,
            IsConfirmed = true,
            ApprovalPolicy = "on-request",
            ApprovalsReviewer = "user",
            SandboxMode = "workspaceWrite",
        };
}
