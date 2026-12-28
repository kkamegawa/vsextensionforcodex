using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private const string DefaultReasoningSummaryMode = "auto";
    private static readonly string[] ReasoningSummaryModeIds = ["auto", "concise", "detailed", "none"];
    private readonly string reasoningSummaryHelpText = LocalizedStrings.Get("ReasoningSummary.HelpText");
    private string selectedReasoningSummaryId = DefaultReasoningSummaryMode;
    private string confirmedReasoningSummaryId = DefaultReasoningSummaryMode;
    private bool isSavingReasoningSummary;
    private string reasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.UsingCli");
    private string? reasoningSummaryReadPartition;
    private long? reasoningSummaryReadOwnerGeneration;
    private long? reasoningSummaryReadConnectionGeneration;
    private long reasoningSummaryOperation;
    private OwnerSnapshot? reasoningSummaryObservedOwner;

    [DataMember]
    public ObservableCollection<ReasoningSummaryOption> ReasoningSummaryModes { get; } =
    [
        new("auto", LocalizedStrings.Get("ReasoningSummary.Mode.Auto")),
        new("concise", LocalizedStrings.Get("ReasoningSummary.Mode.Concise")),
        new("detailed", LocalizedStrings.Get("ReasoningSummary.Mode.Detailed")),
        new("none", LocalizedStrings.Get("ReasoningSummary.Mode.None")),
    ];

    [DataMember]
    public string SelectedReasoningSummaryId
    {
        get => selectedReasoningSummaryId;
        set
        {
            string? normalized = NormalizeReasoningSummaryId(value);
            if (normalized is null
                || !IsReasoningSummaryEditable
                || isSavingReasoningSummary
                || string.Equals(selectedReasoningSummaryId, normalized, StringComparison.Ordinal))
            {
                return;
            }

            selectedReasoningSummaryId = normalized;
            OnPropertyChanged();
            _ = SaveReasoningSummaryAsync(normalized);
        }
    }

    [DataMember]
    public bool IsReasoningSummaryAvailable
        => Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy
            && CodexCliVersion.TryParse(Status.CodexVersion, out CodexCliVersion? version)
            && version is not null
            && version.CompareTo(CodexCliVersion.Parse(SupportedCodexVersions.Tier174)) >= 0;

    [DataMember]
    public bool IsReasoningSummaryEditable => Status.State == WorkerConnectionState.Ready && !isSavingReasoningSummary;

    [DataMember]
    public string ReasoningSummaryHelpText
        => reasoningSummaryHelpText;

    [DataMember]
    public string ReasoningSummaryStatusText
    {
        get => reasoningSummaryStatusText;
        private set => SetProperty(ref reasoningSummaryStatusText, markdown.ToSafeText(value).Trim());
    }

    private void OnReasoningSummaryStatusChanged(WorkerStatus value)
    {
        OnPropertyChanged(nameof(IsReasoningSummaryAvailable));
        OnPropertyChanged(nameof(IsReasoningSummaryEditable));
        OnPropertyChanged(nameof(ReasoningSummaryHelpText));
        OwnerSnapshot currentOwner = CaptureOwnerSnapshot();
        if (reasoningSummaryObservedOwner is OwnerSnapshot previousOwner && previousOwner != currentOwner)
        {
            Interlocked.Increment(ref reasoningSummaryOperation);
            isSavingReasoningSummary = false;
            OnPropertyChanged(nameof(IsReasoningSummaryEditable));
            reasoningSummaryReadPartition = null;
            reasoningSummaryReadOwnerGeneration = null;
            reasoningSummaryReadConnectionGeneration = null;
            selectedReasoningSummaryId = DefaultReasoningSummaryMode;
            OnPropertyChanged(nameof(SelectedReasoningSummaryId));
            ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.UsingCli");
        }

        reasoningSummaryObservedOwner = currentOwner;
        if (value.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy) || !IsReasoningSummaryAvailable)
        {
            return;
        }

        ConnectionTargetSnapshot? target = value.Target;
        if (target is null
            || (reasoningSummaryReadConnectionGeneration == target.Generation
                && reasoningSummaryReadOwnerGeneration == target.OwnerGeneration
                && string.Equals(reasoningSummaryReadPartition, target.StatePartitionFingerprint, StringComparison.Ordinal)))
        {
            return;
        }

        long operation = Interlocked.Increment(ref reasoningSummaryOperation);
        _ = RefreshReasoningSummaryAsync(currentOwner, operation);
    }

    private async Task RefreshReasoningSummaryAsync(OwnerSnapshot owner, long operation)
    {
        try
        {
            ReasoningSummarySettingResult result = await bridge.ReadReasoningSummaryAsync(
                StampOwner(new ReadReasoningSummaryRequest(), owner),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!IsCurrentOwner(owner)
                    || operation != Volatile.Read(ref reasoningSummaryOperation)
                    || !IsReasoningSummaryAvailable)
                {
                    return;
                }

                ApplyReasoningSummaryResult(result, requestedMode: null);
                if (result.IsSupported)
                {
                    reasoningSummaryReadPartition = owner.StatePartitionFingerprint;
                    reasoningSummaryReadOwnerGeneration = owner.OwnerGeneration;
                    reasoningSummaryReadConnectionGeneration = owner.ConnectionGeneration;
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ExtensionDiagnostics.Write($"Reasoning summary lookup failed ({exception.GetType().Name}).");
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && operation == Volatile.Read(ref reasoningSummaryOperation))
                {
                    reasoningSummaryReadPartition = null;
                    reasoningSummaryReadOwnerGeneration = null;
                    reasoningSummaryReadConnectionGeneration = null;
                    ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.ReadFailed");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && operation == Volatile.Read(ref reasoningSummaryOperation))
                {
                    isSavingReasoningSummary = false;
                    OnPropertyChanged(nameof(IsReasoningSummaryEditable));
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task SaveReasoningSummaryAsync(string requestedMode)
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long operation = Interlocked.Increment(ref reasoningSummaryOperation);
        isSavingReasoningSummary = true;
        OnPropertyChanged(nameof(IsReasoningSummaryEditable));
        ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.Saving");
        try
        {
            ReasoningSummarySettingResult result = await bridge.SetReasoningSummaryAsync(
                StampOwner(new SetReasoningSummaryRequest { Mode = requestedMode }, owner),
                lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && operation == Volatile.Read(ref reasoningSummaryOperation))
                {
                    ApplyReasoningSummaryResult(result, requestedMode);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ExtensionDiagnostics.Write($"Reasoning summary write failed ({exception.GetType().Name}).");
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && operation == Volatile.Read(ref reasoningSummaryOperation))
                {
                    RestoreReasoningSummarySelection(confirmedReasoningSummaryId);
                    ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.SaveFailed");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && operation == Volatile.Read(ref reasoningSummaryOperation))
                {
                    isSavingReasoningSummary = false;
                    OnPropertyChanged(nameof(IsReasoningSummaryEditable));
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyReasoningSummaryResult(ReasoningSummarySettingResult result, string? requestedMode)
    {
        if (!result.IsSupported)
        {
            if (requestedMode is not null)
            {
                RestoreReasoningSummarySelection(confirmedReasoningSummaryId);
            }

            ReasoningSummaryStatusText = result.UnavailableReason ?? LocalizedStrings.Get("ReasoningSummary.Status.Unavailable");
            return;
        }

        string? effectiveMode = NormalizeReasoningSummaryId(result.EffectiveMode);
        if (effectiveMode is not null)
        {
            confirmedReasoningSummaryId = effectiveMode;
            selectedReasoningSummaryId = effectiveMode;
            OnPropertyChanged(nameof(SelectedReasoningSummaryId));
        }
        else if (requestedMode is not null)
        {
            RestoreReasoningSummarySelection(confirmedReasoningSummaryId);
            ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.SaveFailed");
            return;
        }

        if (requestedMode is null)
        {
            ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.UsingCli");
        }
        else if (result.WasOverridden)
        {
            ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.SavedOverride");
        }
        else
        {
            ReasoningSummaryStatusText = LocalizedStrings.Get("ReasoningSummary.Status.Saved");
        }
    }

    private void RestoreReasoningSummarySelection(string? mode)
    {
        string restored = NormalizeReasoningSummaryId(mode) ?? DefaultReasoningSummaryMode;
        if (!string.Equals(selectedReasoningSummaryId, restored, StringComparison.Ordinal))
        {
            selectedReasoningSummaryId = restored;
            OnPropertyChanged(nameof(SelectedReasoningSummaryId));
        }
    }

    private static string? NormalizeReasoningSummaryId(string? value)
        => ReasoningSummaryModeIds.FirstOrDefault(mode => string.Equals(mode, value, StringComparison.OrdinalIgnoreCase));

    private void OnUsageProviderStatusChanged(WorkerStatus value)
    {
        ToggleUsageCommand?.RaiseCanExecuteChanged();
        lock (usageScopeGate)
        {
            if (IsUsageAvailable
                && latestRateLimits is not null
                && latestRateLimitsAt is DateTimeOffset refreshedAt
                && usageFetchedGeneration == Volatile.Read(ref usageConnectionGeneration)
                && string.Equals(usageRateLimitsThreadId, SelectedThread?.Id, StringComparison.Ordinal)
                && string.Equals(usageRateLimitsProviderId, CurrentModelProviderId, StringComparison.Ordinal))
            {
                Usage.Update(latestRateLimits, refreshedAt, markdown, CurrentModelProviderId, CurrentModelProviderName, completeLoad: false);
            }
        }
    }

    private string GetStatusProviderDisplayText()
    {
        string provider = CurrentModelProviderName;
        if (string.IsNullOrWhiteSpace(provider))
        {
            provider = CurrentModelProviderId ?? string.Empty;
        }
        provider = markdown.ToSafeText(provider).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return provider.Length == 0 ? "(not reported)" : provider.Length > 80 ? provider[..80] : provider;
    }

    private string FormatServerConfirmedPermissionStatus(string? threadId)
    {
        EffectiveApprovalState? state = null;
        if (threadId is not null && string.Equals(Status.ThreadId, threadId, StringComparison.Ordinal))
        {
            state = Status.EffectiveApprovalState;
        }
        else if (SelectedThread is { } selected
            && string.Equals(selected.Id, threadId, StringComparison.Ordinal))
        {
            state = selected.EffectiveApprovalState;
        }

        bool dispatchUnconfirmed = IsPermissionEvidenceUnconfirmedAfterDispatch(threadId);
        if (!dispatchUnconfirmed && state is { IsConfirmed: false })
        {
            state = null;
        }

        string Safe(string? value)
            => string.IsNullOrWhiteSpace(value) ? "(not reported)" : markdown.ToSafeText(value).Trim();

        string confirmation = dispatchUnconfirmed ? "unconfirmed" : state is null ? "not reported" : "confirmed";

        return string.Join(
            "\r\n",
            $"App-server permission state: {confirmation}",
            $"Server-confirmed permission profile: {Safe(state?.ActivePermissionProfile)}",
            $"Server-confirmed approval policy: {Safe(state?.ApprovalPolicy)}",
            $"Server-confirmed approval reviewer: {Safe(state?.ApprovalsReviewer)}",
            $"Server-confirmed sandbox mode: {Safe(state?.SandboxMode)}");
    }

    internal static string FormatMcpStartupDuration(long? durationMs)
    {
        if (durationMs is not long measured || measured < 0)
        {
            return string.Empty;
        }

        return measured < 1000
            ? $"{measured.ToString(CultureInfo.InvariantCulture)} ms"
            : $"{(measured / 1000m).ToString("0.##", CultureInfo.InvariantCulture)} s";
    }
}

[DataContract]
public sealed class ReasoningSummaryOption
{
    public ReasoningSummaryOption(string id, string displayText)
    {
        Id = id;
        DisplayText = displayText;
    }

    [DataMember]
    public string Id { get; private set; }

    [DataMember]
    public string DisplayText { get; private set; }
}
