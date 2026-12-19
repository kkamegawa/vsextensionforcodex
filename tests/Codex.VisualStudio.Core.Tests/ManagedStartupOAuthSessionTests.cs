using System.Text.Json;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class ManagedStartupOAuthSessionTests
{
    [TestMethod]
    public async Task BoundedLineReaderCancellationDoesNotDependOnTheUnderlyingReader()
    {
        var reader = new CancellationIgnoringTextReader();
        var boundedReader = new BoundedLineReader(reader);
        using var cancellation = new CancellationTokenSource();

        Task<string?> read = boundedReader.ReadLineAsync(1024, throwIfTooLong: true, cancellation.Token);
        await reader.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => read);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => boundedReader.ReadLineAsync(1024, throwIfTooLong: true, CancellationToken.None));
        reader.CompleteRead();
    }

    [TestMethod]
    public async Task BoundedLineReaderRejectsLargeProtocolLinesAndTruncatesDiagnosticLines()
    {
        var protocolReader = new BoundedLineReader(new StringReader(new string('x', 100_000) + "\nnext\n"));

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => protocolReader.ReadLineAsync(1024, throwIfTooLong: true, CancellationToken.None));

        var diagnosticReader = new BoundedLineReader(new StringReader(new string('x', 100_000) + "\r\nnext\r\n"));
        string? truncated = await diagnosticReader.ReadLineAsync(512, throwIfTooLong: false, CancellationToken.None);
        string? next = await diagnosticReader.ReadLineAsync(512, throwIfTooLong: false, CancellationToken.None);

        Assert.AreEqual(512, truncated?.Length);
        Assert.AreEqual("next", next);
        Assert.IsNull(await diagnosticReader.ReadLineAsync(512, throwIfTooLong: false, CancellationToken.None));
    }

    [TestMethod]
    public void StartupOAuthUnsupportedOptionDetectionRequiresArgumentDiagnostic()
    {
        Assert.IsTrue(ManagedStartupOAuthSession.HasUnsupportedStartupOAuthDiagnostic(
            "error: unexpected argument '--startup-oauth'"));
        Assert.IsTrue(ManagedStartupOAuthSession.HasUnsupportedStartupOAuthDiagnostic(
            "unrecognized option --startup-oauth"));
        Assert.IsFalse(ManagedStartupOAuthSession.HasUnsupportedStartupOAuthDiagnostic(
            "failed to start app-server"));
        Assert.IsFalse(ManagedStartupOAuthSession.HasUnsupportedStartupOAuthDiagnostic(null));
    }

    [TestMethod]
    public void StartupOAuthBrowserIsOpenedOnlyOncePerLogin()
    {
        int opened = 0;

        Assert.IsTrue(ManagedStartupOAuthSession.TryClaimAuthorizationUrl(ref opened));
        Assert.IsFalse(ManagedStartupOAuthSession.TryClaimAuthorizationUrl(ref opened));
    }

    [TestMethod]
    [DataRow("https://identity.example.test/authorize?client_id=codex", true)]
    [DataRow("https://identity.example.test:8443/authorize", true)]
    [DataRow("https://127.0.0.1:8443/authorize", true)]
    [DataRow("https://[::1]:8443/authorize", true)]
    [DataRow("http://127.0.0.1:4312/callback", false)]
    [DataRow("http://[::1]:4312/callback", false)]
    [DataRow("https://user@[::1]:8443/authorize", false)]
    [DataRow("http://identity.example.test/authorize", false)]
    [DataRow("//identity.example.test/authorize", false)]
    [DataRow("https://user:password@identity.example.test/authorize", false)]
    [DataRow("https://identity.example.test/authorize\r\n--evil", false)]
    public void AuthorizationUrlRequiresAbsoluteHttpsWithoutUserInfo(string value, bool expected)
    {
        bool valid = ManagedStartupOAuthSession.TryValidateAuthorizationUrl(value, out Uri? uri);

        Assert.AreEqual(expected, valid);
        Assert.AreEqual(expected, uri is not null);
    }

    [TestMethod]
    public void ConfigServerLoginErrorRequiresBothReasonAndAction()
    {
        using JsonDocument loginRequired = JsonDocument.Parse(
            """
            {"id":0,"error":{"code":-32000,"message":"Sign in required","data":{"reason":"configServer","action":"configServerLogin"}}}
            """);
        using JsonDocument wrongAction = JsonDocument.Parse(
            """
            {"id":0,"error":{"code":-32000,"message":"Sign in required","data":{"reason":"configServer","action":"relogin"}}}
            """);
        using JsonDocument wrongReason = JsonDocument.Parse(
            """
            {"id":0,"error":{"code":-32000,"message":"Sign in required","data":{"reason":"cloudConfigBundle","action":"configServerLogin"}}}
            """);

        Assert.IsTrue(ManagedStartupOAuthSession.TryGetConfigServerLoginError(loginRequired.RootElement));
        Assert.IsFalse(ManagedStartupOAuthSession.TryGetConfigServerLoginError(wrongAction.RootElement));
        Assert.IsFalse(ManagedStartupOAuthSession.TryGetConfigServerLoginError(wrongReason.RootElement));
    }

    [TestMethod]
    public void StartupOAuthNotificationMustTargetTheConfigurationServer()
    {
        using JsonDocument valid = JsonDocument.Parse(
            """
            {"method":"account/gatewayOAuth/changed","params":{"target":{"kind":"configServer"},"status":"started","authUrl":"https://identity.example.test/authorize"}}
            """);
        using JsonDocument wrongTarget = JsonDocument.Parse(
            """
            {"method":"account/gatewayOAuth/changed","params":{"target":{"kind":"modelProvider"},"status":"started","authUrl":"https://identity.example.test/authorize"}}
            """);

        Assert.IsTrue(ManagedStartupOAuthSession.TryGetStartupOAuthNotification(valid.RootElement, out string? status, out string? url));
        Assert.AreEqual("started", status);
        Assert.AreEqual("https://identity.example.test/authorize", url);
        Assert.IsFalse(ManagedStartupOAuthSession.TryGetStartupOAuthNotification(wrongTarget.RootElement, out _, out _));
    }

    private sealed class CancellationIgnoringTextReader : TextReader
    {
        private readonly TaskCompletionSource<bool> readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> pendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Memory<char> pendingBuffer;

        public TaskCompletionSource<bool> ReadStarted => readStarted;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            pendingBuffer = buffer;
            readStarted.TrySetResult(true);
            return new ValueTask<int>(pendingRead.Task);
        }

        public void CompleteRead()
        {
            pendingBuffer.Span[0] = 'x';
            pendingRead.TrySetResult(1);
        }
    }
}
