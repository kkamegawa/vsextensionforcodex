using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    private static readonly CodexCliVersion ReasoningSummaryMinimumVersion = CodexCliVersion.Parse("0.174.0");

    public async Task<ReasoningSummarySettingResult> ReadReasoningSummaryAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireContext();
        if (!SupportsReasoningSummary(context))
        {
            return new ReasoningSummarySettingResult
            {
                IsSupported = false,
                UnavailableReason = LocalizedStrings.Get("ReasoningSummary.Error.RequiresCli174"),
            };
        }

        return await ReadReasoningSummaryCoreAsync(context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReasoningSummarySettingResult> SetReasoningSummaryAsync(
        string mode,
        CancellationToken cancellationToken)
    {
        string normalizedMode = NormalizeReasoningSummaryMode(mode)
            ?? throw new ArgumentException("The selected reasoning summary mode is not supported.", nameof(mode));
        ConnectionContext context = RequireContext();
        if (!SupportsReasoningSummary(context))
        {
            return new ReasoningSummarySettingResult
            {
                IsSupported = false,
                UnavailableReason = LocalizedStrings.Get("ReasoningSummary.Error.RequiresCli174"),
            };
        }

        EnsureCurrent(context);
        _ = await SendRequiredOperationAsync(
            "config/batchWrite",
            new
            {
                edits = new[]
                {
                    new
                    {
                        keyPath = "model_reasoning_summary",
                        value = normalizedMode,
                        mergeStrategy = "replace",
                    },
                },
                filePath = (string?)null,
                expectedVersion = (string?)null,
                // Existing chats keep their settings; this value applies when a new thread starts.
                reloadUserConfig = false,
            },
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);

        ReasoningSummarySettingResult current = await ReadReasoningSummaryCoreAsync(context, cancellationToken)
            .ConfigureAwait(false);
        current.RequestedMode = normalizedMode;
        current.WasOverridden = current.IsSupported
            && !string.Equals(current.EffectiveMode, normalizedMode, StringComparison.Ordinal);
        return current;
    }

    private async Task<ReasoningSummarySettingResult> ReadReasoningSummaryCoreAsync(
        ConnectionContext context,
        CancellationToken cancellationToken)
    {
        JsonElement response = await ReadEffectiveConfigAsync(
            context,
            MapLocalPathForServer(options.WorkingDirectory),
            TimeSpan.FromSeconds(15),
            requireCredentialReady: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);

        if (!response.TryGetProperty("config", out JsonElement config)
            || config.ValueKind != JsonValueKind.Object)
        {
            return new ReasoningSummarySettingResult
            {
                IsSupported = false,
                UnavailableReason = LocalizedStrings.Get("ReasoningSummary.Error.ConfigUnavailable"),
            };
        }

        string? reportedMode = config.TryGetProperty("model_reasoning_summary", out JsonElement summary)
            && summary.ValueKind == JsonValueKind.String
                ? summary.GetString()
                : null;
        if (reportedMode is null)
        {
            // The app-server default is Auto. The extension does not persist an override on read.
            return new ReasoningSummarySettingResult { EffectiveMode = "auto" };
        }

        string? normalizedMode = NormalizeReasoningSummaryMode(reportedMode);
        return normalizedMode is null
            ? new ReasoningSummarySettingResult
            {
                IsSupported = false,
                UnavailableReason = LocalizedStrings.Get("ReasoningSummary.Error.UnsupportedValue"),
            }
            : new ReasoningSummarySettingResult { EffectiveMode = normalizedMode };
    }

    private bool SupportsReasoningSummary(ConnectionContext context)
        => CodexCliVersion.TryParse(CodexVersion, out CodexCliVersion? version)
            && version is not null
            && version.CompareTo(ReasoningSummaryMinimumVersion) >= 0;

    private static string? NormalizeReasoningSummaryMode(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "auto" => "auto",
            "concise" => "concise",
            "detailed" => "detailed",
            "none" => "none",
            _ => null,
        };
}
