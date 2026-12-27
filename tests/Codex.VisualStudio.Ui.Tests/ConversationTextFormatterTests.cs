using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class ConversationTextFormatterTests
{
    [TestMethod]
    public void Format_ProjectsDeliveredPromptLabelsAndNeverIncludesScheduledMetadata()
    {
        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [
                new ThreadHistoryItem
                {
                    Id = "scheduled-item",
                    Type = "functionCallOutput",
                    PromptKind = ThreadHistoryPromptKind.Scheduled,
                    Text = "Refresh the report.",
                },
                new ThreadHistoryItem
                {
                    Id = "malformed-scheduled-item",
                    Type = "functionCallOutput",
                    PromptKind = ThreadHistoryPromptKind.Scheduled,
                    Text = null,
                },
                new ThreadHistoryItem
                {
                    Id = "delegated-item",
                    Type = "functionCallOutput",
                    PromptKind = ThreadHistoryPromptKind.Delegated,
                    PromptSourceThreadId = "source-thread-17",
                    Text = "Check the implementation.",
                },
            ],
            new SafeMarkdownService());

        StringAssert.Contains(snapshot, "--- Scheduled task ---");
        StringAssert.Contains(snapshot, "Refresh the report.");
        StringAssert.Contains(snapshot, "--- Delegated prompt ---");
        Assert.IsFalse(snapshot.Contains("source-thread-17", StringComparison.Ordinal));
        StringAssert.Contains(snapshot, "Check the implementation.");

        string japaneseSnapshot = ConversationTextFormatter.Format(
            "会話",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "malformed-scheduled-item",
                Type = "functionCallOutput",
                PromptKind = ThreadHistoryPromptKind.Scheduled,
            }],
            new SafeMarkdownService(),
            isJapaneseUi: true);
        StringAssert.Contains(japaneseSnapshot, "--- 定期タスク ---");
    }

    [TestMethod]
    public void Format_NormalizesServerLineEndingsForTheVisualStudioEditor()
    {
        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "message-1",
                Type = "agentMessage",
                Text = "日本語の段落\nSecond line\r\nThird line\rFinal line",
            }],
            new SafeMarkdownService());

        StringAssert.Contains(snapshot, "日本語の段落\r\nSecond line\r\nThird line\r\nFinal line");
        string withoutWindowsNewlines = snapshot.Replace("\r\n", string.Empty, StringComparison.Ordinal);
        Assert.IsFalse(withoutWindowsNewlines.Contains('\r') || withoutWindowsNewlines.Contains('\n'),
            "Opening a fixed snapshot must not prompt the user to normalize mixed line endings.");
    }

    [TestMethod]
    public void Format_PreservesLiteralCommandOutputAndCode()
    {
        const string literalContent = "C:\\Users\\<user>\\src\\app\r\n$_ = $matches[0]\r\napi[_-]?key\r\nTask<ForkThreadResult>\r\nDictionary<string, object?>\r\n<Grid><TextBlock Text=\"Hello\" /></Grid>\r\n# Heading\r\n- list item";

        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "message-1",
                Type = "agentMessage",
                Text = literalContent,
            }],
            new SafeMarkdownService());

        StringAssert.Contains(snapshot, literalContent);
    }

    [TestMethod]
    public void Format_RemovesAnsiEscapesAndControlCharactersFromUntrustedText()
    {
        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "command-1",
                Type = "commandExecution",
                Text = "dotnet test\n\u001b[32mPassed!\u001b[0m Task<int>\u0007 $_",
                Parts =
                [
                    new ArtifactPart { Kind = ArtifactPartKind.Text, Text = "\u001b[31mpart\u001b[0m\u0000 <T>" },
                ],
            }],
            new SafeMarkdownService());

        StringAssert.Contains(snapshot, "dotnet test\r\nPassed! Task<int> $_");
        StringAssert.Contains(snapshot, "part <T>");
        Assert.IsFalse(snapshot.Contains('\u001b'), "ANSI escape sequences must not reach the editor tab.");
        Assert.IsFalse(snapshot.Contains('\u0007') || snapshot.Contains('\u0000'));
    }

    [TestMethod]
    public void Format_IncludesFallbackExplanationAsLiteralText()
    {
        const string explanation = "This fallback preserves `literal` <tag> and $value.";

        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "message-1",
                Type = "agentMessage",
                Text = string.Empty,
                Parts =
                [
                    new ArtifactPart
                    {
                        Kind = ArtifactPartKind.Fallback,
                        Text = explanation,
                    },
                ],
            }],
            new SafeMarkdownService());

        StringAssert.Contains(snapshot, "[Fallback]");
        StringAssert.Contains(snapshot, explanation);
    }

    [TestMethod]
    public void Format_IncludesOrderedMcpTextPartsAndFallbackExplanation()
    {
        const string firstText = "first MCP result <tag>";
        const string fallback = "The remaining MCP result could not be displayed.";
        const string secondText = "second MCP result $_";

        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "mcp-call-1",
                Type = "mcpToolCall",
                Text = null,
                Parts =
                [
                    new ArtifactPart { Kind = ArtifactPartKind.Text, Text = firstText },
                    new ArtifactPart { Kind = ArtifactPartKind.Fallback, Text = fallback },
                    new ArtifactPart { Kind = ArtifactPartKind.Text, Text = secondText },
                ],
            }],
            new SafeMarkdownService());

        int firstIndex = snapshot.IndexOf(firstText, StringComparison.Ordinal);
        int fallbackIndex = snapshot.IndexOf(fallback, StringComparison.Ordinal);
        int secondIndex = snapshot.IndexOf(secondText, StringComparison.Ordinal);
        Assert.IsTrue(firstIndex >= 0 && fallbackIndex > firstIndex && secondIndex > fallbackIndex,
            "MCP text and fallback parts must remain visible in their original order.");
    }

    [TestMethod]
    public void Format_DoesNotDuplicateTextPartThatMatchesItemBody()
    {
        const string body = "MCP result body";

        string snapshot = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "mcp-call-1",
                Type = "mcpToolCall",
                Text = body,
                Parts =
                [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = body }],
            }],
            new SafeMarkdownService());

        Assert.AreEqual(1, CountOccurrences(snapshot, body));
    }

    [TestMethod]
    public void Format_HiddenAgentMessageExportsOnlyItsApprovedReplacement()
    {
        const string original = "private assistant body";
        const string replacement = "The answer was replaced with a support message.";
        string formatted = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "agent-1",
                TurnId = "turn-1",
                Type = "agentMessage",
                Text = original,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                {
                    Mode = AgentMessageDisplayMode.Hide,
                    DisplayText = replacement,
                },
                Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = original }],
            }],
            new SafeMarkdownService());

        Assert.IsTrue(formatted.Contains(replacement, StringComparison.Ordinal));
        Assert.IsFalse(formatted.Contains(original, StringComparison.Ordinal));
    }

    [TestMethod]
    public void Format_HiddenAgentMessageWithMissingDisplayTextExportsFailClosedText()
    {
        const string original = "private assistant body";
        string formatted = ConversationTextFormatter.Format(
            "Conversation",
            DateTimeOffset.UnixEpoch,
            [new ThreadHistoryItem
            {
                Id = "agent-1",
                TurnId = "turn-1",
                Type = "agentMessage",
                Text = original,
                AgentMessageDisplayDecision = new AgentMessageDisplayDecision
                {
                    Mode = AgentMessageDisplayMode.Hide,
                    DisplayText = null!,
                },
                Parts = [new ArtifactPart { Kind = ArtifactPartKind.Text, Text = original }],
            }],
            new SafeMarkdownService());

        Assert.IsTrue(formatted.Contains("display instructions could not be verified", StringComparison.Ordinal));
        Assert.IsFalse(formatted.Contains(original, StringComparison.Ordinal));
    }

    [TestMethod]
    public void AgentMessageDisplayDecision_DefaultIsFailClosed()
    {
        const string original = "private assistant body";
        var decision = new AgentMessageDisplayDecision();

        Assert.AreEqual(AgentMessageDisplayMode.Suppress, decision.Mode);
        Assert.IsFalse(decision.GetDisplayText(original)!.Contains(original, StringComparison.Ordinal));
        Assert.IsTrue(decision.DisplayText.Contains("could not be verified", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AgentMessageDisplayDecision_DeserializationWithoutDisplayTextFailsClosed()
    {
        var serializer = new System.Runtime.Serialization.DataContractSerializer(typeof(AgentMessageDisplayDecision));
        using var serialized = new System.IO.MemoryStream();
        serializer.WriteObject(serialized, new AgentMessageDisplayDecision { Mode = AgentMessageDisplayMode.Hide });
        serialized.Position = 0;
        System.Xml.Linq.XDocument document = System.Xml.Linq.XDocument.Load(serialized);
        System.Xml.Linq.XElement displayText = document.Descendants().Single(element => element.Name.LocalName == "DisplayText");
        displayText.Remove();

        using var withoutDisplayText = new System.IO.MemoryStream();
        using (System.Xml.XmlWriter writer = System.Xml.XmlWriter.Create(withoutDisplayText))
        {
            document.Save(writer);
        }

        withoutDisplayText.Position = 0;
        var restored = (AgentMessageDisplayDecision)serializer.ReadObject(withoutDisplayText)!;

        Assert.IsFalse(restored.GetDisplayText("private assistant body")!.Contains("private assistant body", StringComparison.Ordinal));
        Assert.IsTrue(restored.GetDisplayText("private assistant body")!.Contains("could not be verified", StringComparison.Ordinal));
    }

    private static int CountOccurrences(string value, string searched)
    {
        int count = 0;
        int startIndex = 0;
        while ((startIndex = value.IndexOf(searched, startIndex, StringComparison.Ordinal)) >= 0)
        {
            count++;
            startIndex += searched.Length;
        }

        return count;
    }
}
