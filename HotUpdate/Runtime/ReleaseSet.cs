using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace GGFramework.GGHotUpdate
{
    // Each embedded descriptor pins one immutable group, including its file-list digest.
    [Serializable]
    public sealed class ReleaseSet
    {
        public string version;
        public ReleaseInfo[] groups;

        public static string Identifier(string name)
        {
            if (!Regex.IsMatch(ContentFile.SafePath(name), @"^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$"))
                throw new InvalidDataException("Invalid release identifier");
            return name;
        }

        public void Validate()
        {
            Identifier(version);
            if (groups == null || groups.Length == 0) throw new InvalidDataException("Empty release set");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                if (g == null || !names.Add(Identifier(g.group)) || g.manifestSha256?.Length != 64 ||
                    !g.manifestSha256.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Invalid or duplicate release group");
                Identifier(g.version);
            }
        }
    }

    // A prepared directory never moves. Consumers must only read directories from one view.
    public sealed class ReleaseView
    {
        private readonly string path;
        private readonly Dictionary<string, string> versions;
        public string Version { get; }

        internal ReleaseView(string path, ReleaseSet release)
        {
            this.path = path;
            Version = release.version;
            versions = release.groups.ToDictionary(g => g.group, g => g.version);
        }

        public string GroupVersion(string group) => versions[group];
        public string DirectoryFor(string group) => versions.ContainsKey(group)
            ? Path.Combine(path, group) : throw new KeyNotFoundException(group);
    }

    [Serializable]
    internal sealed class ReleaseCatalog
    {
        public ReleaseSet release;
        public Installation[] contents;
    }

    [Serializable]
    internal sealed class ReleasePointer
    {
        public string id, digest;
    }

    [Serializable]
    internal sealed class ReleaseSelection
    {
        public ReleasePointer active, previous;
    }

    internal sealed class ReleaseSetStore
    {
        private readonly string root, selection;
        private readonly HashSet<string> required;
        private readonly string client;

        internal ReleaseSetStore(string directory, string client, string[] groups)
        {
            root = Path.GetFullPath(directory);
            selection = Path.Combine(root, "release-selection.json");
            required = new HashSet<string>(groups.Select(ReleaseSet.Identifier), StringComparer.Ordinal);
            if (required.Count == 0 || groups.Distinct(StringComparer.OrdinalIgnoreCase).Count() != groups.Length)
                throw new ArgumentException("Expected distinct groups");
            this.client = client;
            Directory.CreateDirectory(root);
        }

        internal FileStream Acquire() => new FileStream(selection + ".writer", FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);

        internal bool Accepts(ReleaseSet release)
        {
            release.Validate();
            if (!required.SetEquals(release.groups.Select(g => g.group)))
                throw new InvalidDataException("Unexpected group set");
            return release.groups.All(g => g.Accepts(client));
        }

        internal string PathFor(ReleasePointer pointer)
        {
            if (!Guid.TryParseExact(pointer?.id, "N", out _)) throw new InvalidDataException("Invalid set ID");
            return Path.Combine(root, pointer.id);
        }

        internal ReleaseSelection Read()
        {
            if (!File.Exists(selection)) return new ReleaseSelection();
            var value = JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(selection));
            if (string.IsNullOrEmpty(value?.active?.id)) throw new InvalidDataException("Invalid set selection");
            if (string.IsNullOrEmpty(value.previous?.id)) value.previous = null;
            return value;
        }

        private static void Write(string file, object value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(value));
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        internal void Save(ReleasePointer pointer, ReleaseCatalog catalog)
        {
            string path = Path.Combine(PathFor(pointer), ".catalog");
            Write(path, catalog);
            pointer.digest = ContentFile.Digest(path);
        }

        internal ReleaseCatalog Verify(ReleasePointer pointer, CancellationToken token)
        {
            string dir = PathFor(pointer);
            string catalog = Path.Combine(dir, ".catalog");
            if (!File.Exists(catalog) || ContentFile.Digest(catalog) != pointer.digest)
                throw new InvalidDataException("Damaged release catalog");
            var data = JsonUtility.FromJson<ReleaseCatalog>(File.ReadAllText(catalog));
            if (!Accepts(data.release) || data.contents?.Length != data.release.groups.Length)
                throw new InvalidDataException("Incompatible saved release");
            for (int i = 0; i < data.contents.Length; i++)
            {
                var info = data.release.groups[i];
                var installed = data.contents[i];
                if (installed.version != info.version || installed.files.Length == 0)
                    throw new InvalidDataException("Mismatched group " + info.group);
                foreach (var file in installed.files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!file.Matches(Path.Combine(dir, info.group, ContentFile.SafePath(file.path))))
                        throw new InvalidDataException("Damaged group " + info.group);
                }
            }
            return data;
        }

        // Only this rename makes a set visible on restart. Never rewrite the old selection in place.
        internal void Select(ReleasePointer active, ReleasePointer previous, CancellationToken token)
        {
            string temp = selection + "." + Guid.NewGuid().ToString("N");
            try
            {
                Write(temp, new ReleaseSelection { active = active, previous = previous });
                token.ThrowIfCancellationRequested();
                if (File.Exists(selection)) File.Replace(temp, selection, null);
                else File.Move(temp, selection);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
