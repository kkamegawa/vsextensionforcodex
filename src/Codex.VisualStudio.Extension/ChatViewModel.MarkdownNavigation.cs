using System.IO;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.RpcContracts.OpenDocument;
using Microsoft.VisualStudio.RpcContracts.Utilities;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private long markdownNavigationGeneration;

    private void CaptureMessageFileEnvironment(
        ConversationEvent value,
        WorkerNotification<ConversationEvent> notification)
    {
        if (value.Kind == ConversationEventKind.ItemStarted
            && value.IsAgentMessage
            && value.FileEnvironment is not null
            && TryCreateMessageEnvironmentKey(notification, value, includeItemId: true, out string itemKey))
        {
            if (pendingMessageFileEnvironmentOverflowed)
            {
                return;
            }

            if (!pendingMessageFileEnvironments.ContainsKey(itemKey)
                && pendingMessageFileEnvironments.Count >= 256)
            {
                // Do not evict an older start silently. Once a bounded snapshot table overflows,
                // later completions stay non-navigable until this connection owner is reset.
                pendingMessageFileEnvironmentOverflowed = true;
                pendingMessageFileEnvironments.Clear();
                pendingMessageFileEnvironmentOrder.Clear();
                return;
            }

            if (!pendingMessageFileEnvironments.ContainsKey(itemKey))
            {
                pendingMessageFileEnvironmentOrder.Enqueue(itemKey);
            }

            pendingMessageFileEnvironments[itemKey] = CloneMessageFileEnvironment(value.FileEnvironment)!;
            return;
        }

        if (value.Kind == ConversationEventKind.ItemCompleted
            && value.IsAgentMessage
            && TryCreateMessageEnvironmentKey(notification, value, includeItemId: true, out itemKey))
        {
            if (pendingMessageFileEnvironments.Remove(itemKey, out MessageFileEnvironment? startedEnvironment))
            {
                value.FileEnvironment = MergeMessageFileEnvironments(startedEnvironment, value.FileEnvironment);
            }

            if (pendingMessageFileEnvironmentOverflowed)
            {
                value.FileEnvironment = new MessageFileEnvironment { IsValid = false };
            }

            TrimPendingMessageFileEnvironmentOrder();
            return;
        }

        if (value.Kind == ConversationEventKind.TurnCompleted
            && TryCreateMessageEnvironmentKey(notification, value, includeItemId: false, out string turnPrefix))
        {
            foreach (string key in pendingMessageFileEnvironments.Keys
                         .Where(key => key.StartsWith(turnPrefix, StringComparison.Ordinal))
                         .ToArray())
            {
                pendingMessageFileEnvironments.Remove(key);
            }

            TrimPendingMessageFileEnvironmentOrder();
        }
    }

    private void TrimPendingMessageFileEnvironmentOrder()
    {
        int queuedCount = pendingMessageFileEnvironmentOrder.Count;
        for (int index = 0; index < queuedCount; index++)
        {
            string key = pendingMessageFileEnvironmentOrder.Dequeue();
            if (pendingMessageFileEnvironments.ContainsKey(key))
            {
                pendingMessageFileEnvironmentOrder.Enqueue(key);
            }
        }
    }

    private static bool TryCreateMessageEnvironmentKey(
        WorkerNotification<ConversationEvent> notification,
        ConversationEvent value,
        bool includeItemId,
        out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(value.ThreadId)
            || string.IsNullOrWhiteSpace(value.TurnId)
            || (includeItemId && string.IsNullOrWhiteSpace(value.ItemId)))
        {
            return false;
        }

        IEnumerable<string> values =
        [
            notification.StatePartitionFingerprint ?? string.Empty,
            notification.OwnerGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            notification.ConnectionGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            value.ThreadId!,
            value.TurnId!,
        ];
        if (includeItemId)
        {
            values = values.Append(value.ItemId!);
        }

        key = string.Concat(values.Select(static part => string.Concat(
            part.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ":",
            part)));
        return true;
    }

    private MarkdownActionViewModel CreateMarkdownAction(MarkdownActionDescriptor descriptor)
        => new(descriptor, action => ExecuteMarkdownActionAsync(action, SelectedThread?.Id, SelectedThread?.Cwd));

    private void UpdateSearchSnippetActions(ThreadHistoryRowViewModel row, string? snippet)
    {
        IReadOnlyList<MarkdownActionViewModel> actions = markdown
            .ToBlocks(snippet ?? string.Empty)
            .SelectMany(static block => block.Actions)
            .Take(10)
            .Select(action => new MarkdownActionViewModel(
                action.Descriptor,
                descriptor => ExecuteMarkdownActionAsync(descriptor, row.Id, row.Thread.Cwd)))
            .ToArray();
        row.UpdateSearchSnippetActions(actions);
    }

    private SafeMarkdownRenderResult RenderConversationText(
        string text,
        bool allowActions,
        string? sourceThreadId = null,
        string? sourceCwd = null,
        MessageFileEnvironment? fileEnvironment = null)
    {
        SafeMarkdownRenderResult rendered = allowActions
            ? markdown.ToSafeTextAndBlocks(text)
            : new SafeMarkdownService().ToSafeTextAndBlocks(text);
        if (!allowActions || rendered.Blocks.All(static block => block.Actions.Count == 0))
        {
            return rendered;
        }

        string? threadId = sourceThreadId ?? SelectedThread?.Id;
        string? cwd = fileEnvironment?.Cwd ?? sourceCwd ?? ResolveThreadCwd(threadId) ?? SelectedThread?.Cwd;
        ChatBlockViewModel[] blocks = rendered.Blocks.Select(block =>
        {
            var scoped = new ChatBlockViewModel();
            scoped.CopyFrom(block);
            scoped.Actions.Clear();
            foreach (MarkdownActionViewModel action in block.Actions)
            {
                if (action.Descriptor.Kind == MarkdownActionKind.FileCitation
                    && !TryResolveCitationPath(
                        action.Descriptor.Target,
                        threadId,
                        cwd,
                        fileEnvironment,
                        out _,
                        out _))
                {
                    continue;
                }

                scoped.Actions.Add(new MarkdownActionViewModel(
                    action.Descriptor,
                    descriptor => ExecuteMarkdownActionAsync(descriptor, threadId, cwd, fileEnvironment)));
            }

            return scoped;
        }).ToArray();
        return rendered with { Blocks = blocks };
    }

    private string? ResolveThreadCwd(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return null;
        }

        if (SelectedThread is { } selected && string.Equals(selected.Id, threadId, StringComparison.Ordinal))
        {
            return selected.Cwd;
        }

        if (Threads.FirstOrDefault(thread => string.Equals(thread.Id, threadId, StringComparison.Ordinal)) is { } thread)
        {
            return thread.Cwd;
        }

        return FindThreadRow(threadId)?.Thread.Cwd;
    }

    private async Task ExecuteMarkdownActionAsync(
        MarkdownActionDescriptor action,
        string? sourceThreadId = null,
        string? sourceCwd = null,
        MessageFileEnvironment? fileEnvironment = null)
    {
        if (Status.State is not (WorkerConnectionState.Ready or WorkerConnectionState.Busy)
            || extensibility is null)
        {
            return;
        }

        OwnerSnapshot owner = CaptureOwnerSnapshot();
        long generation = Interlocked.Increment(ref markdownNavigationGeneration);
        long selectionGeneration = Interlocked.Read(ref selectedThreadGeneration);
        string? selectedThreadId = SelectedThread?.Id;
        try
        {
            if (action.Kind == MarkdownActionKind.Conversation)
            {
                await OpenConversationLinkAsync(action.Target, owner, generation, selectedThreadId, selectionGeneration).ConfigureAwait(false);
            }
            else if (action.Kind == MarkdownActionKind.FileCitation)
            {
                await OpenFileCitationAsync(
                    action,
                    owner,
                    sourceThreadId,
                    sourceCwd,
                    fileEnvironment,
                    selectedThreadId,
                    generation,
                    selectionGeneration).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ExtensionDiagnostics.Write("Markdown navigation failed", exception);
        }
    }

    private async Task OpenConversationLinkAsync(
        string threadId,
        OwnerSnapshot owner,
        long generation,
        string? selectedThreadId,
        long selectionGeneration)
    {
        if (!MarkdownNavigationParser.TryParseConversationTarget($"codex://threads/{threadId}", out string validatedId))
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var chain = new List<ThreadSummary>();
        string currentId = validatedId;
        for (int depth = 0; depth < 64; depth++)
        {
            if (!seen.Add(currentId) || !IsCurrentOwner(owner))
            {
                return;
            }

            ThreadReadResult read = await bridge.ReadThreadAsync(
                StampOwner(new ReadThreadRequest { ThreadId = currentId }, owner),
                lifetime.Token).ConfigureAwait(false);
            if (!IsCurrentOwner(owner)
                || !MatchesOwner(read, owner)
                || read.Thread is null
                || !string.Equals(read.Thread.Id, currentId, StringComparison.Ordinal))
            {
                return;
            }

            chain.Add(read.Thread);
            if (string.IsNullOrWhiteSpace(read.Thread.ParentThreadId))
            {
                break;
            }

            if (!MarkdownNavigationParser.TryParseConversationTarget(
                    $"codex://threads/{read.Thread.ParentThreadId}",
                    out currentId))
            {
                return;
            }

            if (depth == 63)
            {
                return;
            }
        }

        if (chain.Count == 0 || !string.IsNullOrWhiteSpace(chain[^1].ParentThreadId) || !IsCurrentOwner(owner))
        {
            return;
        }

        HashSet<string>? archivedThreadIds = await ReadArchivedThreadIdsAsync(chain, owner, lifetime.Token).ConfigureAwait(false);
        if (archivedThreadIds is null || !IsCurrentOwner(owner))
        {
            return;
        }

        ThreadSummary target = chain[0];
        await OnUiAsync(() =>
        {
            if (!IsCurrentOwner(owner)
                || !string.Equals(SelectedThread?.Id, selectedThreadId, StringComparison.Ordinal)
                || selectionGeneration != Interlocked.Read(ref selectedThreadGeneration)
                || generation != Volatile.Read(ref markdownNavigationGeneration))
            {
                return;
            }

            if (!IsInHistoryScope(target))
            {
                IsHistoryOpen = true;
                HistoryStatusText = IsJapaneseUi
                    ? "この会話は現在のソリューションの履歴に含まれていません。表示範囲を「すべて」に切り替えてください。"
                    : "This conversation is outside the current solution history. Switch the scope to All to find it.";
                return;
            }

            // Resolve every parent before changing selection. A missing or inaccessible parent
            // therefore leaves the current conversation and its draft untouched.
            foreach (ThreadSummary summary in chain.AsEnumerable().Reverse())
            {
                if (!IsInHistoryScope(summary))
                {
                    continue;
                }

                int existingIndex = -1;
                for (int index = 0; index < Threads.Count; index++)
                {
                    if (string.Equals(Threads[index].Id, summary.Id, StringComparison.Ordinal))
                    {
                        existingIndex = index;
                        break;
                    }
                }

                if (existingIndex < 0)
                {
                    summary.Archived = archivedThreadIds.Contains(summary.Id);
                    Threads.Insert(0, summary);
                }
                else
                {
                    summary.Archived = archivedThreadIds.Contains(summary.Id);
                    Threads[existingIndex] = summary;
                }
            }

            SelectedThread = Threads.FirstOrDefault(thread => string.Equals(thread.Id, target.Id, StringComparison.Ordinal));
            IsHistoryOpen = true;
        }).ConfigureAwait(false);
    }

    private async Task<HashSet<string>?> ReadArchivedThreadIdsAsync(
        IReadOnlyCollection<ThreadSummary> linkedThreads,
        OwnerSnapshot owner,
        CancellationToken cancellationToken)
    {
        var linkedIds = linkedThreads
            .Select(static thread => thread.Id)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var archivedIds = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        // thread/read does not include archive state. Read the bounded archived list so linked
        // conversations absent from the current history view retain the correct action state.
        for (int pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            ThreadPage page = await bridge.ListThreadsAsync(
                StampOwner(new ListThreadsRequest { Cursor = cursor, Archived = true }, owner),
                cancellationToken).ConfigureAwait(false);
            if (!IsCurrentOwner(owner) || !MatchesOwner(page, owner))
            {
                return null;
            }

            foreach (ThreadSummary archivedThread in page.Threads)
            {
                if (linkedIds.Contains(archivedThread.Id))
                {
                    archivedIds.Add(archivedThread.Id);
                }
            }

            cursor = page.NextCursor;
            if (string.IsNullOrWhiteSpace(cursor))
            {
                return archivedIds;
            }

            if (!seenCursors.Add(cursor))
            {
                return null;
            }
        }

        // If pagination is still active, absence from the partial snapshot cannot prove that a
        // linked thread is not archived. Leave the current conversation untouched in that case.
        return null;
    }

    private async Task OpenFileCitationAsync(
        MarkdownActionDescriptor action,
        OwnerSnapshot owner,
        string? sourceThreadId,
        string? sourceCwd,
        MessageFileEnvironment? fileEnvironment,
        string? selectedThreadId,
        long generation,
        long selectionGeneration)
    {
        if (action.StartLine <= 0 || action.EndLine < action.StartLine || !IsCurrentOwner(owner)
            || !TryResolveCitationPath(
                action.Target,
                sourceThreadId,
                sourceCwd,
                fileEnvironment,
                out LocalPath localRoot,
                out LocalPath localPath))
        {
            return;
        }

        var file = new ArtifactActionResult { Success = true, LocalPath = localPath.Value };
        var uri = new Uri(ArtifactFileActions.ValidateResultPath(file, localRoot), UriKind.Absolute);
        var document = await extensibility!.Documents().OpenTextDocumentAsync(uri, lifetime.Token).ConfigureAwait(false);
        if (!IsCurrentOwner(owner)
            || generation != Volatile.Read(ref markdownNavigationGeneration)
            || selectionGeneration != Interlocked.Read(ref selectedThreadGeneration)
            || !string.Equals(SelectedThread?.Id, selectedThreadId, StringComparison.Ordinal)
            || !TryResolveCitationPath(
                action.Target,
                sourceThreadId,
                sourceCwd,
                fileEnvironment,
                out LocalPath currentLocalRoot,
                out LocalPath currentLocalPath)
            || !localRoot.Equals(currentLocalRoot)
            || !localPath.Equals(currentLocalPath)
            || action.EndLine > document.Lines.Count)
        {
            return;
        }

        var selection = new Microsoft.VisualStudio.RpcContracts.Utilities.Range(
            action.StartLine - 1,
            0,
            action.EndLine - 1,
            document.Lines[action.EndLine - 1].Text.Length);
        var options = new OpenDocumentOptions(
            selection,
            selection,
            EnsureRangeVisibleOptions.None,
            isPreview: false,
            activate: true,
            logicalView: null,
            projectId: null,
            editorType: null);
        // Revalidate the physical path immediately before the range-aware open. The document
        // snapshot above supplies the current editor lines, including unsaved edits.
        string validatedPath = ArtifactFileActions.ValidateResultPath(file, localRoot);
        if (!IsCurrentOwner(owner)
            || generation != Volatile.Read(ref markdownNavigationGeneration)
            || selectionGeneration != Interlocked.Read(ref selectedThreadGeneration)
            || !string.Equals(SelectedThread?.Id, selectedThreadId, StringComparison.Ordinal))
        {
            return;
        }

        await extensibility!.Documents().OpenTextDocumentAsync(
            new Uri(validatedPath, UriKind.Absolute),
            options,
            lifetime.Token).ConfigureAwait(false);
    }

    private bool TryResolveCitationPath(
        string citationPath,
        string? sourceThreadId,
        string? sourceCwd,
        MessageFileEnvironment? fileEnvironment,
        out LocalPath localRoot,
        out LocalPath localPath)
    {
        bool isRemote = Status.Target?.Kind == ConnectionTargetKind.Remote;
        string? localRootValue = workingDirectory;
        string? serverRoot = null;
        if (isRemote)
        {
            RemoteConnectionProfile[] profiles = settings.RemoteProfiles
                .Where(item => string.Equals(item.Name, connectedProfileName, StringComparison.Ordinal))
                .ToArray();
            if (profiles.Length != 1)
            {
                localRootValue = null;
            }
            else
            {
                localRootValue = profiles[0].LocalRoot;
                serverRoot = profiles[0].ServerRoot;
            }
        }

        string? threadCwd = sourceCwd ?? ResolveThreadCwd(sourceThreadId) ?? SelectedThread?.Cwd;
        return TryResolveCitationPathForEnvironment(
            citationPath,
            fileEnvironment,
            isRemote,
            localRootValue,
            serverRoot,
            threadCwd,
            out localRoot,
            out localPath);
    }

    internal static bool TryResolveCitationPathForEnvironment(
        string citationPath,
        MessageFileEnvironment? fileEnvironment,
        bool isRemote,
        string? localRootValue,
        string? serverRootValue,
        string? legacyThreadCwd,
        out LocalPath localRoot,
        out LocalPath localPath)
    {
        localRoot = null!;
        localPath = null!;
        if (!LocalPath.TryCreate(localRootValue, out LocalPath root)
            || (fileEnvironment is not null
                && (!fileEnvironment.IsValid || !isRemote || fileEnvironment.WorkspaceRoots is null)))
        {
            return false;
        }

        localRoot = root;
        if (isRemote)
        {
            if (!ServerPath.TryCreate(serverRootValue, out ServerPath serverRoot))
            {
                return false;
            }

            var mapper = new RemotePathMapper(root, serverRoot);
            if (fileEnvironment is null
                && ServerPath.TryCreate(citationPath, out ServerPath legacyAbsoluteServerPath)
                && legacyAbsoluteServerPath.Family == serverRoot.Family)
            {
                // Preserve the legacy absolute-path route. It does not depend on thread cwd.
                return mapper.TryMapServerToLocal(legacyAbsoluteServerPath, out localPath);
            }

            ServerPath baseDirectory;
            if (fileEnvironment is null)
            {
                if (!TryMapRemoteThreadWorkingDirectory(mapper, serverRoot, legacyThreadCwd, out baseDirectory))
                {
                    return false;
                }
            }
            else
            {
                // fileEnvironment identifies the executor that wrote this message. Stable
                // app-server APIs do not expose a trusted current executor identity, so this
                // configured server/local root is the only mapping authority; identical paths
                // on separate executors can therefore remain indistinguishable.
                ServerPath? recordedBase = null;
                if (fileEnvironment.Cwd is not null)
                {
                    if (!ServerPath.TryCreate(fileEnvironment.Cwd, out ServerPath cwd))
                    {
                        return false;
                    }

                    recordedBase = cwd;
                }
                else if (fileEnvironment.WorkspaceRoots is { Count: 1 }
                    && ServerPath.TryCreate(fileEnvironment.WorkspaceRoots[0], out ServerPath onlyRoot))
                {
                    recordedBase = onlyRoot;
                }

                if (recordedBase is null
                    || recordedBase.Family != serverRoot.Family
                    || !mapper.TryMapServerToLocal(recordedBase, out _))
                {
                    return false;
                }

                baseDirectory = recordedBase;
            }

            ServerPath serverPath;
            if (ServerPath.TryCreate(citationPath, out ServerPath absoluteServerPath)
                && absoluteServerPath.Family == serverRoot.Family)
            {
                serverPath = absoluteServerPath;
            }
            else if (!TryCombineServerPath(baseDirectory, citationPath, out serverPath))
            {
                return false;
            }

            return mapper.TryMapServerToLocal(serverPath, out localPath);
        }

        if (LocalPath.TryCreate(citationPath, out LocalPath absoluteLocalPath))
        {
            localPath = absoluteLocalPath;
        }
        else
        {
            if (Path.IsPathRooted(citationPath) || citationPath.IndexOfAny(['\0', ':']) >= 0)
            {
                return false;
            }

            string baseDirectory = root.Value;
            if (LocalPath.TryCreate(legacyThreadCwd, out LocalPath threadDirectory))
            {
                var mapper = new RemotePathMapper(root, ServerPath.Create(root.Value));
                if (mapper.TryMapLocalToServer(threadDirectory, out _))
                {
                    baseDirectory = threadDirectory.Value;
                }
            }

            string combined;
            try
            {
                combined = Path.GetFullPath(Path.Combine(baseDirectory, citationPath));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            if (!LocalPath.TryCreate(combined, out localPath))
            {
                return false;
            }
        }

        var localMapper = new RemotePathMapper(root, ServerPath.Create(root.Value));
        return localMapper.TryMapLocalToServer(localPath, out _);
    }

    internal static bool TryMapRemoteThreadWorkingDirectory(
        RemotePathMapper mapper,
        ServerPath serverRoot,
        string? threadWorkingDirectory,
        out ServerPath serverDirectory)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        ArgumentNullException.ThrowIfNull(serverRoot);
        serverDirectory = serverRoot;
        if (string.IsNullOrWhiteSpace(threadWorkingDirectory))
        {
            return true;
        }

        return LocalPath.TryCreate(threadWorkingDirectory, out LocalPath localDirectory)
            && mapper.TryMapLocalToServer(localDirectory, out serverDirectory);
    }

    private static bool TryCombineServerPath(ServerPath root, string relativePath, out ServerPath combined)
    {
        combined = null!;
        if (string.IsNullOrWhiteSpace(relativePath)
            || Path.IsPathRooted(relativePath)
            || relativePath.IndexOfAny(['\0', ':']) >= 0)
        {
            return false;
        }

        char separator = root.Family == PathFamily.Posix ? '/' : '\\';
        string relative = string.Join(separator, relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
        if (relative.Length == 0)
        {
            return false;
        }

        string prefix = root.Value.TrimEnd('/', '\\');
        return ServerPath.TryCreate(string.Concat(prefix, separator, relative), out combined);
    }

    internal static MessageFileEnvironment? MergeMessageFileEnvironments(
        MessageFileEnvironment? earlier,
        MessageFileEnvironment? later)
    {
        if (earlier is null)
        {
            return CloneMessageFileEnvironment(later);
        }

        if (later is null)
        {
            return CloneMessageFileEnvironment(earlier);
        }

        if (!earlier.IsValid || !later.IsValid
            || (earlier.EnvironmentId is not null
                && later.EnvironmentId is not null
                && !string.Equals(earlier.EnvironmentId, later.EnvironmentId, StringComparison.Ordinal))
            || !TryMergeServerPath(earlier.Cwd, later.Cwd, out string? cwd)
            || !TryMergeWorkspaceRoots(earlier.WorkspaceRoots, later.WorkspaceRoots, out IReadOnlyList<string> workspaceRoots))
        {
            return new MessageFileEnvironment { IsValid = false };
        }

        return new MessageFileEnvironment
        {
            EnvironmentId = later.EnvironmentId ?? earlier.EnvironmentId,
            Cwd = cwd,
            WorkspaceRoots = workspaceRoots,
            IsValid = true,
        };
    }

    private static MessageFileEnvironment? CloneMessageFileEnvironment(MessageFileEnvironment? source)
    {
        if (source is null)
        {
            return null;
        }

        return new MessageFileEnvironment
        {
            EnvironmentId = source.EnvironmentId,
            Cwd = source.Cwd,
            WorkspaceRoots = source.WorkspaceRoots?.ToArray() ?? [],
            IsValid = source.IsValid,
        };
    }

    private static bool TryMergeServerPath(string? earlier, string? later, out string? merged)
    {
        merged = null;
        if ((earlier is not null && !ServerPath.TryCreate(earlier, out _))
            || (later is not null && !ServerPath.TryCreate(later, out _)))
        {
            return false;
        }

        if (earlier is not null && later is not null)
        {
            if (!ServerPath.TryCreate(earlier, out ServerPath earlierPath)
                || !ServerPath.TryCreate(later, out ServerPath laterPath)
                || !string.Equals(earlierPath.IdentityValue, laterPath.IdentityValue, StringComparison.Ordinal))
            {
                return false;
            }

            merged = laterPath.Value;
            return true;
        }

        string? value = later ?? earlier;
        if (value is null)
        {
            return true;
        }

        if (!ServerPath.TryCreate(value, out ServerPath path))
        {
            return false;
        }

        merged = path.Value;
        return true;
    }

    private static bool TryMergeWorkspaceRoots(
        IReadOnlyList<string>? earlier,
        IReadOnlyList<string>? later,
        out IReadOnlyList<string> merged)
    {
        merged = [];
        if (!TryNormalizeWorkspaceRoots(earlier, out string[] earlierRoots)
            || !TryNormalizeWorkspaceRoots(later, out string[] laterRoots))
        {
            return false;
        }

        string[] earlierIdentities = earlierRoots
            .Select(static root => ServerPath.Create(root).IdentityValue)
            .OrderBy(static root => root, StringComparer.Ordinal)
            .ToArray();
        string[] laterIdentities = laterRoots
            .Select(static root => ServerPath.Create(root).IdentityValue)
            .OrderBy(static root => root, StringComparer.Ordinal)
            .ToArray();
        if (earlierRoots.Length > 0 && laterRoots.Length > 0
            && !earlierIdentities.SequenceEqual(laterIdentities, StringComparer.Ordinal))
        {
            return false;
        }

        merged = laterRoots.Length > 0 ? laterRoots : earlierRoots;
        return true;
    }

    private static bool TryNormalizeWorkspaceRoots(IReadOnlyList<string>? roots, out string[] normalized)
    {
        normalized = [];
        if (roots is null || roots.Count > 16)
        {
            return false;
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>(roots.Count);
        foreach (string? root in roots)
        {
            if (!ServerPath.TryCreate(root, out ServerPath path))
            {
                return false;
            }

            if (unique.Add(path.IdentityValue))
            {
                paths.Add(path.Value);
            }
        }

        normalized = paths.ToArray();
        return true;
    }

}
