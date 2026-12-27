using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

internal static class GatewayWorkspaceAnnouncementReader
{
    public static GatewayWorkspaceAnnouncementSnapshot Read(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("featureEnabled", out JsonElement featureEnabled)
            || featureEnabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw InvalidResponse();
        }

        if (!featureEnabled.GetBoolean())
        {
            return new();
        }

        if (!response.TryGetProperty("gateway", out JsonElement gateway))
        {
            throw InvalidResponse();
        }

        if (gateway.ValueKind == JsonValueKind.Null)
        {
            return new();
        }

        if (gateway.ValueKind != JsonValueKind.Object
            || !TryReadRequiredString(gateway, "scopeId", out string? scopeId)
            || string.IsNullOrWhiteSpace(scopeId)
            || !TryReadNullableString(gateway, "dismissedMessageId", out string? dismissedMessageId)
            || !response.TryGetProperty("messages", out JsonElement messages)
            || messages.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }

        string? messageId = null;
        string? messageBody = null;
        int activeAnnouncementCount = 0;
        foreach (JsonElement message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("messageType", out JsonElement messageType)
                || messageType.ValueKind != JsonValueKind.String
                || !string.Equals(messageType.GetString(), "announcement", StringComparison.Ordinal))
            {
                continue;
            }

            if (!message.TryGetProperty("archivedAt", out JsonElement archivedAt)
                || archivedAt.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number))
            {
                throw InvalidResponse();
            }

            if (archivedAt.ValueKind == JsonValueKind.Number)
            {
                continue;
            }

            activeAnnouncementCount++;
            if (activeAnnouncementCount > 1
                || !TryReadRequiredString(message, "messageId", out messageId)
                || string.IsNullOrWhiteSpace(messageId)
                || !TryReadRequiredString(message, "messageBody", out messageBody)
                || string.IsNullOrWhiteSpace(messageBody))
            {
                throw InvalidResponse();
            }
        }

        if (string.Equals(messageId, dismissedMessageId, StringComparison.Ordinal))
        {
            messageId = null;
            messageBody = null;
        }

        return new GatewayWorkspaceAnnouncementSnapshot
        {
            ScopeId = scopeId,
            DismissedMessageId = dismissedMessageId,
            MessageId = messageId,
            Message = messageBody,
        };
    }

    private static bool TryReadRequiredString(JsonElement parent, string propertyName, out string? value)
    {
        value = null;
        return parent.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.String
            && (value = property.GetString()) is not null;
    }

    private static bool TryReadNullableString(JsonElement parent, string propertyName, out string? value)
    {
        value = null;
        if (!parent.TryGetProperty(propertyName, out JsonElement property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        return property.ValueKind == JsonValueKind.String && (value = property.GetString()) is not null;
    }

    private static InvalidDataException InvalidResponse()
        => new("The app-server returned an invalid workspace announcement response.");
}
