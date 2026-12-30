using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GGFramework.GGHotUpdate
{
    internal sealed partial class ReleaseDownload
    {
        private sealed class Group
        {
            internal ReleaseInfo Info;
            internal Uri[] Mirrors;
            internal string Source, BaseVersion, Target;
            internal ContentFile[] Files;
            internal readonly List<ContentFile> Missing = new List<ContentFile>();
            internal readonly Dictionary<string, string> Local = new Dictionary<string, string>();
            internal string Archive, ArchiveHash, Manifest;
            internal long ArchiveSize, Size;
            internal UpdateResult Result;
            internal Exception Failure;
        }

        private string Blob(ContentFile file) => Path.Combine(cache, file.hash.ToLowerInvariant() + ".blob");
        private string Part(string hash) => Path.Combine(cache, hash.ToLowerInvariant() + ".part");

        private bool packaged;

        internal Task<Installation[]> PrepareBootstrap(ReleaseSet release, string source, string target)
        {
            packaged = true;
            return Prepare(release.groups, target,
                name => Path.Combine(source, name, release.groups.Single(g => g.group == name).version),
                _ => null, null, null);
        }

        private async Task Plan(Group group)
        {
            var info = group.Info;
            if (string.IsNullOrWhiteSpace(info.version) || info.dataUrlList == null || info.dataUrlList.Length == 0)
                throw new InvalidDataException("Missing release metadata");
            group.Mirrors = packaged ? Array.Empty<Uri>() : info.dataUrlList.Select(s =>
            {
                if (string.IsNullOrWhiteSpace(s)) throw new InvalidDataException("Empty mirror");
                var uri = new Uri(endpoint, s.TrimEnd('/') + "/");
                UpdateClient.CheckOrigin(uri);
                return uri;
            }).ToArray();
            string digest = info.manifestSha256;
            if (options.AllowLegacyMd5 && string.IsNullOrEmpty(digest)) digest = info.tablesMD5;
            if (!options.AllowLegacyMd5 && digest?.Length != 64) throw new InvalidDataException("Missing SHA-256");
            string text;
            if (packaged)
            {
                string manifest = Path.Combine(group.Source, ContentFile.SafePath(info.plistName));
                if (new FileInfo(manifest).Length > options.MetadataBytes || !Matches(manifest, digest, token))
                    throw new InvalidDataException("Invalid packaged manifest");
                text = File.ReadAllText(manifest);
            }
            else text = await Text(Paths(group.Mirrors, info.plistName), info.plistName, digest);
            group.Files = ContentFile.Parse(text, options.AllowLegacyMd5);
            group.Manifest = text;
            group.Size = group.Files.Sum(f => Math.Max(0, f.length));
            if (group.Size > options.MaxBytes) throw new InvalidDataException("Release exceeds size limit");
            foreach (var file in group.Files)
            {
                token.ThrowIfCancellationRequested();
                string source = group.Source == null ? null : Path.Combine(group.Source, file.path);
                if (source != null && ValidFile(source, file))
                    group.Local.Add(file.path, source);
                else if (packaged) throw new InvalidDataException("Missing or damaged packaged file");
                else if (file.hash.Length == 64 && ValidFile(Blob(file), file))
                {
                    group.Local.Add(file.path, Blob(file));
                    group.Result.Cached++;
                }
                else group.Missing.Add(file);
            }
            group.Result.Reused = group.Local.Count;
            if (group.Missing.Count == 0) return;
            // Without trusted sizes, never download an entire legacy archive for a partial update.
            long cost = group.Missing.Any(f => f.length < 0) ? long.MaxValue :
                group.Missing.GroupBy(f => f.hash).Sum(g => Needed(g.First().hash, g.First().length));
            void Consider(string name, string hash, long size, bool force)
            {
                if (string.IsNullOrEmpty(name) || size > options.MaxBytes || size < 0 ||
                    ((!options.AllowLegacyMd5 || !string.IsNullOrEmpty(hash)) &&
                     (hash?.Length != 64 || !hash.All(Uri.IsHexDigit)))) return;
                long bytes = size > 0 ? Needed(hash, size) : long.MaxValue;
                if (!force && (bytes >= cost || size == 0)) return;
                cost = bytes;
                group.Archive = ContentFile.SafePath(name);
                group.ArchiveSize = size > 0 ? size : -1;
                group.ArchiveHash = hash;
            }
            string full = info.archive;
            if (options.AllowLegacyMd5 && string.IsNullOrEmpty(full) && info.group == "table" &&
                string.IsNullOrEmpty(info.manifestSha256)) full = "achieve.zip";
            Consider(full, info.archiveSha256, info.archiveBytes, options.PreferFullArchive ||
                info.archiveBytes == 0 && group.Missing.Count == group.Files.Length && group.Files.Length > 1);
            if (!options.PreferFullArchive && !string.IsNullOrEmpty(group.BaseVersion) &&
                info.deltaFrom == group.BaseVersion && info.deltaBytes > 0)
                Consider("delta.zip", info.deltaSha256, info.deltaBytes, false);
        }

        private bool ValidFile(string path, ContentFile file) => File.Exists(path) &&
            (file.length < 0 || new FileInfo(path).Length == file.length) && Matches(path, file.hash, token);

        private long Needed(string hash, long length)
        {
            if (hash?.Length != 64 || !hash.All(Uri.IsHexDigit) || length <= 0) return length;
            var part = new FileInfo(Part(hash));
            return part.Exists && part.Length < length ? length - part.Length : length;
        }

        // All callbacks except the byte-counter run on the caller's Unity synchronization context.
        internal Task<Installation[]> Prepare(ReleaseInfo[] release, string directory,
            Func<string, string> source, Func<string, string> previous, UpdateResult single,
            Action<string, UpdateResult> ready) =>
            WithinDeadline(() => PrepareCore(release, directory, source, previous, single, ready));

        private async Task<Installation[]> PrepareCore(ReleaseInfo[] release, string directory,
            Func<string, string> source, Func<string, string> previous, UpdateResult single,
            Action<string, UpdateResult> ready)
        {
            var groups = release.Select(info => new Group
            {
                Info = info, Target = single == null ? Path.Combine(directory, info.group) : directory,
                Source = source(info.group), BaseVersion = previous(info.group),
                Result = single ?? new UpdateResult { Status = UpdateStatus.Prepared }
            }).ToArray();
            await Task.Run(() => Workers(groups.Select<Group, Func<Task>>(g => () => Plan(g)).ToList()), token);
            if (single?.Selected != null && groups[0].Missing.Count == 0 && single.Cached == 0 &&
                single.Selected.Version == release[0].version &&
                new HashSet<string>(single.Selected.Manifest.files.Select(f => f.path))
                    .SetEquals(groups[0].Files.Select(f => f.path)))
            {
                single.Status = UpdateStatus.Current;
                return null;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long installed = groups.Sum(g => g.Size), staging = 0, extraction = 0;
            if (installed > options.MaxSetBytes) throw new InvalidDataException("Release set exceeds size limit");
            int missing = 0;
            foreach (var g in groups)
            {
                foreach (var file in g.Missing)
                {
                    if (!seen.Add(file.hash)) continue;
                    missing++;
                    if (file.length < 0) unknown = true;
                    else staging = checked(staging + (g.Archive == null ? Needed(file.hash, file.length) : file.length));
                    if (g.Archive == null) planned = checked(planned + Math.Max(0, Needed(file.hash, file.length)));
                }
                if (g.Archive != null)
                {
                    unknown |= g.ArchiveSize < 0;
                    long archive = g.ArchiveSize < 0 ? g.Size : g.ArchiveSize;
                    planned = checked(planned + Needed(g.ArchiveHash, archive));
                    staging = checked(staging + (g.ArchiveSize > 0 ? Needed(g.ArchiveHash, archive) : archive));
                    // ZIP extraction creates a file per path, including aliases, before publishing blobs.
                    extraction = Math.Max(extraction, g.Missing.Sum(f => Math.Max(0, f.length)));
                }
            }
            long required = checked(Math.Max(installed, extraction) + staging + options.ReserveBytes);
            long free = options.AvailableBytes != null ? options.AvailableBytes(cache) : FreeBytes(cache);
            if (free < required) throw new IOException("Insufficient disk space for release");
            token.ThrowIfCancellationRequested();
            if (missing != 0 && options.Confirm != null &&
                !await options.Confirm(missing, unknown ? -1 : planned, token))
            {
                token.ThrowIfCancellationRequested();
                if (single != null) single.Status = UpdateStatus.Declined;
                return null;
            }

            options.Progress?.Invoke("transfer", 0, missing);
            remaining = planned;
            clock.Start();
            Notify(false);
            var download = Task.Run(() => Execute(groups), token);
            if (options.TransferProgress != null)
            {
                try
                {
                    while (!download.IsCompleted)
                    {
                        if (await Task.WhenAny(download, Task.Delay(100)) == download) break;
                        Notify(false);
                    }
                }
                finally { await download; }
            }
            else await download;
            token.ThrowIfCancellationRequested();
            var result = new Installation[groups.Length];
            long actual = 0;
            for (int i = 0; i < groups.Length; i++)
            {
                var g = groups[i];
                if (g.Failure != null) throw g.Failure;
                actual = checked(actual + g.Size);
                if (actual > options.MaxSetBytes) throw new InvalidDataException("Release set too large");
                if (g.Result.ArchiveFailed) options.Progress?.Invoke("fallback", i, groups.Length);
                options.ValidateContent?.Invoke(g.Info.version, g.Target);
                result[i] = new Installation { version = g.Info.version, files = g.Files, manifest = single == null ? g.Manifest : null };
                ready?.Invoke(g.Info.group, g.Result);
                token.ThrowIfCancellationRequested();
            }
            Notify(true);
            return result;
        }

#if UNITY_STANDALONE_WIN && ENABLE_IL2CPP && !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW",
            ExactSpelling = true, SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool DiskSpace(string path, out ulong available, out ulong total, out ulong free);
#endif
        private static long FreeBytes(string path)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            using var stat = new UnityEngine.AndroidJavaObject("android.os.StatFs", path);
            return stat.Call<long>("getAvailableBytes");
#elif UNITY_STANDALONE_WIN && ENABLE_IL2CPP && !UNITY_EDITOR
            // DriveInfo constructs a drive via GetDriveFormat, unsupported in Unity IL2CPP.
            if (!DiskSpace(path, out var available, out _, out _))
                throw new IOException("Cannot determine disk capacity: " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            return (long)Math.Min(available, (ulong)long.MaxValue);
#else
            return new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace;
#endif
        }

        // Stop the entire session on fatal failures. Wait for open streams to close before
        // cleaning files, and surface the original failure rather than a sibling cancellation.
        private async Task Workers(List<Func<Task>> jobs, Func<bool> stopDispatch = null)
        {
            var running = new List<Task>();
            int index = 0;
            try
            {
                while (index < jobs.Count || running.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (stopDispatch?.Invoke() == true) index = jobs.Count;
                    if (index == jobs.Count && running.Count == 0) break;
                    while (index < jobs.Count && running.Count < Volatile.Read(ref concurrency))
                    {
                        if (running.Any(t => t.IsFaulted || t.IsCanceled) || stopDispatch?.Invoke() == true) break;
                        running.Add(jobs[index++]());
                    }
                    if (running.Count == 0) break;
                    var completed = await Task.WhenAny(running);
                    running.Remove(completed);
                    await completed;
                }
            }
            catch
            {
                session.Cancel();
                try { await Task.WhenAll(running); }
                catch { /* Preserve the triggering failure. */ }
                throw;
            }
        }
    }
}
