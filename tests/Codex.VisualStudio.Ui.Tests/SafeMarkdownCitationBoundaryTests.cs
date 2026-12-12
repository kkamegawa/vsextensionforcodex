using Codex.VisualStudio.Extension;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class SafeMarkdownCitationBoundaryTests
{
    [TestMethod]
    [DataRow("src/`Ignored`File.cs:42")]
    [DataRow("src/[Ignored](https://example.invalid)File.cs:42")]
    public void SkippedInlineContentCannotJoinDisplayedTextIntoACitation(string text)
    {
        var service = new SafeMarkdownService(descriptor => new MarkdownActionViewModel(descriptor, _ => Task.CompletedTask));
        IReadOnlyList<ChatBlockViewModel> blocks = service.ToBlocks(text);

        MarkdownActionDescriptor[] citations = blocks
            .SelectMany(static block => block.Actions)
            .Select(static action => action.Descriptor)
            .Where(static action => action.Kind == MarkdownActionKind.FileCitation)
            .ToArray();

        Assert.IsFalse(citations.Any(static action => string.Equals(action.Target, "src/File.cs", StringComparison.Ordinal)));
        Assert.IsTrue(citations.Any(static action => string.Equals(action.Target, "File.cs", StringComparison.Ordinal)));
    }
}
