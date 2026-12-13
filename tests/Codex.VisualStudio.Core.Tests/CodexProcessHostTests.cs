using System.Diagnostics;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CodexProcessHostTests
{
    private string? originalCodexPath;

    [TestInitialize]
    public void IsolateExecutableOverride()
    {
        originalCodexPath = Environment.GetEnvironmentVariable("CODEX_PATH");
        Environment.SetEnvironmentVariable("CODEX_PATH", null);
    }

    [TestCleanup]
    public void RestoreExecutableOverride()
        => Environment.SetEnvironmentVariable("CODEX_PATH", originalCodexPath);

    [TestMethod]
    public async Task FailedStartDoesNotLeaveUnsafeProcessReference()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing-codex.exe");
        await using var host = new CodexProcessHost(new SecretRedactor());

        bool threw = false;
        try
        {
            await host.StartAsync(missing, Path.GetTempPath(), WindowsSandboxBackendPreference.FollowCodexConfig, CancellationToken.None);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            threw = true;
        }

        Assert.IsTrue(threw, "Expected the missing executable start to fail.");
        Assert.IsNull(host.ProcessId);
    }

    [TestMethod]
    public async Task DisposeAsyncPreventsSubsequentLocalAndRemoteStarts()
    {
        await using var host = new CodexProcessHost(new SecretRedactor());
        await host.DisposeAsync();
        await host.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => host.StartAsync(
                Path.Combine(Path.GetTempPath(), "missing-codex.exe"),
                Path.GetTempPath(),
                WindowsSandboxBackendPreference.FollowCodexConfig,
                CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => host.StartRemoteAsync(new RemoteConnectionRequest(string.Empty, string.Empty), CancellationToken.None));

        Assert.IsNull(host.ProcessId);
        Assert.IsNull(host.Connection);
    }

    [TestMethod]
    public void PopulateChildEnvironmentForwardsProxyVariables()
    {
        const string proxyName = "HTTPS_PROXY";
        string? original = Environment.GetEnvironmentVariable(proxyName);
        try
        {
            Environment.SetEnvironmentVariable(proxyName, "http://proxy.example:8080");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            CodexProcessHost.PopulateChildEnvironment(target);

            Assert.IsTrue(target.TryGetValue(proxyName, out string? value));
            Assert.AreEqual("http://proxy.example:8080", value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(proxyName, original);
        }
    }

    [TestMethod]
    public async Task ForwardedMcpValuesStayRedactedUntilProcessOutputCompletes()
    {
        const string secretName = "MCP_UNIT_TEST_REGISTERED_CREDENTIAL";
        const string unrelatedName = "MCP_UNIT_TEST_UNRELATED_CREDENTIAL";
        string secretValue = $"opaque-mcp-credential-{Guid.NewGuid():N}";
        string unrelatedValue = $"unrelated-{Guid.NewGuid():N}";
        string? originalSecret = Environment.GetEnvironmentVariable(secretName);
        string? originalUnrelated = Environment.GetEnvironmentVariable(unrelatedName);
        var redactor = new SecretRedactor();
        var forwardedValues = new List<string>();
        var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            Environment.SetEnvironmentVariable(secretName, secretValue);
            Environment.SetEnvironmentVariable(unrelatedName, unrelatedValue);
            CodexProcessHost.PopulateChildEnvironment(
                target,
                evaluationOverride: secretName,
                forwardedSecretValues: forwardedValues);
            Assert.AreEqual(secretValue, target[secretName]);
            CollectionAssert.AreEqual(new[] { secretValue }, forwardedValues);

            IReadOnlyList<IDisposable> leases = CodexProcessHost.RegisterMcpEnvironmentSecrets(redactor, forwardedValues);
            var outputDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task releaseTask = CodexProcessHost.ReleaseMcpEnvironmentSecretLeasesWhenOutputCompletes(outputDrained.Task, leases);
            Assert.AreEqual("stderr=[REDACTED]", redactor.Redact($"stderr={secretValue}"));
            Assert.AreEqual(unrelatedValue, redactor.Redact(unrelatedValue));

            outputDrained.TrySetResult();
            await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(secretValue, redactor.Redact(secretValue), "Disposing the leases stops exact-value redaction.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, originalSecret);
            Environment.SetEnvironmentVariable(unrelatedName, originalUnrelated);
        }
    }

    [TestMethod]
    public void QueryStartInfoUsesUtf8ForCodexJsonOutput()
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The test process path is unavailable.");

        ProcessStartInfo startInfo = McpEnvironmentVariableConfigReader.CreateQueryStartInfo(
            executable,
            Path.GetTempPath(),
            "server");

        Assert.AreEqual(System.Text.Encoding.UTF8.WebName, startInfo.StandardOutputEncoding?.WebName);
    }

    [TestMethod]
    public void QueryProcessCleanupTreatsAggregateKillFailureAsAnIncompleteQuery()
    {
        bool killed = McpEnvironmentVariableConfigReader.TryKillQueryProcess(
            static () => throw new AggregateException(new InvalidOperationException("The process tree could not be terminated.")));

        Assert.IsFalse(killed);
    }

    [TestMethod]
    public void QueryStartInfoPassesCodexSupportedServerPunctuationAsOneArgument()
    {
        ProcessStartInfo startInfo = McpEnvironmentVariableConfigReader.CreateQueryStartInfo(
            @"C:\tools\codex.cmd",
            Path.GetTempPath(),
            "corp:ops@gateway/path");

        StringAssert.Contains(startInfo.Arguments, " -- corp:ops@gateway/path\"");
    }

    [TestMethod]
    public void PopulateChildEnvironmentForwardsPathExt()
    {
        // PATHEXT must be forwarded so Windows can resolve script-based launchers (.cmd/.bat)
        // such as the mise shim that codex is invoked through; without it the launcher fails
        // with "cannot find binary path" and the app-server exits with code 1.
        const string pathExtName = "PATHEXT";
        string? original = Environment.GetEnvironmentVariable(pathExtName);
        try
        {
            Environment.SetEnvironmentVariable(pathExtName, ".COM;.EXE;.BAT;.CMD");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            CodexProcessHost.PopulateChildEnvironment(target);

            Assert.IsTrue(target.TryGetValue(pathExtName, out string? value), "PATHEXT must be forwarded to the child environment.");
            Assert.AreEqual(".COM;.EXE;.BAT;.CMD", value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(pathExtName, original);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentDoesNotForwardArbitrarySecrets()
    {
        const string secretName = "SOME_UNRELATED_SECRET";
        string? original = Environment.GetEnvironmentVariable(secretName);
        try
        {
            Environment.SetEnvironmentVariable(secretName, "super-secret-value");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            CodexProcessHost.PopulateChildEnvironment(target);

            Assert.IsFalse(target.ContainsKey(secretName), "Non-allow-listed variables must not be forwarded.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, original);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentForwardsOnlyConfiguredMcpVariables()
    {
        const string configuredName = "MCP_UNIT_TEST_CONFIGURED_TOKEN";
        const string unrelatedName = "MCP_UNIT_TEST_UNRELATED_SECRET";
        string? originalConfiguredValue = Environment.GetEnvironmentVariable(configuredName);
        string? originalUnrelatedValue = Environment.GetEnvironmentVariable(unrelatedName);
        try
        {
            Environment.SetEnvironmentVariable(configuredName, "configured-test-value");
            Environment.SetEnvironmentVariable(unrelatedName, "unrelated-test-value");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [unrelatedName] = "stale-value",
            };

            McpEnvironmentVariableForwardingStatus status = CodexProcessHost.PopulateChildEnvironment(
                target,
                configSnapshot: new McpEnvironmentVariableConfigSnapshot([configuredName], IsComplete: true));

            Assert.AreEqual(McpEnvironmentVariableForwardingStatus.AllValuesForwarded, status);
            Assert.AreEqual("configured-test-value", target[configuredName]);
            Assert.IsFalse(target.ContainsKey(unrelatedName), "Unreferenced secrets must not be forwarded.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(configuredName, originalConfiguredValue);
            Environment.SetEnvironmentVariable(unrelatedName, originalUnrelatedValue);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentAllowsLdSdkKeyButRejectsLoaderInjectionName()
    {
        const string allowedName = "LD_SDK_KEY";
        const string unsafeName = "LD_PRELOAD";
        string? originalAllowedValue = Environment.GetEnvironmentVariable(allowedName);
        string? originalUnsafeValue = Environment.GetEnvironmentVariable(unsafeName);
        try
        {
            Environment.SetEnvironmentVariable(allowedName, "launchdarkly-test-key");
            Environment.SetEnvironmentVariable(unsafeName, "loader-test-value");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            McpEnvironmentVariableForwardingStatus status = CodexProcessHost.PopulateChildEnvironment(
                target,
                configSnapshot: new McpEnvironmentVariableConfigSnapshot([allowedName, unsafeName], IsComplete: true));

            Assert.AreEqual(McpEnvironmentVariableForwardingStatus.SomeNamesRejectedAllValuesForwarded, status);
            Assert.AreEqual("launchdarkly-test-key", target[allowedName]);
            Assert.IsFalse(target.ContainsKey(unsafeName), "Loader injection variables must remain blocked.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(allowedName, originalAllowedValue);
            Environment.SetEnvironmentVariable(unsafeName, originalUnsafeValue);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentReportsIncompleteConfigAfterForwardingKnownReferences()
    {
        const string configuredName = "MCP_UNIT_TEST_KNOWN_TOKEN_FROM_INCOMPLETE_CONFIG";
        string? originalValue = Environment.GetEnvironmentVariable(configuredName);
        try
        {
            Environment.SetEnvironmentVariable(configuredName, "known-configured-value");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            McpEnvironmentVariableForwardingStatus status = CodexProcessHost.PopulateChildEnvironment(
                target,
                configSnapshot: new McpEnvironmentVariableConfigSnapshot([configuredName], IsComplete: false));

            Assert.AreEqual(McpEnvironmentVariableForwardingStatus.ConfigReadIncomplete, status);
            Assert.AreEqual("known-configured-value", target[configuredName]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(configuredName, originalValue);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentEvaluationOverrideReplacesConfigAndRejectsUnsafeNames()
    {
        const string configOnlyName = "MCP_UNIT_TEST_CONFIG_ONLY";
        const string evaluationName = "MCP_UNIT_TEST_EVALUATION_ONLY";
        const string unsafeName = "NODE_OPTIONS";
        string? originalConfigValue = Environment.GetEnvironmentVariable(configOnlyName);
        string? originalEvaluationValue = Environment.GetEnvironmentVariable(evaluationName);
        string? originalUnsafeValue = Environment.GetEnvironmentVariable(unsafeName);
        try
        {
            Environment.SetEnvironmentVariable(configOnlyName, "config-only-value");
            Environment.SetEnvironmentVariable(evaluationName, "evaluation-only-value");
            Environment.SetEnvironmentVariable(unsafeName, "--max-old-space-size=2048");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            McpEnvironmentVariableForwardingStatus status = CodexProcessHost.PopulateChildEnvironment(
                target,
                evaluationOverride: $"{evaluationName},{unsafeName}",
                configSnapshot: new McpEnvironmentVariableConfigSnapshot([configOnlyName], IsComplete: true));

            Assert.AreEqual(McpEnvironmentVariableForwardingStatus.SomeNamesRejectedAllValuesForwarded, status);
            Assert.AreEqual("evaluation-only-value", target[evaluationName]);
            Assert.IsFalse(target.ContainsKey(configOnlyName), "Evaluation overrides replace config-derived names.");
            Assert.IsFalse(target.ContainsKey(unsafeName), "Runtime injection variables must be rejected.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(configOnlyName, originalConfigValue);
            Environment.SetEnvironmentVariable(evaluationName, originalEvaluationValue);
            Environment.SetEnvironmentVariable(unsafeName, originalUnsafeValue);
        }
    }

    [TestMethod]
    public void PopulateChildEnvironmentEmptyEvaluationOverrideDoesNotUseConfigReferences()
    {
        const string configOnlyName = "MCP_UNIT_TEST_EMPTY_OVERRIDE_CONFIG_ONLY";
        string? originalValue = Environment.GetEnvironmentVariable(configOnlyName);
        try
        {
            Environment.SetEnvironmentVariable(configOnlyName, "config-only-value");
            var target = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            McpEnvironmentVariableForwardingStatus status = CodexProcessHost.PopulateChildEnvironment(
                target,
                evaluationOverride: string.Empty,
                configSnapshot: new McpEnvironmentVariableConfigSnapshot([configOnlyName], IsComplete: true));

            Assert.AreEqual(McpEnvironmentVariableForwardingStatus.EmptyEvaluationOverride, status);
            Assert.IsFalse(target.ContainsKey(configOnlyName));
        }
        finally
        {
            Environment.SetEnvironmentVariable(configOnlyName, originalValue);
        }
    }

    [TestMethod]
    public void ResolverUsesExplicitExistingExecutable()
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The test process path is unavailable.");

        string resolved = CodexExecutableResolver.Resolve(executable);

        Assert.AreEqual(Path.GetFullPath(executable), resolved);
    }

    [TestMethod]
    public void ResolverFindsPathLauncherWrapperWhenExeIsUnavailable()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "codex-resolver-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string launcherPath = Path.Combine(tempDirectory, "codex.cmd");
        File.WriteAllText(launcherPath, "@echo off");

        string? originalPath = Environment.GetEnvironmentVariable("PATH");
        string? originalCodexPath = Environment.GetEnvironmentVariable("CODEX_PATH");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_PATH", null);
            Environment.SetEnvironmentVariable("PATH", tempDirectory);

            string resolved = CodexExecutableResolver.Resolve("codex");

            Assert.AreEqual(Path.GetFullPath(launcherPath), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("CODEX_PATH", originalCodexPath);
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [TestMethod]
    public void CreateStartInfoUsesHiddenCmdStartupForScriptLauncher()
    {
        string wrapperPath = @"C:\tools\codex.cmd";

        ProcessStartInfo info = CodexProcessHost.CreateStartInfo(wrapperPath, Path.GetTempPath());

        Assert.IsTrue(info.FileName.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(4, info.ArgumentList.Count);
        Assert.AreEqual("/d", info.ArgumentList[0]);
        Assert.AreEqual("/s", info.ArgumentList[1]);
        Assert.AreEqual("/c", info.ArgumentList[2]);
        Assert.AreEqual($"\"\"{wrapperPath}\" app-server\"", info.ArgumentList[3]);
        Assert.IsTrue(info.CreateNoWindow);
    }

    [TestMethod]
    public void CreateStartInfoKeepsInheritedHiddenConsoleBehaviorForExecutable()
    {
        string executablePath = @"C:\tools\codex.exe";

        ProcessStartInfo info = CodexProcessHost.CreateStartInfo(executablePath, Path.GetTempPath());

        Assert.AreEqual(executablePath, info.FileName);
        CollectionAssert.AreEqual(new[] { "app-server" }, info.ArgumentList.ToArray());
        Assert.IsFalse(info.CreateNoWindow);
    }

    [TestMethod]
    public void CreateCommandStartInfoSupportsTheDedicatedStartupOAuthPipe()
    {
        ProcessStartInfo info = CodexProcessHost.CreateCommandStartInfo(
            @"C:\tools\codex.exe",
            Path.GetTempPath(),
            ["app-server", "--startup-oauth"],
            WindowsSandboxBackendPreference.RequireMxc);

        CollectionAssert.AreEqual(
            new[] { "app-server", "--startup-oauth", "-c", "windows.sandbox=mxc" },
            info.ArgumentList.ToArray());
        Assert.IsTrue(info.RedirectStandardInput);
        Assert.IsTrue(info.RedirectStandardOutput);
        Assert.IsTrue(info.RedirectStandardError);
        Assert.AreEqual(System.Text.Encoding.UTF8.WebName, info.StandardInputEncoding?.WebName);
        Assert.AreEqual(0, info.StandardInputEncoding?.GetPreamble().Length,
            "The JSON-RPC input stream must not begin with a UTF-8 BOM.");
        Assert.AreEqual(System.Text.Encoding.UTF8.WebName, info.StandardOutputEncoding?.WebName);
        Assert.AreEqual(System.Text.Encoding.UTF8.WebName, info.StandardErrorEncoding?.WebName);
    }

    [TestMethod]
    [DataRow(WindowsSandboxBackendPreference.PreferMxc, "features.prefer_mxc=true")]
    [DataRow(WindowsSandboxBackendPreference.RequireMxc, "windows.sandbox=mxc")]
    [DataRow(WindowsSandboxBackendPreference.DisableMxc, "windows.allow_mxc=false")]
    public void CreateStartInfoPassesSandboxBackendOverrideToExecutable(WindowsSandboxBackendPreference backend, string expected)
    {
        ProcessStartInfo info = CodexProcessHost.CreateStartInfo(@"C:	ools\codex.exe", Path.GetTempPath(), backend);

        CollectionAssert.AreEqual(new[] { "app-server", "-c", expected }, info.ArgumentList.ToArray());
    }

    [TestMethod]
    [DataRow(WindowsSandboxBackendPreference.PreferMxc, "features.prefer_mxc=true")]
    [DataRow(WindowsSandboxBackendPreference.RequireMxc, "windows.sandbox=mxc")]
    [DataRow(WindowsSandboxBackendPreference.DisableMxc, "windows.allow_mxc=false")]
    public void CreateStartInfoPassesSandboxBackendOverrideThroughCmdWithoutQuotes(WindowsSandboxBackendPreference backend, string expected)
    {
        string wrapperPath = @"C:	ools\codex.cmd";

        ProcessStartInfo info = CodexProcessHost.CreateStartInfo(wrapperPath, Path.GetTempPath(), backend);

        Assert.AreEqual($"\"\"{wrapperPath}\" app-server -c {expected}\"", info.ArgumentList[3]);
    }

    [TestMethod]
    public void FollowCodexConfigPassesNoOverride()
    {
        Assert.AreEqual(0, CodexProcessHost.GetSandboxBackendArguments(WindowsSandboxBackendPreference.FollowCodexConfig).Count);
    }
}
