using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private static void ApplyMcpToolCallHistoryState(ChatItemViewModel item, ThreadHistoryItem historyItem)
    {
        if (!string.Equals(historyItem.Type, "mcpToolCall", StringComparison.Ordinal))
        {
            return;
        }

        if (historyItem.IsActiveMcpToolCall)
        {
            item.IsHistoryCompleted = false;
            item.SetMcpToolCallProgress(historyItem.McpToolCallProgressText);
        }
        else if (item.IsMcpToolCall)
        {
            item.IsHistoryCompleted = true;
            item.SetMcpToolCallProgress(null);
            item.IsHistoryCompleted = true;
        }
    }

    private bool ApplyMcpToolCallProgressEvent(
        ConversationEvent value,
        WorkerNotification<ConversationEvent> notification)
    {
        if (value.Kind == ConversationEventKind.TurnCompleted)
        {
            ClearMcpToolCallProgress(notification, value.ThreadId, value.TurnId);
            return false;
        }

        if (value.Kind == ConversationEventKind.ItemStarted
            && string.Equals(value.ItemType, "mcpToolCall", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(value.ThreadId)
                || string.IsNullOrWhiteSpace(value.TurnId)
                || string.IsNullOrWhiteSpace(value.ItemId))
            {
                return true;
            }

            ChatItemViewModel? item = FindDailyUseTranscriptItem(value, notification);
            if (item?.IsHistoryCompleted == true || item is not null && !item.IsMcpToolCall)
            {
                return true;
            }

            bool isNewItem = item is null;
            item ??= new ChatItemViewModel(
                LocalizedStrings.Get("McpTool.Role"),
                LocalizedStrings.Get("McpTool.Started"),
                ConversationEventKind.ItemStarted)
            {
                ItemId = value.ItemId,
                ThreadId = value.ThreadId,
                TurnId = value.TurnId,
                StatePartitionFingerprint = notification.StatePartitionFingerprint,
                OwnerGeneration = notification.OwnerGeneration,
                ConnectionGeneration = notification.ConnectionGeneration,
            };
            if (isNewItem)
            {
                Items.Add(item);
                TrimHistoryWindow();
                item.ApplyTiming(value.StartedAtMs, value.CompletedAtMs);
            }

            if (isNewItem || value.McpToolCallProgressText is not null)
            {
                item.SetMcpToolCallProgress(value.McpToolCallProgressText is null
                    ? null
                    : markdown.ToSafeText(value.McpToolCallProgressText).Trim());
            }

            return true;
        }

        if (value.Kind == ConversationEventKind.McpToolCallProgress)
        {
            ChatItemViewModel? item = FindDailyUseTranscriptItem(value, notification);
            if (item is { IsMcpToolCall: true, IsHistoryCompleted: false }
                && !string.IsNullOrWhiteSpace(value.Text))
            {
                item.SetMcpToolCallProgress(markdown.ToSafeText(value.Text).Trim());
            }

            return true;
        }

        if (value.Kind == ConversationEventKind.ItemCompleted)
        {
            ChatItemViewModel? item = FindDailyUseTranscriptItem(value, notification);
            if (item is { IsMcpToolCall: true })
            {
                item.SetMcpToolCallProgress(null);
            }
        }

        return false;
    }

    private void ClearMcpToolCallProgress(
        WorkerNotification<ConversationEvent> notification,
        string? threadId,
        string? turnId)
    {
        foreach (ChatItemViewModel item in Items)
        {
            if (!item.IsMcpToolCall
                || !string.Equals(item.ThreadId, threadId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(turnId)
                    && !string.Equals(item.TurnId, turnId, StringComparison.Ordinal))
                || !string.Equals(item.StatePartitionFingerprint, notification.StatePartitionFingerprint, StringComparison.Ordinal)
                || item.OwnerGeneration != notification.OwnerGeneration
                || item.ConnectionGeneration != notification.ConnectionGeneration)
            {
                continue;
            }

            item.SetMcpToolCallProgress(null);
        }
    }

    private void ClearAllMcpToolCallProgress()
    {
        foreach (ChatItemViewModel item in Items.Where(static item => item.IsMcpToolCall))
        {
            item.SetMcpToolCallProgress(null);
        }
    }
}
