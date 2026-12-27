using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private long mcpCompletionRevision;
    private string? dismissedMcpDraft;

    private bool CanStartMcpLogin()
        => Status.State == WorkerConnectionState.Ready && Status.TurnId is null;

    private bool IsCurrentMcpThread(string? threadId, OwnerSnapshot owner)
        => IsCurrentOwner(owner)
            && Status.State is WorkerConnectionState.Ready or WorkerConnectionState.Busy or WorkerConnectionState.WaitingForApproval
            && (threadId is null || string.Equals(threadId, SelectedThread?.Id ?? Status.ThreadId, StringComparison.Ordinal));

    private void ClearInteractionAuthConnectionState()
    {
        lock (interactionAuthSnapshotGate)
        {
            interactionAuthStatus = null;
            lastGatewayAuthSnapshotRevision = 0;
            lastMcpAuthSnapshotRevision = 0;
            InteractionAuthStatus = null;
            IsInteractionAuthStatusExpanded = false;
            OnPropertyChanged(nameof(InteractionAuthStatus));
            OnPropertyChanged(nameof(HasInteractionAuthStatus));
            OnPropertyChanged(nameof(ShowGatewayOAuthLogin));
            OnPropertyChanged(nameof(ShowGatewayOAuthCancel));
            ReadGatewayOAuthCommand.RaiseCanExecuteChanged();
            LoginGatewayOAuthCommand.RaiseCanExecuteChanged();
            CancelGatewayOAuthCommand.RaiseCanExecuteChanged();
            OpenGatewayAuthorizationCommand.RaiseCanExecuteChanged();
        }
    }

    private void InvalidateMcpCompletion()
        => Interlocked.Increment(ref mcpCompletionRevision);

    private void DismissMcpCompletion()
    {
        InvalidateMcpCompletion();
        if (IsMcpArgumentDraft(ComposerText))
        {
            dismissedMcpDraft = ComposerText;
        }
    }

    private void ClearMcpDismissalIfDraftChanged(string text)
    {
        if (!string.Equals(dismissedMcpDraft, text, StringComparison.Ordinal))
        {
            dismissedMcpDraft = null;
        }
    }

    private static bool IsMcpArgumentDraft(string text)
        => text.Length > 4 && text.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(text[4]);

    private void CloseMcpLoginSuggestions()
    {
        if (IsMcpArgumentDraft(ComposerText))
        {
            SlashCommands.CloseSuggestions();
        }
    }

    private bool ShowMcpArgumentCompletions(string text, int commandEnd)
    {
        if (string.Equals(dismissedMcpDraft, text, StringComparison.Ordinal))
        {
            SlashCommands.CloseSuggestions();
            return true;
        }

        McpCommandArgumentParser.TryGetCompletion(
            text, commandEnd, out _, out _, out string prefix, out bool serverArgument);
        if (!CanStartMcpLogin())
        {
            SlashCommands.CloseSuggestions();
            return true;
        }

        if (!serverArgument)
        {
            if (!"login".StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(prefix, "login", StringComparison.OrdinalIgnoreCase))
            {
                SlashCommands.CloseSuggestions();
                return true;
            }

            SlashCommands.ShowSuggestions(
            [
                new SlashCommandSuggestionDescriptor(
                    "login", "Choose an MCP server to sign in to.",
                    IsArgumentCompletion: true, ArgumentValue: "login ", CompletionSourceText: text),
            ]);
            return true;
        }

        long revision = Interlocked.Read(ref mcpCompletionRevision);
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        string? threadId = SelectedThread?.Id ?? Status.ThreadId;
        SlashCommands.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor("Loading MCP servers…", "Checking available registrations.",
                IsSelectable: false),
        ]);
        _ = LoadMcpCompletionsAsync(text, prefix, revision, owner, threadId);
        return true;
    }

    private bool IsMcpCompletionCurrent(string text, long revision, OwnerSnapshot owner, string? threadId)
        => revision == Interlocked.Read(ref mcpCompletionRevision)
            && IsCurrentOwner(owner)
            && CanStartMcpLogin()
            && string.Equals(SelectedThread?.Id ?? Status.ThreadId, threadId, StringComparison.Ordinal)
            && string.Equals(ComposerText, text, StringComparison.Ordinal)
            && SlashCommands.IsSuggestionOpen;

    private async Task LoadMcpCompletionsAsync(
        string text, string prefix, long revision, OwnerSnapshot owner, string? threadId)
    {
        try
        {
            // Avoid querying for every keystroke. A changed draft invalidates this request.
            await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
            bool current = false;
            await OnUiAsync(() => current = IsMcpCompletionCurrent(text, revision, owner, threadId)).ConfigureAwait(false);
            if (!current)
            {
                return;
            }

            McpServerListResult result = await bridge.ListMcpServersAsync(
                StampOwner(new ListMcpServersRequest { ThreadId = threadId }, owner), lifetime.Token).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!IsMcpCompletionCurrent(text, revision, owner, threadId))
                {
                    return;
                }

                if (result.IsPartial)
                {
                    SlashCommands.ShowSuggestions(
                    [
                        new SlashCommandSuggestionDescriptor("MCP server list timed out",
                            "Refresh MCP status before signing in.", IsSelectable: false),
                    ]);
                    return;
                }

                McpServerStatusInfo[] eligible = result.IsSupported
                    ? result.Servers.Where(server => IsMcpLoginCandidate(server)).ToArray()
                    : [];
                var matches = eligible
                    .Where(server => server.CanInsertServerName
                        && McpCommandArgumentParser.IsSafeName(server.Name)
                        && string.Equals(server.Name, server.DisplayServerName, StringComparison.Ordinal)
                        && server.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(server => server.Name, StringComparer.Ordinal)
                    .ToArray();
                var suggestions = matches
                    .Where(group => group.Count() == 1)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(9)
                    .Select(group => new SlashCommandSuggestionDescriptor(
                        group.Key, "Sign in to this MCP server.",
                        IsArgumentCompletion: true, ArgumentValue: McpCommandArgumentParser.FormatName(group.Key),
                        CompletionSourceText: text))
                    .ToArray();
                if (suggestions.Length == 0)
                {
                    SlashCommands.ShowSuggestions(
                    [
                        new SlashCommandSuggestionDescriptor("MCP details",
                            "Use /mcp login to choose a registration in MCP details.",
                            IsSelectable: false),
                    ]);
                }
                else
                {
                    SlashCommands.ShowSuggestions(suggestions);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await OnUiAsync(() =>
            {
                if (IsMcpCompletionCurrent(text, revision, owner, threadId))
                {
                    SlashCommands.ShowSuggestions(
                    [
                        new SlashCommandSuggestionDescriptor("MCP status unavailable",
                            "Reconnect or refresh MCP status before signing in.", IsSelectable: false),
                    ]);
                }
            }).ConfigureAwait(false);
        }
    }

    internal static bool IsMcpLoginCandidate(McpServerStatusInfo server)
        => server.RuntimeStatus is not (McpRuntimeStatus.Starting or McpRuntimeStatus.Connected or McpRuntimeStatus.Disabled)
            && (string.Equals(server.AuthStatus, "notLoggedIn", StringComparison.OrdinalIgnoreCase)
                || (server.IsRuntimeStatusConfirmed && server.RuntimeStatus == McpRuntimeStatus.AuthenticationRequired
                    && string.Equals(server.AuthStatus, "oAuth", StringComparison.OrdinalIgnoreCase)));

    private async Task<bool> ExecuteMcpLoginAsync(string? serverName, string? threadId, OwnerSnapshot owner)
    {
        long selection = Interlocked.Read(ref selectedThreadGeneration);
        string composer = ComposerText;
        string argument = SlashCommands.ArgumentText;
        SlashCommandSuggestionViewModel? activeCommand = SlashCommands.ActiveCommand;
        bool IsCurrentRequest()
            => IsCurrentOwner(owner) && CanStartMcpLogin()
                && selection == Interlocked.Read(ref selectedThreadGeneration)
                && string.Equals(SelectedThread?.Id ?? Status.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(ComposerText, composer, StringComparison.Ordinal)
                && string.Equals(SlashCommands.ArgumentText, argument, StringComparison.Ordinal)
                && ReferenceEquals(SlashCommands.ActiveCommand, activeCommand);

        async Task<bool> IsCurrentRequestAsync()
        {
            bool current = false;
            await OnUiAsync(() => current = IsCurrentRequest()).ConfigureAwait(false);
            return current;
        }

        if (!await IsCurrentRequestAsync().ConfigureAwait(false))
        {
            return false;
        }

        McpServerListResult inventory;
        try
        {
            // Always read again on submission. A completion is a draft edit, never authorization.
            inventory = await bridge.ListMcpServersAsync(
                StampOwner(new ListMcpServersRequest { ThreadId = threadId }, owner), lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            if (await IsCurrentRequestAsync().ConfigureAwait(false))
            {
                await ShowSlashFailureAsync("MCP status could not be verified. Reconnect or refresh status before signing in.").ConfigureAwait(false);
            }
            return false;
        }

        if (!await IsCurrentRequestAsync().ConfigureAwait(false))
        {
            return false;
        }

        if (!inventory.IsSupported)
        {
            await ShowSlashFailureAsync("MCP status is unavailable for this connection.").ConfigureAwait(false);
            return false;
        }

        if (inventory.IsPartial)
        {
            await ShowSlashFailureAsync("MCP server list retrieval timed out. Refresh /mcp before signing in.").ConfigureAwait(false);
            return false;
        }

        McpServerStatusInfo[] eligible = inventory.Servers.Where(IsMcpLoginCandidate).ToArray();
        if (serverName is null)
        {
            if (eligible.Length == 0)
            {
                await ShowSlashFailureAsync("No MCP servers currently need sign-in.").ConfigureAwait(false);
                return false;
            }

            return await ShowMcpLoginChoicesAsync(eligible, threadId, owner, IsCurrentRequest).ConfigureAwait(false);
        }

        McpServerStatusInfo[] matches = eligible
            .Where(server => server.CanInsertServerName
                && string.Equals(server.Name, server.DisplayServerName, StringComparison.Ordinal)
                && string.Equals(server.Name, serverName, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
        {
            if (matches.Length > 1)
            {
                await ShowMcpLoginChoicesAsync(eligible, threadId, owner, IsCurrentRequest).ConfigureAwait(false);
            }

            await ShowSlashFailureAsync(matches.Length == 0
                ? "The MCP server could not be verified. Use /mcp login to choose a current registration."
                : "Multiple MCP registrations match. Choose one in MCP details.").ConfigureAwait(false);
            return false;
        }

        McpServerStatusInfo match = matches[0];
        McpServerAuthStatus serverStatus = CreateMcpLoginChoice(match, threadId, false);
        Task<bool>? start = null;
        await OnUiAsync(() =>
        {
            if (IsCurrentRequest())
            {
                start = StartMcpOAuthLoginAsync(serverStatus, owner);
            }
        }).ConfigureAwait(false);
        return start is not null && await start.ConfigureAwait(false);
    }

    private async Task<bool> ShowMcpLoginChoicesAsync(
        McpServerStatusInfo[] eligible, string? threadId, OwnerSnapshot owner, Func<bool> isCurrent)
    {
        bool shown = false;
        await OnUiAsync(() =>
        {
            if (!isCurrent())
            {
                return;
            }

            if (InteractionAuthStatus is null)
            {
                SetInteractionAuthStatus(new InteractionAuthStatus
                {
                    IsLocal = !IsRemoteTarget,
                    State = InteractionAuthState.Unavailable,
                    Message = "Choose an MCP registration to sign in.",
                }, owner);
            }

            McpServerAuthStatus[] choices = eligible
                .Select(server => CreateMcpLoginChoice(server, threadId,
                    eligible.Count(other => string.Equals(other.Name, server.Name, StringComparison.Ordinal)
                        && other.HasRegistrationIdentity == server.HasRegistrationIdentity
                        && (!server.HasRegistrationIdentity
                            || string.Equals(other.EnvironmentId, server.EnvironmentId, StringComparison.Ordinal))) > 1))
                .ToArray();
            InteractionAuthStatus?.ShowMcpLoginChoices(choices);
            IsInteractionAuthStatusExpanded = true;
            shown = true;
        }).ConfigureAwait(false);
        return shown;
    }

    private static McpServerAuthStatus CreateMcpLoginChoice(McpServerStatusInfo server, string? threadId, bool ambiguous)
        => new()
        {
            ServerName = server.Name,
            DisplayServerName = server.DisplayServerName ?? "MCP server",
            HasRegistrationIdentity = server.HasRegistrationIdentity,
            EnvironmentId = server.EnvironmentId,
            DisplayEnvironmentId = server.DisplayEnvironmentId,
            ThreadId = threadId,
            IsRegistrationAmbiguous = ambiguous,
            State = InteractionAuthState.ReauthenticationRequired,
            Message = ambiguous
                ? "Registration identity is ambiguous. Refresh status before signing in."
                : "Sign-in required.",
        };
}
