using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

internal readonly record struct DeliveredPromptHistoryProjection(
    ThreadHistoryPromptKind Kind,
    string? Text,
    string? SourceThreadId);

/// <summary>Projects delegated and scheduled function outputs into display-safe history text.</summary>
internal static class DeliveredPromptHistoryProjectionReader
{
    internal static DeliveredPromptHistoryProjection? Read(JsonElement item, string? output)
    {
        if (!item.TryGetProperty("type", out JsonElement type)
            || type.ValueKind != JsonValueKind.String
            || !string.Equals(type.GetString(), "functionCallOutput", StringComparison.Ordinal))
        {
            return null;
        }

        string? namespaceName = ReadIdentity(item, "namespace");
        string? functionName = ReadIdentity(item, "name");
        bool hasExplicitKind = item.TryGetProperty("kind", out JsonElement kindElement)
            && kindElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

        if (hasExplicitKind)
        {
            if (kindElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return kindElement.GetString() switch
            {
                "automation" => new DeliveredPromptHistoryProjection(
                    ThreadHistoryPromptKind.Scheduled,
                    ReadAutomationInstructions(output),
                    null),
                "delegation" => ReadDelegation(output),
                _ => null,
            };
        }

        if ((namespaceName, functionName) is ("agent", "automation_run")
            or ("codex_app", "automation_update"))
        {
            return new DeliveredPromptHistoryProjection(
                ThreadHistoryPromptKind.Scheduled,
                ReadAutomationInstructions(output),
                null);
        }

        if (namespaceName is "codex_app" or "codex_tui"
            && functionName is "create_thread" or "send_message_to_thread")
        {
            return ReadDelegation(output);
        }

        return null;
    }

    /// <summary>
    /// Removes recognizable metadata from string-only previews and snippets. These values do not
    /// carry item kind provenance, so only complete envelopes and distinctive metadata lines are
    /// transformed; ordinary plain text remains unchanged.
    /// </summary>
    internal static string? ProjectUnattributedText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (TryReadCronInstructions(text, out string? cronInstructions))
        {
            return string.IsNullOrWhiteSpace(cronInstructions) ? null : cronInstructions;
        }

        if (TryReadHeartbeatInstructions(text, out string? heartbeatInstructions))
        {
            return string.IsNullOrWhiteSpace(heartbeatInstructions) ? null : heartbeatInstructions;
        }

        if (TryReadDelegationInput(text, out string? delegatedInput, out _))
        {
            return string.IsNullOrWhiteSpace(delegatedInput) ? null : delegatedInput;
        }

        return ContainsDistinctiveMetadata(text) ? null : text;
    }

    private static DeliveredPromptHistoryProjection ReadDelegation(string? output)
    {
        if (output is null)
        {
            return new DeliveredPromptHistoryProjection(ThreadHistoryPromptKind.Delegated, null, null);
        }

        if (TryReadDelegationInput(output, out string? input, out string? sourceThreadId))
        {
            return new DeliveredPromptHistoryProjection(
                ThreadHistoryPromptKind.Delegated,
                string.IsNullOrWhiteSpace(input) ? null : input,
                sourceThreadId);
        }

        string trimmed = output.Trim();
        if (trimmed.StartsWith("<codex_delegation", StringComparison.Ordinal))
        {
            return new DeliveredPromptHistoryProjection(
                ThreadHistoryPromptKind.Delegated,
                null,
                TryReadDelegationSourceThreadId(trimmed));
        }

        return new DeliveredPromptHistoryProjection(
            ThreadHistoryPromptKind.Delegated,
            string.IsNullOrWhiteSpace(output) ? null : output,
            null);
    }

    private static string? ReadAutomationInstructions(string? output)
    {
        if (output is null)
        {
            return null;
        }

        if (TryReadCronInstructions(output, out string? cronInstructions))
        {
            return string.IsNullOrWhiteSpace(cronInstructions) ? null : cronInstructions;
        }

        if (TryReadHeartbeatInstructions(output, out string? heartbeatInstructions))
        {
            return string.IsNullOrWhiteSpace(heartbeatInstructions) ? null : heartbeatInstructions;
        }

        return null;
    }

