using Microsoft.VisualStudio.TestTools.UnitTesting;

using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class MarkdownNavigationTests
{
    private static readonly string[] ExpectedActionLabels = ["Open", "Range"];
    private static readonly string[] ExpectedHostCitationTargets =
    [
        "Program.cs", "README.md", "MainWindow.xaml", "deploy.ps1", "build.sh", "config.toml", "src/File.cs",
        ".env.example", ".env.local", ".env.test", ".env.dev", "appsettings.local",
        "appsettings.Production.local", "web.config.example", "appsettings.json.example",
        "docker-compose.override.dev", "settings.user.local",
    ];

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
    public void HostAndPortTextIsNotPresentedAsAFileCitation()
    {
        var service = new Codex.VisualStudio.Extension.SafeMarkdownService(
            descriptor => new Codex.VisualStudio.Extension.MarkdownActionViewModel(
                descriptor,
                _ => Task.CompletedTask));

        IReadOnlyList<Codex.VisualStudio.Extension.ChatBlockViewModel> hostBlocks = service.ToBlocks(
            "[API](api.example.com:443) [Custom port](api.example.com:12345) 127.0.0.1:5000 " +
            "localhost:3000 db:5432 redis:6379 db.local:5432 redis.internal:6379 1:45 127.1:5000 0x7f:80 " +
            "api.example.app:443 api.example.cloud:443 api.example.dev:443 api.example.internal:443 api.example.test:443");

        IReadOnlyList<Codex.VisualStudio.Extension.ChatBlockViewModel> firstCitationBlocks = service.ToBlocks(
            "Program.cs:443 README.md:8080 MainWindow.xaml:443 deploy.ps1:10 build.sh:12 config.toml:5 " +
            "src/File.cs:443 .env.example:12");
        IReadOnlyList<Codex.VisualStudio.Extension.ChatBlockViewModel> secondCitationBlocks = service.ToBlocks(
            ".env.local:3 .env.test:5 .env.dev:1 appsettings.local:4 appsettings.Production.local:4 " +
            "web.config.example:10 appsettings.json.example:12 " +
            "docker-compose.override.dev:3 settings.user.local:5");

        Assert.AreEqual(0, hostBlocks.SelectMany(block => block.Actions).Count(),
            "Host ports must not be exposed as file line numbers.");

        CollectionAssert.AreEqual(
            ExpectedHostCitationTargets,
            firstCitationBlocks.Concat(secondCitationBlocks)
                .SelectMany(block => block.Actions)
                .Select(action => action.Descriptor.Target)
                .ToArray(),
            "File citations with line numbers matching common ports remain navigable.");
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
