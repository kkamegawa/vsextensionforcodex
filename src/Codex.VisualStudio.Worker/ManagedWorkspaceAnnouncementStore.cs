using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

// Owns the read, expiry and action lifetimes for one app-server connection.
internal sealed class ManagedWorkspaceAnnouncementStore(
    Func<CancellationToken, Task<JsonElement>> read,
    Func<ManagedWorkspaceAnnouncements, Task> publish,
    TimeProvider clock,
    string endpointIdentity,
    CancellationToken lifetime) : IDisposable
{
    private static readonly TimeSpan StaleLimit = TimeSpan.FromMinutes(15);
    private readonly Lock gate = new();
    private Task<JsonElement>? sharedRead;
    private Task<JsonElement>? latestRead;
    private long sharedReadGeneration;
    private ITimer? expiryTimer;
    private string? ownerIdentity;
    private string scopeId = Guid.NewGuid().ToString("N");
    private long epoch;
    private long requested;
    private long revision;
    private long publishedRevision;
    private bool processing;
    private bool suspended = true;
    private bool hasSuccessfulReadForOwner;
    private bool disposed;
    private int failures;
    private DateTimeOffset? firstFailure;
    private List<Entry> entries = [];

    private sealed record Entry(string Id, string Title, string Message, string ContentHash, string ActionId);

    public async Task<JsonElement> ReadRequirementsAsync(CancellationToken cancellationToken)
    {
        long readEpoch;
        long generation;
        lock (gate)
        {
            if (disposed)
            {
                throw new OperationCanceledException();
            }

            readEpoch = epoch;
            generation = requested;
        }

        while (true)
        {
            Task<JsonElement> task;
            long readGeneration;
            lock (gate)
            {
                if (disposed || epoch != readEpoch)
                {
                    throw new OperationCanceledException();
                }

                task = GetReadLocked();
                readGeneration = sharedReadGeneration;
            }

            try
            {
                JsonElement result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (gate)
                {
                    if (disposed || epoch != readEpoch)
                    {
                        throw new OperationCanceledException();
                    }
                }

                if (readGeneration >= generation)
                {
                    return result;
                }
            }
            catch (Exception) when (readGeneration < generation && !cancellationToken.IsCancellationRequested)
            {
                // A read started before the reload cannot satisfy the new generation.
            }
        }
    }

    private Task<JsonElement> GetReadLocked()
    {
        if (sharedRead is null)
        {
            sharedReadGeneration = requested;
            sharedRead = ReadCoreAsync(epoch);
            latestRead = sharedRead;
        }

        return sharedRead;
    }

    internal async Task<(JsonElement? Response, long Generation)> ReadForGenerationAsync(long readEpoch, long generation)
    {
        while (true)
        {
            Task<JsonElement> task;
            long readGeneration;
            lock (gate)
            {
                if (disposed || epoch != readEpoch)
                {
                    throw new OperationCanceledException();
                }

                // A diagnostic may have finished this generation before the publisher resumed.
                task = latestRead is not null && sharedReadGeneration >= generation ? latestRead : GetReadLocked();
                readGeneration = sharedReadGeneration;
            }

            try
            {
                JsonElement result = await task.ConfigureAwait(false);
                if (readGeneration >= generation)
                {
                    return (result, readGeneration);
                }
            }
            catch (Exception) when (!lifetime.IsCancellationRequested)
            {
                if (readGeneration >= generation)
                {
                    return (null, readGeneration);
                }

                // A read started before the reload cannot satisfy the new generation.
            }
        }
    }

    private async Task<JsonElement> ReadCoreAsync(long readEpoch)
    {
        await Task.Yield();
        try
        {
            return (await read(lifetime).ConfigureAwait(false)).Clone();
        }
        finally
        {
            lock (gate)
            {
                if (epoch == readEpoch)
                {
                    sharedRead = null;
                }
            }
        }
    }

    public void Refresh()
    {
        ManagedWorkspaceAnnouncements? expired = null;
        lock (gate)
        {
            if (disposed || suspended || lifetime.IsCancellationRequested)
            {
                return;
            }

            if (ExpireLocked())
            {
                expired = SnapshotLocked();
            }

            requested++;
            if (!processing)
            {
                processing = true;
                long currentEpoch = epoch;
                _ = Task.Run(() => ProcessAsync(currentEpoch), CancellationToken.None);
            }
        }

        if (expired is not null)
        {
            Publish(expired);
        }
    }

    public void SetOwner(string? identity, bool suspend)
    {
        ManagedWorkspaceAnnouncements? snapshot = null;
        lock (gate)
        {
            if (disposed || (string.Equals(ownerIdentity, identity, StringComparison.Ordinal) && suspended == suspend))
            {
                return;
            }

            bool ownerChanged = !string.Equals(ownerIdentity, identity, StringComparison.Ordinal);
            ownerIdentity = identity;
            suspended = suspend;
            epoch++;
            requested++;
            sharedRead = null;
            latestRead = null;
            processing = false;
            if (ownerChanged)
            {
                scopeId = Guid.NewGuid().ToString("N");
                entries = [];
                hasSuccessfulReadForOwner = false;
                ResetFailureLocked();
            }

            snapshot = SnapshotLocked();
        }

        Publish(snapshot);
        if (!suspend)
        {
            Refresh();
        }
    }

    public void Suspend()
    {
        ManagedWorkspaceAnnouncements? snapshot = null;
        lock (gate)
        {
            if (disposed || suspended)
            {
                return;
            }

            // Keep the last successful owner snapshot and its dismissal identity while account
            // verification is pending. A confirmed owner change will clear it in SetOwner.
            suspended = true;
            epoch++;
            requested++;
            sharedRead = null;
            latestRead = null;
            processing = false;
            snapshot = SnapshotLocked();
        }

        Publish(snapshot);
    }

    public ManagedWorkspaceAnnouncements GetSnapshot()
    {
        ManagedWorkspaceAnnouncements snapshot;
        bool expired;
        lock (gate)
        {
            expired = ExpireLocked();
            snapshot = SnapshotLocked();
        }

        if (expired)
        {
            Publish(snapshot);
        }

        return snapshot;
    }

    public bool IsCurrentAction(string actionId)
    {
        lock (gate)
        {
            if (ExpireLocked())
            {
                Publish(SnapshotLocked());
            }

            return !disposed && !suspended && entries.Any(item =>
                string.Equals(item.ActionId, actionId, StringComparison.Ordinal));
        }
    }

    private async Task ProcessAsync(long currentEpoch)
    {
        while (true)
        {
            long generation;
            lock (gate)
            {
                if (disposed || epoch != currentEpoch || suspended)
                {
                    return;
                }

                generation = requested;
            }

            List<(string Id, string Title, string Message)>? parsed = null;
            try
            {
                (JsonElement? response, long readGeneration) = await ReadForGenerationAsync(currentEpoch, generation).ConfigureAwait(false);
                generation = readGeneration;
                if (response is { } value)
                {
                    parsed = Parse(value);
                }
            }
            catch (Exception) when (!lifetime.IsCancellationRequested)
            {
                // A failed notice read has no effect on connection readiness or policy.
            }
            catch (Exception) when (lifetime.IsCancellationRequested)
            {
                return;
            }

            ManagedWorkspaceAnnouncements? snapshot = null;
            bool again;
            lock (gate)
            {
                if (disposed || epoch != currentEpoch || suspended)
                {
                    return;
                }

                again = generation != requested;
                if (!again)
                {
                    if (parsed is not null)
                    {
                        Dictionary<string, Entry> previous = entries.ToDictionary(item => item.Id, StringComparer.Ordinal);
                        entries = parsed.Select(item =>
                        {
                            string contentHash = Hash(item.Title, item.Message);
                            string action = previous.TryGetValue(item.Id, out Entry? old)
                                && string.Equals(old.ContentHash, contentHash, StringComparison.Ordinal)
                                    ? old.ActionId : Guid.NewGuid().ToString("N");
                            return new Entry(item.Id, item.Title, item.Message, contentHash, action);
                        }).ToList();
                        hasSuccessfulReadForOwner = true;
                        ResetFailureLocked();
                    }
                    else
                    {
                        failures++;
                        firstFailure ??= clock.GetUtcNow();
                        if (!ExpireLocked() && failures == 1 && entries.Count > 0)
                        {
                            expiryTimer = clock.CreateTimer(
                                _ => OnExpiry(currentEpoch), null, StaleLimit, Timeout.InfiniteTimeSpan);
                        }
                    }

                    snapshot = SnapshotLocked();
                    latestRead = null;
                    processing = false;
                }
            }

            if (snapshot is not null)
            {
                Publish(snapshot);
            }

            if (!again)
            {
                return;
            }
        }
    }

    private void OnExpiry(long currentEpoch)
    {
        ManagedWorkspaceAnnouncements? snapshot = null;
        lock (gate)
        {
            if (!disposed && epoch == currentEpoch && firstFailure is { } start)
            {
                if (ExpireLocked())
                {
                    snapshot = SnapshotLocked();
                }
                else
                {
                    TimeSpan remaining = StaleLimit - (clock.GetUtcNow() - start);
                    expiryTimer?.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (snapshot is not null)
        {
            Publish(snapshot);
        }
    }

    private bool ExpireLocked()
    {
        if (firstFailure is not { } start || (failures < 3 && clock.GetUtcNow() - start < StaleLimit))
        {
            return false;
        }

        bool changed = entries.Count > 0;
        entries = [];
        expiryTimer?.Dispose();
        expiryTimer = null;
        return changed;
    }

    private void ResetFailureLocked()
    {
        failures = 0;
        firstFailure = null;
        expiryTimer?.Dispose();
        expiryTimer = null;
    }

    private ManagedWorkspaceAnnouncements SnapshotLocked() => new()
    {
        Revision = ++revision,
        ScopeId = scopeId,
        // Preserve the failure marker after expiry. An empty snapshot after failed reads is not
        // proof that the administrator removed every announcement.
        IsStale = suspended || !hasSuccessfulReadForOwner || firstFailure is not null,
        Items = (suspended ? Enumerable.Empty<Entry>() : entries).Select(item => new ManagedWorkspaceAnnouncement
        {
            ActionId = item.ActionId,
            SessionDismissalKey = Hash(scopeId, item.Id),
            Title = item.Title,
            Message = item.Message,
            DismissalKey = string.IsNullOrWhiteSpace(ownerIdentity) || string.IsNullOrWhiteSpace(endpointIdentity)
                ? null
                : Hash(endpointIdentity, ownerIdentity, item.Id),
        }).ToList(),
    };

    private void Publish(ManagedWorkspaceAnnouncements snapshot)
    {
        lock (gate)
        {
            if (disposed || snapshot.ScopeId != scopeId || snapshot.Revision <= publishedRevision)
            {
                return;
            }

            publishedRevision = snapshot.Revision;
            _ = PublishSafelyAsync(snapshot);
        }
    }

    private async Task PublishSafelyAsync(ManagedWorkspaceAnnouncements snapshot)
    {
        try
        {
            await publish(snapshot).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Notification delivery cannot affect the app-server connection.
        }
    }

    internal static List<(string Id, string Title, string Message)> Parse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("requirements", out JsonElement requirements))
        {
            throw new InvalidDataException("Invalid requirements response.");
        }

        List<(string Id, string Title, string Message)> result = [];
        if (requirements.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (requirements.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Invalid requirements response.");
        }

        if (!requirements.TryGetProperty("workspaceAnnouncements", out JsonElement notices)
            || notices.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (notices.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Invalid announcements response.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (JsonElement notice in notices.EnumerateArray())
        {
            if (notice.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? id = ReadString(notice, "id");
            string? message = ReadString(notice, "message");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(message)
                || !HasValidScalarLength(id, int.MaxValue) || !HasValidScalarLength(message, 500)
                || !ids.Add(id))
            {
                continue;
            }

            string? title = ReadString(notice, "title");
            if (string.IsNullOrWhiteSpace(title) || !HasValidScalarLength(title, 100))
            {
                title = LocalizedStrings.Get("WorkspaceAnnouncement.Title");
            }

            result.Add((id, title, message));
        }

        return result;
    }

    private static string? ReadString(JsonElement element, string property)
    {
        try
        {
            return element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HasValidScalarLength(string value, int maximum)
    {
        int count = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i]))
                {
                    return false;
                }
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }

            if (++count > maximum)
            {
                return false;
            }
        }

        return true;
    }

    private static string Hash(params string[] parts)
    {
        StringBuilder builder = new();
        foreach (string part in parts)
        {
            builder.Append(part.Length).Append(':').Append(part);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            epoch++;
            latestRead = null;
            entries = [];
            ResetFailureLocked();
        }
    }
}
