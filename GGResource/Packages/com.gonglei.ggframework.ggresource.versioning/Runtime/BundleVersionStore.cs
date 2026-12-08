using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using Path = System.IO.Path;

namespace GGFramework.GGResource.Versioning
{
    /// <summary>Publishes complete, immutable local Bundle versions through one selection file.</summary>
    public sealed class BundleVersionStore<TManifest> where TManifest : class
    {
        private readonly string root;
        private readonly string manifestName;
        private readonly string selectionPath;
        private readonly Func<string, BundleVersionManifest<TManifest>> parseManifest;

        [Serializable]
        private sealed class VersionReference
        {
            public string id;
            public string manifestSha256;
        }

        [Serializable]
        private sealed class Selection
        {
            public VersionReference active;
            public VersionReference previous;
        }

        public sealed class Snapshot
        {
            internal Snapshot(string directory, BundleVersionManifest<TManifest> manifest)
            {
                DirectoryPath = directory;
                Manifest = manifest.Value;
                Version = manifest.Version;
            }

            public string DirectoryPath { get; }
            public TManifest Manifest { get; }
            public string Version { get; }
        }

        /// <param name="rootDirectory">The caller-owned directory used for staging and versions.</param>
        /// <param name="manifestFilename">The relative path to the manifest within each version.</param>
        /// <param name="parseManifest">Parses verified UTF-8 text into Bundle metadata and the caller's manifest.</param>
        public BundleVersionStore(string rootDirectory, string manifestFilename,
            Func<string, BundleVersionManifest<TManifest>> parseManifest)
        {
            root = Path.GetFullPath(rootDirectory);
            ValidateRelativePath(manifestFilename);
            manifestName = manifestFilename;
            this.parseManifest = parseManifest ?? throw new ArgumentNullException(nameof(parseManifest));
            selectionPath = Path.Combine(root, "selection.json");
        }

        /// <summary>Returns a fresh staging directory on the same filesystem as the release store.</summary>
        public string CreateStagingDirectory()
        {
            string directory = Path.Combine(root, "staging", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }

        /// <summary>
        /// Verifies the manifest and every listed file against release-time SHA-256 digests,
        /// then selects the new version and keeps the last usable version. The caller must finish
        /// all writes to the staging directory before calling this method.
        /// </summary>
        public Snapshot Activate(string stagingDirectory, IReadOnlyDictionary<string, string> expectedSha256)
        {
            if (expectedSha256 == null) throw new ArgumentNullException(nameof(expectedSha256));

            string id = Path.GetFileName(Path.GetFullPath(stagingDirectory).TrimEnd('/', '\\'));
            if (!IsVersionId(id))
                throw new ArgumentException("Use a staging directory created by this store.", nameof(stagingDirectory));
            string stagingPath = Path.Combine(root, "staging", id);
            if (!string.Equals(stagingPath, Path.GetFullPath(stagingDirectory).TrimEnd('/', '\\'), StringComparison.Ordinal))
                throw new ArgumentException("Use a staging directory created by this store.", nameof(stagingDirectory));

            // Keep selection writers serialized across store instances and processes.
            using var writer = new FileStream(selectionPath + ".writer", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            RequirePlainDirectory(Path.Combine(root, "staging"));
            RequirePlainDirectory(stagingPath);
            string manifestSha256 = ExpectedHash(expectedSha256, manifestName);
            var manifest = ReadManifest(stagingPath, manifestSha256);
            ValidateBundles(stagingPath, manifest.Bundles, expectedSha256);

            ReadActiveVersion(out var previous);
            var active = new VersionReference { id = id, manifestSha256 = manifestSha256 };
            string versions = Path.Combine(root, "versions");
            Directory.CreateDirectory(versions);
            RequirePlainDirectory(versions);
            string promoted = Path.Combine(versions, id);

            // A promoted directory is invisible to readers until the selection file is replaced.
            Directory.Move(stagingPath, promoted);
            WriteSelection(new Selection { active = active, previous = previous });
            return new Snapshot(promoted, manifest);
        }

        /// <summary>
        /// Opens a selected snapshot. On restart a missing or invalid active snapshot falls
        /// back to the previous one. Startup rechecks the manifest, filenames and file sizes.
        /// </summary>
        public Snapshot ReadActiveVersion() => ReadActiveVersion(out _);

        private Snapshot ReadActiveVersion(out VersionReference reference)
        {
            reference = null;
            if (!File.Exists(selectionPath)) return null;

            Selection selection;
            try
            {
                using var stream = new FileStream(selectionPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                selection = JsonUtility.FromJson<Selection>(reader.ReadToEnd());
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                return null;
            }

            if (TryOpen(selection?.active, out var snapshot)) reference = selection.active;
            else if (TryOpen(selection?.previous, out snapshot)) reference = selection.previous;
            return snapshot;
        }

        private bool TryOpen(VersionReference reference, out Snapshot snapshot)
        {
            snapshot = null;
            if (reference == null || !IsVersionId(reference.id) || string.IsNullOrEmpty(reference.manifestSha256))
                return false;

            string versions = Path.Combine(root, "versions");
            string directory = Path.Combine(versions, reference.id);
            try
            {
                RequirePlainDirectory(versions);
                RequirePlainDirectory(directory);
                var manifest = ReadManifest(directory, reference.manifestSha256);
                ValidateBundles(directory, manifest.Bundles, null);
                snapshot = new Snapshot(directory, manifest);
                return true;
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                return false;
            }
        }

        private BundleVersionManifest<TManifest> ReadManifest(string directory, string expectedHash)
        {
            string path = VerifiedFilePath(directory, manifestName);
            byte[] data = File.ReadAllBytes(path);
            using var sha256 = SHA256.Create();
            AssertHash(manifestName, expectedHash, sha256.ComputeHash(data));
            var manifest = parseManifest(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'));
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version))
                throw new InvalidDataException("A bundle manifest must declare a version.");
            return manifest;
        }

        private void ValidateBundles(string directory, IReadOnlyList<BundleVersionEntry> bundles,
            IReadOnlyDictionary<string, string> expectedSha256)
        {
            if (bundles.Count == 0)
                throw new InvalidDataException("The bundle manifest contains no bundles.");

            var bundleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bundle in bundles) bundleNames.Add(bundle.Name);

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifestName };
            using var sha256 = expectedSha256 == null ? null : SHA256.Create();
            foreach (var bundle in bundles)
            {
                string name = bundle.Filename;
                if (!paths.Add(name))
                    throw new InvalidDataException("Multiple entries use the same path: " + name);
                foreach (string dependency in bundle.Dependencies ?? Array.Empty<string>())
                {
                    if (!bundleNames.Contains(dependency))
                        throw new InvalidDataException("Missing bundle dependency: " + dependency);
                }

                string path = VerifiedFilePath(directory, name);
                if (new FileInfo(path).Length != bundle.FileSize || bundle.FileSize <= 0)
                    throw new InvalidDataException("Size mismatch for " + name);
                if (sha256 == null) continue;
                using var stream = File.OpenRead(path);
                AssertHash(name, ExpectedHash(expectedSha256, name), sha256.ComputeHash(stream));
            }
        }

