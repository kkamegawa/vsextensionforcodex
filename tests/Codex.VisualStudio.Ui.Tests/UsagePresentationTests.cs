using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class UsagePresentationTests
{
    private static readonly string[] UsageCommands =
        ["{Binding OpenUsageDashboardCommand}", "{Binding OpenUsageHelpCommand}", "{Binding CloseUsageCommand}"];

    [TestMethod]
    [DataRow(-10, 100)]
    [DataRow(0, 100)]
    [DataRow(20, 80)]
    [DataRow(100, 0)]
    [DataRow(150, 0)]
    public void Update_ComputesClampedRemainingPercent(int usedPercent, int expectedRemaining)
    {
        var presentation = new UsagePresentation();
        presentation.Update(Result(new RateLimitInfo
        {
            Primary = new RateLimitWindowInfo
            {
                UsedPercent = usedPercent,
                WindowDurationMinutes = 300,
                ResetsAt = 1_800_000_000,
            },
            Secondary = new RateLimitWindowInfo { UsedPercent = 50, WindowDurationMinutes = 10_080 },
        }), DateTimeOffset.UnixEpoch, new SafeMarkdownService());

        StringAssert.StartsWith(presentation.PrimaryText, $"5-hour limit: {expectedRemaining}% remaining");
        StringAssert.StartsWith(presentation.SecondaryText, "Weekly limit: 50% remaining");
        StringAssert.Contains(presentation.PrimaryText, "UTC");
    }

    [TestMethod]
    public void Update_MissingUsedPercent_IsNotPresentedAsUsage()
    {
        var presentation = new UsagePresentation();
        presentation.Update(Result(new RateLimitInfo
        {
            Primary = new RateLimitWindowInfo { WindowDurationMinutes = 300 },
        }), DateTimeOffset.UnixEpoch, new SafeMarkdownService());

        Assert.IsFalse(presentation.HasData);
        Assert.AreEqual("Usage data is unavailable.", presentation.StatusText);
    }

    [TestMethod]
    [DataRow("ja-JP")]
    [DataRow("de-DE")]
    [DataRow("fr-FR")]
    public void Update_FormatsUpdatedTextWithInvariantCulture(string cultureName)
    {
        System.Globalization.CultureInfo previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(cultureName);
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultureName);
            var presentation = new UsagePresentation();

            presentation.Update(
                Result(new RateLimitInfo { Primary = new RateLimitWindowInfo { UsedPercent = 20 } }),
                new DateTimeOffset(2027, 5, 6, 12, 34, 0, TimeSpan.Zero),
                new SafeMarkdownService());

            Assert.AreEqual("Updated May 6, 2027 12:34 UTC", presentation.UpdatedText);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [TestMethod]
    public void Update_SelectsCanonicalOrExactlyOneMapEntryOnly()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult(), DateTimeOffset.UnixEpoch, new SafeMarkdownService());
        Assert.IsFalse(presentation.HasData);

        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["one"] = new() { Primary = new() { UsedPercent = 40 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService());
        Assert.AreEqual("60% remaining", presentation.ToolbarText);

        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["other"] = new() { Primary = new() { UsedPercent = 10 } },
                ["CODEX"] = new() { Primary = new() { UsedPercent = 25 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService());
        Assert.AreEqual("75% remaining", presentation.ToolbarText);

        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["one"] = new() { Primary = new() { UsedPercent = 40 } },
                ["two"] = new() { Primary = new() { UsedPercent = 60 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService());
        Assert.IsFalse(presentation.HasData);
    }

    [TestMethod]
    public void Update_SanitizesAndBoundsCreditBalance()
    {
        var presentation = new UsagePresentation();
        presentation.Update(Result(new RateLimitInfo
        {
            Primary = new() { UsedPercent = 10 },
            Credits = new() { HasCredits = true, Balance = new string('x', 200) + "\r\nnext" },
        }), DateTimeOffset.UnixEpoch, new SafeMarkdownService());

        Assert.IsTrue(presentation.HasCredits);
        Assert.AreEqual(137, presentation.CreditsText.Length);
        Assert.IsFalse(presentation.CreditsText.Contains('\r'));
        Assert.IsFalse(presentation.CreditsText.Contains('\n'));
    }

    [TestMethod]
    public void Update_CreditOnlyResultRemainsAccessibleAndAvailableToStatus()
    {
        var presentation = new UsagePresentation();
        presentation.Update(Result(new RateLimitInfo
        {
            Credits = new() { HasCredits = true, Balance = "<b>12.50</b>\r\nignored" },
        }), DateTimeOffset.UnixEpoch, new SafeMarkdownService());

        Assert.IsTrue(presentation.HasData);
        Assert.IsTrue(presentation.HasCredits);
        Assert.AreEqual("Credit information available.", presentation.StatusText);
        Assert.AreEqual("Credits: 12.50 ignored", presentation.SlashStatusText);
        StringAssert.Contains(presentation.AutomationHelpText, "Credits: 12.50 ignored");
    }

    [TestMethod]
    [DataRow("usd", "Monthly spend: $12.3400 of $100.00 · 87% remaining")]
    [DataRow("credit", "Monthly spend: 12.3400 credits of 100.00 credits · 87% remaining")]
    [DataRow(null, "Monthly spend: 12.3400 credits of 100.00 credits · 87% remaining")]
    public void Update_PresentsMonthlySpendWithoutChangingDecimalPrecision(string? unit, string expected)
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new()
                {
                    IndividualLimit = new IndividualRateLimitInfo
                    {
                        Unit = unit,
                        Used = "12.3400",
                        Limit = "100.00",
                        RemainingPercent = 87,
                        ResetsAt = 1_800_000_000,
                    },
                },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

        Assert.IsTrue(presentation.HasMonthlySpend);
        Assert.AreEqual(expected + " · Resets Jan 15, 2027 08:00 UTC", presentation.MonthlySpendText);
        StringAssert.Contains(presentation.SlashStatusText, expected);
        StringAssert.Contains(presentation.AutomationHelpText, expected);
    }

    [TestMethod]
    public void Update_UnlimitedMonthlySpendOmitsCompatibilityRemainingPercent()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new()
                {
                    LimitId = "azure",
                    IndividualLimit = new IndividualRateLimitInfo
                    {
                        Unit = "usd",
                        Used = "12.34",
                        Limit = "unlimited",
                        RemainingPercent = 100,
                    },
                },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

        Assert.AreEqual("Monthly spend: $12.34 of unlimited", presentation.MonthlySpendText);
        Assert.IsFalse(presentation.MonthlySpendText.Contains("% remaining", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Update_RejectsEmptySpendDecimalAndExpandsScientificNotationExactly()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new()
                {
                    IndividualLimit = new IndividualRateLimitInfo
                    {
                        Unit = "usd",
                        Used = ".",
                        Limit = "1e2",
                    },
                },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

        Assert.IsTrue(presentation.HasMonthlySpend);
        Assert.AreEqual("Monthly spend: Limit $100", presentation.MonthlySpendText);
        Assert.IsFalse(presentation.MonthlySpendText.Contains("$.", StringComparison.Ordinal));

        foreach ((string value, string expected) in new[]
        {
            ("0.5e1", "5"),
            ("0.05e1", "0.5"),
            ("0e5", "0"),
        })
        {
            presentation.Update(new RateLimitsResult
            {
                RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
                {
                    ["azure"] = new() { IndividualLimit = new IndividualRateLimitInfo { Unit = "usd", Limit = value } },
                },
            }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

            Assert.AreEqual($"Monthly spend: Limit ${expected}", presentation.MonthlySpendText);
        }

        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["azure"] = new()
                {
                    IndividualLimit = new IndividualRateLimitInfo { Unit = "usd", Used = ".", Limit = "." },
                },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

        Assert.IsFalse(presentation.HasMonthlySpend);
    }

    [TestMethod]
    public void Update_UnavailableProviderDoesNotFallBackToChatGptUsage()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            UsageUnavailable = true,
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["codex"] = new() { Primary = new() { UsedPercent = 5 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "bedrock", "Bedrock");

        Assert.IsFalse(presentation.HasData);
        Assert.AreEqual("Usage is unavailable for Bedrock.", presentation.StatusText);
        Assert.IsFalse(presentation.SlashStatusText.Contains("95% remaining", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Update_SelectsTheActiveProviderAndIncludesItInRedactedStatusCopy()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["codex"] = new() { LimitId = "codex", Primary = new() { UsedPercent = 10 } },
                ["azure"] = new() { LimitId = "azure", Primary = new() { UsedPercent = 35 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure <b>OpenAI</b>");

        Assert.IsTrue(presentation.HasProvider);
        Assert.AreEqual("Azure OpenAI", presentation.ProviderText);
        Assert.AreEqual("65% remaining", presentation.ToolbarText);
        StringAssert.Contains(presentation.StatusText, "Azure OpenAI");
        StringAssert.Contains(presentation.SlashStatusText, "Provider: Azure OpenAI");
        StringAssert.Contains(presentation.AutomationHelpText, "Azure OpenAI");
        Assert.IsFalse(presentation.SlashStatusText.Contains("<b>", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void Update_CodexProviderFallsBackToTopLevelLimitsWhenMapDoesNotContainCodex()
    {
        var presentation = new UsagePresentation();
        presentation.Update(Result(new RateLimitInfo { Primary = new() { UsedPercent = 25 } }),
            DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "codex", "Codex");

        Assert.AreEqual("75% remaining", presentation.ToolbarText);
    }

    [TestMethod]
    public void Update_UnknownActiveProviderDoesNotShowAnotherProvidersLimits()
    {
        var presentation = new UsagePresentation();
        presentation.Update(new RateLimitsResult
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitInfo>
            {
                ["codex"] = new() { LimitId = "codex", Primary = new() { UsedPercent = 10 } },
            },
        }, DateTimeOffset.UnixEpoch, new SafeMarkdownService(), "azure", "Azure");

        Assert.IsFalse(presentation.HasData);
        Assert.AreEqual("Usage", presentation.ToolbarText);
        Assert.AreEqual("Usage data is unavailable for Azure.", presentation.StatusText);
        StringAssert.Contains(presentation.SlashStatusText, "Usage data is unavailable.");
        Assert.IsFalse(presentation.SlashStatusText.Contains("90% remaining", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(0, "0 ms")]
    [DataRow(999, "999 ms")]
    [DataRow(1000, "1 s")]
    [DataRow(1250, "1.25 s")]
    public void FormatMcpStartupDuration_UsesCompactInvariantUnits(long durationMs, string expected)
    {
        Assert.AreEqual(expected, ChatViewModel.FormatMcpStartupDuration(durationMs));
    }

    [TestMethod]
    public void FormatMcpServerStatus_IncludesReportedStartupDuration()
    {
        string status = ChatViewModel.FormatMcpServerStatus(new McpServerStatusInfo
        {
            Name = "docs",
            AuthStatus = "unknown",
            StartupDurationMs = 1_250,
        });

        StringAssert.Contains(status, "startup 1.25 s");
    }

    [TestMethod]
    public async Task ExternalLinkOpener_UsesOnlyApprovedFixedDestinations()
    {
        var starts = new List<ProcessStartInfo>();
        var opener = new ExternalLinkOpener(starts.Add);

        await opener.OpenAsync(ExternalLinkTarget.UsageDashboard, CancellationToken.None);
        await opener.OpenAsync(ExternalLinkTarget.UsageHelp, CancellationToken.None);

        Assert.AreEqual(2, starts.Count);
        Assert.IsTrue(starts.All(value => value.UseShellExecute));
        Assert.IsTrue(starts.All(value => ExternalLinkOpener.IsAllowed(new Uri(value.FileName))));
        Assert.IsFalse(ExternalLinkOpener.IsAllowed(new Uri("http://chatgpt.com/codex/settings/usage")));
        Assert.IsFalse(ExternalLinkOpener.IsAllowed(new Uri("https://chatgpt.com/codex/settings/usage?next=bad")));
        Assert.IsFalse(ExternalLinkOpener.IsAllowed(new Uri("https://chatgpt.com/codex/settings/usage/extra")));
    }

    [TestMethod]
    public async Task ExternalLinkOpener_UsesOnlyAbsoluteHttpsActionUris()
    {
        var starts = new List<ProcessStartInfo>();
        var opener = new ExternalLinkOpener(starts.Add);

        await opener.OpenSecureUriAsync("https://security.example.test/setup?source=codex", CancellationToken.None);

        Assert.AreEqual(1, starts.Count);
        Assert.IsTrue(starts[0].UseShellExecute);
        Assert.AreEqual("https://security.example.test/setup?source=codex", starts[0].FileName);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => opener.OpenSecureUriAsync("http://security.example.test/setup", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => opener.OpenSecureUriAsync("https://user:secret@security.example.test/setup", CancellationToken.None));
        Assert.IsFalse(ExternalLinkOpener.IsSecureHttpsUri(new Uri("http://security.example.test/setup")));
        Assert.IsFalse(ExternalLinkOpener.IsSecureHttpsUri(new Uri("https://user:secret@security.example.test/setup")));
    }

    [TestMethod]
    public void ChatToolWindowXaml_UsagePopup_HasKeyboardAutomationAndThemeContracts()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream);
        XDocument document = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement popup = document.Descendants(presentation + "Popup")
            .Single(value => value.Attribute("IsOpen")?.Value == "{Binding IsUsageOpen, Mode=TwoWay}");
        XElement host = popup.Parent ?? throw new AssertFailedException("Usage popup must have a host element.");
        XElement border = popup.Descendants(presentation + "Border").First();
        Assert.AreEqual("True", popup.Attribute("Focusable")?.Value);
        Assert.AreEqual("True", border.Attribute("FocusManager.IsFocusScope")?.Value);
        Assert.AreEqual("{Binding ElementName=UsageCloseButton}", border.Attribute("FocusManager.FocusedElement")?.Value);
        Assert.AreEqual("Cycle", border.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.IsNotNull(border.Attribute("AutomationProperties.Name"));
        Assert.IsTrue(host.Elements(presentation + "Grid.InputBindings")
            .Descendants(presentation + "KeyBinding")
            .Any(value => value.Attribute("Key")?.Value == "Escape"
                && value.Attribute("Command")?.Value == "{Binding CloseUsageCommand}"));
        Assert.IsTrue(border.Descendants(presentation + "KeyBinding")
            .Any(value => value.Attribute("Key")?.Value == "Escape"
                && value.Attribute("Command")?.Value == "{Binding CloseUsageCommand}"));
        StringAssert.Contains(border.Attribute("Background")?.Value, "EnvironmentColors.ToolWindowBackgroundBrushKey");
        CollectionAssert.AreEquivalent(
            UsageCommands,
            border.Descendants(presentation + "Button")
                .Select(value => value.Attribute("Command")?.Value)
                .Where(value => value is not null)
                .Cast<string>()
                .ToArray());
        Assert.IsTrue(border.Descendants(presentation + "TextBlock")
            .Any(value => value.Attribute("Text")?.Value == "{Binding Usage.ProviderText}"
                && value.Attribute("Visibility")?.Value == "{Binding Usage.HasProvider, Converter={StaticResource BoolToVis}}"
                && value.Attribute("AutomationProperties.Name")?.Value == "{Binding Usage.ProviderText}"));
        Assert.IsTrue(border.Descendants(presentation + "TextBlock")
            .Any(value => value.Attribute("Text")?.Value == "{Binding Usage.MonthlySpendText}"
                && value.Attribute("Visibility")?.Value == "{Binding Usage.HasMonthlySpend, Converter={StaticResource BoolToVis}}"));
    }

    [TestMethod]
    public void ChatToolWindowXaml_ReasoningSummaryHasItsOwnDistinctSelector()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream);
        XDocument document = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement summary = document.Descendants(presentation + "ComboBox")
            .Single(value => value.Attribute("AutomationProperties.Name")?.Value == "Reasoning summary");
        XElement effort = document.Descendants(presentation + "ComboBox")
            .Single(value => value.Attribute("AutomationProperties.Name")?.Value == "Reasoning effort");
        Assert.AreEqual("{Binding ReasoningSummaryModes}", summary.Attribute("ItemsSource")?.Value);
        Assert.AreEqual("{Binding SelectedReasoningSummaryId, Mode=TwoWay}", summary.Attribute("SelectedValue")?.Value);
        Assert.AreEqual("{Binding IsReasoningSummaryAvailable, Converter={StaticResource BoolToVis}}", summary.Attribute("Visibility")?.Value);
        Assert.AreEqual("{Binding IsReasoningSummaryEditable}", summary.Attribute("IsEnabled")?.Value);
        Assert.AreNotEqual(effort.Attribute("SelectedValue")?.Value, summary.Attribute("SelectedValue")?.Value);
        Assert.AreEqual("{Binding SelectedReasoningEffortId, Mode=TwoWay}", effort.Attribute("SelectedValue")?.Value);
    }

    [TestMethod]
    public void ChatToolWindowXaml_HistoryPanelIsInTreeAndCanBeDismissed()
    {
        const string resourceName = "Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml";
        using Stream? stream = typeof(ChatViewModel).Assembly.GetManifestResourceStream(resourceName);
        Assert.IsNotNull(stream);
        XDocument document = XDocument.Load(stream);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        XElement historyPanel = document.Descendants(presentation + "Grid")
            .Single(value => value.Attribute("Visibility")?.Value == "{Binding IsHistoryOpen, Converter={StaticResource BoolToVis}}");
        Assert.AreEqual("1", historyPanel.Attribute("Grid.Row")?.Value);
        Assert.IsNull(historyPanel.Ancestors(presentation + "Popup").FirstOrDefault(),
            "Conversation history must remain in the Visual Studio tool-window tree.");
        XElement[] hostRows = historyPanel.Parent!
            .Element(presentation + "Grid.RowDefinitions")!
            .Elements(presentation + "RowDefinition")
            .ToArray();
        Assert.AreEqual("*", hostRows[1].Attribute("Height")?.Value);

        XElement scopePicker = historyPanel.Descendants(presentation + "ComboBox")
            .Single(value => value.Attribute("AutomationProperties.Name")?.Value == "{Binding ThreadListScopeAutomationName}");
        Assert.AreEqual("{Binding ThreadListScopes}", scopePicker.Attribute("ItemsSource")?.Value);
        Assert.AreEqual("DisplayText", scopePicker.Attribute("DisplayMemberPath")?.Value);
        Assert.AreEqual("Id", scopePicker.Attribute("SelectedValuePath")?.Value);
        AssertHistorySelectorBindsWhenVisibleAndPopulated(
            scopePicker, "{Binding SelectedThreadListScopeId, Mode=TwoWay}", presentation);
        Assert.IsNull(scopePicker.Attribute("SelectedItem"),
            "The selector writes the stable scope id back to the view model instead of deserializing an option object.");
        Assert.AreEqual("{Binding ThreadListScopeToolTipText}", scopePicker.Attribute("ToolTip")?.Value);
        Assert.AreEqual("{Binding ThreadListScopeAutomationName}", scopePicker.Attribute("AutomationProperties.Name")?.Value);
        Assert.AreEqual("{Binding ThreadListScopeHelpText}", scopePicker.Attribute("AutomationProperties.HelpText")?.Value);

        XElement sectionPicker = historyPanel.Descendants(presentation + "ComboBox")
            .Single(value => value.Attribute("AutomationProperties.Name")?.Value == "{Binding ThreadSectionsAutomationName}");
        Assert.AreEqual("{Binding ThreadSections}", sectionPicker.Attribute("ItemsSource")?.Value);
        Assert.AreEqual("Name", sectionPicker.Attribute("DisplayMemberPath")?.Value);
        Assert.AreEqual("Id", sectionPicker.Attribute("SelectedValuePath")?.Value);
        AssertHistorySelectorBindsWhenVisibleAndPopulated(
            sectionPicker, "{Binding SelectedThreadSectionId, Mode=TwoWay}", presentation);

        XElement mutationConfirmation = historyPanel.Descendants(presentation + "Border")
            .Single(value => value.Attribute("Visibility")?.Value == "{Binding IsThreadMutationConfirmationOpen, Converter={StaticResource BoolToVis}}");
        Assert.AreEqual("1", mutationConfirmation.Attribute("Grid.Row")?.Value);
        Assert.AreEqual("{Binding ElementName=CancelThreadMutationButton}", mutationConfirmation.Attribute("FocusManager.FocusedElement")?.Value);
        Assert.IsNull(mutationConfirmation.Ancestors(presentation + "ScrollViewer").FirstOrDefault(),
            "An open destructive confirmation must stay visible while the history header is scrolled.");
        Assert.IsNull(mutationConfirmation.Ancestors(presentation + "Expander").FirstOrDefault(),
            "An open destructive confirmation must not depend on the details expander being open.");
        XElement cancelMutationButton = mutationConfirmation.Descendants(presentation + "Button")
            .Single(value => value.Attribute("Command")?.Value == "{Binding CancelThreadMutationCommand}");
        Assert.AreEqual("True", cancelMutationButton.Attribute("IsCancel")?.Value);

        XElement closeButton = historyPanel.Descendants(presentation + "Button")
            .Single(value => value.Attribute("Command")?.Value == "{Binding CloseHistoryCommand}");
        Assert.AreEqual("{Binding HistoryCloseButtonText}", closeButton.Attribute("AutomationProperties.Name")?.Value);
        Assert.AreNotEqual(
            closeButton.Attribute("Command")?.Value,
            historyPanel.Descendants(presentation + "Button")
                .Single(value => value.Attribute("Command")?.Value == "{Binding ResetHistoryViewCommand}")
                .Attribute("Command")?.Value,
            "Reset and Close must remain separate actions.");
        Assert.IsTrue(historyPanel.Descendants(presentation + "KeyBinding")
            .Any(value => value.Attribute("Key")?.Value == "Escape"
                && value.Attribute("Command")?.Value == "{Binding CloseHistoryCommand}"));
    }

    private static RateLimitsResult Result(RateLimitInfo rateLimit)
        => new() { RateLimits = rateLimit };

    private static void AssertHistorySelectorBindsWhenVisibleAndPopulated(
        XElement selector, string expectedBinding, XNamespace presentation)
    {
        Assert.IsNull(selector.Attribute("SelectedValue"),
            "The SelectedValue binding must stay inactive while its history control is hidden or empty.");
        XElement style = selector.Element(presentation + "ComboBox.Style")?
            .Element(presentation + "Style")
            ?? throw new AssertFailedException("The history selector must define a style.");
        XElement trigger = style.Element(presentation + "Style.Triggers")?
            .Elements(presentation + "MultiTrigger")
            .Single()
            ?? throw new AssertFailedException("The history selector must use one readiness trigger.");
        var conditions = trigger.Elements(presentation + "MultiTrigger.Conditions")
            .Elements(presentation + "Condition")
            .Select(condition => (Property: condition.Attribute("Property")?.Value, Value: condition.Attribute("Value")?.Value))
            .ToArray();
        CollectionAssert.AreEquivalent(
            new[] { (Property: "IsVisible", Value: "True"), (Property: "HasItems", Value: "True") },
            conditions);

        XElement selectedValueSetter = trigger.Elements(presentation + "Setter")
            .Single(setter => setter.Attribute("Property")?.Value == "SelectedValue");
        Assert.AreEqual(expectedBinding, selectedValueSetter.Attribute("Value")?.Value);
    }
}
