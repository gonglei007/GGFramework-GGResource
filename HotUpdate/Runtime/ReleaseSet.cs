using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        public string runtime, host, activation;

        public static string Identifier(string name)
        {
            if (!Regex.IsMatch(ContentFile.SafePath(name), @"^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$"))
                throw new InvalidDataException("Invalid release identifier");
            return name;
        }

        public void Validate()
        {
            Identifier(version);
            RuntimeBinding.Validate(runtime, host, activation);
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
        [NonSerialized] internal long expiresUtc;
        [NonSerialized] internal bool currentOffer;
        public Installation[] contents;
        public string proof;
    }

    [Serializable]
    internal sealed class ReleasePointer
    {
        public string id, digest;
    }

    [Serializable]
    internal sealed class ReleaseSelection
    {
        public ReleasePointer active, previous, queued;
        public string queuedBy;
        // Atomic with activation/queue changes. Empty on selectors written before preview.17.
        public string[] rollbackCommands;
        public string checksum;

        // Detect a damaged but still syntactically valid pointer. This is not publisher authentication.
        internal string Checksum()
        {
            string text = $"{active.id}:{active.digest}:{previous?.id}:{previous?.digest}";
            if (rollbackCommands != null)
                foreach (var command in rollbackCommands) text += "|" + command;
            if (queued != null) text += $":{queued.id}:{queued.digest}:{queuedBy}";
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }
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

        internal string Root => root;

        [Serializable]
        private sealed class BindingRecord { public string scope; }

        // Called under the writer lease, before opening (and possibly charging) a pending startup.
        internal void RequireBinding(RuntimeBinding binding)
        {
            string file = Path.Combine(root, "release-binding.json");
            BindingRecord existing;
            try { existing = ReadJson<BindingRecord>(file); }
            catch (FileNotFoundException) { existing = null; }
            string scope = binding?.Scope ?? "unbound";
            if (existing != null)
            {
                if (existing.scope != scope)
                    throw new InvalidDataException("Different host contract. Use a separate installation root.");
                return;
            }
            // A preview.11 root can be bound even without a marker. Inspect it before
            // opening the journal, including when the host uses the legacy constructor.
            if (File.Exists(ReleaseSafety.PathFor(root)))
            {
                ReleaseSelection old;
                try { old = Read(false); }
                catch (InvalidDataException) { old = Read(true); if (old == null) throw; }
                old ??= Read(true);
                if (old != null)
                {
                    var release = ReadCatalog(old.active).release;
                    if (binding == null ? !string.IsNullOrEmpty(release.runtime) : !binding.Matches(release))
                        throw new InvalidDataException("Cannot adopt a different installation root");
                }
                else if (binding != null)
                    throw new InvalidDataException("Cannot adopt an unknown installation root");
            }
            Replace(file, new BindingRecord { scope = scope }, default);
        }

        internal void RetireQueued(ReleasePointer old, ReleaseSelection keep)
        {
            if (old == null || old.id == keep.active.id || old.id == keep.previous?.id || old.id == keep.queued?.id)
                return;
            string dir = PathFor(old);
            if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            string pending = Path.Combine(dir, ".gg-pending");
            if (File.Exists(pending) && File.ReadAllText(pending) == old.id &&
                File.ReadAllText(Path.Combine(dir, ".gg-owned")) == old.id) Directory.Delete(dir, true);
        }

        // The writer lease is held for the entire operation. Record ownership BEFORE
        // downloading or expanding the first object. A partial marker is never trusted.
        internal void Begin(ReleasePointer pointer)
        {
            string dir = PathFor(pointer);
            if (Directory.Exists(dir)) throw new IOException("Candidate directory already exists");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".gg-owned"), pointer.id);
            File.WriteAllText(Path.Combine(dir, ".gg-pending"), pointer.id);
        }

        // A process can stop on either side of the primary rename. Protect both
        // durable records and the in-memory fallback. On read errors, defer cleanup.
        internal void RecoverPending(ReleaseSelection current, CancellationToken token)
        {
            var keep = ProtectedIds(current);
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                string id = Path.GetFileName(dir);
                if (!Guid.TryParseExact(id, "N", out _) || keep.Contains(id) ||
                    (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                string pending = Path.Combine(dir, ".gg-pending");
                string owner = Path.Combine(dir, ".gg-owned");
                if (File.Exists(pending) && File.Exists(owner) &&
                    File.ReadAllText(pending) == id && File.ReadAllText(owner) == id)
                    Directory.Delete(dir, true);
            }
        }

        internal void MarkCommitted(ReleaseSelection keep) =>
            File.Delete(Path.Combine(PathFor(keep.active), ".gg-pending"));

        private HashSet<string> ProtectedIds(ReleaseSelection current)
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in new[] { current, Read(false), Read(true) })
            {
                if (record?.queued != null) keep.Add(record.queued.id);
                if (record?.active != null) keep.Add(record.active.id);
                if (record?.previous != null) keep.Add(record.previous.id);
            }
            return keep;
        }

        // Never follow links or count a pending installation as retired. Logical
        // lengths are only an estimate. The caller always measures free space again.
        private static long? OwnedBytes(string dir, string id, CancellationToken token)
        {
            var rootInfo = new DirectoryInfo(dir);
            if (!rootInfo.Exists || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var marker = new FileInfo(Path.Combine(dir, ".gg-owned"));
            if (!marker.Exists || (marker.Attributes & FileAttributes.ReparsePoint) != 0 ||
                marker.Length != id.Length || File.ReadAllText(marker.FullName) != id) return null;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootInfo);
            long bytes = 0;
            while (stack.Count != 0)
            {
                foreach (var item in stack.Pop().EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        string.Equals(item.Name, ".gg-pending", StringComparison.OrdinalIgnoreCase)) return null;
                    if (item is DirectoryInfo child) stack.Push(child);
                    else bytes = checked(bytes + ((FileInfo)item).Length);
                }
            }
            return bytes;
        }

        internal List<RetiredInstallation> Retired(ReleaseSelection current, CancellationToken token)
        {
            var result = new List<RetiredInstallation>();
            if (current?.active == null) return result;
            var keep = ProtectedIds(current);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                string id = Path.GetFileName(dir);
                if (!Guid.TryParseExact(id, "N", out _) || keep.Contains(id)) continue;
                var bytes = OwnedBytes(dir, id, token);
                if (bytes.HasValue) result.Add(new RetiredInstallation(id, bytes.Value));
            }
            return result;
        }

        internal void CleanRetired(ReleaseSelection current, IReadOnlyList<RetiredInstallation> approved,
            CancellationToken token)
        {
            var keep = ProtectedIds(current);
            foreach (var item in approved)
            {
                token.ThrowIfCancellationRequested();
                if (keep.Contains(item.Id)) continue;
                string path = Path.Combine(root, item.Id);
                if (OwnedBytes(path, item.Id, token) == item.Bytes)
                    Directory.Delete(path, true);
            }
        }

        internal void Prune(ReleaseSelection keep, CancellationToken token = default)
        {
            MarkCommitted(keep);
            foreach (var item in Retired(keep, token))
            {
                token.ThrowIfCancellationRequested();
                Directory.Delete(Path.Combine(root, item.Id), true);
            }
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

        internal static bool IsStorageError(Exception error) =>
            error is IOException || error is UnauthorizedAccessException;

        internal static bool IsRecoverable(Exception error) =>
            error is InvalidDataException || IsStorageError(error);

        private static T ReadJson<T>(string file) where T : class
        {
            return ParseJson<T>(File.ReadAllText(file), file);
        }

        private static T ParseJson<T>(string json, string file) where T : class
        {
            try { return JsonUtility.FromJson<T>(json) ?? throw new InvalidDataException("Empty " + file); }
            catch (ArgumentException e) { throw new InvalidDataException("Invalid JSON in " + file, e); }
        }

        private static bool Valid(ReleasePointer pointer) =>
            Guid.TryParseExact(pointer?.id, "N", out _) && pointer.digest?.Length == 64 &&
            pointer.digest.All(Uri.IsHexDigit);

        // The mirror contains only a committed selection. Never discover versions by scanning
        // directories: a process may have stopped after Save and before the atomic commit.
        internal ReleaseSelection Read(bool backup)
        {
            ReleaseSelection value;
            try { value = ReadJson<ReleaseSelection>(backup ? selection + ".bak" : selection); }
            catch (FileNotFoundException) { return null; }
            if (!Valid(value.active)) throw new InvalidDataException("Invalid set selection");
            if (string.IsNullOrEmpty(value.previous?.id)) value.previous = null;
            else if (!Valid(value.previous) || value.previous.id == value.active.id)
                throw new InvalidDataException("Invalid previous selection");
            if (string.IsNullOrEmpty(value.queued?.id)) value.queued = null;
            else if (!Valid(value.queued) || value.queued.id == value.active.id ||
                !Guid.TryParseExact(value.queuedBy, "N", out _) || string.IsNullOrEmpty(value.checksum))
                throw new InvalidDataException("Invalid queued selection");
            if (value.rollbackCommands != null && value.rollbackCommands.Length > 0 &&
                (string.IsNullOrEmpty(value.checksum) || value.rollbackCommands.Any(string.IsNullOrEmpty)))
                throw new InvalidDataException("Invalid rollback receipts");
            // preview.2 wrote the same pointers without a checksum.
            if (!string.IsNullOrEmpty(value.checksum) && value.checksum != value.Checksum())
                throw new InvalidDataException("Damaged set selection");
            return value;
        }

        // The exclusive writer owns both records. Preserve the corrupt evidence without
        // detaching a selector before the replacement has passed full verification.
        internal void BackupDamagedSelection()
        {
            bool damaged = false;
            foreach (bool backup in new[] { false, true })
            {
                try
                {
                    if (Read(backup) != null) throw new IOException("Selection has recovered");
                }
                catch (InvalidDataException)
                {
                    string path = backup ? selection + ".bak" : selection;
                    File.Copy(path, path + ".damaged", true);
                    damaged = true;
                }
            }
            if (!damaged) throw new IOException("No confirmed selection damage");
        }

        private static void Write(string file, object value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value as string ?? JsonUtility.ToJson(value));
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

        // One manager's last hot poll only. Never supplied to activation, restore or rollback.
        internal sealed class PollCache
        {
            private readonly System.Diagnostics.Stopwatch age = System.Diagnostics.Stopwatch.StartNew();
            internal string PointerId, Proof, VerifiedManifestCatalog;
            internal int Hashed, Reused;
            internal bool Fresh => age.ElapsedMilliseconds < 30000;
            internal readonly Dictionary<string, (long modified, long created)> Stamps =
                new Dictionary<string, (long, long)>();
        }

        internal ReleaseCatalog Verify(ReleasePointer pointer, CancellationToken token, PollCache poll = null,
            ReleaseCatalog inspected = null)
        {
            try { return VerifyFiles(pointer, token, poll, inspected); }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                throw new InvalidDataException("Missing release content", e);
            }
        }

        // Only used to retain an existing rollback pointer. Activation still verifies
        // the complete installation, its grant, and all host policies.
        internal ReleaseCatalog ReadCatalog(ReleasePointer pointer)
        {
            string catalog = Path.Combine(PathFor(pointer), ".catalog");
            // Hash and parse the same snapshot; keep the on-disk digest format.
            var bytes = File.ReadAllBytes(catalog);
            using var sha = SHA256.Create();
            if (BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() != pointer.digest)
                throw new InvalidDataException("Damaged release catalog");
            // Catalogs are written as UTF-8. Accept a historical UTF-8 BOM as well.
            int offset = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            var data = ParseJson<ReleaseCatalog>(Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset), catalog);
            if (data.release == null || !Accepts(data.release) || data.contents?.Length != data.release.groups.Length)
                throw new InvalidDataException("Incompatible saved release");
            return data;
        }

        private ReleaseCatalog VerifyFiles(ReleasePointer pointer, CancellationToken token,
            PollCache poll, ReleaseCatalog inspected)
        {
            string dir = PathFor(pointer);
            var data = inspected ?? ReadCatalog(pointer);
            if (poll != null) poll.Hashed = poll.Reused = 0;
            for (int i = 0; i < data.contents.Length; i++)
            {
                var info = data.release.groups[i];
                var installed = data.contents[i];
                if (installed?.version != info.version || installed.files == null || installed.files.Length == 0)
                    throw new InvalidDataException("Mismatched group " + info.group);
                string groupRoot = Path.Combine(dir, info.group);
                foreach (var file in installed.files)
                {
                    token.ThrowIfCancellationRequested();
                    // File.Exists hides access errors. Let temporary IO failures reach the recovery path.
                    string path = Path.Combine(groupRoot, ContentFile.SafePath(file?.path));
                    var entry = new FileInfo(path);
                    if (file.hash?.Length != 64 || entry.Length != file.length)
                        throw new InvalidDataException("Damaged group " + info.group);
                    var stamp = poll == null ? default : (entry.LastWriteTimeUtc.Ticks, entry.CreationTimeUtc.Ticks);
                    if (poll != null && poll.Stamps.TryGetValue(path, out var prior) && prior.Equals(stamp))
                    {
                        // Metadata alone cannot tell whether another writer has locked the file.
                        using var readable = File.OpenRead(path);
                        if (readable.Length == file.length) { poll.Reused++; continue; }
                        throw new InvalidDataException("Changed size in " + info.group);
                    }
                    if (!string.Equals(file.hash, ContentFile.Digest(path, false, token), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Damaged group " + info.group);
                    if (poll != null) { poll.Stamps[path] = stamp; poll.Hashed++; }
                }
            }
            return data;
        }

        // Once the primary rename succeeds, cancellation or a mirror error cannot undo it.
        internal string PrepareSelection(ReleaseSelection value)
        {
            value.checksum = value.Checksum();
            string path = selection + "." + Guid.NewGuid().ToString("N");
            try { Write(path, value); return path; }
            catch { if (File.Exists(path)) File.Delete(path); throw; }
        }

        internal void Select(string temp)
        {
            if (File.Exists(selection)) File.Replace(temp, selection, null);
            else File.Move(temp, selection);
        }

        // Also bootstrap a preview.2 installation and heal a missing or stale mirror on reopen.
        internal Exception Mirror(ReleaseSelection value)
        {
            string path = selection + ".bak";
            try
            {
                value.checksum ??= value.Checksum();
                if (!File.Exists(path) || File.ReadAllText(path) != JsonUtility.ToJson(value))
                    Replace(path, value, CancellationToken.None);
            }
            catch (Exception error) when (IsStorageError(error)) { return error; }
            return null;
        }

        internal static void Replace(string destination, object value, CancellationToken token)
        {
            string temp = destination + "." + Guid.NewGuid().ToString("N");
            try
            {
                Write(temp, value);
                token.ThrowIfCancellationRequested();
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
