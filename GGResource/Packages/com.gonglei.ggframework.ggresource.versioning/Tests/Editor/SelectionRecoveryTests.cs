using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using NUnit.Framework;

namespace GGFramework.GGResource.Versioning.Tests
{
    public sealed class SelectionRecoveryTests
    {
        private const string Manifest = "release.txt";
        private const string Bundle = "payload.bundle";

        private string root;
        private BundleVersionStore<string> store;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "GGResourceSelection-" + Guid.NewGuid().ToString("N"));
            store = OpenStore();
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        [Test]
        public void InterruptedFirstActivationLeavesNoSelectedVersionAndCanBeRetried()
        {
            string staging = Stage("v1", out var hashes);
            PrepareInterruptedWrite(staging, hashes[Manifest], completeWrite: true);

            var reopened = OpenStore();
            Assert.That(reopened.ReadActiveVersion(), Is.Null);
            string retry = Stage("v1", out hashes);
            var recovered = reopened.Activate(retry, hashes);

            Assert.That(OpenStore().ReadActiveVersion().DirectoryPath, Is.EqualTo(recovered.DirectoryPath));
            Assert.That(File.Exists(Path.Combine(root, "selection.json.next")), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InterruptedReplacementPreservesActiveAndPreviousVersions(bool completeWrite)
        {
            var previous = Activate("v1");
            var active = Activate("v2");
            string staging = Stage("v3", out var hashes);
            string selectedBefore = File.ReadAllText(Path.Combine(root, "selection.json"));
            PrepareInterruptedWrite(staging, hashes[Manifest], completeWrite);

            var reopened = OpenStore();
            Assert.That(reopened.ReadActiveVersion().DirectoryPath, Is.EqualTo(active.DirectoryPath));
            Assert.That(File.ReadAllText(Path.Combine(root, "selection.json")), Is.EqualTo(selectedBefore));
            File.Delete(Path.Combine(active.DirectoryPath, Bundle));
            Assert.That(reopened.ReadActiveVersion().DirectoryPath, Is.EqualTo(previous.DirectoryPath));

            // Reconstruct the failed release in a new stage and replace the interrupted write.
            string retry = Stage("v3", out hashes);
            var repaired = reopened.Activate(retry, hashes);
            Assert.That(OpenStore().ReadActiveVersion().DirectoryPath, Is.EqualTo(repaired.DirectoryPath));
            Assert.That(File.Exists(Path.Combine(root, "selection.json.next")), Is.False);
            File.Delete(Path.Combine(repaired.DirectoryPath, Bundle));
            Assert.That(OpenStore().ReadActiveVersion().DirectoryPath, Is.EqualTo(previous.DirectoryPath));
        }

        private BundleVersionStore<string> OpenStore() => new BundleVersionStore<string>(root, Manifest,
            version => new BundleVersionManifest<string>(version, version,
                new[] { new BundleVersionEntry(Bundle, Bundle, version.Length) }));

        private BundleVersionStore<string>.Snapshot Activate(string version)
        {
            string staging = Stage(version, out var hashes);
            return store.Activate(staging, hashes);
        }

        private string Stage(string version, out Dictionary<string, string> hashes)
        {
            string staging = store.CreateStagingDirectory();
            string manifestPath = Path.Combine(staging, Manifest);
            string bundlePath = Path.Combine(staging, Bundle);
            File.WriteAllText(manifestPath, version);
            File.WriteAllText(bundlePath, version);
            hashes = new Dictionary<string, string> { [Manifest] = Sha256(manifestPath), [Bundle] = Sha256(bundlePath) };
            return staging;
        }

        private void PrepareInterruptedWrite(string staging, string manifestHash, bool completeWrite)
        {
            string id = Path.GetFileName(staging);
            string versions = Path.Combine(root, "versions");
            Directory.CreateDirectory(versions);
            Directory.Move(staging, Path.Combine(versions, id));

            // Reproduce the filesystem immediately before publication, with all or part of the pending selection.
            string pending = completeWrite
                ? $"{{\"active\":{{\"id\":\"{id}\",\"manifestSha256\":\"{manifestHash}\"}}}}"
                : "{\"active\":";
            File.WriteAllText(Path.Combine(root, "selection.json.next"), pending);
        }

        private static string Sha256(string path)
        {
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
        }
    }
}
