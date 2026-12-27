using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

using System.Reflection;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private static readonly string[] EligibleSearchWorkingDirectories = [@"C:\workspace"];
    private static readonly string[] SearchPageRowsWithPartial = ["first-page-final", "second-page-partial"];
    private static readonly string[] SearchPageRowsAfterFinal = ["first-page-final", "second-page-final"];
    private static readonly string[] SearchPageRowsAfterSecondPageFailure = ["first-page-final"];
    private static readonly Func<string, CancellationToken, Task<bool>> ConfirmDeletePromptForTests = static (_, _) => Task.FromResult(true);

    private static ChatViewModel CreateChatViewModelForDeleteTests(
        FakeWorkerBridge bridge,
        Func<string, CancellationToken, Task<bool>>? deleteConfirmationPrompt = null,
        ExtensionSettings? extensionSettings = null)
        => new(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(extensionSettings ?? new ExtensionSettings()),
            deleteThreadConfirmationPrompt: deleteConfirmationPrompt ?? ConfirmDeletePromptForTests);

    [TestMethod]
    public async Task HistoryArchiveView_ArchivesAndUnarchivesTheSelectedConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-archive", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-archive", Preview = "Archive target" };

        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.AreEqual(1, bridge.ArchiveThreadCallCount);
        Assert.AreEqual("thread-archive", bridge.LastThreadMutationRequest?.ThreadId);
        Assert.IsFalse(bridge.LastThreadMutationRequest?.UserConfirmed ?? true);

        vm.ShowArchivedThreads = true;
        vm.SelectedThread!.Archived = true;
        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.AreEqual(1, bridge.UnarchiveThreadCallCount);
        Assert.IsTrue(bridge.LastListThreadsRequest?.Archived ?? false);
    }

    [TestMethod]
    public async Task ThreadArchiveActionTextTracksSelectedConversationArchiveState()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-archive-label", 1, 1));

        vm.SelectedThread = new ThreadSummary { Id = "active-thread", Archived = false };
        string archiveText = vm.ThreadArchiveActionText;
        vm.SelectedThread = new ThreadSummary { Id = "archived-thread", Archived = true };

        Assert.AreNotEqual(archiveText, vm.ThreadArchiveActionText,
            "Changing the selected conversation must notify bindings when the archive action changes.");
        Assert.IsTrue(vm.ThreadArchiveActionText.Contains("Unarchive", StringComparison.Ordinal)
            || vm.ThreadArchiveActionText.Contains("アーカイブ解除", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SelectedThreadRow_RefreshesSameIdArchiveStateWithoutReplacingConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-archive-refresh", 1, 1));

        var selected = new ThreadSummary { Id = "thread-archive-refresh", Archived = false };
        vm.Threads.Add(selected);
        vm.SelectedThread = selected;
        string archiveText = vm.ThreadArchiveActionText;

        var refreshed = new ThreadSummary { Id = selected.Id, Archived = true };
        vm.Threads.Clear();
        vm.Threads.Add(refreshed);
        vm.SelectedThreadRow = vm.ThreadRows.Single();

        Assert.AreSame(selected, vm.SelectedThread,
            "Refreshing an already-selected row must not reset the open transcript or join state.");
        Assert.IsTrue(vm.SelectedThread!.Archived);
        Assert.AreNotEqual(archiveText, vm.ThreadArchiveActionText);
        Assert.IsTrue(vm.ThreadArchiveActionText.Contains("Unarchive", StringComparison.Ordinal)
            || vm.ThreadArchiveActionText.Contains("アーカイブ解除", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ArchiveAndUnarchiveFailuresRemainVisibleWithoutChangingSelection()
    {
        var bridge = new FakeWorkerBridge
        {
            ArchiveThreadHandler = (_, _) => Task.FromResult(new ThreadMutationResult { Succeeded = false, Message = "Archive rejected by server." }),
            UnarchiveThreadHandler = (_, _) => Task.FromResult(new ThreadMutationResult { Succeeded = false, Message = "Unarchive rejected by server." }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-archive-failure", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-archive-failure", Preview = "Archive failure" };

        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.AreEqual("thread-archive-failure", vm.SelectedThread?.Id);
        Assert.IsFalse(vm.ShowArchivedThreads);
        StringAssert.Contains(vm.ThreadManagementStatusText, "Archive rejected by server.");

        vm.ShowArchivedThreads = true;
        vm.SelectedThread!.Archived = true;
        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.AreEqual("thread-archive-failure", vm.SelectedThread?.Id);
        Assert.IsTrue(vm.ShowArchivedThreads);
        StringAssert.Contains(vm.ThreadManagementStatusText, "Unarchive rejected by server.");
        Assert.AreEqual(1, bridge.ArchiveThreadCallCount);
        Assert.AreEqual(1, bridge.UnarchiveThreadCallCount);
    }

    [TestMethod]
    public async Task MutationRemoteErrorsUseKnownRejectionsAsDefiniteFailures()
    {
        foreach ((int errorCode, bool expectedUnknown) in new[]
        {
            (WorkerErrorCodes.PreDispatchRejected, false),
            (WorkerErrorCodes.ConnectionOperationRejected, false),
            (WorkerErrorCodes.UpstreamOperationFailed, true),
            (-32055, true),
        })
        {
            var bridge = new FakeWorkerBridge
            {
                ArchiveThreadHandler = (_, _) => Task.FromException<ThreadMutationResult>(
                    new StreamJsonRpc.RemoteInvocationException("App server returned a mutation error.", errorCode, errorData: null)),
            };
            using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            await bridge.PublishStateAsync(OwnerStatus($"history-mutation-error-{errorCode}", 1, 1));
            vm.SelectedThread = new ThreadSummary { Id = "thread-mutation-error" };

            await RunCommandAsync(vm.ArchiveThreadCommand);

            bool reportedUnknown = vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
                || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal);
            Assert.AreEqual(expectedUnknown, reportedUnknown, $"Unexpected classification for Worker error code {errorCode}.");
            if (!expectedUnknown)
            {
                StringAssert.Contains(vm.ThreadManagementStatusText, "App server returned a mutation error.");
            }
        }
    }

    [TestMethod]
    public async Task ExplicitUnknownMutationResultRemainsOutcomeUnknown()
    {
        var bridge = new FakeWorkerBridge
        {
            ArchiveThreadHandler = (_, _) => Task.FromResult(new ThreadMutationResult
            {
                Succeeded = false,
                OutcomeUnknown = true,
                Message = "The server connection was lost while archiving.",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-mutation-unknown", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-mutation-unknown" };

        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExplicitUnknownUnarchiveMutationResultRemainsOutcomeUnknown()
    {
        var bridge = new FakeWorkerBridge
        {
            UnarchiveThreadHandler = (_, _) => Task.FromResult(new ThreadMutationResult
            {
                Succeeded = false,
                OutcomeUnknown = true,
                Message = "The server connection was lost while unarchiving.",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-unarchive-unknown", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-unarchive-unknown", Archived = true };

        await RunCommandAsync(vm.ArchiveThreadCommand);

        Assert.AreEqual(1, bridge.UnarchiveThreadCallCount);
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RevertMutationUsesKnownRejectionsAsDefiniteFailures()
    {
        foreach ((int errorCode, bool expectedUnknown) in new[]
        {
            (WorkerErrorCodes.PreDispatchRejected, false),
            (WorkerErrorCodes.ConnectionOperationRejected, false),
            (WorkerErrorCodes.UpstreamOperationFailed, true),
            (-32055, true),
        })
        {
            var bridge = new FakeWorkerBridge
            {
                RevertThreadHandler = (_, _) => Task.FromException<ThreadMutationResult>(
                    new StreamJsonRpc.RemoteInvocationException("App server returned a revert error.", errorCode, errorData: null)),
            };
            using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
            await bridge.PublishStateAsync(OwnerStatus($"history-revert-error-{errorCode}", 1, 1));
            vm.SelectedThread = new ThreadSummary { Id = "thread-revert-error" };
            await WaitUntilAsync(() => bridge.ReadThreadCallCount > 0 && !IsHistoryLoading(vm));
            typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))!
                .GetSetMethod(nonPublic: true)!.Invoke(vm, [true]);
            vm.ThreadTurns.Add(new ThreadTurnOptionViewModel("turn-before", "Turn before · completed"));
            vm.SelectedRevertTurnId = "turn-before";
            int historyReadsBeforeMutation = bridge.ReadThreadCallCount;

            await RunCommandAsync(vm.RevertThreadCommand);
            await RunCommandAsync(vm.ConfirmThreadMutationCommand);

            bool reportedUnknown = vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
                || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal);
            Assert.AreEqual(expectedUnknown, reportedUnknown, $"Unexpected classification for Worker error code {errorCode}.");
            Assert.AreEqual(
                historyReadsBeforeMutation + (expectedUnknown ? 1 : 0),
                bridge.ReadThreadCallCount,
                "An unknown revert outcome must reload the selected transcript before it is displayed as current.");
            if (!expectedUnknown)
            {
                StringAssert.Contains(vm.ThreadManagementStatusText, "App server returned a revert error.");
            }
            else
            {
                Assert.IsFalse(vm.ThreadManagementStatusText.Contains("App server returned a revert error.", StringComparison.Ordinal),
                    "Unknown outcomes must use the fixed status instead of displaying an untrusted remote exception message.");
            }
        }
    }

    [TestMethod]
    public async Task ThreadMutationFailureMessageIsSanitizedAndBounded()
    {
        string sanitizedMessage = await RunRemoteRevertFailureAsync($"<script>unsafe</script>\u001b[31m{new string('x', 900)}\u0000");
        Assert.IsFalse(sanitizedMessage.Contains("<script>", StringComparison.Ordinal));
        Assert.IsFalse(sanitizedMessage.Contains('\u001b'));
        Assert.IsFalse(sanitizedMessage.Contains('\u0000'));
        Assert.IsTrue(sanitizedMessage.Length <= 512);

        string outputBoundaryMessage = await RunRemoteRevertFailureAsync($"{new string('x', 510)}\U0001F680{new string('y', 900)}");
        Assert.IsFalse(ContainsUnpairedSurrogate(outputBoundaryMessage));
        Assert.IsTrue(outputBoundaryMessage.Length <= 512);

        string inputBoundaryMessage = await RunRemoteRevertFailureAsync($"{new string(' ', 4095)}\U0001F680after-input-limit");
        Assert.IsFalse(ContainsUnpairedSurrogate(inputBoundaryMessage));
        Assert.IsTrue(inputBoundaryMessage.Contains("could not be completed", StringComparison.Ordinal)
            || inputBoundaryMessage.Contains("完了できませんでした", StringComparison.Ordinal),
            $"A message sanitized to empty must use the localized fallback. Actual: '{inputBoundaryMessage}'.");
    }

    private static async Task<string> RunRemoteRevertFailureAsync(string remoteMessage)
    {
        var bridge = new FakeWorkerBridge
        {
            RevertThreadHandler = (_, _) => Task.FromException<ThreadMutationResult>(
                new StreamJsonRpc.RemoteInvocationException(remoteMessage, WorkerErrorCodes.PreDispatchRejected, errorData: null)),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-revert-sanitized-error", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-revert-sanitized-error" };
        await WaitUntilAsync(() => bridge.ReadThreadCallCount > 0 && !IsHistoryLoading(vm));
        typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))!
            .GetSetMethod(nonPublic: true)!.Invoke(vm, [true]);
        vm.ThreadTurns.Add(new ThreadTurnOptionViewModel("turn-before", "Turn before · completed"));
        vm.SelectedRevertTurnId = "turn-before";

        await RunCommandAsync(vm.RevertThreadCommand);
        await RunCommandAsync(vm.ConfirmThreadMutationCommand);
        return vm.ThreadManagementStatusText;
    }

    private static bool ContainsUnpairedSurrogate(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                {
                    return true;
                }

                index++;
            }
            else if (char.IsLowSurrogate(value[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHistoryLoading(ChatViewModel viewModel)
        => (bool)typeof(ChatViewModel).GetField("isHistoryLoading", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewModel)!;

    [TestMethod]
    public async Task ExplicitUnknownRevertMutationResultRemainsOutcomeUnknown()
    {
        var bridge = new FakeWorkerBridge
        {
            RevertThreadHandler = (_, _) => Task.FromResult(new ThreadMutationResult
            {
                Succeeded = false,
                OutcomeUnknown = true,
                Message = "The server connection was lost while reverting.",
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-revert-unknown", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-revert-unknown" };
        typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))!
            .GetSetMethod(nonPublic: true)!.Invoke(vm, [true]);
        vm.ThreadTurns.Add(new ThreadTurnOptionViewModel("turn-before", "Turn before · completed"));
        vm.SelectedRevertTurnId = "turn-before";

        await RunCommandAsync(vm.RevertThreadCommand);
        await RunCommandAsync(vm.ConfirmThreadMutationCommand);

        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DeleteMutationUsesKnownRejectionsAsDefiniteFailures()
    {
        foreach ((int errorCode, bool expectedUnknown) in new[]
        {
            (WorkerErrorCodes.PreDispatchRejected, false),
            (WorkerErrorCodes.ConnectionOperationRejected, false),
            (WorkerErrorCodes.UpstreamOperationFailed, true),
            (-32055, true),
        })
        {
            var bridge = new FakeWorkerBridge
            {
                DeleteThreadHandler = (_, _) => Task.FromException<ThreadMutationResult>(
                    new StreamJsonRpc.RemoteInvocationException("Remote mutation error.", errorCode, errorData: null)),
            };
            using var vm = CreateChatViewModelForDeleteTests(bridge);
            await bridge.PublishStateAsync(OwnerStatus($"history-delete-error-{errorCode}", 1, 1));
            vm.SelectedThread = new ThreadSummary { Id = "thread-delete-error", Preview = "Delete error" };
            await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

            await RunCommandAsync(vm.DeleteThreadCommand);

            bool reportedUnknown = vm.ThreadManagementStatusText.Contains("outcome is unknown", StringComparison.Ordinal)
                || vm.ThreadManagementStatusText.Contains("結果を確認できません", StringComparison.Ordinal);
            Assert.AreEqual(expectedUnknown, reportedUnknown, $"Unexpected classification for Worker error code {errorCode}.");
        }
    }

    [TestMethod]
    public async Task DeleteConfirmationUsesModalPromptAndCancelSendsNoMutation()
    {
        var bridge = new FakeWorkerBridge();
        int promptCount = 0;
        string? promptMessage = null;
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            (message, _) =>
            {
                promptCount++;
                promptMessage = message;
                return Task.FromResult(false);
            });
        await bridge.PublishStateAsync(OwnerStatus("history-delete-prompt-cancel", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-prompt", Preview = "Prompt target" };
        vm.IsHistoryDetailsExpanded = true;
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        await RunCommandAsync(vm.DeleteThreadCommand);

        Assert.AreEqual(1, promptCount);
        StringAssert.Contains(promptMessage!, "Prompt target");
        Assert.IsTrue(promptMessage!.Contains("cannot be undone", StringComparison.Ordinal)
            || promptMessage.Contains("取り消せません", StringComparison.Ordinal));
        Assert.IsTrue(promptMessage.Contains("Local file changes are preserved", StringComparison.Ordinal)
            || promptMessage.Contains("ローカルファイルの変更は保持されます", StringComparison.Ordinal));
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen,
            "Delete confirmation is owned by the Visual Studio modal prompt, not the in-panel confirmation row.");
        Assert.IsTrue(vm.IsHistoryDetailsExpanded,
            "Canceling the modal prompt must leave the history details in their previous state.");
        Assert.AreEqual(0, bridge.DeleteThreadCallCount, "Cancel must not dispatch a delete request.");
    }

    [TestMethod]
    public async Task DeletePromptFailureClearsConfirmationStateAndLeavesDeleteRetryable()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            (_, _) => Task.FromException<bool>(new InvalidOperationException("Prompt service failed.")));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-prompt-failure", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-prompt-failure", Preview = "Prompt failure" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        await RunCommandAsync(vm.DeleteThreadCommand);

        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.IsTrue(vm.DeleteThreadCommand.CanExecute,
            "A failed prompt must not leave destructive commands disabled.");
        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("could not be displayed", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("表示できませんでした", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DeleteWithoutVisualStudioPromptServiceReportsThatConfirmationIsUnavailable()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-prompt-unavailable", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-prompt-unavailable", Preview = "No prompt service" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        await RunCommandAsync(vm.DeleteThreadCommand);

        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("could not be displayed", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("表示できませんでした", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DeleteConversationAllowsLinkedChildAndBlocksLinkedParent()
    {
        int childPresent = 1;
        int grandchildPresent = 1;
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (request, _) =>
            {
                IReadOnlyList<ThreadSummary> children = request.ThreadId switch
                {
                    "thread-parent" when Volatile.Read(ref childPresent) != 0 => [new ThreadSummary { Id = "thread-child", Preview = "Child conversation" }],
                    "thread-child" when Volatile.Read(ref grandchildPresent) != 0 => [new ThreadSummary { Id = "thread-grandchild" }],
                    _ => Array.Empty<ThreadSummary>(),
                };
                return Task.FromResult(new ForkThreadResult { RelatedThreads = children });
            },
        };

        bridge.DeleteThreadHandler = async (request, _) =>
        {
            if (request.ThreadId == "thread-child")
            {
                Volatile.Write(ref childPresent, 0);
                await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
                {
                    Value = new ThreadHistoryChangedEvent { ThreadId = request.ThreadId, ChangeKind = "thread/deleted" },
                    StatePartitionFingerprint = "history-delete",
                    OwnerGeneration = 1,
                    ConnectionGeneration = 1,
                });
            }

            return new ThreadMutationResult { Succeeded = true };
        };

        using var vm = CreateChatViewModelForDeleteTests(bridge);
        await bridge.PublishStateAsync(OwnerStatus("history-delete", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.IsFalse(vm.CanDeleteSelectedThread, "The selected-thread fork check must block parent deletion while children remain hidden.");
        Assert.IsTrue(
            HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText),
            "The unavailable-action explanation must identify the remaining child conversations.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-child", Preview = "Child conversation", LinkedParentThreadId = "thread-parent" };
        await WaitUntilAsync(() => HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.IsFalse(vm.CanDeleteSelectedThread, "A linked child that still has a linked child of its own must remain protected.");
        await RunCommandAsync(vm.DeleteThreadCommand);
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);

        Volatile.Write(ref grandchildPresent, 0);
        await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
        {
            Value = new ThreadHistoryChangedEvent { ThreadId = "thread-grandchild", ChangeKind = "thread/deleted" },
            StatePartitionFingerprint = "history-delete",
            OwnerGeneration = 1,
            ConnectionGeneration = 1,
        });
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.IsFalse(vm.CanDeleteSelectedThread, "Deleting a grandchild must not make its parent deletable while another child remains.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-child", Preview = "Child conversation", LinkedParentThreadId = "thread-parent" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        Assert.IsTrue(vm.CanDeleteSelectedThread, "A linked child with no linked children of its own can be deleted.");
        Assert.AreEqual("Child conversation", vm.SelectedThread?.Preview, "The selected child's preview must remain available for its named confirmation.");
        await RunCommandAsync(vm.DeleteThreadCommand);
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen,
            "Delete uses the Visual Studio modal prompt rather than the in-panel confirmation row.");
        Assert.AreEqual(1, bridge.DeleteThreadCallCount);
        Assert.AreEqual("thread-child", bridge.LastThreadMutationRequest?.ThreadId);
        Assert.IsTrue(bridge.LastThreadMutationRequest?.UserConfirmed ?? false);

        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        Assert.IsTrue(vm.CanDeleteSelectedThread, "A thread/deleted notification must remove the child's parent constraint.");
        await RunCommandAsync(vm.DeleteThreadCommand);
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.AreEqual(2, bridge.DeleteThreadCallCount);
        Assert.AreEqual("thread-parent", bridge.LastThreadMutationRequest?.ThreadId);
        Assert.IsTrue(bridge.LastThreadMutationRequest?.UserConfirmed ?? false);
    }

    [TestMethod]
    public async Task SelectedForkCheckStartsWhenTheWorkerBecomesReady()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus degraded = OwnerStatus("history-delete-ready-transition", 1, 1);
        degraded.State = WorkerConnectionState.Degraded;
        await bridge.PublishStateAsync(degraded);
        vm.SelectedThread = new ThreadSummary { Id = "thread-ready-transition" };

        Assert.IsFalse(vm.CanDeleteSelectedThread);
        Assert.AreEqual(0, bridge.ForkThreadRequests.Count,
            "Linked-fork checks must wait until the worker is ready.");

        await bridge.PublishStateAsync(OwnerStatus("history-delete-ready-transition", 1, 1));
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        Assert.AreEqual(1, bridge.ForkThreadRequests.Count,
            "A Ready state notification must start the selected conversation's pending check.");
    }

    [TestMethod]
    public async Task DeleteUnavailableTextExplainsConnectionAndSelectedForkCheckBlockers()
    {
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (_, _) => Task.FromException<ForkThreadResult>(new InvalidOperationException("test selected fork check failure")),
        };
        using var vm = CreateChatViewModelForDeleteTests(bridge);
        await bridge.PublishStateAsync(OwnerStatus("history-delete-reasons", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-reason" };
        await WaitUntilAsync(() => HasForkCheckFailureBlocker(vm.ThreadManagementDeleteUnavailableText));

        Assert.IsTrue(vm.CanDeleteSelectedThread,
            "A failed pre-check should leave the delete confirmation available to retry the safety check.");
        Assert.IsTrue(vm.ShowThreadManagementDeleteUnavailable,
            "The retry guidance must remain visible while the delete command is available.");
        Assert.IsTrue(HasForkCheckFailureBlocker(vm.ThreadManagementDeleteUnavailableText),
            $"A failed selected-thread fork check must explain how to retry. Worker state: {vm.Status.State}; reason: {vm.ThreadManagementDeleteUnavailableText}");
        await RunCommandAsync(vm.DeleteThreadCommand);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount,
            "A retry that still cannot verify linked conversations must not dispatch deletion.");
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);

        WorkerStatus degradedStatus = OwnerStatus("history-delete-reasons", 1, 1);
        degradedStatus.State = WorkerConnectionState.Degraded;
        bool deleteReasonNotified = false;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.ThreadManagementDeleteUnavailableText))
            {
                deleteReasonNotified = true;
            }
        };
        await bridge.PublishStateAsync(degradedStatus);

        Assert.IsTrue(deleteReasonNotified, "The visible delete reason must refresh when connection state changes.");
        Assert.IsTrue(
            vm.ThreadManagementDeleteUnavailableText.Contains("not ready", StringComparison.OrdinalIgnoreCase)
                || vm.ThreadManagementDeleteUnavailableText.Contains("Ready", StringComparison.Ordinal),
            "A non-ready worker state must be identified as the delete blocker.");
    }

    [TestMethod]
    public async Task AFailedForkCheckOnlyAffectsTheSelectedConversationAndCanBeRetriedAtConfirmation()
    {
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (request, _) => request.ThreadId == "thread-unverifiable"
                ? Task.FromException<ForkThreadResult>(new InvalidOperationException("test selected fork check failure"))
                : Task.FromResult(new ForkThreadResult()),
        };
        using var vm = CreateChatViewModelForDeleteTests(bridge);
        await bridge.PublishStateAsync(OwnerStatus("history-delete-isolated-check", 1, 1));

        vm.SelectedThread = new ThreadSummary { Id = "thread-unverifiable", Preview = "Unverifiable conversation" };
        await WaitUntilAsync(() => HasForkCheckFailureBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.IsTrue(vm.CanDeleteSelectedThread);
        await RunCommandAsync(vm.DeleteThreadCommand);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount,
            "The confirmation-time retry must still fail closed when the selected conversation cannot be checked.");

        vm.SelectedThread = new ThreadSummary { Id = "thread-unrelated", Preview = "Unrelated conversation" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        await WaitUntilAsync(() => bridge.ForkThreadRequests.Count == 3);

        Assert.IsTrue(vm.CanDeleteSelectedThread, "A failed check for one conversation must not disable another conversation.");
        Assert.AreEqual(3, bridge.ForkThreadRequests.Count);
        Assert.AreEqual("thread-unverifiable", bridge.ForkThreadRequests.ElementAt(0).ThreadId);
        Assert.AreEqual("thread-unverifiable", bridge.ForkThreadRequests.ElementAt(1).ThreadId);
        Assert.AreEqual("thread-unrelated", bridge.ForkThreadRequests.ElementAt(2).ThreadId);
        Assert.IsTrue(bridge.ForkThreadRequests.All(static request => request.ListLinkedForks && !request.CreateLinkedFork),
            "Safety checks must list relationships without ever creating a fork.");
    }

    [TestMethod]
    public async Task DeleteConfirmationRechecksThatTheConversationHasNoLinkedChildren()
    {
        int childPresent = 0;
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (request, _) => Task.FromResult(new ForkThreadResult
            {
                RelatedThreads = request.ThreadId == "thread-parent" && Volatile.Read(ref childPresent) != 0
                    ? [new ThreadSummary { Id = "thread-child", Preview = "Child conversation" }]
                    : Array.Empty<ThreadSummary>(),
            }),
        };
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            (_, _) =>
            {
                Volatile.Write(ref childPresent, 1);
                return Task.FromResult(true);
            });
        await bridge.PublishStateAsync(OwnerStatus("history-delete-confirmation-check", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        await RunCommandAsync(vm.DeleteThreadCommand);

        Assert.AreEqual(0, bridge.DeleteThreadCallCount, "The post-prompt check must prevent deletion after a child appears.");
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.IsFalse(vm.CanDeleteSelectedThread);
        Assert.IsTrue(HasLinkedChildDeleteBlocker(vm.ThreadManagementStatusText));
    }

    [TestMethod]
    public async Task DeletedChildNotificationRestartsAnInFlightParentForkCheck()
    {
        var firstCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCheck = new TaskCompletionSource<ForkThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondCheck = new TaskCompletionSource<ForkThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCheckReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int forkReadCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (_, _) => Interlocked.Increment(ref forkReadCount) == 1
                ? WaitForFirstCheckAsync()
                : WaitForSecondCheckAsync(),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-notification-race", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent" };
        await firstCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
        {
            Value = new ThreadHistoryChangedEvent { ThreadId = "thread-child", ChangeKind = "thread/deleted" },
            StatePartitionFingerprint = "history-delete-notification-race",
            OwnerGeneration = 1,
            ConnectionGeneration = 1,
        });
        await secondCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        releaseSecondCheck.TrySetResult(new ForkThreadResult());
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        releaseFirstCheck.TrySetResult(new ForkThreadResult
        {
            RelatedThreads = [new ThreadSummary { Id = "thread-child" }],
        });
        await firstCheckReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        Assert.AreEqual(2, bridge.ForkThreadRequests.Count,
            "A child deletion notification must invalidate the pending result and start a fresh scoped check.");
        Assert.IsTrue(vm.CanDeleteSelectedThread,
            "A stale response that still contains a deleted child must not replace the newer empty result.");
        Assert.IsFalse(HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));

        async Task<ForkThreadResult> WaitForFirstCheckAsync()
        {
            firstCheckStarted.TrySetResult();
#pragma warning disable VSTHRD003
            ForkThreadResult result = await releaseFirstCheck.Task;
#pragma warning restore VSTHRD003
            firstCheckReturned.TrySetResult();
            return result;
        }

        Task<ForkThreadResult> WaitForSecondCheckAsync()
        {
            secondCheckStarted.TrySetResult();
#pragma warning disable VSTHRD003
            return releaseSecondCheck.Task;
#pragma warning restore VSTHRD003
        }
    }

    [TestMethod]
    public async Task AChildDiscoveredDuringDeleteConfirmationKeepsTheParentBlockerMessage()
    {
        var confirmationCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirmationCheck = new TaskCompletionSource<ForkThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int forkReadCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (_, _) => Interlocked.Increment(ref forkReadCount) == 1
                ? Task.FromResult(new ForkThreadResult())
                : WaitForConfirmationCheckAsync(),
        };
        using var vm = CreateChatViewModelForDeleteTests(bridge);
        await bridge.PublishStateAsync(OwnerStatus("history-delete-confirmation-child-race", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        Task confirmation = RunCommandAsync(vm.DeleteThreadCommand);
        await confirmationCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.TrackLinkedForkRelationship(new ThreadSummary
        {
            Id = "thread-child",
            LinkedParentThreadId = "thread-parent",
        });
        releaseConfirmationCheck.TrySetResult(new ForkThreadResult());
#pragma warning disable VSTHRD003
        await confirmation;
#pragma warning restore VSTHRD003

        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
        Assert.IsTrue(HasLinkedChildDeleteBlocker(vm.ThreadManagementStatusText),
            "A relationship discovered during the recheck must be reported as a linked child, not as an unavailable check.");

        Task<ForkThreadResult> WaitForConfirmationCheckAsync()
        {
            confirmationCheckStarted.TrySetResult();
#pragma warning disable VSTHRD003
            return releaseConfirmationCheck.Task;
#pragma warning restore VSTHRD003
        }
    }

    [TestMethod]
    public async Task AChildDiscoveredAfterConfirmationCheckCannotRaceTheDeleteDispatch()
    {
        bool injectChildDuringFinalCheckNotification = false;
        var bridge = new FakeWorkerBridge();
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            (_, _) =>
            {
                injectChildDuringFinalCheckNotification = true;
                return Task.FromResult(true);
            });
        await bridge.PublishStateAsync(OwnerStatus("history-delete-dispatch-race", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent", Preview = "Parent conversation" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        bool childInjected = false;
        vm.PropertyChanged += (_, args) =>
        {
            if (injectChildDuringFinalCheckNotification
                && !childInjected
                && args.PropertyName == nameof(vm.CanDeleteSelectedThread)
                && vm.CanDeleteSelectedThread)
            {
                childInjected = true;
                vm.TrackLinkedForkRelationship(new ThreadSummary
                {
                    Id = "thread-child",
                    LinkedParentThreadId = "thread-parent",
                });
            }
        };

        await RunCommandAsync(vm.DeleteThreadCommand);

        Assert.IsTrue(childInjected);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount,
            "The final dispatch guard must observe a child discovered after the confirmation check returned.");
        Assert.IsTrue(HasLinkedChildDeleteBlocker(vm.ThreadManagementStatusText));
    }

    [TestMethod]
    public async Task AStaleForkCheckForThePreviousSelectionCannotAffectTheCurrentConversation()
    {
        var firstCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCheck = new TaskCompletionSource<ForkThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCheckReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (request, _) => request.ThreadId == "thread-first"
                ? WaitForFirstCheckAsync()
                : Task.FromResult(new ForkThreadResult()),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-selection-race", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-first" };
        await firstCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.SelectedThread = new ThreadSummary { Id = "thread-second" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        releaseFirstCheck.TrySetResult(new ForkThreadResult
        {
            RelatedThreads = [new ThreadSummary { Id = "thread-first-child" }],
        });
#pragma warning disable VSTHRD003
        await firstCheckReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003
        await Task.Delay(50);

        Assert.AreEqual("thread-second", vm.SelectedThread?.Id);
        Assert.IsTrue(vm.CanDeleteSelectedThread,
            "A late child result for the previous selection must not block the current conversation.");
        Assert.IsFalse(HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.AreEqual("thread-first", bridge.ForkThreadRequests.ElementAt(0).ThreadId);
        Assert.AreEqual("thread-second", bridge.ForkThreadRequests.ElementAt(1).ThreadId);

        async Task<ForkThreadResult> WaitForFirstCheckAsync()
        {
            firstCheckStarted.TrySetResult();
#pragma warning disable VSTHRD003
            ForkThreadResult result = await releaseFirstCheck.Task;
#pragma warning restore VSTHRD003
            firstCheckReturned.TrySetResult();
            return result;
        }
    }

    [TestMethod]
    public async Task AStaleForkCheckFromThePreviousOwnerCannotAffectTheCurrentOwner()
    {
        var firstCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCheck = new TaskCompletionSource<ForkThreadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCheckReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int forkReadCount = 0;
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (_, _) => Interlocked.Increment(ref forkReadCount) == 1
                ? WaitForFirstCheckAsync()
                : Task.FromResult(new ForkThreadResult()),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-old-owner", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-owner-scoped" };
        await firstCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await bridge.PublishStateAsync(OwnerStatus("history-delete-new-owner", 2, 2));
        vm.SelectedThread = new ThreadSummary { Id = "thread-owner-scoped" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        releaseFirstCheck.TrySetResult(new ForkThreadResult
        {
            RelatedThreads = [new ThreadSummary { Id = "stale-owner-child" }],
        });
#pragma warning disable VSTHRD003
        await firstCheckReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003
        await Task.Delay(50);

        Assert.IsTrue(vm.CanDeleteSelectedThread,
            "A late response from a retired owner must not overwrite the current owner's empty result.");
        Assert.IsFalse(HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
        Assert.AreEqual(1, bridge.ForkThreadRequests.ElementAt(0).OwnerGeneration);
        Assert.AreEqual(2, bridge.ForkThreadRequests.ElementAt(1).OwnerGeneration);

        async Task<ForkThreadResult> WaitForFirstCheckAsync()
        {
            firstCheckStarted.TrySetResult();
#pragma warning disable VSTHRD003
            ForkThreadResult result = await releaseFirstCheck.Task;
#pragma warning restore VSTHRD003
            firstCheckReturned.TrySetResult();
            return result;
        }
    }

    [TestMethod]
    public async Task PendingThreadMutationConfirmationIsCanceledWhenOwnerChanges()
    {
        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge();
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            async (_, _) =>
            {
                promptStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releasePrompt.Task;
#pragma warning restore VSTHRD003
            });
        await bridge.PublishStateAsync(OwnerStatus("history-owner-change", 1, 1));
        vm.HistorySearchText = "history";
        await RunCommandAsync(vm.SearchHistoryCommand);
        vm.SelectedThread = new ThreadSummary { Id = "owner-change-target", Preview = "Owner change target" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        Task delete = RunCommandAsync(vm.DeleteThreadCommand);
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await bridge.PublishStateAsync(OwnerStatus("history-owner-change-next", 2, 2));
        releasePrompt.TrySetResult(true);
#pragma warning disable VSTHRD003
        await delete;
#pragma warning restore VSTHRD003

        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
    }

    [TestMethod]
    public async Task OldDeletePromptResultCannotConfirmANewerDeletePrompt()
    {
        var firstPromptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPromptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondPrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int promptCount = 0;
        var bridge = new FakeWorkerBridge();
        using var vm = CreateChatViewModelForDeleteTests(
            bridge,
            async (_, _) =>
            {
                if (Interlocked.Increment(ref promptCount) == 1)
                {
                    firstPromptStarted.TrySetResult();
#pragma warning disable VSTHRD003
                    return await releaseFirstPrompt.Task;
#pragma warning restore VSTHRD003
                }

                secondPromptStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseSecondPrompt.Task;
#pragma warning restore VSTHRD003
            });
        await bridge.PublishStateAsync(OwnerStatus("history-delete-old-prompt", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-old-prompt", Preview = "Prompt race target" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        Task firstDelete = RunCommandAsync(vm.DeleteThreadCommand);
        await firstPromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await RunCommandAsync(vm.ResetHistoryViewCommand);
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        Task secondDelete = (Task)typeof(ChatViewModel)
            .GetMethod("RequestDeleteSelectedThreadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, null)!;
        await secondPromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        releaseFirstPrompt.TrySetResult(true);
#pragma warning disable VSTHRD003
        await firstDelete.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003

        Assert.AreEqual(0, bridge.DeleteThreadCallCount,
            "An older prompt result must not dispatch or confirm the newer pending delete.");
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("Nothing was deleted", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("削除されていません", StringComparison.Ordinal),
            "An affirmative response from an invalidated prompt must explain that no conversation was deleted.");
        Assert.IsFalse(vm.DeleteThreadCommand.CanExecute,
            "The newer prompt must remain pending after the older prompt returns.");

        releaseSecondPrompt.TrySetResult(false);
#pragma warning disable VSTHRD003
        await secondDelete.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003
        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
    }

    [TestMethod]
    public async Task ThreadManagementOwnerRefreshRunsWhenNewOwnerReachesReady()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-owner-before-connect", 1, 1));
        int sectionReadsBeforeReconnect = bridge.ListThreadSectionsCallCount;
        Assert.IsTrue(sectionReadsBeforeReconnect > 0);

        WorkerStatus connecting = OwnerStatus("history-owner-after-connect", 2, 2);
        connecting.State = WorkerConnectionState.Connecting;
        await bridge.PublishStateAsync(connecting);
        Assert.AreEqual(sectionReadsBeforeReconnect, bridge.ListThreadSectionsCallCount,
            "Owner-scoped metadata should wait until the replacement worker is ready.");

        await bridge.PublishStateAsync(OwnerStatus("history-owner-after-connect", 2, 2));

        Assert.AreEqual(sectionReadsBeforeReconnect + 1, bridge.ListThreadSectionsCallCount,
            "The pending refresh must run when Ready arrives for the same owner observed while Connecting.");
    }

    [TestMethod]
    public async Task BusyThreadListRefreshFromRetiredOwnerQueuesAgainstCurrentOwner()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-busy-old-owner", 1, 1));
        object oldOwner = typeof(ChatViewModel).GetMethod("CaptureOwnerSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, null)!;
        await bridge.PublishStateAsync(OwnerStatus("history-busy-current-owner", 2, 2));
        var replacementOwnerListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacementOwnerList = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ListThreadsRequestHandler = (request, _) => request.OwnerGeneration == 2
            ? WaitForReplacementOwnerListAsync()
            : Task.FromResult(new ThreadPage());

        async Task<ThreadPage> WaitForReplacementOwnerListAsync()
        {
            replacementOwnerListStarted.TrySetResult();
#pragma warning disable VSTHRD003
            return await releaseReplacementOwnerList.Task;
#pragma warning restore VSTHRD003
        }

        MethodInfo captureOwnerMethod = typeof(ChatViewModel).GetMethod("CaptureOwnerSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo refreshMethod = typeof(ChatViewModel).GetMethod("RefreshCompleteThreadListAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object replacementOwner = captureOwnerMethod.Invoke(vm, null)!;
        Task replacementOwnerRefresh = (Task)refreshMethod.Invoke(vm, [replacementOwner, "Replacement owner refresh", CancellationToken.None])!;
        await replacementOwnerListStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task staleOwnerRefresh = (Task)refreshMethod.Invoke(vm, [oldOwner, "Stale owner refresh", CancellationToken.None])!;
#pragma warning disable VSTHRD003
        await staleOwnerRefresh.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003
        Assert.AreEqual("Busy", staleOwnerRefresh.GetType().GetProperty("Result")!.GetValue(staleOwnerRefresh)?.ToString());

        await bridge.PublishStateAsync(OwnerStatus("history-busy-latest-owner", 3, 3));
        object currentOwner = captureOwnerMethod.Invoke(vm, null)!;
        var currentOwnerListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCurrentOwnerList = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int currentOwnerListCalls = 0;
        bridge.ListThreadsRequestHandler = async (request, _) =>
        {
            if (request.OwnerGeneration == 3 && Interlocked.Increment(ref currentOwnerListCalls) == 1)
            {
                currentOwnerListStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseCurrentOwnerList.Task;
#pragma warning restore VSTHRD003
            }

            return new ThreadPage { Threads = [new ThreadSummary { Id = "current-owner-thread" }] };
        };
        Task currentOwnerRefresh = (Task)refreshMethod.Invoke(vm, [currentOwner, "Current owner refresh", CancellationToken.None])!;
        await currentOwnerListStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        MethodInfo queueMethod = typeof(ChatViewModel).GetMethod("QueueThreadListRefreshIfBusy", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bool queued = (bool)queueMethod.Invoke(vm, [oldOwner])!;
        releaseCurrentOwnerList.TrySetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "current-owner-thread" }] });
#pragma warning disable VSTHRD003
        await currentOwnerRefresh.WaitAsync(TimeSpan.FromSeconds(10));
        releaseReplacementOwnerList.TrySetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "stale-owner-thread" }] });
        await replacementOwnerRefresh.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003

        Assert.IsTrue(queued, "A stale owner request that already observed Busy must preserve a refresh behind the latest owner's active request.");
        Assert.AreEqual(2, currentOwnerListCalls,
            "The pending refresh must be drained by re-reading the newest owner after the active request completes.");
        Assert.AreEqual(1, vm.Threads.Count,
            "A response from the retired owner must not overwrite the current owner's conversation list.");
        Assert.AreEqual("current-owner-thread", vm.Threads[0].Id);
    }

    [TestMethod]
    public async Task ThreadSearchFallsBackToTitleFilterWhenExperimentalSearchIsUnsupported()
    {
        var bridge = new FakeWorkerBridge
        {
            SearchThreadsHandler = (_, _) => Task.FromResult(new ThreadSearchResult { IsSupported = false }),
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "title-match", Preview = "Needle in title" }],
            }),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-fallback", 1, 1));
        vm.HistorySearchText = "needle";
        int listCallsBeforeSearch = bridge.ListThreadsCallCount;

        await RunCommandAsync(vm.SearchHistoryCommand);

        Assert.AreEqual(1, bridge.SearchThreadsCallCount);
        Assert.IsTrue(bridge.ListThreadsCallCount > listCallsBeforeSearch);
        Assert.AreEqual("needle", bridge.LastListThreadsRequest?.SearchTerm);
        Assert.AreEqual("title-match", vm.ThreadRows.Single().Id);
    }

    [TestMethod]
    public async Task ThreadSearchDoesNotMaskOtherFailuresWithTitleFallback()
    {
        var bridge = new FakeWorkerBridge
        {
            SearchThreadsHandler = (_, _) => throw new IOException("search transport failed"),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-failure", 1, 1));
        vm.HistorySearchText = "needle";

        await RunCommandAsync(vm.SearchHistoryCommand);

        Assert.AreEqual(1, bridge.SearchThreadsCallCount, "The search request should be sent exactly once before its failure is surfaced.");
        Assert.IsFalse(string.Equals("needle", bridge.LastListThreadsRequest?.SearchTerm, StringComparison.Ordinal), "Arbitrary search failures must not trigger title-filter fallback.");
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("Search failed", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("検索できません", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task PendingThreadListRefresh_ReplaysExperimentalSearchInsteadOfUnfilteredList()
    {
        var firstListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstList = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSearchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSearch = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchRequests = new System.Collections.Concurrent.ConcurrentQueue<ThreadSearchRequest>();
        int listCalls = 0;
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-pending-search-refresh", 1, 1));
        int initialListCalls = bridge.ListThreadsCallCount;
        bridge.ListThreadsRequestHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref listCalls) == 1)
            {
                firstListStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseFirstList.Task;
#pragma warning restore VSTHRD003
            }

            return new ThreadPage { Threads = [new ThreadSummary { Id = "stale-list-row" }] };
        };
        bridge.SearchThreadsHandler = async (request, cancellationToken) =>
        {
            searchRequests.Enqueue(request);
            if (Interlocked.Increment(ref searchCalls) == 1)
            {
                firstSearchStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseFirstSearch.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
            }

            return new ThreadSearchResult
            {
                Results = [new ThreadSearchHit
                {
                    Thread = new ThreadSummary { Id = "search-result" },
                    Snippet = "needle result",
                }],
            };
        };
        vm.HistorySearchText = "needle";

        Task activeList = InvokeThreadListMethodAsync(vm, "LoadMoreAsync");
        await firstListStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task activeSearch = vm.SearchHistoryAsync();
        await firstSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        MethodInfo queueMethod = typeof(ChatViewModel).GetMethod("QueueThreadListRefreshIfBusy", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bool queued = (bool)queueMethod.Invoke(vm, [CaptureOwnerSnapshot(vm)])!;
        Assert.IsTrue(queued, "The refresh must be queued behind the active page request.");

        releaseFirstList.TrySetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "older-list-page" }] });
