using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GGFramework.GGResource.Versioning;
using UnityEngine;

namespace GGFramework.GGHotUpdate
{
    [Serializable]
    public sealed class HotfixQuery
    {
        public string deviceId, channel, version, platform, group, clientLang, branch;
    }

    [Serializable]
    public sealed class HotfixResponse
    {
        public int code;
        public ReleaseInfo data;
    }

    [Serializable]
    public sealed class ReleaseInfo
    {
        public string version, plistName, tablesMD5, manifestSha256, archive, archiveSha256, group;
        public string deltaFrom, deltaSha256;
        public long archiveBytes, deltaBytes;
        public string[] dataUrlList, enableClientVersions;

        public bool Accepts(string client)
        {
            var parts = (client ?? "").Split('.');
            return parts.Length == 3 && parts.All(Numeric) && enableClientVersions != null &&
                enableClientVersions.Any(pattern =>
                {
                    var match = (pattern ?? "").Split('.');
                    return match.Length == 3 && match.Select((p, i) => p == "*" || p == parts[i]).All(x => x);
                });
        }

        private static bool Numeric(string s) => s.Length > 0 && s.All(c => c >= '0' && c <= '9');
    }

    [Serializable]
    public sealed class ContentFile
    {
        public string path, hash;
        public long length;

        public static string Digest(string file, bool legacy = false) =>
            Digest(file, legacy, default);

        internal static string Digest(string file, bool legacy, System.Threading.CancellationToken token)
        {
            using HashAlgorithm algorithm = legacy ? (HashAlgorithm)MD5.Create() : SHA256.Create();
            using var stream = File.OpenRead(file);
            // One short-lived buffer per worker, not one 64 KiB allocation per asset.
            var pool = System.Buffers.ArrayPool<byte>.Shared;
            var block = pool.Rent(65536);
            try
            {
                int read;
                while ((read = stream.Read(block, 0, 65536)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    algorithm.TransformBlock(block, 0, read, null, 0);
                }
            }
            finally { pool.Return(block); }
            algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(algorithm.Hash).Replace("-", "").ToLowerInvariant();
        }

        public bool Matches(string file) => File.Exists(file) &&
            (length < 0 || new FileInfo(file).Length == length) &&
            string.Equals(hash, Digest(file, hash.Length == 32), StringComparison.OrdinalIgnoreCase);

        private static readonly char[] InvalidPathChars = "\\:#?%*\"<>|".ToCharArray();

        public static string SafePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(InvalidPathChars) >= 0)
                throw new InvalidDataException("Invalid release path: " + path);
            foreach (char c in path)
                if (char.IsControl(c)) throw new InvalidDataException("Invalid release path: " + path);
            // Most manifests use flat names. Avoid a split array for every verification.
            if (path.IndexOf('/') < 0) CheckSegment(path);
            else foreach (string part in path.Split('/')) CheckSegment(part);
            return path;
        }

        private static void CheckSegment(string part)
        {
            if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.Trim() != part ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new InvalidDataException("Invalid release segment: " + part);
        }

        // Legacy manifest: /relative/path|md5[|length]. New publishers write SHA-256.
        public static ContentFile[] Parse(string text, bool allowLegacy = false)
        {
            var entries = new Dictionary<string, ContentFile>(StringComparer.OrdinalIgnoreCase);
            using var reader = new StringReader(text);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var columns = line.Split('|');
                if (columns.Length != 3 && !(allowLegacy && columns.Length == 2))
                    throw new InvalidDataException("Expected path|hash|length");
                string name = columns[0];
                if (allowLegacy && name.StartsWith("/", StringComparison.Ordinal)) name = name.Substring(1);
                string path = SafePath(name);
                string hash = columns[1];
                long size = -1;
                if ((hash.Length != 64 && !(allowLegacy && hash.Length == 32)) || !hash.All(Uri.IsHexDigit) ||
                    (columns.Length == 3 && (!long.TryParse(columns[2], NumberStyles.None,
                        CultureInfo.InvariantCulture, out size) || size <= 0)) ||
                    !entries.TryAdd(path, new ContentFile { path = path, hash = hash, length = size }))
                    throw new InvalidDataException("Invalid or duplicate content: " + path);
            }
            if (entries.Count == 0) throw new InvalidDataException("Empty release");
            foreach (string path in entries.Keys)
                for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                    if (entries.ContainsKey(path.Substring(0, i)))
                        throw new InvalidDataException("Conflicting file and directory: " + path);
            return entries.Values.ToArray();
        }
    }

    [Serializable]
    public sealed class Installation
    {
        public string version;
        public ContentFile[] files;
        public string manifest;

        internal static BundleVersionManifest<Installation> Parse(string json)
        {
            var value = JsonUtility.FromJson<Installation>(json);
            if (value?.files == null) throw new InvalidDataException("Missing files");
            return new BundleVersionManifest<Installation>(value, value.version,
                value.files.Select(f => new BundleVersionEntry(f.path, "content/" + f.path, f.length)).ToArray());
        }
    }
}
