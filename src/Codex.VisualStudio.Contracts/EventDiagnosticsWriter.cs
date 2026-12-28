using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using StreamJsonRpc;

namespace Codex.VisualStudio.Contracts;

/// <summary>Counts a displayed conversation history page without retaining conversation content.</summary>
public readonly record struct HistoryListMetrics(string Scope, int FetchedCount, int FilteredCount, int DisplayedCount);

/// <summary>Writes opt-in, metadata-only Visual Studio event diagnostics to a local JSONL file.</summary>
public sealed class EventDiagnosticsWriter : IAsyncDisposable
{
    public const string EnvironmentVariableName = "CODEX_VS_DIAGNOSTICS";
    public const string CorrelationKeyEnvironmentVariableName = "CODEX_VS_DIAGNOSTICS_CORRELATION_KEY";

    private const long MaximumFileBytes = 5 * 1024 * 1024;
    private const int MaximumRotatedFiles = 3;
    private const int MaximumRetainedClosedSessions = 3;
    private const int QueueCapacity = 2048;
    private const string AppServerManifestResourceName = "Codex.VisualStudio.Contracts.app-server-contract.json";
    private static readonly string[] AllowedHistoryScopes = ["all", "currentSolution", "currentFolder", "repositoryWorktrees"];
    private static readonly ConcurrentDictionary<string, byte> RegisteredEventNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string component;
    private readonly string filePath;
    private readonly Func<string, string> redact;
    private readonly byte[] correlationKey;
    private readonly string[] exactFilters;
    private readonly string[] prefixFilters;
    private readonly bool captureAll;
    private readonly long maximumFileBytes;
    private readonly int maximumRotatedFiles;
    private readonly int maximumRetainedClosedSessions;
    private readonly Channel<EventRecord> queue;
    private readonly Task writerTask;
    private readonly object writeGate = new();
    private long droppedEvents;
    private int disposed;

    static EventDiagnosticsWriter()
    {
        RegisterEventNames(
        [
            "appserver/connection",
            "diagnostics/events-dropped",
            "mcpServer/environment",
            "rpc/invalid-method",
            "rpc/unknown",
            "thread/delete",
            "thread/list",
            "worker/connection",
            "$/cancelRequest",
            "$/progress",
        ]);

        RegisterWorkerMethods(typeof(ICodexWorkerClient));
        RegisterWorkerMethods(typeof(ICodexWorkerObserver));
        RegisterAppServerMethods();
    }

    /// <summary>Registers protocol method names that are safe to retain as diagnostic event names.</summary>
    public static void RegisterEventNames(IEnumerable<string> eventNames)
    {
        ArgumentNullException.ThrowIfNull(eventNames);
        try
        {
            foreach (string eventName in eventNames)
            {
                if (IsSafeEventName(eventName))
                {
                    RegisteredEventNames.TryAdd(eventName, 0);
                }
            }
        }
        catch
        {
            // An incomplete event registry must never affect RPC behavior.
        }
    }

    internal EventDiagnosticsWriter(
        string component,
        string[] exactFilters,
        string[] prefixFilters,
        bool captureAll,
        Func<string, string> redact,
        byte[] correlationKey,
        string? outputDirectory = null,
        int queueCapacity = QueueCapacity,
        long maximumFileBytes = MaximumFileBytes,
        int maximumRotatedFiles = MaximumRotatedFiles,
        int maximumRetainedClosedSessions = MaximumRetainedClosedSessions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentNullException.ThrowIfNull(exactFilters);
        ArgumentNullException.ThrowIfNull(prefixFilters);
        ArgumentNullException.ThrowIfNull(redact);
        ArgumentNullException.ThrowIfNull(correlationKey);
        if (!IsSafeComponent(component))
        {
            throw new ArgumentException("The diagnostics component name is invalid.", nameof(component));
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRotatedFiles);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumRetainedClosedSessions);

