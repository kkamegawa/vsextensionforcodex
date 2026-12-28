using System.Xml.Linq;
using System.IO;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class SlashCommandPresentationTests
{
    private const string ResourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace VisualStudioExtensibility = "http://schemas.microsoft.com/visualstudio/extensibility/2022/xaml";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] SelectedChipCommands =
    [
        "{Binding RemoveCommand}",
        "{Binding RemoveCommand}",
        "{Binding SlashCommands.ClearCommandCommand}",
    ];

    [TestMethod]
    public void ShowSuggestions_OpensInlineListAndSelectsFirstAvailableCommand()
    {
        var viewModel = new SlashCommandPresentationViewModel();

        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor("/disabled", "Unavailable", IsAvailable: false),
            new SlashCommandSuggestionDescriptor("/review", "Review changes"),
        ]);

        Assert.IsTrue(viewModel.IsSuggestionOpen);
        Assert.AreEqual(2, viewModel.Suggestions.Count);
        Assert.AreSame(viewModel.Suggestions[1], viewModel.SelectedSuggestion);
        Assert.AreEqual("2 slash commands available.", viewModel.StatusAnnouncement);
    }

    [TestMethod]
    public async Task NavigationCommands_WrapAndSkipUnavailableCommands()
    {
        var viewModel = new SlashCommandPresentationViewModel();
        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor("/review", "Review changes"),
            new SlashCommandSuggestionDescriptor("/disabled", "Unavailable", IsAvailable: false),
            new SlashCommandSuggestionDescriptor("/status", "Show status"),
        ]);

        viewModel.MovePreviousCommand.Execute(null);
        await WaitForAsync(() => viewModel.SelectedSuggestion?.CommandName == "/status");

        viewModel.MoveNextCommand.Execute(null);
        await WaitForAsync(() => viewModel.SelectedSuggestion?.CommandName == "/review");
    }

    [TestMethod]
    public async Task AcceptSuggestion_UsesCommandChipWithoutWritingCommandIntoArgumentText()
    {
        var selected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new SlashCommandPresentationViewModel();
        viewModel.Configure(
            suggestion =>
            {
                selected.TrySetResult(suggestion.CommandName);
                return Task.CompletedTask;
            },
            _ => Task.FromResult(false));
        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor(
                "/review",
                "Review changes",
                "Additional review instructions",
                ShowArgumentInput: true),
        ]);

        viewModel.AcceptSuggestionCommand.Execute(null);

        Assert.AreEqual("/review", await selected.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await WaitForAsync(() => viewModel.HasActiveCommand);
        Assert.IsFalse(viewModel.IsSuggestionOpen);
        Assert.AreEqual("/review", viewModel.ActiveCommand?.CommandName);
        Assert.AreEqual(string.Empty, viewModel.ArgumentText);
        Assert.IsNotNull(viewModel.ExecuteKeyCommand);
        Assert.IsNotNull(viewModel.ClearKeyCommand);
    }

    [TestMethod]
    public async Task FixedOptionAndSuccessfulExecution_ClearOnlyAfterCallbackSucceeds()
    {
        var submitted = new TaskCompletionSource<SlashCommandSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new SlashCommandPresentationViewModel();
        viewModel.Configure(
            _ => Task.CompletedTask,
            submission =>
            {
                submitted.TrySetResult(submission);
                viewModel.ShowStatus("Reasoning effort set to High.");
                return Task.FromResult(true);
            });
        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor(
                "/reasoning",
                "Choose reasoning effort",
                Options:
                [
                    new SlashCommandOptionDescriptor("low", "Low"),
                    new SlashCommandOptionDescriptor("high", "High"),
                ]),
        ]);
        viewModel.AcceptSuggestionCommand.Execute(null);
        await WaitForAsync(() => viewModel.HasActiveCommand);

        viewModel.Options[1].UseCommand.Execute(null);
        await WaitForAsync(() => viewModel.SelectedOption?.Value == "high");
        StringAssert.Contains(viewModel.Options[1].AutomationName, "selected");
        viewModel.ExecuteCommand.Execute(null);

        SlashCommandSubmission result = await submitted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual("/reasoning", result.CommandName);
        Assert.AreEqual("high", result.OptionValue);
        await WaitForAsync(() => !viewModel.HasActiveCommand);
        Assert.AreEqual(0, viewModel.Options.Count);
        Assert.AreEqual(string.Empty, viewModel.ArgumentText);
        Assert.AreEqual("Reasoning effort set to High.", viewModel.StatusAnnouncement);
    }

    [TestMethod]
    public async Task FailedExecution_PreservesChipOptionAndArgument()
    {
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new SlashCommandPresentationViewModel();
        viewModel.Configure(
            _ => Task.CompletedTask,
            _ =>
            {
                viewModel.ShowFailure("Review could not be started.");
                executed.TrySetResult();
                return Task.FromResult(false);
            });
        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor(
                "/review",
                "Review changes",
                "Additional review instructions",
                ShowArgumentInput: true,
                Options: [new SlashCommandOptionDescriptor("uncommitted", "Uncommitted changes")]),
        ]);
        viewModel.AcceptSuggestionCommand.Execute(null);
        await WaitForAsync(() => viewModel.HasActiveCommand);
        viewModel.ArgumentText = "Focus on threading.";
        viewModel.Options[0].UseCommand.Execute(null);
        await WaitForAsync(() => viewModel.SelectedOption is not null);

        viewModel.ExecuteCommand.Execute(null);
        await executed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsTrue(viewModel.HasActiveCommand);
        Assert.AreEqual("Focus on threading.", viewModel.ArgumentText);
        Assert.AreEqual("uncommitted", viewModel.SelectedOption?.Value);
        Assert.AreEqual("Review could not be started.", viewModel.StatusAnnouncement);
    }

    [TestMethod]
    public void TypingArgument_DoesNotEchoTextPropertyChangedAcrossRemoteUi()
    {
        var viewModel = new SlashCommandPresentationViewModel();
        var raised = new List<string?>();
        viewModel.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        viewModel.ArgumentText = "multi-line\ninstructions";

        Assert.AreEqual("multi-line\ninstructions", viewModel.ArgumentText);
        Assert.IsFalse(raised.Contains(nameof(SlashCommandPresentationViewModel.ArgumentText)));
    }

    [TestMethod]
    public void DynamicPresentationText_IsSanitizedBeforeRemoteUiDisplay()
    {
        var viewModel = new SlashCommandPresentationViewModel();

        viewModel.ShowSuggestions(
        [
            new SlashCommandSuggestionDescriptor(
                "/model",
                "<b>Select</b> a model",
                Options: [new SlashCommandOptionDescriptor("raw", "<i>Fast</i>")]),
        ]);
        viewModel.ShowFailure("\u001b[31mFailed\u001b[0m");

        Assert.IsFalse(viewModel.Suggestions[0].Description.Contains('<'));
        Assert.IsFalse(viewModel.StatusAnnouncement.Contains('\u001b'));
    }

    [TestMethod]
    public void Xaml_SlashSuggestionsAreInlineBoundedAndKeyboardAccessible()
    {
        XDocument document = LoadXaml();
        XElement list = document
            .Descendants(Presentation + "ListBox")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding SlashCommands.Suggestions}");

        Assert.IsNull(
            list.Ancestors(Presentation + "Popup").FirstOrDefault(),
            "Slash-command suggestions must remain inline rather than using a Popup.");
        Assert.AreEqual("318", list.Attribute("MaxHeight")?.Value);
        Assert.AreEqual("Auto", list.Attribute("ScrollViewer.VerticalScrollBarVisibility")?.Value);
        Assert.AreEqual("True", list.Attribute("ScrollViewer.CanContentScroll")?.Value);
        Assert.AreEqual("True", list.Attribute("VirtualizingPanel.IsVirtualizing")?.Value);
        Assert.AreEqual("Recycling", list.Attribute("VirtualizingPanel.VirtualizationMode")?.Value);
        Assert.IsNotNull(list
            .Element(Presentation + "ListBox.ItemsPanel")?
            .Descendants(Presentation + "VirtualizingStackPanel")
            .SingleOrDefault());

        XElement composer = document
            .Descendants(Presentation + "TextBox")
            .Single(element => (element.Attribute("Text")?.Value ?? string.Empty)
                .Contains("ComposerText", StringComparison.Ordinal));
        XElement[] bindings = composer
            .Element(Presentation + "TextBox.InputBindings")!
            .Elements(Presentation + "KeyBinding")
            .ToArray();

        AssertKeyBinding(bindings, "Up", null, "{Binding SlashCommands.MovePreviousKeyCommand}");
        AssertKeyBinding(bindings, "Down", null, "{Binding SlashCommands.MoveNextKeyCommand}");
        AssertKeyBinding(bindings, "Return", null, "{Binding SlashCommands.AcceptSuggestionKeyCommand}");
        AssertKeyBinding(bindings, "Tab", null, "{Binding SlashCommands.AcceptSuggestionKeyCommand}");
        AssertKeyBinding(bindings, "Escape", null, "{Binding SlashCommands.DismissSuggestionsKeyCommand}");
        AssertKeyBinding(bindings, "Return", "Control", "{Binding SendKeyCommand}");
        Assert.AreEqual("True", composer.Attribute("AcceptsReturn")?.Value);
    }

    [TestMethod]
    public void Xaml_HistoryPanelStaysInTheToolWindowAndGivesTheListTheFlexibleArea()
    {
        XDocument document = LoadXaml();
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement resetButton = document
            .Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding ResetHistoryViewCommand}");
        XElement historyPanel = resetButton
            .Ancestors(Presentation + "Grid")
            .Single(element => element.Attribute("Visibility")?.Value == "{Binding IsHistoryOpen, Converter={StaticResource BoolToVis}}");
        XElement hostGrid = historyPanel.Parent!.Name == Presentation + "Grid"
            ? (XElement)historyPanel.Parent
            : throw new AssertFailedException("The history panel must be a child of the Visual Studio conversation grid.");
        XElement historyList = historyPanel
            .Descendants(Presentation + "ListBox")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding ThreadRows}");
        XElement loadMoreHistory = historyPanel.Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding LoadMoreCommand}");
        XElement details = historyPanel.Descendants(Presentation + "Expander").Single();
        XElement historyGrid = historyPanel.Descendants(Presentation + "Grid")
            .Single(element => element.Attribute(xaml + "Name")?.Value == "HistoryPanelGrid");
        XElement[] historyRows = historyGrid.Element(Presentation + "Grid.RowDefinitions")!
            .Elements(Presentation + "RowDefinition").ToArray();

        Assert.AreEqual("1", historyPanel.Attribute("Grid.Row")?.Value,
            "History must overlay the flexible transcript viewport inside the tool window.");
        Assert.IsNull(historyPanel.Ancestors(Presentation + "Popup").FirstOrDefault(),
            "History must not create a floating window outside the Visual Studio tool window.");
        XElement[] hostRows = hostGrid
            .Element(Presentation + "Grid.RowDefinitions")!
            .Elements(Presentation + "RowDefinition")
            .ToArray();
        Assert.AreEqual("*", hostRows[1].Attribute("Height")?.Value,
            "The history surface must use the flexible transcript row.");
        Assert.AreEqual("2", historyList.Attribute("Grid.Row")?.Value);
        XElement actions = historyGrid.Elements(Presentation + "StackPanel")
            .Single(element => element.Attribute("Grid.Row")?.Value == "3");
        XElement actionButtons = actions.Elements(Presentation + "WrapPanel").First();
        XElement join = historyPanel.Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding JoinThreadCommand}");
        Assert.AreSame(actionButtons, loadMoreHistory.Parent);
        Assert.AreSame(actionButtons, join.Parent,
            "Join must remain reachable even when conversation details are collapsed or scrolled.");
        Assert.AreEqual("{Binding IsHistoryOnly, Converter={StaticResource BoolToVis}}", join.Attribute("Visibility")?.Value);
        XElement originConfirmation = actions.Elements(Presentation + "Border")
            .Single(element => element.Attribute("Visibility")?.Value == "{Binding HasOriginConfirmation, Converter={StaticResource BoolToVis}}");
        XElement confirmationText = originConfirmation.Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding OriginConfirmationText}");
        XElement confirmationScroll = confirmationText.Parent!;
        Assert.AreEqual("ScrollViewer", confirmationScroll.Name.LocalName);
        Assert.AreEqual("72", confirmationScroll.Attribute("MaxHeight")?.Value,
            "Long paths in the warning must not push the decision buttons below the visible history actions.");
        Assert.AreEqual("Auto", confirmationScroll.Attribute("VerticalScrollBarVisibility")?.Value);
        Assert.AreEqual("Disabled", confirmationScroll.Attribute("HorizontalScrollBarVisibility")?.Value);
        foreach ((string command, string label) in new[]
        {
            ("{Binding OriginNewCommand}", "{Binding OriginNewText}"),
            ("{Binding OriginJoinCommand}", "{Binding OriginJoinText}"),
            ("{Binding OriginCancelCommand}", "{Binding OriginCancelText}"),
        })
        {
            XElement choice = originConfirmation.Descendants(Presentation + "Button")
                .Single(element => element.Attribute("Command")?.Value == command);
            Assert.AreEqual("{Binding OriginConfirmationId}", choice.Attribute("CommandParameter")?.Value,
                "Every choice must carry the confirmation identity so a stale click cannot apply to a later selection.");
            Assert.AreEqual(label, choice.Attribute("Content")?.Value);
        }
        XElement originBanner = document.Descendants(Presentation + "Border")
            .Single(element => element.Attribute("Visibility")?.Value == "{Binding HasOriginBanner, Converter={StaticResource BoolToVis}}");
        XElement originBannerText = originBanner.Element(Presentation + "TextBlock")!;
        Assert.AreEqual("{Binding OriginBannerText}", originBannerText.Attribute("Text")?.Value);
        Assert.AreEqual("54", originBannerText.Attribute("MaxHeight")?.Value,
            "The persistent origin notice must not expand the main status header without limit.");
        Assert.AreEqual("{Binding OriginBannerText}", originBannerText.Attribute("ToolTip")?.Value,
            "The full origin notice must remain available when the compact header text is trimmed.");
        XElement originLabel = historyList.Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding OriginLabel}");
        Assert.AreEqual("{Binding HasOriginLabel, Converter={StaticResource BoolToVis}}", originLabel.Attribute("Visibility")?.Value);
        Assert.AreEqual("{Binding OriginLabel}", originLabel.Attribute("ToolTip")?.Value);
        Assert.IsNull(historyList.Attribute("MinHeight"),
            "The conversation list must be allowed to shrink with a short tool-window viewport instead of clipping the panel.");
        Assert.AreEqual("True", historyList.Attribute("VirtualizingPanel.IsVirtualizing")?.Value);
        Assert.AreEqual("Recycling", historyList.Attribute("VirtualizingPanel.VirtualizationMode")?.Value);
        Assert.AreEqual("{Binding ResetHistoryViewCommand}", resetButton.Attribute("Command")?.Value);
        Assert.AreEqual("4", details.Attribute("Grid.Row")?.Value);
        Assert.AreEqual("{Binding IsHistoryDetailsExpanded, Mode=TwoWay}", details.Attribute("IsExpanded")?.Value);
        Assert.AreEqual("{StaticResource CommandOutputExpanderStyle}", details.Attribute("Style")?.Value,
            "The details expander must use the Visual Studio themed header and glyph.");
        Assert.AreEqual("{Binding ShowHistoryDetails, Converter={StaticResource BoolToVis}}", details.Attribute("Visibility")?.Value,
            "History actions must not remain visible for a filtered-out preview.");
        Assert.AreEqual("2*", historyRows[2].Attribute("Height")?.Value,
            "The virtualized history list receives twice the expanded details region's flexible space.");
        Assert.AreEqual("Auto", historyRows[3].Attribute("Height")?.Value,
            "Pagination keeps a compact row independent of the flexible list and details regions.");
        XElement detailsRowStyle = historyRows[4].Element(Presentation + "RowDefinition.Style")!.Element(Presentation + "Style")!;
        Assert.AreEqual("Auto", detailsRowStyle.Elements(Presentation + "Setter")
            .Single(setter => setter.Attribute("Property")?.Value == "Height")
            .Attribute("Value")?.Value,
            "Collapsed details should consume only their header height.");
        XElement detailsExpandedTrigger = detailsRowStyle.Descendants(Presentation + "DataTrigger").Single();
        Assert.AreEqual("{Binding DataContext.IsHistoryDetailsExpanded, ElementName=HistoryPanelGrid}",
            detailsExpandedTrigger.Attribute("Binding")?.Value);
        Assert.AreEqual("True", detailsExpandedTrigger.Attribute("Value")?.Value);
        Assert.AreEqual("*", detailsExpandedTrigger.Element(Presentation + "Setter")?.Attribute("Value")?.Value,
            "Expanded details share flexible space with the history list without a measure feedback loop.");
        Assert.IsNull(details.Attribute("MaxHeight"),
            "The details row is allocated proportionally instead of using a fixed expander height.");
        XElement detailsScroll = details.Element(Presentation + "ScrollViewer")!;
        Assert.AreEqual("Auto", detailsScroll.Attribute("VerticalScrollBarVisibility")?.Value);
        Assert.AreEqual("Disabled", detailsScroll.Attribute("HorizontalScrollBarVisibility")?.Value);
        Assert.IsNull(detailsScroll.Attribute("MaxHeight"));
        XElement presenter = document.Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xaml + "Key")?.Value == "CommandOutputExpanderStyle")
            .Descendants(Presentation + "ContentPresenter")
            .Single(element => element.Attribute(xaml + "Name")?.Value == "ExpandSite");
        Assert.AreEqual("1", presenter.Attribute("Grid.Row")?.Value);
        XElement contentRow = presenter.Parent!.Element(Presentation + "Grid.RowDefinitions")!
            .Elements(Presentation + "RowDefinition").ElementAt(1);
        Assert.AreEqual("*", contentRow.Attribute("Height")?.Value,
            "An Auto row measures the viewer at unbounded height and clips actions instead of scrolling.");
        Assert.IsFalse(details.Descendants(Presentation + "ItemsControl")
            .Any(element => element.Attribute("MaxHeight") is not null),
            "Related conversations and attachments must remain reachable through the details scroll region.");
        XElement headerScrollViewer = historyPanel
            .Descendants(Presentation + "ScrollViewer")
            .Single(element => element.Attribute("Grid.Row")?.Value == "0"
                && element.Attribute("MaxHeight")?.Value == "120");
        Assert.AreEqual("120", headerScrollViewer.Attribute("MaxHeight")?.Value,
            "History filters and status must scroll within a bounded header on short tool-window viewports.");

        XElement historySearch = historyPanel.Descendants()
            .Single(element => element.Name.LocalName == "SearchBox"
                && element.Attribute(Xaml + "Name")?.Value == "HistorySearchInput");
        Assert.AreEqual("{Binding HistorySearchText, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}",
            historySearch.Attribute("Text")?.Value);
        Assert.AreEqual("True", historySearch.Attribute("ShowSearchButton")?.Value);
        Assert.AreEqual("False", historySearch.Attribute("AllowRecentItems")?.Value,
            "History search terms must not be retained by the Visual Studio search history.");
        XElement historySearchHandler = historySearch.Descendants(VisualStudioExtensibility + "EventHandler")
            .Single(element => element.Attribute("Event")?.Value == "Searching");
        Assert.AreEqual("{Binding SearchHistoryCommand}", historySearchHandler.Attribute("Command")?.Value);
        Assert.AreEqual("{Binding Text, ElementName=HistorySearchInput}",
            historySearchHandler.Attribute("CommandParameter")?.Value);
        Assert.IsTrue(document.Root!
            .Descendants(Presentation + "DataTrigger")
            .Any(trigger => trigger.Attribute("Binding")?.Value == "{Binding IsHistoryOpen}"
                && trigger.Element(Presentation + "Setter")?.Attribute("Property")?.Value == "FocusManager.FocusedElement"
                && trigger.Element(Presentation + "Setter")?.Attribute("Value")?.Value == "{Binding ElementName=HistorySearchInput}"),
            "Opening the history panel must move keyboard focus into its search controls.");
    }

    private static void AssertKeyBinding(
        IEnumerable<XElement> bindings,
        string key,
        string? modifiers,
        string command)
    {
        int matchCount = bindings.Count(binding =>
            binding.Attribute("Key")?.Value == key
            && binding.Attribute("Modifiers")?.Value == modifiers
            && binding.Attribute("Command")?.Value == command);
        string failureReason = matchCount == 0
            ? "the binding is missing"
            : $"the binding is duplicated ({matchCount} matches)";

        Assert.AreEqual(
            1,
            matchCount,
            $"Expected exactly one KeyBinding for Key='{key}', Modifiers='{modifiers ?? "<none>"}', "
                + $"Command='{command}', but {failureReason}.");
    }

    [TestMethod]
    public void Xaml_SlashSuggestionRowsUsePairedVsThemeBrushes()
    {
        XDocument document = LoadXaml();
        XName xKey = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        XElement rowStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "SelectableRowStyle");

        XElement hoverTrigger = rowStyle
            .Descendants(Presentation + "Trigger")
            .Single(element => element.Attribute("Property")?.Value == "IsMouseOver");
        XElement selectedTrigger = rowStyle
            .Descendants(Presentation + "Trigger")
            .Single(element => element.Attribute("Property")?.Value == "IsSelected");

        AssertThemeBrushPair(
            hoverTrigger,
            "ToolWindowButtonHoverActiveBrushKey",
            "ToolWindowButtonHoverActiveGlyphBrushKey");
        AssertThemeBrushPair(
            selectedTrigger,
            "ToolWindowButtonDownBrushKey",
            "ToolWindowButtonDownActiveGlyphBrushKey");

        XElement list = document
            .Descendants(Presentation + "ListBox")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding SlashCommands.Suggestions}");
        XElement[] suggestionText = list
            .Descendants(Presentation + "TextBlock")
            .Where(element => element.Attribute("Text")?.Value is "{Binding CommandName}" or "{Binding Description}")
            .ToArray();

        Assert.HasCount(2, suggestionText);
        Assert.IsTrue(suggestionText.All(element => element.Attribute("Style")?.Value == "{x:Null}"));

        XElement suggestionButtonStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "SlashSuggestionButtonStyle");
        XElement normalForeground = suggestionButtonStyle
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Foreground");
        Assert.IsTrue(normalForeground.Attribute("Value")?.Value?.Contains(
            "ToolWindowTextBrushKey",
            StringComparison.Ordinal) == true);

        XElement[] buttonStateTriggers = suggestionButtonStyle
            .Descendants(Presentation + "DataTrigger")
            .ToArray();
        XElement buttonHoverTrigger = buttonStateTriggers
            .Single(element => element.Attribute("Binding")?.Value?.Contains("IsMouseOver", StringComparison.Ordinal) == true);
        XElement buttonSelectedTrigger = buttonStateTriggers
            .Single(element => element.Attribute("Binding")?.Value?.Contains("IsSelected", StringComparison.Ordinal) == true);
        Assert.AreEqual("True", buttonHoverTrigger.Attribute("Value")?.Value);
        Assert.AreEqual("True", buttonSelectedTrigger.Attribute("Value")?.Value);
        Assert.IsTrue(buttonHoverTrigger.Attribute("Binding")?.Value?.Contains(
            "RelativeSource AncestorType={x:Type ListBoxItem}",
            StringComparison.Ordinal) == true);
        Assert.IsTrue(buttonSelectedTrigger.Attribute("Binding")?.Value?.Contains(
            "RelativeSource AncestorType={x:Type ListBoxItem}",
            StringComparison.Ordinal) == true);
        Assert.IsTrue(Array.IndexOf(buttonStateTriggers, buttonSelectedTrigger)
            > Array.IndexOf(buttonStateTriggers, buttonHoverTrigger));
        AssertThemeForeground(buttonHoverTrigger, "ToolWindowButtonHoverActiveGlyphBrushKey");
        AssertThemeForeground(buttonSelectedTrigger, "ToolWindowButtonDownActiveGlyphBrushKey");

        XElement description = suggestionText
            .Single(element => element.Attribute("Text")?.Value == "{Binding Description}");
        Assert.IsNull(description.Attribute("Opacity"));
    }

    [TestMethod]
    public void Xaml_SlashArgumentInputUsesVisualStudioTextBoxThemePair()
    {
        XDocument document = LoadXaml();
        XName xKey = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        XElement rootGrid = document.Root!.Element(Presentation + "Grid")!;
        XElement resources = rootGrid.Element(Presentation + "Grid.Resources")!;
        XElement textBoxStyle = resources
            .Elements(Presentation + "Style")
            .Single(element => element.Attribute("TargetType")?.Value == "TextBox"
                && element.Attribute(xKey) is null);

        StringAssert.Contains(textBoxStyle.Attribute("BasedOn")?.Value, "VsResourceKeys.TextBoxStyleKey");

        XElement argumentInput = document
            .Descendants(Presentation + "TextBox")
            .Single(element => element.Attribute("AutomationProperties.Name")?.Value == "Slash command arguments");
        Assert.IsNull(argumentInput.Attribute("Background"));
        Assert.IsNull(argumentInput.Attribute("Foreground"));
        Assert.IsNull(argumentInput.Attribute("CaretBrush"));
        Assert.IsNull(argumentInput.Attribute("SelectionBrush"));
        Assert.IsNull(argumentInput.Element(Presentation + "TextBox.Style"));
    }

    [TestMethod]
    public void ClosedSuggestions_RemoveKeyCommandsSoNormalEditorGesturesContinue()
    {
        var viewModel = new SlashCommandPresentationViewModel();

        Assert.IsNull(viewModel.MovePreviousKeyCommand);
        Assert.IsNull(viewModel.MoveNextKeyCommand);
        Assert.IsNull(viewModel.AcceptSuggestionKeyCommand);
        Assert.IsNull(viewModel.DismissSuggestionsKeyCommand);

        viewModel.ShowSuggestions([new SlashCommandSuggestionDescriptor("/status", "Show status")]);

        Assert.IsNotNull(viewModel.MovePreviousKeyCommand);
        Assert.IsNotNull(viewModel.MoveNextKeyCommand);
        Assert.IsNotNull(viewModel.AcceptSuggestionKeyCommand);
        Assert.IsNotNull(viewModel.DismissSuggestionsKeyCommand);

        viewModel.CloseSuggestions();

        Assert.IsFalse(viewModel.HasStatusAnnouncement);
    }

    [TestMethod]
    public void Xaml_SelectedCommandUsesChipOptionsArgumentsAndLiveStatus()
    {
        XDocument document = LoadXaml();

        XElement commandName = document
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding SlashCommands.ActiveCommand.CommandName}");
        XElement commandChip = commandName.Ancestors(Presentation + "Border").First();
        AssertThemeAttribute(commandChip, "Background", "ToolWindowButtonDownBrushKey");
        AssertThemeAttribute(commandName, "Foreground", "ToolWindowButtonDownActiveGlyphBrushKey");

        XElement clearCommand = commandChip
            .Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding SlashCommands.ClearCommandCommand}");
        Assert.AreEqual(
            "{StaticResource SelectedChipIconButtonStyle}",
            clearCommand.Attribute("Style")?.Value);
        Assert.IsNotNull(document
            .Descendants(Presentation + "ItemsControl")
            .SingleOrDefault(element => element.Attribute("ItemsSource")?.Value == "{Binding SlashCommands.Options}"));
        Assert.IsNotNull(document
            .Descendants(Presentation + "TextBlock")
            .SingleOrDefault(element =>
                element.Attribute("Text")?.Value == "Selected"
                && element.Attribute("Visibility")?.Value?.Contains("IsSelected", StringComparison.Ordinal) == true));
        Assert.IsNotNull(document
            .Descendants(Presentation + "TextBox")
            .SingleOrDefault(element => element.Attribute("Text")?.Value?.Contains("SlashCommands.ArgumentText", StringComparison.Ordinal) == true));

        XElement status = document
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding SlashCommands.StatusAnnouncement}");
        XName automationLiveSetting = XName.Get("AutomationProperties.LiveSetting");
        Assert.AreEqual("Polite", status.Attribute(automationLiveSetting)?.Value);

        Assert.IsNotNull(document
            .Descendants(Presentation + "KeyBinding")
            .SingleOrDefault(element =>
                element.Attribute("Key")?.Value == "Return"
                && element.Attribute("Modifiers")?.Value == "Control"
                && element.Attribute("Command")?.Value == "{Binding SlashCommands.ExecuteKeyCommand}"));
        Assert.IsNotNull(document
            .Descendants(Presentation + "KeyBinding")
            .SingleOrDefault(element =>
                element.Attribute("Key")?.Value == "Escape"
                && element.Attribute("Command")?.Value == "{Binding SlashCommands.ClearKeyCommand}"));
    }

    [TestMethod]
    public void Xaml_SelectedChipIconStyleUsesPairedThemeBrushesForBothChipActions()
    {
        XDocument document = LoadXaml();
        XName xKey = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");

        XElement selectedChipIconStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "SelectedChipIconButtonStyle");
        Assert.AreEqual(
            "{StaticResource IconButtonStyle}",
            selectedChipIconStyle.Attribute("BasedOn")?.Value);
        XElement selectedForeground = selectedChipIconStyle
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Foreground");
        AssertThemeAttribute(
            selectedForeground,
            "Value",
            "ToolWindowButtonDownActiveGlyphBrushKey");

        XElement iconButtonStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "IconButtonStyle");
        XElement[] iconTriggers = iconButtonStyle
            .Descendants(Presentation + "ControlTemplate.Triggers")
            .Elements(Presentation + "Trigger")
            .ToArray();
        AssertThemeBrushPair(
            iconTriggers.Single(element => element.Attribute("Property")?.Value == "IsMouseOver"),
            "ToolWindowButtonHoverActiveBrushKey",
            "ToolWindowButtonHoverActiveGlyphBrushKey");
        AssertThemeBrushPair(
            iconTriggers.Single(element => element.Attribute("Property")?.Value == "IsPressed"),
            "ToolWindowButtonDownBrushKey",
            "ToolWindowButtonDownActiveGlyphBrushKey");

        XElement[] selectedChipActions = document
            .Descendants(Presentation + "Button")
            .Where(element => element.Attribute("Style")?.Value == "{StaticResource SelectedChipIconButtonStyle}")
            .ToArray();
        Assert.HasCount(3, selectedChipActions);
        CollectionAssert.AreEquivalent(
            SelectedChipCommands,
            selectedChipActions.Select(element => element.Attribute("Command")?.Value).ToArray());
    }

    [TestMethod]
    public void Xaml_PendingSkillChipIsContentSizedWithPairedThemeForeground()
    {
        XDocument document = LoadXaml();

        XElement pendingSkills = document
            .Descendants(Presentation + "ItemsControl")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding PendingSkills}");

        // The default ItemsControl panel is a vertical StackPanel, which stretches each chip's
        // Border to the full composer width instead of sizing it to its content (regression:
        // https://github.com/kkamegawa/vsextensionforcodex/issues -- skill chip spanned the panel).
        Assert.IsNotNull(pendingSkills
            .Element(Presentation + "ItemsControl.ItemsPanel")?
            .Descendants(Presentation + "WrapPanel")
            .SingleOrDefault());

        XElement displayName = pendingSkills
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding DisplayName}");
        XElement scopeLabel = pendingSkills
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding ScopeLabel}");
        AssertThemeAttribute(displayName, "Foreground", "ToolWindowButtonDownActiveGlyphBrushKey");
        AssertThemeAttribute(scopeLabel, "Foreground", "ToolWindowButtonDownActiveGlyphBrushKey");
    }

    [TestMethod]
    public void Xaml_SelectableOptionAndHistoryTextInheritOwningControlForeground()
    {
        XDocument document = LoadXaml();
        XName xKey = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        const string inheritingStyle = "{StaticResource SelectableContentTextStyle}";

        XElement textStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "SelectableContentTextStyle");
        Assert.IsFalse(textStyle
            .Elements(Presentation + "Setter")
            .Any(element => element.Attribute("Property")?.Value == "Foreground"));

        XElement options = document
            .Descendants(Presentation + "ItemsControl")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding SlashCommands.Options}");
        XElement optionButton = options
            .Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding UseCommand}");
        Assert.AreEqual(
            "{StaticResource SlashOptionButtonStyle}",
            optionButton.Attribute("Style")?.Value);
        XElement optionStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(xKey)?.Value == "SlashOptionButtonStyle");
        XElement optionSelectedTrigger = optionStyle
            .Descendants(Presentation + "DataTrigger")
            .Single(element => element.Attribute("Binding")?.Value == "{Binding IsSelected}");
        AssertThemeBrushPair(
            optionSelectedTrigger,
            "ToolWindowButtonDownBrushKey",
            "ToolWindowButtonDownActiveGlyphBrushKey");
        XElement[] optionText = options
            .Descendants(Presentation + "TextBlock")
            .Where(element => element.Attribute("Text")?.Value is "{Binding DisplayText}" or "Selected")
            .ToArray();
        Assert.HasCount(2, optionText);
        Assert.IsTrue(optionText.All(element => element.Attribute("Style")?.Value == inheritingStyle));
        Assert.IsTrue(optionText.All(element => element.Attribute("Foreground") is null));

        XElement history = document
            .Descendants(Presentation + "ListBox")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding ThreadRows}");
        Assert.AreEqual(
            "{StaticResource SelectableRowStyle}",
            history.Attribute("ItemContainerStyle")?.Value);
        XElement[] historyText = history
            .Descendants(Presentation + "TextBlock")
            .Where(element => element.Attribute("Text")?.Value is "{Binding Preview}" or "{Binding Cwd}" or "{Binding ReadStateBadgeText}")
            .ToArray();
        Assert.HasCount(3, historyText);
        Assert.IsTrue(historyText.All(element => element.Attribute("Style")?.Value == inheritingStyle));
        Assert.IsTrue(historyText.All(element => element.Attribute("Foreground") is null));
    }

    [TestMethod]
    public void Xaml_ComposerRemainsUsableAtNarrowToolWindowWidths()
    {
        XDocument document = LoadXaml();
        XElement rootGrid = document.Root!.Element(Presentation + "Grid")!;

        Assert.AreEqual("300", rootGrid.Attribute("MinWidth")?.Value);
        XElement actionRow = document
            .Descendants(Presentation + "Grid")
            .Single(element => element.Attribute("Margin")?.Value == "6,0,6,6");
        Assert.IsNotNull(actionRow.Element(Presentation + "Grid.ColumnDefinitions"));
        Assert.IsNotNull(actionRow.Elements(Presentation + "WrapPanel").SingleOrDefault());
    }

    [TestMethod]
    public void Xaml_PermissionsPickerUsesStableValueThemeAndAccessibleWarning()
    {
        XDocument document = LoadXaml();
        XName automationName = XName.Get("AutomationProperties.Name");
        XName automationHelpText = XName.Get("AutomationProperties.HelpText");

        XElement picker = document
            .Descendants(Presentation + "ComboBox")
            .Single(element => element.Attribute(automationName)?.Value == "Permissions");
        Assert.AreEqual("DisplayText", picker.Attribute("DisplayMemberPath")?.Value);
        Assert.AreEqual("Id", picker.Attribute("SelectedValuePath")?.Value);
        StringAssert.Contains(picker.Attribute("SelectedValue")?.Value, "SelectedApprovalModeId");
        Assert.AreEqual("{Binding IsApprovalModeEnabled}", picker.Attribute("IsEnabled")?.Value);
        Assert.AreEqual("{Binding ApprovalModeHelpText}", picker.Attribute(automationHelpText)?.Value);

        XElement warning = document
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute(automationName)?.Value == "Permission mode warning");
        Assert.AreEqual("{Binding ApprovalModeConfirmationText}", warning.Attribute(automationHelpText)?.Value);
        Assert.AreEqual("Assertive", warning.Attribute(XName.Get("AutomationProperties.LiveSetting"))?.Value);

        XElement confirmation = warning.Ancestors(Presentation + "Border").First();
        StringAssert.Contains(confirmation.Attribute("Background")?.Value, "ToolWindowBackgroundBrushKey");
        StringAssert.Contains(confirmation.Attribute("BorderBrush")?.Value, "ToolWindowBorderBrushKey");
    }

    private static XDocument LoadXaml()
    {
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(ResourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{ResourceName}' not found.");
        return XDocument.Load(stream);
    }

    private static void AssertThemeBrushPair(
        XElement trigger,
        string expectedBackgroundKey,
        string expectedForegroundKey)
    {
        Dictionary<string, string?> setters = trigger
            .Elements(Presentation + "Setter")
            .ToDictionary(
                setter => setter.Attribute("Property")?.Value ?? string.Empty,
                setter => setter.Attribute("Value")?.Value);

        Assert.IsTrue(setters["Background"]?.Contains(expectedBackgroundKey, StringComparison.Ordinal) == true);
        Assert.IsTrue(setters["Foreground"]?.Contains(expectedForegroundKey, StringComparison.Ordinal) == true);
    }

    private static void AssertThemeForeground(XElement trigger, string expectedForegroundKey)
    {
        XElement foregroundSetter = trigger
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Foreground");

        Assert.IsTrue(foregroundSetter.Attribute("Value")?.Value?.Contains(
            expectedForegroundKey,
            StringComparison.Ordinal) == true);
    }

    private static void AssertThemeAttribute(
        XElement element,
        string attributeName,
        string expectedThemeKey)
    {
        Assert.IsTrue(element.Attribute(attributeName)?.Value?.Contains(
            expectedThemeKey,
            StringComparison.Ordinal) == true);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("Timed out waiting for the presentation state to update.");
            }

            await Task.Delay(10);
        }
    }
}
