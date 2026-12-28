using System.Text;
using System.Text.Json;
using System.IO;
using Codex.VisualStudio.Contracts;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace Codex.VisualStudio.Extension;

internal static class IdeContextCaptureService
{
    public const int MaximumReferencedFiles = 10;
    public const int MaximumSelectionBytes = 32 * 1024;

    public static async Task<IdeContextInfo?> CaptureAsync(
        string? workspaceRoot,
        IClientContext? clientContext,
        CancellationToken cancellationToken,
        string? workspaceFilePath = null)
    {
        if (!TryGetWorkspaceRoot(workspaceRoot, out string? normalizedRoot))
        {
            return null;
        }

        if (clientContext is null)
        {
            return Build(normalizedRoot, null, null, null, workspaceFilePath);
        }

        ITextViewSnapshot? activeView;
        string? activeDocumentPath = null;
        string? selectionText = null;
        string? selectedPath;
        try
        {
            activeView = await clientContext.GetActiveTextViewAsync(cancellationToken).ConfigureAwait(false);
            if (activeView is not null)
            {
                activeDocumentPath = activeView.FilePath;
                if (!activeView.Selection.IsEmpty)
                {
                    selectionText = activeView.Selection.Extent.ToString();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("IDE context capture failed", ex);
        }

        try
        {
            selectedPath = GetSelectedWorkspacePathFromShellContext(clientContext[ClientContextCategory.Shell]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ExtensionDiagnostics.Write("IDE selection capture failed", ex);
            selectedPath = null;
        }

        return Build(
            normalizedRoot,
            activeDocumentPath,
            selectedPath,
            selectionText,
            workspaceFilePath);
    }

    internal static string? GetSelectedWorkspacePathFromShellContext(string? shellContext)
    {
        if (string.IsNullOrWhiteSpace(shellContext))
        {
            return null;
        }

        using JsonDocument shell = JsonDocument.Parse(shellContext);
        return shell.RootElement.TryGetProperty(ClientContextKey.Shell.ActiveSelectionPath.ToString(), out JsonElement selectedPath)
            && selectedPath.ValueKind == JsonValueKind.String
                ? selectedPath.GetString()
                : null;
    }

    internal static IdeContextInfo? Build(
        string workspaceRoot,
        string? activeDocumentPath,
        string? selectedFilePath,
        string? selectionText,
        string? workspaceFilePath = null)
    {
        string? activePath = NormalizeWorkspaceFile(workspaceRoot, activeDocumentPath);
        string? normalizedWorkspaceFile = NormalizeExistingWorkspaceFile(workspaceRoot, workspaceFilePath);
        string? selectedPath = NormalizeWorkspaceFile(workspaceRoot, selectedFilePath);
        var references = new List<string>(capacity: 2);
        if (normalizedWorkspaceFile is not null
            && !string.Equals(normalizedWorkspaceFile, activePath, StringComparison.OrdinalIgnoreCase))
        {
            references.Add(normalizedWorkspaceFile);
        }

        if (selectedPath is not null
            && !string.Equals(selectedPath, activePath, StringComparison.OrdinalIgnoreCase)
            && !references.Contains(selectedPath, StringComparer.OrdinalIgnoreCase))
        {
            references.Add(selectedPath);
        }

        string? boundedSelection = activePath is null || string.IsNullOrEmpty(selectionText)
            ? null
            : TruncateUtf8(selectionText, MaximumSelectionBytes);

        if (activePath is null && references.Count == 0 && boundedSelection is null)
        {
            return null;
        }

        return new IdeContextInfo
        {
            ActiveDocumentPath = activePath,
            ReferencedFilePaths = references.Take(MaximumReferencedFiles).ToArray(),
            SelectionFilePath = boundedSelection is null ? null : activePath,
            SelectionText = boundedSelection,
        };
    }

    internal static string TruncateUtf8(string value, int maximumBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maximumBytes)
        {
            return value;
        }

        int bytes = 0;
        int characters = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maximumBytes)
            {
                break;
            }

            bytes += runeBytes;
            characters += rune.Utf16SequenceLength;
        }

        return value[..characters];
    }

    private static bool TryGetWorkspaceRoot(string? workspaceRoot, out string normalizedRoot)
    {
        normalizedRoot = string.Empty;
        if (!LocalPath.TryCreate(workspaceRoot, out LocalPath root))
        {
            return false;
        }

        normalizedRoot = root.Value;
        return Directory.Exists(normalizedRoot);
    }

    private static string? NormalizeWorkspaceFile(string workspaceRoot, string? candidatePath)
    {
        if (!LocalPath.TryCreate(workspaceRoot, out LocalPath localRoot)
            || !LocalPath.TryCreate(candidatePath, out LocalPath localPath))
        {
            return null;
        }

        // Use the same component-aware mapper as remote requests. The same-root target keeps this
        // local-only capture in LocalPath space while rejecting sibling-prefix and traversal paths.
        var mapper = new RemotePathMapper(localRoot, ServerPath.Create(localRoot.Value));
        return mapper.TryMapLocalToServer(localPath, out _)
            ? localPath.Value
            : null;
    }

    private static string? NormalizeExistingWorkspaceFile(string workspaceRoot, string? candidatePath)
    {
        string? normalizedPath = NormalizeWorkspaceFile(workspaceRoot, candidatePath);
        return normalizedPath is not null && File.Exists(normalizedPath)
            ? normalizedPath
            : null;
    }
}
