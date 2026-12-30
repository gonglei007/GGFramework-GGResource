using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GGFramework.GGHotUpdate.Editor
{
    [Serializable]
    public sealed class ReleaseProfile
    {
        public int schema = 1;
        public string runtime = "", host = "", activation = "";
        public HybridContract hybrid;
        public string output = "Build/HotUpdate", version = "v1";
        public ReleaseGroupRule[] groups = { new ReleaseGroupRule() };

        public static ReleaseProfile Load(string path)
        {
            var json = JObject.Parse(File.ReadAllText(path), new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            if (json["schema"]?.Type != JTokenType.Integer || (int?)json["schema"] != 1 ||
                json["output"]?.Type != JTokenType.String || json["version"]?.Type != JTokenType.String ||
                !(json["groups"] is JArray groups) || groups.Any(g => !(g is JObject) ||
                g["group"]?.Type != JTokenType.String || g["version"]?.Type != JTokenType.String ||
                ((bool?)g["reuse"] != true && (!(g["include"] is JArray) || g["source"]?.Type != JTokenType.String))))
                throw new InvalidDataException("Expected schema 1, output, version and explicit group rules");
            return json.ToObject<ReleaseProfile>(JsonSerializer.Create(new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Error
            }));
        }

        public void Save(string path) => File.WriteAllText(path, JsonUtility.ToJson(this, true) + "\n");
    }

    [Serializable]
    public sealed class ReleaseGroupRule
    {
        public string group = "table", version = "v1";
        public bool reuse;
        public string source = "Assets/HotData";
        public string[] include = { "**/*" }, exclude = Array.Empty<string>();
        public string[] clients = { "*.*.*" };
        public bool zip;

        // Anchored paths. ** occupies a complete directory component.
        internal static Regex Glob(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Contains("\\") || pattern.Contains(":"))
                throw new InvalidDataException("Invalid glob: " + pattern);
            var parts = pattern.Split('/');
            string expression = @"\A";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part == "**") { expression += i < parts.Length - 1 ? "(?:[^/]+/)*" : ".+"; continue; }
                if (part == "" || part == "." || part == ".." || part.Contains("**"))
                    throw new InvalidDataException("Invalid glob: " + pattern);
                expression += Regex.Escape(part).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
                if (i < parts.Length - 1) expression += "/";
            }
            return new Regex(expression + @"\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
    }

    public sealed class ReleasePreview
    {
        public sealed class Group
        {
            public string Name, From, To;
            public bool Reuse;
            public string[] Added, Changed, Removed;
            internal ContentFile[] Files, Previous;
            internal string Source;
            internal string Manifest => string.Concat(Files.Select(f => $"{f.path}|{f.hash}|{f.length}\n"));
        }

        public Group[] Groups { get; internal set; }
        public string[] RemovedGroups { get; internal set; }
        public long DownloadBytes { get; internal set; }
        internal string Profile, Baseline, Output;
    }

    public static partial class ReleasePublisher
    {
        private static string ProjectDirectory(string relative)
        {
            string path = Directory.GetParent(Application.dataPath).FullName;
            foreach (string component in ContentFile.SafePath(relative).Split('/'))
            {
                path = Path.Combine(path, component);
                RejectLink(path);
            }
            return path;
        }

        private static void RejectLink(string path)
        {
            if ((Directory.Exists(path) || File.Exists(path)) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked directory: " + path);
        }

        private static string GroupName(string name) =>
            Segment(name).Equals("release-sets", StringComparison.OrdinalIgnoreCase)
                ? throw new InvalidDataException("Reserved group") : name;

        public static string NextVersion(ReleaseProfile profile)
        {
            string output = ProjectDirectory(profile.output);
            int next = 1;
            void Consider(string id)
            {
                if (id.StartsWith("v", StringComparison.OrdinalIgnoreCase) && int.TryParse(id.Substring(1), out int n))
                    next = Math.Max(next, checked(n + 1));
            }
            string sets = Path.Combine(output, "release-sets");
            RejectLink(sets);
            if (Directory.Exists(sets))
                foreach (var file in Directory.EnumerateFiles(sets, "*.json")) Consider(Path.GetFileNameWithoutExtension(file));
            foreach (var rule in profile.groups.Where(g => !g.reuse))
            {
                string dir = Path.Combine(output, GroupName(rule.group));
                RejectLink(dir);
                if (Directory.Exists(dir))
                    foreach (var folder in Directory.EnumerateDirectories(dir)) Consider(Path.GetFileName(folder));
            }
            return "v" + next;
        }

        private static ContentFile[] Scan(string source, ReleaseGroupRule rule)
        {
            var includes = rule.include.Select(ReleaseGroupRule.Glob).ToArray();
            var excludes = rule.exclude.Select(ReleaseGroupRule.Glob).ToArray();
            var lines = new List<string>();
            foreach (var file in Enumerate(source).OrderBy(p => p, StringComparer.Ordinal))
            {
                string name = file.Substring(source.Length).Replace('\\', '/');
                if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
                    !includes.Any(r => r.IsMatch(name)) || excludes.Any(r => r.IsMatch(name))) continue;
                CheckName(name);
                lines.Add($"{name}|{ContentFile.Digest(file)}|{new FileInfo(file).Length}");
            }
            return ContentFile.Parse(string.Join("\n", lines));
        }

        private static ContentFile[] Snapshot(string root, string version, out ReleaseInfo info)
        {
            RejectLink(Path.Combine(root, Segment(version)));
            info = JsonUtility.FromJson<HotfixResponse>(ReadGroup(root, version)).data;
            return ContentFile.Parse(File.ReadAllText(Path.Combine(root, version, "files.txt")));
        }

        public static ReleasePreview Preview(ReleaseProfile profile)
        {
            if (profile.schema != 1 || profile.groups == null || profile.groups.Length == 0)
                throw new InvalidDataException("Expected schema 1 and at least one group");
            string output = ProjectDirectory(profile.output), sets = Path.Combine(output, "release-sets");
            RejectLink(sets);
            string version = Segment(profile.version);
            if (new[] { "current", "protected" }.Contains(version, StringComparer.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(sets, version + ".json")))
                throw new IOException("Reserved or existing release set: " + version);
            string current = Path.Combine(sets, "current.json");
            string baseline = File.Exists(current) ? File.ReadAllText(current) : null;
            var active = baseline == null ? null : JsonUtility.FromJson<ReleaseSet>(baseline);
            active?.Validate();
            var old = (active?.groups ?? Array.Empty<ReleaseInfo>()).ToDictionary(g => g.group);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<ReleaseInfo>();
            var previews = new List<ReleasePreview.Group>();
            foreach (var rule in profile.groups)
            {
                if (rule == null || !names.Add(GroupName(rule.group))) throw new InvalidDataException("Duplicate or missing group");
                string root = Path.Combine(output, rule.group);
                RejectLink(root);
                old.TryGetValue(rule.group, out var last);
                var row = new ReleasePreview.Group { Name = rule.group, From = last?.version,
                    To = Segment(rule.version), Reuse = rule.reuse, Previous = Array.Empty<ContentFile>() };
                if (last != null)
                {
                    row.Previous = Snapshot(root, last.version, out var prior);
                    if (prior.manifestSha256 != last.manifestSha256) throw new InvalidDataException("Invalid baseline");
                }
                if (rule.reuse)
                {
                    row.Files = Snapshot(root, row.To, out var pinned);
                    entries.Add(pinned);
                }
                else
                {
                    if (Directory.Exists(Path.Combine(root, row.To)) || File.Exists(Path.Combine(root, row.To)))
                        throw new IOException("Group version exists: " + row.Name + "/" + row.To);
                    row.Source = ProjectDirectory(rule.source) + Path.DirectorySeparatorChar;
                    string target = output + Path.DirectorySeparatorChar;
                    if (target.StartsWith(row.Source, StringComparison.OrdinalIgnoreCase) ||
                        row.Source.StartsWith(target, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Source and output overlap");
                    if (rule.include == null || rule.exclude == null || rule.include.Length == 0)
                        throw new InvalidDataException("Missing include/exclude rules");
                    row.Files = Scan(row.Source, rule);
                    entries.Add(new ReleaseInfo { group = row.Name, version = row.To, enableClientVersions = rule.clients });
                }
                var before = row.Previous.ToDictionary(f => f.path, f => f.hash);
                var after = row.Files.ToDictionary(f => f.path, f => f.hash);
                row.Added = after.Keys.Except(before.Keys).ToArray();
                row.Changed = after.Keys.Where(k => before.TryGetValue(k, out var h) && h != after[k]).ToArray();
                row.Removed = before.Keys.Except(after.Keys).ToArray();
                previews.Add(row);
            }
            RuntimeBinding.Validate(profile.runtime, profile.host, profile.activation);
            var paths = previews.SelectMany(row => row.Files.Select(f => row.Name + "/" + f.path)).ToArray();
            bool dll = paths.Any(p => p.StartsWith("code/", StringComparison.Ordinal) && p.EndsWith(".dll.bytes", StringComparison.Ordinal));
            bool lua = paths.Any(p => p.EndsWith(".lua", StringComparison.OrdinalIgnoreCase));
            if ((profile.runtime == "HybridCLR" && (!dll || lua)) ||
                (profile.runtime == "ToLua" && (!lua || dll)) ||
                (profile.runtime == "None" && (lua || paths.Any(p => p.EndsWith(".dll.bytes", StringComparison.OrdinalIgnoreCase) ||
                    p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))))
                throw new InvalidDataException("Release files do not match the selected runtime");
            if (profile.runtime == "HybridCLR")
            {
                var code = previews.Single(g => g.Name == "code");
                if (profile.hybrid == null || profile.host != profile.hybrid.Fingerprint())
                    throw new InvalidDataException("Missing or mismatched HybridCLR Player contract");
                profile.hybrid.Check(code.Reuse ? Path.Combine(output, "code", code.To) : code.Source,
                    code.Files.Select(file => file.path).ToArray());
            }
            ValidateCompatibility(new ReleaseSet { version = version, groups = entries.ToArray() });
            var hashes = new HashSet<string>(previews.SelectMany(r => r.Previous).Select(f => f.hash));
            return new ReleasePreview { Groups = previews.ToArray(), RemovedGroups = old.Keys.Except(previews.Select(r => r.Name)).ToArray(),
                Profile = JsonUtility.ToJson(profile), Baseline = baseline, Output = output,
                DownloadBytes = previews.SelectMany(r => r.Files).Where(f => hashes.Add(f.hash)).Sum(f => f.length) };
        }
    }
}
