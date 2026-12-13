using System.Collections.ObjectModel;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

namespace Codex.VisualStudio.Extension;

internal enum MarkdownActionKind
{
    Conversation,
    FileCitation,
}

internal readonly record struct MarkdownActionDescriptor(
    MarkdownActionKind Kind,
    string Target,
    string Label,
    int StartLine = 0,
    int EndLine = 0);

internal static partial class MarkdownNavigationParser
{
    private const int MaximumThreadIdLength = 128;
    private const int MaximumLineNumber = 1_000_000;
    private static readonly HashSet<string> CommonFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "bat", "c", "cc", "cfg", "cmd", "conf", "config", "cpp", "cs", "cshtml", "csproj", "css", "fs",
        "fsproj", "go", "h", "hpp", "html", "ini", "java", "js", "json", "kt", "md", "mjs",
        "php", "proto", "props", "ps1", "py", "rb", "razor", "resx", "rs", "scala", "sh", "sln",
        "slnx", "sql", "swift", "targets", "toml", "ts", "tsx", "txt", "vb", "vue", "xaml", "xml",
        "yaml", "yml",
    };
    private static readonly HashSet<string> CommonHostSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai", "app", "biz", "ca", "cloud", "co", "com", "de", "dev", "edu", "example", "fr",
        "gov", "info", "internal", "io", "jp", "local", "me", "net", "org", "test", "uk", "us", "xyz",
    };
    private static readonly HashSet<string> CommonConfigurationFileLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "appsettings", "docker-compose", "settings",
    };

    public static bool TryParseLink(string? destination, string? label, out MarkdownActionDescriptor action)
    {
        action = default;
        if (TryParseConversationTarget(destination, out string threadId))
        {
            action = new MarkdownActionDescriptor(
                MarkdownActionKind.Conversation,
                threadId,
                SafeLabel(label, "Open conversation"));
            return true;
        }

        if (TryParseFileCitation(destination, label, out action))
        {
            return true;
        }

        return false;
    }

    public static IReadOnlyList<MarkdownActionDescriptor> FindFileCitations(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var actions = new List<MarkdownActionDescriptor>();
        foreach (Match match in FileCitation().Matches(text))
        {
            if (TryCreateFileCitation(
                match.Groups["path"].Value,
                match.Groups["start"].Value,
                match.Groups["end"].Success ? match.Groups["end"].Value : null,
                match.Value,
                out MarkdownActionDescriptor action))
            {
                actions.Add(action);
            }
        }

        return actions;
    }

    public static bool TryParseConversationTarget(string? destination, out string threadId)
    {
        threadId = string.Empty;
        const string prefix = "codex://threads/";
        if (destination is null
            || !destination.StartsWith(prefix, StringComparison.Ordinal)
            || destination.Length == prefix.Length)
        {
            return false;
        }

        string candidate = destination[prefix.Length..];
        if (candidate.Length > MaximumThreadIdLength
            || candidate.Contains('/')
            || candidate.Contains('?')
            || candidate.Contains('#')
            || candidate.Contains('%')
            || !candidate.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return false;
        }

        threadId = candidate;
        return true;
    }

    private static bool TryParseFileCitation(string? destination, string? label, out MarkdownActionDescriptor action)
    {
        action = default;
        if (string.IsNullOrWhiteSpace(destination))
        {
            return false;
        }

        Match match = FileCitation().Match(destination);
        return match.Success
            && match.Index == 0
            && match.Length == destination.Length
            && TryCreateFileCitation(
                match.Groups["path"].Value,
                match.Groups["start"].Value,
                match.Groups["end"].Success ? match.Groups["end"].Value : null,
                label,
                out action);
    }

    private static bool TryCreateFileCitation(
        string path,
        string startText,
        string? endText,
        string? label,
        out MarkdownActionDescriptor action)
    {
        action = default;
        if (LooksLikeHostAndPort(path, startText)
            || !TryReadLine(startText, out int start)
            || (endText is not null && !TryReadLine(endText, out _)))
        {
            return false;
        }

        int end = start;
        if (endText is not null && (!TryReadLine(endText, out end) || end < start || end - start > 10_000))
        {
            return false;
        }

        if (path.Length == 0
            || path.EndsWith('/')
            || path.EndsWith('\\')
            || path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(static segment => segment is "." or ".."))
        {
            return false;
        }

        action = new MarkdownActionDescriptor(
            MarkdownActionKind.FileCitation,
            path,
            SafeLabel(label, string.Concat(path, ":", start.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            start,
            end);
        return true;
    }

    private static bool LooksLikeHostAndPort(string path, string portText)
    {
        if (path.StartsWith('.')
            || path.Contains('/')
            || path.Contains('\\')
            || !int.TryParse(
                portText,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out int port)
            || port is < 1 or > 65_535)
        {
            return false;
        }

        if (IsStrictIpv4Address(path) || IsAbbreviatedIpv4Address(path))
        {
            return true;
        }

        string[] labels = path.Split('.');
        if (labels.Length < 2 || labels.Any(static label => label.Length == 0))
        {
            return false;
        }

        string suffix = labels[^1];
        return CommonHostSuffixes.Contains(suffix)
            && !CommonFileExtensions.Contains(suffix)
            && !labels[..^1].Any(static label =>
                CommonFileExtensions.Contains(label) || CommonConfigurationFileLabels.Contains(label));
    }

    private static bool IsStrictIpv4Address(string value)
    {
        string[] octets = value.Split('.');
        return octets.Length == 4 && octets.All(IsIpv4Octet);
    }

    private static bool IsAbbreviatedIpv4Address(string value)
    {
        string[] octets = value.Split('.');
        return octets.Length is > 1 and < 4 && octets.All(IsIpv4Octet);
    }

    private static bool IsIpv4Octet(string octet)
        => int.TryParse(
            octet,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out int number)
            && number is >= 0 and <= 255;

    private static bool TryReadLine(string value, out int line)
        => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out line)
            && line is > 0 and <= MaximumLineNumber;

    private static string SafeLabel(string? value, string fallback)
    {
        string normalized = SafeMarkdownService.ToSafeLiteralText(value ?? string.Empty).Trim();
        return normalized.Length is > 0 and <= 160 ? normalized : fallback;
    }

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_./\\-])(?<path>(?:(?:[A-Za-z]:[\\/])|/)?(?:[A-Za-z0-9_.@+~-]+[\\/])*[A-Za-z0-9_.@+~-]+\.[A-Za-z0-9]{1,12})(?::(?<start>[0-9]+)(?:-(?<end>[0-9]+))?|#L(?<start>[0-9]+)(?:-L?(?<end>[0-9]+))?)(?![0-9])",
        RegexOptions.CultureInvariant)]
    private static partial Regex FileCitation();
}

[DataContract]
public sealed class MarkdownActionViewModel : ObservableObject
{
    private readonly MarkdownActionDescriptor descriptor;

    internal MarkdownActionViewModel(MarkdownActionDescriptor descriptor, Func<MarkdownActionDescriptor, Task> execute)
    {
        this.descriptor = descriptor;
        DisplayText = descriptor.Label;
        OpenCommand = new AsyncCommand(() => execute(this.descriptor));
    }

    [DataMember]
    public string DisplayText { get; }

    [DataMember]
    public AsyncCommand OpenCommand { get; }

    internal MarkdownActionDescriptor Descriptor => descriptor;
}

public sealed partial class ChatBlockViewModel
{
    [DataMember]
    public ObservableCollection<MarkdownActionViewModel> Actions { get; } = [];
}

public sealed partial class ThreadHistoryRowViewModel
{
    [DataMember]
    public ObservableCollection<MarkdownActionViewModel> SearchSnippetActions { get; } = [];

    internal void UpdateSearchSnippetActions(IEnumerable<MarkdownActionViewModel> actions)
    {
        SearchSnippetActions.Clear();
        foreach (MarkdownActionViewModel action in actions.Take(10))
        {
            SearchSnippetActions.Add(action);
        }
    }
}