        this.component = component;
        this.exactFilters = exactFilters;
        this.prefixFilters = prefixFilters;
        this.captureAll = captureAll;
        this.maximumFileBytes = maximumFileBytes;
        this.maximumRotatedFiles = maximumRotatedFiles;
        this.maximumRetainedClosedSessions = maximumRetainedClosedSessions;
        this.redact = redact;
        this.correlationKey = correlationKey;
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        filePath = Path.Combine(
            outputDirectory ?? Path.Combine(Path.GetTempPath(), "Kkamegawa.CodexForVisualStudio"),
            $"events-{component}-{Environment.ProcessId}-{timestamp}.jsonl");
        queue = Channel.CreateBounded<EventRecord>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        writerTask = Task.Run(WriteLoopAsync, CancellationToken.None);
    }

    /// <summary>Creates a writer from the process environment, or returns null when capture is disabled.</summary>
    public static EventDiagnosticsWriter? CreateFromEnvironment(
        string component,
        Func<string, string> redact,
        string? correlationKey = null)
        => CreateFromEnvironment(component, redact, correlationKey, outputDirectory: null);

    internal static EventDiagnosticsWriter? CreateFromEnvironment(
        string component,
        Func<string, string> redact,
        string? correlationKey,
        string? outputDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentNullException.ThrowIfNull(redact);
        if (!IsSafeComponent(component))
        {
            throw new ArgumentException("The diagnostics component name is invalid.", nameof(component));
        }

        string? configuredValue = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (!TryParseFilters(configuredValue, out string[] exactFilters, out string[] prefixFilters, out bool captureAll))
        {
            return null;
        }

        try
        {
            byte[] decodedCorrelationKey = DecodeCorrelationKey(correlationKey) ?? RandomNumberGenerator.GetBytes(32);
            return new EventDiagnosticsWriter(component, exactFilters, prefixFilters, captureAll, redact, decodedCorrelationKey, outputDirectory);
        }
        catch
        {
            // Opt-in diagnostics must not prevent the Extension or Worker from starting.
            return null;
        }
    }

    /// <summary>Creates a request tracker for one RPC transport connection.</summary>
    public EventDiagnosticsRequestTracker CreateRequestTracker(string? correlationKey = null, string? localPeerRole = null)
    {
        if (localPeerRole is not null and not "extension" and not "worker")
        {
            throw new ArgumentException("The diagnostics peer role is invalid.", nameof(localPeerRole));
        }

        byte[]? decodedCorrelationKey = DecodeCorrelationKey(correlationKey);
        byte[] trackerCorrelationKey = decodedCorrelationKey
            ?? (localPeerRole is null ? RandomNumberGenerator.GetBytes(32) : this.correlationKey);
        return new(this, trackerCorrelationKey, localPeerRole);
    }

    /// <summary>Returns whether an event is selected by the current filter.</summary>
    public bool IsEnabled(string eventName)
    {
        string normalized = NormalizeEventName(eventName);
        if (captureAll)
        {
            return true;
        }

        return Matches(normalized)
            || (RegisteredEventNames.ContainsKey(eventName)
                && !string.Equals(normalized, eventName, StringComparison.Ordinal)
                && Matches(eventName));
    }

    /// <summary>Writes one event containing only validated metadata.</summary>
    public void Write(
        string eventName,
        string stage,
        string direction,
        long? correlationId = null,
        string? outcome = null,
        double? elapsedMilliseconds = null,
        HistoryListMetrics? history = null)
    {
        lock (writeGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            try
            {
                if (!IsEnabled(eventName))
                {
                    return;
                }

                string normalizedEventName = NormalizeEventName(eventName);
                var record = new EventRecord(
                    DateTimeOffset.UtcNow,
                    Environment.ProcessId,
                    component,
                    NormalizeToken(stage, "event"),
                    NormalizeToken(direction, "local"),
                    normalizedEventName,
                    correlationId,
                    NormalizeOutcome(outcome),
                    NormalizeElapsed(elapsedMilliseconds),
                    DroppedEventCount: 0,
                    History: NormalizeHistory(history, normalizedEventName));

                if (!queue.Writer.TryWrite(record))
                {
                    Interlocked.Increment(ref droppedEvents);
                }
            }
            catch
            {
                Interlocked.Increment(ref droppedEvents);
            }
        }
    }

    /// <summary>Flushes queued records. This is suitable for a process-exit callback.</summary>
    public void DisposeSynchronously(TimeSpan timeout)
    {
        try
        {
            DisposeAsync().AsTask().Wait(timeout);
        }
        catch
        {
            // Process shutdown must not be affected by a diagnostics writer failure.
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (writeGate)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            queue.Writer.TryComplete();
        }

        try
        {
            await writerTask.ConfigureAwait(false);
        }
        catch
        {
            // Diagnostics must never change the outcome of the operation being observed.
        }
    }

    internal static long CreateCorrelationId(byte[] correlationKey, string method, string requestId, string direction)
    {
        byte[] input = Encoding.UTF8.GetBytes($"{direction}\0{method}\0{requestId}");
        byte[] digest = HMACSHA256.HashData(correlationKey, input);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(digest) & long.MaxValue;
    }

    private static byte[]? DecodeCorrelationKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(value);
            return decoded.Length == 32 ? decoded : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static string NormalizeEventName(string? eventName)
    {
        if (string.IsNullOrEmpty(eventName) || eventName.Length > 160 || !IsSafeEventName(eventName))
        {
            return "rpc/invalid-method";
        }

        if (!RegisteredEventNames.ContainsKey(eventName))
        {
            return "rpc/unknown";
        }

        const string workerPrefix = "worker/";
        if (eventName.StartsWith(workerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string unprefixed = eventName[workerPrefix.Length..];
            if (RegisteredEventNames.ContainsKey(unprefixed))
            {
                return unprefixed;
            }
        }

        return eventName;
    }

    internal static string? GetJsonRpcRequestId(RequestId requestId)
    {
        if (requestId.String is string value)
        {
            return $"s:{value}";
        }

        return requestId.Number is long number ? $"n:{number}" : null;
    }

    private bool Matches(string eventName)
    {
        if (!IsSafeEventName(eventName))
        {
            return false;
        }

        return exactFilters.Any(filter => string.Equals(filter, eventName, StringComparison.OrdinalIgnoreCase))
            || prefixFilters.Any(prefix => eventName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseFilters(string? value, out string[] exact, out string[] prefixes, out bool all)
    {
        exact = [];
        prefixes = [];
        all = false;
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "0", StringComparison.Ordinal))
        {
            return false;
        }

        string[] values = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (values.Length == 1 && string.Equals(values[0], "1", StringComparison.Ordinal))
        {
            all = true;
            return true;
        }

        var exactValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string filter in values)
        {
            if (string.Equals(filter, "1", StringComparison.Ordinal))
            {
                all = true;
                continue;
            }

            if (filter.EndsWith('*'))
            {
                string prefix = filter[..^1];
                if (IsSafeEventName(prefix))
                {
                    prefixValues.Add(prefix);
                }

                continue;
            }

            if (IsSafeEventName(filter))
            {
                exactValues.Add(filter);
            }
        }

        exact = exactValues.ToArray();
        prefixes = prefixValues.ToArray();
        return all || exact.Length > 0 || prefixes.Length > 0;
    }

    private async Task WriteLoopAsync()
    {
        FileStream? stream = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            CleanupOldSessions();
        }
        catch
        {
            // Stale-log cleanup must not affect event capture.
        }

        try
        {
            await foreach (EventRecord record in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                long priorDropCount = Interlocked.Exchange(ref droppedEvents, 0);
                try
                {
                    stream ??= OpenCurrentFile();
                    EventRecord withDropCount = record with { DroppedEventCount = priorDropCount };
                    byte[] bytes = SerializeRecord(withDropCount);
                    if (stream.Length > 0 && stream.Length + bytes.Length > maximumFileBytes)
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        stream = null;
                        RotateFiles();
                        stream = OpenCurrentFile();
                    }

                    await stream.WriteAsync(bytes).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    Interlocked.Add(ref droppedEvents, priorDropCount + 1);
                    await CloseStreamAsync(stream).ConfigureAwait(false);
                    stream = null;
                }
            }

            long remainingDrops = Interlocked.Exchange(ref droppedEvents, 0);
            if (remainingDrops > 0)
            {
                try
                {
                    stream ??= OpenCurrentFile();
                    var summary = new EventRecord(
                        DateTimeOffset.UtcNow,
                        Environment.ProcessId,
                        component,
                        "shutdown",
                        "local",
                        "diagnostics/events-dropped",
                        null,
                        "dropped",
                        null,
                        remainingDrops);
                    byte[] bytes = SerializeRecord(summary);
                    if (stream.Length > 0 && stream.Length + bytes.Length > maximumFileBytes)
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        stream = null;
                        RotateFiles();
                        stream = OpenCurrentFile();
                    }

                    await stream.WriteAsync(bytes).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    // There is no later event on which to report a shutdown write failure.
                }
            }
        }
        catch
        {
            // Queue shutdown or enumeration must not escape into RPC code.
        }
        finally
        {
            await CloseStreamAsync(stream).ConfigureAwait(false);
        }
    }

    private byte[] SerializeRecord(EventRecord record)
    {
        string json = JsonSerializer.Serialize(record, SerializerOptions);
        string redacted = redact(json);
        return Encoding.UTF8.GetBytes(redacted + "\n");
    }

    private static async ValueTask CloseStreamAsync(FileStream? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort close during recovery and process shutdown.
        }
    }

    private FileStream OpenCurrentFile()
        => new(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private void RotateFiles()
    {
        for (int index = maximumRotatedFiles; index >= 1; index--)
        {
            string source = index == 1 ? filePath : $"{filePath}.{index - 1}";
            string destination = $"{filePath}.{index}";
            if (File.Exists(source))
            {
                File.Move(source, destination, overwrite: true);
            }
        }
    }

    private void CleanupOldSessions()
    {
        string directory = Path.GetDirectoryName(filePath)!;
        string filePrefix = $"events-{component}-";
        var sessions = new Dictionary<string, (int ProcessId, DateTime SessionStartTimeUtc, DateTime LastWriteTimeUtc)>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in Directory.EnumerateFiles(directory, $"{filePrefix}*.jsonl*"))
        {
            string fileName = Path.GetFileName(path);
            if (!fileName.StartsWith(filePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fileSuffix = fileName[filePrefix.Length..];
            int jsonlIndex = fileSuffix.IndexOf(".jsonl", StringComparison.OrdinalIgnoreCase);
            if (jsonlIndex <= 0)
            {
                continue;
            }

            string sessionName = fileSuffix[..jsonlIndex];
            int separatorIndex = sessionName.IndexOf('-');
            if (separatorIndex <= 0
                || !int.TryParse(sessionName[..separatorIndex], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int processId)
                || processId <= 0
                || !DateTime.TryParseExact(
                    sessionName[(separatorIndex + 1)..],
                    "yyyyMMdd'T'HHmmssfff'Z'",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out DateTime sessionStartTimeUtc))
            {
                continue;
            }

            string sessionPath = Path.Combine(directory, filePrefix + sessionName);
            DateTime lastWriteTimeUtc = File.GetLastWriteTimeUtc(path);
            if (!sessions.TryGetValue(sessionPath, out (int ProcessId, DateTime SessionStartTimeUtc, DateTime LastWriteTimeUtc) current)
                || lastWriteTimeUtc > current.LastWriteTimeUtc)
            {
                sessions[sessionPath] = (processId, sessionStartTimeUtc, lastWriteTimeUtc);
            }
        }

        var closedSessions = new List<(string Path, DateTime LastWriteTimeUtc)>();
        foreach ((string sessionPath, (int processId, DateTime sessionStartTimeUtc, DateTime lastWriteTimeUtc)) in sessions)
        {
            if (!IsProcessRunning(processId, sessionStartTimeUtc))
            {
                closedSessions.Add((sessionPath, lastWriteTimeUtc));
            }
        }

        foreach ((string sessionPath, _) in closedSessions.OrderByDescending(session => session.LastWriteTimeUtc).Skip(maximumRetainedClosedSessions))
        {
            foreach (string path in Directory.EnumerateFiles(directory, Path.GetFileName(sessionPath) + ".jsonl*"))
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // Preserve files that another process or the OS still holds open.
                }
            }
        }
    }

    private static bool IsProcessRunning(int processId, DateTime sessionStartTimeUtc)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime.ToUniversalTime() <= sessionStartTimeUtc.AddSeconds(2);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // If process state cannot be checked, preserve its logs.
            return true;
        }
    }

    private static bool IsSafeComponent(string component)
        => component.Length <= 32 && component.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static bool IsSafeEventName(string eventName)
        => eventName is not null && eventName.Length > 0 && eventName.Length <= 160
            && eventName.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '/' or '.' or '_' or '-' or '$');

    private static void RegisterWorkerMethods(Type contractType)
    {
        try
        {
            foreach (MethodInfo method in contractType.GetMethods())
            {
                foreach (CustomAttributeData attribute in method.GetCustomAttributesData())
                {
                    if (string.Equals(attribute.AttributeType.FullName, "StreamJsonRpc.JsonRpcMethodAttribute", StringComparison.Ordinal)
                        && attribute.ConstructorArguments.FirstOrDefault().Value is string eventName)
                    {
                        RegisterEventNames([eventName]);
                    }
                }
            }
        }
        catch
        {
            // An incomplete event registry must never affect RPC behavior.
        }
    }

    private static void RegisterAppServerMethods()
    {
        try
        {
            using Stream? stream = typeof(EventDiagnosticsWriter).Assembly.GetManifestResourceStream(AppServerManifestResourceName);
            if (stream is null)
            {
                return;
            }

            using JsonDocument manifest = JsonDocument.Parse(stream);
            if (manifest.RootElement.TryGetProperty("methodsByVersion", out JsonElement methodsByVersion))
            {
                RegisterMethodNames(methodsByVersion);
            }
        }
        catch
        {
            // An incomplete event registry must never affect RPC behavior.
        }
    }

    private static void RegisterMethodNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string eventName)
                {
                    RegisterEventNames([eventName]);
                }
                else
                {
                    RegisterMethodNames(item);
                }
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                RegisterMethodNames(property.Value);
            }
        }
    }

    private static string NormalizeToken(string? value, string fallback)
        => !string.IsNullOrEmpty(value) && value.Length <= 64
            && value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-')
                ? value
                : fallback;

    private static string? NormalizeOutcome(string? outcome)
        => outcome is "success" or "remote_error" or "cancelled" or "timeout" or "connection_closed" or "send_failed" or "failed" or "resolved" or "dropped" or "unknown"
            ? outcome
            : null;

    private static double? NormalizeElapsed(double? elapsedMilliseconds)
        => elapsedMilliseconds is >= 0 and <= 86_400_000
            ? Math.Round(elapsedMilliseconds.Value, 1, MidpointRounding.AwayFromZero)
            : null;

    private static HistoryListMetrics? NormalizeHistory(HistoryListMetrics? history, string eventName)
    {
        if (history is not { } metrics)
        {
            return null;
        }

        if (!string.Equals(eventName, "thread/list", StringComparison.Ordinal)
            || !AllowedHistoryScopes.Contains(metrics.Scope, StringComparer.Ordinal)
            || metrics.FetchedCount < 0
            || metrics.FilteredCount < 0
            || metrics.DisplayedCount < 0)
        {
            throw new ArgumentException("History list diagnostic metrics are invalid.", nameof(history));
        }

        return metrics;
    }

    private sealed record EventRecord(
        DateTimeOffset TimestampUtc,
        int ProcessId,
        string Component,
        string Stage,
        string Direction,
        string Event,
        long? CorrelationId,
        string? Outcome,
        double? ElapsedMilliseconds,
        long DroppedEventCount,
        HistoryListMetrics? History = null);
}

