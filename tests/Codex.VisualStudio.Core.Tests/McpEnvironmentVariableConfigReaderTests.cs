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
            "[mcp_servers]\nproject_server = { url = \"https://project.example.invalid/mcp\" }\n\n");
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
    public async Task ReadAsyncMarksUnsupportedInlineMcpConfigurationIncomplete()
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
                    return Task.FromResult(new McpEnvironmentVariableConfigReader.McpServerConfigQueryResult(true, []));
                },
                CancellationToken.None);

        Assert.IsFalse(queriedNames.Contains("inline_server", StringComparer.Ordinal));
        Assert.IsFalse(result.IsComplete);
        Assert.AreEqual(0, result.EnvironmentVariableNames.Count);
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

        bool succeeded = McpEnvironmentVariableConfigReader.TryReadEnvironmentVariableNames(json, out IReadOnlyList<string> names);

        Assert.IsTrue(succeeded);
        CollectionAssert.AreEquivalent(
            new[] { "MCP_BEARER_TOKEN", "MCP_SECONDARY_HEADER", "MCP_HTTP_HELPER", "MCP_MANAGED_HTTP_HELPER", "MCP_STDIO_LOCAL" },
            names.ToArray());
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
