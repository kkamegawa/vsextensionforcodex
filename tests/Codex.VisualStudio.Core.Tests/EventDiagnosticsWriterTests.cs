using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
[DoNotParallelize]
public sealed class EventDiagnosticsWriterTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task CreateFromEnvironment_AppliesExactAndPrefixFiltersAndNormalizesWorkerNames()
    {
        string? previousValue = Environment.GetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName);
        string component = NewComponent("filter");
        string directory = NewOutputDirectory();
        try
        {
            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, "THREAD/DELETE,worker/thread/*");
            {
                await using EventDiagnosticsWriter writer = EventDiagnosticsWriter.CreateFromEnvironment(
                    component,
                    static value => value,
                    correlationKey: null,
                    outputDirectory: directory)
                    ?? throw new AssertFailedException("The valid event filter did not create a diagnostics writer.");

                Assert.IsTrue(writer.IsEnabled("thread/delete"), "Exact filters are case-insensitive.");
                Assert.IsTrue(writer.IsEnabled("worker/thread/archive"), "Worker wire names can match a worker prefix filter.");
                Assert.IsFalse(writer.IsEnabled("account/read"), "Events outside the configured filters are ignored.");

                writer.Write("worker/thread/delete", "request-sent", "outbound", correlationId: 17);
                writer.Write("account/read", "request-sent", "outbound");
            }

            EventRecordView[] records = ReadRecords(directory, component);
            Assert.AreEqual(1, records.Length);
            Assert.AreEqual("thread/delete", records[0].Event, "Worker method aliases are stored under the canonical App Server name.");
            Assert.AreEqual(17, records[0].CorrelationId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, previousValue);
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task CreateFromEnvironment_RecordsUnknownAndInvalidMethodNamesAndHonorsDisabledValues()
    {
        string? previousValue = Environment.GetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName);
        string component = NewComponent("names");
        string directory = NewOutputDirectory();
        try
        {
            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, "1");
            {
                await using EventDiagnosticsWriter writer = EventDiagnosticsWriter.CreateFromEnvironment(
                    component,
                    static value => value,
                    correlationKey: null,
                    outputDirectory: directory)
                    ?? throw new AssertFailedException("The all-events filter did not create a diagnostics writer.");

                writer.Write("made-up/method", "request-sent", "outbound");
                writer.Write("not a method", "request-sent", "outbound");
            }

            CollectionAssert.AreEquivalent(
                new[] { "rpc/unknown", "rpc/invalid-method" },
                ReadRecords(directory, component).Select(static record => record.Event).ToArray());

            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, null);
            Assert.IsNull(EventDiagnosticsWriter.CreateFromEnvironment(
                NewComponent("disabled"), static value => value, correlationKey: null, outputDirectory: directory));
            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, "0");
            Assert.IsNull(EventDiagnosticsWriter.CreateFromEnvironment(
                NewComponent("disabled"), static value => value, correlationKey: null, outputDirectory: directory));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EventDiagnosticsWriter.EnvironmentVariableName, previousValue);
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task RequestTrackers_CorrelateExtensionAndWorkerRequestsWithoutPersistingWireIds()
    {
        string directory = NewOutputDirectory();
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string extensionComponent = $"extension-{suffix}";
        string workerComponent = $"worker-{suffix}";
        const string requestId = "secret-wire-request-8291";
        byte[] sharedKey = Enumerable.Range(1, 32).Select(static value => (byte)value).ToArray();
        string sharedKeyText = Convert.ToBase64String(sharedKey);
        long sharedCorrelationId = 0;
        long unrelatedCorrelationId = 0;
        try
        {
            await using (EventDiagnosticsWriter extensionWriter = CreateWriter(
                extensionComponent,
                directory,
                exactFilters: ["thread/delete"]))
            await using (EventDiagnosticsWriter workerWriter = CreateWriter(
                workerComponent,
                directory,
                exactFilters: ["thread/delete"]))
            {
                EventDiagnosticsRequestTracker extensionTracker = extensionWriter.CreateRequestTracker(sharedKeyText, "extension");
                EventDiagnosticsRequestTracker workerTracker = workerWriter.CreateRequestTracker(sharedKeyText, "worker");
                EventDiagnosticsCorrelation? extensionRequest = extensionTracker.BeginRequest(
                    "worker/thread/delete", requestId, "outbound", "request-sent");
                EventDiagnosticsCorrelation? workerRequest = workerTracker.BeginRequest(
                    "worker/thread/delete", requestId, "inbound", "request-received");

                Assert.IsTrue(extensionRequest.HasValue);
                Assert.IsTrue(workerRequest.HasValue);
                Assert.AreEqual(extensionRequest.Value.CorrelationId, workerRequest.Value.CorrelationId);
                sharedCorrelationId = extensionRequest.Value.CorrelationId;

                string differentKey = Convert.ToBase64String(Enumerable.Range(33, 32).Select(static value => (byte)value).ToArray());
                EventDiagnosticsCorrelation? unrelatedRequest = workerWriter
                    .CreateRequestTracker(differentKey, "worker")
                    .BeginRequest("worker/thread/delete", requestId, "inbound", "request-received");
                Assert.IsTrue(unrelatedRequest.HasValue);
                Assert.AreNotEqual(extensionRequest.Value.CorrelationId, unrelatedRequest.Value.CorrelationId);
                unrelatedCorrelationId = unrelatedRequest.Value.CorrelationId;

                extensionTracker.CompleteResponse(requestId, "inbound", isError: false, "response-received");
                workerTracker.CompleteResponse(requestId, "outbound", isError: false, "response-sent");
            }

            string combinedLog = string.Join(Environment.NewLine,
                Directory.EnumerateFiles(directory, "*.jsonl*").Select(File.ReadAllText));
            Assert.IsFalse(combinedLog.Contains(requestId, StringComparison.Ordinal), "Raw JSON-RPC request IDs must never be written.");
            EventRecordView[] records = ReadRecords(directory, extensionComponent)
                .Concat(ReadRecords(directory, workerComponent))
                .ToArray();
            Assert.IsTrue(records.Length >= 4);
            Assert.IsTrue(records.All(static record => record.Event == "thread/delete"));
            Assert.IsTrue(records.Any(static record => record.Outcome == "success"));
            Assert.AreEqual(4, records.Count(record => record.CorrelationId == sharedCorrelationId),
                "The same request and shared key produce a matching correlation ID across Extension and Worker.");
            Assert.AreEqual(1, records.Count(record => record.CorrelationId == unrelatedCorrelationId));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task Write_WhenBoundedQueueIsFull_ReportsDroppedEventsOnTheNextRecord()
    {
        string directory = NewOutputDirectory();
        string component = NewComponent("queue");
        using var redactionStarted = new ManualResetEventSlim();
        using var releaseRedaction = new ManualResetEventSlim();
        int redactionCalls = 0;
        string Redact(string value)
        {
            if (Interlocked.Increment(ref redactionCalls) == 1)
            {
                redactionStarted.Set();
                if (!releaseRedaction.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release the blocked diagnostics writer.");
                }
            }

            return value;
        }

        EventDiagnosticsWriter writer = CreateWriter(component, directory, captureAll: true, redact: Redact, queueCapacity: 2);
        try
        {
            writer.Write("thread/delete", "active", "local");
            Assert.IsTrue(redactionStarted.Wait(TimeSpan.FromSeconds(10)), "The writer did not reach the blocked sink.");
            for (int index = 0; index < 5; index++)
            {
                writer.Write("thread/delete", "queued", "local");
            }

            releaseRedaction.Set();
            await writer.DisposeAsync();

            EventRecordView[] records = ReadRecords(directory, component);
            Assert.IsTrue(records.Any(static record => record.DroppedEventCount > 0),
                "A later event must report records rejected when the bounded queue was full.");
            Assert.AreEqual(3, records.Sum(static record => record.DroppedEventCount));
        }
        finally
        {
            releaseRedaction.Set();
            await writer.DisposeAsync();
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task Write_ThreadListPersistsValidatedHistoryCountsWithoutConversationContent()
    {
        string directory = NewOutputDirectory();
        string component = NewComponent("history");
        try
        {
            await using (EventDiagnosticsWriter writer = CreateWriter(component, directory, captureAll: true))
            {
                writer.Write("thread/list", "history_refresh_completed", "local",
                    elapsedMilliseconds: 12.3,
                    history: new HistoryListMetrics("currentSolution", 25, 3, 3));
                writer.Write("thread/list", "history_refresh_completed", "local",
                    history: new HistoryListMetrics("all", 4, 4, 4));
            }

            EventRecordView[] records = ReadRecords(directory, component);
            Assert.AreEqual(2, records.Length);
            HistoryMetricsView firstHistory = records[0].History
                ?? throw new AssertFailedException("The first thread-list event omitted its history metrics.");
            Assert.AreEqual("currentSolution", firstHistory.Scope);
            Assert.AreEqual(25, firstHistory.FetchedCount);
            Assert.AreEqual(3, firstHistory.FilteredCount);
            Assert.AreEqual(3, firstHistory.DisplayedCount);
            Assert.AreEqual(12.3, records[0].ElapsedMilliseconds);
            HistoryMetricsView secondHistory = records[1].History
                ?? throw new AssertFailedException("The second thread-list event omitted its history metrics.");
            Assert.AreEqual("all", secondHistory.Scope);
            Assert.AreEqual(4, secondHistory.FetchedCount);
            string json = File.ReadAllText(Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl").Single());
            using JsonDocument first = JsonDocument.Parse(json.Split('\n')[0]);
            JsonElement history = first.RootElement.GetProperty("history");
            CollectionAssert.AreEquivalent(new[] { "scope", "fetchedCount", "filteredCount", "displayedCount" },
                history.EnumerateObject().Select(property => property.Name).ToArray());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task Write_RejectsHistoryMetricsForOtherEventsAndInvalidValues()
    {
        string directory = NewOutputDirectory();
        string component = NewComponent("history-invalid");
        try
        {
            await using (EventDiagnosticsWriter writer = CreateWriter(component, directory, captureAll: true))
            {
                writer.Write("thread/list", "refresh", "local",
                    history: new HistoryListMetrics("all", -1, 2, 2));
                writer.Write("thread/list", "refresh", "local",
                    history: new HistoryListMetrics("C:\\private\\solution.sln", 2, 2, 2));
                writer.Write("thread/delete", "delete", "local",
                    history: new HistoryListMetrics("all", 2, 2, 2));
            }

            EventRecordView[] records = ReadRecords(directory, component);
            EventRecordView dropped = records.Single(static record => record.Event == "diagnostics/events-dropped");
            Assert.AreEqual(3, dropped.DroppedEventCount);
            string json = File.ReadAllText(Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl").Single());
            Assert.IsFalse(json.Contains("private", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(json.Contains("solution.sln", StringComparison.OrdinalIgnoreCase));
            using JsonDocument summary = JsonDocument.Parse(json);
            Assert.IsFalse(summary.RootElement.TryGetProperty("history", out _));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task Write_WhenFileLimitIsReached_RotatesAndRetainsOnlyConfiguredBackups()
    {
        string directory = NewOutputDirectory();
        string component = NewComponent("rotate");
        int serializedRecordCount = 0;
        try
        {
            await using (EventDiagnosticsWriter writer = CreateWriter(
                component,
                directory,
                captureAll: true,
                redact: value =>
                {
                    Interlocked.Increment(ref serializedRecordCount);
                    return value;
                },
                queueCapacity: 8,
                maximumFileBytes: 1,
                maximumRotatedFiles: 2))
            {
                for (int index = 0; index < 5; index++)
                {
                    writer.Write("thread/delete", $"event-{index}", "local");
                }
            }

            string activeFile = Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl")
                .Single();
            string[] rotatedFiles = Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl*").ToArray();
            Assert.AreEqual(3, rotatedFiles.Length,
                $"Serialized {serializedRecordCount} records; files: {string.Join(", ", rotatedFiles.Select(static path => $"{Path.GetFileName(path)} ({new FileInfo(path).Length} bytes)"))}");
            Assert.AreEqual("event-4", ReadSingleRecord(activeFile).Stage);
            Assert.AreEqual("event-3", ReadSingleRecord(activeFile + ".1").Stage);
            Assert.AreEqual("event-2", ReadSingleRecord(activeFile + ".2").Stage);
            Assert.IsFalse(File.Exists(activeFile + ".3"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public void CreateWriter_RejectsZeroRotationBackupCount()
    {
        string directory = NewOutputDirectory();
        try
        {
            ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new EventDiagnosticsWriter(
                NewComponent("invalid-rotation"),
                [],
                [],
                captureAll: true,
                redact: static value => value,
                correlationKey: new byte[32],
                outputDirectory: directory,
                maximumFileBytes: 1,
                maximumRotatedFiles: 0));

            Assert.AreEqual("maximumRotatedFiles", exception.ParamName);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [TestMethod]
    public async Task CreateWriter_RetainsNewestClosedSessionsAndPreservesRunningProcessLogs()
    {
        string directory = NewOutputDirectory();
        string component = NewComponent("retain");
        DateTime baseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string[] closedFiles = new string[3];
        try
        {
            Directory.CreateDirectory(directory);
            for (int index = 0; index < closedFiles.Length; index++)
            {
                int processId = int.MaxValue - index;
                DateTime sessionStart = baseTime.AddMinutes(index);
                closedFiles[index] = CreateSessionFile(directory, component, processId, sessionStart);
                File.WriteAllText(closedFiles[index], "closed session");
                File.SetLastWriteTimeUtc(closedFiles[index], baseTime.AddDays(1).AddMinutes(index));
            }

            using Process currentProcess = Process.GetCurrentProcess();
            string runningSession = CreateSessionFile(
                directory,
                component,
                currentProcess.Id,
                currentProcess.StartTime.ToUniversalTime());
            File.WriteAllText(runningSession, "running session");

            await using (EventDiagnosticsWriter writer = CreateWriter(
                component,
                directory,
                captureAll: true,
                maximumRetainedClosedSessions: 2))
            {
                writer.Write("thread/delete", "cleanup-check", "local");
            }

            Assert.IsFalse(File.Exists(closedFiles[0]), "The oldest closed session should be removed past the retention limit.");
            Assert.IsTrue(File.Exists(closedFiles[1]));
            Assert.IsTrue(File.Exists(closedFiles[2]));
            Assert.IsTrue(File.Exists(runningSession), "Logs owned by the running process must be preserved.");
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static EventDiagnosticsWriter CreateWriter(
        string component,
        string outputDirectory,
        string[]? exactFilters = null,
        string[]? prefixFilters = null,
        bool captureAll = false,
        Func<string, string>? redact = null,
        int queueCapacity = 16,
        long maximumFileBytes = 5 * 1024 * 1024,
        int maximumRotatedFiles = 3,
        int maximumRetainedClosedSessions = 3)
    {
        Directory.CreateDirectory(outputDirectory);
        return new EventDiagnosticsWriter(
            component,
            exactFilters ?? [],
            prefixFilters ?? [],
            captureAll,
            redact ?? (static value => value),
            new byte[32],
            outputDirectory,
            queueCapacity,
            maximumFileBytes,
            maximumRotatedFiles,
            maximumRetainedClosedSessions);
    }

    private static EventRecordView[] ReadRecords(string directory, string component)
        => Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl*")
            .SelectMany(File.ReadLines)
            .Select(static line => JsonSerializer.Deserialize<EventRecordView>(line, JsonOptions)
                ?? throw new InvalidDataException("A diagnostics event was not valid JSON."))
            .ToArray();

    private static EventRecordView ReadSingleRecord(string path)
        => JsonSerializer.Deserialize<EventRecordView>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("A diagnostics event was not valid JSON.");

    private static string CreateSessionFile(string directory, string component, int processId, DateTime sessionStartUtc)
        => Path.Combine(
            directory,
            $"events-{component}-{processId}-{sessionStartUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)}.jsonl");

    private static string NewOutputDirectory()
        => Path.Combine(AppContext.BaseDirectory, "CodexForVisualStudio.EventDiagnosticsTests", Guid.NewGuid().ToString("N"));

    private static string NewComponent(string prefix)
        => $"{prefix}-{Guid.NewGuid().ToString("N")[..12]}";

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class EventRecordView
    {
        public EventRecordView()
        {
        }

        [JsonPropertyName("event")]
        public string Event { get; init; } = string.Empty;

        [JsonPropertyName("stage")]
        public string Stage { get; init; } = string.Empty;

        [JsonPropertyName("correlationId")]
        public long? CorrelationId { get; init; }

        [JsonPropertyName("droppedEventCount")]
        public long DroppedEventCount { get; init; }

        [JsonPropertyName("outcome")]
        public string? Outcome { get; init; }

        [JsonPropertyName("elapsedMilliseconds")]
        public double? ElapsedMilliseconds { get; init; }

        [JsonPropertyName("history")]
        public HistoryMetricsView? History { get; init; }
    }

    private sealed class HistoryMetricsView
    {
        [JsonPropertyName("scope")]
        public string Scope { get; init; } = string.Empty;

        [JsonPropertyName("fetchedCount")]
        public int FetchedCount { get; init; }

        [JsonPropertyName("filteredCount")]
        public int FilteredCount { get; init; }

        [JsonPropertyName("displayedCount")]
        public int DisplayedCount { get; init; }
    }
}
