using System.IO.Pipelines;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class WebSocketJsonRpcConnectionTests
{
    [TestMethod]
    public async Task Notifications_AreDeliveredOneAtATimeInWireOrder()
    {
        await using var harness = new SocketHarness();
        const int count = 40;
        var received = new List<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        bool overlapped = false;
        harness.Connection.NotificationReceived += async (message, cancellationToken) =>
        {
            if (Interlocked.Increment(ref active) > 1)
            {
                overlapped = true;
            }

            int index = message.Params!.Value.GetProperty("index").GetInt32();
            // Uneven handler latency would reorder concurrently dispatched notifications.
            await Task.Delay(index % 3 == 0 ? 5 : 0, cancellationToken);
            received.Add(index);
            Interlocked.Decrement(ref active);
            if (received.Count == count)
            {
                done.TrySetResult();
            }
        };
        await harness.Connection.StartAsync(CancellationToken.None);

        for (int i = 0; i < count; i++)
        {
            await harness.SendServerTextAsync($"{{\"method\":\"item/agentMessage/delta\",\"params\":{{\"index\":{i}}}}}");
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(overlapped);
        CollectionAssert.AreEqual(Enumerable.Range(0, count).ToList(), received);
    }

    [TestMethod]
    public async Task McpDiagnosticsClassifyWebSocketNotificationsWithoutPersistingTheirPayload()
    {
        string directory = Path.Combine(Path.GetTempPath(), "CodexForVisualStudio.WebSocketDiagnostics", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string component = $"ws-{Guid.NewGuid():N}"[..15];

        await using (var diagnostics = new EventDiagnosticsWriter(
            component,
            [],
            [],
            captureAll: true,
            static value => value,
            new byte[32],
            directory))
        {
            await using var harness = new SocketHarness(eventDiagnostics: diagnostics);
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int notificationCount = 0;
            harness.Connection.NotificationReceived += (_, _) =>
            {
                if (Interlocked.Increment(ref notificationCount) == 3)
                {
                    received.TrySetResult();
                }

                return Task.CompletedTask;
            };
            await harness.Connection.StartAsync(CancellationToken.None);
            await harness.SendServerTextAsync(
                """{"method":"mcpServer/startupStatus/updated","params":{"name":"private-server","status":"starting"}}""");
            await harness.SendServerTextAsync(
                """{"method":"mcpServer/startupStatus/updated","params":{"name":"private-server","status":"failed","error":"HTTP status code 401 from https://mcp.example.invalid/secret"}}""");
            await harness.SendServerTextAsync(
                """{"method":"mcpServer/oauthLogin/completed","params":{"name":"private-server","success":false}}""");

            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        try
        {
            string[] records = Directory.EnumerateFiles(directory, $"events-{component}-*.jsonl*")
                .SelectMany(File.ReadLines)
                .ToArray();
            var stages = new List<string>();
            foreach (string record in records)
            {
                using JsonDocument document = JsonDocument.Parse(record);
                stages.Add(document.RootElement.GetProperty("stage").GetString() ?? string.Empty);
            }

            CollectionAssert.AreEquivalent(
                new[] { "startup_starting", "startup_http_401", "oauth_login_failed" },
                stages);
            string serializedRecords = string.Join('\n', records);
            Assert.IsFalse(serializedRecords.Contains("private-server", StringComparison.Ordinal));
            Assert.IsFalse(serializedRecords.Contains("https://mcp.example.invalid/secret", StringComparison.Ordinal));
            Assert.IsFalse(serializedRecords.Contains("HTTP status code 401", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task NotificationHandlers_AreAwaitedInOrderAndFailureDoesNotStopLaterObservers()
    {
        await using var harness = new SocketHarness();
        var events = new ConcurrentQueue<string>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedNotificationSecondHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextNotificationSecondHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.NotificationReceived += async (message, cancellationToken) =>
        {
            if (message.Method == "test/failure")
            {
                events.Enqueue("first-start");
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
                events.Enqueue("first-end");
                throw new InvalidOperationException("observer failure");
            }

            events.Enqueue("first-next");
        };
        harness.Connection.NotificationReceived += (message, _) =>
        {
            events.Enqueue(string.Concat("second-", message.Method));
            if (message.Method == "test/failure")
            {
                failedNotificationSecondHandled.TrySetResult();
            }
            else if (message.Method == "test/next")
            {
                nextNotificationSecondHandled.TrySetResult();
            }

            return Task.CompletedTask;
        };
        await harness.Connection.StartAsync(CancellationToken.None);

        await harness.SendServerTextAsync("""{"method":"test/failure","params":{}}""");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(new[] { "first-start" }, events.ToArray());
        releaseFirst.TrySetResult();
        await failedNotificationSecondHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.SendServerTextAsync("""{"method":"test/next","params":{}}""");
        await nextNotificationSecondHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(
            new[] { "first-start", "first-end", "second-test/failure", "first-next", "second-test/next" },
            events.ToArray());
    }

    [TestMethod]
    public async Task ServerRequest_StartsOnlyAfterEarlierNotificationsWereHandled()
    {
        await using var harness = new SocketHarness();
        var notificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool notificationHandled = false;
        bool requestSawNotification = false;
        harness.Connection.NotificationReceived += async (_, cancellationToken) =>
        {
            notificationStarted.TrySetResult();
            await releaseNotification.Task.WaitAsync(cancellationToken);
            Volatile.Write(ref notificationHandled, true);
        };
        harness.Connection.RequestReceived += (_, _) =>
        {
            requestSawNotification = Volatile.Read(ref notificationHandled);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { decision = "accept" }));
        };
        await harness.Connection.StartAsync(CancellationToken.None);

        // An approval for an item must not be handled before the item/started that precedes it.
        await harness.SendServerTextAsync("""{"method":"item/started","params":{}}""");
        await notificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.SendServerTextAsync("""{"id":3,"method":"item/commandExecution/requestApproval","params":{}}""");
        await Task.Delay(50);
        releaseNotification.TrySetResult();

        using JsonDocument response = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(3, response.RootElement.GetProperty("id").GetInt64());
        Assert.IsTrue(requestSawNotification);
    }

    [TestMethod]
    public async Task Response_ResolvesWhileNotificationHandlerAwaitsIt()
    {
        await using var harness = new SocketHarness();
        var handlerResult = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.NotificationReceived += async (_, cancellationToken) =>
        {
            JsonElement result = await harness.Connection.SendRequestAsync(
                "account/read",
                new { refreshToken = false },
                TimeSpan.FromSeconds(5),
                cancellationToken);
            handlerResult.TrySetResult(result);
        };
        await harness.Connection.StartAsync(CancellationToken.None);

        await harness.SendServerTextAsync("""{"method":"account/updated","params":{}}""");
        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual("account/read", request.RootElement.GetProperty("method").GetString());
        long id = request.RootElement.GetProperty("id").GetInt64();
        await harness.SendServerTextAsync($"{{\"id\":{id},\"result\":{{\"account\":null}}}}");

        JsonElement result = await handlerResult.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(JsonValueKind.Null, result.GetProperty("account").ValueKind);
    }

    [TestMethod]
    public async Task CorrelatedRequest_UsesCallerStringIdForStreamNotificationsAndFinalResponse()
    {
        await using var harness = new SocketHarness();
        const string requestId = "dc48a8f8bc704c8aa60785863cc33431";
        await harness.Connection.StartAsync(CancellationToken.None);
        Task<JsonElement> pending = harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "needle" }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None);

        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(requestId, request.RootElement.GetProperty("id").GetString());
        await harness.SendServerTextAsync($"{{\"method\":\"thread/search/partial\",\"params\":{{\"requestId\":\"{requestId}\",\"data\":[]}}}}");
        await harness.SendServerTextAsync($"{{\"id\":\"{requestId}\",\"result\":{{\"data\":[]}}}}");

        Assert.AreEqual(JsonValueKind.Array, (await pending).GetProperty("data").ValueKind);
    }

    [TestMethod]
    public async Task CorrelatedRequest_ValidatesScopeAndCleansRegistrationOnSetupFailure()
    {
        await using var harness = new SocketHarness();
        const string requestId = "fe69b2a30c03451c9f1ea6f492d779a0";
        await harness.Connection.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Connection.SendCorrelatedRequestAsync(
            "account/read", new { searchTerm = "needle" }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = string.Empty }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "   " }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "needle" }, requestId, TimeSpan.FromMilliseconds(-2), CancellationToken.None));

        Task<JsonElement> pending = harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "needle" }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None);
        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(requestId, request.RootElement.GetProperty("id").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "another" }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None));
        await harness.SendServerTextAsync($"{{\"id\":\"{requestId}\",\"result\":{{\"data\":[]}}}}");
        Assert.AreEqual(JsonValueKind.Array, (await pending).GetProperty("data").ValueKind);
    }
    [TestMethod]
    public async Task CorrelatedRequest_TimeoutClearsPendingRegistration()
    {
        await using var harness = new SocketHarness();
        const string requestId = "dd134765ca7643c286526e195175df12";
        await harness.Connection.StartAsync(CancellationToken.None);
        Task<JsonElement> timedOut = harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "needle" }, requestId, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        using JsonDocument firstRequest = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(requestId, firstRequest.RootElement.GetProperty("id").GetString());
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await timedOut);

        Task<JsonElement> retry = harness.Connection.SendCorrelatedRequestAsync(
            "thread/search/stream", new { searchTerm = "needle" }, requestId, TimeSpan.FromSeconds(5), CancellationToken.None);
        using JsonDocument secondRequest = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(requestId, secondRequest.RootElement.GetProperty("id").GetString());
        await harness.SendServerTextAsync($"{{\"id\":\"{requestId}\",\"result\":{{\"data\":[]}}}}");
        Assert.AreEqual(JsonValueKind.Array, (await retry).GetProperty("data").ValueKind);
    }
    [TestMethod]
    public async Task ServerRequest_ReturnsHandlerResultAndIgnoresDuplicateOutstandingId()
    {
        await using var harness = new SocketHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        harness.Connection.RequestReceived += async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return JsonSerializer.SerializeToElement(new { decision = "accept" });
        };
        await harness.Connection.StartAsync(CancellationToken.None);

        const string request = """{"id":9,"method":"item/fileChange/requestApproval","params":{}}""";
        await harness.SendServerTextAsync(request);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.SendServerTextAsync(request);
        await Task.Delay(50);
        release.TrySetResult();

        using JsonDocument response = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual(9, response.RootElement.GetProperty("id").GetInt64());
        Assert.AreEqual("accept", response.RootElement.GetProperty("result").GetProperty("decision").GetString());
        Assert.AreEqual(1, Volatile.Read(ref calls));
    }

    [TestMethod]
    public async Task ServerRequest_PropagatesJsonRpcErrorCode()
    {
        await using var harness = new SocketHarness();
        harness.Connection.RequestReceived += (_, _) => throw new JsonRpcRemoteException(-32601, "unsupported");
        await harness.Connection.StartAsync(CancellationToken.None);

        await harness.SendServerTextAsync("""{"id":"future-1","method":"future/request","params":{}}""");

        using JsonDocument response = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        Assert.AreEqual("future-1", response.RootElement.GetProperty("id").GetString());
        Assert.AreEqual(-32601, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [TestMethod]
    public async Task WebSocketResponse_PreservesBoundedErrorData()
    {
        await using var harness = new SocketHarness();
        await harness.Connection.StartAsync(CancellationToken.None);

        Task<JsonElement> pending = harness.Connection.SendRequestAsync(
            "thread/read",
            new { threadId = "thread-1" },
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        long id = request.RootElement.GetProperty("id").GetInt64();
        await harness.SendServerTextAsync(
            $"{{\"id\":{id},\"error\":{{\"code\":-32600,\"message\":\"conflict\",\"data\":{{\"reason\":\"readStateConflict\",\"readState\":{{\"revision\":\"rev-2\"}}}}}}}}");

        JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => pending);
        Assert.AreEqual(-32600, exception.Code);
        Assert.AreEqual("conflict", exception.Message);
        Assert.AreEqual(0, exception.Data.Count);
        JsonElement errorData = exception.ErrorData ?? throw new InvalidOperationException("The bounded error data was not retained.");
        Assert.AreEqual("readStateConflict", errorData.GetProperty("reason").GetString());
        Assert.AreEqual("rev-2", errorData.GetProperty("readState").GetProperty("revision").GetString());
    }

    [TestMethod]
    public async Task WebSocketResponse_PreservesGenericCodeAndMalformedData()
    {
        await using var harness = new SocketHarness();
        await harness.Connection.StartAsync(CancellationToken.None);

        Task<JsonElement> pending = harness.Connection.SendRequestAsync(
            "thread/read",
            new { threadId = "thread-1" },
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        long id = request.RootElement.GetProperty("id").GetInt64();
        await harness.SendServerTextAsync(
            $"{{\"id\":{id},\"error\":{{\"code\":-32600,\"message\":\"invalid request\",\"data\":{{\"reason\":17}}}}}}");

        JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => pending);
        Assert.AreEqual(-32600, exception.Code);
        JsonElement errorData = exception.ErrorData ?? throw new InvalidOperationException("The malformed error data was not retained.");
        Assert.AreEqual(17, errorData.GetProperty("reason").GetInt32());
    }

    [TestMethod]
    public async Task WebSocketResponse_DiscardsOversizedErrorData()
    {
        await using var harness = new SocketHarness();
        await harness.Connection.StartAsync(CancellationToken.None);

        Task<JsonElement> pending = harness.Connection.SendRequestAsync(
            "thread/read",
            new { threadId = "thread-1" },
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        using JsonDocument request = JsonDocument.Parse(await harness.ReceiveServerTextAsync());
        long id = request.RootElement.GetProperty("id").GetInt64();
        string oversizedData = "\"" + new string('x', 16 * 1024) + "\"";
        await harness.SendServerTextAsync(
            $"{{\"id\":{id},\"error\":{{\"code\":-32600,\"message\":\"conflict\",\"data\":{oversizedData}}}}}");

        JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => pending);
        Assert.AreEqual(-32600, exception.Code);
        Assert.IsNull(exception.ErrorData);
    }

    [TestMethod]
    public async Task JsonLineResponse_PreservesErrorDataThroughSharedDispatcher()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        await using var connection = new JsonLineRpcConnection(serverToClient.Reader.AsStream(), clientToServer.Writer.AsStream());
        using var serverReader = new StreamReader(clientToServer.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);
        using var serverWriter = new StreamWriter(serverToClient.Writer.AsStream(), new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        await connection.StartAsync(CancellationToken.None);

        Task<JsonElement> pending = connection.SendRequestAsync(
            "thread/read",
            new { threadId = "thread-1" },
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        string requestText = await serverReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5))
            ?? throw new InvalidOperationException("The stdio request was not written.");
        using JsonDocument request = JsonDocument.Parse(requestText);
        long id = request.RootElement.GetProperty("id").GetInt64();
        await serverWriter.WriteLineAsync(
            $"{{\"id\":{id},\"error\":{{\"code\":-32600,\"message\":\"conflict\",\"data\":{{\"reason\":\"readStateConflict\"}}}}}}");

        JsonRpcRemoteException exception = await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => pending);
        JsonElement errorData = exception.ErrorData ?? throw new InvalidOperationException("The stdio error data was not retained.");
        Assert.AreEqual("readStateConflict", errorData.GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task MalformedFrames_AreToleratedUntilThreshold()
    {
        await using var harness = new SocketHarness();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.NotificationReceived += (_, _) =>
        {
            delivered.TrySetResult();
            return Task.CompletedTask;
        };
        harness.Connection.Closed += (_, exception) => closed.TrySetResult(exception);
        await harness.Connection.StartAsync(CancellationToken.None);

        await harness.SendServerTextAsync("{not json");
        await harness.SendServerTextAsync("""{"method":"skills/changed","params":{}}""");
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(closed.Task.IsCompleted);

        for (int i = 0; i < 3; i++)
        {
            await harness.SendServerTextAsync("{not json");
        }

        Exception? failure = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsInstanceOfType<InvalidDataException>(failure);
    }

    [TestMethod]
    public async Task OversizedMessage_ClosesConnectionAndFailsPendingRequests()
    {
        await using var harness = new SocketHarness(maxMessageBytes: 64);
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.Closed += (_, exception) => closed.TrySetResult(exception);
        await harness.Connection.StartAsync(CancellationToken.None);
        Task<JsonElement> pending = harness.Connection.SendRequestAsync("thread/list", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        _ = await harness.ReceiveServerTextAsync();

        await harness.SendServerTextAsync("{\"method\":\"item/agentMessage/delta\",\"params\":{\"delta\":\"" + new string('x', 128) + "\"}}");

        Assert.IsInstanceOfType<InvalidDataException>(await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsExactlyAsync<JsonRpcConnectionClosedException>(() => pending);
    }

    [TestMethod]
    public async Task ServerClose_RaisesClosedAndRejectsLaterRequests()
    {
        await using var harness = new SocketHarness();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connection.Closed += (_, _) => closed.TrySetResult();
        await harness.Connection.StartAsync(CancellationToken.None);

        await harness.CloseServerAsync();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<JsonRpcConnectionClosedException>(() =>
            harness.Connection.SendRequestAsync("thread/list", null, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [TestMethod]
    public async Task MissingPong_ClosesRemoteConnectionAfterKeepAliveTimeout()
    {
        await using var peer = new UnresponsiveWebSocketPeer();
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new WebSocketJsonRpcConnection(
            peer.Endpoint,
            new string('a', 32),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100));
        connection.Closed += (_, exception) => closed.TrySetResult(exception);
        peer.StartAccepting();

        await connection.StartAsync(CancellationToken.None);
        await peer.PingReceived.WaitAsync(TimeSpan.FromSeconds(3));

        Exception? failure = await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsNotNull(failure);
    }

    [TestMethod]
    public void Constructor_RejectsPlainWebSocketToRemoteHost()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            new WebSocketJsonRpcConnection(new Uri("ws://app-server.example.invalid"), new string('a', 32)));
    }

    private sealed class UnresponsiveWebSocketPeer : IAsyncDisposable
    {
        private const string WebSocketMagic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaximumHandshakeBytes = 16 * 1024;
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new();
        private Task? serverTask;

        public UnresponsiveWebSocketPeer()
        {
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            Endpoint = new Uri($"ws://127.0.0.1:{endpoint.Port}/app-server");
        }

        public Uri Endpoint { get; }

        private readonly TaskCompletionSource pingReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PingReceived => pingReceived.Task;

        public void StartAccepting()
            => serverTask = AcceptHandshakeAndIgnorePingCoreAsync();

        private async Task AcceptHandshakeAndIgnorePingCoreAsync()
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(lifetime.Token);
                NetworkStream stream = client.GetStream();
                string request = await ReadHandshakeAsync(stream, lifetime.Token).ConfigureAwait(false);
                string keyLine = request.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                    .Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
                string key = keyLine[(keyLine.IndexOf(':') + 1)..].Trim();
                // RFC 6455 requires SHA-1 for the WebSocket accept handshake value.
#pragma warning disable CA5350
                byte[] acceptBytes = SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketMagic));
#pragma warning restore CA5350
                string accept = Convert.ToBase64String(acceptBytes);
                byte[] response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
                await stream.WriteAsync(response, lifetime.Token).ConfigureAwait(false);

                byte[] frameHeader = new byte[2];
                await stream.ReadExactlyAsync(frameHeader, lifetime.Token).ConfigureAwait(false);
                if ((frameHeader[0] & 0x0F) != 0x09)
                {
                    throw new InvalidDataException("The client did not send the expected WebSocket ping.");
                }

                pingReceived.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }

        private static async Task<string> ReadHandshakeAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            using var request = new MemoryStream();
            byte[] value = new byte[1];
            while (request.Length < MaximumHandshakeBytes)
            {
                int read = await stream.ReadAsync(value, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The client disconnected during the WebSocket handshake.");
                }

                request.WriteByte(value[0]);
                if (request.Length >= 4)
                {
                    byte[] bytes = request.GetBuffer();
                    int end = checked((int)request.Length);
                    if (bytes[end - 4] == '\r' && bytes[end - 3] == '\n'
                        && bytes[end - 2] == '\r' && bytes[end - 1] == '\n')
                    {
                        return Encoding.ASCII.GetString(bytes, 0, end);
                    }
                }
            }

            throw new InvalidDataException("The WebSocket handshake exceeded its size limit.");
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            listener.Stop();
            if (serverTask is not null)
            {
                await serverTask.ConfigureAwait(false);
            }

            lifetime.Dispose();
        }
    }

    // Connects the connection under test to an in-memory server WebSocket so framing is real
    // without opening a network listener.
    private sealed class SocketHarness : IAsyncDisposable
    {
        private readonly WebSocket server;

        public SocketHarness(
            int maxMessageBytes = JsonLineRpcConnection.DefaultMaxLineBytes,
            EventDiagnosticsWriter? eventDiagnostics = null)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            WebSocket client = WebSocket.CreateFromStream(
                new DuplexStream(serverToClient.Reader.AsStream(), clientToServer.Writer.AsStream()),
                isServer: false,
                subProtocol: null,
                keepAliveInterval: Timeout.InfiniteTimeSpan);
            server = WebSocket.CreateFromStream(
                new DuplexStream(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()),
                isServer: true,
                subProtocol: null,
                keepAliveInterval: Timeout.InfiniteTimeSpan);
            Connection = new WebSocketJsonRpcConnection(client, maxMessageBytes, eventDiagnostics);
        }

        public WebSocketJsonRpcConnection Connection { get; }

        public Task SendServerTextAsync(string text)
            => server.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        public async Task<string> ReceiveServerTextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var message = new MemoryStream();
            byte[] buffer = new byte[4096];
            ValueWebSocketReceiveResult result;
            do
            {
                result = await server.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            return Encoding.UTF8.GetString(message.ToArray());
        }

        public Task CloseServerAsync()
            => server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            server.Abort();
            server.Dispose();
        }
    }

    private sealed class DuplexStream : Stream
    {
        private readonly Stream input;
        private readonly Stream output;

        public DuplexStream(Stream input, Stream output)
        {
            this.input = input;
            this.output = output;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => output.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => input.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            output.Write(buffer, offset, count);
            output.Flush();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await output.WriteAsync(buffer, cancellationToken);
            await output.FlushAsync(cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                input.Dispose();
                output.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
