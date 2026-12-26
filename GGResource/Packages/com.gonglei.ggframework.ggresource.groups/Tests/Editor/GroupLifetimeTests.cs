using System;
using System.Collections.Generic;
using GGFramework.GGResource.Groups;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using Request = GGFramework.GGResource.Groups.GroupResourceRequest<GGFramework.GGResource.Groups.ResourceTag>;

public class GroupLifetimeTests
{
    private const ResourceTag Tag = ResourceTag.UI;
    private const string Group = "shop", Key = "icon";
    private readonly Queue<(Action<Object> Emit, Action<Exception> End)> reads = new();
    private ResourceGroups groups;

    [Test]
    public void SnapshotsAndViewsCannotMutateTheLiveRegistry()
    {
        var asset = new TextAsset("snapshot");
        var info = groups.RegisterAsset(Group, Tag, "bundle", Key, asset);
        Assert.IsNull(typeof(GroupResource).GetProperty("refCount").GetSetMethod());
        foreach (var field in typeof(GroupResource).GetFields())
            Assert.True(field.IsInitOnly, field.Name);
#pragma warning disable CS0618
        var table = groups.GetTable(Group, Tag);
        table.Clear();
        table["foreign"] = new GroupResource("bundle", "foreign", asset);
        Assert.AreSame(groups.Find(Group, Tag, Key), groups.Inspect(Group, Tag, Key));
#pragma warning restore CS0618
        Assert.AreEqual(1, groups.EntryCount(Group, Tag));
        Assert.AreSame(asset, groups.FindAsset(Group, Tag, Key));
        Assert.IsNull(groups.FindAsset(Group, Tag, "foreign"));
        using (groups.AcquireAsset(Group, Tag, Key, _ => { }))
            Assert.AreEqual(1, info.HoldCount);
        Assert.Zero(info.HoldCount);
        Assert.Zero(groups.EntryCount(Group, Tag));
    }

    [SetUp]
    public void SetUp()
    {
        reads.Clear();
        groups = new ResourceGroups((_, _, emit, end) => reads.Enqueue((emit, end)));
    }

    [TearDown]
    public void TearDown() => groups.Dispose();

    private GroupResource Put(string value = Key) =>
        groups.Put(Group, Tag, new GroupResource("ui", Key, new TextAsset(value) { name = Key }));

    [Test]
    public void LegacyReleaseMatchesTheOldestRetainedInstanceAcrossReplacements()
    {
        var original = Put();
        groups.Retain(Group, Tag, Key);
        var middle = Put("second");
        groups.Retain(Group, Tag, Key);
        var current = Put("third");
        groups.Release(Group, Tag, Key);
        Assert.IsTrue(original.assetObject == null);
        Assert.AreEqual(0, original.refCount);
        Assert.AreEqual(1, middle.refCount);
        groups.Release(Group, Tag, Key);
        Assert.IsTrue(middle.assetObject == null);
        Assert.AreSame(current, groups.Find(Group, Tag, Key));
        Assert.IsTrue(current.assetObject != null);
    }

    [Test]
    public void TextureAndPrefabLeasesCannotReleaseAReplacementAfterClear()
    {
        var texture = new Texture2D(2, 2);
        var prefab = new GameObject("hero");
        groups.Put(Group, Tag, new GroupResource("first", Key, texture));
        groups.Retain(Group, Tag, Key);
        var lease = groups.AcquireAsset(Group, Tag, Key, _ => { });
        groups.Put(Group, Tag, new GroupResource("second", Key, prefab));
        var next = groups.AcquireAsset(Group, Tag, Key, _ => { });
        groups.Release(Group, Tag, Key);
        Assert.IsTrue(texture != null);
        lease.Dispose();
        lease.Dispose();
        Assert.IsTrue(texture == null);
        Assert.IsTrue(prefab != null);
        groups.Retain(Group, Tag, Key);
        groups.Clear(Group);
        Assert.IsTrue(prefab == null);
        var live = Put("new");
        groups.Retain(Group, Tag, Key);
        next.Dispose();
        Assert.AreSame(live, groups.Find(Group, Tag, Key));
        groups.Release(Group, Tag, Key);
        Assert.IsTrue(live.assetObject == null);
    }

    [Test]
    public void AssetOnlyObserverCanCancelAndNeverTakesOwnership()
    {
        int calls = 0;
        Assert.AreEqual(0, groups.EntryCount(Group, Tag));
        groups.ListenAsset(Group, Tag, Key, _ => Assert.Fail("Cancelled observer ran")).Dispose();
        Object received = null;
        var wait = groups.ListenAsset(Group, Tag, Key, asset => { calls++; received = asset; });
        var row = Put();
        Assert.AreSame(row.assetObject, received);
        Assert.AreEqual(1, groups.EntryCount(Group, Tag));
        Assert.AreEqual(0, row.refCount);
        wait.Dispose();
        Assert.AreSame(received, groups.FindAsset(Group, Tag, Key));
        Put("replacement");
        Assert.AreEqual(1, calls);
        groups.Clear(Group);
        Assert.AreEqual(0, groups.EntryCount(Group, Tag));
    }

