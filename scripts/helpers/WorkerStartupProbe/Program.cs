using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using Codex.VisualStudio.Contracts;
using StreamJsonRpc;

if (args.Length != 4 || !int.TryParse(args[3], out int timeoutSeconds) || timeoutSeconds is < 1 or > 30)
{
    Console.Error.WriteLine("Invalid Worker startup probe arguments.");
    return 2;
}

string runtimeHostPath = args[0];
string workerAssemblyPath = args[1];
string pipeName = args[2];
var stderrLines = new ConcurrentQueue<string>();
string[] secretValues = Environment.GetEnvironmentVariables()
    .Cast<System.Collections.DictionaryEntry>()
    .Where(static entry => entry.Key is string key && Regex.IsMatch(key, "TOKEN|SECRET|PASSWORD|API_KEY|CREDENTIAL", RegexOptions.IgnoreCase))
    .Select(static entry => entry.Value)
    .OfType<string>()
    .Where(static value => value.Length > 0)
    .Distinct(StringComparer.Ordinal)
    .OrderByDescending(static value => value.Length)
    .ToArray()!;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
using var worker = new Process();
worker.StartInfo = new ProcessStartInfo
{
    FileName = runtimeHostPath,
    WorkingDirectory = Environment.CurrentDirectory,
    UseShellExecute = false,
    CreateNoWindow = true,
    WindowStyle = ProcessWindowStyle.Hidden,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
};
worker.StartInfo.ArgumentList.Add(workerAssemblyPath);
worker.StartInfo.ArgumentList.Add("--pipe");
worker.StartInfo.ArgumentList.Add(pipeName);
foreach (string name in worker.StartInfo.Environment.Keys.ToArray())
{
    if (Regex.IsMatch(name, "TOKEN|SECRET|PASSWORD|API_KEY|CREDENTIAL|CODEX|GITHUB|OPENAI|^DOTNET_", RegexOptions.IgnoreCase))
    {
        worker.StartInfo.Environment.Remove(name);
    }
}

worker.OutputDataReceived += static (_, _) => { };
worker.ErrorDataReceived += (_, eventArgs) =>
{
    if (eventArgs.Data is null || stderrLines.Count >= 8)
    {
        return;
    }

    string line = eventArgs.Data;
    foreach (string secret in secretValues)
    {
        line = line.Replace(secret, "[redacted]", StringComparison.Ordinal);
    }

    line = Regex.Replace(line, "(?i)\\bBearer\\s+\\S+", "Bearer [redacted]");
    line = Regex.Replace(line, "(?i)\\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{12,})\\b", "[redacted]");
    line = Regex.Replace(line, "(?i)(?:\\b[A-Z]:\\\\|\\\\\\\\)[^\\r\\n,;]+", "[path]");
    if (line.Length > 512)
    {
        line = line[..512];
    }

    stderrLines.Enqueue(line);
};

try
{
    if (!worker.Start())
    {
        Console.Error.WriteLine("Worker process did not start.");
        return 1;
    }

    worker.BeginOutputReadLine();
    worker.BeginErrorReadLine();
    using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    Task connectionTask = pipe.ConnectAsync(timeout.Token);
    string? connectionFailure = await WaitForWorkerOperationAsync(connectionTask, worker, stderrLines, timeout, "pipe connection").ConfigureAwait(false);
    if (connectionFailure is not null)
    {
        return 1;
    }
    await connectionTask.ConfigureAwait(false);

    using var rpc = new JsonRpc(pipe);
    ICodexWorkerClient client = rpc.Attach<ICodexWorkerClient>();
    rpc.StartListening();
    Task<WorkerStatus> statusTask = client.GetStatusAsync(timeout.Token);
    string? rpcFailure = await WaitForWorkerOperationAsync(statusTask, worker, stderrLines, timeout, "worker/status RPC").ConfigureAwait(false);
    if (rpcFailure is not null)
    {
        return 1;
    }

    WorkerStatus status = await statusTask.ConfigureAwait(false);
    if (status.ContractVersion != ContractVersions.Current)
    {
        Fail("Worker status used an unexpected contract version.", worker, stderrLines);
        return 1;
    }

    Console.WriteLine($"{status.ContractVersion}\t{status.State}");
    return 0;
}
catch (OperationCanceledException)
{
    Fail("Worker startup or status RPC timed out.", worker, stderrLines);
    return 1;
}
catch (Exception exception)
{
    try
    {
        if (worker.StartTime != default && !worker.HasExited)
        {
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
    }
    catch (InvalidOperationException)
    {
    }
    catch (TimeoutException)
    {
    }
    Fail($"Worker startup probe failed ({exception.GetType().Name}).", worker, stderrLines);
    return 1;
}
finally
{
    try
    {
        if (!worker.HasExited)
        {
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }
    catch (InvalidOperationException)
    {
    }
    catch (TimeoutException)
    {
    }
}

static async Task<string?> WaitForWorkerOperationAsync(
    Task operation,
    Process worker,
    ConcurrentQueue<string> stderrLines,
    CancellationTokenSource timeout,
    string operationName)
{
    var workerExitWatch = new Stopwatch();
    while (!operation.IsCompleted)
    {
        if (worker.HasExited)
        {
            if (!workerExitWatch.IsRunning)
            {
                workerExitWatch.Start();
            }
            else if (workerExitWatch.Elapsed >= TimeSpan.FromSeconds(3) && !operation.IsCompleted)
            {
                await worker.WaitForExitAsync().ConfigureAwait(false);
                Fail($"Worker exited before completing {operationName}.", worker, stderrLines);
                return "failed";
            }
        }

        if (timeout.IsCancellationRequested)
        {
            Fail($"Worker {operationName} timed out.", worker, stderrLines);
            return "failed";
        }

        await Task.WhenAny(operation, Task.Delay(100)).ConfigureAwait(false);
    }

    return null;
}

static void Fail(string message, Process worker, ConcurrentQueue<string> stderrLines)
{
    string exit;
    try
    {
        exit = worker.HasExited ? $"exit {worker.ExitCode}" : "still running";
    }
    catch (InvalidOperationException)
    {
        exit = "not started";
    }
    string stderrHead = string.Join(" | ", stderrLines.Take(8));
    if (stderrHead.Length > 1200)
    {
        stderrHead = stderrHead[..1200];
    }

    if (string.IsNullOrEmpty(stderrHead))
    {
        stderrHead = "<empty>";
    }

    Console.Error.WriteLine($"{message} Worker {exit}; sanitized stderr head: {stderrHead}");
}
