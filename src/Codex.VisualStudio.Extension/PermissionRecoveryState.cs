using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

internal sealed record PermissionExpectation(string? Policy, string? Reviewer, string? Sandbox, string? Profile, string? ScopeFingerprint)
{
    internal static PermissionExpectation? From(StartTurnRequest request, EffectiveApprovalState? previous)
        => request.ApprovalPolicy is not null || request.ApprovalsReviewer is not null
            || request.SandboxMode is not null || request.Permissions is not null
            ? new(request.ApprovalPolicy, request.ApprovalsReviewer, request.SandboxMode, request.Permissions,
                PermissionRecoveryState.IsConfirmedFor(request.ThreadId, previous) ? previous?.ScopeFingerprint : null)
            : null;

    internal bool Matches(EffectiveApprovalState state)
        => ScopeFingerprint is not null && string.Equals(ScopeFingerprint, state.ScopeFingerprint, StringComparison.Ordinal)
            && (Policy is null || string.Equals(Policy, state.ApprovalPolicy, StringComparison.Ordinal))
            && (Reviewer is null || string.Equals(Reviewer, state.ApprovalsReviewer, StringComparison.Ordinal))
            && (Sandbox is null || string.Equals(Sandbox, state.SandboxMode, StringComparison.Ordinal))
            && (Profile is null || string.Equals(Profile, state.ActivePermissionProfile, StringComparison.Ordinal));
}

// Owned by the UI thread. A failed or disconnected send is never retried here.
internal sealed class PermissionRecoveryState
{
    private sealed record ReportedPermissions(
        string Scope, string? Policy, string? PolicyDetails, string? Reviewer, string? Sandbox,
        string? SandboxDetails, string? Profile);

    private readonly Dictionary<Guid, (string ThreadId, PermissionExpectation Expected)> pending = [];
    private readonly Dictionary<string, PermissionExpectation?> holds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReportedPermissions> useReported = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReportedPermissions> accepted = new(StringComparer.Ordinal);

    internal static bool CanRestoreOwner(string? savedOwner, string? currentOwner, bool targetMatches)
        => !string.IsNullOrWhiteSpace(savedOwner) && !string.IsNullOrWhiteSpace(currentOwner)
            && string.Equals(savedOwner, currentOwner, StringComparison.Ordinal) && targetMatches;

    internal bool HasHolds => holds.Count != 0;

    internal bool HasPendingChanges => pending.Count != 0;

    internal void Begin(Guid operation, string threadId, StartTurnRequest request, EffectiveApprovalState? previous)
    {
        if (PermissionExpectation.From(request, previous) is { } expected)
        {
            pending[operation] = (threadId, expected);
        }
    }

    internal void End(Guid operation, bool outcomeUnknown)
    {
        if (pending.Remove(operation, out var item) && outcomeUnknown)
        {
            holds[item.ThreadId] = item.Expected;
        }
    }

    internal void Disconnected()
    {
        foreach (var item in pending.Values)
        {
            holds[item.ThreadId] = item.Expected;
        }

        pending.Clear();
    }

    internal void Hold(string threadId) => holds.TryAdd(threadId, null);

    internal string[] DiscardHolds()
    {
        string[] threads = holds.Keys.ToArray();
        foreach (string thread in threads)
        {
            holds.Remove(thread);
            useReported.Remove(thread);
            accepted.Remove(thread);
        }

        return threads;
    }

    internal bool IsHeld(string? threadId) => threadId is not null && holds.ContainsKey(threadId);

    internal bool Reconcile(string threadId, EffectiveApprovalState? state)
    {
        if (holds.TryGetValue(threadId, out PermissionExpectation? expected)
            && expected is not null && IsConfirmedFor(threadId, state) && expected.Matches(state!))
        {
            holds.Remove(threadId);
            accepted[threadId] = Describe(state!);
            return true;
        }

        return false;
    }

    internal bool UseReported(string threadId, EffectiveApprovalState? state)
    {
        if (!IsHeld(threadId) || !IsConfirmedFor(threadId, state))
        {
            return false;
        }

        holds.Remove(threadId);
        if (string.IsNullOrWhiteSpace(state!.ScopeFingerprint))
        {
            holds[threadId] = null;
            return false;
        }

        useReported[threadId] = Describe(state);
        accepted[threadId] = Describe(state);
        return true;
    }

    internal bool UsesReported(string threadId, EffectiveApprovalState? state)
        => useReported.TryGetValue(threadId, out ReportedPermissions? permissions)
            && IsConfirmedFor(threadId, state)
            && permissions == Describe(state!);

    internal bool CanSend(string threadId, EffectiveApprovalState? state)
    {
        if (IsHeld(threadId))
        {
            return false;
        }

        if (accepted.TryGetValue(threadId, out ReportedPermissions? expected)
            && (!IsConfirmedFor(threadId, state) || string.IsNullOrWhiteSpace(state!.ScopeFingerprint)
                || expected != Describe(state)))
        {
            Hold(threadId);
            useReported.Remove(threadId);
            accepted.Remove(threadId);
            return false;
        }

        return true;
    }

    private static ReportedPermissions Describe(EffectiveApprovalState state)
        => new(state.ScopeFingerprint!, state.ApprovalPolicy, state.ApprovalPolicyDetails,
            state.ApprovalsReviewer, state.SandboxMode, state.SandboxPolicyDetails, state.ActivePermissionProfile);

    internal void SelectMode(string threadId)
    {
        useReported.Remove(threadId);
        accepted.Remove(threadId);
    }

    internal static bool IsConfirmedFor(string threadId, EffectiveApprovalState? state)
        => state is { IsConfirmed: true, WritableRoots: not null } && string.Equals(threadId, state.ThreadId, StringComparison.Ordinal);
}
