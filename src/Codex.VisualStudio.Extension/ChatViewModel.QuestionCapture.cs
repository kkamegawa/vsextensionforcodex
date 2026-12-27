using System.Text;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private static readonly string DefaultHiddenAgentMessageDisplayText = new AgentMessageDisplayDecision().DisplayText;
    private const int MaximumTrackedChoicePromptTurns = 32;
    private const int MaximumKnownChoicePromptTurns = 512;
    private const int MaximumCompletedChoicePromptItemsPerTurn = 256;
    private const int MaximumDiscardedChoicePromptItemsPerTurn = MaximumCompletedChoicePromptItemsPerTurn;
    private const int MaximumRetiredChoicePromptScopes = 4096;
    private const int MaximumChoicePromptHeadCharacters = 4 * 1024;
    private const int MaximumChoicePromptTextCharacters = 16 * 1024;
    private readonly HashSet<PlanTurnKey> planModeTurnIds = [];
    private readonly BoundedOrderedSet<PlanItemKey> structuredPlanItems = new(256);
    private readonly BoundedOrderedSet<PlanTurnKey> structuredPlanTurns = new(256);
    private readonly BoundedOrderedSet<PlanTurnKey> itemlessStructuredPlanTurns = new(256);
    private readonly BoundedOrderedSet<PlanItemKey> proposedPlanItems = new(256);
    private readonly BoundedOrderedSet<PlanTurnKey> completedProposedPlanTurns = new(256);
    private readonly BoundedOrderedSet<PlanTurnKey> explicitlyCompletedProposedPlanTurns = new(256);
    private readonly Dictionary<ChoicePromptTurnKey, ChoicePromptTurnCapture> choicePromptTurnCaptures = [];
    private readonly BoundedOrderedSet<ChoicePromptTurnKey> knownChoicePromptTurns = new(MaximumKnownChoicePromptTurns);
    private readonly BoundedOrderedSet<ChoicePromptTurnKey> activeChoicePromptTurns = new(MaximumTrackedChoicePromptTurns);
    private readonly BoundedOrderedSet<ChoicePromptTurnKey> partiallyCompletedTurns = new(MaximumKnownChoicePromptTurns);
    private readonly BoundedOrderedSet<ChoicePromptTurnScope> retiredChoicePromptScopes = new(MaximumRetiredChoicePromptScopes);
    private long choicePromptCaptureSequence;

    private readonly record struct PlanTurnKey(string ThreadId, string TurnId);

    private readonly record struct PlanItemKey(string ThreadId, string TurnId, string ItemId);

    private readonly record struct ChoicePromptTurnKey(OwnerSnapshot Owner, string ThreadId, string TurnId);

    private readonly record struct ChoicePromptTurnScope(OwnerSnapshot Owner, string? ThreadId, string? TurnId);

    private sealed class ChoicePromptTurnCapture(long sequence)
    {
        public long Sequence { get; set; } = sequence;

        public BoundedOrderedMap<string, StringBuilder> Messages { get; } = new(MaximumEarlierAgentMessages + 1, StringComparer.Ordinal);

        public string? LastMessageId { get; set; }

        public string? LastCompletedMessageId { get; set; }

        public long NextItemOrder { get; set; }

        public BoundedOrderedMap<string, long> ItemOrders { get; } = new(MaximumCompletedChoicePromptItemsPerTurn, StringComparer.Ordinal);

        public BoundedOrderedSet<string> CompletedMessageIds { get; } = new(MaximumCompletedChoicePromptItemsPerTurn, StringComparer.Ordinal);

        public BoundedOrderedMap<string, long> CompletedMessageSequences { get; } = new(MaximumCompletedChoicePromptItemsPerTurn, StringComparer.Ordinal);

        public BoundedOrderedSet<string> DiscardedMessageIds { get; } = new(MaximumDiscardedChoicePromptItemsPerTurn, StringComparer.Ordinal);

        public BoundedOrderedMap<string, long> DiscardMessageSequences { get; } = new(MaximumDiscardedChoicePromptItemsPerTurn, StringComparer.Ordinal);

        public long NextDisplaySequence { get; set; }
    }

    private void TrackChoicePromptTurn(OwnerSnapshot owner, string? threadId, string? turnId, bool isActive)
    {
        if (string.IsNullOrWhiteSpace(threadId)
            || string.IsNullOrWhiteSpace(turnId)
            || IsChoicePromptScopeRetired(owner, threadId, turnId))
        {
            return;
        }

        var key = new ChoicePromptTurnKey(owner, threadId, turnId);
        knownChoicePromptTurns.Add(key);
        if (isActive)
        {
            activeChoicePromptTurns.Add(key);
        }
    }

    private bool TryResolveChoicePromptTurn(OwnerSnapshot owner, ConversationEvent value, out ChoicePromptTurnKey key)
    {
        string? threadId = NormalizeChoicePromptScopeId(value.ThreadId);
        string? turnId = NormalizeChoicePromptScopeId(value.TurnId);
        if (threadId is not null && turnId is not null)
        {
            key = new ChoicePromptTurnKey(owner, threadId, turnId);
            return true;
        }

        if (value.Kind == ConversationEventKind.TurnCompleted && turnId is null)
        {
            // A thread-only or identifier-free completion may belong to an older turn in that
            // conversation. Defer retirement until a different turn starts in that thread.
            if (threadId is not null)
            {
                foreach (ChoicePromptTurnKey candidate in activeChoicePromptTurns.Entries.Concat(choicePromptTurnCaptures.Keys))
                {
                    if (candidate.Owner == owner && candidate.ThreadId == threadId)
                    {
                        partiallyCompletedTurns.Add(candidate);
                    }
                }
            }

            key = default;
            return false;
        }

        if (value.Kind == ConversationEventKind.TurnCompleted
            && threadId is null
            && knownChoicePromptTurns.Entries.Any(candidate => candidate.Owner == owner
                && string.Equals(candidate.TurnId, turnId, StringComparison.Ordinal)
                && IsChoicePromptScopeRetired(owner, candidate.ThreadId, candidate.TurnId)))
        {
            // Turn ids are scoped to a conversation. If an older retired conversation used the
            // same id, a turn-only completion is ambiguous without its thread id.
            key = default;
            return false;
        }

        if (TryResolveChoicePromptTurn(owner, threadId, turnId, out key))
        {
            return true;
        }

        int activeTurnCount = activeChoicePromptTurns.Entries.Count(candidate => candidate.Owner == owner);
        if (activeTurnCount > 1)
        {
            // When multiple conversations are active, Status may describe a different turn from
            // this delayed, identifier-free event. Do not guess from presentation/status state.
            key = default;
            return false;
        }

        string? statusThreadId = NormalizeChoicePromptScopeId(Status.ThreadId);
        string? statusTurnId = NormalizeChoicePromptScopeId(Status.TurnId);
        bool statusMatchesEvent = statusThreadId is not null
            && statusTurnId is not null
            && (threadId is null || string.Equals(threadId, statusThreadId, StringComparison.Ordinal))
            && (turnId is null || string.Equals(turnId, statusTurnId, StringComparison.Ordinal));
        if (statusMatchesEvent)
        {
            ChoicePromptTurnKey statusKey = new(owner, statusThreadId!, statusTurnId!);
            if (!IsChoicePromptScopeRetired(owner, statusKey.ThreadId, statusKey.TurnId))
            {
                key = statusKey;
                return true;
            }
        }

        // The currently selected thread is presentation state, not event identity.
        key = default;
        return false;
    }

    private bool TryResolveChoicePromptTurn(
        OwnerSnapshot owner,
        string? threadId,
        string? turnId,
        out ChoicePromptTurnKey key)
    {
        string? normalizedThreadId = NormalizeChoicePromptScopeId(threadId);
        string? normalizedTurnId = NormalizeChoicePromptScopeId(turnId);
        if (normalizedThreadId is not null && normalizedTurnId is not null)
        {
            key = new ChoicePromptTurnKey(owner, normalizedThreadId, normalizedTurnId);
            return true;
        }

        ChoicePromptTurnKey[] activeMatches = activeChoicePromptTurns.Entries
            .Where(candidate => candidate.Owner == owner
                && (normalizedThreadId is null || string.Equals(candidate.ThreadId, normalizedThreadId, StringComparison.Ordinal))
                && (normalizedTurnId is null || string.Equals(candidate.TurnId, normalizedTurnId, StringComparison.Ordinal))
                && !IsChoicePromptScopeRetired(owner, candidate.ThreadId, candidate.TurnId))
            .ToArray();
        if (activeMatches.Length == 1)
        {
            key = activeMatches[0];
            return true;
        }
        if (activeMatches.Length > 1)
        {
            key = default;
            return false;
        }

        ChoicePromptTurnKey[] knownMatches = knownChoicePromptTurns.Entries
            .Concat(choicePromptTurnCaptures.Keys)
            .Where(candidate => candidate.Owner == owner
                && (normalizedThreadId is null || string.Equals(candidate.ThreadId, normalizedThreadId, StringComparison.Ordinal))
                && (normalizedTurnId is null || string.Equals(candidate.TurnId, normalizedTurnId, StringComparison.Ordinal))
                && !IsChoicePromptScopeRetired(owner, candidate.ThreadId, candidate.TurnId))
            .Distinct()
            .ToArray();
        if (knownMatches.Length == 1)
        {
            key = knownMatches[0];
            return true;
        }

        key = default;
        return false;
    }

    private bool TryResolveChoicePromptMessageIdentity(
        OwnerSnapshot owner,
        ConversationEvent value,
        out ChoicePromptTurnKey key,
        out string itemId)
    {
        if (!TryResolveChoicePromptTurn(owner, value, out key))
        {
            itemId = string.Empty;
            return false;
        }

        string? normalizedItemId = NormalizeChoicePromptScopeId(value.ItemId);
        bool requiresStableCompletionItemId = value.Kind == ConversationEventKind.ItemCompleted
            && Status.FeatureTier == CodexFeatureTier.Tier170;
        itemId = normalizedItemId
            ?? (requiresStableCompletionItemId ? string.Empty : GetAgentRawKey(value));
        TrackChoicePromptTurn(owner, key.ThreadId, key.TurnId, isActive: true);
        return itemId.Length > 0;
    }

    private void CaptureChoicePromptAgentDelta(OwnerSnapshot owner, ConversationEvent value)
    {
        if (!TryResolveChoicePromptMessageIdentity(owner, value, out ChoicePromptTurnKey key, out string itemId))
        {
            return;
        }

        if (IsChoicePromptScopeRetired(owner, key.ThreadId, key.TurnId))
        {
            return;
        }

        ChoicePromptTurnCapture capture = GetOrCreateChoicePromptCapture(owner, key.ThreadId, key.TurnId);
        if (capture.CompletedMessageIds.Contains(itemId) || capture.DiscardedMessageIds.Contains(itemId))
        {
            return;
        }

        TrackChoicePromptTurn(owner, key.ThreadId, key.TurnId, isActive: true);
        capture.Sequence = ++choicePromptCaptureSequence;
        TrackChoicePromptItem(capture, itemId);
        capture.LastMessageId = GetLatestChoicePromptMessageId(capture);
        if (!capture.Messages.TryGetValue(itemId, out StringBuilder? builder) || builder is null)
        {
            builder = new StringBuilder();
            capture.Messages.TryAdd(itemId, builder);
        }

        AppendChoicePromptText(builder, value.Text ?? string.Empty);
    }

    private void CompleteChoicePromptAgentMessage(OwnerSnapshot owner, ConversationEvent value)
    {
        if (!TryResolveChoicePromptMessageIdentity(owner, value, out ChoicePromptTurnKey key, out string itemId))
        {
            return;
        }

        if (IsChoicePromptScopeRetired(owner, key.ThreadId, key.TurnId))
        {
            return;
        }

        ChoicePromptTurnCapture capture = GetOrCreateChoicePromptCapture(owner, key.ThreadId, key.TurnId);
        if (capture.DiscardedMessageIds.Contains(itemId) || !capture.CompletedMessageIds.Add(itemId))
        {
            return;
        }

        _ = capture.CompletedMessageSequences.TryAdd(itemId, ++capture.NextDisplaySequence);
        TrackChoicePromptItem(capture, itemId);
        if (!capture.Messages.TryGetValue(itemId, out StringBuilder? builder) || builder is null)
        {
            builder = new StringBuilder();
            capture.Messages.TryAdd(itemId, builder);
        }
        else if (value.Text is not null)
        {
            builder.Clear();
        }

        if (value.Text is not null)
        {
            // The approved completion is the authoritative body. Deltas are only a fallback when
            // the app-server omits the completed text.
            AppendChoicePromptText(builder, value.Text);
        }

        TrackChoicePromptTurn(owner, key.ThreadId, key.TurnId, isActive: true);
        capture.Sequence = ++choicePromptCaptureSequence;
        RefreshChoicePromptMessagePointers(capture);
    }

    private static void TrackChoicePromptItem(ChoicePromptTurnCapture capture, string itemId)
    {
        if (!capture.ItemOrders.ContainsKey(itemId))
        {
            capture.ItemOrders.TryAdd(itemId, ++capture.NextItemOrder);
        }
    }

    private static string? GetLatestChoicePromptMessageId(ChoicePromptTurnCapture capture)
    {
        string? latest = null;
        foreach (KeyValuePair<string, long> entry in capture.ItemOrders.Entries)
        {
            latest = entry.Key;
        }

        return latest;
    }

    private static string? GetLatestCompletedChoicePromptMessageId(ChoicePromptTurnCapture capture)
    {
        string? latest = null;
        foreach (KeyValuePair<string, long> entry in capture.ItemOrders.Entries)
        {
            if (capture.CompletedMessageIds.Contains(entry.Key)
                && !capture.DiscardedMessageIds.Contains(entry.Key))
            {
                latest = entry.Key;
            }
        }

        return latest;
    }

    private static void RefreshChoicePromptMessagePointers(ChoicePromptTurnCapture capture)
    {
        capture.LastMessageId = GetLatestChoicePromptMessageId(capture);
        capture.LastCompletedMessageId = GetLatestCompletedChoicePromptMessageId(capture);
    }

    private ChoicePromptTurnCapture GetOrCreateChoicePromptCapture(OwnerSnapshot owner, string threadId, string turnId)
    {
        var key = new ChoicePromptTurnKey(owner, threadId, turnId);
        if (choicePromptTurnCaptures.TryGetValue(key, out ChoicePromptTurnCapture? capture) && capture is not null)
        {
            return capture;
        }

        if (choicePromptTurnCaptures.Count >= MaximumTrackedChoicePromptTurns)
        {
            ChoicePromptTurnKey oldest = choicePromptTurnCaptures.MinBy(static pair => pair.Value.Sequence).Key;
            RetireChoicePromptTurnScope(oldest.Owner, oldest.ThreadId, oldest.TurnId);
            choicePromptTurnCaptures.Remove(oldest);
            activeChoicePromptTurns.Remove(oldest);
        }

        capture = new ChoicePromptTurnCapture(++choicePromptCaptureSequence);
        choicePromptTurnCaptures.Add(key, capture);
        return capture;
    }

    private static void AppendChoicePromptText(StringBuilder builder, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.Length <= MaximumChoicePromptTextCharacters - builder.Length)
        {
            builder.Append(text);
            return;
        }

        // Keep the beginning for context and the end where choices usually appear.
        int headLength = MaximumChoicePromptHeadCharacters;
        int tailLength = MaximumChoicePromptTextCharacters - headLength;
        if (text.Length >= tailLength)
        {
            if (builder.Length < headLength)
            {
                builder.Append(text.AsSpan(0, headLength - builder.Length));
            }
            builder.Length = headLength;
            builder.Append(text.AsSpan(text.Length - tailLength));
        }
        else
        {
            builder.Remove(headLength, text.Length - (MaximumChoicePromptTextCharacters - builder.Length));
            builder.Append(text);
        }

        if (char.IsLowSurrogate(builder[headLength]))
        {
            builder.Remove(headLength, 1);
        }
        if (char.IsHighSurrogate(builder[headLength - 1]))
        {
            builder.Remove(headLength - 1, 1);
        }
    }

    private void DiscardChoicePromptAgentMessage(
        OwnerSnapshot owner,
        string? threadId,
        string? turnId,
        string? itemId,
        bool hasDisplayText = false)
    {
        threadId = NormalizeChoicePromptScopeId(threadId);
        turnId = NormalizeChoicePromptScopeId(turnId);
        itemId = NormalizeChoicePromptScopeId(itemId);
        if (threadId is null || turnId is null)
        {
            if (itemId is null)
            {
                if (threadId is null && turnId is null)
                {
                    return;
                }

                RetireChoicePromptTurnScope(owner, threadId, turnId);
                foreach (ChoicePromptTurnKey retiredKey in choicePromptTurnCaptures.Keys
                    .Where(key => key.Owner == owner
                        && (threadId is null || string.Equals(key.ThreadId, threadId, StringComparison.Ordinal))
                        && (turnId is null || string.Equals(key.TurnId, turnId, StringComparison.Ordinal)))
                    .ToArray())
                {
                    choicePromptTurnCaptures.Remove(retiredKey);
                    activeChoicePromptTurns.Remove(retiredKey);
                }

                return;
            }

            ChoicePromptTurnKey[] itemMatches = choicePromptTurnCaptures
                .Where(pair => pair.Key.Owner == owner
                    && (threadId is null || string.Equals(pair.Key.ThreadId, threadId, StringComparison.Ordinal))
                    && (turnId is null || string.Equals(pair.Key.TurnId, turnId, StringComparison.Ordinal))
                    && !IsChoicePromptScopeRetired(owner, pair.Key.ThreadId, pair.Key.TurnId)
                    && (pair.Value.Messages.ContainsKey(itemId)
                        || pair.Value.CompletedMessageIds.Contains(itemId)
                        || pair.Value.DiscardedMessageIds.Contains(itemId)))
                .Select(static pair => pair.Key)
                .Distinct()
                .ToArray();
            if (itemMatches.Length == 1)
            {
                threadId = itemMatches[0].ThreadId;
                turnId = itemMatches[0].TurnId;
            }
            else
            {
                // A partial Hide can only be applied to the unique capture containing its item.
                // Never retire an active turn just because it is the only current candidate.
                return;
            }
        }

        if (threadId is null || turnId is null)
        {
            return;
        }

        if (itemId is null)
        {
            RetireChoicePromptTurnScope(owner, threadId, turnId);
            choicePromptTurnCaptures.Remove(new ChoicePromptTurnKey(owner, threadId, turnId));
            activeChoicePromptTurns.Remove(new ChoicePromptTurnKey(owner, threadId, turnId));
            return;
        }

        if (!IsChoicePromptScopeRetired(owner, threadId, turnId))
        {
            _ = GetOrCreateChoicePromptCapture(owner, threadId, turnId);
        }

        var key = new ChoicePromptTurnKey(owner, threadId, turnId);
        if (!choicePromptTurnCaptures.TryGetValue(key, out ChoicePromptTurnCapture? capture) || capture is null)
        {
            return;
        }

        if (hasDisplayText || capture.Messages.ContainsKey(itemId))
        {
            TrackChoicePromptItem(capture, itemId);
        }

        if (!capture.DiscardedMessageIds.Add(itemId))
        {
            return;
        }

        _ = capture.DiscardMessageSequences.TryAdd(itemId, ++capture.NextDisplaySequence);
        capture.Messages.Remove(itemId);
        RefreshChoicePromptMessagePointers(capture);
    }

    private void ClearChoicePromptCapturesForOwner(OwnerSnapshot owner)
    {
        foreach (ChoicePromptTurnKey key in choicePromptTurnCaptures.Keys
            .Where(key => key.Owner.StatePartitionFingerprint == owner.StatePartitionFingerprint
                && key.Owner.OwnerGeneration == owner.OwnerGeneration)
            .ToArray())
        {
            choicePromptTurnCaptures.Remove(key);
        }

        foreach (ChoicePromptTurnKey key in knownChoicePromptTurns.Entries
            .Where(key => key.Owner.StatePartitionFingerprint == owner.StatePartitionFingerprint
                && key.Owner.OwnerGeneration == owner.OwnerGeneration)
            .ToArray())
        {
            knownChoicePromptTurns.Remove(key);
            partiallyCompletedTurns.Remove(key);
            activeChoicePromptTurns.Remove(key);
        }

    }

    private bool IsChoicePromptScopeRetired(OwnerSnapshot owner, string threadId, string turnId)
        => retiredChoicePromptScopes.Contains(new ChoicePromptTurnScope(owner, threadId, turnId))
            || retiredChoicePromptScopes.Contains(new ChoicePromptTurnScope(owner, threadId, null))
            || retiredChoicePromptScopes.Contains(new ChoicePromptTurnScope(owner, null, turnId));

    private void RetireChoicePromptTurnScope(OwnerSnapshot owner, string? threadId, string? turnId)
    {
        var scope = new ChoicePromptTurnScope(
            owner,
            NormalizeChoicePromptScopeId(threadId),
            NormalizeChoicePromptScopeId(turnId));
        if (retiredChoicePromptScopes.Contains(scope))
        {
            return;
        }

        bool hasThreadId = scope.ThreadId is not null;
        bool hasTurnId = scope.TurnId is not null;
        if (!hasThreadId || !hasTurnId)
        {
            foreach (ChoicePromptTurnKey key in choicePromptTurnCaptures.Keys
                .Where(key => key.Owner == owner
                    && (!hasThreadId || string.Equals(key.ThreadId, scope.ThreadId, StringComparison.Ordinal))
                    && (!hasTurnId || string.Equals(key.TurnId, scope.TurnId, StringComparison.Ordinal)))
                .ToArray())
            {
                retiredChoicePromptScopes.Add(new ChoicePromptTurnScope(owner, key.ThreadId, key.TurnId));
            }
        }

        retiredChoicePromptScopes.Add(scope);
    }

    private void ClearPartialChoicePromptTurnScopesForStartedTurn(OwnerSnapshot owner, string? threadId, string? turnId)
    {
        string? normalizedThreadId = NormalizeChoicePromptScopeId(threadId);
        string? normalizedTurnId = NormalizeChoicePromptScopeId(turnId);
        if (normalizedThreadId is null || normalizedTurnId is null)
        {
            return;
        }

        foreach (ChoicePromptTurnKey previous in partiallyCompletedTurns.Entries
            .Where(key => key.Owner == owner && key.ThreadId == normalizedThreadId && key.TurnId != normalizedTurnId)
            .ToArray())
        {
            partiallyCompletedTurns.Remove(previous);
            activeChoicePromptTurns.Remove(previous);
            choicePromptTurnCaptures.Remove(previous);
            RetireChoicePromptTurnScope(owner, previous.ThreadId, previous.TurnId);
            planModeTurnIds.Remove(new PlanTurnKey(previous.ThreadId, previous.TurnId));
        }

        retiredChoicePromptScopes.Remove(new ChoicePromptTurnScope(owner, normalizedThreadId, null));
        retiredChoicePromptScopes.Remove(new ChoicePromptTurnScope(owner, null, normalizedTurnId));
    }

    private static string? NormalizeChoicePromptScopeId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    // On turn completion (Codex is now waiting for the user), promote a detected choice prompt into the
    // same conversation-owned card store. The last agent message is checked first; status messages such
    // as "waiting for your answer" are skipped in favor of earlier messages with their own option lists.
    private void TryDetectChoicePrompt(ChoicePromptTurnKey key)
    {
        OwnerSnapshot owner = key.Owner;
        string threadId = key.ThreadId;
        string turnId = key.TurnId;
        if (!choicePromptTurnCaptures.Remove(key, out ChoicePromptTurnCapture? capture) || capture is null)
        {
            return;
        }

        string? lastKey = capture.LastCompletedMessageId;
        bool latestVisibleCompletionArrivedAfterLatestHide = lastKey is not null
            && capture.LastMessageId is { } latestMessageId
            && capture.DiscardedMessageIds.Contains(latestMessageId)
            && capture.CompletedMessageSequences.TryGetValue(lastKey, out long visibleSequence)
            && capture.DiscardMessageSequences.TryGetValue(latestMessageId, out long hiddenSequence)
            && visibleSequence > hiddenSequence;
        bool canUseLooseParserForLastMessage = lastKey is not null
            && (string.Equals(capture.LastMessageId, lastKey, StringComparison.Ordinal)
                || latestVisibleCompletionArrivedAfterLatestHide);
        KeyValuePair<string, StringBuilder>[] completedMessages = capture.Messages.Entries
            .Where(entry => capture.CompletedMessageIds.Contains(entry.Key)
                && (!canUseLooseParserForLastMessage || !string.Equals(entry.Key, lastKey, StringComparison.Ordinal)))
            .Reverse()
            .ToArray();
        UserInputRequest synthesized = new();
        bool foundPrompt = false;
        string? sourceItemId = null;
        if (canUseLooseParserForLastMessage
            && lastKey is not null
            && capture.Messages.TryGetValue(lastKey, out StringBuilder? builder)
            && builder is not null)
        {
            foundPrompt = ChoicePromptParser.TryParse(builder.ToString(), out synthesized);
            if (foundPrompt)
            {
                sourceItemId = lastKey;
            }
        }

        if (!foundPrompt)
        {
            foreach (KeyValuePair<string, StringBuilder> entry in completedMessages)
            {
                if (ChoicePromptParser.TryParseOptionQuestions(entry.Value.ToString(), out synthesized))
                {
                    sourceItemId = entry.Key;
                    foundPrompt = true;
                    break;
                }
            }
        }

        if (foundPrompt)
        {
            synthesized.ThreadId = threadId;
            synthesized.TurnId = turnId;
            synthesized.ItemId = sourceItemId;
            UserInputViewModel? synthesizedInput = null;
            synthesizedInput = new UserInputViewModel(
                synthesized,
                (requestId, answers, action) => ResolveSyntheticUserInputAsync(synthesized, requestId, answers, action, owner, synthesizedInput),
                markdown,
                threadId,
                owner.ConnectionGeneration)
            {
                IsSynthetic = true,
                SourceAgentMessageThreadId = threadId,
                SourceAgentMessageTurnId = turnId,
                SourceAgentMessageItemId = sourceItemId,
            };
            EnqueueUserInput(owner, synthesizedInput);
        }
    }
    private void ObservePlanQuestionState(ConversationEvent value)
    {
        string? threadId = !string.IsNullOrWhiteSpace(value.ThreadId)
            ? value.ThreadId
            : value.Plan?.ThreadId ?? value.PlanDelta?.ThreadId;
        string? turnId = !string.IsNullOrWhiteSpace(value.TurnId)
            ? value.TurnId
            : value.Plan?.TurnId ?? value.PlanDelta?.TurnId;
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        string? itemId = !string.IsNullOrWhiteSpace(value.ItemId) ? value.ItemId : value.PlanDelta?.ItemId;
        var turnKey = new PlanTurnKey(threadId, turnId);
        PlanItemKey? itemKey = string.IsNullOrWhiteSpace(itemId) ? null : new PlanItemKey(threadId, turnId, itemId);
        if (value.Kind == ConversationEventKind.PlanDelta
            && value.PlanDelta is { } delta
            && !string.IsNullOrWhiteSpace(delta.Text)
            && itemKey is { } proposedItemKey)
        {
            proposedPlanItems.Add(proposedItemKey);
        }

        if (value.Kind == ConversationEventKind.PlanUpdated
            && (value.Plan?.Steps.Count > 0 || ChatItemViewModel.ParsePlanSteps(value.PayloadJson).Count > 0))
        {
            structuredPlanTurns.Add(turnKey);
            if (itemKey is { } structuredKey)
            {
                structuredPlanItems.Add(structuredKey);
            }
            else
            {
                itemlessStructuredPlanTurns.Add(turnKey);
            }
        }

        if (value.Kind is not (ConversationEventKind.PlanUpdated or ConversationEventKind.ItemCompleted)
            || value.Plan is not { IsComplete: true } completedPlan)
        {
            return;
        }

        bool completedItemIsStructured = completedPlan.Steps.Count > 0
            || ChatItemViewModel.ParsePlanSteps(value.PayloadJson).Count > 0
            || (itemKey is { } completedItemKey && structuredPlanItems.Contains(completedItemKey));
        bool hasProposedPlanItem = itemKey is { } trackedProposedItemKey && proposedPlanItems.Contains(trackedProposedItemKey);
        bool hasProposedText = hasProposedPlanItem
            || (value.Kind == ConversationEventKind.ItemCompleted
                && !completedItemIsStructured
                && !string.IsNullOrWhiteSpace(value.Text ?? completedPlan.Explanation));
        if (hasProposedText)
        {
            completedProposedPlanTurns.Add(turnKey);
            if (hasProposedPlanItem
                || (value.Kind == ConversationEventKind.ItemCompleted
                    && itemKey is not null
                    && !completedItemIsStructured))
            {
                explicitlyCompletedProposedPlanTurns.Add(turnKey);
            }
        }
    }

    private void ClearQuestionCaptureState()
    {
        planModeTurnIds.Clear();
        structuredPlanItems.Clear();
        structuredPlanTurns.Clear();
        itemlessStructuredPlanTurns.Clear();
        proposedPlanItems.Clear();
        completedProposedPlanTurns.Clear();
        explicitlyCompletedProposedPlanTurns.Clear();
        choicePromptTurnCaptures.Clear();
        knownChoicePromptTurns.Clear();
        activeChoicePromptTurns.Clear();
        partiallyCompletedTurns.Clear();
        retiredChoicePromptScopes.Clear();
    }
}
