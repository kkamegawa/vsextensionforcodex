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
