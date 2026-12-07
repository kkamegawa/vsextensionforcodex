using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using StreamJsonRpc.Reflection;

namespace Codex.VisualStudio.Contracts;

/// <summary>Observes StreamJsonRpc messages while preserving the wrapped transport and formatter.</summary>
public sealed class EventDiagnosticsJsonRpcMessageHandler : IJsonRpcMessageHandler, IJsonRpcMessageBufferManager, IDisposable, IAsyncDisposable
{
    private readonly IJsonRpcMessageHandler inner;
    private readonly EventDiagnosticsRequestTracker tracker;
    private int disposed;

    public EventDiagnosticsJsonRpcMessageHandler(
        IJsonRpcMessageHandler inner,
        EventDiagnosticsWriter writer,
        string? correlationKey = null,
        string? localPeerRole = null)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(writer);
        tracker = writer.CreateRequestTracker(correlationKey, localPeerRole);
    }

    public static IJsonRpcMessageHandler CreateForStream(
        Stream stream,
        EventDiagnosticsWriter writer,
        string? correlationKey = null,
        string? localPeerRole = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(writer);
        var transport = new HeaderDelimitedMessageHandler(stream, new JsonMessageFormatter());
        return new EventDiagnosticsJsonRpcMessageHandler(transport, writer, correlationKey, localPeerRole);
    }

    public bool CanRead => inner.CanRead;

    public bool CanWrite => inner.CanWrite;

    public IJsonRpcMessageFormatter Formatter => inner.Formatter;

    public async ValueTask<JsonRpcMessage?> ReadAsync(CancellationToken cancellationToken)
    {
        JsonRpcMessage? message;
        try
        {
            message = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            SafeCompleteOutstanding("connection_closed", "read_failed");
            throw;
        }

        if (message is null)
        {
            SafeCompleteOutstanding("connection_closed", "peer_closed");
            return null;
        }

        ObserveRead(message);
        return message;
    }

    public async ValueTask WriteAsync(JsonRpcMessage jsonRpcMessage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jsonRpcMessage);
        EventDiagnosticsCorrelation? requestCorrelation = null;
        string? requestId = null;
        string? notificationMethod = null;
        string? responseId = null;
        bool responseIsError = false;

        if (jsonRpcMessage is JsonRpcRequest request)
        {
            requestId = EventDiagnosticsWriter.GetJsonRpcRequestId(request.RequestId);
            if (requestId is null)
            {
                notificationMethod = request.Method;
            }
            else
            {
                requestCorrelation = SafeBeginRequest(request.Method, requestId, "outbound", "request_write_started");
            }
        }
        else if (jsonRpcMessage is JsonRpcResult result)
        {
            responseId = EventDiagnosticsWriter.GetJsonRpcRequestId(result.RequestId);
        }
        else if (jsonRpcMessage is JsonRpcError error)
        {
            responseId = EventDiagnosticsWriter.GetJsonRpcRequestId(error.RequestId);
            responseIsError = true;
        }

        if (notificationMethod is not null)
        {
            SafeRecordNotification(notificationMethod, "outbound", "notification_write_started");
        }

        try
        {
            await inner.WriteAsync(jsonRpcMessage, cancellationToken).ConfigureAwait(false);
            SafeRecordStage(requestCorrelation, "request_sent", "outbound", "success");
            if (responseId is not null)
            {
                SafeCompleteResponse(responseId, "outbound", responseIsError, "response_sent");
            }

            if (notificationMethod is not null)
            {
                SafeRecordNotification(notificationMethod, "outbound", "notification_sent");
            }
        }
        catch (OperationCanceledException)
        {
            if (requestId is not null)
            {
                SafeCompleteRequest(requestId, "outbound", "request_write_cancelled", "cancelled");
            }

            if (responseId is not null)
            {
                SafeCompleteRequest(responseId, "inbound", "response_write_cancelled", "cancelled");
            }

            if (notificationMethod is not null)
            {
                SafeRecordNotification(notificationMethod, "outbound", "notification_write_cancelled");
            }

            throw;
        }
        catch
        {
            if (requestId is not null)
            {
                SafeCompleteRequest(requestId, "outbound", "request_write_failed", "send_failed");
            }

            if (responseId is not null)
            {
                SafeCompleteRequest(responseId, "inbound", "response_write_failed", "send_failed");
            }

            if (notificationMethod is not null)
            {
                SafeRecordNotification(notificationMethod, "outbound", "notification_write_failed");
            }

            throw;
        }
    }

    void IJsonRpcMessageBufferManager.DeserializationComplete(JsonRpcMessage message)
    {
        if (inner is IJsonRpcMessageBufferManager bufferManager)
        {
            bufferManager.DeserializationComplete(message);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        SafeCompleteOutstanding("connection_closed", "connection_disposed");
        if (inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        SafeCompleteOutstanding("connection_closed", "connection_disposed");
        if (inner is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void ObserveRead(JsonRpcMessage message)
    {
        try
        {
            switch (message)
            {
                case JsonRpcRequest request:
                {
                    string? requestId = EventDiagnosticsWriter.GetJsonRpcRequestId(request.RequestId);
                    if (requestId is null)
                    {
                        tracker.RecordNotification(request.Method ?? "rpc/invalid-method", "inbound", "notification_received");
                    }
                    else
                    {
                        tracker.BeginRequest(request.Method ?? "rpc/invalid-method", requestId, "inbound", "request_received");
                    }

                    break;
                }
                case JsonRpcResult result when EventDiagnosticsWriter.GetJsonRpcRequestId(result.RequestId) is string requestId:
                    tracker.CompleteResponse(requestId, "inbound", isError: false, "response_received");
                    break;
                case JsonRpcError error when EventDiagnosticsWriter.GetJsonRpcRequestId(error.RequestId) is string requestId:
                    tracker.CompleteResponse(requestId, "inbound", isError: true, "response_received");
                    break;
                default:
                    break;
            }
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }

    private EventDiagnosticsCorrelation? SafeBeginRequest(string? method, string requestId, string flow, string stage)
    {
        try
        {
            return tracker.BeginRequest(method ?? "rpc/invalid-method", requestId, flow, stage);
        }
        catch
        {
            return null;
        }
    }

    private void SafeRecordStage(EventDiagnosticsCorrelation? correlation, string stage, string direction, string outcome)
    {
        try
        {
            tracker.RecordStage(correlation, stage, direction, outcome);
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }

    private void SafeCompleteResponse(string requestId, string direction, bool isError, string stage)
    {
        try
        {
            tracker.CompleteResponse(requestId, direction, isError, stage);
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }

    private void SafeCompleteRequest(string requestId, string flow, string stage, string outcome)
    {
        try
        {
            tracker.CompleteRequest(requestId, flow, stage, outcome);
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }

    private void SafeRecordNotification(string method, string direction, string stage)
    {
        try
        {
            tracker.RecordNotification(method, direction, stage);
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }

    private void SafeCompleteOutstanding(string outcome, string stage)
    {
        try
        {
            tracker.CompleteOutstanding(outcome, stage);
        }
        catch
        {
            // The observer must never interrupt StreamJsonRpc message delivery.
        }
    }
}
