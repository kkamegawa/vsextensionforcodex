using System.Globalization;
using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

[DataContract]
public sealed class UsagePresentation : ObservableObject
{
    private string limitsSlashStatusText = "Usage data is unavailable.";

    [DataMember]
    public bool HasProvider
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string ProviderText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public bool HasThreadUsage
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string ThreadUsageText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public bool HasData
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool HasPrimary
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool HasSecondary
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool HasCredits
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public bool HasMonthlySpend
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string MonthlySpendText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public bool IsLoading
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string ToolbarText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Usage";

    [DataMember]
    public string AutomationName
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Codex usage";

    [DataMember]
    public string AutomationHelpText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Usage data is unavailable.";

    [DataMember]
    public string StatusText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Usage data is unavailable.";

    [DataMember]
    public string SlashStatusText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = "Usage data is unavailable.";

    [DataMember]
    public string PrimaryText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public string SecondaryText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public string CreditsText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    [DataMember]
    public string UpdatedText
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    public void SetLoading(bool value) => IsLoading = value;

    public void Clear()
    {
        HasData = false;
        HasPrimary = false;
        HasSecondary = false;
        HasCredits = false;
        HasMonthlySpend = false;
        MonthlySpendText = string.Empty;
        HasProvider = false;
        ProviderText = string.Empty;
        IsLoading = false;
        ToolbarText = "Usage";
        AutomationName = "Codex usage";
        AutomationHelpText = "Usage data is unavailable.";
        StatusText = "Usage data is unavailable.";
        limitsSlashStatusText = "Usage data is unavailable.";
        SlashStatusText = limitsSlashStatusText;
        PrimaryText = string.Empty;
        SecondaryText = string.Empty;
        CreditsText = string.Empty;
        UpdatedText = string.Empty;
        HasThreadUsage = false;
        ThreadUsageText = string.Empty;
    }

    /// <summary>Shows only amounts the server reported, each under its own label.</summary>
    public void UpdateThreadUsage(ThreadUsageResult? result)
    {
        var lines = new List<string>();
        if (result is { IsSupported: true })
        {
            if (result.NativeUsageUsdMicros is long native)
            {
                lines.Add($"This conversation: {FormatUsd(native)}");
            }

            if (result.EstimatedUsageUsdMicros is long estimatedUsd)
            {
                lines.Add($"This conversation (estimated): {FormatUsd(estimatedUsd)}");
            }

            if (result.EstimatedUsageCreditsMicros is long estimatedCredits)
            {
                lines.Add($"This conversation (estimated credits): {FormatMicros(estimatedCredits)}");
            }
        }

        ThreadUsageText = string.Join("\r\n", lines);
        HasThreadUsage = lines.Count > 0;
        SlashStatusText = FormatSlashStatus();
    }

    private static string FormatUsd(long micros)
        => string.Concat(micros < 0 ? "-$" : "$", FormatMicros(Math.Abs((decimal)micros)));

    private static string FormatMicros(decimal micros)
        => (micros / 1_000_000m).ToString("0.00####", CultureInfo.InvariantCulture);

