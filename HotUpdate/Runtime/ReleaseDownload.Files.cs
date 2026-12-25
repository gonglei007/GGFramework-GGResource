using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GGFramework.GGNetwork.Transport;

namespace GGFramework.GGHotUpdate
{
    internal sealed partial class ReleaseDownload
    {
        // Objects are private immutable copies. No hard links to files exposed to game code.
        private void Publish(string temp, ContentFile file)
        {
            var blob = Blob(file);
            if (File.Exists(blob)) File.Replace(temp, blob, null);
            else File.Move(temp, blob);
        }

        private async Task Archive(Group g)
        {
            string key = g.ArchiveHash;
            string zip = key?.Length == 64 && key.All(Uri.IsHexDigit) ? Part(key) :
                Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
            string extract = g.Target + ".unpack-" + Guid.NewGuid().ToString("N");
            bool downloaded = false;
            try
            {
                await Fetch(Paths(g.Mirrors, g.Archive), g.Archive, zip, key, g.ArchiveSize,
                    options.MaxBytes, true);
                downloaded = true;
                TableArchive.Extract(zip, extract, g.Files, g.Missing, options.MaxBytes, token);
                foreach (var file in g.Missing)
                {
                    token.ThrowIfCancellationRequested();
                    Publish(Path.Combine(extract, file.path), file);
                }
                g.Result.UsedArchive = true;
                g.Result.UsedDelta = g.Archive == "delta.zip";
            }
            catch (Exception e) when (e is InvalidDataException || e is IOException && e.InnerException is TransferFailure)
            {
                g.Result.ArchiveFailed = true;
                InterlockedAddFallback(g, downloaded);
            }
            finally
            {
                if (downloaded || zip.EndsWith(".tmp", StringComparison.Ordinal)) File.Delete(zip);
                if (Directory.Exists(extract)) Directory.Delete(extract, true);
            }
        }

        private void InterlockedAddFallback(Group g, bool downloaded)
        {
            long fallback = g.Missing.Sum(f => Math.Max(0, Needed(f.hash, f.length)));
            long abandoned = downloaded ? 0 : Math.Max(0, Needed(g.ArchiveHash, g.ArchiveSize));
            System.Threading.Interlocked.Add(ref remaining, fallback - abandoned);
        }

        private async Task Execute(Group[] groups)
        {
            // Only one archive at a time may publish objects with overlapping digests.
            foreach (var group in groups.Where(g => g.Archive != null))
                await Archive(group);

            int failed = 0;
            var jobs = new List<Func<Task>>();
            var ordered = new List<List<(Group group, ContentFile file)>>();
            var objects = new Dictionary<string, List<(Group group, ContentFile file)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups.Where(g => !g.Result.UsedArchive))
                foreach (var file in g.Missing)
                {
                    if (!objects.TryGetValue(file.hash, out var owners))
                    {
                        objects.Add(file.hash, owners = new List<(Group, ContentFile)>());
                        ordered.Add(owners);
                    }
                    owners.Add((g, file));
                }
            foreach (var owners in ordered)
            {
                var (g, file) = owners[0];
                jobs.Add(async () =>
                {
                    try
                    {
                        if (file.hash.Length == 64 && ValidFile(Blob(file), file)) return;
                        var part = Part(file.hash);
                        // One transfer per digest. Other owners can still supply the same
                        // object if the first path is missing from a replica.
                        var sources = owners.SelectMany(o => Paths(o.group.Mirrors, o.file.path)).Distinct().ToArray();
                        await Fetch(sources, file.path, part, file.hash, file.length,
                            options.MaxBytes, true);
                        Publish(part, file);
                        lock (g) g.Result.Downloaded++;
                    }
                    catch (IOException e) when (e.InnerException is TransferFailure)
                    {
                        System.Threading.Interlocked.Exchange(ref failed, 1);
                        foreach (var owner in owners)
                            lock (owner.group) owner.group.Failure ??= e;
                    }
                });
            }
            // Drain requests already in flight, but stop dispatch after exhausting all sources.
            await Workers(jobs, () => System.Threading.Volatile.Read(ref failed) != 0);
            // Jobs are ordered by first owner. Groups before the failure have completed
            // all their jobs and must still receive their prepared callbacks in order.
            foreach (var g in groups)
            {
                token.ThrowIfCancellationRequested();
                if (g.Failure != null) break;
                long bytes = 0;
                foreach (var file in g.Files)
                {
                    token.ThrowIfCancellationRequested();
                    string path = g.Local.TryGetValue(file.path, out string from) ? from : Blob(file);
                    long length = new FileInfo(path).Length;
                    if (length <= 0 || file.length >= 0 && length != file.length ||
                        (bytes = checked(bytes + length)) > options.MaxBytes)
                        throw new InvalidDataException("Invalid installed size");
                    var target = Path.Combine(g.Target, file.path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(path, target);
                    file.length = length;
                    if (file.hash.Length == 32) file.hash = ContentFile.Digest(target, false, token);
                }
                g.Size = bytes;
            }
        }
    }
}
