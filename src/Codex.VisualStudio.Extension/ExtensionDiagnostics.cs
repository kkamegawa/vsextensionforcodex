using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility.Documents;

namespace Codex.VisualStudio.Extension;

internal static partial class ExtensionDiagnostics
{
    private static readonly Lock FileLock = new();
    private static readonly AsyncLocal<Action<string>?> CaptureSink = new();
    public static EventDiagnosticsWriter? EventWriter { get; } = EventDiagnosticsWriter.CreateFromEnvironment("extension", Sanitize);

    static ExtensionDiagnostics()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EventWriter?.DisposeSynchronously(TimeSpan.FromSeconds(2));
    }

    public static string LogPath { get; } = Path.Combine(
        Path.GetTempPath(),
        "Kkamegawa.CodexForVisualStudio",
        "diagnostics.log");

    public static void Write(string stage, Exception? exception = null)
    {
        string detail = exception is null
            ? string.Empty
            : $" exception={exception.GetType().FullName} message={Sanitize(exception.Message)}";
        string line = $"{DateTimeOffset.Now:O} pid={Environment.ProcessId} [EXTENSION] {Sanitize(stage)}{detail}";
        try
        {
            CaptureSink.Value?.Invoke(line);
        }
        catch
        {
            // Diagnostic capture must never alter extension behavior.
        }

        Debug.WriteLine(line);
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never alter extension behavior.
        }
    }

    public static void WriteEvent(
        string eventName,
        string stage,
        string direction = "local",
        long? correlationId = null,
        string? outcome = null,
        double? elapsedMilliseconds = null,
        HistoryListMetrics? history = null)
        => EventWriter?.Write(eventName, stage, direction, correlationId, outcome, elapsedMilliseconds, history);

    internal static IDisposable CaptureWrites(Action<string> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Action<string>? previous = CaptureSink.Value;
        CaptureSink.Value = sink;
        return new CaptureScope(previous);
    }

    private sealed class CaptureScope(Action<string>? previous) : IDisposable
    {
        private Action<string>? previousSink = previous;

        public void Dispose()
        {
            CaptureSink.Value = Interlocked.Exchange(ref previousSink, null);
        }
    }

    public static async Task WriteOutputAsync(OutputChannel? outputChannel, string message)
    {
        Write(message);
        if (outputChannel is null)
        {
            Write("Codex Output channel is unavailable");
            return;
        }

        try
        {
            await outputChannel.WriteLineAsync(Sanitize(message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Write("Codex Output channel write failed", ex);
        }
    }

    public static string Sanitize(string value)
        => CredentialPattern().Replace(UrlPattern().Replace(value, "[URL REDACTED]"), "$1=[REDACTED]");

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(?i)(authorization|api[_-]?key|access[_-]?token|refresh[_-]?token|bearer)\s*[:=]\s*\S+", RegexOptions.CultureInvariant)]
    private static partial Regex CredentialPattern();
}
