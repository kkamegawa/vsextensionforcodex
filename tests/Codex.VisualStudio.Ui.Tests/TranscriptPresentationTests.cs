using System.IO;
using System.Xml.Linq;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class TranscriptPresentationTests
{
    private const string ResourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
    private const string ToolWindowBackgroundBrushKey = "ToolWindowBackgroundBrushKey";
    private const string ToolWindowButtonDownActiveGlyphBrushKey = "ToolWindowButtonDownActiveGlyphBrushKey";
    private const string ToolWindowButtonDownBrushKey = "ToolWindowButtonDownBrushKey";
    private const string ToolWindowButtonHoverActiveBrushKey = "ToolWindowButtonHoverActiveBrushKey";
    private const string ToolWindowButtonHoverActiveGlyphBrushKey = "ToolWindowButtonHoverActiveGlyphBrushKey";
    private const string ToolWindowCodeBlockBackgroundBrushKey = "ToolWindowCodeBlockBackgroundBrushKey";
    private const string ToolWindowTextBrushKey = "ToolWindowTextBrushKey";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace VisualStudioExtensibility = "http://schemas.microsoft.com/visualstudio/extensibility/2022/xaml";

    [TestMethod]
    public void Xaml_WindowsSandboxPanelAndEmptyWelcomeShareTheVirtualizedTranscript()
    {
        XDocument document = LoadXaml();
        XElement transcript = GetTranscript(document);
        string xaml = transcript.ToString(SaveOptions.DisableFormatting);

        Assert.IsFalse(document.Descendants(Presentation + "ListBox").Any(element =>
            element.Attribute("ItemsSource")?.Value == "{Binding Items}"),
            "The canonical conversation collection must not be bound directly to the Remote UI.");
        Assert.AreEqual("True", transcript.Attribute("VirtualizingPanel.IsVirtualizing")?.Value);
        Assert.AreEqual("Recycling", transcript.Attribute("VirtualizingPanel.VirtualizationMode")?.Value);
        Assert.AreEqual("Pixel", transcript.Attribute("VirtualizingPanel.ScrollUnit")?.Value);

        XElement resources = transcript.Element(Presentation + "ListBox.Resources")!;
        XElement messageTemplate = resources.Elements(Presentation + "DataTemplate")
            .Single(element => element.Attribute(X + "Key")?.Value == "TranscriptMessageTemplate");
        XElement panelTemplate = resources.Elements(Presentation + "DataTemplate")
            .Single(element => element.Attribute(X + "Key")?.Value == "WindowsSandboxPanelTemplate");
        XElement headerTemplate = resources.Elements(Presentation + "DataTemplate")
            .Single(element => element.Attribute(X + "Key")?.Value == "TranscriptSandboxHeaderTemplate");
        XElement emptyTemplate = resources.Elements(Presentation + "DataTemplate")
            .Single(element => element.Attribute(X + "Key")?.Value == "EmptyTranscriptHeaderTemplate");

        Assert.IsFalse(messageTemplate.Descendants(Presentation + "ComboBox").Any(),
            "Sandbox controls must not be created as part of every virtualized transcript row.");
        Assert.IsTrue(panelTemplate.Descendants(Presentation + "ComboBox").Any());
        Assert.IsTrue(headerTemplate.Descendants(Presentation + "ContentControl").Any(element =>
            element.Attribute("Content")?.Value == "{Binding TranscriptHeaderPresentation}"),
            "The header must bind controls to its typed presentation object.");
        Assert.IsFalse(headerTemplate.DescendantsAndSelf().Attributes().Any(attribute =>
            attribute.Value.Contains("RelativeSource", StringComparison.Ordinal)),
            "The Remote UI header must not recover the ChatViewModel through an ancestor proxy.");
        Assert.IsFalse(panelTemplate.DescendantsAndSelf().Attributes().Any(attribute =>
            attribute.Value.Contains("RelativeSource", StringComparison.Ordinal)),
            "Sandbox bindings must resolve directly on the header presentation object.");

        XElement emptyGrid = emptyTemplate.Element(Presentation + "Grid")!;
        Assert.AreEqual(
            "{Binding ViewportHeight, RelativeSource={RelativeSource AncestorType={x:Type ScrollViewer}}}",
            emptyGrid.Attribute("MinHeight")?.Value,
            "The empty welcome fills the viewport by reading only the client-side scroll viewer's layout size.");
        Assert.AreEqual("{Binding TranscriptHeaderPresentation}", emptyGrid.Attribute("DataContext")?.Value);
        Assert.IsTrue(emptyGrid.Descendants(Presentation + "StackPanel").Any(element =>
            element.Attribute("VerticalAlignment")?.Value == "Center"
            && element.Attribute("Visibility")?.Value == "{Binding IsThreadEmpty, Converter={StaticResource BoolToVis}}"),
            "The welcome content must remain centered in the empty transcript viewport.");

        XElement itemContainerStyle = transcript.Element(Presentation + "ListBox.ItemContainerStyle")!
            .Element(Presentation + "Style")!;
        XElement headerContainerTrigger = itemContainerStyle.Element(Presentation + "Style.Triggers")!
            .Elements(Presentation + "DataTrigger")
            .Single(element => element.Attribute("Binding")?.Value == "{Binding IsWindowsSandboxPanelHeader}");
        Assert.AreEqual("False", headerContainerTrigger.Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Focusable").Attribute("Value")?.Value);
        Assert.AreEqual("False", headerContainerTrigger.Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "IsTabStop").Attribute("Value")?.Value);
        Assert.AreEqual("False", headerContainerTrigger.Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "IsSelected").Attribute("Value")?.Value);
        Assert.AreEqual("0", headerContainerTrigger.Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Margin").Attribute("Value")?.Value);
        Assert.AreEqual("0", headerContainerTrigger.Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Padding").Attribute("Value")?.Value);

        XElement sandboxPanel = transcript
            .Descendants(Presentation + "Border")
            .Single(element => element.Attribute("Visibility")?.Value
                == "{Binding ShowWindowsSandboxPanel, Converter={StaticResource BoolToVis}}");
        Assert.AreSame(transcript, sandboxPanel.Ancestors(Presentation + "ListBox").First());
        Assert.IsTrue(xaml.Contains("{Binding StartWindowsSandboxSetupCommand}", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("{Binding CheckWindowsSandboxReadinessCommand}", StringComparison.Ordinal));

        XElement welcome = transcript
            .Descendants(Presentation + "StackPanel")
            .Single(element => element.Attribute("Visibility")?.Value
                == "{Binding IsThreadEmpty, Converter={StaticResource BoolToVis}}");
        Assert.IsTrue(welcome.Ancestors(Presentation + "DataTemplate").Any());
        Assert.IsFalse(
            document.Descendants(Presentation + "StackPanel").Any(element =>
                element.Attribute("VerticalAlignment")?.Value == "Center"
                && element.Attribute("Visibility")?.Value == "{Binding IsThreadEmpty, Converter={StaticResource BoolToVis}}"
                && !element.Ancestors(Presentation + "ListBox").Any()),
            "The empty-thread welcome must not remain as a fixed overlay over the transcript.");
    }

    [TestMethod]
    public void Xaml_TranscriptAuthorUsesPairedVsThemeColorsAtFullOpacity()
    {
        XDocument document = LoadXaml();
        XElement author = document
            .Descendants(Presentation + "TextBlock")
            .Single(element => element.Attribute("Text")?.Value == "{Binding DisplayRole}");

        AssertDynamicThemeKey(author, "Foreground", ToolWindowTextBrushKey);
        Assert.IsNull(
            author.Attribute("Opacity"),
            "Author labels are essential context and must remain at full opacity in High Contrast themes.");

        XElement messageCard = author
            .Ancestors(Presentation + "Border")
            .First(element => element.Element(Presentation + "Border.Style") is not null);
        XElement defaultBackground = messageCard
            .Element(Presentation + "Border.Style")!
            .Element(Presentation + "Style")!
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Background");
        AssertDynamicThemeKey(defaultBackground, "Value", ToolWindowBackgroundBrushKey);
    }

    [TestMethod]
    public void Xaml_CommandOutputUsesAccessibleStandardExpanderWithTwoWayState()
    {
        XDocument document = LoadXaml();
        XElement expander = document
            .Descendants(Presentation + "Expander")
            .Single(element => element.Attribute("IsExpanded")?.Value?.Contains(
                nameof(ChatItemViewModel.IsCommandOutputExpanded), StringComparison.Ordinal) == true);

        Assert.AreEqual(
            "{Binding IsCommandOutputExpanded, Mode=TwoWay}",
            expander.Attribute("IsExpanded")?.Value);
        Assert.AreEqual(
            "{Binding CommandOutputAutomationName}",
            expander.Attributes().Single(attribute => attribute.Name.LocalName == "AutomationProperties.Name").Value);
        Assert.AreEqual(
            "{Binding CommandOutputAutomationHelpText}",
            expander.Attributes().Single(attribute => attribute.Name.LocalName == "AutomationProperties.HelpText").Value);
        AssertDynamicThemeKey(expander, "Background", ToolWindowCodeBlockBackgroundBrushKey);
        AssertDynamicThemeKey(expander, "Foreground", ToolWindowTextBrushKey);
        Assert.AreEqual("{StaticResource CommandOutputExpanderStyle}", expander.Attribute("Style")?.Value);

        XElement expanderStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(X + "Key")?.Value == "CommandOutputExpanderStyle");
        XElement visibilityTrigger = expanderStyle
            .Descendants(Presentation + "DataTrigger")
            .Single(element => element.Attribute("Binding")?.Value == "{Binding IsCommandOutputCollapsible}");
        Assert.AreEqual("True", visibilityTrigger.Attribute("Value")?.Value);
        Assert.AreEqual(
            "Visible",
            visibilityTrigger.Elements(Presentation + "Setter")
                .Single(element => element.Attribute("Property")?.Value == "Visibility")
                .Attribute("Value")?.Value);

        // An inline <Expander.Header> element has the Expander as its logical parent, so it inherits
        // the Expander foreground and ignores the header ToggleButton's hover/pressed foreground.
        // The label must be plain header data realized by HeaderTemplate instead.
        Assert.IsNull(
            expander.Element(Presentation + "Expander.Header"),
            "The header label must not be an inline element; it would not inherit the header state foreground.");
        Assert.AreEqual("{Binding CommandOutputExpansionLabel}", expander.Attribute("Header")?.Value);
        XElement header = expander
            .Element(Presentation + "Expander.HeaderTemplate")!
            .Element(Presentation + "DataTemplate")!
            .Element(Presentation + "TextBlock")!;
        Assert.AreEqual("{Binding}", header.Attribute("Text")?.Value);
        Assert.AreEqual(
            "{StaticResource CommandOutputExpanderHeaderTextStyle}",
            header.Attribute("Style")?.Value);
        Assert.IsNull(
            header.Attribute("Foreground"),
            "The header label must inherit the ToggleButton foreground for every interaction state.");
    }

    [TestMethod]
    public void Xaml_CommandOutputExpanderHeaderUsesPairedVsThemeStatesAndKeyboardFocus()
    {
        XDocument document = LoadXaml();
        XElement expanderStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(X + "Key")?.Value == "CommandOutputExpanderStyle");
        XElement expanderTemplate = expanderStyle
            .Descendants(Presentation + "ControlTemplate")
            .Single(element => element.Attribute("TargetType")?.Value == "Expander");
        XElement headerToggle = expanderTemplate
            .Descendants(Presentation + "ToggleButton")
            .Single(element => element.Attribute(X + "Name")?.Value == "HeaderSite");

        Assert.AreEqual(
            "{Binding IsExpanded, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}",
            headerToggle.Attribute("IsChecked")?.Value);
        Assert.IsNull(
            headerToggle.Attribute("Foreground"),
            "The header toggle must inherit its normal foreground so template state triggers can override it.");

        XElement toggleTemplate = headerToggle
            .Descendants(Presentation + "ControlTemplate")
            .Single(element => element.Attribute("TargetType")?.Value == "ToggleButton");
        XElement glyph = toggleTemplate
            .Descendants(Presentation + "Path")
            .Single(element => element.Attribute(X + "Name")?.Value == "HeaderGlyph");
        Assert.AreEqual("{TemplateBinding Foreground}", glyph.Attribute("Fill")?.Value);

        XElement contentPresenter = toggleTemplate
            .Descendants(Presentation + "ContentPresenter")
            .Single();
        Assert.AreEqual(
            "{TemplateBinding Foreground}",
            contentPresenter.Attributes()
                .Single(attribute => attribute.Name.LocalName == "TextElement.Foreground")
                .Value);

        XElement[] triggers = toggleTemplate
            .Descendants(Presentation + "Trigger")
            .ToArray();
        AssertTriggerThemePair(
            triggers.Single(element => element.Attribute("Property")?.Value == "IsMouseOver"),
            ToolWindowButtonHoverActiveBrushKey,
            ToolWindowButtonHoverActiveGlyphBrushKey);
        AssertTriggerThemePair(
            triggers.Single(element => element.Attribute("Property")?.Value == "IsPressed"),
            ToolWindowButtonDownBrushKey,
            ToolWindowButtonDownActiveGlyphBrushKey);

        XElement checkedTrigger = triggers
            .Single(element => element.Attribute("Property")?.Value == "IsChecked");
        Assert.IsFalse(
            checkedTrigger.Elements(Presentation + "Setter").Any(element =>
                element.Attribute("Property")?.Value is "Background" or "Foreground"),
            "An expanded command must retain the normal themed header colors instead of looking selected.");
        Assert.AreEqual(
            "HeaderGlyph",
            checkedTrigger.Elements(Presentation + "Setter")
                .Single(element => element.Attribute("Property")?.Value == "Data")
                .Attribute("TargetName")?.Value);

        XElement focusTrigger = triggers
            .Single(element => element.Attribute("Property")?.Value == "IsKeyboardFocused");
        Assert.IsFalse(
            focusTrigger.Elements(Presentation + "Setter").Any(element =>
                element.Attribute("Property")?.Value == "Background"),
            "Keyboard focus must use the themed focus border without repainting the header surface.");
        XElement focusVisibility = focusTrigger
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("TargetName")?.Value == "KeyboardFocusBorder");
        Assert.AreEqual("Visibility", focusVisibility.Attribute("Property")?.Value);
        Assert.AreEqual("Visible", focusVisibility.Attribute("Value")?.Value);

        XElement focusBorder = toggleTemplate
            .Descendants(Presentation + "Border")
            .Single(element => element.Attribute(X + "Name")?.Value == "KeyboardFocusBorder");
        AssertDynamicThemeKey(focusBorder, "BorderBrush", ToolWindowTextBrushKey);
    }

    [TestMethod]
    public void Xaml_CommandOutputSurfacesUseNoWrapAndHorizontalScrolling()
    {
        XDocument document = LoadXaml();
        XElement[] commandTextBoxes = GetTranscript(document)
            .Descendants(Presentation + "TextBox")
            .Where(element => element.Attribute("Text")?.Value == "{Binding Text, Mode=OneWay}"
                && element.Attribute("FontFamily")?.Value?.StartsWith("Consolas", StringComparison.Ordinal) == true)
            .ToArray();

        Assert.AreEqual(3, commandTextBoxes.Length);
        foreach (XElement textBox in commandTextBoxes)
        {
            Assert.AreEqual("NoWrap", textBox.Attribute("TextWrapping")?.Value);
            AssertSelectableTranscriptText(textBox);
            XElement scrollViewer = textBox.Ancestors(Presentation + "ScrollViewer").First();
            Assert.AreEqual("Auto", scrollViewer.Attribute("HorizontalScrollBarVisibility")?.Value);
        }

        XElement expandedOutput = commandTextBoxes
            .Select(element => element.Ancestors(Presentation + "ScrollViewer").First())
            .Single(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == "AutomationProperties.Name"
                && attribute.Value == "Buffered command output"));
        Assert.AreEqual("320", expandedOutput.Attribute("MaxHeight")?.Value);
        Assert.AreEqual("Auto", expandedOutput.Attribute("VerticalScrollBarVisibility")?.Value);

        XElement preview = commandTextBoxes
            .Select(element => element.Ancestors(Presentation + "ScrollViewer").First())
            .Single(element => element.Attributes().Any(attribute =>
                attribute.Name.LocalName == "AutomationProperties.Name"
                && attribute.Value == "Command output preview"));
        Assert.AreEqual("Disabled", preview.Attribute("VerticalScrollBarVisibility")?.Value);
        Assert.IsTrue(preview.Descendants(Presentation + "DataTrigger").Any(element =>
            element.Attribute("Binding")?.Value == "{Binding IsCommandOutputExpanded}"
            && element.Attribute("Value")?.Value == "True"));
    }

    [TestMethod]
    public void Xaml_TranscriptBodiesAndPlanTextUseReadOnlySelectableTextBoxes()
    {
        XDocument document = LoadXaml();
        XElement transcript = GetTranscript(document);
        XElement selectableStyle = document
            .Descendants(Presentation + "Style")
            .Single(element => element.Attribute(X + "Key")?.Value == "SelectableTranscriptTextStyle");

        Assert.AreEqual("TextBox", selectableStyle.Attribute("TargetType")?.Value);
        Assert.IsTrue(selectableStyle.Elements(Presentation + "Setter").Any(element =>
            element.Attribute("Property")?.Value == "IsReadOnly"
            && element.Attribute("Value")?.Value == "True"));
        Assert.IsTrue(selectableStyle.Elements(Presentation + "Setter").Any(element =>
            element.Attribute("Property")?.Value == "IsTabStop"
            && element.Attribute("Value")?.Value == "True"));
        Assert.IsTrue(selectableStyle.Elements(Presentation + "Setter").Any(element =>
            element.Attribute("Property")?.Value == "MinHeight"
            && element.Attribute("Value")?.Value == "0"));
        Assert.IsTrue(selectableStyle.Elements(Presentation + "Setter").Any(element =>
            element.Attribute("Property")?.Value == "VerticalContentAlignment"
            && element.Attribute("Value")?.Value == "Top"));
        Assert.IsTrue(selectableStyle.Elements(Presentation + "Setter").Any(element =>
            element.Attribute("Property")?.Value == "IsReadOnlyCaretVisible"
            && element.Attribute("Value")?.Value == "True"));

        XElement[] boundBodies = transcript
            .Descendants(Presentation + "TextBox")
            .Where(element => element.Attribute("Text")?.Value is "{Binding Text, Mode=OneWay}"
                or "{Binding Code, Mode=OneWay}"
                or "{Binding PlanDeltaText, Mode=OneWay}")
            .ToArray();

        Assert.IsTrue(boundBodies.Length >= 8, "Message prose, Markdown blocks, code, command output, and plans must be selectable.");
        foreach (XElement textBox in boundBodies)
        {
            AssertSelectableTranscriptText(textBox);
        }

        Assert.IsTrue(transcript.Descendants(Presentation + "TextBox").Any(element =>
            element.Attribute("Text")?.Value == "{Binding ., Mode=OneWay}"),
            "Fallback plan steps must be rendered with a selectable read-only control.");
        Assert.IsTrue(transcript.Descendants(Presentation + "TextBox").Any(element =>
            element.Attribute("Text")?.Value == "{Binding Text, Mode=OneWay}"
            && element.Ancestors(Presentation + "Grid").Any(grid => grid.Attribute("Margin")?.Value == "0,2")),
            "Structured plan step text must be selectable.");
    }

    [TestMethod]
    public void Xaml_ConversationSearchUsesVisualStudioSearchBoxWithoutShortcutClaim()
    {
        XDocument document = LoadXaml();
        XElement[] bindings = document.Descendants(Presentation + "KeyBinding").ToArray();
        Assert.IsFalse(bindings.Any(element => element.Attribute("Key")?.Value == "F"
            && element.Attribute("Modifiers")?.Value == "Alt+Shift"));

        XElement openSearchButton = document
            .Descendants(Presentation + "Button")
            .Single(element => element.Attribute("Command")?.Value == "{Binding OpenTranscriptSearchCommand}");
        Assert.AreEqual("Search conversation", openSearchButton.Attribute("ToolTip")?.Value);
        Assert.AreEqual("Search conversation", openSearchButton.Attributes()
            .Single(attribute => attribute.Name.LocalName == "AutomationProperties.Name").Value);

        XElement searchBox = document.Descendants()
            .Single(element => element.Name.LocalName == "SearchBox"
                && element.Attribute(X + "Name")?.Value == "TranscriptSearchInput");
        Assert.AreEqual("{Binding TranscriptSearchText, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}",
            searchBox.Attribute("Text")?.Value);
        Assert.AreEqual("True", searchBox.Attribute("ShowSearchButton")?.Value);
        Assert.AreEqual("False", searchBox.Attribute("AllowRecentItems")?.Value,
            "Transcript search terms must not be retained by the Visual Studio search history.");
        Assert.AreEqual("Search conversation text", searchBox.Attributes()
            .Single(attribute => attribute.Name.LocalName == "AutomationProperties.Name").Value);

        XElement searchHandler = searchBox.Descendants(VisualStudioExtensibility + "EventHandler")
            .Single(element => element.Attribute("Event")?.Value == "Searching");
        Assert.AreEqual("{Binding SearchTranscriptCommand}", searchHandler.Attribute("Command")?.Value);
        Assert.AreEqual("{Binding Text, ElementName=TranscriptSearchInput}",
            searchHandler.Attribute("CommandParameter")?.Value);
        Assert.IsTrue(searchBox.Descendants(Presentation + "KeyBinding")
            .Any(element => element.Attribute("Key")?.Value == "Escape"
                && element.Attribute("Command")?.Value == "{Binding CloseTranscriptSearchCommand}"),
            "Escape must continue to close conversation search.");
    }

    private static void AssertDynamicThemeKey(XElement element, string attributeName, string expectedKey)
    {
        string? value = element.Attribute(attributeName)?.Value;
        Assert.IsNotNull(value);
        StringAssert.StartsWith(value, "{DynamicResource ");
        StringAssert.Contains(value, expectedKey);
    }

    private static XElement GetTranscript(XDocument document)
        => document
            .Descendants(Presentation + "ListBox")
            .Single(element => element.Attribute("ItemsSource")?.Value == "{Binding TranscriptItems}");

    private static void AssertSelectableTranscriptText(XElement textBox)
    {
        string? text = textBox.Attribute("Text")?.Value;
        Assert.IsNotNull(text);
        StringAssert.Contains(text, "Mode=OneWay");
        string? style = textBox.Attribute("Style")?.Value;
        Assert.IsTrue(style?.StartsWith("{StaticResource Selectable", StringComparison.Ordinal) == true,
            "Transcript text must reference a keyed, VS-themed selectable TextBox style directly.");
    }

    private static void AssertTriggerThemePair(
        XElement trigger,
        string expectedBackgroundKey,
        string expectedForegroundKey)
    {
        XElement backgroundSetter = trigger
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Background");
        Assert.AreEqual("HeaderBackground", backgroundSetter.Attribute("TargetName")?.Value);
        AssertDynamicThemeKey(backgroundSetter, "Value", expectedBackgroundKey);

        XElement foregroundSetter = trigger
            .Elements(Presentation + "Setter")
            .Single(element => element.Attribute("Property")?.Value == "Foreground");
        AssertDynamicThemeKey(foregroundSetter, "Value", expectedForegroundKey);
    }

    private static XDocument LoadXaml()
    {
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(ResourceName);
        Assert.IsNotNull(stream, $"Embedded resource '{ResourceName}' not found.");
        return XDocument.Load(stream);
    }
}