        private void WriteSelection(Selection selection)
        {
            string temporary = selectionPath + ".next";
            byte[] data = Encoding.UTF8.GetBytes(JsonUtility.ToJson(selection));
            File.Delete(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }

            if (File.Exists(selectionPath))
                File.Replace(temporary, selectionPath, null);
            else
                File.Move(temporary, selectionPath);
        }

        private static string VerifiedFilePath(string directory, string relative)
        {
            string[] segments = ValidateRelativePath(relative);
            string path = directory;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                path = Path.Combine(path, segments[i]);
                RequirePlainDirectory(path);
            }

            path = Path.Combine(path, segments[segments.Length - 1]);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Expected a regular file: " + relative);
            return path;
        }

        private static string[] ValidateRelativePath(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative))
                throw new InvalidDataException("Missing bundle filename.");
            string[] segments = relative.Split('/');
            foreach (string segment in segments)
            {
                if (segment.Length == 0 || segment.EndsWith(".", StringComparison.Ordinal) ||
                    segment.EndsWith(" ", StringComparison.Ordinal) ||
                    segment.IndexOfAny(new[] { '\\', ':', '#', '?', '%', '*', '"', '<', '>', '|', '\0' }) >= 0)
                    throw new InvalidDataException("Invalid relative bundle path: " + relative);
            }
            return segments;
        }

        private static void RequirePlainDirectory(string directory)
        {
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((File.GetAttributes(directory) & mask) != FileAttributes.Directory)
                throw new InvalidDataException("Expected a regular directory: " + directory);
        }

        private static string ExpectedHash(IReadOnlyDictionary<string, string> hashes, string relative)
        {
            if (!hashes.TryGetValue(relative, out string hash) || hash == null || hash.Length != 64)
                throw new InvalidDataException("Missing SHA-256 digest for " + relative);
            return hash;
        }

        private static void AssertHash(string name, string expected, byte[] hash)
        {
            string actual = BitConverter.ToString(hash).Replace("-", "");
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 mismatch for " + name);
        }

        private static bool IsVersionId(string id) =>
            Guid.TryParseExact(id, "N", out var guid) && string.Equals(id, guid.ToString("N"), StringComparison.Ordinal);

        private static bool IsReadFailure(Exception error) =>
            error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is ArgumentException || error is NotSupportedException;
    }
}