/// <summary>Correlates JSON-RPC request and response metadata without persisting wire IDs.</summary>
public sealed class EventDiagnosticsRequestTracker
{
    private const int MaximumPendingRequests = 4096;
    private readonly EventDiagnosticsWriter writer;
    private readonly object lifecycleGate = new();
    private readonly ConcurrentDictionary<string, PendingEvent> pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, PendingEvent> pendingByToken = new();
    private int trackedRequestCount;
    private int closed;
    private long nextRequestToken;
    private readonly byte[] correlationKey;
    private readonly string? localPeerRole;

    internal EventDiagnosticsRequestTracker(EventDiagnosticsWriter writer, byte[] correlationKey, string? localPeerRole = null)
    {
        this.writer = writer;
        this.correlationKey = correlationKey;
        this.localPeerRole = localPeerRole;
    }

    /// <summary>Begins tracking one request. The supplied ID is hashed and is never written to disk.</summary>
    public EventDiagnosticsCorrelation? BeginRequest(string method, string requestId, string flow, string stage)
    {
        lock (lifecycleGate)
        {
            bool capacityReserved = false;
            bool requestRegistered = false;
            string? key = null;
            long requestToken = 0;
            try
            {
                string eventName = method;
                if (Volatile.Read(ref closed) != 0
                    || !writer.IsEnabled(method)
                    || string.IsNullOrEmpty(requestId)
                    || requestId.Length > 514
                    || !TryReserveRequestSlot())
                {
                    return null;
                }

                capacityReserved = true;
                requestToken = Interlocked.Increment(ref nextRequestToken);
                long correlationId = EventDiagnosticsWriter.CreateCorrelationId(
                    correlationKey,
                    eventName,
                    requestId,
                    NormalizeCorrelationDirection(flow));
                long startedAt = Stopwatch.GetTimestamp();
                key = CreateKey(flow, requestId);
                var context = new PendingEvent(eventName, correlationId, startedAt, requestToken);
                if (!pending.TryAdd(key, context))
                {
                    ReleaseRequestSlot();
                    capacityReserved = false;
                    return null;
                }

                requestRegistered = true;
                if (!pendingByToken.TryAdd(requestToken, context))
                {
                    pending.TryRemove(key, out _);
                    ReleaseRequestSlot();
                    capacityReserved = false;
                    requestRegistered = false;
                    return null;
                }

                var correlation = new EventDiagnosticsCorrelation(eventName, correlationId, startedAt, requestToken);
                writer.Write(eventName, stage, flow, correlationId);
                return correlation;
            }
            catch
            {
                if (requestRegistered)
                {
                    if (key is not null && pending.TryRemove(key, out _))
                    {
                        pendingByToken.TryRemove(requestToken, out _);
                        ReleaseRequestSlot();
                    }
                }
                else if (capacityReserved)
                {
                    ReleaseRequestSlot();
                }

                return null;
            }
        }
    }

