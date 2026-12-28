using System.Runtime.InteropServices;
using Codex.VisualStudio.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Codex.VisualStudio.Worker;

/// <summary>Maps and reads only existing artifacts that remain physically inside the configured local root.</summary>
internal static partial class DailyUseArtifactFiles
{
    public static bool TryMapExistingFile(
        ServerPath serverPath,
        RemotePathMapper mapper,
        ILocalPathBoundary localPathBoundary,
        out LocalPath localPath)
    {
        localPath = null!;
        return serverPath is not null
            && mapper is not null
            && localPathBoundary is not null
            && mapper.TryMapServerToLocal(serverPath, localPathBoundary, out localPath, out _)
            && File.Exists(localPath.Value)
            && !Directory.Exists(localPath.Value);
    }

    public static async Task<bool> HasMatchingImageSignatureAsync(
        LocalPath localRoot,
        LocalPath localPath,
        ILocalPathBoundary localPathBoundary,
        string? mimeType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localRoot);
        ArgumentNullException.ThrowIfNull(localPath);
        ArgumentNullException.ThrowIfNull(localPathBoundary);
        if (!OperatingSystem.IsWindows()
            || mimeType is not ("image/png" or "image/jpeg"))
        {
            return false;
        }

        ImageFileInspection inspection = await InspectImageFileAsync(
            localRoot, localPath, localPathBoundary, mimeType, cancellationToken).ConfigureAwait(false);
        return inspection.IsStructurallyValid;
    }

    public static async Task<ArtifactPreviewInfo?> TryReadPreviewAsync(
        LocalPath localRoot,
        LocalPath localPath,
        ILocalPathBoundary localPathBoundary,
        string? mimeType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localRoot);
        ArgumentNullException.ThrowIfNull(localPath);
        ArgumentNullException.ThrowIfNull(localPathBoundary);
        ImageFileInspection inspection = await InspectImageFileAsync(
            localRoot, localPath, localPathBoundary, mimeType, cancellationToken).ConfigureAwait(false);
        return inspection.Preview;
    }

    internal static async Task<ImageFileInspection> InspectImageFileAsync(
        LocalPath localRoot,
        LocalPath localPath,
        ILocalPathBoundary localPathBoundary,
        string? mimeType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localRoot);
        ArgumentNullException.ThrowIfNull(localPath);
        ArgumentNullException.ThrowIfNull(localPathBoundary);
        if (!OperatingSystem.IsWindows() || mimeType is not ("image/png" or "image/jpeg"))
        {
            return default;
        }

        try
        {
            await using var stream = new FileStream(localPath.Value, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!TryGetFinalPath(stream.SafeFileHandle, out LocalPath openedPath)
                || !localPathBoundary.IsWithinRoot(localRoot, openedPath)
                || stream.Length <= 0)
            {
                return default;
            }

            if (stream.Length > ArtifactPreviewValidator.MaximumBytes)
            {
                bool structurallyValid = ArtifactPreviewValidator.TryValidateStructure(
                    stream, stream.Length, mimeType, out _, out _, out _);
                return structurallyValid
                    && TryGetFinalPath(stream.SafeFileHandle, out LocalPath largeFinalPath)
                    && largeFinalPath.Equals(openedPath)
                    && localPathBoundary.IsWithinRoot(localRoot, largeFinalPath)
                        ? new ImageFileInspection(true, null)
                        : default;
            }

            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (!TryGetFinalPath(stream.SafeFileHandle, out LocalPath finalOpenedPath)
                || !finalOpenedPath.Equals(openedPath)
                || !localPathBoundary.IsWithinRoot(localRoot, finalOpenedPath)
                || !ArtifactPreviewValidator.TryValidateStructure(bytes, mimeType, out string canonicalMime, out int width, out int height))
            {
                return default;
            }

            if (width > ArtifactPreviewValidator.MaximumDimension
                || height > ArtifactPreviewValidator.MaximumDimension
                || (long)width * height > ArtifactPreviewValidator.MaximumPixels)
            {
                return new ImageFileInspection(true, null);
            }

            return new ImageFileInspection(true, new ArtifactPreviewInfo(bytes, canonicalMime, width, height));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return default;
        }
    }

    internal readonly record struct ImageFileInspection(bool IsStructurallyValid, ArtifactPreviewInfo? Preview);

    private static unsafe bool TryGetFinalPath(SafeFileHandle handle, out LocalPath path)
    {
        path = null!;
        const int MaximumPathBuffer = 32768;
        int capacity = 512;
        while (capacity <= MaximumPathBuffer)
        {
            char[] buffer = new char[capacity];
            uint length;
            fixed (char* pointer = buffer)
            {
                length = GetFinalPathNameByHandle(handle, pointer, (uint)capacity, 0);
            }

            if (length == 0 || length > MaximumPathBuffer)
            {
                return false;
            }

            if (length < capacity)
            {
                return LocalPath.TryCreate(new string(buffer, 0, (int)length), out path);
            }

            capacity = checked((int)length + 1);
        }

        return false;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(
        SafeFileHandle hFile,
        char* lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