#pragma warning disable VSTHRD003
        await activeList.WaitAsync(TimeSpan.FromSeconds(10));
        await activeSearch.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003

        Assert.AreEqual(2, searchRequests.Count,
            "Draining the queued refresh must rerun the current experimental search.");
        Assert.IsTrue(searchRequests.All(request => request.SearchTerm == "needle"));
        Assert.AreEqual(initialListCalls + 1, bridge.ListThreadsCallCount,
            "The queued refresh must not issue another unfiltered thread/list request.");
        Assert.IsTrue(vm.ThreadRows.Any(row => row.Id == "search-result"));
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id is "stale-list-row" or "older-list-page"));
    }

    [TestMethod]
    public async Task ThreadSearchPagesPastFilteredHitsAndUsesArchivedView()
    {
        var requests = new List<ThreadSearchRequest>();
        var bridge = new FakeWorkerBridge
        {
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "eligible-match" }],
            }),
            SearchThreadsHandler = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(request.Cursor is null
                    ? new ThreadSearchResult
                    {
                        Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "filtered-out" }, Snippet = "hidden" }],
                        NextCursor = "second-page",
                    }
                    : new ThreadSearchResult
                    {
                        Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "eligible-match" }, Snippet = "visible" }],
                    });
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-paging", 1, 1));
        typeof(ChatViewModel).GetField("showArchivedThreads", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, true);
        typeof(ChatViewModel).GetField("selectedThreadSectionId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, "section-allowed");
        vm.HistorySearchText = "needle";

        await RunCommandAsync(vm.SearchHistoryCommand);

        Assert.AreEqual(2, requests.Count, "Search must continue past a filtered-out first page.");
        Assert.IsTrue(requests.All(static request => request.Archived));
        Assert.IsNull(requests[0].Cursor);
        Assert.AreEqual("second-page", requests[1].Cursor);
        Assert.AreEqual(2, requests.Select(static request => request.RequestId).Distinct(StringComparer.Ordinal).Count(),
            "Each paged app-server search needs a unique correlation request ID.");
        Assert.AreEqual("eligible-match", vm.ThreadRows.Single().Id);
        Assert.AreEqual("visible", vm.ThreadRows.Single().SearchSnippet);
        Assert.IsTrue(vm.HistoryStatusText.Contains("Showing search results", StringComparison.Ordinal)
            || vm.HistoryStatusText.Contains("検索結果を表示しています", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ThreadSearchScopeChangeCancelsOldSearchAndRestartsWithScopedEligibility()
    {
        var firstSearchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSearch = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchRequests = new System.Collections.Concurrent.ConcurrentQueue<ThreadSearchRequest>();
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\repo" },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = request.WorkingDirectories is { Count: > 0 }
                    ? [new ThreadSummary { Id = "folder-match", Preview = "Folder result" }]
                    : [],
            }),
            SearchThreadsHandler = async (request, _) =>
            {
                searchRequests.Enqueue(request);
                if (Interlocked.Increment(ref searchCalls) == 1)
                {
                    firstSearchStarted.TrySetResult();
#pragma warning disable VSTHRD003
                    return await releaseFirstSearch.Task;
#pragma warning restore VSTHRD003
                }

                return new ThreadSearchResult
                {
                    Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "folder-match" }, Snippet = "folder match" }],
                };
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-scope-change", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await WaitUntilAsync(() => vm.ThreadListScopes.Any(scope => scope.Id == ChatViewModel.CurrentFolderScopeId));
        vm.HistorySearchText = "needle";
        Task firstSearch = vm.SearchHistoryAsync();
        await firstSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;
        await WaitUntilAsync(() => Volatile.Read(ref searchCalls) == 2
            && vm.ThreadRows.Any(static row => row.Id == "folder-match"));

        releaseFirstSearch.TrySetResult(new ThreadSearchResult
        {
            Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "all-scope-only" }, Snippet = "stale unfiltered result" }],
        });
