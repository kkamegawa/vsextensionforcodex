using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    private static readonly TimeSpan McpOAuthOperationLifetime = TimeSpan.FromMinutes(10);

    public async Task<McpOAuthLoginStatus> StartMcpOAuthLoginAsync(
        StartMcpOAuthLoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string serverName = request.ServerName.Trim();
        if (serverName.Length is 0 or > 256 || !IsValidOptionalMcpIdentityComponent(serverName))
        {
            throw new ArgumentException("The MCP server name is invalid.", nameof(request));
        }

        if (!IsValidOptionalMcpIdentityComponent(request.ThreadId)
            || !IsValidOptionalMcpIdentityComponent(request.EnvironmentId))
        {
            throw new ArgumentException("The MCP registration identity is invalid.", nameof(request));
        }

        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        bool environmentIdentityEnabled = IsMcpEnvironmentIdentityEnabled(context);
        if (!environmentIdentityEnabled)
        {
            serverName = ResolveLegacyMcpServerName(context, serverName, request.ThreadId);
        }

        bool hasRegistrationIdentity = environmentIdentityEnabled && request.HasRegistrationIdentity;
        string? environmentId = hasRegistrationIdentity ? request.EnvironmentId : null;
        if (environmentIdentityEnabled && !hasRegistrationIdentity)
        {
            IReadOnlyList<McpServerStatusInfo> unscopedInventory;
            try
            {
                unscopedInventory = await ReadAllMcpServersAsync(
                    context, request.ThreadId, serverName, false, null, false, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (IsCurrent(context))
            {
                throw new InvalidOperationException("MCP sign-in status is uncertain. Refresh the server status before retrying.");
            }

            EnsureCurrent(context);
            McpServerStatusInfo[] unscopedCandidates = unscopedInventory
                .Where(server => string.Equals(server.Name, serverName, StringComparison.Ordinal)).ToArray();
            if (unscopedCandidates.Length != 1)
            {
                throw new InvalidOperationException(unscopedCandidates.Length == 0
                    ? "The MCP server registration could not be identified. Refresh status and choose a listed registration."
                    : "The MCP server registration is ambiguous. Refresh status and choose a specific registration.");
            }

            hasRegistrationIdentity = unscopedCandidates[0].HasRegistrationIdentity;
            environmentId = unscopedCandidates[0].EnvironmentId;
        }

        McpRegistrationKey key = GetMcpRegistrationKey(serverName, request.ThreadId, hasRegistrationIdentity, environmentId);
        McpOAuthOperation operation;
        lock (turnStateLock)
        {
            EnsureMcpLoginAllowedDuringTurnLocked(context);
            lock (context.McpOAuthCompletionLock)
            {
                EnsureCurrent(context);
                PurgeExpiredMcpOAuthOperationsLocked(context);
                if (context.McpOAuthOperationsByServer.ContainsKey(key) || context.McpOAuthDispatchesInFlight.Contains(key))
                {
                    throw new InvalidOperationException("MCP sign-in is already in progress or changed. Refresh status before retrying.");
                }

                operation = new McpOAuthOperation(Guid.NewGuid().ToString("N"), serverName, request.ThreadId,
                    hasRegistrationIdentity, environmentId, key)
                {
                    ExpiresAt = timeProvider.GetUtcNow() + McpOAuthOperationLifetime,
                };
                var pending = new McpServerAuthStatus
                {
                    ServerName = serverName,
                    DisplayServerName = redactor.Redact(serverName) ?? string.Empty,
                    HasRegistrationIdentity = hasRegistrationIdentity,
                    EnvironmentId = environmentId,
                    DisplayEnvironmentId = environmentId is null ? null : redactor.Redact(environmentId),
                    ThreadId = request.ThreadId,
                    State = InteractionAuthState.LoginPending,
                    Message = "MCP server authorization is starting.",
                };
                if (!TryStoreMcpAuthStatus(context, key, pending))
                {
                    throw new InvalidOperationException("MCP authentication status capacity was reached. Reconnect before continuing.");
                }

                context.McpOAuthOperations[operation.OperationId] = operation;
                context.McpOAuthOperationsByServer[key] = operation.OperationId;
                operation.ExpiryTimer = timeProvider.CreateTimer(
                    callbackState => { _ = ExpireMcpOAuthOperationAsync(context, operation); },
                    null, McpOAuthOperationLifetime, Timeout.InfiniteTimeSpan);
            }
        }

        // Reserve before the status read so concurrent requests cannot both start a login.
        // The CLI owns its listener, which may remain active after a local cancellation.
        IReadOnlyList<McpServerStatusInfo> inventory;
        try
        {
            inventory = await ReadAllMcpServersAsync(context, request.ThreadId, serverName,
                hasRegistrationIdentity, environmentId, false, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(context);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FinishMcpOAuthWaitAsync(context, operation, "The local authorization wait was canceled.").ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (IsCurrent(context))
        {
            await FinishMcpOAuthWaitAsync(context, operation, "MCP sign-in status is uncertain. Refresh status before retrying.").ConfigureAwait(false);
            throw new InvalidOperationException("MCP sign-in status is uncertain. Refresh the server status before retrying.");
        }

        McpServerStatusInfo[] candidates = inventory.Where(server =>
            string.Equals(server.Name, GetMcpServerNameForOutput(context, serverName), StringComparison.Ordinal)
            && server.HasRegistrationIdentity == hasRegistrationIdentity
            && (!hasRegistrationIdentity || string.Equals(server.EnvironmentId, environmentId, StringComparison.Ordinal))).ToArray();
        if (candidates.Length != 1)
        {
            const string message = "The MCP registration is unavailable or ambiguous. Refresh status and select a registration.";
            await FinishMcpOAuthWaitAsync(context, operation, message).ConfigureAwait(false);
            throw new InvalidOperationException(message);
        }

        McpServerStatusInfo candidate = candidates[0];
        if (candidate.IsRuntimeStatusConfirmed && candidate.RuntimeStatus == McpRuntimeStatus.Connected)
        {
            await FinishMcpOAuthWaitAsync(context, operation, "MCP server is already authenticated.",
                InteractionAuthState.Authenticated).ConfigureAwait(false);
            return GetMcpOAuthLoginStatus(context, operation);
        }

        bool eligible = !(candidate.IsRuntimeStatusConfirmed
                && candidate.RuntimeStatus is McpRuntimeStatus.Starting or McpRuntimeStatus.Disabled)
            && (string.Equals(candidate.AuthStatus, "notLoggedIn", StringComparison.Ordinal)
                || (string.Equals(candidate.AuthStatus, "oAuth", StringComparison.Ordinal)
                    && candidate.IsRuntimeStatusConfirmed && candidate.RuntimeStatus == McpRuntimeStatus.AuthenticationRequired));
        if (!eligible)
        {
            const string message = "MCP sign-in status is uncertain or does not require OAuth. Refresh the server status before retrying.";
            await FinishMcpOAuthWaitAsync(context, operation, message).ConfigureAwait(false);
            throw new InvalidOperationException(message);
        }

        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            if (!IsCurrent(context))
            {
                return CreateUnavailableMcpOAuthStatus(context, operation, "The local authorization wait has ended.");
            }

            if (!IsActiveMcpOAuthOperationLocked(context, operation))
            {
                return GetMcpOAuthLoginStatus(context, operation);
            }

            operation.CanConfirmThreadlessCredentialChange = request.ThreadId is null
                && string.Equals(candidate.AuthStatus, "notLoggedIn", StringComparison.Ordinal)
                && !candidate.IsRuntimeStatusConfirmed;
            SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.LoginPending, "MCP server authorization is starting.");
        }

        JsonElement result;
        try
        {
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = serverName,
                ["threadId"] = request.ThreadId,
            };
            if (hasRegistrationIdentity)
            {
                parameters["environmentId"] = environmentId;
            }

            await EnsureCredentialReadyForProviderAsync(context, null, cancellationToken).ConfigureAwait(false);
            lock (turnStateLock)
            {
                EnsureMcpLoginAllowedDuringTurnLocked(context);
                lock (context.McpOAuthCompletionLock)
                {
                    EnsureCurrent(context);
                    PurgeExpiredMcpOAuthOperationsLocked(context);
                    if (!IsActiveMcpOAuthOperationLocked(context, operation))
                    {
                        return CreateUnavailableMcpOAuthStatus(context, operation, "The local authorization wait has ended.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    operation.DispatchRevision = context.McpStatusOrder.CurrentRevision;
                    operation.Dispatched = true;
                    context.McpOAuthDispatchesInFlight.Add(key);
                }
            }

            // Sending can execute synchronous transport code. Keep the reservation until
            // the request finishes, even if the local operation is dismissed meanwhile.
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = await context.Connection.SendRequestAsync(
                    "mcpServer/oauth/login", parameters, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                EnsureCurrent(context);
            }
            finally
            {
                lock (context.McpOAuthCompletionLock)
                {
                    context.McpOAuthDispatchesInFlight.Remove(key);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FinishMcpOAuthWaitAsync(context, operation, "The local authorization wait was canceled. Server sign-in may still be active.").ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (!IsCurrent(context))
        {
            throw new JsonRpcConnectionClosedException("The app-server connection generation changed.");
        }
        catch (Exception ex)
        {
            if (ex is JsonRpcRemoteException)
            {
                lock (context.McpOAuthCompletionLock)
                {
                    operation.ResponseReceived = true;
                }
            }

            bool listenerBusy = ex is JsonRpcRemoteException
                && (ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("address in use", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("listener is busy", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("10048", StringComparison.Ordinal));
            bool outcomeUnknown = operation.Dispatched && ex is not JsonRpcRemoteException;
            string message = listenerBusy
                ? "The sign-in listener is busy. A previous sign-in may still be active. Check status and retry manually later."
                : outcomeUnknown
                    ? "The sign-in start outcome is unknown. Server sign-in may still be active. Refresh status before retrying."
                    : "MCP server authorization could not be started. Check status before retrying.";
            InteractionAuthState state = outcomeUnknown ? InteractionAuthState.Unavailable : InteractionAuthState.Failed;
            await FinishMcpOAuthWaitAsync(context, operation, message, state).ConfigureAwait(false);
            return CreateUnavailableMcpOAuthStatus(context, operation, message, state);
        }

        bool earlySucceeded = false;
        bool applyEarly = false;
        bool invalidAuthorizationUrl = false;
        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            if (!IsCurrent(context))
            {
                return CreateUnavailableMcpOAuthStatus(context, operation, "The local authorization wait has ended.");
            }

            if (!IsActiveMcpOAuthOperationLocked(context, operation))
            {
                return GetMcpOAuthLoginStatus(context, operation);
            }

            PurgeExpiredMcpOAuthEarlyCompletionsLocked(operation, timeProvider.GetUtcNow());
            operation.LoginIdInvalid = !TryReadMcpOAuthLoginId(result, out string? loginId) || loginId is null
                || context.McpOAuthCorrelationOverflow || context.McpOAuthUncorrelatedRegistrations.Contains(key)
                || context.McpOAuthRetiredLoginIds.Contains((key, loginId));
            operation.LoginId = loginId;
            operation.ResponseReceived = true;
            McpOAuthEarlyCompletion? early = null;
            if (loginId is not null)
            {
                operation.EarlyCompletions.Remove(loginId, out early);
                if (early is null && TryTakeDeferredMcpOAuthCompletionLocked(context, operation, loginId, out McpOAuthDeferredCompletion? deferred))
                {
                    early = new McpOAuthEarlyCompletion(loginId, deferred!.Succeeded, deferred.ReceivedAt);
                }
            }

            if (early is not null && !operation.LoginIdInvalid)
            {
                operation.CompletionClaimed = true;
                applyEarly = true;
                earlySucceeded = early.Succeeded;
            }
            else
            {
                string? url = GetString(result, "authorizationUrl") ?? GetString(result, "authUrl");
                if (!authorizationUrls.TryStore(context.Generation, url, out ProtectedAuthorizationUrlInfo info))
                {
                    ReleaseMcpOAuthOperationLocked(context, operation);
                    SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.Failed,
                        "The MCP server did not provide a valid authorization link. Check status before retrying.");
                    invalidAuthorizationUrl = true;
                }
                else
                {
                    operation.ActionId = info.ActionId;
                    context.AuthorizationActionOwners[info.ActionId] = operation.OperationId;
                    context.McpAuthStatuses.TryGetValue(key, out McpServerAuthStatus? previous);
                    var status = new McpServerAuthStatus
                    {
                        ServerName = serverName,
                        DisplayServerName = redactor.Redact(serverName) ?? string.Empty,
                        HasRegistrationIdentity = hasRegistrationIdentity,
                        EnvironmentId = environmentId,
                        DisplayEnvironmentId = environmentId is null ? null : redactor.Redact(environmentId),
                        ThreadId = request.ThreadId,
                        State = operation.NotificationObserved && previous is not null ? previous.State : InteractionAuthState.LoginPending,
                        Message = operation.NotificationObserved && previous is not null ? previous.Message : "MCP server authorization is waiting for completion.",
                        OriginDisplay = redactor.Redact(info.OriginDisplay),
                        OpenAuthorizationActionId = info.ActionId,
                    };
                    TryStoreMcpAuthStatus(context, key, status);
                }
            }
        }

        if (invalidAuthorizationUrl)
        {
            await PublishMcpOAuthStatusAsync(context).ConfigureAwait(false);
            return GetMcpOAuthLoginStatus(context, operation);
        }

        if (applyEarly)
        {
            await ApplyMcpOAuthCompletionAsync(context, operation, earlySucceeded, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await PublishMcpOAuthStatusAsync(context).ConfigureAwait(false);
        }

        return GetMcpOAuthLoginStatus(context, operation);
    }

    public async Task DismissMcpOAuthLoginAsync(DismissMcpOAuthLoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConnectionContext context = RequireContext();
        EnsureCurrent(context);
        bool changed = false;
        lock (context.McpOAuthCompletionLock)
        {
            if (context.McpOAuthOperations.TryGetValue(request.OperationId, out McpOAuthOperation? operation)
                && ReleaseMcpOAuthOperationLocked(context, operation))
            {
                SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.Unavailable,
                    "The local sign-in wait was canceled. Server authentication may still be in progress.");
                changed = true;
            }
        }

        if (changed)
        {
            await PublishMcpOAuthStatusAsync(context).ConfigureAwait(false);
        }
    }

    private bool IsMcpLoginStartingLocked(ConnectionContext context)
    {
        lock (context.McpOAuthCompletionLock)
        {
            PurgeExpiredMcpOAuthOperationsLocked(context);
            return context.McpOAuthDispatchesInFlight.Count > 0
                || context.McpOAuthOperations.Values.Any(operation => !operation.ResponseReceived);
        }
    }

    private void EnsureMcpLoginAllowedDuringTurnLocked(ConnectionContext context)
    {
        EnsureCurrent(context);
        if (unconfirmedTurnThreadId is not null)
        {
            throw new InvalidOperationException("The previous turn start is unconfirmed. Reconnect before retrying MCP sign-in.");
        }

        if (ActiveTurnId is not null || pendingTurnThreadId is not null
            || knownBusyThreadIds.Any(key => key.ConnectionGeneration == context.Generation))
        {
            throw new InvalidOperationException("MCP sign-in cannot start while a turn is active. Wait for the turn to finish.");
        }
    }

    private static bool IsActiveMcpOAuthOperationLocked(ConnectionContext context, McpOAuthOperation operation)
        => context.McpOAuthOperations.TryGetValue(operation.OperationId, out McpOAuthOperation? current)
            && ReferenceEquals(current, operation)
            && context.McpOAuthOperationsByServer.TryGetValue(operation.RegistrationKey, out string? id)
            && string.Equals(id, operation.OperationId, StringComparison.Ordinal);

    private bool ReleaseMcpOAuthOperationLocked(ConnectionContext context, McpOAuthOperation operation)
    {
        if (!IsActiveMcpOAuthOperationLocked(context, operation))
        {
            return false;
        }

        // A reused or unknown wire ID cannot safely identify a later operation.
        // If the bounded history fills, rely on status for the rest of this connection.
        if (operation.Dispatched && !operation.ResponseReceived)
        {
            if (context.McpOAuthUncorrelatedRegistrations.Count >= MaximumMcpAuthStatuses)
            {
                context.McpOAuthCorrelationOverflow = true;
            }
            else
            {
                context.McpOAuthUncorrelatedRegistrations.Add(operation.RegistrationKey);
            }
        }

        if (operation.LoginId is not null)
        {
            if (context.McpOAuthRetiredLoginIds.Count >= 4096)
            {
                context.McpOAuthCorrelationOverflow = true;
                context.McpOAuthRetiredLoginIds.Clear();
            }
            else
            {
                context.McpOAuthRetiredLoginIds.Add((operation.RegistrationKey, operation.LoginId));
            }
        }

        context.McpOAuthOperations.TryRemove(operation.OperationId, out _);
        context.McpOAuthOperationsByServer.TryRemove(operation.RegistrationKey, out _);
        RevokeAuthorizationAction(context, operation.ActionId);
        operation.ActionId = null;
        operation.EarlyCompletions.Clear();
        operation.Dispose();
        foreach ((McpOAuthDeferredCompletionKey key, McpOAuthDeferredCompletion completion) in context.PendingMcpOAuthCompletions)
        {
            if (operation.LoginId is not null
                && string.Equals(completion.LoginId, operation.LoginId, StringComparison.Ordinal)
                && IsDeferredCompletionForOperation(completion, operation))
            {
                context.PendingMcpOAuthCompletions.TryRemove(key, out _);
            }
        }

        return true;
    }

    private void SetMcpOAuthWaitStatusLocked(
        ConnectionContext context, McpOAuthOperation operation, InteractionAuthState state, string message)
    {
        TryStoreMcpAuthStatus(context, operation.RegistrationKey, new McpServerAuthStatus
        {
            ServerName = operation.ServerName,
            DisplayServerName = redactor.Redact(operation.ServerName) ?? string.Empty,
            HasRegistrationIdentity = operation.HasRegistrationIdentity,
            EnvironmentId = operation.EnvironmentId,
            DisplayEnvironmentId = operation.EnvironmentId is null ? null : redactor.Redact(operation.EnvironmentId),
            ThreadId = operation.ThreadId,
            State = state,
            Message = message,
        });
    }

    private McpOAuthLoginStatus CreateUnavailableMcpOAuthStatus(
        ConnectionContext context, McpOAuthOperation operation, string message,
        InteractionAuthState state = InteractionAuthState.Unavailable)
        => new()
        {
            OperationId = operation.OperationId,
            ServerName = GetMcpServerNameForOutput(context, operation.ServerName),
            DisplayServerName = redactor.Redact(operation.ServerName) ?? string.Empty,
            HasRegistrationIdentity = operation.HasRegistrationIdentity,
            EnvironmentId = operation.EnvironmentId,
            DisplayEnvironmentId = operation.EnvironmentId is null ? null : redactor.Redact(operation.EnvironmentId),
            ThreadId = operation.ThreadId,
            State = state,
            Message = message,
        };

    private async Task FinishMcpOAuthWaitAsync(ConnectionContext context, McpOAuthOperation operation, string message,
        InteractionAuthState state = InteractionAuthState.Failed)
    {
        bool changed;
        lock (context.McpOAuthCompletionLock)
        {
            changed = IsCurrent(context) && ReleaseMcpOAuthOperationLocked(context, operation);
            if (changed)
            {
                SetMcpOAuthWaitStatusLocked(context, operation, state, message);
            }
        }

        if (changed)
        {
            await PublishMcpOAuthStatusAsync(context).ConfigureAwait(false);
        }
    }

    private void PurgeExpiredMcpOAuthOperationsLocked(ConnectionContext context)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        bool changed = false;
        foreach (McpOAuthOperation operation in context.McpOAuthOperations.Values.ToArray())
        {
            if (operation.ExpiresAt <= now && ReleaseMcpOAuthOperationLocked(context, operation))
            {
                SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.Unavailable,
                    "The local sign-in wait expired. Server authentication may still be in progress. Refresh status before retrying.");
                changed = true;
            }
        }

        if (changed)
        {
            _ = Task.Run(() => PublishMcpOAuthStatusAsync(context), CancellationToken.None);
        }
    }

    private async Task PublishMcpOAuthStatusAsync(ConnectionContext context)
    {
        try
        {
            await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write("MCP sign-in status publication failed", ex);
        }
    }

    private async Task ExpireMcpOAuthOperationAsync(ConnectionContext context, McpOAuthOperation operation)
    {
        try
        {
            bool changed;
            lock (context.McpOAuthCompletionLock)
            {
                changed = IsCurrent(context) && operation.ExpiresAt <= timeProvider.GetUtcNow()
                    && ReleaseMcpOAuthOperationLocked(context, operation);
                if (changed)
                {
                    SetMcpOAuthWaitStatusLocked(context, operation, InteractionAuthState.Unavailable,
                        "The local sign-in wait expired. Server authentication may still be in progress. Refresh status before retrying.");
                }
            }

            if (changed)
            {
                await EmitInteractionAuthStatusAsync(context, context.Lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            WorkerDiagnostics.Write("MCP sign-in status publication failed", ex);
        }
    }
}
