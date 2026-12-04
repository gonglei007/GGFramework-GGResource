using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Loxodon.Framework.Bundles;
using NUnit.Framework;
using UnityEngine;
using Path = System.IO.Path;

namespace GGFramework.GGResource.Tests
{
    public class BundleVersionStoreTests
    {
        private string root;
        private BundleVersionStore store;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "GGResourceVersions-" + Guid.NewGuid().ToString("N"));
            store = new BundleVersionStore(root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        [Test]
        public void MissingFileDoesNotChangeTheSelectedVersion()
        {
            var old = Activate("v1");
            string staging = BuildStage("v2", out var hashes);
            File.Delete(Path.Combine(staging, "maps", "city.bundle"));

            Assert.Catch<IOException>(() => store.Activate(staging, hashes));

            var reopened = new BundleVersionStore(root).ReadActiveVersion();
            Assert.That(reopened.Version, Is.EqualTo("v1"));
            Assert.That(reopened.DirectoryPath, Is.EqualTo(old.DirectoryPath));
            Assert.That(File.ReadAllText(Path.Combine(reopened.DirectoryPath, "ui.bundle")), Is.EqualTo("ui-v1"));
        }

        [Test]
        public void SameSizeCorruptionDoesNotActivate()
        {
            Activate("v1");
            string staging = BuildStage("v2", out var hashes);
            File.WriteAllText(Path.Combine(staging, "ui.bundle"), "ui-xx");

            Assert.Throws<InvalidDataException>(() => store.Activate(staging, hashes));

            Assert.That(new BundleVersionStore(root).ReadActiveVersion().Version, Is.EqualTo("v1"));
        }

        [Test]
        public void RestartIgnoresIncompleteStageAndInterruptedSelectionWrite()
        {
            var old = Activate("v1");
            string incomplete = BuildStage("v2", out _);
            File.Delete(Path.Combine(incomplete, "ui.bundle"));
            string promoted = BuildStage("v3", out _);
            string versions = Path.Combine(root, "versions");
            string orphan = Path.Combine(versions, Path.GetFileName(promoted));
            Directory.Move(promoted, orphan);
            // Recover from the on-disk state left by a process exit before the atomic replace.
            File.WriteAllText(Path.Combine(root, "selection.json.next"), "{\"active\":");

            var restarted = new BundleVersionStore(root);
            Assert.That(restarted.ReadActiveVersion().DirectoryPath, Is.EqualTo(old.DirectoryPath));
            Assert.That(Directory.Exists(orphan), Is.True);

            var latest = Activate("v4");
            Assert.That(restarted.ReadActiveVersion().DirectoryPath, Is.EqualTo(latest.DirectoryPath));
            File.Delete(Path.Combine(latest.DirectoryPath, "ui.bundle"));
            Assert.That(restarted.ReadActiveVersion().DirectoryPath, Is.EqualTo(old.DirectoryPath));
        }

        [Test]
        public void RestartFallsBackToTheEntirePreviousVersionAndKeepsItForTheNextUpdate()
        {
            var prior = Activate("v1");
            var current = Activate("v2");
            var reopened = new BundleVersionStore(root);

            Assert.That(reopened.ReadActiveVersion().Version, Is.EqualTo("v2"));
            File.Delete(Path.Combine(current.DirectoryPath, "maps", "city.bundle"));
            var recovered = reopened.ReadActiveVersion();
            Assert.That(recovered.DirectoryPath, Is.EqualTo(prior.DirectoryPath));
            Assert.That(File.ReadAllText(Path.Combine(recovered.DirectoryPath, "ui.bundle")), Is.EqualTo("ui-v1"));

            var repaired = Activate("v3");
            File.Delete(Path.Combine(repaired.DirectoryPath, "ui.bundle"));
            Assert.That(reopened.ReadActiveVersion().DirectoryPath, Is.EqualTo(prior.DirectoryPath));
        }

        [Test]
        public void CommitFailureAfterPromotionLeavesTheOldSelectionUsable()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("This test uses Windows file-sharing to prevent an atomic replace.");

            var prior = Activate("v1");
            string staging = BuildStage("v2", out var hashes);
            using (File.Open(Path.Combine(root, "selection.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Catch<IOException>(() => store.Activate(staging, hashes));
            }

            Assert.That(Directory.Exists(Path.Combine(root, "versions", Path.GetFileName(staging))), Is.True);
            Assert.That(new BundleVersionStore(root).ReadActiveVersion().DirectoryPath, Is.EqualTo(prior.DirectoryPath));
        }

        [Test]
        public void NoActivatedSnapshotDoesNotUseStaging()
        {
            BuildStage("v1", out _);

            Assert.That(new BundleVersionStore(root).ReadActiveVersion(), Is.Null);
        }

        private BundleVersionStore.Snapshot Activate(string version)
        {
            string staging = BuildStage(version, out var hashes);
            return store.Activate(staging, hashes);
        }

        private string BuildStage(string version, out Dictionary<string, string> expected)
        {
            string staging = store.CreateStagingDirectory();
            Directory.CreateDirectory(Path.Combine(staging, "maps"));
            var files = new Dictionary<string, string> { ["ui.bundle"] = "ui-" + version, ["maps/city.bundle"] = "map-" + version };
            var infos = new List<BundleInfo>();
            expected = new Dictionary<string, string>();
            foreach (var file in files)
            {
                string path = Path.Combine(staging, file.Key);
                File.WriteAllText(path, file.Value);
                infos.Add(new BundleInfo(file.Key, "", default, 0, new FileInfo(path).Length, file.Key));
                expected.Add(file.Key, FileSha256(path));
            }

            string manifest = Path.Combine(staging, BundleSetting.ManifestFilename);
            File.WriteAllText(manifest, new BundleManifest(infos, version).ToJson());
            expected.Add(BundleSetting.ManifestFilename, FileSha256(manifest));
            return staging;
        }

        internal static string FileSha256(string path)
        {
            using var file = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(file)).Replace("-", "");
        }
    }
}