#pragma warning disable VSTHRD003
        await firstSearch.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003

        Assert.AreEqual(2, Volatile.Read(ref searchCalls), "Changing the scope must replace the canceled search exactly once.");
        ThreadSearchRequest[] requests = searchRequests.ToArray();
        Assert.AreEqual(2, requests.Length);
        Assert.AreEqual("needle", requests[1].SearchTerm);
        Assert.IsTrue(bridge.ListedWorkingDirectories.Any(static directories => directories is { Count: 1 } && directories[0] == @"C:\repo"),
            "The replacement search must calculate eligible conversation IDs from the selected folder scope.");
        Assert.IsTrue(vm.ThreadRows.Any(static row => row.Id == "folder-match"));
        Assert.IsFalse(vm.ThreadRows.Any(static row => row.Id == "all-scope-only"),
            "A late result from the old scope must not replace the current folder-filtered results.");
    }

    [TestMethod]
    public async Task EligibleThreadSearchStopsWhenListRepeatsCursor()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage { NextCursor = "repeated-cursor" }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        ChatViewModel.OwnerSnapshot owner = vm.CaptureOwnerSnapshot();
        Task<HashSet<string>?> load = vm.LoadEligibleSearchThreadIdsAsync(
            owner,
            EligibleSearchWorkingDirectories,
            vm.ThreadListScopeGeneration,
            CancellationToken.None);
