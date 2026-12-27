using System.Globalization;

namespace Codex.VisualStudio.Extension;

internal sealed record McpCommandArguments(bool IsLogin, string? ServerName = null);

internal static class McpCommandArgumentParser
{
    private const int MaximumServerNameLength = 256;

    public static bool TryParse(string arguments, out McpCommandArguments? result)
    {
        string text = arguments.Trim();
        if (text.Length == 0)
        {
            result = new McpCommandArguments(false);
            return true;
        }

        int separator = text.IndexOfAny([' ', '\t']);
        string operation = separator < 0 ? text : text[..separator];
        if (!string.Equals(operation, "login", StringComparison.OrdinalIgnoreCase))
        {
            result = null;
            return false;
        }

        string name = separator < 0 ? string.Empty : text[(separator + 1)..].Trim();
        if (name.Length == 0)
        {
            result = new McpCommandArguments(true);
            return true;
        }

        if (!TryReadName(name, out string decoded) || !IsSafeName(decoded))
        {
            result = null;
            return false;
        }

        result = new McpCommandArguments(true, decoded);
        return true;
    }

    public static string FormatName(string name)
    {
        if (!IsSafeName(name))
        {
            throw new ArgumentException("The server name cannot be inserted safely.", nameof(name));
        }

        return name.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\')
            ? "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : name;
    }

    public static bool IsSafeName(string name)
        => name.Length is > 0 and <= MaximumServerNameLength
            && string.Equals(name, name.Trim(), StringComparison.Ordinal)
            && !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    // Find the operation or the server argument without changing the rest of the draft.
    public static bool TryGetCompletion(
        string text, int commandEnd, out int start, out int end, out string prefix, out bool serverArgument)
    {
        start = commandEnd;
        end = commandEnd;
        prefix = string.Empty;
        serverArgument = false;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        string operation = text[start..end];
        if (end == text.Length || !string.Equals(operation, "login", StringComparison.OrdinalIgnoreCase))
        {
            prefix = operation;
            return true;
        }

        serverArgument = true;
        start = end;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        end = start;
        if (start < text.Length && text[start] == '"')
        {
            end++;
            var decoded = new System.Text.StringBuilder();
            while (end < text.Length)
            {
                char c = text[end++];
                if (c == '"')
                {
                    break;
                }

                if (c == '\\' && end < text.Length && text[end] is '"' or '\\')
                {
                    c = text[end++];
                }

                decoded.Append(c);
            }

            prefix = decoded.ToString();
        }
        else
        {
            // The server is the final argument. An unquoted partial name may contain spaces
            // while the user is typing it, and is quoted when a matching suggestion is accepted.
            end = text.Length;
            prefix = text[start..end];
        }

        return true;
    }

    private static bool TryReadName(string text, out string name)
    {
        name = string.Empty;
        if (text[0] != '"')
        {
            if (text.Any(c => char.IsWhiteSpace(c) || c == '"'))
            {
                return false;
            }

            name = text;
            return true;
        }

        var decoded = new System.Text.StringBuilder();
        for (int i = 1; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"')
            {
                if (i != text.Length - 1)
                {
                    return false;
                }

                name = decoded.ToString();
                return true;
            }

            if (c == '\\')
            {
                if (++i >= text.Length || text[i] is not ('"' or '\\'))
                {
                    return false;
                }

                c = text[i];
            }

            decoded.Append(c);
        }

        return false;
    }
}
