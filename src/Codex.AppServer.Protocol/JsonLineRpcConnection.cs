using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Codex.VisualStudio.Contracts;

namespace Codex.AppServer.Protocol;

public sealed class JsonLineRpcConnection : IJsonRpcConnection
{
    private static readonly string[] HttpStatusMarkers =
    [
        "HTTP status client error",
        "HTTP status server error",
        "HTTP status code",
        "HTTP status",
        "HTTP error",
        "HTTP",
    ];

    public const int DefaultMaxLineBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly int maxLineBytes;
    private readonly Channel<string> parseQueue;
    private readonly Channel<JsonRpcMessage> inbound;
    private readonly Channel<OutgoingMessage> writeQueue;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly JsonRpcServerRequestDispatcher dispatcher;
    private readonly Codex.VisualStudio.Contracts.EventDiagnosticsRequestTracker? eventDiagnostics;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<Task> pumps = new();
    private long nextId;
    private int malformedCount;
    private int started;
    private int closed;

    public JsonLineRpcConnection(
        Stream input,
        Stream output,
        int maxLineBytes = DefaultMaxLineBytes,
        Codex.VisualStudio.Contracts.EventDiagnosticsWriter? eventDiagnostics = null)
    {
        reader = new StreamReader(input, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        writer = new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        this.maxLineBytes = maxLineBytes;
        this.eventDiagnostics = eventDiagnostics?.CreateRequestTracker();
        dispatcher = new JsonRpcServerRequestDispatcher(EnqueueAsync, this.eventDiagnostics);
        parseQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        inbound = Channel.CreateBounded<JsonRpcMessage>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        writeQueue = Channel.CreateBounded<OutgoingMessage>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public event Func<JsonRpcMessage, CancellationToken, Task>? NotificationReceived;

    public event Func<JsonRpcMessage, CancellationToken, Task<JsonElement>>? RequestReceived;

    public event EventHandler<Exception?>? Closed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        pumps.Add(Task.Run(() => RunPumpAsync(ReadPumpAsync, lifetime.Token), CancellationToken.None));
        pumps.Add(Task.Run(() => RunPumpAsync(ParsePumpAsync, lifetime.Token), CancellationToken.None));
        pumps.Add(Task.Run(() => RunPumpAsync(NotificationPumpAsync, lifetime.Token), CancellationToken.None));
        pumps.Add(Task.Run(() => RunPumpAsync(WritePumpAsync, lifetime.Token), CancellationToken.None));
        return Task.CompletedTask;
    }

    public async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        long wireId = Interlocked.Increment(ref nextId);
        string id = JsonRpcRequestId.GetNumberKey(wireId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException($"Duplicate JSON-RPC request id '{id}'.");
        }

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token, lifetime.Token);
        using CancellationTokenRegistration registration = linked.Token.Register(
            static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(),
            completion);
        EventDiagnosticsCorrelation? diagnosticCorrelation = eventDiagnostics?.BeginRequest(method, id, "outbound", "request_queued");

        try
        {
            await EnqueueAsync(
                new { method, @params = parameters, id = wireId },
                new OutgoingMessageMetadata(diagnosticCorrelation, null),
                linked.Token)
                .ConfigureAwait(false);
            return await completion.Task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            bool timedOut = exception is OperationCanceledException
                && timeoutSource.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested
                && !lifetime.IsCancellationRequested;
            eventDiagnostics?.CompleteRequest(id, "outbound", "request_failed", GetDiagnosticOutcome(exception, timedOut));
            throw;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public async Task<JsonElement> SendCorrelatedRequestAsync(
        string method, object? parameters, string requestId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        JsonRpcCorrelatedRequestPolicy.Validate(method, parameters, requestId);
        string key = JsonRpcRequestId.GetStringKey(requestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(key, completion))
        {
            throw new InvalidOperationException($"Duplicate JSON-RPC request id '{requestId}'.");
        }

        CancellationTokenSource? timeoutSource = null;
        try
        {
            timeoutSource = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token, lifetime.Token);
            using CancellationTokenRegistration registration = linked.Token.Register(
                static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(), completion);
            EventDiagnosticsCorrelation? diagnosticCorrelation = eventDiagnostics?.BeginRequest(method, key, "outbound", "request_queued");
            await EnqueueAsync(
                new { method, @params = parameters, id = requestId },
                new OutgoingMessageMetadata(diagnosticCorrelation, null),
                linked.Token).ConfigureAwait(false);
            return await completion.Task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            bool timedOut = exception is OperationCanceledException
                && timeoutSource?.IsCancellationRequested == true
                && !cancellationToken.IsCancellationRequested
                && !lifetime.IsCancellationRequested;
            eventDiagnostics?.CompleteRequest(key, "outbound", "request_failed", GetDiagnosticOutcome(exception, timedOut));
            throw;
        }
        finally
        {
            timeoutSource?.Dispose();
            pending.TryRemove(key, out _);
        }
    }

