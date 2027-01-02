// Real catalog and filesystem. Timings exclude fixture creation. Never touch an installed game root.
using System.Diagnostics;
using System.Text.Json;
using GGFramework.GGHotUpdate;

internal static class PollProbe
{
    // Populate real catalogs outside the measured interval, then exercise the normal
    // manager with three installed versions and a fresh process for each promotion.
    internal static async Task Manager(string root, string phase, int repeats)
    {
        var policy = UnityEngine.JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
        var binding = new ResourcesOnly("matrix", ActivationMode.NextLaunch);
        var groups = new[] { "table" };
        var events = new List<ReleaseEvent>();
        GGFramework.GGNetwork.Transport.RangeTransport.Source = root;
        bool poll = phase == "benchmark-poll";
        if (poll)
        {
            var store = new ReleaseSetStore(root, "1.2.3", groups);
            using var lease = store.Acquire();
            store.RequireBinding(binding);
            var safety = new ReleaseSafety(root, policy, (_, _, _) => { }, binding);
            ReleasePointer Seed(string name)
            {
                string proof = File.ReadAllText(Path.Combine(root, name + ".grant"));
                var release = safety.Accept(proof, out _);
                string manifest = File.ReadAllText(Path.Combine(root, name + ".txt"));
                var files = ContentFile.Parse(manifest);
                var pointer = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
                store.Begin(pointer);
                string dir = Path.Combine(store.PathFor(pointer), "table");
                Directory.CreateDirectory(dir);
                foreach (var f in files)
                {
                    using var output = File.Create(Path.Combine(dir, f.path));
                    output.SetLength(f.length);
                }
                store.Save(pointer, new ReleaseCatalog { proof = proof, release = release,
                    contents = new[] { new Installation { files = files, manifest = manifest, version = name } } });
                if (name != "v3")
                {
                    // Confirmed versions are not abandoned downloads. Retire v1 only via
                    // normal pruning, not crash cleanup on the following cold start.
                    store.MarkCommitted(new ReleaseSelection { active = pointer });
                    safety.Begin(name);
                    safety.Finish(name, true);
                }
                return pointer;
            }
            var selection = new ReleaseSelection { previous = Seed("v1"), active = Seed("v2"),
                queued = Seed("v3"), queuedBy = RuntimeBinding.Launch };
            store.Select(store.PrepareSelection(selection));
            if (store.Mirror(selection) is Exception error) throw error;
        }
        using var manager = new HotUpdateManager<ReadinessProbe>(root, "1.2.3", groups,
            (_, _) => Task.FromResult(new ReadinessProbe()), null, policy, events.Add, binding);
        var watch = Stopwatch.StartNew();
        string expected = phase == "benchmark-promote" ? "v3" : "v2";
        if (!await manager.RestoreAsync() || manager.Active.Files.Version != expected)
            throw new Exception("Unexpected active version at " + phase);
        double restoreMs = watch.Elapsed.TotalMilliseconds;
        var activation = events.Single(e => e.Stage == "activation-check");
        manager.ConfirmHealthy();
        if (!poll)
        {
            if (expected == "v3" && await manager.QueueRollbackAsync() != UpdateStatus.NextLaunch)
                throw new Exception("Cannot queue rollback");
            // Count the retired v1 before scheduling maintenance. Keep its IO out of
            // the startup timer, but publish the cost instead of hiding the work.
            double? maintenanceMs = null;
            if (phase == "benchmark-rollback")
            {
                if (Directory.EnumerateDirectories(root).Count(dir => File.Exists(Path.Combine(dir, ".gg-owned"))) != 3)
                    throw new Exception("Unexpected pruning on startup");
                watch.Restart();
                await manager.CleanRetiredAsync();
                maintenanceMs = watch.Elapsed.TotalMilliseconds;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { phase, expected, restoreMs, maintenanceMs,
                activation.VerificationMilliseconds, activation.CommitMilliseconds, activation.HashedFiles }));
            return;
        }
        var endpoint = new Uri("https://fixture.invalid/signed.json");
        var times = new List<double>();
        long hashed = 0, reused = 0, allocated = 0;
        double firstMs = 0;
        for (int i = 0; i <= repeats; ++i)
        {
            events.Clear();
            long start = GC.GetTotalAllocatedBytes(true);
            watch.Restart();
            if (await manager.UpdateAsync(endpoint) != UpdateStatus.NextLaunch || manager.Active.Files.Version != "v2")
                throw new Exception("Poll failed");
            double elapsed = watch.Elapsed.TotalMilliseconds;
            if (i == 0) firstMs = elapsed;
            else { times.Add(elapsed); allocated += GC.GetTotalAllocatedBytes(true) - start; }
            foreach (var stage in new[] { "queue-check", "rollback-check" })
            {
                var check = events.Single(e => e.Stage == stage);
                if (check.HashedFiles + check.ReusedFiles != activation.HashedFiles)
                    throw new Exception("Incomplete verification");
                hashed += check.HashedFiles;
                reused += check.ReusedFiles;
            }
        }
        times.Sort();
        Console.WriteLine(JsonSerializer.Serialize(new { phase, restoreMs, firstMs, repeats, hashed, reused,
            allocatedPerPoll = allocated / repeats, p50Ms = times[(repeats-1)/2],
            p95Ms = times[(int)Math.Ceiling(0.95 * repeats)-1] }));
    }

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
