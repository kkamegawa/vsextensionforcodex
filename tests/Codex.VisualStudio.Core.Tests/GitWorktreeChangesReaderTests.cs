using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class GitWorktreeChangesReaderTests
{
    [TestMethod]
    public void ParseStatus_PreservesGroupsRenamesAndPathsWithSpaces()
    {
        const string output = "M  src/staged.cs\0 M src/unstaged.cs\0MM src/both.cs\0?? src/new file.cs\0R  src/renamed file.cs\0src/old file.cs\0";

        IReadOnlyList<WorktreeChangeItem>? changes = GitWorktreeChangesReader.ParseStatus(output);

        Assert.IsNotNull(changes);
        Assert.AreEqual(6, changes.Count);
        Assert.IsTrue(changes.Any(item => item.Category == WorktreeChangeCategory.Staged && item.RelativePath == "src/both.cs"));
        Assert.IsTrue(changes.Any(item => item.Category == WorktreeChangeCategory.Unstaged && item.RelativePath == "src/both.cs"));
        Assert.IsTrue(changes.Any(item => item.Category == WorktreeChangeCategory.Untracked && item.RelativePath == "src/new file.cs"));
        WorktreeChangeItem rename = changes.Single(item => item.Category == WorktreeChangeCategory.Staged && item.RelativePath == "src/renamed file.cs");
        Assert.AreEqual("src/old file.cs", rename.PreviousRelativePath);
        Assert.AreEqual("Renamed", rename.ChangeKind);
    }

    [TestMethod]
    public void ParseStatus_HandlesNestedRepositoriesAndRenameCategoriesIndependently()
    {
        IReadOnlyList<WorktreeChangeItem>? changes = GitWorktreeChangesReader.ParseStatus(
            "?? nested/\0RM new name.cs\0old name.cs\0 R working name.cs\0old working name.cs\0 M tracked.cs\0");

        Assert.IsNotNull(changes);
        Assert.AreEqual(4, changes.Count);
        Assert.IsFalse(changes.Any(item => item.RelativePath == "nested/"));
        WorktreeChangeItem stagedRename = changes.Single(item => item.Category == WorktreeChangeCategory.Staged && item.RelativePath == "new name.cs");
        WorktreeChangeItem unstagedModifiedRename = changes.Single(item => item.Category == WorktreeChangeCategory.Unstaged && item.RelativePath == "new name.cs");
        WorktreeChangeItem unstagedRename = changes.Single(item => item.Category == WorktreeChangeCategory.Unstaged && item.RelativePath == "working name.cs");
        Assert.AreEqual("old name.cs", stagedRename.PreviousRelativePath);
        Assert.IsNull(unstagedModifiedRename.PreviousRelativePath);
        Assert.AreEqual("old working name.cs", unstagedRename.PreviousRelativePath);
        Assert.IsNull(GitWorktreeChangesReader.ParseStatus("?? ../escape/\0 M tracked.cs\0"));
    }

    [TestMethod]
    public void GetWorktreeChangesRequest_OptsIntoDataContractSerializationForEverySelectionField()
    {
        Type requestType = typeof(GetWorktreeChangesRequest);
        Assert.IsTrue(Attribute.IsDefined(requestType, typeof(System.Runtime.Serialization.DataContractAttribute)));
        foreach (string propertyName in new[]
        {
            nameof(GetWorktreeChangesRequest.ThreadId),
            nameof(GetWorktreeChangesRequest.Category),
            nameof(GetWorktreeChangesRequest.RelativePath),
        })
        {
            Assert.IsTrue(Attribute.IsDefined(
                requestType.GetProperty(propertyName)!,
                typeof(System.Runtime.Serialization.DataMemberAttribute)),
                $"{propertyName} must be part of the serialized Worker request.");
        }
    }

    [TestMethod]
    [DataRow("../outside.cs")]
    [DataRow("/absolute/file.cs")]
    [DataRow("src/../outside.cs")]
    [DataRow("src/./file.cs")]
    public void IsSafeRelativePath_RejectsRootedAndTraversalPaths(string path)
        => Assert.IsFalse(GitWorktreeChangesReader.IsSafeRelativePath(path));

    [TestMethod]
    public void IsSafeRelativePath_UsesHostPathSeparators()
    {
        const string backslashPath = "dir\\file.cs";
        const string driveLikePosixPath = "C:/folder/file.cs";

        Assert.IsTrue(GitWorktreeChangesReader.IsSafeRelativePath(backslashPath));
        Assert.AreEqual(!OperatingSystem.IsWindows(), GitWorktreeChangesReader.IsSafeRelativePath(driveLikePosixPath));
        Assert.AreEqual(!OperatingSystem.IsWindows(), GitWorktreeChangesReader.IsSafeRelativePath("\\\\server\\share\\file.cs"));
    }

    [TestMethod]
    public void ParseStatus_PreservesPosixBackslashFilename()
    {
        IReadOnlyList<WorktreeChangeItem>? changes = GitWorktreeChangesReader.ParseStatus("?? dir\\file.txt\0");

        Assert.IsNotNull(changes);
        Assert.AreEqual(OperatingSystem.IsWindows() ? "dir/file.txt" : "dir\\file.txt", changes.Single().RelativePath);
    }

    [TestMethod]
    public async Task ReadAsync_UsesPinnedWorktreeAndRelativePathSpec()
    {
        string root = Path.GetTempPath();
        string gitDirectory = Path.Combine(root, ".git");
        var invocations = new List<(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory)>();
        BoundedProcessRun run = (fileName, arguments, workingDirectory, _, _) =>
        {
            invocations.Add((fileName, arguments.ToArray(), workingDirectory));
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? gitDirectory + Environment.NewLine
                    : arguments.Contains("config", StringComparer.Ordinal)
                        ? string.Empty
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? " M src/with spaces.cs\0"
                        : "diff --git a/src/with spaces.cs b/src/with spaces.cs\n";
            int? exitCode = arguments.Contains("diff", StringComparer.Ordinal) ? 1 : 0;
            return Task.FromResult(new BoundedProcessResult(exitCode, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(
            root,
            WorktreeChangeCategory.Unstaged,
            "src/with spaces.cs",
            CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
        Assert.AreEqual("src/with spaces.cs", result.SelectedRelativePath);
        Assert.IsTrue(result.SelectedDiff!.Contains("src/with spaces.cs", StringComparison.Ordinal));
        Assert.AreEqual(5, invocations.Count);
        Assert.IsTrue(invocations.Skip(3).All(call => call.WorkingDirectory == root));
        Assert.IsTrue(invocations.Skip(3).All(call => call.Arguments.Contains(gitDirectory, StringComparer.Ordinal)));
        Assert.IsTrue(invocations[^1].Arguments.Contains("--no-relative", StringComparer.Ordinal));
        Assert.IsTrue(invocations[^1].Arguments.Contains("--no-textconv", StringComparer.Ordinal));
        Assert.IsTrue(invocations[^1].Arguments.Contains("--literal-pathspecs", StringComparer.Ordinal));
        Assert.IsTrue(invocations[3].Arguments.Contains("--ignore-submodules=all", StringComparer.Ordinal));
        Assert.IsTrue(invocations[^1].Arguments.Contains("--ignore-submodules=all", StringComparer.Ordinal));
        Assert.AreEqual("src/with spaces.cs", invocations[^1].Arguments[^1]);
        Assert.IsTrue(invocations.All(call => call.FileName == "git"));
    }

    [TestMethod]
    public async Task ReadAsync_RenameDiffUsesBothLiteralPaths()
    {
        string root = Path.GetTempPath();
        var invocations = new List<IReadOnlyList<string>>();
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            invocations.Add(arguments.ToArray());
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? Path.Combine(root, ".git") + Environment.NewLine
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? "R  new name.cs\0old name.cs\0"
                        : "diff --git a/old name.cs b/new name.cs\nrename from old name.cs\nrename to new name.cs\n";
            return Task.FromResult(new BoundedProcessResult(0, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(root, WorktreeChangeCategory.Staged, "new name.cs", CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
        IReadOnlyList<string> diffArguments = invocations[^1];
        int separator = Array.IndexOf(diffArguments.ToArray(), "--");
        Assert.IsTrue(separator >= 0);
        CollectionAssert.AreEqual(new[] { "new name.cs", "old name.cs" }, diffArguments.Skip(separator + 1).ToArray());
        Assert.IsTrue(diffArguments.Contains("--no-textconv", StringComparer.Ordinal));
        Assert.IsTrue(diffArguments.Contains("--ignore-submodules=all", StringComparer.Ordinal));
    }

    [TestMethod]
    public async Task ReadAsync_PreservesChangesWhenSelectedDiffFails()
    {
        string root = Path.GetTempPath();
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? Path.Combine(root, ".git") + Environment.NewLine
                    : arguments.Contains("config", StringComparer.Ordinal)
                        ? string.Empty
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? " M src/retained.cs\0"
                        : string.Empty;
            int exitCode = arguments.Contains("diff", StringComparer.Ordinal) ? 128 : 0;
            return Task.FromResult(new BoundedProcessResult(exitCode, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(
            root,
            WorktreeChangeCategory.Unstaged,
            "src/retained.cs",
            CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
        Assert.AreEqual(1, result.Changes.Count);
        Assert.AreEqual("src/retained.cs", result.Changes.Single().RelativePath);
        Assert.AreEqual("src/retained.cs", result.SelectedRelativePath);
        Assert.AreEqual("The selected diff is unavailable.", result.SelectedDiff);

        BoundedProcessRun timeoutRun = (fileName, arguments, directory, timeout, cancellationToken)
            => arguments.Contains("diff", StringComparer.Ordinal)
                ? Task.FromResult(new BoundedProcessResult(null, string.Empty, string.Empty, TimedOut: true))
                : run(fileName, arguments, directory, timeout, cancellationToken);
        WorktreeChangesResult timedOut = await new GitWorktreeChangesReader(timeoutRun).ReadAsync(
            root,
            WorktreeChangeCategory.Unstaged,
            "src/retained.cs",
            CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, timedOut.Availability);
        Assert.AreEqual(1, timedOut.Changes.Count);
        Assert.AreEqual("Git did not respond before the timeout.", timedOut.SelectedDiff);
    }

    [TestMethod]
    public async Task ReadAsync_TruncatesDiffWithoutSplittingSurrogatePair()
    {
        string root = Path.GetTempPath();
        string output = new string('a', GitWorktreeChangesReader.MaximumDiffCharacters - 1) + "😀";
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? Path.Combine(root, ".git") + Environment.NewLine
                    : arguments.Contains("config", StringComparer.Ordinal)
                        ? string.Empty
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? " M emoji.txt\0"
                        : output;
            return Task.FromResult(new BoundedProcessResult(arguments.Contains("diff", StringComparer.Ordinal) ? 1 : 0, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(root, WorktreeChangeCategory.Unstaged, "emoji.txt", CancellationToken.None);

        Assert.IsTrue(result.DiffWasTruncated);
        Assert.IsNotNull(result.SelectedDiff);
        string selectedDiff = result.SelectedDiff!;
        int markerIndex = selectedDiff.IndexOf(Environment.NewLine + "Diff truncated.", StringComparison.Ordinal);
        Assert.IsTrue(markerIndex >= 0);
        string prefix = selectedDiff[..markerIndex];
        Assert.AreEqual(GitWorktreeChangesReader.MaximumDiffCharacters - 1, prefix.Length);
        Assert.IsFalse(char.IsHighSurrogate(prefix[^1]));
    }

    [TestMethod]
    public async Task ReadAsync_RejectsSelectedPathNotInFreshStatus()
    {
        string root = Path.GetTempPath();
        int calls = 0;
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            calls++;
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? Path.Combine(root, ".git") + Environment.NewLine
                    : arguments.Contains("config", StringComparer.Ordinal)
                        ? string.Empty
                    : " M actual.cs\0";
            return Task.FromResult(new BoundedProcessResult(0, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(root, WorktreeChangeCategory.Unstaged, "forged.cs", CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Unavailable, result.Availability);
        Assert.AreEqual(4, calls);
        Assert.IsNull(result.SelectedDiff);
    }

    [TestMethod]
    public async Task ReadAsync_UntrackedDiffUsesPlatformNullDevice()
    {
        string root = Path.GetTempPath();
        var invocations = new List<IReadOnlyList<string>>();
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            invocations.Add(arguments.ToArray());
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? Path.Combine(root, ".git") + Environment.NewLine
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? "?? new file.txt\0"
                        : "diff --git a/NUL b/new file.txt\n";
            int? exitCode = arguments.Contains("diff", StringComparer.Ordinal) ? 1 : 0;
            return Task.FromResult(new BoundedProcessResult(exitCode, response, string.Empty, TimedOut: false));
        };
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(root, WorktreeChangeCategory.Untracked, "new file.txt", CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
        IReadOnlyList<string> diffArguments = invocations[^1];
        Assert.IsTrue(diffArguments.Contains("--no-index", StringComparer.Ordinal));
        Assert.IsTrue(diffArguments.Contains("--no-textconv", StringComparer.Ordinal));
        Assert.IsTrue(diffArguments.Contains("--ignore-submodules=all", StringComparer.Ordinal));
        Assert.IsTrue(diffArguments.Contains(OperatingSystem.IsWindows() ? "NUL" : "/dev/null", StringComparer.Ordinal));
        Assert.AreEqual("new file.txt", diffArguments[^1]);
    }

    [TestMethod]
    public async Task ReadAsync_ReturnsUnavailableWhenGitCannotResolveRepository()
    {
        BoundedProcessRun run = (_, _, _, _, _) => Task.FromResult(
            new BoundedProcessResult(128, string.Empty, string.Empty, TimedOut: false));
        var reader = new GitWorktreeChangesReader(run);

        WorktreeChangesResult result = await reader.ReadAsync(Path.GetTempPath(), null, null, CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Unavailable, result.Availability);
        Assert.AreEqual("The active directory is not a Git worktree.", result.UnavailableReason);
    }

    [TestMethod]
    public async Task ReadAsync_ExplainsStatusTimeoutAndOutputLimits()
    {
        string root = Path.GetTempPath();
        string gitDirectory = Path.Combine(root, ".git");

        async Task<WorktreeChangesResult> ReadWithStatus(BoundedProcessResult status)
        {
            BoundedProcessRun run = (_, arguments, _, _, _) => Task.FromResult(
                arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                    ? new BoundedProcessResult(0, root + Environment.NewLine, string.Empty, false)
                    : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                        ? new BoundedProcessResult(0, gitDirectory + Environment.NewLine, string.Empty, false)
                        : arguments.Contains("config", StringComparer.Ordinal)
                            ? new BoundedProcessResult(0, string.Empty, string.Empty, false)
                            : status);
            return await new GitWorktreeChangesReader(run).ReadAsync(
                root,
                null,
                null,
                CancellationToken.None);
        }

        WorktreeChangesResult timeout = await ReadWithStatus(new BoundedProcessResult(null, string.Empty, string.Empty, true));
        Assert.AreEqual(WorktreeChangesAvailability.Unavailable, timeout.Availability);
        Assert.AreEqual("Git status did not respond before the timeout.", timeout.UnavailableReason);

        WorktreeChangesResult oversized = await ReadWithStatus(new BoundedProcessResult(
            0, new string('x', 4 * 1024 * 1024), string.Empty, false));
        Assert.AreEqual(WorktreeChangesAvailability.Unavailable, oversized.Availability);
        Assert.AreEqual("Git status output exceeds the review size limit.", oversized.UnavailableReason);

        string tooManyRecords = string.Concat(Enumerable.Repeat("?? file.cs\0", 501));
        WorktreeChangesResult tooMany = await ReadWithStatus(new BoundedProcessResult(0, tooManyRecords, string.Empty, false));
        Assert.AreEqual(WorktreeChangesAvailability.Available, tooMany.Availability);
        Assert.AreEqual(501, tooMany.TotalCount);
        Assert.HasCount(500, tooMany.Changes);
    }

    [TestMethod]
    public async Task ReadAsync_ShowsFirstFiveHundredChangesWhenStatusExceedsPreviousOutputLimit()
    {
        string root = Path.GetTempPath();
        string gitDirectory = Path.Combine(root, ".git");
        string path = new string('a', 450);
        string manyChanges = string.Concat(Enumerable.Range(0, 10_000)
            .Select(index => $"?? {index:D4}-{path}\0"));
        Assert.IsTrue(manyChanges.Length > 4 * 1024 * 1024);
        string capturedStatus = manyChanges[..(4 * 1024 * 1024)];
        BoundedProcessRun run = (_, arguments, _, _, _) =>
        {
            string response = arguments.Contains("--show-toplevel", StringComparer.Ordinal)
                ? root + Environment.NewLine
                : arguments.Contains("--absolute-git-dir", StringComparer.Ordinal)
                    ? gitDirectory + Environment.NewLine
                    : arguments.Contains("config", StringComparer.Ordinal)
                        ? string.Empty
                    : arguments.Contains("status", StringComparer.Ordinal)
                        ? capturedStatus
                        : string.Empty;
            var result = new BoundedProcessResult(0, response, string.Empty, TimedOut: false);
            return Task.FromResult(arguments.Contains("status", StringComparer.Ordinal)
                ? result with { StandardOutputTruncated = true }
                : result);
        };

        WorktreeChangesResult result = await new GitWorktreeChangesReader(run).ReadAsync(
            root,
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
        Assert.AreEqual(500, result.TotalCount, "Truncated status reports the number of visible changes as a lower bound.");
        Assert.HasCount(500, result.Changes);
        Assert.IsTrue(result.HasMoreChanges);
    }

    [TestMethod]
    public async Task ReadAsync_PropagatesCancellationToTheGitProcess()
    {
        var runStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BoundedProcessRun run = async (_, _, _, _, cancellationToken) =>
        {
            runStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new BoundedProcessResult(0, string.Empty, string.Empty, TimedOut: false);
        };
        var reader = new GitWorktreeChangesReader(run);
        using var cancellation = new CancellationTokenSource();
        Task<WorktreeChangesResult> read = reader.ReadAsync(Path.GetTempPath(), null, null, cancellation.Token);

        await runStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try
        {
            await read;
            Assert.Fail("The canceled Git lookup should propagate cancellation.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    public async Task ReadAsync_RealRepositoryFromNestedDirectoryReadsGroupedChangesAndLiteralPath()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-worktree-changes-" + Guid.NewGuid().ToString("N"));
        string? linkedRoot = null;
        Directory.CreateDirectory(root);
        try
        {
            try
            {
                RunGit(root, "init", "--quiet");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Inconclusive("Git is not installed on this test host.");
            }

            RunGit(root, "config", "user.name", "Worktree Test");
            RunGit(root, "config", "user.email", "worktree@example.invalid");
            RunGit(root, "config", "diff.relative", "true");
            Write(root, "both.cs", "base\n");
            Write(root, "deleted.cs", "delete me\n");
            Write(root, "old name.cs", "rename me\n");
            RunGit(root, "add", "both.cs", "deleted.cs", "old name.cs");
            RunGit(root, "commit", "--quiet", "-m", "initial");

            linkedRoot = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-linked");
            RunGit(root, "worktree", "add", "--quiet", "--detach", linkedRoot, "HEAD");
            string linkedNested = Path.Combine(linkedRoot, "src", "nested");
            Directory.CreateDirectory(linkedNested);
            Write(linkedRoot, "linked change.cs", "linked worktree content\n");
            var reader = new GitWorktreeChangesReader();
            WorktreeChangesResult linkedStatus = await reader.ReadAsync(linkedNested, null, null, CancellationToken.None);
            Assert.AreEqual(WorktreeChangesAvailability.Available, linkedStatus.Availability, linkedStatus.UnavailableReason);
            Assert.IsTrue(linkedStatus.Changes.Any(item => item.Category == WorktreeChangeCategory.Untracked && item.RelativePath == "linked change.cs"));

            Write(root, "both.cs", "staged version\n");
            RunGit(root, "add", "both.cs");
            Write(root, "both.cs", "unstaged version\n");
            File.Delete(Path.Combine(root, "deleted.cs"));
            RunGit(root, "mv", "old name.cs", "new name.cs");
            Write(root, "new file.txt", "untracked content\n");
            string nested = Path.Combine(root, "src", "nested");
            Directory.CreateDirectory(nested);

            WorktreeChangesResult status = await reader.ReadAsync(nested, null, null, CancellationToken.None);

            Assert.AreEqual(WorktreeChangesAvailability.Available, status.Availability);
            Assert.IsTrue(status.Changes.Any(item => item.Category == WorktreeChangeCategory.Staged && item.RelativePath == "both.cs"));
            Assert.IsTrue(status.Changes.Any(item => item.Category == WorktreeChangeCategory.Unstaged && item.RelativePath == "both.cs"));
            Assert.IsTrue(status.Changes.Any(item => item.Category == WorktreeChangeCategory.Unstaged && item.RelativePath == "deleted.cs" && item.ChangeKind == "Deleted"));
            Assert.IsTrue(status.Changes.Any(item => item.Category == WorktreeChangeCategory.Staged && item.RelativePath == "new name.cs" && item.PreviousRelativePath == "old name.cs"));

            WorktreeChangesResult untracked = await reader.ReadAsync(nested, WorktreeChangeCategory.Untracked, "new file.txt", CancellationToken.None);
            Assert.IsTrue(untracked.SelectedDiff!.Contains("untracked content", StringComparison.Ordinal));

            if (!OperatingSystem.IsWindows())
            {
                string literalPath = ":(glob)*.cs";
                Write(root, literalPath, "literal pathspec\n");
                WorktreeChangesResult afterLiteralPath = await reader.ReadAsync(nested, null, null, CancellationToken.None);
                Assert.IsTrue(afterLiteralPath.Changes.Any(item => item.Category == WorktreeChangeCategory.Untracked && item.RelativePath == literalPath));
                WorktreeChangesResult literalDiff = await reader.ReadAsync(nested, WorktreeChangeCategory.Untracked, literalPath, CancellationToken.None);
                Assert.IsTrue(literalDiff.SelectedDiff!.Contains("literal pathspec", StringComparison.Ordinal));
            }
        }
        finally
        {
            if (linkedRoot is not null && Directory.Exists(linkedRoot))
            {
                DeleteTemporaryGitDirectory(linkedRoot);
            }

            if (Directory.Exists(root))
            {
                DeleteTemporaryGitDirectory(root);
            }
        }
    }

    [TestMethod]
    public async Task ReadAsync_DoesNotRunRepositoryConfiguredContentFilters()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-worktree-filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            try
            {
                RunGit(root, "init", "--quiet");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Inconclusive("Git is not installed on this test host.");
            }

            RunGit(root, "config", "user.name", "Worktree Filter Test");
            RunGit(root, "config", "user.email", "worktree-filter@example.invalid");
            Write(root, ".gitattributes", "*.txt filter=codexProbe\n");
            Write(root, "sample.txt", "baseline content\n");
            RunGit(root, "add", ".gitattributes", "sample.txt");
            RunGit(root, "commit", "--quiet", "-m", "initial");
            RunGit(root, "config", "filter.codexProbe.clean", "echo clean > filter-clean-ran.txt; cat");
            RunGit(root, "config", "filter.codexProbe.process", "echo process > filter-process-ran.txt; exit 0");
            Write(root, "sample.txt", "changed content\n");

            var reader = new GitWorktreeChangesReader();
            WorktreeChangesResult result = await reader.ReadAsync(root, WorktreeChangeCategory.Unstaged, "sample.txt", CancellationToken.None);

            Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
            Assert.IsTrue(result.SelectedDiff!.Contains("changed content", StringComparison.Ordinal));
            Assert.IsFalse(File.Exists(Path.Combine(root, "filter-clean-ran.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "filter-process-ran.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                DeleteTemporaryGitDirectory(root);
            }
        }
    }

    [TestMethod]
    public async Task ReadAsync_DoesNotRunFiltersConfiguredOnlyInsideSubmodules()
    {
        string root = Path.Combine(Path.GetTempPath(), "codex-worktree-submodule-" + Guid.NewGuid().ToString("N"));
        string parent = Path.Combine(root, "parent");
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(source);
        try
        {
            try
            {
                RunGit(parent, "init", "--quiet");
                RunGit(source, "init", "--quiet");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Inconclusive("Git is not installed on this test host.");
            }

            RunGit(source, "config", "user.name", "Worktree Filter Test");
            RunGit(source, "config", "user.email", "worktree-filter@example.invalid");
            Write(source, ".gitattributes", "*.txt filter=codexProbe\n");
            Write(source, "sample.txt", "baseline content\n");
            RunGit(source, "add", ".gitattributes", "sample.txt");
            RunGit(source, "commit", "--quiet", "-m", "initial");

            RunGit(parent, "config", "user.name", "Worktree Filter Test");
            RunGit(parent, "config", "user.email", "worktree-filter@example.invalid");
            RunGit(parent, "-c", "protocol.file.allow=always", "submodule", "add", "--quiet", source, "nested");
            string nested = Path.Combine(parent, "nested");
            RunGit(nested, "config", "filter.codexProbe.clean", "echo clean > filter-clean-ran.txt; cat");
            RunGit(nested, "config", "filter.codexProbe.process", "echo process > filter-process-ran.txt; exit 0");
            Write(nested, "sample.txt", "changed content\n");

            var reader = new GitWorktreeChangesReader();
            WorktreeChangesResult result = await reader.ReadAsync(parent, category: null, relativePath: null, CancellationToken.None);

            Assert.AreEqual(WorktreeChangesAvailability.Available, result.Availability);
            Assert.IsFalse(File.Exists(Path.Combine(nested, "filter-clean-ran.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(nested, "filter-process-ran.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                DeleteTemporaryGitDirectory(root);
            }
        }
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.fsmonitor=false");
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

    private static void Write(string root, string relativePath, string content)
    {
        string fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllText(fullPath, content);
    }

    private static void DeleteTemporaryGitDirectory(string root)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            FileAttributes attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        foreach (string directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
        {
            FileAttributes attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(directory, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(root, recursive: true);
    }
}
