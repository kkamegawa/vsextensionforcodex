using System.Reflection;
using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task NativeVerificationNoticeIsInformationalAndCannotFollowAnOwnerChange()
    {
        var bridge = new FakeWorkerBridge();
        var settings = new MemorySettingsStore(new ExtensionSettings());
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: settings);
        await bridge.PublishStateAsync(ReadyOwnerStatus(1, "first-owner"));
        var thread = new ThreadSummary { Id = "verification-thread" };
        vm.SelectedThread = thread;
        MarkSelectedThreadJoinedForFixture(vm);

        // Even unexpected fields on the worker boundary must never become part of the UI contract.
        UnsupportedInteractionNotice notice = JsonSerializer.Deserialize<UnsupportedInteractionNotice>(
            JsonSerializer.Serialize(new
            {
                Kind = UnsupportedInteractionKind.UserVerification,
                Message = "Native user verification is not supported by this client.",
                ThreadId = thread.Id,
                Challenge = "fake-secret-challenge",
                Proof = "fake-secret-proof",
            }))!;
        var original = Notification(notice, vm.Status);
        MethodInfo receive = typeof(ChatViewModel).GetMethod(
            "OnUnsupportedInteractionReceivedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)receive.Invoke(vm, [original])!;

        InteractionCardViewModel card = vm.PendingInteractions.Single();
        Assert.AreEqual("Identity verification unavailable", card.Kind);
        Assert.AreEqual(notice.Message, card.Message);
        Assert.IsTrue(card.CanDismiss);
        Assert.IsFalse(card.IsApproval || card.IsPermission || card.IsQuestion || card.IsElicitation);
        AssertRedacted();

        await bridge.PublishStateAsync(ReadyOwnerStatus(2, "second-owner"));
        vm.SelectedThread = new ThreadSummary { Id = thread.Id };
        MarkSelectedThreadJoinedForFixture(vm);
        await (Task)receive.Invoke(vm, [original])!;
        Assert.AreEqual(0, vm.PendingInteractions.Count);
        AssertRedacted();

        void AssertRedacted()
        {
            string output = JsonSerializer.Serialize(new
            {
                notice,
                Cards = vm.PendingInteractions.Select(item => new { item.Kind, item.Message, item.RequestId }),
                Transcript = vm.Items.Select(item => item.Text),
                settings.Settings,
            });
            Assert.IsFalse(output.Contains("fake-secret-challenge", StringComparison.Ordinal));
            Assert.IsFalse(output.Contains("fake-secret-proof", StringComparison.Ordinal));
        }
    }
}
