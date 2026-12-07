using System.Collections.Concurrent;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
[DoNotParallelize]
public sealed class McpEnvironmentVariableConfigReaderTests
{
    private string temporaryRoot = string.Empty;
    private string projectDirectory = string.Empty;
    private string userConfigPath = string.Empty;
    private string projectConfigPath = string.Empty;
    private string nestedProjectConfigPath = string.Empty;

    [TestInitialize]
    public void CreateIsolatedConfigDirectories()
    {
        temporaryRoot = Path.Combine(Path.GetTempPath(), "Codex.VisualStudio.McpConfigTests", Guid.NewGuid().ToString("N"));
        projectDirectory = Path.Combine(temporaryRoot, "workspace");
        userConfigPath = Path.Combine(temporaryRoot, "user", "config.toml");
        projectConfigPath = Path.Combine(projectDirectory, ".codex", "config.toml");
        nestedProjectConfigPath = Path.Combine(projectDirectory, "nested", ".codex", "config.toml");
        Directory.CreateDirectory(projectDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(nestedProjectConfigPath)!);
    }

    [TestCleanup]
    public void RestoreConfigDirectories()
    {
        if (!Directory.Exists(temporaryRoot))
        {
            return;
        }

        string fullTemporaryRoot = Path.GetFullPath(temporaryRoot);
        string fullTemporaryDirectory = Path.GetFullPath(Path.GetTempPath());
        string relativePath = Path.GetRelativePath(fullTemporaryDirectory, fullTemporaryRoot);
        if (Path.IsPathRooted(relativePath)
            || relativePath.Equals("..", StringComparison.Ordinal)
            || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The test cleanup path must remain under the system temporary directory.");
        }

        Directory.Delete(fullTemporaryRoot, recursive: true);
    }