#pragma warning disable VSTHRD003
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => load);
#pragma warning restore VSTHRD003

        Assert.AreEqual(2, bridge.ListThreadsCallCount, "The repeated cursor must stop pagination instead of looping forever.");
    }

    [TestMethod]
    public async Task RevertConversation_RequiresJoinedIdleThreadAndConfirmationForExactTurn()
    {
        var bridge = new FakeWorkerBridge
        {
            ListThreadTurnsHandler = (request, _) => Task.FromResult(new ThreadTurnsPage
            {
                Turns = [new ThreadTurnSummary { Id = "turn-before", Status = "completed" }],
                StatePartitionFingerprint = request.StatePartitionFingerprint,
                OwnerGeneration = request.OwnerGeneration,
                ConnectionGeneration = request.ConnectionGeneration,
            }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-revert", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-revert", Preview = "Revert target" };
        typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))!
            .GetSetMethod(nonPublic: true)!.Invoke(vm, [true]);
        vm.ThreadTurns.Add(new ThreadTurnOptionViewModel("turn-before", "Turn turn-bef · completed"));
        vm.SelectedRevertTurnId = "turn-before";

        await RunCommandAsync(vm.RevertThreadCommand);
        Assert.IsTrue(vm.IsThreadMutationConfirmationOpen);
        Assert.IsTrue(vm.ThreadMutationConfirmationText.Contains("選択したターン", StringComparison.Ordinal) || vm.ThreadMutationConfirmationText.Contains("selected turn", StringComparison.Ordinal));
        Assert.IsTrue(vm.ThreadMutationConfirmationText.Contains("Local file changes will not be reverted", StringComparison.Ordinal) || vm.ThreadMutationConfirmationText.Contains("ローカルファイルの変更は元に戻りません", StringComparison.Ordinal));
        Assert.AreEqual(0, bridge.RevertThreadCallCount);

        await RunCommandAsync(vm.ConfirmThreadMutationCommand);

        Assert.AreEqual(1, bridge.RevertThreadCallCount);
        Assert.AreEqual("thread-revert", bridge.LastThreadMutationRequest?.ThreadId);
        Assert.AreEqual("turn-before", bridge.LastThreadMutationRequest?.BeforeTurnId);
        Assert.IsTrue(bridge.LastThreadMutationRequest?.UserConfirmed ?? false);
    }

    [TestMethod]
    public void ThreadTurnDisplayLabelsDistinguishIdsWithSameSortablePrefix()
    {
        using var vm = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var createLabel = typeof(ChatViewModel).GetMethod("CreateThreadTurnDisplayLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
        string firstLabel = (string)createLabel.Invoke(vm, [new ThreadTurnSummary
        {
            Id = "019a1b2c-0000-7000-8000-000000000001",
            Status = "completed",
        }])!;
        string secondLabel = (string)createLabel.Invoke(vm, [new ThreadTurnSummary
        {
            Id = "019a1b2c-0000-7000-8000-000000000002",
            Status = "completed",
        }])!;

        Assert.AreNotEqual(firstLabel, secondLabel,
            "Turn choices used by revert must remain distinguishable when sortable IDs share their prefix.");
        StringAssert.Contains(firstLabel, "00000001");
        StringAssert.Contains(secondLabel, "00000002");
    }

    [TestMethod]
    public async Task ThreadSearch_StreamsSafePartialHitsAndFinalPageReplacesThem()
    {
        var completion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            // The test-controlled completion is the synchronization point for partial search events.
#pragma warning disable VSTHRD003
            SearchThreadsHandler = (_, _) => completion.Task,
#pragma warning restore VSTHRD003
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        WorkerStatus status = OwnerStatus("history-search", 1, 1);
        await bridge.PublishStateAsync(status);
        vm.HistorySearchText = "needle";
        Task search = RunCommandAsync(vm.SearchHistoryCommand);
        await WaitUntilAsync(() => bridge.LastThreadSearchRequest is not null);
        await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
        {
            Value = new ThreadHistoryChangedEvent { ThreadId = "unrelated-history-item", ChangeKind = "thread/updated" },
            StatePartitionFingerprint = bridge.LastThreadSearchRequest!.StatePartitionFingerprint,
            OwnerGeneration = bridge.LastThreadSearchRequest.OwnerGeneration,
            ConnectionGeneration = bridge.LastThreadSearchRequest.ConnectionGeneration,
        });

        var partialHit = new ThreadSearchHit
        {
            Thread = new ThreadSummary { Id = "partial", Name = "Partial saved name", Preview = "Partial opening prompt" },
            Snippet = "partial\0 snippet",
        };
        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent
            {
                RequestId = bridge.LastThreadSearchRequest!.RequestId!,
                Results = [partialHit],
            },
            StatePartitionFingerprint = bridge.LastThreadSearchRequest!.StatePartitionFingerprint,
            OwnerGeneration = bridge.LastThreadSearchRequest.OwnerGeneration,
            ConnectionGeneration = bridge.LastThreadSearchRequest.ConnectionGeneration,
        });
        Assert.AreEqual("partial snippet", vm.ThreadRows.Single().SearchSnippet);
        Assert.AreEqual("Partial saved name", vm.ThreadRows.Single().Preview, "Search results should display the saved conversation name.");
        Assert.IsNull(partialHit.Thread.SearchSnippet, "Snippet rendering must not mutate a shared worker DTO.");

        completion.SetResult(new ThreadSearchResult
        {
            Results =
            [
                new ThreadSearchHit
                {
                    Thread = new ThreadSummary { Id = "final", Name = "Final saved name", Preview = "Final opening prompt" },
                    Snippet = "final snippet",
                },
            ],
        });
