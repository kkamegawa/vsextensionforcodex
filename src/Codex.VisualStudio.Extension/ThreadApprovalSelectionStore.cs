using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

internal sealed record ThreadApprovalSelectionKey
{
    private const string Domain = "Codex.VisualStudio.ThreadApprovalSelection/v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private ThreadApprovalSelectionKey(string hash, bool isPersistent)
    {
        Hash = hash;
        IsPersistent = isPersistent;
    }

    internal string Hash { get; }

    internal bool IsPersistent { get; }

    internal static ThreadApprovalSelectionKey? TryCreate(
        string? ownerIdentity,
        ConnectionTargetKind? targetKind,
        string? remoteFingerprint,
        string? localWorkspace,
        string? threadId)
    {
        if (!IsIdentifier(threadId, 256))
        {
            return null;
        }

        string? owner = IsIdentifier(ownerIdentity, 1024) ? ownerIdentity : null;
        string? target = targetKind switch
        {
            ConnectionTargetKind.Local => "local",
            ConnectionTargetKind.Remote => "remote",
            _ => null,
        };
        string? fingerprint = targetKind == ConnectionTargetKind.Remote && IsFingerprint(remoteFingerprint)
            ? remoteFingerprint!.ToLowerInvariant()
            : null;
        string? workspace = NormalizeWorkspace(localWorkspace);
        bool persistent = owner is not null && target is not null && workspace is not null
            && (targetKind != ConnectionTargetKind.Remote || fingerprint is not null);

        using var material = new MemoryStream();
        using (var writer = new BinaryWriter(material, StrictUtf8, leaveOpen: true))
        {
            foreach (string? part in new[] { Domain, owner, target, fingerprint, workspace, threadId })
            {
                if (part is null)
                {
                    writer.Write(-1);
                    continue;
                }

                byte[] bytes = StrictUtf8.GetBytes(part);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
        }

        string hash = Convert.ToHexString(SHA256.HashData(material.ToArray())).ToLowerInvariant();
        return new ThreadApprovalSelectionKey(hash, persistent);
    }

    private static bool IsFingerprint(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsIdentifier(string? value, int maximumBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumBytes
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal) || value.Any(char.IsControl))
        {
            return false;
        }

        try
        {
            return StrictUtf8.GetByteCount(value) <= maximumBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    // LocalPath provides the same lexical identity used by the rest of the extension.
    private static string? NormalizeWorkspace(string? path)
        => IsIdentifier(path, 4096) && LocalPath.TryCreate(path, out LocalPath localPath)
            ? localPath.IdentityValue
            : null;
}

internal enum ThreadApprovalSelectionStatus
{
    Missing,
    Available,
    SessionOnly,
    InvalidRecord,
    StorageUnavailable,
    InvalidSelection,
    Deleted,
}

internal sealed record ThreadApprovalSelectionResult(string? ApprovalModeId, ThreadApprovalSelectionStatus Status);

internal interface IThreadApprovalSelectionStore
{
    Task<ThreadApprovalSelectionResult> LoadAsync(ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default);

    Task<ThreadApprovalSelectionResult> SaveAsync(ThreadApprovalSelectionKey key, string approvalModeId, CancellationToken cancellationToken = default);

    Task<ThreadApprovalSelectionResult> DeleteAsync(ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default);

    void ClearSession();
}

/// <summary>Stores one selection per owner, target, workspace and thread.</summary>
internal sealed class ThreadApprovalSelectionStore : IThreadApprovalSelectionStore
{
    private const int FormatVersion = 1;
    private const int MaximumRecordBytes = 4096;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Lock gate = new();
    private readonly Dictionary<ThreadApprovalSelectionKey, ThreadApprovalSelectionResult> session = [];
    private readonly HashSet<ThreadApprovalSelectionKey> deleted = [];
    private readonly string? root;
    private readonly Action? onLockContended;
    private long generation;

    internal ThreadApprovalSelectionStore(string? root = null, Action? onLockContended = null)
    {
        this.onLockContended = onLockContended;
        string applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        this.root = root ?? (string.IsNullOrEmpty(applicationData) ? null : Path.Combine(
            applicationData, "Kkamegawa.CodexForVisualStudio", "ThreadApprovalSelections"));
    }

    public Task<ThreadApprovalSelectionResult> LoadAsync(
        ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        long captured = CaptureGeneration();
        return Task.Run(() => LoadCoreAsync(key, captured, cancellationToken), cancellationToken);
    }

    public Task<ThreadApprovalSelectionResult> SaveAsync(
        ThreadApprovalSelectionKey key, string approvalModeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        long captured = CaptureGeneration();
        return Task.Run(() => SaveCoreAsync(key, approvalModeId, captured, cancellationToken), cancellationToken);
    }

    public Task<ThreadApprovalSelectionResult> DeleteAsync(
        ThreadApprovalSelectionKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            session.Remove(key);
            deleted.Add(key);
        }

        if (!key.IsPersistent)
        {
            return Task.FromResult(new ThreadApprovalSelectionResult(null, ThreadApprovalSelectionStatus.Deleted));
        }

        // Once a confirmed deletion is accepted, its durable marker must survive a session change.
        return Task.Run(() => WithKeyLockAsync(key, path =>
        {
            if (!IsDeleted(path))
            {
                string marker = Path.ChangeExtension(path, ".deleted");
                WriteAtomically(marker, [], overwrite: false);
            }

            EnsureNotRedirected(path);
            File.Delete(path);
            return new(null, ThreadApprovalSelectionStatus.Deleted);
        }, CancellationToken.None));
    }

    public void ClearSession()
    {
        lock (gate)
        {
            generation++;
            session.Clear();
            deleted.Clear();
        }
    }

    private long CaptureGeneration()
    {
        lock (gate)
        {
            return generation;
        }
    }

    private async Task<ThreadApprovalSelectionResult> LoadCoreAsync(
        ThreadApprovalSelectionKey key, long captured, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            CheckGeneration(captured, cancellationToken);
            if (deleted.Contains(key))
            {
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }

            if (!key.IsPersistent)
            {
                return session.TryGetValue(key, out ThreadApprovalSelectionResult? cached)
                    ? cached
                    : new(null, ThreadApprovalSelectionStatus.Missing);
            }
        }

        // Read the current fallback only after checking the marker under the shared lock.
        ThreadApprovalSelectionResult result = await WithKeyLockAsync(key, path =>
        {
            if (IsDeleted(path))
            {
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }

            lock (gate)
            {
                CheckGeneration(captured, cancellationToken);
                if (deleted.Contains(key))
                {
                    return new(null, ThreadApprovalSelectionStatus.Deleted);
                }

                if (session.TryGetValue(key, out ThreadApprovalSelectionResult? cached))
                {
                    return cached;
                }
            }

            return ReadRecord(path, key);
        }, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            CheckGeneration(captured, cancellationToken);
            if (deleted.Contains(key) || result.Status == ThreadApprovalSelectionStatus.Deleted)
            {
                session.Remove(key);
                deleted.Add(key);
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }
        }

        return result;
    }

