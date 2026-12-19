using Codex.AppServer.Protocol;
using System.Text.Json;

namespace Codex.VisualStudio.Worker;

// Approval identifiers are opaque. Only their presence and validity affect policy.
internal readonly record struct CommandApprovalClassification(CommandApprovalKind Kind, bool HasCallback, bool IsValid)
{
    public bool RequiresIndividualApproval => Kind == CommandApprovalKind.Command && HasCallback;

    public bool AllowsSessionReuse => IsValid
        && (Kind == CommandApprovalKind.WriteStdin
            || (Kind == CommandApprovalKind.Command && !HasCallback));

    public static CommandApprovalClassification Classify(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return new(CommandApprovalKind.Unknown, false, false);
        }

        CommandApprovalKind kind = CommandApprovalKind.Command;
        if (parameters.TryGetProperty("kind", out JsonElement value) && value.ValueKind != JsonValueKind.Null)
        {
            kind = value.ValueKind == JsonValueKind.String ? value.GetString() switch
            {
                "command" => CommandApprovalKind.Command,
                "writeStdin" => CommandApprovalKind.WriteStdin,
                "humanCommand" => CommandApprovalKind.HumanCommand,
                _ => CommandApprovalKind.Unknown,
            } : CommandApprovalKind.Unknown;
        }

        if (!parameters.TryGetProperty("approvalId", out JsonElement id) || id.ValueKind == JsonValueKind.Null)
        {
            return new(kind, false, true);
        }

        return new(kind, true, id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()));
    }

    public static JsonElement Refusal(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            throw new JsonRpcRemoteException(-32602, "Approval request has invalid required fields.");
        }

        if (!parameters.TryGetProperty("availableDecisions", out JsonElement offered)
            || offered.ValueKind == JsonValueKind.Null)
        {
            return JsonSerializer.SerializeToElement(new { decision = "decline" });
        }

        if (offered.ValueKind == JsonValueKind.Array)
        {
            foreach (string refusal in new[] { "decline", "cancel" })
            {
                if (offered.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == refusal))
                {
                    return JsonSerializer.SerializeToElement(new { decision = refusal });
                }
            }
        }

        throw new JsonRpcRemoteException(-32602, "The approval request offers no valid refusal.");
    }
}

internal enum CommandApprovalKind
{
    Command,
    WriteStdin,
    HumanCommand,
    Unknown,
}
