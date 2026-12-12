using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    [TestMethod]
    public async Task ManagedPolicyPanelIsAvailableForRemoteSessionsWithoutLocalSandboxControls()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false);

        Assert.IsFalse(vm.ShowRemoteManagedPolicyPanel);
        MethodInfo setProfile = typeof(ChatViewModel).GetMethod("SetConnectedProfileName", BindingFlags.NonPublic | BindingFlags.Instance)!;
        setProfile.Invoke(vm, ["Remote Linux"]);
        await bridge.PublishStateAsync(new WorkerStatus { State = WorkerConnectionState.Ready });

        Assert.IsTrue(vm.ShowRemoteManagedPolicyPanel);
        Assert.IsFalse(vm.ShowWindowsSandboxPanel, "Remote diagnostics must not expose local Windows sandbox controls.");

        setProfile.Invoke(vm, [null]);
        Assert.IsFalse(vm.ShowRemoteManagedPolicyPanel);
        Assert.IsTrue(vm.ShowWindowsSandboxPanel);
    }
}