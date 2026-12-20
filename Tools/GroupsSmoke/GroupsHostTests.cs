using GGFramework.GGResource.Groups;
using NUnit.Framework;
using UnityEngine;

public class GroupsHostTests
{
    [Test]
    public void LegacyClientKeepsOneLeaseAfterReleasingNamedReference()
    {
        const ResourceTag tag = ResourceTag.UI;
        var source = new TextAsset("backend") { name = "icon" };
        try
        {
            int reads = 0, deliveries = 0, completed = 0;
            using var groups = new ResourceGroups((_, _, emit, done) =>
            {
                reads++;
                emit(source);
                done(null);
            });
            using var hold = groups.Listen("shop", tag, "icon", row =>
            {
                if (row.assetObject == source) deliveries++;
            }, retain: true);
            groups.Add("shop", new GroupResourceRequest<ResourceTag>("icon", tag, "ui", 0));
            groups.Start("shop", null, error => { if (error == null) completed++; });
            groups.Retain("shop", tag, "icon");
            groups.Release("shop", tag, "icon");
            groups.Start("shop", null, error => { if (error == null) completed++; });
            Assert.That((reads, deliveries, completed), Is.EqualTo((1, 1, 2)));
            Assert.That(groups.Find("shop", tag, "icon").refCount, Is.EqualTo(1));
            hold.Dispose();
            Assert.That(groups.Find("shop", tag, "icon"), Is.Null);
            groups.Clear("shop");
            Assert.That(source != null, Is.True);
        }
        finally { Object.DestroyImmediate(source); }
    }
}
