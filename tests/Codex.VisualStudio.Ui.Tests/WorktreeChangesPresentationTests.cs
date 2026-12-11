using System.IO;
using System.Reflection;
using System.Xml.Linq;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class WorktreeChangesPresentationTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [TestMethod]
    public async Task Apply_GroupsChangesAndSelectionCommandReportsTheSelectedItem()
    {
        var presentation = new WorktreeChangesPresentation();
        var selected = new TaskCompletionSource<WorktreeChangePresentationItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        presentation.Apply(
            new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Available,
                Changes =
                [
                    new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Staged,
                        RelativePath = "src/new file.cs",
                        PreviousRelativePath = "src/old file.cs",
                        ChangeKind = "Renamed",
                    },
                    new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Unstaged,
                        RelativePath = "src/both.cs",
                        ChangeKind = "Modified",
                    },
                    new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Untracked,
                        RelativePath = "src/new.txt",
                        ChangeKind = "Untracked",
                    },
                ],
                SelectedRelativePath = "src/new file.cs",
                SelectedDiff = "diff --git a/src/old file.cs b/src/new file.cs",
            },
            new SafeMarkdownService(),
            japanese: false,
            item =>
            {
                selected.TrySetResult(item);
                return Task.CompletedTask;
            });

        Assert.AreEqual(1, presentation.Staged.Count);
        Assert.AreEqual(1, presentation.Unstaged.Count);
        Assert.AreEqual(1, presentation.Untracked.Count);
        Assert.IsTrue(presentation.HasStaged);
        Assert.IsTrue(presentation.HasUnstaged);
        Assert.IsTrue(presentation.HasUntracked);
        Assert.AreEqual("src/new file.cs", presentation.SelectedPathText);
        Assert.IsTrue(presentation.SelectedDiffText.Contains("src/old file.cs", StringComparison.Ordinal));
        Assert.AreEqual("Renamed: src/old file.cs → src/new file.cs", presentation.Staged[0].DisplayText);
        Assert.IsTrue(presentation.Staged[0].AutomationName.Contains("Staged", StringComparison.Ordinal));

        presentation.Staged[0].SelectCommand.Execute(null);
        WorktreeChangePresentationItem clicked = await selected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(WorktreeChangeCategory.Staged, clicked.Category);
        Assert.AreEqual("src/new file.cs", clicked.RelativePath);
    }

    [TestMethod]
    public void Apply_EmptyAndUnavailableStatesAreExplicit()
    {
        var presentation = new WorktreeChangesPresentation();
        var markdown = new SafeMarkdownService();

        presentation.Apply(
            new WorktreeChangesResult { Availability = WorktreeChangesAvailability.Empty },
            markdown,
            japanese: false,
            _ => Task.CompletedTask);
        Assert.AreEqual("There are no worktree changes.", presentation.StatusText);
        Assert.IsFalse(presentation.HasStaged || presentation.HasUnstaged || presentation.HasUntracked);

        presentation.Apply(
            new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Unavailable,
                UnavailableReason = "Git is unavailable for this worktree.",
            },
            markdown,
            japanese: false,
            _ => Task.CompletedTask);
        Assert.AreEqual("Git is unavailable for this worktree.", presentation.StatusText);
        Assert.IsFalse(presentation.IsLoading);
    }

    [TestMethod]
    public void Apply_SelectedChangeWithoutTextDiffShowsExplanation()
    {
        var presentation = new WorktreeChangesPresentation();
        presentation.Apply(
            new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Available,
                Changes = [new WorktreeChangeItem { Category = WorktreeChangeCategory.Unstaged, RelativePath = "image.png", ChangeKind = "Modified" }],
                SelectedRelativePath = "image.png",
                SelectedDiff = string.Empty,
            },
            new SafeMarkdownService(),
            japanese: false,
            _ => Task.CompletedTask);

        Assert.AreEqual("image.png", presentation.SelectedPathText);
        Assert.AreEqual("No text diff is available for this change.", presentation.SelectedDiffText);
        Assert.IsTrue(presentation.HasSelectedDiff);
    }

    [TestMethod]
    public void ChatToolWindow_WorktreeChangesFlyoutIsGroupedReadOnlyAndAccessible()
    {
        using Stream stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(
            "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml")!;
        XDocument document = XDocument.Load(stream);
        XElement popup = document.Descendants(Presentation + "Popup")
            .Single(element => element.Attribute("IsOpen")?.Value == "{Binding IsWorktreeChangesOpen, Mode=TwoWay}");
        XElement border = popup.Element(Presentation + "Border")!;

        Assert.AreEqual("False", popup.Attribute("StaysOpen")?.Value);
        Assert.IsNotNull(popup.Descendants(Presentation + "KeyBinding")
            .SingleOrDefault(binding => binding.Attribute("Key")?.Value == "Escape"
                && binding.Attribute("Command")?.Value == "{Binding CloseWorktreeChangesCommand}"));
        Assert.AreEqual("Worktree changes", border.Attribute("AutomationProperties.Name")?.Value);
        Assert.IsTrue(border.Descendants(Presentation + "ItemsControl")
            .Any(element => element.Attribute("AutomationProperties.Name")?.Value == "Staged worktree changes"));
        Assert.IsTrue(border.Descendants(Presentation + "ItemsControl")
            .Any(element => element.Attribute("AutomationProperties.Name")?.Value == "Unstaged worktree changes"));
        Assert.IsTrue(border.Descendants(Presentation + "ItemsControl")
            .Any(element => element.Attribute("AutomationProperties.Name")?.Value == "Untracked worktree changes"));
        XElement diff = border.Descendants(Presentation + "TextBox")
            .Single(element => element.Attribute("AutomationProperties.Name")?.Value == "Selected worktree file diff");
        Assert.AreEqual("True", diff.Attribute("IsReadOnly")?.Value);
        Assert.IsFalse(border.Descendants(Presentation + "Button")
            .Any(button => button.Attribute("Content")?.Value is "Stage" or "Discard" or "Apply"));
        IEnumerable<XElement> changeButtons = border.Descendants(Presentation + "ItemsControl")
            .SelectMany(control => control.Descendants(Presentation + "Button"));
        Assert.AreEqual(3, changeButtons.Count());
        Assert.IsTrue(changeButtons.All(button =>
            button.Attribute("Content") is null
            && button.Element(Presentation + "TextBlock")?.Attribute("Text")?.Value == "{Binding DisplayText}"
            && button.Element(Presentation + "TextBlock")?.Attribute("TextTrimming")?.Value == "CharacterEllipsis"));
        Assert.IsTrue(border.DescendantsAndSelf(Presentation + "Border")
            .Any(element => element.Attribute("Background")?.Value?.Contains("EnvironmentColors.ToolWindowBackgroundBrushKey", StringComparison.Ordinal) == true));
    }
}
