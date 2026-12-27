using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    public async Task<ListWorkspacesResult> ListWorkspacesAsync(CancellationToken cancellationToken)
    {
        ConnectionContext context = RequireExperimentalWorkspaceContext();
        JsonElement result = await context.Connection.SendReadOnlyRequestAsync(
            "accountSession/list",
            new { refreshWorkspaceMetadata = true },
            TimeSpan.FromSeconds(15),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(context);
        return ReadWorkspaces(result);
    }

    public async Task<SwitchWorkspaceResult> SwitchWorkspaceAsync(
        SwitchWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.UserConfirmed)
        {
            throw new InvalidOperationException("Switching workspaces requires explicit user confirmation.");
        }

        ConnectionContext context = RequireExperimentalWorkspaceContext();
        // RPC calls can run concurrently, so admission is atomic: at most one switch is ever sent.
        if (context.PendingLoginId is not null || !context.TryBeginWorkspaceOperation())
        {
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Failed,
                Message = "Complete or cancel the current account operation first.",
            };
        }

        bool switchConfirmed = false;
        bool announcementsSuspendedBySwitch = false;
        // Once the app-server has received a switch request, every path stays suspended until a
        // rejection or cancellation is confirmed. Timeouts and transport failures can have unknown outcomes.
        bool keepAnnouncementsSuspended = true;
        try
        {
            JsonElement listResponse = await context.Connection.SendReadOnlyRequestAsync(
                "accountSession/list",
                new { refreshWorkspaceMetadata = true },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            ListWorkspacesResult current = ReadWorkspaces(listResponse);
            if (!string.Equals(current.SessionId, request.SessionId, StringComparison.Ordinal)
                || !current.Workspaces.Any(workspace => string.Equals(workspace.AccountId, request.AccountId, StringComparison.Ordinal)))
            {
                return new SwitchWorkspaceResult
                {
                    State = WorkspaceSwitchState.Failed,
                    Message = "The selected workspace is no longer available. Refresh the workspace list.",
                };
            }

            if (string.Equals(current.SelectedWorkspaceAccountId, request.AccountId, StringComparison.Ordinal))
            {
                return new SwitchWorkspaceResult
                {
                    State = WorkspaceSwitchState.Failed,
                    Message = "This workspace is already selected.",
                };
            }

            context.WorkspaceSwitchRequested = true;
            SuspendWorkspaceAnnouncements(context);
            announcementsSuspendedBySwitch = true;
            var parameters = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sessionId"] = request.SessionId,
                ["accountId"] = request.AccountId,
            };
            if (context.IsLocal)
            {
                parameters["allowBrowserLogin"] = true;
            }

            JsonElement result;
            try
            {
                result = await context.Connection.SendRequestAsync(
                    "accountSession/switch",
                    parameters,
                    TimeSpan.FromSeconds(60),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsUnknownOperationOutcome(ex, cancellationToken))
            {
                SwitchWorkspaceResult confirmed = await ConfirmUnknownWorkspaceSwitchAsync(context, request, cancellationToken).ConfigureAwait(false);
                switchConfirmed = confirmed.State == WorkspaceSwitchState.Switched;
                keepAnnouncementsSuspended = confirmed.State == WorkspaceSwitchState.Unknown;
                return confirmed;
            }

            EnsureCurrent(context);
            if (!result.TryGetProperty("sessions", out _))
            {
                string? loginId = GetString(result, "login_id");
                string? authUrl = GetString(result, "auth_url");
                if (!context.IsLocal || string.IsNullOrWhiteSpace(loginId) || !IsSecureAbsoluteUrl(authUrl))
                {
                    context.WorkspaceSwitchRequested = false;
                    return new SwitchWorkspaceResult
                    {
                        State = WorkspaceSwitchState.Failed,
                        Message = "The app-server returned an invalid workspace sign-in response.",
                    };
                }

                try
                {
                    authorizationUrlOpener(new Uri(authUrl!, UriKind.Absolute));
                }
                catch (Exception)
                {
                    bool cancellationConfirmed = false;
                    try
                    {
                        JsonElement cancellation = await context.Connection.SendRequestAsync(
                            "account/login/cancel",
                            new { loginId },
                            TimeSpan.FromSeconds(15),
                            CancellationToken.None).ConfigureAwait(false);
                        cancellationConfirmed = string.Equals(GetString(cancellation, "status"), "canceled", StringComparison.Ordinal);
                    }
                    catch (Exception)
                    {
                    }

                    if (cancellationConfirmed)
                    {
                        await ReverifyWorkspaceAnnouncementOwnerAsync(context).ConfigureAwait(false);
                    }

                    context.WorkspaceSwitchRequested = false;
                    return new SwitchWorkspaceResult
                    {
                        State = WorkspaceSwitchState.Failed,
                        Message = "Could not open the default browser.",
                    };
                }

                context.PendingLoginId = loginId;
                context.WorkspaceSwitchRequested = false;
                return new SwitchWorkspaceResult
                {
                    State = WorkspaceSwitchState.BrowserLoginRequired,
                    LoginId = loginId,
                };
            }

            ListWorkspacesResult switched = ReadWorkspaces(result);
            if (!string.Equals(switched.SessionId, request.SessionId, StringComparison.Ordinal)
                || !string.Equals(switched.SelectedWorkspaceAccountId, request.AccountId, StringComparison.Ordinal))
            {
                context.WorkspaceSwitchRequested = false;
                keepAnnouncementsSuspended = true;
                return new SwitchWorkspaceResult
                {
                    State = WorkspaceSwitchState.Unknown,
                    Message = "The app-server did not confirm the requested workspace. Refresh the workspace list before trying again.",
                };
            }

            switchConfirmed = true;
            await RetireWorkspaceOwnerAsync(context, cancellationToken).ConfigureAwait(false);
            return new SwitchWorkspaceResult { State = WorkspaceSwitchState.Switched };
        }
        catch (JsonRpcRemoteException ex)
        {
            context.WorkspaceSwitchRequested = false;
            keepAnnouncementsSuspended = false;
            WorkerDiagnostics.Write("workspace switch was rejected", ex);
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Failed,
                Message = "The app-server rejected the workspace switch.",
            };
        }
        finally
        {
            // A confirmed switch keeps the flag so the following account change is attributed to
            // this owner action; every other exit, including unexpected exceptions, clears it.
            if (!switchConfirmed)
            {
                context.WorkspaceSwitchRequested = false;
                if (announcementsSuspendedBySwitch && !keepAnnouncementsSuspended
                    && context.PendingLoginId is null && IsCurrent(context))
                {
                    await ReverifyWorkspaceAnnouncementOwnerAsync(context).ConfigureAwait(false);
                }
            }

            context.EndWorkspaceOperation();
        }
    }
    public async Task<SwitchWorkspaceResult> CancelWorkspaceLoginAsync(
        string loginId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        ConnectionContext context = RequireExperimentalWorkspaceContext();
        if (!string.Equals(context.PendingLoginId, loginId, StringComparison.Ordinal))
        {
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Failed,
                Message = "The workspace sign-in is no longer active.",
            };
        }

        try
        {
            JsonElement response = await context.Connection.SendRequestAsync(
                "account/login/cancel",
                new { loginId },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
            context.PendingLoginId = null;
            string? outcome = GetString(response, "status");
            if (outcome == "canceled")
            {
                await ReverifyWorkspaceAnnouncementOwnerAsync(context).ConfigureAwait(false);
            }

            return new SwitchWorkspaceResult
            {
                State = outcome == "canceled"
                    ? WorkspaceSwitchState.Failed
                    : WorkspaceSwitchState.Unknown,
                Message = outcome == "canceled" ? "Workspace sign-in was canceled." : "The sign-in cancellation outcome is unknown.",
            };
        }
        catch (Exception ex) when (IsUnknownOperationOutcome(ex, cancellationToken))
        {
            context.PendingLoginId = null;
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Unknown,
                Message = "The sign-in cancellation outcome is unknown.",
            };
        }
    }

    private ConnectionContext RequireExperimentalWorkspaceContext()
    {
        ConnectionContext context = RequireContext();
        if (!context.ExperimentalApi)
        {
            throw new InvalidOperationException("Workspace switching requires the Experimental API to be enabled.");
        }

        return context;
    }

    private async Task ReverifyWorkspaceAnnouncementOwnerAsync(ConnectionContext context)
    {
        if (!IsCurrent(context))
        {
            return;
        }

        try
        {
            // Re-reading the account resumes announcements only after the current owner has been
            // confirmed. If verification fails, the store remains suspended and keeps its snapshot.
            await GetAccountStatusAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write("account verification after a canceled workspace switch failed", ex);
        }
    }

    private async Task<SwitchWorkspaceResult> ConfirmUnknownWorkspaceSwitchAsync(
        ConnectionContext context,
        SwitchWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Unknown,
                Message = "The workspace switch outcome is unknown. Check the current workspace before trying again.",
            };
        }

        try
        {
            ListWorkspacesResult workspaces = await ListWorkspacesAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(workspaces.SessionId, request.SessionId, StringComparison.Ordinal)
                || !string.Equals(workspaces.SelectedWorkspaceAccountId, request.AccountId, StringComparison.Ordinal))
            {
                context.WorkspaceSwitchRequested = false;
                return new SwitchWorkspaceResult
                {
                    State = WorkspaceSwitchState.Unknown,
                    Message = "The app-server has not confirmed the requested workspace. Refresh the account state before trying again.",
                };
            }

            await RetireWorkspaceOwnerAsync(context, cancellationToken).ConfigureAwait(false);

            return new SwitchWorkspaceResult { State = WorkspaceSwitchState.Switched };
        }
        catch (Exception ex) when (ex is JsonRpcConnectionClosedException or JsonRpcRemoteException or JsonException)
        {
            // The switch may have happened, so a failed confirmation is never reported as a rejection.
            context.WorkspaceSwitchRequested = false;
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Unknown,
                Message = "The workspace switch outcome is unknown. Check the current workspace before trying again.",
            };
        }
        catch (Exception ex) when (IsUnknownOperationOutcome(ex, cancellationToken))
        {
            context.WorkspaceSwitchRequested = false;
            return new SwitchWorkspaceResult
            {
                State = WorkspaceSwitchState.Unknown,
                Message = "The workspace switch outcome is unknown. Check the current workspace before trying again.",
            };
        }
    }

    private static ListWorkspacesResult ReadWorkspaces(JsonElement result)
    {
        string? activeSessionId = GetString(result, "activeSessionId");
        JsonElement sessions = result.TryGetProperty("sessions", out JsonElement sessionArray)
            && sessionArray.ValueKind == JsonValueKind.Array
                ? sessionArray
                : default;
        if (sessions.ValueKind != JsonValueKind.Array)
        {
            throw new JsonRpcRemoteException(-32603, "The app-server returned an invalid workspace list.");
        }

        if (activeSessionId is null || sessions.GetArrayLength() == 0)
        {
            return new ListWorkspacesResult { IsSupported = true, Workspaces = [] };
        }

        JsonElement activeSession = default;
        foreach (JsonElement session in sessions.EnumerateArray())
        {
            if (string.Equals(GetString(session, "sessionId"), activeSessionId, StringComparison.Ordinal))
            {
                activeSession = session;
                break;
            }
        }

        if (activeSession.ValueKind != JsonValueKind.Object
            || !activeSession.TryGetProperty("workspaces", out JsonElement workspaces)
            || workspaces.ValueKind != JsonValueKind.Array)
        {
            throw new JsonRpcRemoteException(-32603, "The active app-server session returned an invalid workspace list.");
        }

        var entries = new List<AccountWorkspace>();
        foreach (JsonElement workspace in workspaces.EnumerateArray())
        {
            string? id = GetString(workspace, "accountId");
            string? name = GetString(workspace, "name");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            entries.Add(new AccountWorkspace { AccountId = id, Name = name ?? "Unnamed workspace" });
        }

        return new ListWorkspacesResult
        {
            IsSupported = true,
            SessionId = activeSessionId,
            SelectedWorkspaceAccountId = GetString(activeSession, "selectedWorkspaceAccountId"),
            Workspaces = entries,
        };
    }

    private async Task RetireWorkspaceOwnerAsync(ConnectionContext context, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context))
        {
            return;
        }

        context.WorkspaceSwitchRequested = true;
        invalidatedAccountState = AccountState.Unavailable;
        invalidatedByOwnerAction = true;
        await InvalidateOwnerPartitionAsync(context, CancellationToken.None).ConfigureAwait(false);
    }
}