    public void Update(
        RateLimitsResult? result,
        DateTimeOffset refreshedAt,
        SafeMarkdownService markdown,
        string? activeProviderId = null,
        string? activeProviderName = null,
        bool completeLoad = true)
    {
        ProviderText = FormatProviderText(activeProviderId, activeProviderName, markdown);
        HasProvider = ProviderText.Length > 0;
        RateLimitInfo? rateLimit = result?.UsageUnavailable == true
            ? null
            : SelectRateLimit(result, activeProviderId);
        int? primaryRemaining = GetRemaining(rateLimit?.Primary);
        int? secondaryRemaining = GetRemaining(rateLimit?.Secondary);

        HasPrimary = primaryRemaining.HasValue;
        HasSecondary = secondaryRemaining.HasValue;
        PrimaryText = primaryRemaining.HasValue
            ? FormatWindow(rateLimit!.Primary!, primaryRemaining.Value, "Primary")
            : string.Empty;
        SecondaryText = secondaryRemaining.HasValue
            ? FormatWindow(rateLimit!.Secondary!, secondaryRemaining.Value, "Secondary")
            : string.Empty;

        CreditsText = FormatCredits(rateLimit?.Credits, markdown);
        HasCredits = CreditsText.Length > 0;
        MonthlySpendText = FormatIndividualLimit(rateLimit?.IndividualLimit);
        HasMonthlySpend = MonthlySpendText.Length > 0;
        HasData = HasPrimary || HasSecondary || HasCredits || HasMonthlySpend;
        int? summaryRemaining = primaryRemaining ?? secondaryRemaining;
        ToolbarText = summaryRemaining.HasValue ? $"{summaryRemaining.Value}% remaining" : "Usage";
        StatusText = result?.UsageUnavailable == true
            ? HasProvider ? $"Usage is unavailable for {ProviderText}." : "Usage is unavailable."
            : rateLimit?.SpendControlReached == true
                ? HasProvider ? $"Monthly spend limit reached for {ProviderText}." : "Monthly spend limit reached."
                : summaryRemaining.HasValue
            ? HasProvider ? $"{ProviderText}: {ToolbarText}" : ToolbarText
            : HasCredits
                ? HasProvider ? $"{ProviderText}: credit information available." : "Credit information available."
                : HasMonthlySpend
                    ? HasProvider ? $"{ProviderText}: monthly spend information available." : "Monthly spend information available."
                    : HasProvider ? $"Usage data is unavailable for {ProviderText}." : "Usage data is unavailable.";
        string[] details = [PrimaryText, SecondaryText, CreditsText, MonthlySpendText];
        limitsSlashStatusText = result?.UsageUnavailable == true
            ? "Usage data is unavailable."
            : HasData
            ? string.Join("\r\n", details.Where(value => value.Length > 0))
            : "Usage data is unavailable.";
        SlashStatusText = FormatSlashStatus();
        AutomationName = HasData ? $"Codex usage, {StatusText}" : "Codex usage";
        AutomationHelpText = HasData
            ? string.Join(" ", new[] { ProviderText, string.Join(" ", details.Where(value => value.Length > 0)) }.Where(value => value.Length > 0))
            : HasProvider ? $"Usage data is unavailable for {ProviderText}." : "Usage data is unavailable.";
        UpdatedText = $"Updated {refreshedAt.ToUniversalTime().ToString("MMM d, yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture)}";
        if (completeLoad)
        {
            IsLoading = false;
        }
    }

    private string FormatSlashStatus()
    {
        var lines = new List<string>();
        if (HasProvider)
        {
            lines.Add($"Provider: {ProviderText}");
        }

        lines.Add(limitsSlashStatusText);
        if (HasThreadUsage)
        {
            lines.Add(ThreadUsageText);
        }

        return string.Join("\r\n", lines);
    }

    private static RateLimitInfo? SelectRateLimit(RateLimitsResult? result, string? activeProviderId)
    {
        if (result is null || !result.IsSupported)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(activeProviderId))
        {
            KeyValuePair<string, RateLimitInfo>[] exact = result.RateLimitsByLimitId
                .Where(pair => string.Equals(pair.Key, activeProviderId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Value.LimitId, activeProviderId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (exact.Length == 1)
            {
                return exact[0].Value;
            }

            if (result.RateLimits is { } singular
                && string.Equals(singular.LimitId, activeProviderId, StringComparison.OrdinalIgnoreCase))
            {
                return singular;
            }

            if (IsCodexProvider(activeProviderId))
            {
                KeyValuePair<string, RateLimitInfo>[] codexFallback = result.RateLimitsByLimitId
                    .Where(pair => string.Equals(pair.Key, "codex", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(pair.Value.LimitId, "codex", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (codexFallback.Length == 1)
                {
                    return codexFallback[0].Value;
                }
            }

            return IsCodexProvider(activeProviderId)
                && (string.IsNullOrEmpty(result.RateLimits?.LimitId) || IsCodexProvider(result.RateLimits.LimitId))
                ? result.RateLimits : null;
        }

        if (HasReportedUsage(result.RateLimits) || result.RateLimits?.Credits is not null)
        {
            return result.RateLimits;
        }

        KeyValuePair<string, RateLimitInfo>[] canonical = result.RateLimitsByLimitId
            .Where(pair => string.Equals(pair.Key, "codex", StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Value.LimitId, "codex", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (canonical.Length == 1)
        {
            return canonical[0].Value;
        }

        return result.RateLimitsByLimitId.Count == 1
            ? result.RateLimitsByLimitId.Values.Single()
            : null;
    }

    internal static bool IsCodexProvider(string? providerId)
        => string.Equals(providerId, "codex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, "openai", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, "openai-codex", StringComparison.OrdinalIgnoreCase);

    private static string FormatProviderText(string? providerId, string? providerName, SafeMarkdownService markdown)
    {
        string value = string.IsNullOrWhiteSpace(providerName) ? providerId ?? string.Empty : providerName;
        value = markdown.ToSafeText(value).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return value.Length > 80 ? value[..80] : value;
    }

    private static bool HasReportedUsage(RateLimitInfo? value)
        => value?.Primary?.UsedPercent.HasValue == true || value?.Secondary?.UsedPercent.HasValue == true;

    private static int? GetRemaining(RateLimitWindowInfo? window)
        => window?.UsedPercent is int usedPercent
            ? Math.Clamp(100 - usedPercent, 0, 100)
            : null;

    private static string FormatWindow(RateLimitWindowInfo window, int remaining, string fallbackName)
    {
        string windowName = window.WindowDurationMinutes switch
        {
            300 => "5-hour limit",
            10_080 => "Weekly limit",
            > 0 => $"{window.WindowDurationMinutes.Value.ToString(CultureInfo.InvariantCulture)}-minute limit",
            _ => $"{fallbackName} limit",
        };
        string reset = FormatReset(window.ResetsAt);
        return reset.Length == 0
            ? $"{windowName}: {remaining}% remaining"
            : $"{windowName}: {remaining}% remaining · {reset}";
    }

    private static string FormatReset(long? unixSeconds)
    {
        if (!unixSeconds.HasValue)
        {
            return string.Empty;
        }

        try
        {
            DateTimeOffset value = DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value);
            return $"Resets {value.ToUniversalTime().ToString("MMM d, yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture)}";
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Empty;
        }
    }

    private static string FormatCredits(CreditsInfo? credits, SafeMarkdownService markdown)
    {
        if (credits is null)
        {
            return string.Empty;
        }

        if (credits.Unlimited)
        {
            return "Credits: unlimited";
        }

        if (!credits.HasCredits)
        {
            return "Credits: not available";
        }

        string safeBalance = markdown.ToSafeText(credits.Balance ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (safeBalance.Length > 128)
        {
            safeBalance = safeBalance[..128];
        }

        return safeBalance.Length == 0 ? "Credits: unavailable" : $"Credits: {safeBalance}";
    }

    private static string FormatIndividualLimit(IndividualRateLimitInfo? individualLimit)
    {
        if (individualLimit is null)
        {
            return string.Empty;
        }

        string unit = individualLimit.Unit switch
        {
            "usd" => "usd",
            "credit" or null or "" => "credit",
            _ => string.Empty,
        };
        if (unit.Length == 0)
        {
            return string.Empty;
        }

        string? used = FormatSpendValue(individualLimit.Used, unit);
        string? limit = individualLimit.Limit == "unlimited"
            ? "unlimited"
            : FormatSpendValue(individualLimit.Limit, unit);
        if (used is null && limit is null)
        {
            return string.Empty;
        }

        string amount = used is not null && limit is not null
            ? $"{used} of {limit}"
            : used is not null ? used : $"Limit {limit}";
        var details = new List<string> { $"Monthly spend: {amount}" };
        if (individualLimit.Limit != "unlimited" && individualLimit.RemainingPercent is int remaining)
        {
            details.Add($"{Math.Clamp(remaining, 0, 100)}% remaining");
        }

        string reset = FormatReset(individualLimit.ResetsAt);
        if (reset.Length > 0)
        {
            details.Add(reset);
        }

        return string.Join(" · ", details);
    }

    private static string? FormatSpendValue(string? value, string unit)
    {
        string? normalized = NormalizeSpendValue(value);
        if (normalized is null)
        {
            return null;
        }

        return unit == "usd" ? $"${normalized}" : $"{normalized} credits";
    }

    private static string? NormalizeSpendValue(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
        {
            return null;
        }

        int exponentIndex = value.IndexOfAny(['e', 'E']);
        string mantissa = exponentIndex < 0 ? value : value[..exponentIndex];
        int exponent = 0;
        if (exponentIndex >= 0
            && (value.IndexOfAny(['e', 'E'], exponentIndex + 1) >= 0
                || !int.TryParse(value[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || Math.Abs((long)exponent) > 64))
        {
            return null;
        }

        int decimalIndex = mantissa.IndexOf('.');
        if (decimalIndex >= 0 && mantissa.IndexOf('.', decimalIndex + 1) >= 0)
        {
            return null;
        }

        string digits = decimalIndex < 0 ? mantissa : string.Concat(mantissa.AsSpan(0, decimalIndex), mantissa.AsSpan(decimalIndex + 1));
        if (digits.Length == 0 || digits.Any(character => !char.IsAsciiDigit(character)))
        {
            return null;
        }

        int originalDecimalIndex = decimalIndex < 0 ? digits.Length : decimalIndex;
        int normalizedDecimalIndex = originalDecimalIndex + exponent;
        string integerPart;
        string fractionalPart;
        if (normalizedDecimalIndex <= 0)
        {
            integerPart = "0";
            fractionalPart = new string('0', -normalizedDecimalIndex) + digits;
        }
        else if (normalizedDecimalIndex >= digits.Length)
        {
            integerPart = digits + new string('0', normalizedDecimalIndex - digits.Length);
            fractionalPart = string.Empty;
        }
        else
        {
            integerPart = digits[..normalizedDecimalIndex];
            fractionalPart = digits[normalizedDecimalIndex..];
        }

        integerPart = integerPart.TrimStart('0');
        if (integerPart.Length == 0)
        {
            integerPart = "0";
        }

        string normalized = fractionalPart.Length == 0 ? integerPart : $"{integerPart}.{fractionalPart}";
        return normalized.Length <= 64 ? normalized : null;
    }
}