    [Test]
    public void BorrowDoesNotRetainAndCachedDeliveryIsInline()
    {
        Assert.That(groups.FindAsset(Group, Tag, Key), Is.Null);
        var row = Put();
        for (int i = 0; i < 3; i++)
            Assert.That(groups.FindAsset(Group, Tag, Key), Is.SameAs(row.assetObject));
        Assert.That(row.refCount, Is.Zero);
        bool returned = false, inline = false;
        var handle = groups.AcquireAsset(Group, Tag, Key, asset =>
            inline = !returned && asset == row.assetObject && row.refCount == 1);
        returned = true;
        Assert.That(inline, Is.True);
        handle.Dispose();
        handle.Dispose();
        Assert.That(row.assetObject == null, Is.True);
        Assert.That(groups.Find(Group, Tag, Key), Is.Null);
        Assert.That(reads, Is.Empty);
    }

    [Test]
    public void TwoHandlesSurviveNameReleaseAndRetireIndependently()
    {
        var old = Put();
        using var a = groups.AcquireAsset(Group, Tag, Key, _ => { });
        using var b = groups.Listen(Group, Tag, Key, _ => { }, retain: true);
        groups.Retain(Group, Tag, Key);
        groups.Release(Group, Tag, Key);
        groups.Release(Group, Tag, Key);
        Assert.That(old.refCount, Is.EqualTo(2));
        a.Dispose();
        a.Dispose();
        var current = Put("new");
        Assert.That(old.refCount, Is.EqualTo(1));
        Assert.That(old.assetObject != null, Is.True);
        b.Dispose();
        Assert.That(old.assetObject == null, Is.True);
        Assert.That(groups.FindAsset(Group, Tag, Key), Is.SameAs(current.assetObject));
    }

