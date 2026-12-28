using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

/// <summary>Stores the first Visual Studio workspace associated with a conversation.</summary>
internal sealed class ThreadOriginStore
{
    private const int FormatVersion = 1;
    private const int MaximumRecordBytes = 16 * 1024;
    private const int MaximumMissingCacheEntries = 1024;
    private const string Domain = "Codex.VisualStudio.ThreadOrigin/v1";
    private static readonly TimeSpan MissingCacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { MaxDepth = 4 };

    private readonly Lock gate = new();
    private readonly Dictionary<string, string?> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> missingCache = new(StringComparer.Ordinal);
    private readonly TimeProvider timeProvider;
    private readonly string? root;

    internal ThreadOriginStore(string? directory = null, TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        string applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        root = directory ?? (string.IsNullOrWhiteSpace(applicationData)
            ? null
            : Path.Combine(applicationData, "Kkamegawa.CodexForVisualStudio", "ThreadOrigins"));
    }

    internal string? Find(string? identity, ConnectionTargetSnapshot? target, string threadId)
    {
        string? key = CreateKey(identity, target, threadId);
        if (key is null)
        {
            return null;
        }

        lock (gate)
        {
            if (cache.TryGetValue(key, out string? cached))
            {
                return cached;
            }

            if (IsMissingCached(key))
            {
                return null;
            }

            string? recordPath = GetRecordPath(key);
            if (recordPath is null || !File.Exists(recordPath))
            {
                CacheMissing(key);
                return null;
            }

            return ReadAndCache(recordPath, key);
        }
    }

    internal void Remember(string? identity, ConnectionTargetSnapshot? target, string threadId, string path)
    {
        string? key = CreateKey(identity, target, threadId);
        if (key is null || !TryNormalizePath(path, out string normalizedPath))
        {
            return;
        }

        lock (gate)
        {
            missingCache.Remove(key);
            if (cache.ContainsKey(key))
            {
                return;
            }

            string? recordPath = GetRecordPath(key);
            if (recordPath is null)
            {
                return;
            }

            string directory = Path.GetDirectoryName(recordPath)!;
            string temporaryPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                EnsureNotRedirected(directory);
                Directory.CreateDirectory(directory);
                EnsureNotRedirected(directory);
                if (File.Exists(recordPath))
                {
                    _ = ReadAndCache(recordPath, key);
                    return;
                }

                EnsureNotRedirected(temporaryPath);
                File.WriteAllBytes(temporaryPath, JsonSerializer.SerializeToUtf8Bytes(
                    new OriginRecord(FormatVersion, key, normalizedPath), JsonOptions));
                EnsureNotRedirected(temporaryPath);
                EnsureNotRedirected(recordPath);
                File.Move(temporaryPath, recordPath); // Atomic and no-overwrite across processes.
                cache[key] = normalizedPath;
            }
            catch (IOException) when (File.Exists(recordPath))
            {
                _ = ReadAndCache(recordPath, key);
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                // An unavailable local store must not interrupt conversation creation.
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (IsStorageException(exception))
                {
                    // An unused temporary file does not change the saved origin.
                }
            }
        }
    }

    private bool IsMissingCached(string key)
    {
        if (!missingCache.TryGetValue(key, out long storedAt))
        {
            return false;
        }

        if (timeProvider.GetElapsedTime(storedAt) < MissingCacheLifetime)
        {
            return true;
        }

        missingCache.Remove(key);
        return false;
    }

    private void CacheMissing(string key)
    {
        if (!missingCache.ContainsKey(key) && missingCache.Count >= MaximumMissingCacheEntries)
        {
            missingCache.Clear();
        }

        missingCache[key] = timeProvider.GetTimestamp();
    }

    private string? GetRecordPath(string key)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                return null;
            }

            string directory = Path.GetFullPath(root);
            EnsureNotRedirected(directory);
            return Path.Combine(directory, key + ".json");
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
            return null;
        }
    }

    private string? ReadAndCache(string path, string key)
    {
        try
        {
            EnsureNotRedirected(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumRecordBytes)
            {
                cache[key] = null;
                return null;
            }

            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            OriginRecord? record = JsonSerializer.Deserialize<OriginRecord>(StrictUtf8.GetString(bytes), JsonOptions);
            if (record is null || record.Version != FormatVersion
                || !string.Equals(record.Key, key, StringComparison.Ordinal)
                || !TryNormalizePath(record.Path, out string normalizedPath))
            {
                cache[key] = null;
                return null;
            }

            cache[key] = normalizedPath;
            return normalizedPath;
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            cache[key] = null;
            return null;
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
            return null;
        }
    }

    private static string? CreateKey(string? identity, ConnectionTargetSnapshot? target, string? threadId)
    {
        if (!IsIdentifier(identity, 1024) || !IsIdentifier(threadId, 256) || target is null)
        {
            return null;
        }

        string kind;
        string? fingerprint = null;
        if (target.Kind == ConnectionTargetKind.Local)
        {
            kind = "local";
        }
        else if (target.Kind == ConnectionTargetKind.Remote && target.Fingerprint is { Length: 64 } value && value.All(Uri.IsHexDigit))
        {
            kind = "remote";
            fingerprint = value.ToLowerInvariant();
        }
        else
        {
            return null;
        }

        using var material = new MemoryStream();
        using (var writer = new BinaryWriter(material, StrictUtf8, leaveOpen: true))
        {
            foreach (string? part in new[] { Domain, identity, kind, fingerprint, threadId })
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

        return Convert.ToHexString(SHA256.HashData(material.ToArray())).ToLowerInvariant();
    }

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

    private static bool TryNormalizePath(string? path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (!IsIdentifier(path, 4096) || !LocalPath.TryCreate(path, out LocalPath localPath))
        {
            return false;
        }

        normalizedPath = localPath.Value;
        return true;
    }

    private static void EnsureNotRedirected(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("Thread-origin storage path is redirected.");
                }
            }
            catch (FileNotFoundException)
            {
                // Keep walking so a missing leaf under a redirected ancestor is rejected.
            }
            catch (DirectoryNotFoundException)
            {
                // Keep walking so a missing leaf under a redirected ancestor is rejected.
            }
        }
    }

    private static bool IsStorageException(Exception exception)
        => exception is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException;

    private sealed record OriginRecord(int Version, string Key, string Path);
}
