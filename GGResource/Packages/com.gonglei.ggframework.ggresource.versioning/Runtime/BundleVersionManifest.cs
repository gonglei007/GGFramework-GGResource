using System;
using System.Collections.Generic;

namespace GGFramework.GGResource.Versioning
{
    /// <summary>A file and its dependencies as declared by the caller's Bundle manifest.</summary>
    public readonly struct BundleVersionEntry
    {
        public BundleVersionEntry(string name, string filename, long fileSize, IReadOnlyList<string> dependencies = null)
        {
            Name = name;
            Filename = filename;
            FileSize = fileSize;
            Dependencies = dependencies ?? Array.Empty<string>();
        }

        public string Name { get; }
        public string Filename { get; }
        public long FileSize { get; }
        public IReadOnlyList<string> Dependencies { get; }
    }

    /// <summary>Describes which files to validate while retaining the caller's parsed manifest.</summary>
    public sealed class BundleVersionManifest<TManifest> where TManifest : class
    {
        public BundleVersionManifest(TManifest value, string version, IReadOnlyList<BundleVersionEntry> bundles)
        {
            Value = value ?? throw new ArgumentNullException(nameof(value));
            Version = version;
            Bundles = bundles ?? throw new ArgumentNullException(nameof(bundles));
        }

        public TManifest Value { get; }
        public string Version { get; }
        public IReadOnlyList<BundleVersionEntry> Bundles { get; }
    }
}
