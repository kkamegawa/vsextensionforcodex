using System.Text.Json;
using System.Text.RegularExpressions;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public sealed partial class CodexSessionService
{
    private static readonly Regex ExplicitExcludeOriginsRejection = new(
        "\\b(?:unknown|unrecognized|unexpected)\\s+(?:field|property|parameter)\\s+['\"`]?excludeOrigins\\b|\\badditional\\s+(?:field|property)\\s+['\"`]?excludeOrigins\\b|\\bexcludeOrigins\\b\\s+(?:is\\s+)?(?:not allowed|unsupported|unknown|unrecognized|unexpected)\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private async Task<JsonElement> ReadEffectiveConfigAsync(
        ConnectionContext context,
        string? cwd,
        TimeSpan timeout,
        bool requireCredentialReady,
        CancellationToken cancellationToken)
    {
        if (context.FeatureTier < CodexFeatureTier.Tier180)
        {
            return await SendConfigReadAsync(
                context,
                cwd,
                timeout,
                includeExcludeOrigins: false,
                requireCredentialReady: requireCredentialReady,
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        int supportState = Volatile.Read(ref context.ExcludeOriginsSupport);
        if (supportState == 1)
        {
            return await SendOptimizedConfigReadAsync(
                context,
                cwd,
                timeout,
                requireCredentialReady,
                cancellationToken).ConfigureAwait(false);
        }

        if (supportState != 0)
        {
            return await SendConfigReadAsync(
                context,
                cwd,
                timeout,
                includeExcludeOrigins: false,
                requireCredentialReady: requireCredentialReady,
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        supportState = Interlocked.CompareExchange(ref context.ExcludeOriginsSupport, 2, 0);
        if (supportState == 1)
        {
            return await SendOptimizedConfigReadAsync(
                context,
                cwd,
                timeout,
                requireCredentialReady,
                cancellationToken).ConfigureAwait(false);
        }

        if (supportState != 0)
        {
            return await SendConfigReadAsync(
                context,
                cwd,
                timeout,
                includeExcludeOrigins: false,
                requireCredentialReady: requireCredentialReady,
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            return await SendOptimizedConfigReadAsync(
                context,
                cwd,
                timeout,
                requireCredentialReady,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref context.ExcludeOriginsSupport, 0, 2);
        }
    }

    private async Task<JsonElement> SendOptimizedConfigReadAsync(
        ConnectionContext context,
        string? cwd,
        TimeSpan timeout,
        bool requireCredentialReady,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonElement response = await SendConfigReadAsync(
                context,
                cwd,
                timeout,
                includeExcludeOrigins: true,
                requireCredentialReady: requireCredentialReady,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            Interlocked.CompareExchange(ref context.ExcludeOriginsSupport, 1, 2);
            return response;
        }
        catch (JsonRpcRemoteException exception) when (IsExplicitExcludeOriginsRejection(exception))
        {
            Volatile.Write(ref context.ExcludeOriginsSupport, -1);
            return await SendConfigReadAsync(
                context,
                cwd,
                timeout,
                includeExcludeOrigins: false,
                requireCredentialReady: requireCredentialReady,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> SendConfigReadAsync(
        ConnectionContext context,
        string? cwd,
        TimeSpan timeout,
        bool includeExcludeOrigins,
        bool requireCredentialReady,
        CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, object?>();
        if (cwd is not null)
        {
            parameters["cwd"] = cwd;
        }

        parameters["includeLayers"] = false;

        if (includeExcludeOrigins)
        {
            parameters["excludeOrigins"] = true;
        }

        return requireCredentialReady
            ? await SendRequiredOperationAsync(context, "config/read", parameters, timeout, cancellationToken).ConfigureAwait(false)
            : await context.Connection.SendRequestAsync("config/read", parameters, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsExplicitExcludeOriginsRejection(JsonRpcRemoteException exception)
    {
        if (exception.Code != -32602)
        {
            return false;
        }

        if (ExplicitExcludeOriginsRejection.IsMatch(exception.Message))
        {
            return true;
        }

        return exception.ErrorData is JsonElement errorData
            && errorData.ValueKind == JsonValueKind.String
            && ExplicitExcludeOriginsRejection.IsMatch(errorData.GetString() ?? string.Empty);
    }
}
