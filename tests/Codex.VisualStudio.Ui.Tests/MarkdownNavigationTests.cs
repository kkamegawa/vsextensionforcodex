using Microsoft.VisualStudio.TestTools.UnitTesting;

using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class MarkdownNavigationTests
{
    private static readonly string[] ExpectedActionLabels = ["Open", "Range"];

    [TestMethod]
    public async Task MarkdownLinksExposeOnlyValidatedConversationAndFileActions()
    {
        var executed = new TaskCompletionSource<Codex.VisualStudio.Extension.MarkdownActionDescriptor>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Codex.VisualStudio.Extension.SafeMarkdownService(
            descriptor => new Codex.VisualStudio.Extension.MarkdownActionViewModel(
                descriptor,
                action =>
                {
                    executed.TrySetResult(action);
                    return Task.CompletedTask;
                }));

        IReadOnlyList<Codex.VisualStudio.Extension.ChatBlockViewModel> blocks = service.ToBlocks(
            "[Open](codex://threads/thread_123) [External](https://example.invalid) " +
            "[Bad](codex://threads/thread/child) [Range](src/File.cs#L42-L44)");

        CollectionAssert.AreEqual(
            ExpectedActionLabels,
            blocks.Single().Actions.Select(action => action.DisplayText).ToArray());
        Assert.AreEqual("thread_123", blocks.Single().Actions[0].Descriptor.Target);
        Assert.AreEqual("src/File.cs", blocks.Single().Actions[1].Descriptor.Target);
        Assert.AreEqual(42, blocks.Single().Actions[1].Descriptor.StartLine);
        Assert.AreEqual(44, blocks.Single().Actions[1].Descriptor.EndLine);

        blocks.Single().Actions[1].OpenCommand.Execute(null);
        Assert.AreEqual(
            blocks.Single().Actions[1].Descriptor,
            await executed.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "The action command must invoke its own parsed descriptor.");
    }

    [TestMethod]
    public void PlainTextCitationsAreActionsButInlineCodeAndInvalidRangesAreInert()
    {
        var service = new Codex.VisualStudio.Extension.SafeMarkdownService(
            descriptor => new Codex.VisualStudio.Extension.MarkdownActionViewModel(
                descriptor,
                _ => Task.CompletedTask));

        IReadOnlyList<Codex.VisualStudio.Extension.ChatBlockViewModel> blocks = service.ToBlocks(
            "See src/File.cs:42-44 and `src/Ignored.cs:7` plus src/Invalid.cs:0-2.");

        var action = blocks.Single().Actions.Single();
        Assert.AreEqual("src/File.cs", action.Descriptor.Target);
        Assert.AreEqual(42, action.Descriptor.StartLine);
        Assert.AreEqual(44, action.Descriptor.EndLine);
    }

    [TestMethod]
    public void CitationParserAcceptsWindowsAbsolutePathsAndRejectsTraversalSyntax()
    {
        Assert.IsTrue(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "C:\\repo\\src\\File.cs:12", "File.cs", out var action));
        Assert.AreEqual(Codex.VisualStudio.Extension.MarkdownActionKind.FileCitation, action.Kind);
        Assert.AreEqual("C:\\repo\\src\\File.cs", action.Target);
        Assert.AreEqual(12, action.StartLine);
        Assert.AreEqual(12, action.EndLine);

        Assert.IsTrue(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "/workspace/src/File.cs#L42-L44", "File.cs", out action));
        Assert.AreEqual("/workspace/src/File.cs", action.Target);
        Assert.AreEqual(42, action.StartLine);
        Assert.AreEqual(44, action.EndLine);

        Assert.IsFalse(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "../outside.cs:12", "outside", out _));
        Assert.IsFalse(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "src/../outside.cs:12", "outside", out _));
        Assert.IsFalse(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "C:\\repo\\..\\outside.cs:12", "outside", out _));
        Assert.IsFalse(Codex.VisualStudio.Extension.MarkdownNavigationParser.TryParseLink(
            "src/File.cs#L9-L4", "invalid", out _));
    }

    [TestMethod]
    public void RemoteCitationMapsLocalThreadWorkingDirectoryBackToServerAndRejectsOutsidePath()
    {
        var localRoot = LocalPath.Create(@"C:\repo");
        var serverRoot = ServerPath.Create("/workspace");
        var mapper = new RemotePathMapper(localRoot, serverRoot);

        Assert.IsTrue(Codex.VisualStudio.Extension.ChatViewModel.TryMapRemoteThreadWorkingDirectory(
            mapper,
            serverRoot,
            @"C:\repo\src",
            out ServerPath mapped));
        Assert.AreEqual("/workspace/src", mapped.Value);

        Assert.IsFalse(Codex.VisualStudio.Extension.ChatViewModel.TryMapRemoteThreadWorkingDirectory(
            mapper,
            serverRoot,
            @"C:\outside\src",
            out _),
            "An unmappable local cwd must not silently fall back to the profile root.");
    }
}