#pragma warning disable VSTHRD003
        await search;
#pragma warning restore VSTHRD003

        Assert.AreEqual("final", vm.ThreadRows.Single().Id);
        Assert.AreEqual("final snippet", vm.ThreadRows.Single().SearchSnippet);
        Assert.AreEqual("Final saved name", vm.ThreadRows.Single().Preview, "Final search rows should keep the saved conversation name.");
        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent { RequestId = bridge.LastThreadSearchRequest!.RequestId!, Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "stale-after-completion" } }] },
            StatePartitionFingerprint = bridge.LastThreadSearchRequest.StatePartitionFingerprint,
            OwnerGeneration = bridge.LastThreadSearchRequest.OwnerGeneration,
            ConnectionGeneration = bridge.LastThreadSearchRequest.ConnectionGeneration,
        });
        Assert.AreEqual("final", vm.ThreadRows.Single().Id, "A partial hit after completion must not repopulate a finished search.");
    }

    [TestMethod]
    public void ThreadHistoryRow_PrefersSavedNameAndUpdatesAfterRefresh()
    {
        var thread = new ThreadSummary
        {
            Id = "named-history",
            Name = "Saved conversation name",
            Preview = "Opening prompt",
        };
        var row = new ThreadHistoryRowViewModel(thread);

        Assert.AreEqual("Saved conversation name", row.Preview);
        Assert.AreEqual("Saved conversation name", row.AccessibilityName);

        thread.Name = "  ";
        row.UpdateThread(thread);
        Assert.AreEqual("Opening prompt", row.Preview.TrimEnd(), "A blank saved name should fall back to the opening prompt.");

        row.UpdateThread(new ThreadSummary
        {
            Id = "named-history",
            Name = "Renamed conversation",
            Preview = "Updated opening prompt",
        });
        Assert.AreEqual("Renamed conversation", row.Preview, "Refreshing a history row should surface the latest saved name.");
    }

    [TestMethod]
    public async Task ThreadRead_PreservesExistingSavedNameWhenResponseOmitsNameAndAcceptsRenameAsync()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("thread-read-saved-name", 1, 1));
        var thread = new ThreadSummary
        {
            Id = "named-history",
            Name = "Saved conversation name",
            Preview = "Opening prompt",
        };
        vm.Threads.Add(thread);

        vm.SelectedThread = thread;
        await WaitUntilAsync(() => bridge.ReadThreadCallCount > 0 && !IsHistoryLoading(vm));

        Assert.AreEqual("Saved conversation name", thread.Name,
            "A thread/read response without a name must not erase the name already loaded from history.");
        Assert.AreEqual("Saved conversation name", vm.ThreadRows.Single().Preview);

        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId, Name = "  ", Preview = "Updated prompt" },
        });
        await ReadSelectedThreadHistoryForTestsAsync(vm, thread);

        Assert.AreEqual("Saved conversation name", thread.Name,
            "A blank thread/read name must preserve the last nonblank saved name.");
        Assert.AreEqual("Saved conversation name", vm.ThreadRows.Single().Preview);

        bridge.ReadThreadHandler = (request, _) => Task.FromResult(new ThreadReadResult
        {
            Thread = new ThreadSummary { Id = request.ThreadId, Name = "Renamed conversation", Preview = "Updated prompt" },
        });
        await ReadSelectedThreadHistoryForTestsAsync(vm, thread);

        Assert.AreEqual("Renamed conversation", thread.Name,
            "A nonblank thread/read name must update the saved name.");
        Assert.AreEqual("Renamed conversation", vm.ThreadRows.Single().Preview);
    }

    private static Task ReadSelectedThreadHistoryForTestsAsync(ChatViewModel viewModel, ThreadSummary thread)
        => (Task)typeof(ChatViewModel)
            .GetMethod("ReadSelectedThreadHistoryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [thread, null, false, null])!;

    [TestMethod]
    public async Task ThreadSearch_SecondPagePartialHitsAreReplacedByThatPagesFinalResults()
    {
        var secondPageStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPageCompletion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ThreadSearchRequest>();
        var bridge = new FakeWorkerBridge
        {
            SearchThreadsHandler = (request, _) =>
            {
                requests.Add(request);
                if (request.Cursor is null)
                {
                    return Task.FromResult(new ThreadSearchResult
                    {
                        Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "first-page-final" }, Snippet = "first final" }],
                        NextCursor = "second-page",
                    });
                }

                secondPageStarted.TrySetResult(request);
#pragma warning disable VSTHRD003
                return secondPageCompletion.Task;
#pragma warning restore VSTHRD003
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-page-partials", 1, 1));
        vm.HistorySearchText = "needle";
        Task search = RunCommandAsync(vm.SearchHistoryCommand);
        ThreadSearchRequest secondRequest = await secondPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent
            {
                RequestId = secondRequest.RequestId!,
                Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "second-page-partial" }, Snippet = "provisional" }],
            },
            StatePartitionFingerprint = secondRequest.StatePartitionFingerprint,
            OwnerGeneration = secondRequest.OwnerGeneration,
            ConnectionGeneration = secondRequest.ConnectionGeneration,
        });
        CollectionAssert.AreEqual(SearchPageRowsWithPartial, vm.ThreadRows.Select(static row => row.Id).ToArray());

        secondPageCompletion.SetResult(new ThreadSearchResult
        {
            Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "second-page-final" }, Snippet = "second final" }],
        });
