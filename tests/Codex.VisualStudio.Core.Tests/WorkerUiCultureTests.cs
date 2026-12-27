using System.Globalization;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
[DoNotParallelize]
public sealed class WorkerUiCultureTests
{
    [TestMethod]
    public void ConfigureAppliesUiCultureWithoutChangingFormattingCulture()
    {
        CultureInfo originalCurrentCulture = CultureInfo.CurrentCulture;
        CultureInfo originalCurrentUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo? originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        CultureInfo? originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;

        try
        {
            WorkerUiCulture.Configure("ja-JP");

            Assert.AreEqual(originalCurrentCulture.Name, CultureInfo.CurrentCulture.Name);
            Assert.AreEqual("ja-JP", CultureInfo.CurrentUICulture.Name);
            Assert.AreEqual(originalDefaultCulture?.Name, CultureInfo.DefaultThreadCurrentCulture?.Name);
            Assert.AreEqual("ja-JP", CultureInfo.DefaultThreadCurrentUICulture?.Name);
            Assert.AreEqual("選択したモデルのFlexサービスは現在利用できません。再試行は開始されていません。", LocalizedStrings.Get("Diagnostics.TurnError.FlexUnavailable"));
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
            CultureInfo.CurrentCulture = originalCurrentCulture;
            CultureInfo.CurrentUICulture = originalCurrentUiCulture;
        }
    }

    [TestMethod]
    public void ApprovalUnconfirmedStatusUsesTheUiCulture()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.AreEqual("Unconfirmed by the app-server", LocalizedStrings.Get("Approval.UnconfirmedByAppServer"));
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            Assert.AreEqual("app-server による確認待ち", LocalizedStrings.Get("Approval.UnconfirmedByAppServer"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [TestMethod]
    public void ConfigureIgnoresMissingOrInvalidCultureNames()
    {
        CultureInfo originalCurrentUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            WorkerUiCulture.Configure(null);
            WorkerUiCulture.Configure("invalid-culture-name");

            Assert.AreSame(originalCurrentUiCulture, CultureInfo.CurrentUICulture);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCurrentUiCulture;
        }
    }
}
