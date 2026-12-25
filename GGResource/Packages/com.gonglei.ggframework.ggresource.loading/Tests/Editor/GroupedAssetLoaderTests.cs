using System;
using System.Collections.Generic;
using GGFramework.GGResource.Groups;
using NUnit.Framework;
using UnityEngine;

namespace GGFramework.GGResource.Loading.Tests
{
    public class GroupedAssetLoaderTests
    {
        sealed class Handle : IDisposable
        {
            public int Count;
            public void Dispose() => Count++;
        }

        readonly List<Action<Texture2D, long, Exception>> replies = new();
        readonly List<Handle> handles = new();
        readonly List<Texture2D> assets = new();
        readonly List<Texture2D> released = new();
        GroupedAssetLoader<Texture2D, GameObject> loader;
        GameObject view;
        Texture2D bound;

        Texture2D NewAsset()
        {
            var asset = new Texture2D(2, 2);
            assets.Add(asset);
            return asset;
        }

        [SetUp]
        public void SetUp()
        {
            view = new GameObject();
            bound = null;
            loader = new(10, 1, ResourceTag.Other, (key, complete) =>
            {
                replies.Add(complete);
                var handle = new Handle();
                handles.Add(handle);
                return handle;
            }, released.Add, (_, asset) => bound = asset);
        }

        [TearDown]
        public void TearDown()
        {
            loader.Dispose();
            UnityEngine.Object.DestroyImmediate(view);
            foreach (var asset in assets) UnityEngine.Object.DestroyImmediate(asset);
            assets.Clear();
            handles.Clear();
            released.Clear();
            replies.Clear();
        }

        [Test]
        public void UnbindingOneTargetKeepsOtherReadersAndTheBorrowedEntry()
        {
            var other = new GameObject();
            try
            {
                loader.Load("shared", view);
                loader.Load("shared", other);
                loader.Unbind(view);
                Assert.AreEqual(1, loader.PendingReaders);
                Assert.AreEqual(1, replies.Count);
                var asset = NewAsset();
                replies[0](asset, 1, null);
                Assert.AreSame(asset, bound);
                Assert.AreEqual(1, loader.GroupEntries);
                Assert.AreEqual(0, released.Count);
                loader.BeginGroup("next");
                Assert.AreEqual(0, loader.GroupEntries);
                Assert.AreSame(asset, loader.Cached("shared"));
                Assert.AreEqual(1, loader.GroupEntries);
                loader.Dispose();
                Assert.AreEqual(1, released.Count);
            }
            finally { UnityEngine.Object.DestroyImmediate(other); }
        }

        [Test]
        public void SharedReadCannotOverwriteNewTarget()
        {
            loader.Load("a", view);
            loader.Load("a", view);
            loader.Load("b", view);
            Assert.AreEqual(1, replies.Count);
            replies[0](NewAsset(), 10, null);
            Assert.IsNull(bound);
            var b = NewAsset();
            replies[1](b, 10, null);
            Assert.AreSame(b, bound);
            Assert.AreEqual(0, loader.PendingReaders);
            Assert.AreEqual(20, loader.PinnedBytes);
            loader.BeginGroup("revisit");
            loader.Load("b", view);
            Assert.AreEqual(1, loader.CacheHits);
            Assert.AreEqual(1, released.Count);
            loader.TrimUnused();
            Assert.AreEqual(1, loader.CachedCount);
        }

        [Test]
        public void LateAssetReleasedWithoutClearingReplacement()
        {
            loader.Load("a", view);
            loader.BeginGroup(loader.Group);
            loader.Load("a", view);
            var late = NewAsset();
            replies[0](late, 1, null);
            Assert.AreSame(late, released[0]);
            Assert.AreEqual(1, handles[0].Count);
            Assert.AreEqual(1, loader.PendingReaders);
            var current = NewAsset();
            replies[1](current, 1, null);
            Assert.AreSame(current, bound);
            loader.Dispose();
            loader.Dispose();
            Assert.AreEqual(2, released.Count);
            Assert.AreEqual(1, handles[1].Count);
        }

        [Test]
        public void FailurePumpsQueueAndReleasesRejectedResult()
        {
            loader.Load("bad", view);
            loader.Load("next");
            replies[0](NewAsset(), -1, null);
            Assert.IsNotNull(loader.Error);
            Assert.AreEqual(1, released.Count);
            Assert.AreEqual(2, handles.Count);
            Assert.AreEqual(0, loader.PendingReaders);
            loader.ClearError();
            replies[1](NewAsset(), 3, null);
            Assert.IsNull(loader.Error);
            Assert.AreEqual(0, loader.Pending);
        }

        [Test]
        public void InlineCompletionDisposesReturnedHandle()
        {
            var handle = new Handle();
            using var sync = new GroupedAssetLoader<Texture2D, GameObject>(5, 1, ResourceTag.Other,
                (_, complete) => { complete(NewAsset(), 3, null); return handle; },
                released.Add, (_, asset) => bound = asset);
            sync.Load("sync", view);
            Assert.AreEqual(1, handle.Count);
            Assert.AreEqual(0, sync.ActiveRequests);
            Assert.AreSame(bound, sync.Cached("sync"));
        }
    }
}
