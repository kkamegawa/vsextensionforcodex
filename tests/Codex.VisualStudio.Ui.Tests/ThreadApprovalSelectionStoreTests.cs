using System.IO;
using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class ThreadApprovalSelectionStoreTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "CodexThreadApprovalTests-" + Guid.NewGuid().ToString("N"));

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
    public void IdentityUsesOwnerTargetWorkspaceAndExactThread()
    {
        ThreadApprovalSelectionKey windows = Key("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo\Project\..\App\", "thread-a");
        ThreadApprovalSelectionKey equivalent = Key("owner-a", ConnectionTargetKind.Local, null, "c:/repo/app", "thread-a");
        Assert.IsTrue(windows.IsPersistent);
        Assert.AreEqual(windows, equivalent);
        Assert.AreNotEqual(windows, Key("owner-b", ConnectionTargetKind.Local, null, "c:/repo/app", "thread-a"));
        Assert.AreNotEqual(windows, Key("owner-a", ConnectionTargetKind.Local, null, "c:/repo/app", "Thread-a"));
        Assert.AreNotEqual(windows, Key("owner-a", ConnectionTargetKind.Local, null, "c:/repo/other", "thread-a"));

        string fingerprint = new('a', 64);
        ThreadApprovalSelectionKey remote = Key("owner-a", ConnectionTargetKind.Remote, fingerprint, "c:/repo/app", "thread-a");
        Assert.IsTrue(remote.IsPersistent);
        Assert.AreEqual(remote, Key("owner-a", ConnectionTargetKind.Remote, fingerprint.ToUpperInvariant(), "c:/repo/app", "thread-a"));
        Assert.AreNotEqual(windows, remote);
        Assert.AreNotEqual(remote, Key("owner-a", ConnectionTargetKind.Remote, new string('b', 64), "c:/repo/app", "thread-a"));

        Assert.AreEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, "/repo/a/../App", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, "/repo/App", "thread-a"));
        Assert.AreNotEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, "/repo/App", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, "/repo/app", "thread-a"));
        Assert.AreEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\Server\Share\Repo", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\server/share/repo", "thread-a"));
        Assert.AreEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\?\UNC\Server\Share\Repo", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\server\share\repo", "thread-a"));
        Assert.AreEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\?\C:\Repo\App", "thread-a"),
            equivalent);
        // LocalPath treats a leading forward slash as POSIX, including a double slash.
        Assert.AreEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, "//server/share/repo", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, "/server/share/repo", "thread-a"));
        Assert.AreNotEqual(
            Key("owner-a", ConnectionTargetKind.Local, null, "//server/share/repo", "thread-a"),
            Key("owner-a", ConnectionTargetKind.Local, null, @"\\server\share\repo", "thread-a"));
    }

    [TestMethod]
    public async Task MissingIdentityIsSessionOnlyAndClearedOnOwnerChange()
    {
        var store = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey first = Key(null, ConnectionTargetKind.Local, null, @"C:\Repo", "thread-a");
        ThreadApprovalSelectionKey second = Key(null, ConnectionTargetKind.Local, null, @"C:\Repo", "thread-b");
        Assert.IsFalse(first.IsPersistent);
        Assert.IsFalse(Key("owner-a", ConnectionTargetKind.Remote, "invalid", @"C:\Repo", "thread-a").IsPersistent);
        Assert.IsFalse(Key("owner-a", null, null, @"C:\Repo", "thread-a").IsPersistent);
        Assert.IsFalse(Key("owner-a", ConnectionTargetKind.Local, null, "relative", "thread-a").IsPersistent);
        Assert.IsFalse(Key("owner-a", ConnectionTargetKind.Local, null, @"C:\..\Repo", "thread-a").IsPersistent);
        Assert.IsFalse(Key("owner-a", ConnectionTargetKind.Local, null, "/../repo", "thread-a").IsPersistent);
        Assert.IsFalse(Key("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo\CON.txt", "thread-a").IsPersistent);
        Assert.IsNull(ThreadApprovalSelectionKey.TryCreate("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo", " "));
        Assert.IsNull(ThreadApprovalSelectionKey.TryCreate("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo", new string('x', 257)));
        Assert.IsNull(ThreadApprovalSelectionKey.TryCreate("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo", "thread\nid"));

        Assert.AreEqual(ThreadApprovalSelectionStatus.SessionOnly, (await store.SaveAsync(first, "ask")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await store.LoadAsync(second)).Status);
        Assert.AreEqual("ask", (await store.LoadAsync(first)).ApprovalModeId);
        Assert.AreEqual(0, Directory.GetFiles(root).Length);
        store.ClearSession();
        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await store.LoadAsync(first)).Status);
    }

    [TestMethod]
    public async Task SelectionsAreIndependentAndSurviveNewStoreInstances()
    {
        var firstStore = new ThreadApprovalSelectionStore(root);
        var secondStore = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey first = LocalKey("thread-a");
        ThreadApprovalSelectionKey second = LocalKey("thread-b");

        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await firstStore.LoadAsync(first)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await firstStore.SaveAsync(first, "ask")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await firstStore.SaveAsync(second, "permission:profile")).Status);
        Assert.AreEqual("ask", (await secondStore.LoadAsync(first)).ApprovalModeId);
        Assert.AreEqual("permission:profile", (await secondStore.LoadAsync(second)).ApprovalModeId);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await secondStore.SaveAsync(first, "custom")).Status);
        Assert.AreEqual("custom", (await firstStore.LoadAsync(first)).ApprovalModeId);

        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await secondStore.DeleteAsync(first)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await firstStore.LoadAsync(first)).Status);
        Assert.AreEqual("permission:profile", (await firstStore.LoadAsync(second)).ApprovalModeId);
    }

    [TestMethod]
    [DataRow("{")]
    [DataRow("{\"version\":2,\"key\":\"KEY\",\"approvalModeId\":\"ask\"}")]
    [DataRow("{\"version\":\"1\",\"key\":\"KEY\",\"approvalModeId\":\"ask\"}")]
    [DataRow("{\"version\":1,\"version\":1,\"key\":\"KEY\",\"approvalModeId\":\"ask\"}")]
    public async Task InvalidAndFutureRecordsArePreservedUntilConfirmedDeletion(string contents)
    {
        var store = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        ThreadApprovalSelectionKey other = LocalKey("thread-b");
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await store.SaveAsync(other, "auto")).Status);
        string path = Path.Combine(root, key.Hash + ".json");
        contents = contents.Replace("KEY", key.Hash, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, contents);

        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await store.LoadAsync(key)).Status);
        ThreadApprovalSelectionResult saved = await store.SaveAsync(key, "full");
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, saved.Status);
        Assert.AreEqual("full", saved.ApprovalModeId);
        Assert.AreEqual("full", (await store.LoadAsync(key)).ApprovalModeId);
        Assert.AreEqual(contents, await File.ReadAllTextAsync(path));
        Assert.AreEqual(2, Directory.GetFiles(root, "*.json").Length);

        store.ClearSession();
        Assert.IsNull((await store.LoadAsync(key)).ApprovalModeId);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.DeleteAsync(key)).Status);
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual("auto", (await store.LoadAsync(other)).ApprovalModeId);
    }

    [TestMethod]
    public async Task RecordMustMatchKeyAndSelectionAndBeWithinBounds()
    {
        var store = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        string path = Path.Combine(root, key.Hash + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { version = 1, key = "wrong", approvalModeId = "ask" }));
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await store.LoadAsync(key)).Status);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { version = 1, key = key.Hash, approvalModeId = "unknown" }));
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await store.LoadAsync(key)).Status);
        await File.WriteAllTextAsync(path, new string('x', 4097));
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await store.LoadAsync(key)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidSelection, (await store.SaveAsync(key, "unknown")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidSelection, (await store.SaveAsync(key, "permission:")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidSelection, (await store.SaveAsync(key, "permission: bad")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidSelection, (await store.SaveAsync(key, "permission:" + new string('x', 257))).Status);
        Assert.AreEqual(4097L, new FileInfo(path).Length);
    }

    [TestMethod]
    public async Task UnavailableStorageKeepsSelectionButCannotReadItWithoutCheckingDeletion()
    {
        string storage = Path.Combine(root, "storage");
        var store = new ThreadApprovalSelectionStore(storage);
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        Directory.CreateDirectory(storage);
        string path = Path.Combine(storage, key.Hash + ".json");
        await File.WriteAllTextAsync(path, "{");
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await store.SaveAsync(key, "ask")).Status);
        Assert.AreEqual("ask", (await store.LoadAsync(key)).ApprovalModeId);

        Directory.Move(storage, storage + "-moved");
        await File.WriteAllTextAsync(storage, "not a directory");
        ThreadApprovalSelectionResult unavailable = await store.LoadAsync(key);
        Assert.AreEqual(ThreadApprovalSelectionStatus.StorageUnavailable, unavailable.Status);
        Assert.IsNull(unavailable.ApprovalModeId);
        ThreadApprovalSelectionKey other = LocalKey("thread-b");
        ThreadApprovalSelectionResult unsaved = await store.SaveAsync(other, "full");
        Assert.AreEqual(ThreadApprovalSelectionStatus.StorageUnavailable, unsaved.Status);
        Assert.IsNull(unsaved.ApprovalModeId);

        File.Delete(storage);
        Directory.Move(storage + "-moved", storage);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await new ThreadApprovalSelectionStore(storage).DeleteAsync(other)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.LoadAsync(other)).Status);
        Assert.AreEqual("ask", (await store.LoadAsync(key)).ApprovalModeId);
        store.ClearSession();
        Assert.IsNull((await store.LoadAsync(key)).ApprovalModeId);
    }

    [TestMethod]
    public async Task ConfirmedDeletionBlocksStaleReadsAndSavesAcrossStores()
    {
        var first = new ThreadApprovalSelectionStore(root);
        var stale = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        ThreadApprovalSelectionKey other = LocalKey("thread-b");
        string path = Path.Combine(root, key.Hash + ".json");

        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await first.SaveAsync(key, "ask")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await first.SaveAsync(other, "auto")).Status);
        await File.WriteAllTextAsync(path, "{");
        Assert.AreEqual(ThreadApprovalSelectionStatus.InvalidRecord, (await stale.SaveAsync(key, "full")).Status);
        Assert.AreEqual("full", (await stale.LoadAsync(key)).ApprovalModeId);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await first.DeleteAsync(key)).Status);
        Assert.IsFalse(File.Exists(path));
        string marker = Path.Combine(root, key.Hash + ".deleted");
        Assert.IsTrue(File.Exists(marker));
        Assert.AreEqual(0L, new FileInfo(marker).Length);

        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await stale.LoadAsync(key)).Status);
        ThreadApprovalSelectionResult rejected = await stale.SaveAsync(key, "custom");
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, rejected.Status);
        Assert.IsNull(rejected.ApprovalModeId);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await new ThreadApprovalSelectionStore(root).LoadAsync(key)).Status);
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual("auto", (await stale.LoadAsync(other)).ApprovalModeId);
    }

    [TestMethod]
    public async Task DeletionWithoutStableIdentityOnlySuppressesThisSession()
    {
        var store = new ThreadApprovalSelectionStore(root);
        ThreadApprovalSelectionKey key = Key(null, ConnectionTargetKind.Local, null, @"C:\Repo", "thread-a");
        Assert.AreEqual(ThreadApprovalSelectionStatus.SessionOnly, (await store.SaveAsync(key, "ask")).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.DeleteAsync(key)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.LoadAsync(key)).Status);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Deleted, (await store.SaveAsync(key, "full")).Status);
        Assert.AreEqual(0, Directory.GetFiles(root).Length);
        store.ClearSession();
        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await store.LoadAsync(key)).Status);
    }

    [TestMethod]
    public async Task LockContentionDoesNotBlockAndOwnerChangeCancelsPendingSave()
    {
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadApprovalSelectionStore? store = null;
        store = new ThreadApprovalSelectionStore(root, () =>
        {
            store!.ClearSession();
            waiting.TrySetResult(true);
        });
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        string lockPath = Path.Combine(root, key.Hash + ".lock");
        Task<ThreadApprovalSelectionResult> pending;
        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pending = store.SaveAsync(key, "ask");
            Assert.IsFalse(pending.IsCompleted);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await AssertCanceledAsync(pending).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await store.LoadAsync(key)).Status);
        Assert.IsFalse(File.Exists(Path.Combine(root, key.Hash + ".json")));
    }

    [TestMethod]
    public async Task CancellationWhileWaitingForLockDoesNotWrite()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ThreadApprovalSelectionStore(root, () =>
        {
            cancellation.Cancel();
            waiting.TrySetResult(true);
        });
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        using (var held = new FileStream(Path.Combine(root, key.Hash + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Task<ThreadApprovalSelectionResult> pending = store.SaveAsync(key, "ask", cancellation.Token);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(cancellation.IsCancellationRequested);
            await AssertCanceledAsync(pending).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.AreEqual(ThreadApprovalSelectionStatus.Missing, (await store.LoadAsync(key)).Status);
    }

    [TestMethod]
    public async Task ConcurrentStoresSerializeWritesWithoutDamagingOtherRecords()
    {
        ThreadApprovalSelectionKey key = LocalKey("thread-a");
        ThreadApprovalSelectionKey other = LocalKey("thread-b");
        var store = new ThreadApprovalSelectionStore(root);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, (await store.SaveAsync(other, "full")).Status);

        string[] choices = Enumerable.Range(0, 12).Select(index => $"permission:writer-{index}").ToArray();
        Task<ThreadApprovalSelectionResult>[] writes = Enumerable.Range(0, choices.Length)
            .Select(index => new ThreadApprovalSelectionStore(root).SaveAsync(key, choices[index]))
            .ToArray();
        ThreadApprovalSelectionResult[] results = await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsTrue(results.All(result => result.Status is ThreadApprovalSelectionStatus.Available
            or ThreadApprovalSelectionStatus.StorageUnavailable));
        Assert.IsTrue(results.Any(result => result.Status == ThreadApprovalSelectionStatus.Available));
        ThreadApprovalSelectionResult loaded = await store.LoadAsync(key);
        Assert.AreEqual(ThreadApprovalSelectionStatus.Available, loaded.Status);
        Assert.IsNotNull(loaded.ApprovalModeId);
        Assert.IsTrue(results.Any(result => result.Status == ThreadApprovalSelectionStatus.Available
            && result.ApprovalModeId == loaded.ApprovalModeId), "The final record must come from a successful writer.");
        Assert.AreEqual("full", (await store.LoadAsync(other)).ApprovalModeId);
        Assert.AreEqual(0, Directory.GetFiles(root, "*.tmp").Length);
    }

    private static async Task AssertCanceledAsync(Task task)
    {
        try
        {
#pragma warning disable VSTHRD003 // This assertion observes the operation started by the test.
            await task;
#pragma warning restore VSTHRD003
            Assert.Fail("The operation should have been canceled.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ThreadApprovalSelectionKey LocalKey(string threadId)
        => Key("owner-a", ConnectionTargetKind.Local, null, @"C:\Repo", threadId);

    private static ThreadApprovalSelectionKey Key(
        string? owner,
        ConnectionTargetKind? kind,
        string? fingerprint,
        string? workspace,
        string threadId)
        => ThreadApprovalSelectionKey.TryCreate(owner, kind, fingerprint, workspace, threadId)
            ?? throw new InvalidOperationException("The test identity was invalid.");
}