    private static bool TryReadCronInstructions(string text, out string? instructions)
    {
        instructions = null;
        string[] lines = text.Split('\n');
        if (lines.Length < 6
            || !lines[0].StartsWith("Automation: ", StringComparison.Ordinal)
            || !lines[1].StartsWith("Automation ID: ", StringComparison.Ordinal)
            || !lines[2].StartsWith("Automation memory: ", StringComparison.Ordinal)
            || !lines[3].StartsWith("Last run: ", StringComparison.Ordinal)
            || !string.IsNullOrWhiteSpace(lines[4]))
        {
            return false;
        }

        string projectedInstructions = string.Join("\n", lines.Skip(5));
        if (projectedInstructions.Contains("Automation memory:", StringComparison.Ordinal)
            && projectedInstructions.Contains("Last run:", StringComparison.Ordinal))
        {
            return false;
        }

        instructions = projectedInstructions;
        return true;
    }

    private static bool TryReadHeartbeatInstructions(string text, out string? instructions)
    {
        instructions = null;
        string? fieldsWithoutPrefix = text.Trim().TrimPrefix("<heartbeat>");
        if (fieldsWithoutPrefix is null)
        {
            return false;
        }

        string? fieldsWithoutWrapper = fieldsWithoutPrefix.TrimSuffix("</heartbeat>");
        if (fieldsWithoutWrapper is null)
        {
            return false;
        }

        string fields = fieldsWithoutWrapper.Trim();

        if (fields.StartsWith("<automation_id>", StringComparison.Ordinal))
        {
            int closeIndex = fields.IndexOf("</automation_id>", StringComparison.Ordinal);
            if (closeIndex < 0)
            {
                return false;
            }

            fields = fields[(closeIndex + "</automation_id>".Length)..].TrimStart();
        }

        if (!fields.StartsWith("<current_time_iso>", StringComparison.Ordinal))
        {
            return false;
        }

        int currentTimeCloseIndex = fields.IndexOf("</current_time_iso>", StringComparison.Ordinal);
        if (currentTimeCloseIndex < 0)
        {
            return false;
        }

        string body = fields[(currentTimeCloseIndex + "</current_time_iso>".Length)..].TrimStart();
        const string instructionsPrefix = "<instructions>";
        const string instructionsSuffix = "</instructions>";
        if (!body.StartsWith(instructionsPrefix, StringComparison.Ordinal)
            || !body.EndsWith(instructionsSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        string prompt = body[instructionsPrefix.Length..^instructionsSuffix.Length];
        if (prompt.SplitOnce('\n') is { } firstLine
            && string.IsNullOrWhiteSpace(firstLine.Before)
            && firstLine.After.SplitLast('\n') is { } lastLine
            && string.IsNullOrWhiteSpace(lastLine.After))
        {
            instructions = lastLine.Before.TrimSuffix("\r") ?? lastLine.Before;
            return true;
        }

        instructions = prompt;
        return true;
    }

    private static bool TryReadDelegationInput(string text, out string? input, out string? sourceThreadId)
    {
        input = null;
        sourceThreadId = null;
        string? bodyWithoutPrefix = text.Trim().TrimPrefix("<codex_delegation>");
        if (bodyWithoutPrefix is null)
        {
            return false;
        }

        string? bodyWithoutWrapper = bodyWithoutPrefix.TrimSuffix("</codex_delegation>");
        if (bodyWithoutWrapper is null)
        {
            return false;
        }

        string body = bodyWithoutWrapper.Trim();
        if (!body.StartsWith("<source_thread_id>", StringComparison.Ordinal))
        {
            return false;
        }

        const string sourceClose = "</source_thread_id>";
        int sourceCloseIndex = body.IndexOf(sourceClose, StringComparison.Ordinal);
        if (sourceCloseIndex < 0)
        {
            return false;
        }

        string source = body["<source_thread_id>".Length..sourceCloseIndex];
        string afterSource = body[(sourceCloseIndex + sourceClose.Length)..];
        int inputOpenIndex = afterSource.IndexOf("<input>", StringComparison.Ordinal);
        if (inputOpenIndex < 0 || string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        const string inputSuffix = "</input>";
        string afterInputOpen = afterSource[(inputOpenIndex + "<input>".Length)..];
        if (!afterInputOpen.EndsWith(inputSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        string rawInput = afterInputOpen[..^inputSuffix.Length];
        input = rawInput
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
        sourceThreadId = source.Trim();
        return true;
    }

    private static string? TryReadDelegationSourceThreadId(string text)
    {
        string? bodyWithoutPrefix = text.Trim().TrimPrefix("<codex_delegation>");
        if (bodyWithoutPrefix is null)
        {
            return null;
        }

        string body = bodyWithoutPrefix.TrimStart();
        const string sourcePrefix = "<source_thread_id>";
        const string sourceSuffix = "</source_thread_id>";
        if (!body.StartsWith(sourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        int sourceCloseIndex = body.IndexOf(sourceSuffix, StringComparison.Ordinal);
        if (sourceCloseIndex < 0)
        {
            return null;
        }

        string sourceThreadId = body[sourcePrefix.Length..sourceCloseIndex].Trim();
        return sourceThreadId.Length is > 0 and <= 128 ? sourceThreadId : null;
    }

    private static bool ContainsDistinctiveMetadata(string text)
    {
        foreach (string rawLine in text.Split('\n'))
        {
            ReadOnlySpan<char> line = rawLine.AsSpan().TrimStart().TrimEnd('\r');
            bool wasClipped = false;
            while (true)
            {
                if (line.StartsWith("…", StringComparison.Ordinal))
                {
                    wasClipped = true;
                    line = line[1..].TrimStart();
                }
                else if (line.StartsWith("...", StringComparison.Ordinal))
                {
                    wasClipped = true;
                    line = line[3..].TrimStart();
                }
                else
                {
                    break;
                }
            }

            if (line.StartsWith("Automation ID:", StringComparison.Ordinal)
                || line.StartsWith("Automation memory:", StringComparison.Ordinal)
                || line.StartsWith("Automation:", StringComparison.Ordinal)
                || line.StartsWith("<heartbeat", StringComparison.Ordinal)
                || line.StartsWith("</heartbeat>", StringComparison.Ordinal)
                || line.StartsWith("<automation_id", StringComparison.Ordinal)
                || line.StartsWith("<current_time_iso", StringComparison.Ordinal)
                || line.StartsWith("<codex_delegation", StringComparison.Ordinal)
                || IsLastRunTimestampLine(line)
                || (wasClipped && ContainsAnyMetadataMarker(line))
                || ContainsMultipleMetadataMarkers(line))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLastRunTimestampLine(ReadOnlySpan<char> line)
    {
        const string lastRunPrefix = "Last run:";
        if (!line.StartsWith(lastRunPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> value = line[lastRunPrefix.Length..].Trim();
        while (!value.IsEmpty && value[^1] is '…' or '.')
        {
            value = value[..^1];
        }

        return DateTimeOffset.TryParse(
            value.ToString(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out _);
    }

    private static bool ContainsMultipleMetadataMarkers(ReadOnlySpan<char> line)
    {
        int markerCount = 0;
        markerCount += line.IndexOf("Automation ID:", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("Automation memory:", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("Automation:", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("Last run:", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("<heartbeat", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("</heartbeat>", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("<automation_id", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("<current_time_iso", StringComparison.Ordinal) >= 0 ? 1 : 0;
        markerCount += line.IndexOf("<codex_delegation", StringComparison.Ordinal) >= 0 ? 1 : 0;
        return markerCount >= 2;
    }

    private static bool ContainsAnyMetadataMarker(ReadOnlySpan<char> line)
        => line.IndexOf("Automation ID:", StringComparison.Ordinal) >= 0
            || line.IndexOf("Automation memory:", StringComparison.Ordinal) >= 0
            || line.IndexOf("Automation:", StringComparison.Ordinal) >= 0
            || line.IndexOf("Last run:", StringComparison.Ordinal) >= 0
            || line.IndexOf("<heartbeat", StringComparison.Ordinal) >= 0
            || line.IndexOf("</heartbeat>", StringComparison.Ordinal) >= 0
            || line.IndexOf("<automation_id", StringComparison.Ordinal) >= 0
            || line.IndexOf("<current_time_iso", StringComparison.Ordinal) >= 0
            || line.IndexOf("<codex_delegation", StringComparison.Ordinal) >= 0;

    private static string? ReadIdentity(JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out JsonElement value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? text = value.GetString();
        return text is not null && text.Length <= 128 ? text : null;
    }

    private static string? TrimPrefix(this string value, string prefix)
        => value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : null;

    private static string? TrimSuffix(this string value, string suffix)
        => value.EndsWith(suffix, StringComparison.Ordinal) ? value[..^suffix.Length] : null;

    private static (string Before, string After)? SplitOnce(this string value, char separator)
    {
        int index = value.IndexOf(separator);
        return index < 0 ? null : (value[..index], value[(index + 1)..]);
    }

    private static (string Before, string After)? SplitLast(this string value, char separator)
    {
        int index = value.LastIndexOf(separator);
        return index < 0 ? null : (value[..index], value[(index + 1)..]);
    }
}