    private async Task<ThreadApprovalSelectionResult> SaveCoreAsync(
        ThreadApprovalSelectionKey key, string approvalModeId, long captured, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            CheckGeneration(captured, cancellationToken);
            if (deleted.Contains(key))
            {
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }

            if (!IsValidSelection(approvalModeId))
            {
                return new(null, ThreadApprovalSelectionStatus.InvalidSelection);
            }

            if (!key.IsPersistent)
            {
                return session[key] = new(approvalModeId, ThreadApprovalSelectionStatus.SessionOnly);
            }
        }

        bool markerChecked = false;
        ThreadApprovalSelectionResult result = await WithKeyLockAsync(key, path =>
        {
            if (IsDeleted(path))
            {
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }

            markerChecked = true;
            CheckSaveCurrent(key, captured, cancellationToken);
            ThreadApprovalSelectionResult existing = ReadRecord(path, key);
            if (existing.Status == ThreadApprovalSelectionStatus.InvalidRecord)
            {
                return new(approvalModeId, ThreadApprovalSelectionStatus.InvalidRecord);
            }

            WriteRecord(path, key, approvalModeId, () => CheckSaveCurrent(key, captured, cancellationToken));
            return new(approvalModeId, ThreadApprovalSelectionStatus.Available);
        }, cancellationToken).ConfigureAwait(false);

        lock (gate)
        {
            CheckGeneration(captured, cancellationToken);
            if (deleted.Contains(key) || result.Status == ThreadApprovalSelectionStatus.Deleted)
            {
                session.Remove(key);
                deleted.Add(key);
                return new(null, ThreadApprovalSelectionStatus.Deleted);
            }

            if (result.Status == ThreadApprovalSelectionStatus.Available)
            {
                session.Remove(key);
            }
            else
            {
                // Keep the candidate, but release it only after a marker check succeeds.
                session[key] = new(approvalModeId, result.Status);
            }
        }