    public Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        return EnqueueAsync(
            new { method, @params = parameters },
            new OutgoingMessageMetadata(null, method),
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        Close(null);
        try
        {
            await Task.WhenAll(pumps).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (Volatile.Read(ref closed) != 0)
        {
            // Disposal is best-effort after a process crash or externally closed stdio stream.
        }

        try
        {
            reader.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            writer.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        lifetime.Dispose();
    }

    private Task EnqueueAsync(object value, CancellationToken cancellationToken)
        => EnqueueAsync(value, metadata: null, cancellationToken);

    private async Task EnqueueAsync(
        object value,
        OutgoingMessageMetadata? metadata,
        CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(value, SerializerOptions);
        await writeQueue.Writer.WriteAsync(new OutgoingMessage(json, metadata), cancellationToken).ConfigureAwait(false);
    }

    // A pump that stops unexpectedly would leave the others blocked on full queues and callers
    // waiting for their timeouts. Close instead so pending requests fail and Closed is raised.
    private async Task RunPumpAsync(Func<CancellationToken, Task> pump, CancellationToken cancellationToken)
    {
        try
        {
            await pump(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Close is idempotent, so a pump failing because another path already closed is harmless.
            Close(ex);
        }
    }

    private async Task ReadPumpAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (Encoding.UTF8.GetByteCount(line) > maxLineBytes)
                {
                    if (++malformedCount >= 3)
                    {
                        throw new InvalidDataException("The app-server emitted three invalid or oversized JSONL messages.");
                    }

                    continue;
                }

                await parseQueue.Writer.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            parseQueue.Writer.TryComplete(failure);
            Close(failure);
        }
    }

    private async Task ParsePumpAsync(CancellationToken cancellationToken)
    {
        await foreach (string line in parseQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            JsonRpcMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<JsonRpcMessage>(line, SerializerOptions);
                malformedCount = 0;
            }
            catch (JsonException)
            {
                if (++malformedCount >= 3)
                {
                    Close(new InvalidDataException("The app-server emitted three malformed JSONL messages."));
                    return;
                }

                continue;
            }

            if (message is null)
            {
                continue;
            }

            if (message.IsResponse)
            {
                if (message.GetIdKey() is string requestId)
                {
                    eventDiagnostics?.CompleteResponse(requestId, "inbound", message.Error is not null, "response_received");
                }

                JsonRpcServerRequestDispatcher.ResolveResponse(pending, message);
            }
            else if (message.IsRequest || message.IsNotification)
            {
                if (message.IsNotification && message.Method is string notificationMethod)
                {
                    eventDiagnostics?.RecordNotification(
                        notificationMethod,
                        "inbound",
                        GetNotificationDiagnosticStage(message));
                }

                await inbound.Writer.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Deliver notifications and start server requests in wire order. Responses are resolved by
    // ParsePumpAsync so a notification handler may await a client request without blocking its reply.
    private async Task NotificationPumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (JsonRpcMessage message in inbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (message.IsRequest)
                {
                    dispatcher.Start(message, RequestReceived, cancellationToken);
                    continue;
                }

                if (string.Equals(message.Method, "serverRequest/resolved", StringComparison.Ordinal))
                {
                    dispatcher.ResolveServerRequest(message.Params ?? default);
                }

                Func<JsonRpcMessage, CancellationToken, Task>? handler = NotificationReceived;
                if (handler is null)
                {
                    continue;
                }

                try
                {
                    await InvokeNotificationHandlersAsync(handler, message, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    internal static string GetNotificationDiagnosticStage(JsonRpcMessage message)
    {
        if (message.Params is not JsonElement parameters || parameters.ValueKind != JsonValueKind.Object)
        {
            return "notification_received";
        }

        return message.Method switch
        {
            "mcpServer/startupStatus/updated" => GetMcpStartupDiagnosticStage(parameters),
            "mcpServer/oauthLogin/completed" => GetMcpOAuthDiagnosticStage(parameters),
            _ => "notification_received",
        };
    }

    private static string GetMcpStartupDiagnosticStage(JsonElement parameters)
    {
        string? status = GetStringProperty(parameters, "status");
        return status switch
        {
            "starting" => "startup_starting",
            "ready" => "startup_ready",
            "cancelled" => "startup_cancelled",
            "failed" => GetMcpStartupFailureDiagnosticStage(parameters),
            _ => "notification_received",
        };
    }

    private static string GetMcpStartupFailureDiagnosticStage(JsonElement parameters)
    {
        if (string.Equals(GetStringProperty(parameters, "failureReason"), "reauthenticationRequired", StringComparison.Ordinal))
        {
            return "startup_reauthentication_required";
        }

        string? error = GetStringProperty(parameters, "error");
        return TryGetHttpStatusCode(error, out int statusCode)
            ? $"startup_http_{statusCode}"
            : "startup_failed";
    }

    private static string GetMcpOAuthDiagnosticStage(JsonElement parameters)
    {
        if (parameters.TryGetProperty("success", out JsonElement success) && success.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return success.GetBoolean() ? "oauth_login_succeeded" : "oauth_login_failed";
        }

        return "notification_received";
    }

    private static string? GetStringProperty(JsonElement value, string propertyName)
        => value.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetHttpStatusCode(string? error, out int statusCode)
    {
        statusCode = 0;
        if (string.IsNullOrEmpty(error) || error.Length > 8192)
        {
            return false;
        }

        ReadOnlySpan<char> errorText = error.AsSpan();
        foreach (string marker in HttpStatusMarkers)
        {
            for (int index = 0; index <= errorText.Length - marker.Length; index++)
            {
                if (index > 0 && (char.IsAsciiLetterOrDigit(errorText[index - 1]) || errorText[index - 1] == '_'))
                {
                    continue;
                }

                if (!errorText[index..].StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int codeStart = index + marker.Length;
                if (marker == "HTTP" && codeStart < errorText.Length && errorText[codeStart] == '/')
                {
                    while (codeStart < errorText.Length && !char.IsWhiteSpace(errorText[codeStart]))
                    {
                        codeStart++;
                    }
                }

                while (codeStart < errorText.Length
                    && (char.IsWhiteSpace(errorText[codeStart]) || errorText[codeStart] is ':' or '=' or '('))
                {
                    codeStart++;
                }

                if (codeStart + 3 > errorText.Length
                    || !char.IsAsciiDigit(errorText[codeStart])
                    || !char.IsAsciiDigit(errorText[codeStart + 1])
                    || !char.IsAsciiDigit(errorText[codeStart + 2])
                    || (codeStart + 3 < errorText.Length
                        && (char.IsAsciiLetterOrDigit(errorText[codeStart + 3])
                            || errorText[codeStart + 3] == '_'
                            || (errorText[codeStart + 3] == '.'
                                && codeStart + 4 < errorText.Length
                                && char.IsAsciiDigit(errorText[codeStart + 4])))))
                {
                    continue;
                }

                int candidate = (errorText[codeStart] - '0') * 100
                    + (errorText[codeStart + 1] - '0') * 10
                    + errorText[codeStart + 2] - '0';
                if (candidate is < 100 or > 599)
                {
                    continue;
                }

                statusCode = candidate;
                return true;
            }
        }

        return false;
    }

    private static async Task InvokeNotificationHandlersAsync(
        Func<JsonRpcMessage, CancellationToken, Task> handlers,
        JsonRpcMessage message,
        CancellationToken cancellationToken)
    {
        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            if (subscriber is not Func<JsonRpcMessage, CancellationToken, Task> handler)
            {
                continue;
            }

            try
            {
                await handler(message, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One failing observer must not stop delivery to later observers or notifications.
                _ = ex;
            }
        }
    }

    private async Task WritePumpAsync(CancellationToken cancellationToken)
    {
        await foreach (OutgoingMessage outgoing in writeQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteLineAsync(outgoing.Json.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (outgoing.Metadata?.Correlation is EventDiagnosticsCorrelation correlation)
            {
                eventDiagnostics?.RecordStage(correlation, "request_sent", "outbound", "success");
            }

            if (outgoing.Metadata?.NotificationMethod is string method)
            {
                eventDiagnostics?.RecordNotification(method, "outbound", "notification_sent");
            }
        }
    }

    private void Close(Exception? exception)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        // Fail outstanding requests before canceling the lifetime so callers observe a connection
        // loss rather than a cancellation they did not request.
        var closedException = new JsonRpcConnectionClosedException(exception?.Message ?? "The app-server connection closed.");
        foreach (TaskCompletionSource<JsonElement> completion in pending.Values)
        {
            completion.TrySetException(closedException);
        }

        pending.Clear();
        eventDiagnostics?.CompleteOutstanding("connection_closed", "connection_closed");
        lifetime.Cancel();
        inbound.Writer.TryComplete(exception);
        writeQueue.Writer.TryComplete(exception);
        Closed?.Invoke(this, exception);
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref closed) != 0)
        {
            throw new JsonRpcConnectionClosedException("The app-server connection is closed.");
        }
    }

    private static string GetDiagnosticOutcome(Exception exception, bool timedOut)
        => timedOut
            ? "timeout"
            : exception switch
        {
            OperationCanceledException => "cancelled",
            JsonRpcConnectionClosedException => "connection_closed",
            JsonRpcRemoteException => "remote_error",
            _ => "failed",
        };

    private sealed record OutgoingMessage(string Json, OutgoingMessageMetadata? Metadata);

    private sealed record OutgoingMessageMetadata(
        EventDiagnosticsCorrelation? Correlation,
        string? NotificationMethod);
}

