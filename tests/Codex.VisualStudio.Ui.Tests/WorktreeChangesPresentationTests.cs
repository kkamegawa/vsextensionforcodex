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
    public void Apply_ShowsWhenTheCappedChangeCountIsOnlyALowerBound()
    {
        var presentation = new WorktreeChangesPresentation();
        WorktreeChangeItem[] changes = Enumerable.Range(0, 500)
            .Select(index => new WorktreeChangeItem
            {
                Category = WorktreeChangeCategory.Untracked,
                RelativePath = $"src/new-{index}.cs",
                ChangeKind = "Untracked",
            })
            .ToArray();

        presentation.Apply(
            new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Available,
                Changes = changes,
                TotalCount = 500,
                HasMoreChanges = true,
            },
            new SafeMarkdownService(),
            japanese: false,
            _ => Task.CompletedTask);

        Assert.AreEqual("At least 500 changes; showing the first 500.", presentation.StatusText);
    }

    [TestMethod]
    public void Apply_SelectionRefreshPreservesExistingChangeButtons()
    {
        var presentation = new WorktreeChangesPresentation();
        var select = new WorktreeChangeItem
        {
            Category = WorktreeChangeCategory.Unstaged,
            RelativePath = "src/changed.cs",
            ChangeKind = "Modified",
        };
        Action<WorktreeChangesResult> apply = result => presentation.Apply(
            result,
            new SafeMarkdownService(),
            japanese: false,
            _ => Task.CompletedTask);

        apply(new WorktreeChangesResult
        {
            Availability = WorktreeChangesAvailability.Available,
            Changes = [select],
        });
        WorktreeChangePresentationItem original = presentation.Unstaged[0];

        apply(new WorktreeChangesResult
        {
            Availability = WorktreeChangesAvailability.Available,
            Changes = [new WorktreeChangeItem
            {
                Category = select.Category,
                RelativePath = select.RelativePath,
                ChangeKind = select.ChangeKind,
            }],
            SelectedRelativePath = select.RelativePath,
            SelectedDiff = "diff --git a/src/changed.cs b/src/changed.cs",
        });

        Assert.AreSame(original, presentation.Unstaged[0]);
        Assert.IsTrue(presentation.HasSelectedDiff);
    }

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
    public void Apply_PreservesLiteralDiffAndWhitespace()
    {
        const string diff =
            "diff --git a/HelloWorld.csproj b/HelloWorld.csproj\n" +
            "--- a/HelloWorld.csproj\n+++ b/HelloWorld.csproj\n@@ -1 +1,6 @@\n" +
            "-  <TargetFramework>net10.0</TargetFramework>\n" +
            "+  <Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "+\t<TargetFramework>net11.0</TargetFramework>\n" +
            "+  </Project>\n+\n+  \n+   \n";
        Assert.AreEqual(diff, PresentDiff(diff).SelectedDiffText);
    }

    [TestMethod]
    [DataRow("+<TextBlock x:Name=\"Title\" Text=\"{Binding Title}\" />")]
    [DataRow("-List<string> names;\r\n+Task<Result<T>> GetAsync<T>();\r\n")]
    [DataRow("+<div><script>example()</script></div>")]
    [DataRow("# Heading\n**bold** and `code`  \n\n")]
    [DataRow("+\ttrailing spaces  ")]
    public void Apply_DoesNotInterpretCodeOrMarkdown(string diff)
    {
        Assert.AreEqual(diff, PresentDiff(diff).SelectedDiffText);
    }

    [TestMethod]
    public void Apply_RemovesControlSequencesButPreservesLiteralPathsAndDiff()
    {
        const string path = "src/[new](file) _sample_.cs";
        const string previous = "src/**old** file.cs";
        var presentation = PresentDiff(
            "\u001b[32m+\t<List>\u001b[0m\u0000\r\n",
            path + "\u0007",
            "\u001b[31m" + previous + "\u001b[0m");

        Assert.AreEqual("+\t<List>\r\n", presentation.SelectedDiffText);
        Assert.AreEqual(path, presentation.SelectedPathText);
        Assert.AreEqual($"Renamed: {previous} → {path}", presentation.Staged[0].DisplayText);
        Assert.AreEqual(path + "\u0007", presentation.Staged[0].RelativePath);
    }

    private static WorktreeChangesPresentation PresentDiff(
        string diff, string path = "HelloWorld.csproj", string? previous = null)
    {
        var presentation = new WorktreeChangesPresentation();
        presentation.Apply(
            new WorktreeChangesResult
            {
                Availability = WorktreeChangesAvailability.Available,
                Changes =
                [
                    new WorktreeChangeItem
                    {
                        Category = WorktreeChangeCategory.Staged,
                        RelativePath = path,
                        PreviousRelativePath = previous,
                        ChangeKind = previous is null ? "Modified" : "Renamed",
                    },
                ],
                SelectedRelativePath = path,
                SelectedDiff = diff,
            },
            new SafeMarkdownService(),
            japanese: false,
            _ => Task.CompletedTask);
        return presentation;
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
        XElement selectedPath = border.Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding WorktreeChanges.SelectedPathText}");
        Assert.AreEqual(
            "{Binding WorktreeChanges.SelectedPathText}",
            selectedPath.Attribute("AutomationProperties.Name")?.Value);
        Assert.AreEqual("Selected worktree file", selectedPath.Attribute("AutomationProperties.HelpText")?.Value);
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
