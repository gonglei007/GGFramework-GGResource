using System;
using System.Collections.Generic;
using GGFramework.GGResource.Groups;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class ResourceGroupsTests
{
    [Test]
    public void EmptyBatchesCompleteAndFailuresReachBothCallbacks()
    {
        var failure = new InvalidOperationException("missing bundle");
        using var groups = new ResourceGroups((_, _, _, done) => done(failure));
        var outcomes = new List<Exception>();
        groups.Start("empty", outcomes.Add, outcomes.Add);
        Assert.That(groups.Progress("empty"), Is.EqualTo((0, 0, true, true)));

        groups.Add("broken", new GroupResourceRequest<ResourceTag>("missing", ResourceTag.Other, "missing", 0));
        groups.Start("broken", outcomes.Add, outcomes.Add);
        Assert.That(groups.Progress("broken"), Is.EqualTo((1, 1, true, true)));
        CollectionAssert.AreEqual(new Exception[] { null, null, failure, failure }, outcomes);
    }

    [Test]
    public void ClearingOneGroupIgnoresLateAndDuplicateCompletion()
    {
        var calls = new Queue<(Action<Object> Asset, Action<Exception> Done)>();
        using var groups = new ResourceGroups((_, _, asset, done) => calls.Enqueue((asset, done)));
        var tag = ResourceTag.Other;
        using var lobbyWait = groups.Listen("lobby", tag, "shared", _ => Assert.Fail("Retired wait received an asset."));
        groups.Add("lobby", new GroupResourceRequest<ResourceTag>("shared", tag, "bundle", 0));
        groups.Add("room", new GroupResourceRequest<ResourceTag>("shared", tag, "bundle", 0));
        groups.Start("lobby", null, _ => Assert.Fail("Retired batch completed again."));
        int completed = 0;
        groups.Start("room", null, _ => completed++);
        Assert.That(calls.Count, Is.EqualTo(2));
        groups.Clear("lobby");

        var borrowed = new TextAsset("borrowed") { name = "shared" };
        try
        {
            var lobby = calls.Dequeue();
            lobby.Asset(borrowed);
            lobby.Done(null);
            var room = calls.Dequeue();
            room.Asset(borrowed);
            room.Done(null);
            room.Done(null);

            Assert.That(groups.Find("lobby", tag, "shared"), Is.Null);
            Assert.That(groups.Find("room", tag, "shared").assetObject, Is.SameAs(borrowed));
            Assert.That(completed, Is.EqualTo(1));
            groups.Clear("room");
            Assert.That(borrowed != null, Is.True, "The backend owns the borrowed asset.");
        }
        finally { Object.DestroyImmediate(borrowed); }
    }

    [Test]
    public void RetainingByNameKeepsAReplacedAssetUntilGroupClear()
    {
        using var groups = new ResourceGroups((_, _, _, done) => done(null));
        var original = new TextAsset("original");
        groups.Put("lobby", ResourceTag.UI, new GroupResource("bundle", "atlas", original));
        groups.Retain("lobby", ResourceTag.UI, "atlas");
        groups.Put("lobby", ResourceTag.UI, new GroupResource("bundle", "atlas", new TextAsset("new")));
        Assert.That(original != null, Is.True);
        groups.Clear("lobby");
        Assert.That(original == null, Is.True);
    }

    [Test]
    public void ReplacementRetainsOldAssetUntilTheLastHandleIsReleased()
    {
        using var groups = new ResourceGroups((_, _, _, done) => done(null));
        var tag = ResourceTag.UI;
        var original = new TextAsset("original");
        var replacement = new TextAsset("replacement");
        groups.Put("lobby", tag, new GroupResource("bundle", "atlas", original));
        groups.Put("room", tag, new GroupResource("bundle", "atlas", original));
        Object acquired = null;
        using var lease = groups.AcquireAsset("lobby", tag, "atlas", asset => acquired = asset);
        Assert.That(acquired, Is.SameAs(original));

        groups.Put("lobby", tag, new GroupResource("bundle", "atlas", replacement));
        groups.Clear("room");
        Assert.That(original != null, Is.True);
        lease.Dispose();
        Assert.That(original == null, Is.True);
        Assert.That(groups.FindAsset("lobby", tag, "atlas"), Is.SameAs(replacement));
    }
}
