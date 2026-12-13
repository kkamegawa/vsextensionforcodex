using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    [DataRow("{\"requirements\":{\"allowLocal\":true}}", true)]
    [DataRow("{\"requirements\":{\"allowLocal\":false}}", false)]
    [DataRow("{\"requirements\":{\"allowedWindowsSandboxImplementations\":[\"mxc\"]}}", true)]
    [DataRow("{\"requirements\":null}", true)]
    public async Task ManagedLocalExecutionPolicy_ParsesValuesAndDefaultsOmittedValuesToAllowed(
        string response,
        bool expectedAllowLocal)
    {
        WindowsSandboxReadinessResult result = await ReadManagedLocalPolicyAsync(response);

        Assert.IsTrue(result.RequirementsKnown);
        Assert.AreEqual(expectedAllowLocal, result.AllowLocal);
        StringAssert.Contains(
            result.BackendNotice,
            expectedAllowLocal ? "allows local execution" : "disallows local execution");
        if (!expectedAllowLocal)
        {
            StringAssert.Contains(result.BackendNotice, "does not change the extension's execution path");
            Assert.IsTrue(result.IsSupported);
            Assert.AreEqual("ready", result.Status);
            Assert.AreEqual(WindowsSandboxBackendPreference.RequireMxc, result.AppliedBackendPreference);
        }
    }

    [TestMethod]
    [DataRow("{\"requirements\":{\"allowLocal\":\"false\"}}", true)]
    [DataRow("[]", false)]
    [DataRow("{\"requirements\":[]}", false)]
    [DataRow("{}", false)]
    public async Task ManagedLocalExecutionPolicy_InvalidValuesRemainUnknown(string response, bool requirementsKnown)
    {
        WindowsSandboxReadinessResult result = await ReadManagedLocalPolicyAsync(response);

        Assert.AreEqual(requirementsKnown, result.RequirementsKnown);
        Assert.IsNull(result.AllowLocal);
        StringAssert.Contains(result.BackendNotice, "Managed local-execution policy is unknown.");
    }

    [TestMethod]
    public async Task ManagedLocalExecutionPolicy_ReadFailureRemainsUnknown()
    {
        WindowsSandboxReadinessResult result = await ReadManagedLocalPolicyAsync(
            "{\"requirements\":null}",
            failPolicyRead: true);

        Assert.IsFalse(result.RequirementsKnown);
        Assert.IsNull(result.AllowLocal);
        StringAssert.Contains(result.BackendNotice, "Managed local-execution policy is unknown.");
        Assert.IsFalse(result.BackendNotice!.Contains("Read failed", StringComparison.Ordinal));
    }

    private static async Task<WindowsSandboxReadinessResult> ReadManagedLocalPolicyAsync(
        string response,
        bool failPolicyRead = false)
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { platformFamily = "windows", platformOs = "windows-11" }),
                "windowsSandbox/readiness" => JsonSerializer.SerializeToElement(new { status = "ready" }),
                "config/read" => JsonSerializer.SerializeToElement(new { config = new { windows = new { sandbox = "mxc", allow_mxc = true }, features = new { prefer_mxc = true } } }),
                "configRequirements/read" when failPolicyRead => throw new TimeoutException("Read failed"),
                "configRequirements/read" => JsonDocument.Parse(response).RootElement.Clone(),
                _ => JsonSerializer.SerializeToElement(new { }),
            },
        };
        await using var service = CreateService();
        WorkerOptions options = Options();
        options.WindowsSandboxBackend = WindowsSandboxBackendPreference.RequireMxc;
        await service.InitializeAsync(connection, options, CancellationToken.None);

        WindowsSandboxReadinessResult result = await service.GetWindowsSandboxReadinessAsync(new WindowsSandboxReadinessRequest
        {
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        }, CancellationToken.None);

        return result;
    }
}
