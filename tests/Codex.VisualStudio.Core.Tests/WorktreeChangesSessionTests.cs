using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

public sealed partial class CodexSessionServiceTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GetWorktreeChangesAsync_UsesSelectedThreadCwdFromNestedDirectory(bool trusted)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "codex-session-worktree-" + Guid.NewGuid().ToString("N"));
        string fallbackRoot = Path.Combine(tempRoot, "fallback-repo");
        string selectedRoot = Path.Combine(tempRoot, "thread-repo");
        string selectedNested = Path.Combine(selectedRoot, "src", "nested");
        try
        {
            Directory.CreateDirectory(fallbackRoot);
            Directory.CreateDirectory(selectedNested);
            RunWorktreeTestGit(fallbackRoot, "init", "--quiet");
            RunWorktreeTestGit(selectedRoot, "init", "--quiet");
            File.WriteAllText(Path.Combine(fallbackRoot, "fallback.txt"), "fallback");
            File.WriteAllText(Path.Combine(selectedRoot, "thread.txt"), "selected thread cwd");

            var connection = new RecordingConnection
            {
                Handler = (method, _) => method == "thread/read"
                    ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", cwd = selectedNested } })
                    : JsonSerializer.SerializeToElement(new { }),
            };
            await using CodexSessionService service = CreateService();
            await service.InitializeAsync(connection, Options(trusted ? tempRoot : fallbackRoot), CancellationToken.None);

            WorktreeChangesResult result = await service.GetWorktreeChangesAsync(
                CreateWorktreeChangesRequest(service, "thread-1"),
                CancellationToken.None);

            if (!trusted)
            {
                Assert.AreEqual(WorktreeChangesAvailability.Unavailable, result.Availability);
                return;
            }

            Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
            CollectionAssert.AreEqual(new[] { "thread.txt" }, result.Changes.Select(item => item.RelativePath).ToArray());
            Assert.AreEqual("thread-1", JsonSerializer.SerializeToElement(connection.Requests.Single(request => request.Method == "thread/read").Parameters).GetProperty("threadId").GetString());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("Git is not installed on this test host.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task GetWorktreeChangesAsync_UsesOptionsDirectoryWhenThreadIdIsMissing()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-session-worktree-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RunWorktreeTestGit(root, "init", "--quiet");
            File.WriteAllText(Path.Combine(root, "fallback.txt"), "fallback cwd");
            var connection = new RecordingConnection();
            await using CodexSessionService service = CreateService();
            await service.InitializeAsync(connection, Options(root), CancellationToken.None);

            WorktreeChangesResult result = await service.GetWorktreeChangesAsync(CreateWorktreeChangesRequest(service), CancellationToken.None);

            Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
            CollectionAssert.AreEqual(new[] { "fallback.txt" }, result.Changes.Select(item => item.RelativePath).ToArray());
            Assert.AreEqual(0, connection.Requests.Count(request => request.Method == "thread/read"));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("Git is not installed on this test host.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task GetWorktreeChangesAsync_RejectsMissingAndUnsafeThreadCwdBeforeGit()
    {
        foreach (string? cwd in new string?[] { null, "relative/workspace", CodexSessionService.RemoteWorkingDirectoryLabel })
        {
            var connection = new RecordingConnection
            {
                Handler = (method, _) => method == "thread/read"
                    ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", cwd } })
                    : JsonSerializer.SerializeToElement(new { }),
            };
            await using CodexSessionService service = CreateService();
            await service.InitializeAsync(connection, Options(Path.GetTempPath()), CancellationToken.None);

            WorktreeChangesResult result = await service.GetWorktreeChangesAsync(
                CreateWorktreeChangesRequest(service, "thread-1"),
                CancellationToken.None);

            Assert.AreEqual(WorktreeChangesAvailability.Unavailable, result.Availability, $"cwd '{cwd ?? "<missing>"}' must not reach local Git.");
            Assert.AreEqual(1, connection.Requests.Count(request => request.Method == "thread/read"));
        }
    }

    [TestMethod]
    public async Task GetWorktreeChangesAsync_RejectsRemoteBeforeThreadPathLookup()
    {
        var connection = new RecordingConnection
        {
            Handler = (method, _) => method == "thread/read"
                ? JsonSerializer.SerializeToElement(new { thread = new { id = "thread-1", cwd = "/remote/repo" } })
                : JsonSerializer.SerializeToElement(new { }),
        };
        await using CodexSessionService service = CreateService();
        await service.InitializeAsync(connection, Options(remote: true), CancellationToken.None);

        WorktreeChangesResult result = await service.GetWorktreeChangesAsync(
            CreateWorktreeChangesRequest(service, "thread-1"),
            CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Unavailable, result.Availability);
        Assert.AreEqual(0, connection.Requests.Count(request => request.Method == "thread/read"));
    }

    private static GetWorktreeChangesRequest CreateWorktreeChangesRequest(CodexSessionService service, string? threadId = null)
        => new()
        {
            ThreadId = threadId,
            StatePartitionFingerprint = service.StatePartitionFingerprint,
            OwnerGeneration = service.OwnerGeneration,
            ConnectionGeneration = service.ConnectionGeneration,
        };

    private static void RunWorktreeTestGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(startInfo) ?? throw new InvalidOperationException("Git could not be started.");
        string standardOutput = process.StandardOutput.ReadToEnd();
        string standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git setup failed with exit code {process.ExitCode}: {standardOutput} {standardError}");
        }
    }
}