    [TestMethod]
    public async Task ReadAsyncQueriesUserAndProjectMcpServerNamesAndCollectsReferences()
    {
        WriteConfig(
            userConfigPath,
            "[mcp_servers.user_server]\nurl = \"https://user.example.invalid/mcp\"\n");
        WriteConfig(
            projectConfigPath,
            "[mcp_servers]\nproject_server = { url = \"https://project.example.invalid/mcp\" }\n\n"
                + "[features] # regular Codex settings after the MCP table\nweb_search_request = true\n");
        WriteConfig(
            nestedProjectConfigPath,
            "mcp_servers.dotted_server.transport.url = \"https://dotted.example.invalid/mcp\"\n");

        var queriedNames = new ConcurrentBag<string>();
        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath, projectConfigPath, nestedProjectConfigPath],
                (serverName, _) =>
                {
                    queriedNames.Add(serverName);
                    string[] names = serverName switch
                    {
                        "user_server" => ["USER_MCP_TOKEN"],
                        "project_server" => ["PROJECT_MCP_TOKEN"],
                        "dotted_server" => ["DOTTED_MCP_TOKEN"],
                        _ => [],
                    };

                    return Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, names));
                },
                CancellationToken.None);

        string[] queriedNameValues = queriedNames.ToArray();
        Assert.IsTrue(queriedNameValues.Contains("user_server", StringComparer.Ordinal));
        Assert.IsTrue(queriedNameValues.Contains("project_server", StringComparer.Ordinal));
        Assert.IsTrue(queriedNameValues.Contains("dotted_server", StringComparer.Ordinal));
        CollectionAssert.AreEquivalent(
            new[] { "USER_MCP_TOKEN", "PROJECT_MCP_TOKEN", "DOTTED_MCP_TOKEN" },
            result.EnvironmentVariableNames.ToArray());
        Assert.IsTrue(result.IsComplete);
    }

    [TestMethod]
    public async Task ReadAsyncEnumeratesTopLevelInlineMcpConfiguration()
    {
        WriteConfig(
            userConfigPath,
            "mcp_servers = { inline_server = { command = \"example\" } }\n");
        var queriedNames = new ConcurrentBag<string>();

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (serverName, _) =>
                {
                    queriedNames.Add(serverName);
                    return Task.FromResult(
                        new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, ["INLINE_SERVER_TOKEN"]));
                },
                CancellationToken.None);

        Assert.IsTrue(queriedNames.Contains("inline_server", StringComparer.Ordinal));
        Assert.IsTrue(result.IsComplete);
        CollectionAssert.AreEqual(new[] { "INLINE_SERVER_TOKEN" }, result.EnvironmentVariableNames.ToArray());
    }

    [TestMethod]
    public async Task ReadAsyncTracksMcpTableAcrossBracketOnlyArrayLines()
    {
        WriteConfig(
            userConfigPath,
            "[mcp_servers]\narray_server = [\n  [\"entry\"]\n]\n"
                + "later_server = { url = \"https://later.example.invalid/mcp\" }\n"
                + "[features]\nweb_search_request = true\n");
        var queriedNames = new ConcurrentBag<string>();

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (serverName, _) =>
                {
                    queriedNames.Add(serverName);
                    string[] names = serverName switch
                    {
                        "array_server" => ["MCP_ARRAY_SERVER_TOKEN"],
                        "later_server" => ["MCP_LATER_SERVER_TOKEN"],
                        _ => [],
                    };

                    return Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, names));
                },
                CancellationToken.None);

        string[] namesQueried = queriedNames.ToArray();
        Assert.IsTrue(namesQueried.Contains("array_server", StringComparer.Ordinal));
        Assert.IsTrue(namesQueried.Contains("later_server", StringComparer.Ordinal));
        Assert.IsTrue(result.IsComplete);
        CollectionAssert.AreEquivalent(
            new[] { "MCP_ARRAY_SERVER_TOKEN", "MCP_LATER_SERVER_TOKEN" },
            result.EnvironmentVariableNames.ToArray());
    }

    [TestMethod]
    public async Task ReadAsyncIgnoresTableHeaderTextInsideMultilineString()
    {
        WriteConfig(
            userConfigPath,
            "[mcp_servers.first_server]\ndescription = \"\"\"\n[mcp_servers.fake_server]\n\"\"\"\n"
                + "[mcp_servers.last_server]\nurl = \"https://last.example.invalid/mcp\"\n");
        var queriedNames = new ConcurrentBag<string>();

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (serverName, _) =>
                {
                    queriedNames.Add(serverName);
                    return Task.FromResult(
                        new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, [$"MCP_{serverName.ToUpperInvariant()}_TOKEN"]));
                },
                CancellationToken.None);

        string[] namesQueried = queriedNames.ToArray();
        Assert.IsTrue(namesQueried.Contains("first_server", StringComparer.Ordinal));
        Assert.IsTrue(namesQueried.Contains("last_server", StringComparer.Ordinal));
        Assert.IsFalse(namesQueried.Contains("fake_server", StringComparer.Ordinal));
        Assert.IsTrue(result.IsComplete);
    }

    [TestMethod]
    public async Task ReadAsyncMarksFailedCodexConfigQueriesIncomplete()
    {
        WriteConfig(userConfigPath, "[mcp_servers.unavailable_server]\nurl = \"https://example.invalid/mcp\"\n");

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (_, _) => Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(false, [])),
                CancellationToken.None);

        Assert.IsFalse(result.IsComplete);
        Assert.AreEqual(0, result.EnvironmentVariableNames.Count);
    }

    [TestMethod]
    public async Task ReadAsyncEnumeratesTopLevelInlineMcpServers()
    {
        WriteConfig(
            userConfigPath,
            "mcp_servers = { gateway = { url = \"https://gateway.example.invalid/mcp\", bearer_token_env_var = \"GATEWAY_TOKEN\" }, "
                + "\"corp/gateway\" = { url = \"https://corp.example.invalid/mcp\", bearer_token_env_var = \"CORP_TOKEN\" } }\n");
        var queriedNames = new ConcurrentBag<string>();

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (serverName, _) =>
                {
                    queriedNames.Add(serverName);
                    string[] names = serverName switch
                    {
                        "gateway" => ["GATEWAY_TOKEN"],
                        "corp/gateway" => ["CORP_TOKEN"],
                        _ => [],
                    };
                    return Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, names));
                },
                CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "gateway", "corp/gateway" }, queriedNames.ToArray());
        CollectionAssert.AreEquivalent(new[] { "GATEWAY_TOKEN", "CORP_TOKEN" }, result.EnvironmentVariableNames.ToArray());
        Assert.IsTrue(result.IsComplete);
    }

    [TestMethod]
    public async Task ReadAsyncQueriesQuotedServerNamesWithCodexSupportedPunctuation()
    {
        WriteConfig(userConfigPath, "[mcp_servers.\"corp:ops@gateway/path\"]\nurl = \"https://example.invalid/mcp\"\n");
        string? queriedName = null;

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (serverName, _) =>
                {
                    queriedName = serverName;
                    return Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, ["MCP_SERVER_TOKEN"]));
                },
                CancellationToken.None);

        Assert.AreEqual("corp:ops@gateway/path", queriedName);
        CollectionAssert.AreEqual(new[] { "MCP_SERVER_TOKEN" }, result.EnvironmentVariableNames.ToArray());
        Assert.IsTrue(result.IsComplete);
    }

    [TestMethod]
    public void GetConfigPathsResolvesRelativeCodexHomeAndIncludesSystemConfig()
    {
        const string relativeCodexHome = "codex-home-relative-to-workspace";
        string[] paths = McpEnvironmentVariableConfigReader.GetConfigPaths(
            projectDirectory,
            relativeCodexHome,
            temporaryRoot,
            temporaryRoot,
            includeSystemConfig: true).ToArray();

        Assert.Contains(Path.GetFullPath(Path.Combine(projectDirectory, relativeCodexHome, "config.toml")), paths);
        Assert.Contains(Path.Combine(temporaryRoot, "OpenAI", "Codex", "config.toml"), paths);
        Assert.Contains(projectConfigPath, paths);
    }

    [TestMethod]
    public async Task ReadAsyncAppliesOneDeadlineToConfigDiscovery()
    {
        var discoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDiscoveryToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var discoveryGate = new SemaphoreSlim(1, 1);
        Task<McpEnvironmentVariableConfigSnapshot> readTask =
            McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ =>
                {
                    discoveryEntered.TrySetResult();
                    allowDiscoveryToFinish.Task.GetAwaiter().GetResult();
                    discoveryReturned.TrySetResult();
                    return [];
                },
                (_, _) => Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, [])),
                CancellationToken.None,
                TimeSpan.FromMilliseconds(100),
                discoveryGate);

        await discoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        McpEnvironmentVariableConfigSnapshot result = await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        allowDiscoveryToFinish.TrySetResult();
        await discoveryReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(result.IsComplete);
    }

    [TestMethod]
    public async Task ReadAsyncDoesNotWaitForAnotherBlockedConfigDiscovery()
    {
        var discoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDiscoveryToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var discoveryGate = new SemaphoreSlim(1, 1);
        Task<McpEnvironmentVariableConfigSnapshot> firstRead =
            McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ =>
                {
                    discoveryEntered.TrySetResult();
                    allowDiscoveryToFinish.Task.GetAwaiter().GetResult();
                    return [];
                },
                (_, _) => Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, [])),
                CancellationToken.None,
                TimeSpan.FromSeconds(2),
                discoveryGate);

        await discoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool secondDiscoveryStarted = false;
        McpEnvironmentVariableConfigSnapshot secondResult =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                    projectDirectory,
                    _ =>
                    {
                        secondDiscoveryStarted = true;
                        return [];
                    },
                    (_, _) => Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, [])),
                    CancellationToken.None,
                    TimeSpan.FromSeconds(2),
                    discoveryGate)
                .WaitAsync(TimeSpan.FromMilliseconds(500));

        allowDiscoveryToFinish.TrySetResult();
        McpEnvironmentVariableConfigSnapshot firstResult = await firstRead.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(secondDiscoveryStarted);
        Assert.IsFalse(secondResult.IsComplete);
        Assert.IsTrue(firstResult.IsComplete);
    }

    [TestMethod]
    public async Task ReadAsyncAppliesTheDiscoveryDeadlineToUnresponsiveQueries()
    {
        WriteConfig(userConfigPath, "[mcp_servers.slow_server]\nurl = \"https://example.invalid/mcp\"\n");
        var queryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowQueryToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<McpEnvironmentVariableConfigSnapshot> readTask =
            McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                async (_, _) =>
                {
                    queryEntered.TrySetResult();
                    await allowQueryToFinish.Task.ConfigureAwait(false);
                    return new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, ["KNOWN_TOKEN"]);
                },
                CancellationToken.None,
                TimeSpan.FromMilliseconds(100));

        await queryEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        McpEnvironmentVariableConfigSnapshot result = await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        allowQueryToFinish.TrySetResult();

        Assert.IsFalse(result.IsComplete);
        Assert.AreEqual(0, result.EnvironmentVariableNames.Count);
    }

    [TestMethod]
    public async Task ReadAsyncKeepsKnownReferencesWhenEffectiveConfigIsIncomplete()
    {
        WriteConfig(userConfigPath, "[mcp_servers.gateway]\nurl = \"https://example.invalid/mcp\"\n");

        McpEnvironmentVariableConfigSnapshot result =
            await McpEnvironmentVariableConfigReader.ReadAsync(
                projectDirectory,
                _ => [userConfigPath],
                (_, _) => Task.FromResult(
                    new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(
                        true,
                        ["KNOWN_BEARER_TOKEN"],
                        IsComplete: false)),
                CancellationToken.None);

        Assert.IsFalse(result.IsComplete);
        CollectionAssert.AreEqual(new[] { "KNOWN_BEARER_TOKEN" }, result.EnvironmentVariableNames.ToArray());
    }

    [TestMethod]
    public void TryReadEnvironmentVariableNamesCollectsSupportedTransportReferences()
    {
        const string json = """
            {
              "enabled": true,
              "transport": {
                "bearer_token_env_var": "MCP_BEARER_TOKEN",
                "env_http_headers": {
                  "Authorization": "MCP_BEARER_TOKEN",
                  "X-Secondary": "MCP_SECONDARY_HEADER"
                },
                "http_headers_helper_env_vars": [
                  "MCP_HTTP_HELPER",
                  { "name": "MCP_MANAGED_HTTP_HELPER", "source": "managed" }
                ],
                "env_vars": [
                  { "name": "MCP_STDIO_LOCAL", "source": "local" },
                  { "name": "MCP_STDIO_MANAGED", "source": "managed" }
                ]
              }
            }
            """;

        bool succeeded = McpEnvironmentVariableConfigReader.TryReadEnvironmentVariableNames(
            json,
            out IReadOnlyList<string> names,
            out bool isComplete);

        Assert.IsTrue(succeeded);
        Assert.IsTrue(isComplete);
        CollectionAssert.AreEquivalent(
            new[] { "MCP_BEARER_TOKEN", "MCP_SECONDARY_HEADER", "MCP_HTTP_HELPER", "MCP_MANAGED_HTTP_HELPER", "MCP_STDIO_LOCAL" },
            names.ToArray());
    }

    [TestMethod]
    public void TryReadEnvironmentVariableNamesMarksRedactedHeaderHelperIncompleteAndKeepsKnownReferences()
    {
        const string json = """
            {
              "enabled": true,
              "transport": {
                "bearer_token_env_var": "MCP_BEARER_TOKEN",
                "http_headers_helper": "<redacted>"
              }
            }
            """;

        bool succeeded = McpEnvironmentVariableConfigReader.TryReadEnvironmentVariableNames(
            json,
            out IReadOnlyList<string> names,
            out bool isComplete);

        Assert.IsTrue(succeeded);
        Assert.IsFalse(isComplete, "The redacted helper command can depend on environment names unavailable in this CLI output.");
        CollectionAssert.AreEqual(new[] { "MCP_BEARER_TOKEN" }, names.ToArray());
    }

    [TestMethod]
    public void TryReadEnvironmentVariableNamesIgnoresDisabledServersAndRejectsMalformedJson()
    {
        bool disabledSucceeded = McpEnvironmentVariableConfigReader.TryReadEnvironmentVariableNames(
            "{\"enabled\":false,\"transport\":{\"bearer_token_env_var\":\"MCP_DISABLED_TOKEN\"}}",
            out IReadOnlyList<string> disabledNames);
        bool malformedSucceeded = McpEnvironmentVariableConfigReader.TryReadEnvironmentVariableNames("{", out IReadOnlyList<string> malformedNames);

        Assert.IsTrue(disabledSucceeded);
        Assert.AreEqual(0, disabledNames.Count);
        Assert.IsFalse(malformedSucceeded);
        Assert.AreEqual(0, malformedNames.Count);
    }

    private static void WriteConfig(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