#pragma warning disable VSTHRD003
        await search;
#pragma warning restore VSTHRD003

        Assert.AreEqual(2, requests.Select(static request => request.RequestId).Distinct(StringComparer.Ordinal).Count());
        CollectionAssert.AreEqual(SearchPageRowsAfterFinal, vm.ThreadRows.Select(static row => row.Id).ToArray());
        Assert.AreEqual("second final", vm.ThreadRows.Single(static row => row.Id == "second-page-final").SearchSnippet);
    }

    [TestMethod]
    public async Task ThreadSearch_FailedPageDoesNotLeaveItsPartialHitsInTheResults()
    {
        var secondPageStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPageCompletion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            SearchThreadsHandler = (request, _) =>
            {
                if (request.Cursor is null)
                {
                    return Task.FromResult(new ThreadSearchResult
                    {
                        Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "first-page-final" }, Snippet = "first final" }],
                        NextCursor = "second-page",
                    });
                }

                secondPageStarted.TrySetResult(request);
#pragma warning disable VSTHRD003
                return secondPageCompletion.Task;
#pragma warning restore VSTHRD003
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-failed-partial", 1, 1));
        vm.HistorySearchText = "needle";
        Task search = RunCommandAsync(vm.SearchHistoryCommand);
        ThreadSearchRequest secondRequest = await secondPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent
            {
                RequestId = secondRequest.RequestId!,
                Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "second-page-partial" }, Snippet = "provisional" }],
            },
            StatePartitionFingerprint = secondRequest.StatePartitionFingerprint,
            OwnerGeneration = secondRequest.OwnerGeneration,
            ConnectionGeneration = secondRequest.ConnectionGeneration,
        });
        Assert.AreEqual("second-page-partial", vm.ThreadRows.Last().Id);

        secondPageCompletion.SetException(new IOException("search transport failed"));
#pragma warning disable VSTHRD003
        await search;
#pragma warning restore VSTHRD003

        CollectionAssert.AreEqual(SearchPageRowsAfterSecondPageFailure, vm.ThreadRows.Select(static row => row.Id).ToArray());
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("Search failed", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("検索できません", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task EligibleThreadSearchStopsAfter100Pages()
    {
        int calls = 0;
        var bridge = new FakeWorkerBridge
        {
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage { NextCursor = "cursor-" + ++calls }),
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        ChatViewModel.OwnerSnapshot owner = vm.CaptureOwnerSnapshot();
        Task<HashSet<string>?> load = vm.LoadEligibleSearchThreadIdsAsync(
            owner,
            EligibleSearchWorkingDirectories,
            vm.ThreadListScopeGeneration,
            CancellationToken.None);
#pragma warning disable VSTHRD003
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => load);
#pragma warning restore VSTHRD003
        Assert.AreEqual(100, bridge.ListThreadsCallCount, "Pagination must stop at the documented 100-page bound.");
    }

    [TestMethod]
    public async Task EligibleThreadSearchDropsPageFromRetiredFolderScope()
    {
        var pageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageCompletion = new TaskCompletionSource<ThreadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var folderScopeRefreshReadCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int holdNextFolderScopedRead = 0;
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\workspace" },
            ListThreadsRequestHandler = async (request, cancellationToken) =>
            {
                if (request.WorkingDirectories is null
                    || !request.WorkingDirectories.SequenceEqual(EligibleSearchWorkingDirectories, StringComparer.OrdinalIgnoreCase))
                {
                    return new ThreadPage();
                }

                if (cancellationToken == CancellationToken.None
                    && Interlocked.Exchange(ref holdNextFolderScopedRead, 0) == 1)
                {
                    pageStarted.TrySetResult();
#pragma warning disable VSTHRD003
                    return await pageCompletion.Task;
#pragma warning restore VSTHRD003
                }

                folderScopeRefreshReadCompleted.TrySetResult();
                return new ThreadPage();
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("eligible-search-scope", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;
        await folderScopeRefreshReadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.WorkingDirectories is { } folders
            && folders.SequenceEqual(EligibleSearchWorkingDirectories, StringComparer.OrdinalIgnoreCase));
        long scopeGeneration = vm.ThreadListScopeGeneration;
        Volatile.Write(ref holdNextFolderScopedRead, 1);
        Task<HashSet<string>?> load = vm.LoadEligibleSearchThreadIdsAsync(
            vm.CaptureOwnerSnapshot(),
            EligibleSearchWorkingDirectories,
            scopeGeneration,
            CancellationToken.None);
        await pageStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.WorkingDirectories is null);
        pageCompletion.SetResult(new ThreadPage { Threads = [new ThreadSummary { Id = "retired-folder-thread" }] });
#pragma warning disable VSTHRD003
        HashSet<string>? eligible = await load;
#pragma warning restore VSTHRD003

        Assert.IsNotNull(eligible);
        Assert.AreEqual(0, eligible.Count, "A page from a retired folder scope must not contribute eligible IDs.");
    }

    [TestMethod]
    public async Task SearchPartialFromRetiredFolderScopeIsDropped()
    {
        var searchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCompletion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementSearchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\workspace" },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = request.WorkingDirectories is null
                    ? []
                    : [
                        new ThreadSummary { Id = "retired-partial" },
                        new ThreadSummary { Id = "retired-final" },
                    ],
            }),
            SearchThreadsHandler = async (request, _) =>
            {
                if (Interlocked.Increment(ref searchCalls) == 1)
                {
                    searchStarted.TrySetResult(request);
#pragma warning disable VSTHRD003
                    return await searchCompletion.Task;
#pragma warning restore VSTHRD003
                }

                replacementSearchStarted.TrySetResult(request);
                return new ThreadSearchResult
                {
                    Results = [new ThreadSearchHit
                    {
                        Thread = new ThreadSummary { Id = "replacement-search-result", Preview = "Replacement result" },
                        Snippet = "replacement search completed",
                    }],
                };
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-partial-scope", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.WorkingDirectories is { } folders
            && folders.SequenceEqual(EligibleSearchWorkingDirectories, StringComparer.OrdinalIgnoreCase));
        vm.HistorySearchText = "needle";

        Task search = vm.SearchHistoryAsync();
        ThreadSearchRequest request = await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        await replacementSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => vm.ThreadRows.Any(row => row.SearchSnippet == "replacement search completed"));
        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent
            {
                RequestId = request.RequestId!,
                Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "retired-partial" } }],
            },
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
        });
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "retired-partial"),
            "A partial result from a retired scope must not enter the history list.");
        Assert.IsTrue(vm.ThreadRows.Any(row => row.Id == "replacement-search-result"),
            "The replacement search must finish before checking that a stale partial did not replace its result.");

        searchCompletion.SetResult(new ThreadSearchResult
        {
            Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "retired-final" } }],
        });
#pragma warning disable VSTHRD003
        await search;
#pragma warning restore VSTHRD003
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "retired-final"),
            "A final result from a retired scope must remain discarded.");
    }

    [TestMethod]
    public async Task SearchResultFromRetiredFolderScopeIsDropped()
    {
        var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCompletion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementSearchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\workspace" },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = request.WorkingDirectories is null
                    ? []
                    : [new ThreadSummary { Id = "folder-eligible" }],
            }),
            SearchThreadsHandler = async (request, _) =>
            {
                if (Interlocked.Increment(ref searchCalls) == 1)
                {
                    searchStarted.TrySetResult();
#pragma warning disable VSTHRD003
                    return await searchCompletion.Task;
#pragma warning restore VSTHRD003
                }

                replacementSearchStarted.TrySetResult(request);
                return new ThreadSearchResult
                {
                    Results = [new ThreadSearchHit
                    {
                        Thread = new ThreadSummary { Id = "replacement-search-result", Preview = "Replacement result" },
                        Snippet = "replacement search completed",
                    }],
                };
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-scope", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.WorkingDirectories is { } folders
            && folders.SequenceEqual(EligibleSearchWorkingDirectories, StringComparer.OrdinalIgnoreCase));
        vm.HistorySearchText = "needle";

        Task search = vm.SearchHistoryAsync();
        await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.SelectedThreadListScopeId = ChatViewModel.AllConversationsScopeId;
        await replacementSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => vm.ThreadRows.Any(row => row.SearchSnippet == "replacement search completed"));
        searchCompletion.TrySetResult(new ThreadSearchResult
        {
            Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "folder-eligible" }, Snippet = "stale" }],
        });
