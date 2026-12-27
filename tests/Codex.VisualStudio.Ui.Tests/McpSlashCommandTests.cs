using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class McpSlashCommandTests
{
    [TestMethod]
    [DataRow("plain", "plain")]
    [DataRow("two words", "\"two words\"")]
    [DataRow("quote\"and\\slash", "\"quote\\\"and\\\\slash\"")]
    public void ServerNamesRoundTrip(string name, string formatted)
    {
        Assert.AreEqual(formatted, McpCommandArgumentParser.FormatName(name));
        Assert.IsTrue(McpCommandArgumentParser.TryParse("login " + formatted, out McpCommandArguments? parsed));
        Assert.IsTrue(parsed!.IsLogin);
        Assert.AreEqual(name, parsed.ServerName);
    }

    [TestMethod]
    [DataRow("other")]
    [DataRow("login one two")]
    [DataRow("login \"unfinished")]
    [DataRow("login \"bad\\q\"")]
    [DataRow("login \"name\" trailing")]
    [DataRow("login \"a\u202Eb\"")]
    public void InvalidArgumentsAreRejected(string arguments)
        => Assert.IsFalse(McpCommandArgumentParser.TryParse(arguments, out _));

    [TestMethod]
    public void CompletionReplacesOnlyTheServerArgument()
    {
        const string text = "/mcp login \"two wo\" trailing";
        McpCommandArgumentParser.TryGetCompletion(text, 4, out int start, out int end, out string prefix, out bool server);
        Assert.IsTrue(server);
        Assert.AreEqual("two wo", prefix);
        Assert.AreEqual("/mcp login ", text[..start]);
        Assert.AreEqual(" trailing", text[end..]);
    }

    [TestMethod]
    public void UnquotedPartialServerNameCanContainSpaces()
    {
        const string text = "/mcp login two wo";
        McpCommandArgumentParser.TryGetCompletion(text, 4, out int start, out int end, out string prefix, out bool server);
        Assert.IsTrue(server);
        Assert.AreEqual("two wo", prefix);
        Assert.AreEqual("/mcp login ", text[..start]);
        Assert.AreEqual(text.Length, end);
    }

    [TestMethod]
    public void StatusIsImmediateAndLoginNeverEntersTheQueue()
    {
        var parser = new SlashCommandParser(new SlashCommandCatalog());
        var coordinator = new SlashCommandCoordinator();
        SlashCommandInvocation status = parser.Parse("/mcp").Invocation!;
        SlashCommandInvocation login = parser.Parse("/mcp login docs").Invocation!;
        SlashCommandInvocation invalid = parser.Parse("/mcp unknown").Invocation!;

        Assert.AreEqual(SlashCommandQueueDecisionKind.ExecuteNow, coordinator.Schedule(status, "thread", true).Kind);
        Assert.AreEqual(SlashCommandQueueDecisionKind.Rejected, coordinator.Schedule(login, "thread", true).Kind);
        Assert.AreEqual(SlashCommandQueueDecisionKind.Rejected, coordinator.Schedule(login, "thread", false).Kind);
        Assert.AreEqual(SlashCommandQueueDecisionKind.Rejected, coordinator.Schedule(invalid, "thread", true).Kind);
        Assert.AreEqual(0, coordinator.GetQueueCount("thread"));
    }

    [TestMethod]
    [DataRow(McpRuntimeStatus.AuthenticationRequired, "oAuth", true, true)]
    [DataRow(McpRuntimeStatus.Failed, "notLoggedIn", true, true)]
    [DataRow(McpRuntimeStatus.Connected, "notLoggedIn", true, false)]
    [DataRow(McpRuntimeStatus.Unknown, "notLoggedIn", false, true)]
    [DataRow(McpRuntimeStatus.AuthenticationRequired, "oAuth", false, false)]
    [DataRow(McpRuntimeStatus.Starting, "notLoggedIn", true, false)]
    [DataRow(McpRuntimeStatus.Failed, "unknown", true, false)]
    public void CandidateRequiresConfirmedSignInStatus(
        McpRuntimeStatus runtime, string auth, bool confirmed, bool expected)
    {
        var server = new McpServerStatusInfo
        {
            RuntimeStatus = runtime,
            AuthStatus = auth,
            IsRuntimeStatusConfirmed = confirmed,
        };
        Assert.AreEqual(expected, ChatViewModel.IsMcpLoginCandidate(server));
    }

    [TestMethod]
    public void ActiveOperationRemainsCancelableWhenStartupFails()
    {
        var markdown = new SafeMarkdownService();
        var row = new McpServerAuthPresentationViewModel(
            new McpServerAuthStatus
            {
                ServerName = "docs", State = InteractionAuthState.Failed,
                OperationId = "live-operation", OpenAuthorizationActionId = "live-action",
            },
            markdown, _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.IsTrue(row.CanDismiss);
        Assert.IsTrue(row.CanOpenAuthorization);
        Assert.IsFalse(row.CanStartLogin);

        row.Update(new McpServerAuthStatus
        {
            ServerName = "docs", State = InteractionAuthState.Failed,
            OpenAuthorizationActionId = "revoked-action",
        }, markdown);
        Assert.IsFalse(row.CanDismiss);
        Assert.IsFalse(row.CanOpenAuthorization);
        Assert.IsTrue(row.CanStartLogin);
    }
}
