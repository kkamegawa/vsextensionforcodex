using System.Text;
using System.Text.Json;
using Codex.AppServer.Protocol;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    public async Task Cli180ReasoningConfigReadKeepsEffectiveValuesAndReducesResponseBytes()
    {
        JsonElement legacyResponse = default;
        JsonElement optimizedResponse = default;
        var legacyConnection = CurrentTargetConnection((method, _) =>
        {
            if (method != "config/read")
            {
                return null;
            }

            legacyResponse = CreateReasoningConfigResponse(includeOrigins: true);
            return legacyResponse;
        }, "0.179.0");
        var optimizedConnection = CurrentTargetConnection((method, parameters) =>
        {
            if (method != "config/read")
            {
                return null;
            }

            Assert.IsTrue(ReadBooleanParameter(parameters, "excludeOrigins"));
            optimizedResponse = CreateReasoningConfigResponse(includeOrigins: false);
            return optimizedResponse;
        }, "0.180.0");
        await using var legacyService = CreateService();
        await using var optimizedService = CreateService();
        await legacyService.InitializeAsync(legacyConnection, Options(), CancellationToken.None);
        await optimizedService.InitializeAsync(optimizedConnection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult legacyResult = await legacyService.ReadReasoningSummaryAsync(CancellationToken.None);
        ReasoningSummarySettingResult optimizedResult = await optimizedService.ReadReasoningSummaryAsync(CancellationToken.None);

        Assert.AreEqual("detailed", legacyResult.EffectiveMode);
        Assert.AreEqual(legacyResult.EffectiveMode, optimizedResult.EffectiveMode);
        Assert.AreEqual(legacyResponse.GetProperty("config").GetRawText(), optimizedResponse.GetProperty("config").GetRawText());
        Assert.AreEqual(1, legacyConnection.Requests.Count(static request => request.Method == "config/read"));
        Assert.AreEqual(1, optimizedConnection.Requests.Count(static request => request.Method == "config/read"));
        Assert.IsFalse(ReadHasParameter(legacyConnection.Requests.Single(static request => request.Method == "config/read").Parameters, "excludeOrigins"));
        Assert.IsTrue(ReadHasParameter(legacyConnection.Requests.Single(static request => request.Method == "config/read").Parameters, "cwd"));
        RecordedRequest optimizedRead = optimizedConnection.Requests.Single(static request => request.Method == "config/read");
        Assert.IsTrue(ReadHasParameter(optimizedRead.Parameters, "cwd"));
        Assert.IsFalse(ReadBooleanParameter(optimizedRead.Parameters, "includeLayers"));
        Assert.IsTrue(ReadBooleanParameter(optimizedRead.Parameters, "excludeOrigins"));

        int legacyResponseBytes = GetJsonByteCount(legacyResponse);
        int optimizedResponseBytes = GetJsonByteCount(optimizedResponse);
        Assert.IsTrue(optimizedResponseBytes < legacyResponseBytes, $"Expected the optimized response to be smaller; measured {legacyResponseBytes} and {optimizedResponseBytes} bytes.");
    }

    [TestMethod]
    [DataRow("0.174.0")]
    [DataRow("0.179.0")]
    public async Task Pre180ReasoningConfigReadKeepsLegacyRequestShape(string version)
    {
        var connection = CurrentTargetConnection((method, _) => method == "config/read"
            ? CreateReasoningConfigResponse(includeOrigins: true)
            : null, version);
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult result = await service.ReadReasoningSummaryAsync(CancellationToken.None);

        Assert.AreEqual("detailed", result.EffectiveMode);
        RecordedRequest configRead = connection.Requests.Single(static request => request.Method == "config/read");
        Assert.IsFalse(ReadHasParameter(configRead.Parameters, "excludeOrigins"));
        Assert.IsTrue(ReadHasParameter(configRead.Parameters, "cwd"));
        Assert.IsFalse(ReadBooleanParameter(configRead.Parameters, "includeLayers"));
    }

    [TestMethod]
    [DataRow("0.171.0", false)]
    [DataRow("0.180.0", true)]
    public async Task WindowsSandboxConfigReadUsesTheVersionGatedShape(string version, bool expectExcludeOrigins)
    {
        var configReadParameters = new List<object?>();
        var connection = new RecordingConnection
        {
            Handler = (method, parameters) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new
                {
                    userAgent = $"codex-cli/{version}",
                    platformFamily = "windows",
                    platformOs = "windows-11",
                }),
                "windowsSandbox/readiness" => JsonSerializer.SerializeToElement(new { status = "ready" }),
                "config/read" => ReadAndRespond(parameters),
                "configRequirements/read" => JsonSerializer.SerializeToElement(new { requirements = (object?)null }),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        WindowsSandboxReadinessResult result = await service.GetWindowsSandboxReadinessAsync(new WindowsSandboxReadinessRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        }, CancellationToken.None);

        Assert.IsTrue(result.ConfigKnown);
        Assert.AreEqual("unelevated", result.ConfiguredImplementation);
        Assert.AreEqual(true, result.AllowMxc);
        Assert.AreEqual(false, result.PreferMxcFeature);
        Assert.AreEqual(1, configReadParameters.Count);
        Assert.AreEqual(expectExcludeOrigins, ReadHasParameter(configReadParameters[0], "excludeOrigins"));
        Assert.AreEqual(expectExcludeOrigins, ReadBooleanParameter(configReadParameters[0], "excludeOrigins"));
        Assert.IsFalse(ReadBooleanParameter(configReadParameters[0], "includeLayers"));
        Assert.IsFalse(ReadHasParameter(configReadParameters[0], "cwd"));

        JsonElement ReadAndRespond(object? parameters)
        {
            configReadParameters.Add(parameters);
            return CreateWindowsSandboxConfigResponse(includeOrigins: false);
        }
    }

    [TestMethod]
    public async Task Cli180PresetLayerReadKeepsLayerOrderRequestShape()
    {
        var connection = CurrentTargetConnection((method, _) => method == "config/read"
            ? JsonSerializer.SerializeToElement(new
            {
                config = new { },
                origins = new { },
                layers = new object[]
                {
                    Layer("sessionFlags", null, new { tui = new { presets = new Dictionary<string, object> { ["1"] = new { input = "/session", label = "Session" } } } }),
                    Layer("user", "user-v1", new { tui = new { presets = new Dictionary<string, object> { ["1"] = new { input = "/user", label = "User" } } } }),
                },
            })
            : null, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ListPresetsResult result = await service.ListPresetsAsync(CancellationToken.None);

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual("user-v1", result.UserLayerVersion);
        PresetSlotInfo slot = result.Slots.Single(static item => item.Slot == "1");
        Assert.AreEqual(PresetLayerKind.SessionFlags, slot.SourceLayer);
        Assert.AreEqual("/session", slot.Input);
        RecordedRequest request = connection.Requests.Single(static item => item.Method == "config/read");
        Assert.IsTrue(ReadBooleanParameter(request.Parameters, "includeLayers"));
        Assert.IsFalse(ReadHasParameter(request.Parameters, "excludeOrigins"));
    }

    [TestMethod]
    public async Task ExplicitExcludeOriginsRejectionRetriesOnceAndCachesLegacyShapePerConnection()
    {
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method != "config/read")
            {
                return null;
            }

            if (ReadHasParameter(parameters, "excludeOrigins"))
            {
                throw new JsonRpcRemoteException(-32602, "Invalid params: unknown field `excludeOrigins`.");
            }

            return CreateReasoningConfigResponse(includeOrigins: true);
        }, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        ReasoningSummarySettingResult first = await service.ReadReasoningSummaryAsync(CancellationToken.None);
        ReasoningSummarySettingResult second = await service.ReadReasoningSummaryAsync(CancellationToken.None);

        Assert.AreEqual("detailed", first.EffectiveMode);
        Assert.AreEqual(first.EffectiveMode, second.EffectiveMode);
        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(3, configReads.Length, "The rejected request is retried once, then subsequent reads use the legacy shape.");
        Assert.IsTrue(ReadHasParameter(configReads[0].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[1].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[2].Parameters, "excludeOrigins"));
    }

    [TestMethod]
    public async Task ExcludeOriginsRejectionAfterSuccessfulProbeStillRetriesAndCachesLegacyShape()
    {
        int optionalRequests = 0;
        var connection = CurrentTargetConnection((method, parameters) =>
        {
            if (method != "config/read")
            {
                return null;
            }

            if (ReadHasParameter(parameters, "excludeOrigins") && ++optionalRequests == 2)
            {
                throw new JsonRpcRemoteException(-32602, "Invalid params: unknown field `excludeOrigins`.");
            }

            return CreateReasoningConfigResponse(includeOrigins: false);
        }, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.ReadReasoningSummaryAsync(CancellationToken.None);
        await service.ReadReasoningSummaryAsync(CancellationToken.None);
        await service.ReadReasoningSummaryAsync(CancellationToken.None);

        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(4, configReads.Length, "The second optional read is retried once and the third read stays on the legacy shape.");
        Assert.IsTrue(ReadHasParameter(configReads[0].Parameters, "excludeOrigins"));
        Assert.IsTrue(ReadHasParameter(configReads[1].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[2].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[3].Parameters, "excludeOrigins"));
    }

    [TestMethod]
    public async Task ConcurrentEffectiveConfigReadUsesLegacyShapeWhileCapabilityProbeIsInFlight()
    {
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingProbe = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CurrentTargetConnection((method, _) => method == "config/read"
            ? CreateReasoningConfigResponse(includeOrigins: true)
            : null, "0.180.0");
        connection.AsyncHandler = (method, parameters, _) =>
        {
            if (method == "config/read" && ReadBooleanParameter(parameters, "excludeOrigins"))
            {
                probeStarted.TrySetResult();
                return pendingProbe.Task;
            }

            return Task.FromResult(connection.Handler(method, parameters));
        };
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        Task<ReasoningSummarySettingResult> firstRead = service.ReadReasoningSummaryAsync(CancellationToken.None);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<ReasoningSummarySettingResult> secondRead = service.ReadReasoningSummaryAsync(CancellationToken.None);
        Task completed = await Task.WhenAny(secondRead, Task.Delay(TimeSpan.FromSeconds(5)));
        pendingProbe.TrySetResult(CreateReasoningConfigResponse(includeOrigins: true));

        Assert.AreSame(secondRead, completed, "The concurrent read must not wait for the first capability probe.");
        Assert.AreEqual("detailed", (await secondRead).EffectiveMode);
        Assert.AreEqual("detailed", (await firstRead).EffectiveMode);
        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(2, configReads.Length);
        Assert.IsTrue(ReadHasParameter(configReads[0].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[1].Parameters, "excludeOrigins"));
    }

    [TestMethod]
    public async Task LateOptimizedReadCannotReenableRejectedExcludeOriginsCapability()
    {
        int optimizedRequests = 0;
        var lateSuccess = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CurrentTargetConnection((method, _) => method == "config/read"
            ? CreateReasoningConfigResponse(includeOrigins: true)
            : null, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await service.ReadReasoningSummaryAsync(CancellationToken.None);
        connection.AsyncHandler = (method, parameters, _) =>
        {
            if (method == "config/read" && ReadBooleanParameter(parameters, "excludeOrigins"))
            {
                if (Interlocked.Increment(ref optimizedRequests) == 1)
                {
                    return lateSuccess.Task;
                }

                throw new JsonRpcRemoteException(-32602, "Invalid params: unknown field 'excludeOrigins'.");
            }

            return Task.FromResult(connection.Handler(method, parameters));
        };

        Task<ReasoningSummarySettingResult> olderOptimizedRead = service.ReadReasoningSummaryAsync(CancellationToken.None);
        Task<ReasoningSummarySettingResult> rejectingOptimizedRead = service.ReadReasoningSummaryAsync(CancellationToken.None);
        await rejectingOptimizedRead.WaitAsync(TimeSpan.FromSeconds(5));
        lateSuccess.SetResult(CreateReasoningConfigResponse(includeOrigins: true));
        await olderOptimizedRead.WaitAsync(TimeSpan.FromSeconds(5));

        await service.ReadReasoningSummaryAsync(CancellationToken.None);

        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(5, configReads.Length);
        Assert.IsTrue(ReadHasParameter(configReads[1].Parameters, "excludeOrigins"));
        Assert.IsTrue(ReadHasParameter(configReads[2].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[3].Parameters, "excludeOrigins"));
        Assert.IsFalse(ReadHasParameter(configReads[4].Parameters, "excludeOrigins"),
            "A late success must not overwrite the rejection learned by a concurrent request.");
    }

    [TestMethod]
    public async Task GenericInvalidParamsDoesNotRetryOrDisableExcludeOrigins()
    {
        var connection = CurrentTargetConnection((method, parameters) => method == "config/read"
            ? throw new JsonRpcRemoteException(-32602, "Invalid params.")
            : null, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.ReadReasoningSummaryAsync(CancellationToken.None));

        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(1, configReads.Length);
        Assert.IsTrue(ReadHasParameter(configReads[0].Parameters, "excludeOrigins"));
    }

    [TestMethod]
    public async Task ExcludeOriginsMentionedAlongsideUnrelatedInvalidFieldDoesNotTriggerRetry()
    {
        var errorData = JsonSerializer.SerializeToElement(new { received = "excludeOrigins" });
        var connection = CurrentTargetConnection((method, parameters) => method == "config/read"
            ? throw new JsonRpcRemoteException(-32602, "Unknown field 'otherSetting'.", errorData)
            : null, "0.180.0");
        await using var service = CreateService();
        await service.InitializeAsync(connection, Options(), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonRpcRemoteException>(() => service.ReadReasoningSummaryAsync(CancellationToken.None));

        RecordedRequest[] configReads = connection.Requests.Where(static request => request.Method == "config/read").ToArray();
        Assert.AreEqual(1, configReads.Length);
        Assert.IsTrue(ReadHasParameter(configReads[0].Parameters, "excludeOrigins"));
    }

    private static JsonElement CreateReasoningConfigResponse(bool includeOrigins)
        => includeOrigins
            ? JsonSerializer.SerializeToElement(new
            {
                config = new { model_reasoning_summary = "detailed" },
                origins = new { model_reasoning_summary = new { source = new string('o', 4096) } },
            })
            : JsonSerializer.SerializeToElement(new { config = new { model_reasoning_summary = "detailed" } });

    private static JsonElement CreateWindowsSandboxConfigResponse(bool includeOrigins)
        => includeOrigins
            ? JsonSerializer.SerializeToElement(new
            {
                config = new { windows = new { sandbox = "unelevated", allow_mxc = true }, features = new { prefer_mxc = false } },
                origins = new { windows = new { sandbox = new { source = new string('o', 4096) } } },
            })
            : JsonSerializer.SerializeToElement(new
            {
                config = new { windows = new { sandbox = "unelevated", allow_mxc = true }, features = new { prefer_mxc = false } },
            });

    private static bool ReadHasParameter(object? parameters, string propertyName)
        => parameters is not null && JsonSerializer.SerializeToElement(parameters).TryGetProperty(propertyName, out _);

    private static int GetJsonByteCount(JsonElement value)
        => Encoding.UTF8.GetByteCount(value.GetRawText());

    private static bool ReadBooleanParameter(object? parameters, string propertyName)
        => parameters is not null
            && JsonSerializer.SerializeToElement(parameters).TryGetProperty(propertyName, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
}
