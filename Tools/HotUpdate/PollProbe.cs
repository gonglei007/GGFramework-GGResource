// Real catalog and filesystem. Timings exclude fixture creation. Never touch an installed game root.
using System.Diagnostics;
using System.Text.Json;
using GGFramework.GGHotUpdate;

internal static class PollProbe
{
    internal static void Run(ReleaseSetStore store, int count, long bytes, int repeats)
    {
        var pointer = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
        store.Begin(pointer);
        var dir = Path.Combine(store.PathFor(pointer), "table");
        Directory.CreateDirectory(dir);
        var files = new ContentFile[count];
        string hash = null;
        for (int i = 0; i < count; ++i)
        {
            string name = i.ToString("D6");
            var path = Path.Combine(dir, name);
            using (var file = File.Create(path)) file.SetLength(bytes);
            hash ??= ContentFile.Digest(path);
            files[i] = new ContentFile { path = name, length = bytes, hash = hash };
        }
        var info = new ReleaseInfo { group = "table", version = "v1", manifestSha256 = new string('a', 64),
            enableClientVersions = new[] { "1.*.*" } };
        store.Save(pointer, new ReleaseCatalog {
            release = new ReleaseSet { version = "v1", groups = new[] { info } },
            contents = new[] { new Installation { version = "v1", files = files } }
        });
        var cache = new ReleaseSetStore.PollCache();
        double Measure()
        {
            var sw = Stopwatch.StartNew();
            store.Verify(pointer, default, cache);
            return sw.Elapsed.TotalMilliseconds;
        }
        double coldMs = Measure();
        if (cache.Hashed != count || cache.Reused != 0) throw new Exception("Cold verification skipped");
        var warmMs = new List<double>();
        int rehashes = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < repeats; ++i)
        {
            if (!cache.Fresh)
            {
                cache = new ReleaseSetStore.PollCache();
                ++rehashes;
            }
            warmMs.Add(Measure());
            if (cache.Reused + cache.Hashed != count) throw new Exception("Incomplete verification");
        }
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / repeats;
        warmMs.Sort();
        var target = Path.Combine(dir, files[^1].path);
        var stamp = File.GetLastWriteTimeUtc(target);
        File.SetLastWriteTimeUtc(target, stamp.AddSeconds(-10));
        double changedMs = Measure();
        if (cache.Hashed != 1 || cache.Reused != count - 1) throw new Exception("Wrong stamp invalidation");
        using (var modified = File.OpenWrite(target)) modified.WriteByte(1);
        File.SetLastWriteTimeUtc(target, stamp.AddSeconds(-10));
        try { store.Verify(pointer, default); throw new Exception("Full verification trusted stamps"); }
        catch (InvalidDataException) { }
        Console.WriteLine(JsonSerializer.Serialize(new { count, bytes, repeats, coldMs, rehashes, allocated,
            p50Ms = warmMs[(repeats-1)/2], p95Ms = warmMs[(int)Math.Ceiling(0.95 * repeats)-1], changedMs }));
    }
}
