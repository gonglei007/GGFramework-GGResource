using System;
using System.Collections.Generic;
using System.Linq;
using GGFramework.GGResource.Versioning;
using Loxodon.Framework.Bundles;

namespace GGFramework.GGResource
{
    /// <summary>Adapts the version store to the full project's Loxodon manifest and default path.</summary>
    public sealed class BundleVersionStore
    {
        private readonly BundleVersionStore<BundleManifest> store;

        public sealed class Snapshot
        {
            internal Snapshot(BundleVersionStore<BundleManifest>.Snapshot snapshot)
            {
                DirectoryPath = snapshot.DirectoryPath;
                Manifest = snapshot.Manifest;
            }

            public string DirectoryPath { get; }
            public BundleManifest Manifest { get; }
            public string Version => Manifest.Version;
        }

        public BundleVersionStore(string rootDirectory)
        {
            store = new BundleVersionStore<BundleManifest>(rootDirectory, BundleSetting.ManifestFilename, ReadManifest);
        }

        public static BundleVersionStore OpenDefault() =>
            new BundleVersionStore(BundleUtil.GetStorableDirectory().TrimEnd('/', '\\') + "-versions");

        public string CreateStagingDirectory() => store.CreateStagingDirectory();

        public Snapshot Activate(string stagingDirectory, IReadOnlyDictionary<string, string> expectedSha256) =>
            new Snapshot(store.Activate(stagingDirectory, expectedSha256));

        public Snapshot ReadActiveVersion()
        {
            var selected = store.ReadActiveVersion();
            return selected == null ? null : new Snapshot(selected);
        }

        private static BundleVersionManifest<BundleManifest> ReadManifest(string json)
        {
            var manifest = BundleManifest.Parse(json);
            if (manifest == null) return null;

            return new BundleVersionManifest<BundleManifest>(manifest, manifest.Version,
                (manifest.GetAll() ?? Array.Empty<BundleInfo>()).Select(bundle => new BundleVersionEntry(
                    bundle.Name, bundle.Filename, bundle.FileSize, bundle.Dependencies)).ToArray());
        }
    }
}
