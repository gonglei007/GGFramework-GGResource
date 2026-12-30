using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor
{
    [Serializable]
    public sealed class ReleaseBuild
    {
        public string source, output, group, version;
        public string[] clients = { "*.*.*" };
        public bool zip;
        public string[] mirrors;
    }

    public static partial class ReleasePublisher
    {
        // CI: -executeMethod GGFramework.GGHotUpdate.Editor.ReleasePublisher.Build -ggRelease config.json
        [MenuItem("GGFramework/Hot Update/Publish release from JSON")]
        public static void Build()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-ggRelease");
            string file = index >= 0 ? args[index + 1] : Application.isBatchMode
                ? throw new ArgumentException("Missing -ggRelease")
                : EditorUtility.OpenFilePanel("Release build", "", "json");
            if (!string.IsNullOrEmpty(file)) Debug.Log(Publish(JsonUtility.FromJson<ReleaseBuild>(File.ReadAllText(file))));
        }

        // Immutable snapshots under output/group/version. Only current.json is replaceable.
        public static string Publish(ReleaseBuild build)
        {
            string source = Path.GetFullPath(build.source).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
            string group = Segment(build.group), version = Segment(build.version);
            if (group.Equals("release-sets", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Reserved group");
            string root = Path.GetFullPath(Path.Combine(build.output, group));
            if ((root + Path.DirectorySeparatorChar).StartsWith(source, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Output inside source");
            string release = Path.Combine(root, version);
            Directory.CreateDirectory(root);
            using var writer = new FileStream(Path.Combine(root, ".publish"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (Directory.Exists(release)) throw new IOException("Release already exists: " + release);
            string current = Path.Combine(root, "current.json");
            var previous = new Dictionary<string, string>();
            string last = null;
            if (File.Exists(current))
            {
                last = JsonUtility.FromJson<HotfixResponse>(File.ReadAllText(current)).data.version;
                previous = ContentFile.Parse(File.ReadAllText(Path.Combine(root, Segment(last), "files.txt")))
                    .ToDictionary(x => x.path, x => x.hash);
            }

            WriteSnapshot(build, source, root, last, previous, Enumerate(source));
            Select(root, version);
            return current;
        }

        private static void WriteSnapshot(ReleaseBuild build, string source, string root, string last,
            Dictionary<string, string> previous, IEnumerable<string> inputs, bool staged = false)
        {
            string group = build.group, version = build.version;
            string release = Path.Combine(root, version);
            // A profile already owns a private staging tree. Avoid a second GUID and rename
            // inside it (Unity's Windows file APIs still encounter MAX_PATH).
            string temp = staged ? release : Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var lines = new List<string>();
                var changed = new List<string>();
                foreach (string file in inputs.OrderBy(x => x, StringComparer.Ordinal))
                {
                    string name = ContentFile.SafePath(file.Substring(source.Length).Replace('\\', '/'));
                    if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    CheckName(name);
                    string dest = Path.Combine(temp, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    File.Copy(file, dest);
                    string hash = ContentFile.Digest(dest);
                    lines.Add(name + "|" + hash + "|" + new FileInfo(dest).Length);
                    if (!previous.TryGetValue(name, out string old) || old != hash) changed.Add(name);
                    previous.Remove(name);
                }
                string text = string.Join("\n", lines) + "\n";
                var files = ContentFile.Parse(text);
                string list = Path.Combine(temp, "files.txt");
                File.WriteAllText(list, text);
                File.WriteAllLines(Path.Combine(temp, "removed.txt"), previous.Keys.OrderBy(x => x, StringComparer.Ordinal));
                Pack(temp, "delta.zip", changed);
                if (build.zip) Pack(temp, "achieve.zip", files.Select(x => x.path));
                var info = new ReleaseInfo
                {
                    group = group, version = version, plistName = "files.txt", enableClientVersions = build.clients,
                    manifestSha256 = ContentFile.Digest(list), tablesMD5 = ContentFile.Digest(list, true),
                    archive = build.zip ? "achieve.zip" : null,
                    archiveBytes = build.zip ? new FileInfo(Path.Combine(temp, "achieve.zip")).Length : 0,
                    deltaFrom = last,
                    deltaBytes = last != null ? new FileInfo(Path.Combine(temp, "delta.zip")).Length : 0,
                    deltaSha256 = last != null ? ContentFile.Digest(Path.Combine(temp, "delta.zip")) : null,
                    archiveSha256 = build.zip ? ContentFile.Digest(Path.Combine(temp, "achieve.zip")) : null,
                    dataUrlList = build.mirrors?.Length > 0 ? build.mirrors : new[] { "./" + version + "/" }
                };
                if (info.enableClientVersions == null || info.enableClientVersions.Length == 0 ||
                    info.enableClientVersions.Any(s => s == null || !System.Text.RegularExpressions.Regex.IsMatch(
                        s, @"^([0-9]+|\*)(\.([0-9]+|\*)){2}$")))
                    throw new ArgumentException("Invalid client patterns");
                string json = JsonUtility.ToJson(new HotfixResponse { code = 200, data = info }, true);
                File.WriteAllText(Path.Combine(temp, "release.json"), json);
                if (!staged) MoveSnapshot(temp, release);
            }
            finally { if (!staged && Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        private static void MoveSnapshot(string source, string target)
        {
            // Readers on Windows can briefly hold files open after the digest pass.
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Move(source, target); return; }
                catch (IOException e) when (e.GetType() == typeof(IOException) && attempt < 4 &&
                    Directory.Exists(source) && !Directory.Exists(target) && !File.Exists(target))
                {
                    System.Threading.Thread.Sleep(100 << attempt);
                }
            }
        }

        public static void Rollback(string output, string group, string version)
        {
            string root = Path.Combine(output, Segment(group));
            using var writer = new FileStream(Path.Combine(root, ".publish"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            Select(root, Segment(version));
        }

        private static void Select(string root, string version)
        {
            string json = ReadGroup(root, version);
            ReplaceCurrent(root, json);
        }

        private static string ReadGroup(string root, string version)
        {
            string dir = Path.Combine(root, version);
            string json = File.ReadAllText(Path.Combine(dir, "release.json"));
            var info = JsonUtility.FromJson<HotfixResponse>(json).data;
            string list = Path.Combine(dir, "files.txt");
            if (info.group != Path.GetFileName(root) || info.version != version || ContentFile.Digest(list) != info.manifestSha256 ||
                ContentFile.Parse(File.ReadAllText(list)).Any(f => !f.Matches(Path.Combine(dir, f.path))) ||
                (info.deltaBytes > 0 && (new FileInfo(Path.Combine(dir, "delta.zip")).Length != info.deltaBytes ||
                    ContentFile.Digest(Path.Combine(dir, "delta.zip")) != info.deltaSha256)) ||
                (!string.IsNullOrEmpty(info.archive) && ContentFile.Digest(Path.Combine(dir, "achieve.zip")) != info.archiveSha256))
                throw new InvalidDataException("Incomplete release: " + version);
            return json;
        }

        // Use immutable release.json files, never a sequence of mutable group/current.json reads.
        public static string PublishSet(string output, string version, IReadOnlyDictionary<string, string> groups)
        {
            string root = Path.Combine(output, "release-sets");
            Directory.CreateDirectory(root);
            using var writer = new FileStream(Path.Combine(root, ".publish"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            return PublishSetLocked(output, version, groups);
        }

        private static string PublishSetLocked(string output, string version, IReadOnlyDictionary<string, string> groups, ReleaseProfile profile = null)
        {
            string root = Path.Combine(output, "release-sets");
            if (string.Equals(version, "current", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(version, "protected", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Reserved set version");
            string path = Path.Combine(root, Segment(version) + ".json");
            if (File.Exists(path)) throw new IOException("Release set already exists");
            var entries = groups.Select(pair =>
            {
                string group = Segment(pair.Key);
                string json = ReadGroup(Path.Combine(output, group), Segment(pair.Value));
                var info = JsonUtility.FromJson<HotfixResponse>(json).data;
                info.dataUrlList = info.dataUrlList.Select(url =>
                    Uri.TryCreate(url, UriKind.Absolute, out _) || url.StartsWith("/", StringComparison.Ordinal)
                        ? url : "../" + group + "/" + url).ToArray();
                return info;
            }).ToArray();
            var release = new ReleaseSet { version = version, groups = entries,
                runtime = profile?.runtime, host = profile?.host, activation = profile?.activation };
            release.Validate();
            ValidateCompatibility(release);
            string descriptor = JsonUtility.ToJson(release, true);
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, descriptor);
                File.Move(temp, path);
                ReplaceCurrent(root, descriptor);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return path;
        }

        // Intersect alternatives component by component. Pairwise checks alone do not
        // guarantee that a single client can install every group.
        public static void ValidateCompatibility(ReleaseSet release, params string[] clients)
        {
            var possible = new HashSet<string> { "*.*.*" };
            foreach (var group in release.groups)
            {
                var next = new HashSet<string>();
                foreach (string pattern in group.enableClientVersions ?? Array.Empty<string>())
                {
                    if (pattern == null || !System.Text.RegularExpressions.Regex.IsMatch(pattern,
                        @"^([0-9]+|\*)(\.([0-9]+|\*)){2}\z"))
                        throw new InvalidDataException("Invalid client version pattern");
                    string[] right = pattern.Split('.');
                    foreach (string candidate in possible)
                    {
                        string[] left = candidate.Split('.');
                        if (left.Where((v, i) => v != "*" && right[i] != "*" && v != right[i]).Any()) continue;
                        next.Add(string.Join(".", left.Select((v, i) => v == "*" ? right[i] : v)));
                    }
                }
                possible = next;
                if (possible.Count == 0 || clients.Any(c => !group.Accepts(c)))
                    throw new InvalidDataException("No compatible target for " + group.group);
            }
        }

        public static void RollbackSet(string output, string version)
        {
            string root = Path.Combine(output, "release-sets");
            using var writer = new FileStream(Path.Combine(root, ".publish"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            string json = File.ReadAllText(Path.Combine(root, Segment(version) + ".json"));
            var release = JsonUtility.FromJson<ReleaseSet>(json);
            release.Validate();
            ValidateCompatibility(release);
            if (release.version != version) throw new InvalidDataException("Wrong release set");
            foreach (var info in release.groups)
            {
                var group = ReadGroup(Path.Combine(output, info.group), info.version);
                if (JsonUtility.FromJson<HotfixResponse>(group).data.manifestSha256 != info.manifestSha256)
                    throw new InvalidDataException("Group manifest changed");
            }
            ReplaceCurrent(root, json);
        }

        private static bool IsReaderConflict(IOException error)
        {
            // Windows sharing/lock violations and ERROR_UNABLE_TO_REMOVE_REPLACED.
            return error.HResult == unchecked((int)0x80070020) ||
                   error.HResult == unchecked((int)0x80070021) ||
                   error.HResult == unchecked((int)0x80070497);
        }

        private static void ReplaceCurrent(string root, string json)
        {
            string current = Path.Combine(root, "current.json");
            string next = current + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(next, json);
                if (!File.Exists(current))
                {
                    File.Move(next, current);
                    return;
                }

                // The publisher owns .publish. Retry only the pointer swap, never the build or approval.
                for (int attempt = 0; ; attempt++)
                {
                    try { File.Replace(next, current, null); return; }
                    catch (IOException error) when (attempt < 4 && IsReaderConflict(error) &&
                        File.Exists(next) && File.Exists(current))
                    {
                        System.Threading.Thread.Sleep(100 << attempt);
                    }
                }
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }

        private static void CheckName(string name)
        {
            if (new[] { "files.txt", "achieve.zip", "delta.zip", "release.json", "removed.txt" }
                .Contains(ContentFile.SafePath(name).Split('/')[0], StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Reserved release filename: " + name);
        }

        private static string Segment(string s) =>
            System.Text.RegularExpressions.Regex.IsMatch(ContentFile.SafePath(s), @"^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$")
                ? s : throw new ArgumentException("Invalid release identifier");

        private static IEnumerable<string> Enumerate(string source)
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked source: " + source);
            foreach (string path in Directory.EnumerateFileSystemEntries(source))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked file: " + path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    foreach (var file in Enumerate(path)) yield return file;
                }
                else yield return path;
            }
        }

        private static void Pack(string root, string name, IEnumerable<string> paths)
        {
            using var zip = ZipFile.Open(Path.Combine(root, name), ZipArchiveMode.Create);
            foreach (string path in paths)
            {
                var entry = zip.CreateEntry(path);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var output = entry.Open();
                using var input = File.OpenRead(Path.Combine(root, path));
                input.CopyTo(output);
            }
        }
    }
}
