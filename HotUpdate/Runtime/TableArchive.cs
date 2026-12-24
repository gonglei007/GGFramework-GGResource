using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace GGFramework.GGHotUpdate
{
    public static class TableArchive
    {
        // Write only declared missing files, never paths supplied solely by the archive.
        public static void Extract(string archive, string content, ContentFile[] files,
            IEnumerable<ContentFile> missing, long limit, CancellationToken token)
        {
            using var zip = ZipFile.OpenRead(archive);
            var wanted = new HashSet<string>(missing.Select(x => x.path), StringComparer.Ordinal);
            var known = files.ToDictionary(x => x.path, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.Length == 0) continue;
                string name = ContentFile.SafePath(entry.FullName);
                if (!known.TryGetValue(name, out var file) || !seen.Add(name) ||
                    (file.length >= 0 && entry.Length != file.length))
                    throw new InvalidDataException("Unexpected ZIP entry: " + name);
                if (!wanted.Remove(name)) continue;
                if (entry.Length > limit) throw new InvalidDataException("ZIP exceeds release size");
                string path = Path.Combine(content, file.path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (var input = entry.Open())
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                {
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        if ((limit -= count) < 0 || output.Length + count > entry.Length)
                            throw new InvalidDataException("ZIP exceeds release size");
                        output.Write(buffer, 0, count);
                    }
                }
                if (!file.Matches(path)) throw new InvalidDataException("Bad ZIP payload: " + name);
            }
            if (wanted.Count > 0) throw new InvalidDataException("Incomplete archive");
        }
    }
}