    [Test]
    public void CancellingOneConsumerDoesNotCancelTheReadOrItsPeer()
    {
        int cancelled = 0, delivered = 0, completed = 0;
        using var a = groups.AcquireAsset(Group, Tag, Key, _ => cancelled++);
        using var b = groups.AcquireAsset(Group, Tag, Key, _ => delivered++);
        Assert.That(reads, Is.Empty);
        groups.Add(Group, new Request(Key, Tag, "ui", 0));
        groups.Start(Group, null, _ => completed++);
        var read = reads.Dequeue();
        a.Dispose();
        a.Dispose();
        var source = new TextAsset("borrowed") { name = Key };
        try
        {
            read.Emit(source);
            read.End(null);
            read.Emit(source);
            read.End(new Exception());
            Assert.That((cancelled, delivered, completed), Is.EqualTo((0, 1, 1)));
            Assert.That(groups.Find(Group, Tag, Key).refCount, Is.EqualTo(1));
            b.Dispose();
            Assert.That(source != null, Is.True);
        }
        finally { Object.DestroyImmediate(source); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EmptyOrFailedReadAllowsExplicitCancellationAndRetry(bool fail)
    {
        var failure = fail ? new InvalidOperationException("offline") : null;
        int old = 0, fresh = 0;
        var outcomes = new List<Exception>();
        groups.Add(Group, new Request(Key, Tag, "ui", 0));
        using var wait = groups.AcquireAsset(Group, Tag, Key, _ => old++);
        groups.Start(Group, outcomes.Add, outcomes.Add);
        var first = reads.Dequeue();
        first.Emit(null);
        first.End(failure);
        wait.Dispose();
        Assert.That(groups.FindAsset(Group, Tag, Key), Is.Null);
        using var next = groups.AcquireAsset(Group, Tag, Key, _ => fresh++);
        groups.Start(Group, outcomes.Add, outcomes.Add);
        var second = reads.Dequeue();
        var source = new TextAsset("retry") { name = Key };
        try
        {
            first.Emit(source);
            Assert.That(fresh, Is.Zero);
            second.Emit(source);
            second.End(null);
            CollectionAssert.AreEqual(new Exception[] { failure, failure, null, null }, outcomes);
            Assert.That((old, fresh), Is.EqualTo((0, 1)));
            Assert.That(groups.Find(Group, Tag, Key).refCount, Is.EqualTo(1));
        }
        finally { Object.DestroyImmediate(source); }
    }

    [Test]
    public void CancellingInsideDeliverySkipsNextCallbackAndReleasesItsHold()
    {
        IDisposable second = null;
        int deliveries = 0;
        using var first = groups.AcquireAsset(Group, Tag, Key, _ => second.Dispose());
        second = groups.AcquireAsset(Group, Tag, Key, _ => deliveries++);
        var row = Put();
        Assert.That(deliveries, Is.Zero);
        Assert.That(row.refCount, Is.EqualTo(1));
        first.Dispose();
        Assert.That(row.assetObject == null, Is.True);
    }

    [Test]
    public void ClearInsideDeliveryInvalidatesHandlesBeforeReturnAndAllowsReuse()
    {
        int late = 0;
        using var a = groups.AcquireAsset(Group, Tag, Key, _ => groups.Clear(Group));
        using var b = groups.AcquireAsset(Group, Tag, Key, _ => late++);
        var old = Put();
        Assert.That(late, Is.Zero);
        Assert.That(old.refCount, Is.Zero);
        Assert.That(old.assetObject == null, Is.True);
        var current = Put();
        a.Dispose();
        b.Dispose();
        Assert.That(old.refCount, Is.Zero);
        Assert.That(current.assetObject != null, Is.True);
    }

    [Test]
    public void ThrowingConsumerReturnsOnlyItsOwnHold()
    {
        var row = Put();
        Assert.Throws<InvalidOperationException>(() => groups.AcquireAsset(Group, Tag, Key,
            _ => throw new InvalidOperationException("inline")));
        Assert.That(row.refCount, Is.Zero);
        LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("InvalidOperationException: delayed"));
        using var bad = groups.AcquireAsset(Group, Tag, Key, _ => throw new InvalidOperationException("delayed"));
        using var good = groups.AcquireAsset(Group, Tag, Key, _ => { });
        Assert.That(Put().refCount, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LateCompletionCannotChangeLoadingOfReusedRequest(bool replace)
    {
        var request = new Request(Key, Tag, "ui", 0);
        groups.Add(Group, request);
        int old = 0, done = 0;
        groups.Start(Group, _ => old++, _ => old++);
        var first = reads.Dequeue();
        if (!replace)
        {
            groups.Reset(Group);
            Assert.That(request.loading, Is.False);
            groups.Add(Group, request);
        }
        groups.Start(Group, null, _ => done++, replaceBatch: replace);
        first.End(null);
        Assert.That(request.loading, Is.True);
        reads.Dequeue().End(null);
        Assert.That(request.loading, Is.False);
        Assert.That((old, done), Is.EqualTo((0, 1)));
    }

    [Test]
    public void DiscardedOwnedResultsAreCollectedButLiveSharesSurvive()
    {
        using var owner = new ResourceGroups<ResourceTag, Request, GroupResource>(
            (_, _, emit, end) => reads.Enqueue((emit, end)),
            (bundle, name, obj) => new GroupResource(bundle, name, obj), ownsLoadedAssets: true);
        owner.Add(Group, new Request(Key, Tag, "ui", 0));
        owner.Start(Group, null, null);
        var old = reads.Dequeue();
        owner.Clear(Group);
        var orphan = new TextAsset("orphan");
        var shared = new TextAsset("shared");
        try
        {
            owner.Put("room", Tag, new GroupResource("ui", Key, shared), ownsAsset: false);
            old.Emit(shared);
            old.Emit(orphan);
            old.End(null);
            Assert.That(orphan == null, Is.True);
            Assert.That(shared != null, Is.True);
            Assert.That(owner.Find(Group, Tag, Key), Is.Null);
            owner.Clear("room");
            Assert.That(shared == null, Is.True);
        }
        finally
        {
            if (orphan != null) Object.DestroyImmediate(orphan);
            if (shared != null) Object.DestroyImmediate(shared);
        }
    }

    [Test]
    public void DisposedManagerCannotPublishOrStartNewWork()
    {
        int count = 0;
        using var wait = groups.AcquireAsset(Group, Tag, Key, _ => count++);
        groups.Add(Group, new Request(Key, Tag, "ui", 0));
        groups.Start(Group, null, _ => count++);
        groups.Dispose();
        groups.Dispose();
        var read = reads.Dequeue();
        var borrowed = new TextAsset("late") { name = Key };
        try
        {
            read.Emit(borrowed);
            read.End(null);
            Assert.That(count, Is.Zero);
            Assert.That(borrowed != null, Is.True);
            Assert.Throws<ObjectDisposedException>(() => groups.AcquireAsset(Group, Tag, Key, _ => { }));
            Assert.Throws<ObjectDisposedException>(() => groups.Start(Group, null, null));
        }
        finally { Object.DestroyImmediate(borrowed); }
    }
}