    /// <summary>Records another stage for a previously registered request.</summary>
    public void RecordStage(EventDiagnosticsCorrelation? correlation, string stage, string direction, string? outcome = null)
    {
        try
        {
            if (correlation is EventDiagnosticsCorrelation value
                && pendingByToken.TryGetValue(value.RequestToken, out PendingEvent? context))
            {
                lock (context.Gate)
                {
                    if (!context.IsCompleted)
                    {
                        writer.Write(
                            value.EventName,
                            stage,
                            direction,
                            value.CorrelationId,
                            outcome,
                            Stopwatch.GetElapsedTime(value.StartedAt).TotalMilliseconds);
                    }
                }
            }
        }
        catch
        {
            // Diagnostics must not affect the observed request.
        }
    }

    /// <summary>Completes the request associated with a response message.</summary>
    public void CompleteResponse(string requestId, string responseDirection, bool isError, string stage)
    {
        try
        {
            string requestFlow = string.Equals(responseDirection, "inbound", StringComparison.Ordinal)
                ? "outbound"
                : "inbound";
            if (pending.TryRemove(CreateKey(requestFlow, requestId), out PendingEvent? context))
            {
                CompleteContext(
                    context,
                    stage,
                    responseDirection,
                    isError ? "remote_error" : "success");
            }
        }
        catch
        {
            // Diagnostics must not affect the observed response.
        }
    }

