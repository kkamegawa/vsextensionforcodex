using System.Globalization;
using System.IO.Pipes;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using StreamJsonRpc;

// Hide the console window immediately. The worker is started with a console
// (instead of CREATE_NO_WINDOW) so that codex app-server and its cmd.exe
// children inherit a console and don't each pop up their own window; that
// inherited console must stay hidden. See HiddenConsole and CodexProcessHost.
WorkerUiCulture.ConfigureFromEnvironment();

if (OperatingSystem.IsWindows())
{
    HiddenConsole.Hide();
}

if (args.Length != 2 || !string.Equals(args[0], "--pipe", StringComparison.Ordinal))
{
    Console.Error.WriteLine("Usage: Codex.VisualStudio.Worker --pipe <name>");
    return 2;
}

string pipeName = args[1];
var redactor = new SecretRedactor();
WorkerDiagnostics.Configure(redactor);
string? correlationKey = Environment.GetEnvironmentVariable(EventDiagnosticsWriter.CorrelationKeyEnvironmentVariableName);
Environment.SetEnvironmentVariable(EventDiagnosticsWriter.CorrelationKeyEnvironmentVariableName, null);
await using var eventDiagnostics = EventDiagnosticsWriter.CreateFromEnvironment("worker", WorkerDiagnostics.Redact, correlationKey);
eventDiagnostics?.Write("worker/connection", "pipe_wait_started", "local");
using var pipe = new NamedPipeServerStream(
    pipeName,
    PipeDirection.InOut,
    1,
    PipeTransmissionMode.Byte,
    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
await pipe.WaitForConnectionAsync().ConfigureAwait(false);
eventDiagnostics?.Write("worker/connection", "pipe_connected", "local", outcome: "success");

using var networking = new WorkerNetworking();
var pathPolicy = new PathAccessPolicy();
var approvalPolicy = new ApprovalPolicyEngine(pathPolicy);
await using var host = new CodexProcessHost(redactor, networking, eventDiagnostics: eventDiagnostics);
await using var session = new CodexSessionService(approvalPolicy, redactor);
await using var service = new WorkerRpcService(redactor, host, session, new RemoteConnectionDiagnostics(networking));

using JsonRpc rpc = eventDiagnostics is null
    ? new JsonRpc(pipe)
    : new JsonRpc(EventDiagnosticsJsonRpcMessageHandler.CreateForStream(pipe, eventDiagnostics, localPeerRole: "worker"));
rpc.AddLocalRpcTarget<ICodexWorkerClient>(service, null);
service.AttachClient(rpc);
rpc.StartListening();
await rpc.Completion.ConfigureAwait(false);
return 0;

internal static class WorkerUiCulture
{
    internal const string EnvironmentVariableName = "CODEX_WORKER_UI_CULTURE";

    internal static void ConfigureFromEnvironment()
    {
        string? cultureName = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        Environment.SetEnvironmentVariable(EnvironmentVariableName, null);
        Configure(cultureName);
    }

    internal static void Configure(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return;
        }

        CultureInfo culture;
        try
        {
            culture = CultureInfo.GetCultureInfo(cultureName);
        }
        catch (CultureNotFoundException)
        {
            return;
        }

        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