        return result.Status == ThreadApprovalSelectionStatus.StorageUnavailable && markerChecked
            ? new(approvalModeId, result.Status)
            : result;
    }

    private void CheckSaveCurrent(ThreadApprovalSelectionKey key, long captured, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            CheckGeneration(captured, cancellationToken);
            if (deleted.Contains(key))
            {
                throw new OperationCanceledException("The conversation was deleted.", new CancellationToken(canceled: true));
            }
        }
    }

    private void CheckGeneration(long captured, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != captured)
        {
            throw new OperationCanceledException("The owner session changed.", new CancellationToken(canceled: true));
        }
    }

    internal static bool IsValidSelection(string? id)
    {
        if (id is ApprovalModeCatalog.AskId or ApprovalModeCatalog.AutoReviewId
            or ApprovalModeCatalog.FullAccessId or ApprovalModeCatalog.CustomId)
        {
            return true;
        }

        const string prefix = "permission:";
        if (id is null || id.Length > prefix.Length + 256 || !id.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string profile = id[prefix.Length..];
        if (profile.Length is 0 || !string.Equals(profile, profile.Trim(), StringComparison.Ordinal)
            || profile.Any(char.IsControl))
        {
            return false;
        }

        try
        {
            return StrictUtf8.GetByteCount(profile) <= 1024;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private async Task<ThreadApprovalSelectionResult> WithKeyLockAsync(
        ThreadApprovalSelectionKey key,
        Func<string, ThreadApprovalSelectionResult> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                return new(null, ThreadApprovalSelectionStatus.StorageUnavailable);
            }

            string directory = Path.GetFullPath(root);
            EnsureNotRedirected(directory);
            Directory.CreateDirectory(directory);
            EnsureNotRedirected(directory);
            string path = Path.Combine(directory, key.Hash + ".json");
            string lockPath = Path.Combine(directory, key.Hash + ".lock");
            using FileStream lease = await AcquireLockAsync(lockPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return operation(path);
        }
        catch (Exception ex) when (IsStorageException(ex))
        {
            return new(null, ThreadApprovalSelectionStatus.StorageUnavailable);
        }
    }

    private async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotRedirected(path);
            try
            {
                // Keep the lock file. Removing it can split concurrent holders across files.
                FileStream stream = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    EnsureNotRedirected(path);
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch (IOException) when (elapsed.Elapsed < LockTimeout)
            {
                Task retry = Task.Delay(20, cancellationToken);
                onLockContended?.Invoke();
                await retry.ConfigureAwait(false);
            }
        }
    }

    private static bool IsDeleted(string path)
    {
        try
        {
            // The marker's presence is authoritative, even if its content is damaged.
            _ = File.GetAttributes(Path.ChangeExtension(path, ".deleted"));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static ThreadApprovalSelectionResult ReadRecord(string path, ThreadApprovalSelectionKey key)
    {
        try
        {
            EnsureNotRedirected(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumRecordBytes)
            {
                return new(null, ThreadApprovalSelectionStatus.InvalidRecord);
            }

            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using JsonDocument document = JsonDocument.Parse(StrictUtf8.GetString(bytes), new JsonDocumentOptions { MaxDepth = 4 });
            JsonElement record = document.RootElement;
            if (record.ValueKind != JsonValueKind.Object)
            {
                return new(null, ThreadApprovalSelectionStatus.InvalidRecord);
            }

            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in record.EnumerateObject())
            {
                if (property.Name is not ("version" or "key" or "approvalModeId") || !fields.Add(property.Name))
                {
                    return new(null, ThreadApprovalSelectionStatus.InvalidRecord);
                }
            }

            if (fields.Count != 3
                || record.GetProperty("version").ValueKind != JsonValueKind.Number
                || !record.GetProperty("version").TryGetInt32(out int version) || version != FormatVersion
                || record.GetProperty("key").ValueKind != JsonValueKind.String
                || !string.Equals(record.GetProperty("key").GetString(), key.Hash, StringComparison.Ordinal)
                || record.GetProperty("approvalModeId").ValueKind != JsonValueKind.String)
            {
                return new(null, ThreadApprovalSelectionStatus.InvalidRecord);
            }

            string? id = record.GetProperty("approvalModeId").GetString();
            return IsValidSelection(id)
                ? new(id, ThreadApprovalSelectionStatus.Available)
                : new(null, ThreadApprovalSelectionStatus.InvalidRecord);
        }
        catch (FileNotFoundException)
        {
            return new(null, ThreadApprovalSelectionStatus.Missing);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return new(null, ThreadApprovalSelectionStatus.InvalidRecord);
        }
    }

    private static void WriteRecord(string path, ThreadApprovalSelectionKey key, string approvalModeId, Action beforeCommit)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = FormatVersion, key = key.Hash, approvalModeId });
        WriteAtomically(path, bytes, overwrite: true, beforeCommit: beforeCommit);
    }

    private static void WriteAtomically(string path, byte[] bytes, bool overwrite, Action? beforeCommit = null)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            beforeCommit?.Invoke();
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (IsStorageException(ex))
            {
                // The selection result does not depend on cleanup of an unused temporary file.
            }
        }
    }

    private static void EnsureNotRedirected(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("The approval selection path is redirected.");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static bool IsStorageException(Exception ex)
        => ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException;
}
