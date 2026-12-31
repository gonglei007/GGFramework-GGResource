using System;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor.Tests
{
    public sealed class ReleasePlanTests
    {
        private string root;
        private ReleaseSetStore store;

        [SetUp]
        public void Before()
        {
            root = Path.Combine(Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            store = new ReleaseSetStore(root, "1.2.3", new[] { "table" });
        }

        [TearDown]
        public void After() => Directory.Delete(root, true);

        private ReleasePointer Install(bool pending = false)
        {
            var pointer = new ReleasePointer { id = Guid.NewGuid().ToString("N"), digest = new string('a', 64) };
            store.Begin(pointer);
            if (!pending) store.MarkCommitted(new ReleaseSelection { active = pointer });
            File.WriteAllBytes(Path.Combine(store.PathFor(pointer), "data"), new byte[31]);
            return pointer;
        }

        [Test]
        public void OnlyUnreferencedCommittedOwnedInstallationsAreEligible()
        {
            var selection = new ReleaseSelection { active = Install(), previous = Install(), queued = Install(true),
                queuedBy = Guid.NewGuid().ToString("N") };
            store.Select(store.PrepareSelection(selection));
            var backup = new ReleaseSelection { active = Install(), previous = Install() };
            Assert.IsNull(store.Mirror(backup));
            var pending = Install(true);
            var foreign = Install();
            File.WriteAllText(Path.Combine(store.PathFor(foreign), ".gg-owned"), new string('0', 32));
            var retired = Install();
            var eligible = store.Retired(selection, default);
            Assert.AreEqual(retired.id, eligible.Single().Id);
            Assert.AreEqual(63, eligible.Single().Bytes);
            store.CleanRetired(selection, eligible, default);
            Assert.IsFalse(Directory.Exists(store.PathFor(retired)));
            foreach (var keep in new[] { selection.active, selection.previous, selection.queued,
                backup.active, backup.previous, pending, foreign })
                Assert.IsTrue(Directory.Exists(store.PathFor(keep)));
        }

        [Test]
        public void CleanupRechecksMirrorOwnershipAndCancellationAfterReview()
        {
            var selection = new ReleaseSelection { active = Install() };
            store.Select(store.PrepareSelection(selection));
            var stale = Install();
            var changed = Install();
            var eligible = store.Retired(selection, default);
            Assert.AreEqual(2, eligible.Count);
            Assert.Throws<OperationCanceledException>(() =>
                store.CleanRetired(selection, eligible, new CancellationToken(true)));
            Assert.IsNull(store.Mirror(new ReleaseSelection { active = stale }));
            File.Delete(Path.Combine(store.PathFor(changed), ".gg-owned"));
            store.CleanRetired(selection, eligible, default);
            Assert.IsTrue(Directory.Exists(store.PathFor(changed)));
            Assert.IsTrue(Directory.Exists(store.PathFor(stale)));
            File.WriteAllText(Path.Combine(root, "release-selection.json.bak"), "{}");
            Assert.Throws<InvalidDataException>(() => store.CleanRetired(selection, eligible, default));
            Assert.IsTrue(Directory.Exists(store.PathFor(stale)));
        }

        [Test]
        public void ManifestChangeIsIndependentOfCacheSource()
        {
            var old = new ContentFile { path = "a", length = 5, hash = "aa" };
            var next = new ContentFile { path = "a", length = 5, hash = "bb" };
            var cached = new PlannedFile("table", old, next, FileSource.Cache);
            Assert.AreEqual(FileChange.Changed, cached.Change);
            Assert.AreEqual(FileSource.Cache, cached.Source);
            Assert.AreEqual(FileChange.Unchanged, new PlannedFile("table", old, old, FileSource.Download).Change);
            Assert.AreEqual(FileChange.Added, new PlannedFile("table", null, next, FileSource.Cache).Change);
            Assert.AreEqual(FileChange.Removed, new PlannedFile("table", old, null, FileSource.None).Change);
        }
    }
}
