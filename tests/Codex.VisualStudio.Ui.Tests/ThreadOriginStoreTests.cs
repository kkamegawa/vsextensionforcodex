using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class ThreadOriginStoreTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "CodexThreadOriginTests-" + Guid.NewGuid().ToString("N"));

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(root);

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void RemembersNormalizedOriginAcrossStoreInstances()
    {
        var first = new ThreadOriginStore(root);
        var second = new ThreadOriginStore(root);
        ConnectionTargetSnapshot local = LocalTarget();
        string input = Path.Combine(Path.GetTempPath(), "Repo", "Sub", "..", "sample.slnx");
        string expected = Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx");

        first.Remember("account-a", local, "thread-a", input);

        Assert.AreEqual(expected, second.Find("account-a", LocalTarget(), "thread-a"));
        Assert.AreEqual(expected, first.Find("account-a", local, "thread-a"));
    }

    [TestMethod]
    public void FirstOriginIsImmutableAndIsolatedByAccountTargetAndThread()
    {
        var store = new ThreadOriginStore(root);
        ConnectionTargetSnapshot local = LocalTarget();
        ConnectionTargetSnapshot remoteA = RemoteTarget(new string('a', 64));
        string origin = Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx");
        string laterOrigin = Path.Combine(Path.GetTempPath(), "Other", "another.slnx");
        store.Remember("account-a", local, "thread-a", origin);
        store.Remember("account-a", local, "thread-a", laterOrigin);

        Assert.AreEqual(origin, store.Find("account-a", local, "thread-a"));
        Assert.IsNull(store.Find("account-b", local, "thread-a"));
        Assert.IsNull(store.Find("account-a", local, "thread-b"));
        Assert.IsNull(store.Find("account-a", remoteA, "thread-a"));

        store.Remember("account-a", remoteA, "thread-a", laterOrigin);
        Assert.AreEqual(laterOrigin, store.Find("account-a", remoteA, "thread-a"));
        Assert.IsNull(store.Find("account-a", RemoteTarget(new string('b', 64)), "thread-a"));
    }

    [TestMethod]
    public void MissingOriginCacheExpiresAndObservesAnotherStoreWrite()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var reader = new ThreadOriginStore(root, clock);
        var writer = new ThreadOriginStore(root, clock);
        ConnectionTargetSnapshot target = LocalTarget();
        string origin = Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx");

        Assert.IsNull(reader.Find("account-a", target, "thread-a"));
        writer.Remember("account-a", target, "thread-a", origin);
        Assert.IsNull(reader.Find("account-a", target, "thread-a"), "A negative cache is valid only until its short expiry.");

        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.AreEqual(origin, reader.Find("account-a", target, "thread-a"));
    }

    [TestMethod]
    public void RememberImmediatelyOverridesItsMissingCacheEntry()
    {
        var store = new ThreadOriginStore(root, new ManualTimeProvider(DateTimeOffset.UnixEpoch));
        ConnectionTargetSnapshot target = LocalTarget();
        string origin = Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx");

        Assert.IsNull(store.Find("account-a", target, "thread-a"));
        store.Remember("account-a", target, "thread-a", origin);

        Assert.AreEqual(origin, store.Find("account-a", target, "thread-a"));
    }

    [TestMethod]
    public void MissingOriginCacheRemainsBounded()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var reader = new ThreadOriginStore(root, clock);
        ConnectionTargetSnapshot target = LocalTarget();
        const string firstThread = "thread-0";
        for (int index = 0; index <= 1024; index++)
        {
            Assert.IsNull(reader.Find("account-a", target, $"thread-{index}"));
        }

        string origin = Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx");
        new ThreadOriginStore(root, clock).Remember("account-a", target, firstThread, origin);

        Assert.AreEqual(origin, reader.Find("account-a", target, firstThread),
            "After the capacity is reached, evicted misses must check storage again.");
    }

    [TestMethod]
    public void InvalidIdentityTargetThreadAndWorkspaceAreIgnored()
    {
        var store = new ThreadOriginStore(root);
        ConnectionTargetSnapshot local = LocalTarget();

        store.Remember(null, local, "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));
        store.Remember("account-a", null, "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));
        store.Remember("account-a", local, "thread-a", "relative.slnx");
        store.Remember("account-a", local, "", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));
        store.Remember("account-a", RemoteTarget("invalid"), "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));

        Assert.IsNull(store.Find(null, local, "thread-a"));
        Assert.IsNull(store.Find("account-a", null, "thread-a"));
        Assert.IsNull(store.Find("account-a", local, "thread-a"));
        Assert.AreEqual(0, Directory.GetFiles(root, "*.json").Length);
    }

    [TestMethod]
    public async Task ConcurrentStoresKeepOneCompleteFirstWriterRecord()
    {
        string[] origins = Enumerable.Range(0, 12)
            .Select(index => Path.Combine(Path.GetTempPath(), "Repo", $"solution-{index}.slnx"))
            .ToArray();
        Task[] writes = origins.Select(origin => Task.Run(() =>
            new ThreadOriginStore(root).Remember("account-a", LocalTarget(), "thread-a", origin))).ToArray();

        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));

        string? saved = new ThreadOriginStore(root).Find("account-a", LocalTarget(), "thread-a");
        Assert.IsNotNull(saved);
        Assert.IsTrue(origins.Contains(saved, StringComparer.Ordinal));
        Assert.AreEqual(saved, new ThreadOriginStore(root).Find("account-a", LocalTarget(), "thread-a"));
        Assert.AreEqual(1, Directory.GetFiles(root, "*.json").Length);
        Assert.AreEqual(0, Directory.GetFiles(root, "*.tmp").Length);
    }

    [TestMethod]
    public void StorageUnavailableDoesNotEscapeIntoConversationFlow()
    {
        string rootFile = Path.Combine(root, "file");
        File.WriteAllText(rootFile, "not a directory");
        var store = new ThreadOriginStore(rootFile);

        store.Remember("account-a", LocalTarget(), "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));

        Assert.IsNull(store.Find("account-a", LocalTarget(), "thread-a"));
    }

    [TestMethod]
    public void CorruptRecordIsIgnored()
    {
        var store = new ThreadOriginStore(root);
        store.Remember("account-a", LocalTarget(), "thread-a", Path.Combine(Path.GetTempPath(), "Repo", "sample.slnx"));
        string record = Directory.GetFiles(root, "*.json").Single();
        File.WriteAllText(record, "{");

        Assert.IsNull(new ThreadOriginStore(root).Find("account-a", LocalTarget(), "thread-a"));
    }

    private static ConnectionTargetSnapshot LocalTarget()
        => new() { Kind = ConnectionTargetKind.Local };

    private static ConnectionTargetSnapshot RemoteTarget(string fingerprint)
        => new() { Kind = ConnectionTargetKind.Remote, Fingerprint = fingerprint };
}
