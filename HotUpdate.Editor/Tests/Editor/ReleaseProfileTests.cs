using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor.Tests
{
    public class ReleaseProfileTests
    {
        private string root, source, output, current;
        private ReleaseProfile profile;
        private ReleaseGroupRule rule;

        [SetUp]
        public void SetUp()
        {
            root = "Library/ReleaseTests-" + Guid.NewGuid().ToString("N");
            source = root + "/data";
            output = root + "/out";
            current = output + "/release-sets/current.json";
            Directory.CreateDirectory(source + "/nested");
            File.WriteAllText(source + "/a.txt", "one");
            File.WriteAllText(source + "/nested/b.txt", "two");
            Directory.CreateDirectory(source + "/nested/debug");
            File.WriteAllText(source + "/nested/debug/ignored.txt", "debug");
            File.WriteAllText(source + "/skip.txt", "skip");
            File.WriteAllText(source + "/a.txt.meta", "meta");
            File.WriteAllText(source + "/ignore.csv", "ignore");
            rule = new ReleaseGroupRule { source = source, include = new[] { "**/*.txt", "**/*.meta" },
                exclude = new[] { "sk?p.txt", "**/debug/**" }, zip = true };
            profile = new ReleaseProfile { output = output, groups = new[] { rule } };
        }

        [TearDown]
        public void TearDown() => Directory.Delete(root, true);

        private string Publish() => ReleasePublisher.PublishProfile(profile, ReleasePublisher.Preview(profile));

        [TestCase("Immediate")]
        [TestCase("NextLaunch")]
        [TestCase("RestartRequired")]
        public void RuntimeContractSurvivesPublisher(string mode)
        {
            profile.runtime = "None";
            profile.host = "android-build-42";
            profile.activation = mode;
            var descriptor = JsonUtility.FromJson<ReleaseSet>(File.ReadAllText(Publish()));
            Assert.AreEqual(profile.runtime, descriptor.runtime);
            Assert.AreEqual(profile.host, descriptor.host);
            Assert.AreEqual(mode, descriptor.activation);
        }

        [TestCase("None", "", "Immediate")]
        [TestCase("None", "player", "unknown")]
        [TestCase("HybridCLR", "player", "Immediate")]
        [TestCase("HybridCLR", "player", "NextLaunch")]
        [TestCase("ToLua", "player", "Immediate")]
        public void RejectIncompleteOrUnsupportedBinding(string runtime, string host, string mode)
        {
            profile.runtime = runtime;
            profile.host = host;
            profile.activation = mode;
            Assert.Throws<InvalidDataException>(() => ReleasePublisher.Preview(profile));
            Assert.IsFalse(File.Exists(current));
        }

        [Test]
        public void AssetsOnlyRejectsExecutableFiles()
        {
            profile.runtime = "None";
            profile.host = "player";
            profile.activation = "Immediate";
            File.WriteAllText(source + "/Reward.lua", "return 1");
            rule.include = new[] { "**/*" };
            Assert.Throws<InvalidDataException>(() => ReleasePublisher.Preview(profile));
        }

        [Test]
        public void RoundTripAndReadOnlyPreview()
        {
            profile.Save(root + "/test.json");
            profile = ReleaseProfile.Load(root + "/test.json");
            var plan = ReleasePublisher.Preview(profile);
            CollectionAssert.AreEquivalent(new[] { "a.txt", "nested/b.txt" }, plan.Groups.Single().Added);
            Assert.AreEqual(6, plan.DownloadBytes);
            Assert.IsFalse(Directory.Exists(output));
            Assert.AreEqual(File.ReadAllText(Publish()), File.ReadAllText(current));
            Assert.IsTrue(File.Exists(output + "/table/v1/achieve.zip"));
            Assert.IsFalse(File.Exists(output + "/table/current.json"));
            Assert.Throws<IOException>(() => Publish());
        }

        [Test]
        public void IncrementalSetPinsReusedGroupAndBuildsDeltaFromSelectedVersion()
        {
            var asset = new ReleaseGroupRule { group = "asset", source = source, include = new[] { "a.txt" } };
            profile.groups = new[] { rule, asset };
            Assert.AreEqual(6, ReleasePublisher.Preview(profile).DownloadBytes);
            Publish();
            asset.reuse = true;
            profile.version = rule.version = ReleasePublisher.NextVersion(profile);
            Assert.AreEqual("v2", profile.version);
            File.WriteAllText(source + "/a.txt", "changed");
            File.Delete(source + "/nested/b.txt");
            File.WriteAllText(source + "/new.txt", "changed");
            var plan = ReleasePublisher.Preview(profile);
            Assert.AreEqual(7, plan.DownloadBytes);
            CollectionAssert.AreEqual(new[] { "new.txt" }, plan.Groups[0].Added);
            CollectionAssert.AreEqual(new[] { "a.txt" }, plan.Groups[0].Changed);
            CollectionAssert.AreEqual(new[] { "nested/b.txt" }, plan.Groups[0].Removed);
            var set = JsonUtility.FromJson<ReleaseSet>(File.ReadAllText(ReleasePublisher.PublishProfile(profile, plan)));
            Assert.AreEqual("v1", set.groups[1].version);
            Assert.AreEqual("v1", set.groups[0].deltaFrom);
            using var zip = ZipFile.OpenRead(output + "/table/v2/delta.zip");
            CollectionAssert.AreEquivalent(new[] { "a.txt", "new.txt" }, zip.Entries.Select(e => e.FullName));
            Assert.AreEqual("nested/b.txt", File.ReadAllText(output + "/table/v2/removed.txt").Trim());
            ReleasePublisher.RollbackSet(output, "v1");
            Assert.AreEqual("v3", ReleasePublisher.NextVersion(profile));
        }

#if UNITY_EDITOR_WIN
        [Test]
        public void PublishSetSurvivesBriefReaderAndRejectsStalePlan()
        {
            Publish();
            profile.version = rule.version = "v2";
            var pending = ReleasePublisher.Preview(profile);
            var groups = new System.Collections.Generic.Dictionary<string, string> { ["table"] = "v1" };
            var reader = File.Open(current, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Release the real Windows handle while the publisher still owns its writer lock.
            var release = new System.Threading.Thread(() => {
                System.Threading.Thread.Sleep(300);
                reader.Dispose();
            });
            release.Start();
            string descriptor;
            try { descriptor = ReleasePublisher.PublishSet(output, "other", groups); }
            finally { release.Join(); }
            Assert.AreEqual(File.ReadAllText(descriptor), File.ReadAllText(current));
            Assert.Throws<InvalidOperationException>(() => ReleasePublisher.PublishProfile(profile, pending));
            Assert.IsEmpty(Directory.GetFiles(output + "/release-sets").Where(path =>
                Path.GetFileName(path).StartsWith("current.json.", StringComparison.Ordinal)));
        }

        [Test]
        public void PersistentReaderKeepsOldPointerAndSnapshotCanBeSelectedLater()
        {
            Publish();
            string old = File.ReadAllText(current);
            var groups = new System.Collections.Generic.Dictionary<string, string> { ["table"] = "v1" };
            using (File.Open(current, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failure = Assert.Throws<IOException>(() => ReleasePublisher.PublishSet(output, "other", groups));
                TestContext.Out.WriteLine("Replace HResult 0x" + failure.HResult.ToString("X8"));
                Assert.AreEqual(old, File.ReadAllText(current));
            }
            Assert.IsEmpty(Directory.GetFiles(output + "/release-sets").Where(path =>
                Path.GetFileName(path).StartsWith("current.json.", StringComparison.Ordinal)));
            ReleasePublisher.RollbackSet(output, "other");
            Assert.AreEqual(File.ReadAllText(output + "/release-sets/other.json"), File.ReadAllText(current));
        }
#endif

        [Test]
        public void StaleApprovalNeverSwitchesCurrent()
        {
            Publish();
            string old = File.ReadAllText(current);
            profile.version = rule.version = "v2";
            var plan = ReleasePublisher.Preview(profile);
            rule.zip = false;
            Assert.Throws<InvalidOperationException>(() => ReleasePublisher.PublishProfile(profile, plan));
            rule.zip = true;
            File.WriteAllText(source + "/a.txt", "new");
            Assert.Throws<InvalidOperationException>(() => ReleasePublisher.PublishProfile(profile, plan));
            Assert.AreEqual(old, File.ReadAllText(current));
            Assert.IsFalse(Directory.Exists(output + "/table/v2"));
            var pending = ReleasePublisher.Preview(profile);
            ReleasePublisher.PublishSet(output, "other", new System.Collections.Generic.Dictionary<string, string> { ["table"] = "v1" });
            Assert.Throws<InvalidOperationException>(() => ReleasePublisher.PublishProfile(profile, pending));
        }

        [Test]
        public void InvalidSecondGroupFailsBeforeWritingFirst()
        {
            rule.clients = new[] { "1.*.*" };
            var other = new ReleaseGroupRule { group = "TABLE", source = source, clients = new[] { "2.*.*" } };
            profile.groups = new[] { rule, other };
            Assert.Throws<InvalidDataException>(() => Publish());
            other.group = "asset";
            Assert.Throws<InvalidDataException>(() => Publish());
            other.reuse = true;
            Assert.Catch<IOException>(() => Publish());
            Assert.IsFalse(Directory.Exists(output));
        }

        [TestCase("../outside")]
        [TestCase("Library/../outside")]
        [TestCase("C:/outside")]
        public void RejectsEscapes(string path)
        {
            profile.output = path;
            Assert.Throws<InvalidDataException>(() => Publish());
        }

        [Test]
        public void RejectsOverlapReservedFilesEmptyInputsAndUnknownKeys()
        {
            profile.output = source + "/out";
            Assert.Throws<InvalidDataException>(() => Publish());
            profile.output = output;
            rule.include = new[] { "*.none" };
            Assert.Throws<InvalidDataException>(() => Publish());
            rule.include = new[] { "**/*" };
            File.WriteAllText(source + "/files.txt", "reserved");
            Assert.Throws<InvalidDataException>(() => Publish());
            string path = root + "/bad.json";
            File.WriteAllText(path, JsonUtility.ToJson(profile).Replace("\"exclude\"", "\"exlcude\""));
            Assert.Catch(() => ReleaseProfile.Load(path));
            Assert.IsFalse(Directory.Exists(output));
        }

        [Test]
        public void WindowLoadsJsonWithoutPublishing()
        {
            string path = root + "/window.json";
            profile.Save(path);
            bool headless = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
            var window = headless ? ScriptableObject.CreateInstance<ReleaseManagerWindow>()
                : UnityEditor.EditorWindow.GetWindow<ReleaseManagerWindow>();
            try
            {
                window.LoadFile(path);
                var state = new UnityEditor.SerializedObject(window);
                Assert.AreEqual(output, state.FindProperty("profile.output").stringValue);
                Assert.IsFalse(Directory.Exists(output));
            }
            finally
            {
                if (headless) UnityEngine.Object.DestroyImmediate(window);
                else window.Close();
            }
        }

        [Test]
        public void ReuseChecksSnapshotAndWholeGroupRemovalIsVisible()
        {
            profile.groups = new[] { rule, new ReleaseGroupRule { group = "asset", source = source } };
            Publish();
            profile.groups = new[] { rule };
            profile.version = "v2";
            rule.reuse = true;
            var plan = ReleasePublisher.Preview(profile);
            CollectionAssert.AreEqual(new[] { "asset" }, plan.RemovedGroups);
            File.WriteAllText(output + "/table/v1/a.txt", "corrupt");
            Assert.Throws<InvalidDataException>(() => ReleasePublisher.PublishProfile(profile, plan));
            Assert.AreEqual("v1", JsonUtility.FromJson<ReleaseSet>(File.ReadAllText(current)).version);
        }

        [Test]
        public void StandalonePublicationKeepsItsOwnPointer()
        {
            string path = ReleasePublisher.Publish(new ReleaseBuild { group = "table", version = "legacy",
                source = source, output = output });
            string legacy = File.ReadAllText(path);
            Publish();
            Assert.AreEqual(legacy, File.ReadAllText(path));
        }
    }
}
