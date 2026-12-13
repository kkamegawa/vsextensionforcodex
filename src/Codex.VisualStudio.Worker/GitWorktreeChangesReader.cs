using System.ComponentModel;
using System.IO;
using System.Text;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

/// <summary>Reads bounded, read-only Git status and diffs for the active worktree.</summary>
internal sealed class GitWorktreeChangesReader
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(5);
    private const int MaximumChanges = 500;
    private const int MaximumStatusCharacters = 4 * 1024 * 1024;
    private const int MaximumFilterConfigurationCharacters = 64 * 1024;
    private const int MaximumFilterDrivers = 64;
    private const int MaximumRelativePathLength = 1024;
    internal const int MaximumDiffCharacters = 64 * 1024;
    private readonly BoundedProcessRun run;

    public GitWorktreeChangesReader(BoundedProcessRun? run = null)
    {
        this.run = run ?? BoundedProcessRunner.RunAsync;
    }

    public async Task<WorktreeChangesResult> ReadAsync(
        string workingDirectory,
        WorktreeChangeCategory? category,
        string? relativePath,
        CancellationToken cancellationToken)
    {
        if (!TryValidateSelection(category, relativePath, out string? validationFailure))
        {
            return Unavailable(validationFailure!);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
            {
                return Unavailable("The active working directory is unavailable.");
            }

            BoundedProcessResult rootResult = await RunGitAsync(
                workingDirectory,
                ["rev-parse", "--show-toplevel"],
                cancellationToken).ConfigureAwait(false);
            if (rootResult.ExitCode != 0 || rootResult.TimedOut)
            {
                return Unavailable(rootResult.TimedOut ? "Git did not respond before the timeout." : "The active directory is not a Git worktree.");
            }

            string worktreeRoot = rootResult.StandardOutput.TrimEnd('\r', '\n');
            if (!IsSafeDirectory(worktreeRoot))
            {
                return Unavailable("Git returned an invalid worktree root.");
            }

            BoundedProcessResult gitDirectoryResult = await RunGitAsync(
                worktreeRoot,
                ["rev-parse", "--absolute-git-dir"],
                cancellationToken).ConfigureAwait(false);
            if (gitDirectoryResult.ExitCode != 0 || gitDirectoryResult.TimedOut)
            {
                return Unavailable("Git could not resolve the active worktree metadata.");
            }

            string gitDirectory = gitDirectoryResult.StandardOutput.TrimEnd('\r', '\n');
            if (!IsSafeDirectory(gitDirectory))
            {
                return Unavailable("Git returned invalid worktree metadata.");
            }

            IReadOnlyList<string>? filterOverrides = await ReadFilterOverridesAsync(worktreeRoot, gitDirectory, cancellationToken).ConfigureAwait(false);
            if (filterOverrides is null)
            {
                return Unavailable("Git filters could not be safely disabled for this worktree.");
            }

            StatusReadResult status = await ReadStatusAsync(worktreeRoot, gitDirectory, filterOverrides, cancellationToken).ConfigureAwait(false);
            if (status.Changes is null)
            {
                return Unavailable(status.UnavailableReason!);
            }

            var result = new WorktreeChangesResult
            {
                IsSupported = true,
                Availability = status.Changes.Count == 0 ? WorktreeChangesAvailability.Empty : WorktreeChangesAvailability.Available,
                Changes = status.Changes,
                TotalCount = status.TotalCount,
                HasMoreChanges = status.HasMoreChanges,
            };

            if (relativePath is null)
            {
                return result;
            }

            WorktreeChangeItem? selected = status.Changes.FirstOrDefault(item =>
                item.Category == category
                && string.Equals(item.RelativePath, relativePath, StringComparison.Ordinal));
            if (selected is null)
            {
                return Unavailable("The selected file is no longer part of the active worktree changes.");
            }

            BoundedProcessResult diff = await ReadDiffAsync(worktreeRoot, gitDirectory, selected, filterOverrides, cancellationToken).ConfigureAwait(false);
            if (diff.TimedOut || diff.ExitCode is not (0 or 1))
            {
                result.SelectedRelativePath = selected.RelativePath;
                result.SelectedDiff = diff.TimedOut
                    ? "Git did not respond before the timeout."
                    : "The selected diff is unavailable.";
                return result;
            }

            bool truncated = diff.StandardOutput.Length > MaximumDiffCharacters;
            int visibleDiffLength = MaximumDiffCharacters;
            if (truncated
                && char.IsHighSurrogate(diff.StandardOutput[visibleDiffLength - 1])
                && char.IsLowSurrogate(diff.StandardOutput[visibleDiffLength]))
            {
                visibleDiffLength--;
            }
            result.SelectedRelativePath = selected.RelativePath;
            result.SelectedDiff = truncated
                ? diff.StandardOutput[..visibleDiffLength] + Environment.NewLine + "Diff truncated."
                : diff.StandardOutput;
            result.DiffWasTruncated = truncated;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            WorkerDiagnostics.Write($"Worktree change lookup was unavailable ({ex.GetType().Name}).");
            return Unavailable("Git is unavailable for the active worktree.");
        }
    }

    internal static IReadOnlyList<WorktreeChangeItem>? ParseStatus(string output)
        => ParseStatus(output, out _, stopAfterMaximumChanges: false);

    private static List<WorktreeChangeItem>? ParseStatus(
        string output,
        out int totalCount,
        bool stopAfterMaximumChanges)
    {
        totalCount = 0;
        string[] records = output.Split('\0');
        var changes = new List<WorktreeChangeItem>();
        for (int index = 0; index < records.Length && records[index].Length > 0; index++)
        {
            string record = records[index];
            if (record.Length < 4 || record[2] != ' ')
            {
                return null;
            }

            char staged = record[0];
            char unstaged = record[1];
            string path = NormalizeGitPath(record[3..]);
            bool isUntracked = staged == '?' && unstaged == '?';
            if (isUntracked && path.Length > 0 && path[^1] == '/')
            {
                // Porcelain reports nested repositories and submodule directories as `?? path/`.
                // They are not file entries, and exposing one must not invalidate other changes.
                if (!IsSafeRelativePath(path[..^1]))
                {
                    return null;
                }

                continue;
            }

            string? previousPath = null;
            if (staged is 'R' or 'C' || unstaged is 'R' or 'C')
            {
                if (index + 1 >= records.Length || records[index + 1].Length == 0)
                {
                    return null;
                }

                previousPath = NormalizeGitPath(records[++index]);
            }

            if (!IsSafeRelativePath(path) || previousPath is not null && !IsSafeRelativePath(previousPath))
            {
                return null;
            }

            if (isUntracked)
            {
                changes.Add(new WorktreeChangeItem
                {
                    Category = WorktreeChangeCategory.Untracked,
                    RelativePath = path,
                    ChangeKind = "Untracked",
                });
            }
            else
            {
                if (staged != ' ')
                {
                    changes.Add(new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Staged,
                        RelativePath = path,
                        PreviousRelativePath = staged is 'R' or 'C' ? previousPath : null,
                        ChangeKind = DescribeChange(staged),
                    });
                }

                if (unstaged != ' ')
                {
                    changes.Add(new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Unstaged,
                        RelativePath = path,
                        PreviousRelativePath = staged == ' ' && (unstaged is 'R' or 'C') ? previousPath : null,
                        ChangeKind = DescribeChange(unstaged),
                    });
                }
            }

            if (stopAfterMaximumChanges && changes.Count >= MaximumChanges)
            {
                if (changes.Count > MaximumChanges)
                {
                    changes.RemoveRange(MaximumChanges, changes.Count - MaximumChanges);
                }

                totalCount = MaximumChanges;
                return changes;
            }

            if (changes.Count > MaximumChanges)
            {
                totalCount += changes.Count - MaximumChanges;
                changes.RemoveRange(MaximumChanges, changes.Count - MaximumChanges);
            }
        }

        totalCount += changes.Count;
        return changes;
    }

    internal static IReadOnlyList<string> BuildStatusArguments(string gitDirectory, string worktreeRoot)
        => BuildScopedArguments(gitDirectory, worktreeRoot,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--find-renames", "--ignore-submodules=all"]);

    private async Task<StatusReadResult> ReadStatusAsync(
        string worktreeRoot,
        string gitDirectory,
        IReadOnlyList<string> filterOverrides,
        CancellationToken cancellationToken)
    {
        BoundedProcessResult status = await RunGitAsync(
            worktreeRoot,
            BuildStatusArguments(gitDirectory, worktreeRoot),
            filterOverrides,
            cancellationToken).ConfigureAwait(false);
        if (status.TimedOut)
        {
            return new(null, "Git status did not respond before the timeout.");
        }

        if (status.StandardOutput.Length >= MaximumStatusCharacters && !status.StandardOutputTruncated)
        {
            return new(null, "Git status output exceeds the review size limit.");
        }

        if (status.ExitCode != 0)
        {
            return new(null, "Git status is unavailable.");
        }

        string output = status.StandardOutput;
        if (status.StandardOutputTruncated)
        {
            int lastCompleteRecord = output.LastIndexOf('\0');
            if (lastCompleteRecord < 0)
            {
                return new(null, "Git status output was truncated before a complete change could be read.");
            }

            output = output[..(lastCompleteRecord + 1)];
        }

        List<WorktreeChangeItem>? changes = ParseStatus(
            output,
            out int totalCount,
            stopAfterMaximumChanges: status.StandardOutputTruncated);
        if (changes is null)
        {
            return new(null, "Git returned invalid worktree status.");
        }

        if (status.StandardOutputTruncated && changes.Count < MaximumChanges)
        {
            return new(null, "Git status output was truncated before 500 safe changes could be listed.");
        }

        return new(changes, null, totalCount, status.StandardOutputTruncated);
    }

    private sealed record StatusReadResult(
        List<WorktreeChangeItem>? Changes,
        string? UnavailableReason,
        int TotalCount = 0,
        bool HasMoreChanges = false);

    private async Task<BoundedProcessResult> ReadDiffAsync(
        string worktreeRoot,
        string gitDirectory,
        WorktreeChangeItem selected,
        IReadOnlyList<string> filterOverrides,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string>();
        if (selected.Category == WorktreeChangeCategory.Untracked)
        {
            arguments.AddRange(["diff", "--no-index", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--ignore-submodules=all", "--src-prefix=a/", "--dst-prefix=b/", "--", NullDevicePath(), selected.RelativePath]);
        }
        else
        {
            arguments.AddRange(["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--find-renames", "--ignore-submodules=all", "--src-prefix=a/", "--dst-prefix=b/"]);
            if (selected.Category == WorktreeChangeCategory.Staged)
            {
                arguments.Add("--cached");
            }

            arguments.Add("--");
            arguments.Add(selected.RelativePath);
            if (selected.PreviousRelativePath is { Length: > 0 } previousPath
                && !string.Equals(previousPath, selected.RelativePath, StringComparison.Ordinal))
            {
                arguments.Add(previousPath);
            }
        }
        return await RunGitAsync(
            worktreeRoot,
            BuildScopedArguments(gitDirectory, worktreeRoot, arguments),
            filterOverrides,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>?> ReadFilterOverridesAsync(
        string worktreeRoot,
        string gitDirectory,
        CancellationToken cancellationToken)
    {
        // `--no-textconv` and `--no-ext-diff` do not disable clean/process filters. Read only
        // filter key names, then shadow their commands on each status/diff invocation so a
        // repository's .git/config cannot run filter programs during this read-only operation.
        BoundedProcessResult config = await RunGitAsync(
            worktreeRoot,
            BuildScopedArguments(gitDirectory, worktreeRoot, ["--no-pager", "config", "--name-only", "--list"]),
            Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
        if (config.ExitCode != 0 || config.TimedOut || config.StandardOutput.Length > MaximumFilterConfigurationCharacters)
        {
            return null;
        }

        var filterDrivers = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in config.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!key.StartsWith("filter.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int finalSeparator = key.LastIndexOf('.');
            string propertyName = finalSeparator < 0 ? string.Empty : key[(finalSeparator + 1)..];
            if (propertyName is not ("clean" or "process" or "smudge" or "required"))
            {
                continue;
            }

            string driverName = key["filter.".Length..finalSeparator];
            if (driverName.Length == 0 || driverName.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
            {
                return null;
            }

            filterDrivers.Add(driverName);
            if (filterDrivers.Count > MaximumFilterDrivers)
            {
                return null;
            }
        }

        var overrides = new List<string>(filterDrivers.Count * 8);
        foreach (string driverName in filterDrivers)
        {
            overrides.AddRange(
            [
                "-c", $"filter.{driverName}.clean=",
                "-c", $"filter.{driverName}.process=",
                "-c", $"filter.{driverName}.smudge=",
                "-c", $"filter.{driverName}.required=false",
            ]);
        }

        return overrides;
    }

    private Task<BoundedProcessResult> RunGitAsync(
        string directory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
        => RunGitAsync(directory, arguments, Array.Empty<string>(), cancellationToken);

    private Task<BoundedProcessResult> RunGitAsync(
        string directory,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string> filterOverrides,
        CancellationToken cancellationToken)
        => run("git", ["-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "--no-optional-locks", "--literal-pathspecs", .. filterOverrides, .. arguments], directory, GitTimeout, cancellationToken);

    private static IReadOnlyList<string> BuildScopedArguments(string gitDirectory, string worktreeRoot, IReadOnlyList<string> command)
        => ["--git-dir", gitDirectory, "--work-tree", worktreeRoot, .. command];

    private static WorktreeChangesResult Unavailable(string message)
        => new()
        {
            Availability = WorktreeChangesAvailability.Unavailable,
            UnavailableReason = message,
            Changes = Array.Empty<WorktreeChangeItem>(),
        };

    private static bool TryValidateSelection(WorktreeChangeCategory? category, string? relativePath, out string? failure)
    {
        failure = null;
        if (relativePath is null)
        {
            if (category is not null)
            {
                failure = "A selected change category requires a relative file path.";
                return false;
            }

            return true;
        }

        if (category is null || !Enum.IsDefined(category.Value) || !IsSafeRelativePath(relativePath))
        {
            failure = "The selected file path is invalid.";
            return false;
        }

        return true;
    }

    private static bool IsSafeDirectory(string path)
    {
        if (path.Length is 0 or > 4096 || path.Contains('\0'))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static bool IsSafeRelativePath(string path)
    {
        if (path.Length is 0 or > MaximumRelativePathLength
            || path.Contains('\0')
            || path.Contains('\ufffd')
            || path.StartsWith('/')
            || OperatingSystem.IsWindows() && (path.StartsWith('\\') || Path.IsPathRooted(path)))
        {
            return false;
        }

        string[] segments = (OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path).Split('/');
        return segments.All(segment => segment.Length > 0 && segment is not ("." or ".."));
    }

    private static string NormalizeGitPath(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private static string DescribeChange(char status)
        => status switch
        {
            'A' => "Added",
            'C' => "Copied",
            'D' => "Deleted",
            'M' => "Modified",
            'R' => "Renamed",
            'T' => "Type changed",
            'U' => "Unmerged",
            _ => "Changed",
        };

    private static string NullDevicePath() => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
}
