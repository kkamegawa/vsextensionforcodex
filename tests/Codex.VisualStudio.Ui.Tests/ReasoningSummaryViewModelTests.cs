using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ChatViewModel_ReasoningSummarySelectorIsReenabledWhenSaveCompletes()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            CodexVersion = SupportedCodexVersions.Tier174,
        });

        Assert.IsTrue(vm.IsReasoningSummaryEditable);
        vm.SelectedReasoningSummaryId = "detailed";

        await WaitForAsync(() => vm.ReasoningSummaryStatusText == LocalizedStrings.Get("ReasoningSummary.Status.SaveFailed"));

        Assert.AreEqual("auto", vm.SelectedReasoningSummaryId,
            "A failed save restores the last server-confirmed mode.");
        Assert.IsTrue(vm.IsReasoningSummaryEditable,
            "The selector must be re-enabled after the save operation finishes.");
    }
}