#pragma warning disable VSTHRD003
        await search;
#pragma warning restore VSTHRD003

        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "folder-eligible" && row.SearchSnippet == "stale"),
            "A result from a retired folder scope must not repopulate the history list.");
        Assert.IsTrue(vm.ThreadRows.Any(row => row.SearchSnippet == "replacement search completed"),
            "The replacement search must complete before the retired result is released.");
    }

    [TestMethod]
    public async Task SelectingNewHistoryScopeRestartsSearchForThatScope()
    {
        var firstSearchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSearchCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopedSearchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopedListFilterStarted = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\workspace" },
            ListThreadsRequestHandler = (request, _) =>
            {
                bool currentFolder = request.WorkingDirectories is not null
                    && request.WorkingDirectories.SequenceEqual(EligibleSearchWorkingDirectories, StringComparer.OrdinalIgnoreCase);
                if (currentFolder)
                {
                    scopedListFilterStarted.TrySetResult(request.WorkingDirectories!.ToArray());
                }

                return Task.FromResult(new ThreadPage
                {
                    Threads = currentFolder
                        ? [
                            new ThreadSummary { Id = "current-folder-match", Preview = "Current folder result" },
                            new ThreadSummary { Id = "current-folder-search-match", Preview = "Current folder search result" },
                        ]
                        : [],
                });
            },
            SearchThreadsHandler = async (request, cancellationToken) =>
            {
                if (Interlocked.Increment(ref searchCalls) == 1)
                {
                    firstSearchStarted.TrySetResult(request);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        firstSearchCanceled.TrySetResult();
                        throw;
                    }
                }

                scopedSearchStarted.TrySetResult(request);
                return new ThreadSearchResult
                {
                    Results = [new ThreadSearchHit
                    {
                        Thread = new ThreadSummary { Id = "current-folder-search-match", Preview = "Current folder search result" },
                        Snippet = "needle in current folder",
                    }],
                };
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-search-restart", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await WaitUntilAsync(() => vm.ThreadListScopes.Any(scope => scope.Id == ChatViewModel.CurrentFolderScopeId));
        vm.HistorySearchText = "needle";

        Task firstSearch = vm.SearchHistoryAsync();
        await firstSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;

        ThreadSearchRequest scopedRequest = await scopedSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        IReadOnlyList<string> scopedDirectories = await scopedListFilterStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await firstSearchCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => vm.ThreadRows.Any(row => row.SearchSnippet == "needle in current folder"));
        await firstSearch;

        Assert.AreEqual(2, searchCalls);
        Assert.AreEqual("needle", scopedRequest.SearchTerm);
        CollectionAssert.AreEqual(EligibleSearchWorkingDirectories, scopedDirectories.ToArray());
        Assert.IsTrue(vm.ThreadRows.Any(row => row.SearchSnippet == "needle in current folder"),
            "The replacement search must contribute a search result, not just a row from thread/list.");
    }

    [TestMethod]
    public async Task SelectedThreadRow_IgnoresBindingNullDuringListRebuild()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-selection-reset", 1, 1));
        var activeThread = new ThreadSummary { Id = "active-history", Preview = "Active conversation" };
        vm.SelectedThread = activeThread;
        vm.Threads.Add(activeThread);
        ThreadHistoryRowViewModel selectedRow = vm.ThreadRows.Single();
        vm.SelectedThreadRow = selectedRow;

        bool wroteTransientNullDuringRebuild = false;
        vm.ThreadRows.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                wroteTransientNullDuringRebuild = true;
                vm.SelectedThreadRow = null;
            }
        };
        vm.Threads.Clear();
        vm.Threads.Add(activeThread);

        Assert.IsTrue(wroteTransientNullDuringRebuild);
        Assert.AreSame(selectedRow, vm.SelectedThreadRow,
            "A transient null write from WPF must not suppress the active row when the list is rebuilt.");
        Assert.IsTrue(vm.ThreadRows.Contains(selectedRow));

        vm.SelectedThreadRow = null;
        Assert.AreSame(selectedRow, vm.SelectedThreadRow,
            "Remote UI can deliver a delayed null after the rebuild callback; preserve the row while it remains loaded.");

        await RunCommandAsync(vm.ResetHistoryViewCommand);
        Assert.IsNull(vm.SelectedThreadRow, "Reset explicitly clears the history row selection.");
        Assert.AreSame(activeThread, vm.SelectedThread, "Resetting history selection must keep the active conversation open.");
    }

    [TestMethod]
    public void ResetThreadListScope_ContinuesWhenRetiredSearchWasAlreadyDisposed()
    {
        using var vm = new ChatViewModel(
            new FakeWorkerBridge(),
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        var disposedSearch = new CancellationTokenSource();
        disposedSearch.Dispose();
        typeof(ChatViewModel).GetField("historySearchCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, disposedSearch);

        typeof(ChatViewModel).GetMethod("ResetThreadListScope", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, null);

        Assert.AreEqual(ChatViewModel.AllConversationsScopeId, vm.SelectedThreadListScopeId);
    }

    [TestMethod]
    public async Task ResetHistoryViewRestoresDefaultsAndKeepsTheActiveConversation()
    {
        var searchStarted = new TaskCompletionSource<ThreadSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletePromptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeletePrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ThreadListScopesResult = new ThreadListScopesResult { CurrentFolder = @"C:\repo" },
            ThreadSectionsResult = new ThreadSectionsResult
            {
                Sections = [new ThreadSectionInfo { Id = "inbox", Name = "Inbox" }],
            },
            ListThreadsRequestHandler = (request, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "active-history", Preview = "Active conversation" }],
            }),
            SearchThreadsHandler = async (request, cancellationToken) =>
            {
                searchStarted.TrySetResult(request);
                using CancellationTokenRegistration registration = cancellationToken.Register(() => searchCanceled.TrySetResult());
#pragma warning disable VSTHRD003
                return await releaseSearch.Task;
#pragma warning restore VSTHRD003
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }),
            deleteThreadConfirmationPrompt: async (_, _) =>
            {
                deletePromptStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseDeletePrompt.Task;
#pragma warning restore VSTHRD003
            });
        await bridge.PublishStateAsync(OwnerStatus("history-reset", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        await WaitUntilAsync(() => vm.ThreadListScopes.Any(scope => scope.Id == ChatViewModel.CurrentFolderScopeId));

        vm.SelectedThread = new ThreadSummary { Id = "active-history", Preview = "Active conversation" };
        vm.SelectedThreadListScopeId = ChatViewModel.CurrentFolderScopeId;
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.WorkingDirectories is { Count: 1 });
        await WaitUntilAsync(() => vm.ThreadRows.Any(row => row.Id == "active-history"));
        vm.SelectedThreadRow = vm.ThreadRows.First(row => row.Id == "active-history");
        vm.ShowArchivedThreads = true;
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.Archived == true);
        vm.SelectedThreadSectionId = "inbox";
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.SectionId == "inbox");
        vm.HistorySearchText = "needle";
        vm.IsHistoryDetailsExpanded = true;
        vm.SelectedRevertTurnId = "turn-before";
        vm.RelatedConversations.Add(new LinkedForkConversationViewModel(
            new ThreadSummary { Id = "related-history", Preview = "Related conversation" },
            "Related conversation",
            _ => Task.CompletedTask));

        Assert.AreEqual("active-history", vm.SelectedThreadRow?.Id);
        Assert.IsTrue(vm.IsHistoryDetailsExpanded);
        Assert.AreEqual(1, vm.RelatedConversations.Count);
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        Task delete = RunCommandAsync(vm.DeleteThreadCommand);
        await deletePromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen,
            "Delete confirmation is shown in the Visual Studio modal prompt, not in the panel.");
        Assert.IsTrue(vm.IsHistoryDetailsExpanded,
            "Opening a modal prompt must not collapse the history details behind it.");

        Task search = vm.SearchHistoryAsync();
        ThreadSearchRequest activeRequest = await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("needle", activeRequest.SearchTerm);

        int listCallsBeforeReset = bridge.ListThreadsCallCount;
        await RunCommandAsync(vm.ResetHistoryViewCommand);
        await searchCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => bridge.ListThreadsCallCount > listCallsBeforeReset
            && bridge.LastListThreadsRequest is
            {
                Archived: false,
                SectionId: null,
                SearchTerm: null,
                WorkingDirectories: null,
            });
        releaseDeletePrompt.TrySetResult(true);
#pragma warning disable VSTHRD003
        await delete.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003
        releaseSearch.TrySetResult(new ThreadSearchResult
        {
            Results = [new ThreadSearchHit
            {
                Thread = new ThreadSummary { Id = "stale-history-result", Preview = "Stale search result" },
                Snippet = "stale result from the previous view",
            }],
        });