    /// <summary>Completes a request when the local send, wait, or server handler ends without a response.</summary>
    public void CompleteRequest(string requestId, string flow, string stage, string outcome)
    {
        try
        {
            if (pending.TryRemove(CreateKey(flow, requestId), out PendingEvent? context))
            {
                CompleteContext(context, stage, flow, outcome);
            }
        }
        catch
        {
            // Diagnostics must not affect the observed request.
        }
    }

    /// <summary>Records a JSON-RPC notification without retaining its payload.</summary>
    public void RecordNotification(string method, string direction, string stage)
    {
        try
        {
            writer.Write(method, stage, direction);
        }
        catch
        {
            // Diagnostics must not affect the observed notification.
        }
    }

    /// <summary>Completes and clears outstanding requests when the connection closes.</summary>
    public void CompleteOutstanding(string outcome, string stage)
    {
        var outstanding = new List<PendingEvent>();
        lock (lifecycleGate)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
            {
                return;
            }

            foreach ((string key, PendingEvent context) in pending.ToArray())
            {
                if (pending.TryRemove(key, out _))
                {
                    outstanding.Add(context);
                }
            }
        }

        try
        {
            foreach (PendingEvent context in outstanding)
            {
                CompleteContext(context, stage, "local", outcome);
            }
        }
        catch
        {
            // Diagnostics must not affect connection shutdown.
        }
    }

    private void CompleteContext(PendingEvent context, string stage, string direction, string outcome)
    {
        lock (context.Gate)
        {
            if (context.IsCompleted)
            {
                return;
            }

            context.IsCompleted = true;
            pendingByToken.TryRemove(context.RequestToken, out _);
            ReleaseRequestSlot();
            writer.Write(
                context.EventName,
                stage,
                direction,
                context.CorrelationId,
                outcome,
                Stopwatch.GetElapsedTime(context.StartedAt).TotalMilliseconds);
        }
    }

    private string NormalizeCorrelationDirection(string flow)
    {
        if (localPeerRole is "extension" or "worker")
        {
            bool outbound = string.Equals(flow, "outbound", StringComparison.Ordinal);
            bool extensionToWorker = localPeerRole == "extension" ? outbound : !outbound;
            return extensionToWorker ? "extension-to-worker" : "worker-to-extension";
        }

        return flow;
    }

    private static string CreateKey(string flow, string requestId)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(requestId);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        return $"{flow}:{digest}";
    }

    private bool TryReserveRequestSlot()
    {
        while (true)
        {
            int current = Volatile.Read(ref trackedRequestCount);
            if (current >= MaximumPendingRequests)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref trackedRequestCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseRequestSlot()
        => Interlocked.Decrement(ref trackedRequestCount);

    private sealed class PendingEvent(string eventName, long correlationId, long startedAt, long requestToken)
    {
        public object Gate { get; } = new();

        public string EventName { get; } = eventName;

        public long CorrelationId { get; } = correlationId;

        public long StartedAt { get; } = startedAt;

        public long RequestToken { get; } = requestToken;

        public bool IsCompleted { get; set; }
    }
}

/// <summary>A local correlation token for diagnostics. It contains no JSON-RPC request ID.</summary>
public readonly record struct EventDiagnosticsCorrelation(string EventName, long CorrelationId, long StartedAt, long RequestToken);
