using System.Diagnostics;
using System.Text;

namespace Codex.VisualStudio.Worker;

internal sealed record BoundedProcessResult(int? ExitCode, string StandardOutput, string StandardError, bool TimedOut)
{
    public bool StandardOutputTruncated { get; init; }
}

internal delegate Task<BoundedProcessResult> BoundedProcessRun(
    string fileName,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    TimeSpan timeout,
    CancellationToken cancellationToken);

/// <summary>Runs a short diagnostic command with no shell, no input, bounded output, and a timeout.</summary>
internal static class BoundedProcessRunner
{
    private const int MaximumOutputCharacters = 4 * 1024 * 1024;

    public static async Task<BoundedProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        Task<BoundedOutput> output = ReadBoundedAsync(process.StandardOutput);
        Task<BoundedOutput> error = ReadBoundedAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            BoundedOutput timedOutOutput = await output.ConfigureAwait(false);
            BoundedOutput timedOutError = await error.ConfigureAwait(false);
            return new BoundedProcessResult(null, timedOutOutput.Text, timedOutError.Text, TimedOut: true)
            {
                StandardOutputTruncated = timedOutOutput.Truncated,
            };
        }

        BoundedOutput completedOutput = await output.ConfigureAwait(false);
        BoundedOutput completedError = await error.ConfigureAwait(false);
        return new BoundedProcessResult(process.ExitCode, completedOutput.Text, completedError.Text, TimedOut: false)
        {
            StandardOutputTruncated = completedOutput.Truncated,
        };
    }

    // Excess output is drained and dropped, so a noisy child cannot block on a full pipe.
    private static async Task<BoundedOutput> ReadBoundedAsync(StreamReader reader)
    {
        var buffer = new char[8192];
        var text = new StringBuilder();
        bool truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            int remaining = MaximumOutputCharacters - text.Length;
            if (remaining > 0)
            {
                int appendCount = Math.Min(read, remaining);
                text.Append(buffer, 0, appendCount);
                truncated |= appendCount < read;
            }
            else
            {
                truncated = true;
            }
        }

        return new BoundedOutput(text.ToString(), truncated);
    }

    private readonly record struct BoundedOutput(string Text, bool Truncated);
}
