using System.Text.Json;

namespace Codex.VisualStudio.Worker;

internal static class NestedThreadMetadataParser
{
    public static string? ReadParentThreadId(JsonElement thread)
    {
        string? parent = ReadBoundedString(thread, "parentThreadId");
        if (parent is not null)
        {
            return parent;
        }

        return thread.TryGetProperty("source", out JsonElement source) && source.ValueKind == JsonValueKind.Object
            ? ReadBoundedString(source, "parentThreadId")
            : null;
    }

    private static string? ReadBoundedString(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? text = property.GetString();
        return !string.IsNullOrWhiteSpace(text)
            && text.Length <= 256
            && !text.Any(char.IsControl)
                ? text
                : null;
    }
}