#pragma warning disable VSTHRD003
        await search.WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore VSTHRD003

        Assert.AreEqual(ChatViewModel.AllConversationsScopeId, vm.SelectedThreadListScopeId);
        Assert.IsFalse(vm.ShowArchivedThreads);
        Assert.AreEqual(string.Empty, vm.SelectedThreadSectionId);
        Assert.AreEqual(string.Empty, vm.HistorySearchText);
        Assert.IsFalse(vm.IsHistoryDetailsExpanded);
        Assert.IsNull(vm.SelectedThreadRow);
        Assert.AreEqual("active-history", vm.SelectedThread?.Id,
            "Resetting the history view must not switch the conversation that is already open.");
        Assert.IsNull(vm.SelectedRevertTurnId);
        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount,
            "Reset invalidates an outstanding delete prompt before it can dispatch a mutation.");
        Assert.AreEqual(0, bridge.RevertThreadCallCount,
            "Reset does not dispatch a revert mutation.");
        Assert.AreEqual(0, vm.RelatedConversations.Count);
        Assert.AreEqual(string.Empty, vm.LinkedForkStatusText);
        Assert.IsTrue(vm.ThreadManagementStatusText.Contains("Nothing was deleted", StringComparison.Ordinal)
            || vm.ThreadManagementStatusText.Contains("削除されていません", StringComparison.Ordinal),
            "Reset invalidates the older modal result and explains that the conversation remains.");
        Assert.IsFalse(bridge.LastListThreadsRequest?.Archived ?? true);
        Assert.IsNull(bridge.LastListThreadsRequest?.SectionId);
        Assert.IsNull(bridge.LastListThreadsRequest?.SearchTerm);
        Assert.IsNull(bridge.LastListThreadsRequest?.WorkingDirectories);
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "stale-history-result"),
            "A late result from the canceled search must not repopulate the reset list.");
    }

    [TestMethod]
    public async Task HistorySectionsExposeAllOptionAndRefreshAfterSectionChange()
    {
        var bridge = new FakeWorkerBridge
        {
            ThreadSectionsResult = new ThreadSectionsResult
            {
                Sections = [new ThreadSectionInfo { Id = "section-inbox", Name = "Inbox" }],
            },
        };
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-sections", 1, 1));
        await RunCommandAsync(vm.ToggleHistoryCommand);
        Assert.AreEqual(string.Empty, vm.ThreadSections[0].Id);
        Assert.IsTrue(vm.ThreadSections[0].Name is "All sections" or "すべてのセクション");
        Assert.AreEqual("section-inbox", vm.ThreadSections[1].Id);

        int priorListCallsBeforeSectionSelection = bridge.ListThreadsCallCount;
        vm.SelectedThreadSectionId = "section-inbox";
        await WaitUntilAsync(() => bridge.LastListThreadsRequest?.SectionId == "section-inbox");
        Assert.IsTrue(bridge.ListThreadsCallCount > priorListCallsBeforeSectionSelection);
        int priorSectionsCalls = bridge.ListThreadSectionsCallCount;
        int priorListCalls = bridge.ListThreadsCallCount;
        bridge.ThreadSectionsResult = new ThreadSectionsResult
        {
            Sections =
            [
                new ThreadSectionInfo { Id = "section-inbox", Name = "Renamed inbox" },
                new ThreadSectionInfo { Id = "section-done", Name = "Done" },
            ],
        };
        await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
        {
            Value = new ThreadHistoryChangedEvent { ThreadId = "thread-inbox", SectionId = "section-inbox", ChangeKind = "thread/section/changed" },
            StatePartitionFingerprint = "history-sections",
            OwnerGeneration = 1,
            ConnectionGeneration = 1,
        });
        await WaitUntilAsync(() => bridge.ListThreadSectionsCallCount > priorSectionsCalls
            && bridge.ListThreadsCallCount > priorListCalls);
        Assert.AreEqual("Renamed inbox", vm.ThreadSections.Single(section => section.Id == "section-inbox").Name);
        Assert.AreEqual(3, vm.ThreadSections.Count);
        Assert.AreEqual("section-inbox", bridge.LastListThreadsRequest?.SectionId);
    }

    [TestMethod]
    public async Task DeleteAndRevertCommandsAreBlockedForAnActiveTurn()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        WorkerStatus status = OwnerStatus("history-active-turn", 1, 1);
        status.State = WorkerConnectionState.Busy;
        status.ThreadId = "thread-active";
        status.TurnId = "turn-active";
        await bridge.PublishStateAsync(status);
        vm.SelectedThread = new ThreadSummary { Id = "thread-active", Preview = "Active conversation" };
        typeof(ChatViewModel).GetProperty(nameof(ChatViewModel.IsThreadJoined))!
            .GetSetMethod(nonPublic: true)!.Invoke(vm, [true]);
        vm.ThreadTurns.Add(new ThreadTurnOptionViewModel("turn-before", "Turn turn-bef · completed"));
        vm.SelectedRevertTurnId = "turn-before";

        await RunCommandAsync(vm.DeleteThreadCommand);
        await RunCommandAsync(vm.RevertThreadCommand);

        Assert.IsFalse(vm.IsThreadMutationConfirmationOpen);
        Assert.AreEqual(0, bridge.DeleteThreadCallCount);
        Assert.AreEqual(0, bridge.RevertThreadCallCount);
    }

    [TestMethod]
    public async Task SearchCompletionAndPartialsFromAnOldOwnerAreIgnored()
    {
        var completion = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD003
        var bridge = new FakeWorkerBridge { SearchThreadsHandler = (_, _) => completion.Task };
#pragma warning restore VSTHRD003
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-stale-search", 1, 1));
        vm.HistorySearchText = "first";
        Task search = RunCommandAsync(vm.SearchHistoryCommand);
        await WaitUntilAsync(() => bridge.LastThreadSearchRequest is not null);
        ThreadSearchRequest request = bridge.LastThreadSearchRequest!;
        await bridge.PublishStateAsync(OwnerStatus("history-stale-search-next-owner", 2, 2));
        completion.SetResult(new ThreadSearchResult { Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "stale-owner", Preview = "Stale owner" }, Snippet = "stale" }] });
        await search;
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "stale-owner"));
        await bridge.RaiseThreadSearchPartialAsync(new WorkerNotification<ThreadSearchPartialEvent>
        {
            Value = new ThreadSearchPartialEvent { RequestId = request.RequestId!, Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "stale-partial" } }] },
            StatePartitionFingerprint = request.StatePartitionFingerprint,
            OwnerGeneration = request.OwnerGeneration,
            ConnectionGeneration = request.ConnectionGeneration,
        });
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "stale-partial"));
    }

    [TestMethod]
    public async Task SearchResultWithMismatchedOwnerScopeIsDropped()
    {
        var bridge = new FakeWorkerBridge
        {
            PreserveThreadManagementResultOwner = true,
            SearchThreadsHandler = (_, _) => Task.FromResult(new ThreadSearchResult
            {
                Results = [new ThreadSearchHit { Thread = new ThreadSummary { Id = "wrong-owner-hit", Preview = "Wrong owner" } }],
                StatePartitionFingerprint = "different-partition",
                OwnerGeneration = 90,
                ConnectionGeneration = 91,
            }),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-owner-result", 1, 1));
        vm.HistorySearchText = "needle";

        await RunCommandAsync(vm.SearchHistoryCommand);

        Assert.AreEqual(1, bridge.SearchThreadsCallCount);
        Assert.IsFalse(vm.ThreadRows.Any(row => row.Id == "wrong-owner-hit"));
    }

    [TestMethod]
    public async Task SectionChangeDoesNotClearTheSelectedConversation()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-section-selection", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-selected", Preview = "Selected conversation" };

        await bridge.RaiseThreadHistoryChangedAsync(new WorkerNotification<ThreadHistoryChangedEvent>
        {
            Value = new ThreadHistoryChangedEvent
            {
                ThreadId = "thread-selected",
                SectionId = "section-inbox",
                ChangeKind = "thread/section/changed",
            },
            StatePartitionFingerprint = "history-section-selection",
            OwnerGeneration = 1,
            ConnectionGeneration = 1,
        });

        Assert.AreEqual("thread-selected", vm.SelectedThread?.Id);
    }

    [TestMethod]
    public async Task StaleUnsupportedSearchCannotEnableFallbackForReplacementSearch()
    {
        var firstSearchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSearch = new TaskCompletionSource<ThreadSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int searchCalls = 0;
        var bridge = new FakeWorkerBridge
        {
            SearchThreadsHandler = async (_, _) =>
            {
                if (Interlocked.Increment(ref searchCalls) == 1)
                {
                    firstSearchStarted.TrySetResult();
#pragma warning disable VSTHRD003
                    return await releaseFirstSearch.Task;
#pragma warning restore VSTHRD003
                }

                return new ThreadSearchResult();
            },
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        await bridge.PublishStateAsync(OwnerStatus("history-replacement-search", 1, 1));
        vm.HistorySearchText = "first term";
        Task firstSearch = vm.SearchHistoryAsync();
        await firstSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.HistorySearchText = "replacement term";
        await RunCommandAsync(vm.SearchHistoryCommand);
        releaseFirstSearch.TrySetResult(new ThreadSearchResult { IsSupported = false });
#pragma warning disable VSTHRD003
        await firstSearch;
#pragma warning restore VSTHRD003

        Assert.IsFalse(bridge.ThreadListRequests.Any(request => request.SearchTerm is "first term" or "replacement term"),
            "Neither the canceled search nor its replacement should issue a title-filter fallback.");
    }

    [TestMethod]
    public async Task SelectedParentConversationCannotBeDeletedWhenForkListReturnsChildren()
    {
        var bridge = new FakeWorkerBridge
        {
            ForkThreadHandler = (request, _) => Task.FromResult(new ForkThreadResult
            {
                RelatedThreads = request.ThreadId == "thread-parent"
                    ? [new ThreadSummary { Id = "thread-child", LinkedParentThreadId = request.ThreadId }]
                    : [],
            }),
        };
        using var vm = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { ExperimentalApiEnabled = true }));
        WorkerStatus status = OwnerStatus("history-attached-threads", 1, 1);
        status.FeatureTier = CodexFeatureTier.Baseline;

        await bridge.PublishStateAsync(status);
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent" };
        await WaitUntilAsync(() => HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));

        Assert.IsFalse(vm.CanDeleteSelectedThread, "A selected parent with linked children must not be deletable.");
        ForkThreadRequest selectedCheck = bridge.ForkThreadRequests.Single();
        Assert.AreEqual("thread-parent", selectedCheck.ThreadId,
            "Deletion safety should inspect only the selected conversation.");
        Assert.IsTrue(selectedCheck.ListLinkedForks);
        Assert.IsFalse(selectedCheck.CreateLinkedFork);
    }

    [TestMethod]
    public async Task AChildDiscoveredAfterTheParentCheckImmediatelyBlocksDeletion()
    {
        var bridge = new FakeWorkerBridge();
        using var vm = new ChatViewModel(bridge, autoConnect: false, settingsStore: new MemorySettingsStore(new ExtensionSettings()));
        await bridge.PublishStateAsync(OwnerStatus("history-delete-child-discovered", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-parent" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);

        vm.TrackLinkedForkRelationship(new ThreadSummary
        {
            Id = "thread-child",
            LinkedParentThreadId = "thread-parent",
        });

        Assert.IsFalse(vm.CanDeleteSelectedThread, "A newly observed child must invalidate a prior empty check immediately.");
        Assert.IsTrue(HasLinkedChildDeleteBlocker(vm.ThreadManagementDeleteUnavailableText));
    }

    [TestMethod]
    public async Task DeleteCompletionDoesNotClearAConversationSelectedWhileTheRequestWasPending()
    {
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource<ThreadMutationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeWorkerBridge
        {
            ListThreadsHandler = (_, _) => Task.FromResult(new ThreadPage
            {
                Threads = [new ThreadSummary { Id = "thread-other", Preview = "Other conversation" }],
            }),
            DeleteThreadHandler = async (_, _) =>
            {
                deleteStarted.TrySetResult();
#pragma warning disable VSTHRD003
                return await releaseDelete.Task;
#pragma warning restore VSTHRD003
            },
        };
        using var vm = CreateChatViewModelForDeleteTests(bridge);
        await bridge.PublishStateAsync(OwnerStatus("history-selection-race", 1, 1));
        vm.SelectedThread = new ThreadSummary { Id = "thread-delete-target", Preview = "Delete target" };
        await WaitUntilAsync(() => vm.CanDeleteSelectedThread);
        Task delete = RunCommandAsync(vm.DeleteThreadCommand);
        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SelectedThread = new ThreadSummary { Id = "thread-other", Preview = "Other conversation" };
        releaseDelete.TrySetResult(new ThreadMutationResult { Succeeded = true });
#pragma warning disable VSTHRD003
        await delete;
#pragma warning restore VSTHRD003

        Assert.AreEqual("thread-other", vm.SelectedThread?.Id);
    }

    private static bool HasLinkedChildDeleteBlocker(string text)
        => text.Contains("linked child", StringComparison.OrdinalIgnoreCase)
            || text.Contains("子会話", StringComparison.Ordinal);

    private static bool HasForkCheckFailureBlocker(string text)
        => text.Contains("could not be verified", StringComparison.OrdinalIgnoreCase)
            || text.Contains("確認できない", StringComparison.Ordinal)
            || text.Contains("確認できません", StringComparison.Ordinal);

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (int attempt = 0; attempt < 100 && !predicate(); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(predicate(), "The expected asynchronous UI state was not reached.");
    }
}
