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
        string? sourceCwd = null)
    {
        SafeMarkdownRenderResult rendered = allowActions
            ? markdown.ToSafeTextAndBlocks(text)
            : new SafeMarkdownService().ToSafeTextAndBlocks(text);
        if (!allowActions || rendered.Blocks.All(static block => block.Actions.Count == 0))
        {
            return rendered;
        }

        string? threadId = sourceThreadId ?? SelectedThread?.Id;
        string? cwd = sourceCwd ?? ResolveThreadCwd(threadId) ?? SelectedThread?.Cwd;
        ChatBlockViewModel[] blocks = rendered.Blocks.Select(block =>
        {
            var scoped = new ChatBlockViewModel();
            scoped.CopyFrom(block);
            scoped.Actions.Clear();
            foreach (MarkdownActionViewModel action in block.Actions)
            {
                scoped.Actions.Add(new MarkdownActionViewModel(
                    action.Descriptor,
                    descriptor => ExecuteMarkdownActionAsync(descriptor, threadId, cwd)));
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
        string? sourceCwd = null)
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
                await OpenFileCitationAsync(action, owner, sourceThreadId, sourceCwd, selectedThreadId, generation, selectionGeneration).ConfigureAwait(false);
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
        string? selectedThreadId,
        long generation,
        long selectionGeneration)
    {
        if (action.StartLine <= 0 || action.EndLine < action.StartLine || !IsCurrentOwner(owner)
            || !TryResolveCitationPath(action.Target, sourceThreadId, sourceCwd, out LocalPath localRoot, out LocalPath localPath))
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
        out LocalPath localRoot,
        out LocalPath localPath)
    {
        localRoot = null!;
        localPath = null!;
        string? localRootValue = workingDirectory;
        if (!LocalPath.TryCreate(localRootValue, out LocalPath root))
        {
            return false;
        }

        localRoot = root;
        if (Status.Target?.Kind == ConnectionTargetKind.Remote)
        {
            RemoteConnectionProfile? profile = settings.RemoteProfiles.FirstOrDefault(
                item => string.Equals(item.Name, connectedProfileName, StringComparison.Ordinal));
            if (profile is null
                || !LocalPath.TryCreate(profile.LocalRoot, out root)
                || !ServerPath.TryCreate(profile.ServerRoot, out ServerPath serverRoot))
            {
                return false;
            }

            localRoot = root;
            var mapper = new RemotePathMapper(root, serverRoot);
            ServerPath serverPath;
            if (ServerPath.TryCreate(citationPath, out ServerPath absoluteServerPath)
                && absoluteServerPath.Family == serverRoot.Family)
            {
                serverPath = absoluteServerPath;
            }
            else
            {
                string? threadCwd = sourceCwd ?? ResolveThreadCwd(sourceThreadId) ?? SelectedThread?.Cwd;
                if (!TryMapRemoteThreadWorkingDirectory(mapper, serverRoot, threadCwd, out ServerPath baseDirectory))
                {
                    return false;
                }

                if (!TryCombineServerPath(baseDirectory, citationPath, out serverPath))
                {
                    return false;
                }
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
            string? threadCwd = sourceCwd ?? ResolveThreadCwd(sourceThreadId) ?? SelectedThread?.Cwd;
            if (LocalPath.TryCreate(threadCwd, out LocalPath threadDirectory))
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

}
