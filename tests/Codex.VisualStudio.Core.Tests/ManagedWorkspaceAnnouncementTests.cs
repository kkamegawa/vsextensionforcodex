using System.Text.Json;
using System.Threading.Channels;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.TestSupport;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class ManagedWorkspaceAnnouncementTests
{
    [TestMethod]
    public void Parse_PreservesFirstValidIdAndIgnoresButtonLabels()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {"requirements":{"workspaceAnnouncements":[
              {"id":"a","message":""},
              {"id":"a","title":"First","message":"one","buttonLabel":"Run"},
              {"id":"a","title":"Second","message":"two"},
              {"id":"b","message":"three"},
              {"id":" ","message":"ignored"},
              null, 5, {"id":"c","message":42}
            ]}}
            """);

        var notices = ManagedWorkspaceAnnouncementStore.Parse(document.RootElement);
        Assert.AreEqual(2, notices.Count);
        Assert.AreEqual(("a", "First", "one"), notices[0]);
        Assert.AreEqual("b", notices[1].Id);
        Assert.AreEqual(LocalizedStrings.Get("WorkspaceAnnouncement.Title"), notices[1].Title);
    }

    [TestMethod]
    public void Parse_CountsUnicodeScalarsAndRejectsMalformedValues()
    {
        string message500 = string.Concat(Enumerable.Repeat("😀", 500));
        string title100 = string.Concat(Enumerable.Repeat("e\u0301", 50));
        JsonElement response = JsonSerializer.SerializeToElement(new
        {
            requirements = new
            {
                workspaceAnnouncements = new[]
                {
                    new { id = "a", title = title100, message = message500 },
                    new { id = "b", title = title100 + "x", message = "ok" },
                    new { id = "c", title = "ok", message = message500 + "x" },
                },
            },
        });
        var notices = ManagedWorkspaceAnnouncementStore.Parse(response);
        Assert.AreEqual(2, notices.Count);
        Assert.AreEqual(title100, notices[0].Title);
        Assert.AreEqual(message500, notices[0].Message);
        Assert.AreEqual(LocalizedStrings.Get("WorkspaceAnnouncement.Title"), notices[1].Title);

        using JsonDocument malformed = JsonDocument.Parse(
            """{"requirements":{"workspaceAnnouncements":[{"id":"bad","message":"\uD800"},{"id":"good","title":"\uD800","message":"ok"}]}}""");
        notices = ManagedWorkspaceAnnouncementStore.Parse(malformed.RootElement);
        Assert.AreEqual(1, notices.Count);
        Assert.AreEqual("good", notices[0].Id);
        Assert.AreEqual(LocalizedStrings.Get("WorkspaceAnnouncement.Title"), notices[0].Title);
    }

    [TestMethod]
    [DataRow("""{"requirements":null}""")]
    [DataRow("""{"requirements":{}}""")]
    [DataRow("""{"requirements":{"workspaceAnnouncements":null}}""")]
    [DataRow("""{"requirements":{"workspaceAnnouncements":[]}}""")]
    public void Parse_MissingOrEmptyClears(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.AreEqual(0, ManagedWorkspaceAnnouncementStore.Parse(document.RootElement).Count);
    }

    [TestMethod]
    public void BeforeSignIn_RefreshDoesNotReadOrPublishAnnouncements()
    {
        using var harness = new Harness();
        harness.Store.Refresh();
        Assert.IsFalse(harness.Reads.Reader.TryRead(out _));
        Assert.IsFalse(harness.Snapshots.Reader.TryRead(out _));
        Assert.AreEqual(0, harness.Store.GetSnapshot().Items.Count);
    }

    [TestMethod]
    public async Task Refresh_CoalescesChangesAndSharesRequirementsRead()
    {
        using var harness = new Harness();
        harness.Start();
        TaskCompletionSource<JsonElement> first = await harness.NextReadAsync();
        Task<JsonElement> diagnostic = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        harness.Store.Refresh();
        harness.Store.Refresh();
        first.SetResult(Response("old"));
        await diagnostic;
        (await harness.NextReadAsync()).SetResult(Response("new"));
        ManagedWorkspaceAnnouncements snapshot = await harness.NextSnapshotAsync();
        Assert.AreEqual("new", snapshot.Items.Single().Message);
        Assert.IsFalse(harness.Reads.Reader.TryRead(out _));
        Assert.IsFalse(harness.Snapshots.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task OwnerChangeAndReplacement_InvalidateActionsAndFenceOldReads()
    {
        using var harness = new Harness();
        harness.Store.SetOwner("owner1", false);
        await harness.NextSnapshotAsync();
        (await harness.NextReadAsync()).SetResult(Response("one"));
        ManagedWorkspaceAnnouncements first = await harness.NextSnapshotAsync();
        string action = first.Items.Single().ActionId;
        Assert.IsTrue(harness.Store.IsCurrentAction(action));
        Assert.IsNotNull(first.Items.Single().DismissalKey);

        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetResult(Response("one"));
        ManagedWorkspaceAnnouncements identical = await harness.NextSnapshotAsync();
        Assert.AreEqual(action, identical.Items.Single().ActionId);

        harness.Store.Refresh();
        TaskCompletionSource<JsonElement> oldRead = await harness.NextReadAsync();
        harness.Store.SetOwner("owner2", false);
        Assert.AreEqual(0, (await harness.NextSnapshotAsync()).Items.Count);
        Assert.IsFalse(harness.Store.IsCurrentAction(action));
        TaskCompletionSource<JsonElement> newRead = await harness.NextReadAsync();
        oldRead.SetResult(Response("obsolete"));
        newRead.SetResult(Response("two"));
        ManagedWorkspaceAnnouncements second = await harness.NextSnapshotAsync();
        Assert.AreEqual("two", second.Items.Single().Message);
        Assert.AreNotEqual(first.Items.Single().DismissalKey, second.Items.Single().DismissalKey);

        string secondAction = second.Items.Single().ActionId;
        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetResult(Response("changed"));
        ManagedWorkspaceAnnouncements changed = await harness.NextSnapshotAsync();
        Assert.IsFalse(harness.Store.IsCurrentAction(secondAction));
        Assert.AreNotEqual(secondAction, changed.Items.Single().ActionId);
        Assert.AreEqual(second.Items.Single().DismissalKey, changed.Items.Single().DismissalKey);
    }

    [TestMethod]
    public async Task SuspensionForAccountVerificationPreservesTheSameOwnersSnapshotAndDismissalIdentity()
    {
        using var harness = new Harness();
        harness.Store.SetOwner("owner1", false);
        await harness.NextSnapshotAsync();
        (await harness.NextReadAsync()).SetResult(Response("notice"));
        ManagedWorkspaceAnnouncements first = await harness.NextSnapshotAsync();

        harness.Store.Suspend();
        ManagedWorkspaceAnnouncements hidden = harness.Store.GetSnapshot();
        Assert.AreEqual(0, hidden.Items.Count);
        Assert.AreEqual(first.ScopeId, hidden.ScopeId);

        harness.Store.SetOwner("owner1", false);
        ManagedWorkspaceAnnouncements resumed = harness.Store.GetSnapshot();
        Assert.AreEqual(first.ScopeId, resumed.ScopeId);
        Assert.AreEqual(first.Items.Single().DismissalKey, resumed.Items.Single().DismissalKey);
        Assert.AreEqual(first.Items.Single().SessionDismissalKey, resumed.Items.Single().SessionDismissalKey);
        await harness.NextSnapshotAsync();
        (await harness.NextReadAsync()).SetResult(Response("notice"));
        await harness.NextSnapshotAsync();
    }

    [TestMethod]
    public async Task Failures_RetainThenExpireAndSuccessCancelsExpiry()
    {
        using var harness = new Harness();
        harness.Start();
        (await harness.NextReadAsync()).SetResult(Response("notice"));
        string action = (await harness.NextSnapshotAsync()).Items.Single().ActionId;

        for (int i = 1; i <= 3; i++)
        {
            harness.Store.Refresh();
            (await harness.NextReadAsync()).SetException(new TimeoutException());
            ManagedWorkspaceAnnouncements failed = await harness.NextSnapshotAsync();
            Assert.AreEqual(i < 3 ? 1 : 0, failed.Items.Count);
            Assert.IsTrue(failed.IsStale);
        }

        Assert.IsFalse(harness.Store.IsCurrentAction(action));
        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetResult(Response("restored"));
        await harness.NextSnapshotAsync();
        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetException(new TimeoutException());
        await harness.NextSnapshotAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.AreEqual(0, (await harness.NextSnapshotAsync()).Items.Count);

        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetResult(Response("again"));
        await harness.NextSnapshotAsync();
        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetException(new TimeoutException());
        await harness.NextSnapshotAsync();
        harness.Store.Refresh();
        (await harness.NextReadAsync()).SetResult(Response("recovered"));
        await harness.NextSnapshotAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.IsFalse(harness.Snapshots.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task Publication_ReusesCompletedDiagnosticWithoutCachingIndependentDiagnostics()
    {
        using var harness = new Harness();
        Task<JsonElement> first = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        (await harness.NextReadAsync()).SetResult(Response("first"));
        await first;

        Task<JsonElement> second = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        (await harness.NextReadAsync()).SetResult(Response("second"));
        await second;

        // The initial store generation is zero and no publication has started yet.
        var publication = await harness.Store.ReadForGenerationAsync(0, 0).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0L, publication.Generation);
        Assert.AreEqual("second", ManagedWorkspaceAnnouncementStore.Parse(publication.Response.GetValueOrDefault()).Single().Message);
        Assert.IsFalse(harness.Reads.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task DiagnosticReadBeforeReloadCannotPublishAsTheReload()
    {
        using var harness = new Harness();
        harness.Start();
        Task<JsonElement> diagnostic = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        TaskCompletionSource<JsonElement> old = await harness.NextReadAsync();
        harness.Store.Refresh();
        Task<JsonElement> refreshedDiagnostic = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        old.SetResult(Response("before reload"));
        await diagnostic;
        TaskCompletionSource<JsonElement> fresh = await harness.NextReadAsync();
        Assert.IsFalse(refreshedDiagnostic.IsCompleted);
        fresh.SetResult(Response("after reload"));
        Assert.AreEqual("after reload", ManagedWorkspaceAnnouncementStore.Parse(await refreshedDiagnostic).Single().Message);
        Assert.AreEqual("after reload", (await harness.NextSnapshotAsync()).Items.Single().Message);
    }

    [TestMethod]
    public async Task FailedOldRead_DoesNotLoopOrSatisfyNewGeneration()
    {
        using var harness = new Harness();
        harness.Start();
        TaskCompletionSource<JsonElement> old = await harness.NextReadAsync();
        harness.Store.Refresh();
        Task<JsonElement> diagnostic = harness.Store.ReadRequirementsAsync(CancellationToken.None);
        old.SetException(new TimeoutException());
        TaskCompletionSource<JsonElement> fresh = await harness.NextReadAsync();
        fresh.SetResult(Response("fresh"));
        Assert.AreEqual("fresh", ManagedWorkspaceAnnouncementStore.Parse(await diagnostic.WaitAsync(TimeSpan.FromSeconds(5))).Single().Message);
        Assert.AreEqual("fresh", (await harness.NextSnapshotAsync()).Items.Single().Message);
        Assert.IsFalse(harness.Reads.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task ResumeAndStaleTimer_RecheckWallClockWithoutExpiringNewerData()
    {
        var clock = new AdversarialClock();
        var snapshots = Channel.CreateUnbounded<ManagedWorkspaceAnnouncements>();
        bool fail = false;
        using var store = new ManagedWorkspaceAnnouncementStore(
            _ => fail ? Task.FromException<JsonElement>(new TimeoutException()) : Task.FromResult(Response("notice")),
            snapshot => { snapshots.Writer.TryWrite(snapshot); return Task.CompletedTask; },
            clock, "endpoint", CancellationToken.None);

        store.SetOwner("owner", false);
        await snapshots.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await snapshots.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        async Task<ManagedWorkspaceAnnouncements> RefreshAsync()
        {
            store.Refresh();
            return await snapshots.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        await RefreshAsync();
        fail = true;
        await RefreshAsync();
        fail = false;
        await RefreshAsync();
        fail = true;
        ManagedWorkspaceAnnouncements stale = await RefreshAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        clock.Fire(0);
        Assert.IsTrue(store.IsCurrentAction(stale.Items.Single().ActionId));
        Assert.IsFalse(snapshots.Reader.TryRead(out _));

        clock.Advance(TimeSpan.FromMinutes(15));
        ManagedWorkspaceAnnouncements resumed = store.GetSnapshot();
        Assert.AreEqual(0, resumed.Items.Count);
        Assert.IsFalse(store.IsCurrentAction(stale.Items.Single().ActionId));
        await snapshots.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        clock.Fire(1);
        Assert.IsFalse(snapshots.Reader.TryRead(out _));
    }

    private sealed class AdversarialClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        private readonly List<(TimerCallback Callback, object? State)> callbacks = [];

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callbacks.Add((callback, state));
            return new InertTimer();
        }

        public void Advance(TimeSpan duration) => now += duration;

        public void Fire(int index) => callbacks[index].Callback(callbacks[index].State);

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static JsonElement Response(string message)
        => JsonSerializer.SerializeToElement(new
        {
            requirements = new { workspaceAnnouncements = new[] { new { id = "id", title = "title", message } } },
        });

    private sealed class Harness : IDisposable
    {
        public ApprovalTestTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);
        public Channel<TaskCompletionSource<JsonElement>> Reads { get; } = Channel.CreateUnbounded<TaskCompletionSource<JsonElement>>();
        public Channel<ManagedWorkspaceAnnouncements> Snapshots { get; } = Channel.CreateUnbounded<ManagedWorkspaceAnnouncements>();
        public ManagedWorkspaceAnnouncementStore Store { get; }

        public Harness()
        {
            Store = new ManagedWorkspaceAnnouncementStore(
                _ =>
                {
                    var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Reads.Writer.TryWrite(completion);
                    return completion.Task;
                },
                snapshot =>
                {
                    Snapshots.Writer.TryWrite(snapshot);
                    return Task.CompletedTask;
                },
                Clock,
                "endpoint",
                CancellationToken.None);
        }

        public void Start()
        {
            Store.SetOwner("owner", false);
            Assert.IsTrue(Snapshots.Reader.TryRead(out _));
        }

        public Task<TaskCompletionSource<JsonElement>> NextReadAsync()
            => Reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public Task<ManagedWorkspaceAnnouncements> NextSnapshotAsync()
            => Snapshots.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public void Dispose() => Store.Dispose();
    }
}
