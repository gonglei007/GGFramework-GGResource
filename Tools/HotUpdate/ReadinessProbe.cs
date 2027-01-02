// Process fixture. Each cold phase runs against the same on-disk selector in a fresh CLR.
using GGFramework.GGHotUpdate;
using GGFramework.GGNetwork.Transport;
using UnityEngine;

internal sealed class ReadinessProbe : IDisposable
{
    public void Dispose() { }

    private sealed class PolicyBinding : RuntimeBinding
    {
        private readonly Action<ReleaseView> inspect;
        internal PolicyBinding(string mode, Action<ReleaseView> inspect)
            : base("None", "matrix", Enum.Parse<ActivationMode>(mode)) => this.inspect = inspect;
        public override void Preflight(ReleaseView files) => inspect(files);
    }

    public static async Task Run(string root, string phase)
    {
        RangeTransport.Source = root;
        var policy = JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
        var url = new Uri("https://fixture.invalid/signed.json");
        var selector = Path.Combine(root, "release-selection.json");
        ReleaseSelection Read() => JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(selector));
        string PathOf(ReleasePointer p, string name) => Path.Combine(root, p.id, name);
        var mode = File.ReadAllText(Path.Combine(root, "mode"));
        bool revoked = false, inspectBaseline = false;
        RuntimeBinding binding = mode == "Immediate" ? null : new PolicyBinding(mode, view =>
        {
            if (view.Version == "v2") inspectBaseline = true;
            if (view.Version == "v1" && inspectBaseline && phase.StartsWith("loss-") && !phase.Contains("-poll-")) revoked = true;
        });
        var events = new List<ReleaseEvent>();
        var opened = new List<string>();
        bool finalCheck = false, allow = true, candidateSeen = false;
        bool Authorize(ReleaseInfo info)
        {
            if (phase.StartsWith("loss-"))
            {
                if (mode == "Immediate" && finalCheck && info.version == "v2") revoked = true;
                return !revoked || phase.EndsWith("old") && info.version == "v2";
            }
            if (phase != "policy" && phase != "stop") return true;
            if (info.version == "v2") candidateSeen = true;
            if (info.version == "v1" && (finalCheck || mode != "Immediate" && candidateSeen))
            {
                if (phase == "stop") Environment.Exit(77);
                allow = false;
            }
            return info.version != "v2" || allow;
        }
        void Observe(ReleaseEvent e)
        {
            events.Add(e);
            if (phase == "kill-" + e.Stage || phase == "bad-interrupted" && e.Stage == "startup-rejected") Environment.Exit(77);
            if (phase == "loss-poll-old" && e.Stage == "rollback-check") revoked = true;
            if (e.Stage == "commit-verifying" && e.Version == "v2") finalCheck = true;
            if (phase == "held-exit" && e.Stage == "renewed" && e.Version == "v2") Environment.Exit(77);
        }
        using var manager = new HotUpdateManager<ReadinessProbe>(root, "1.2.3", new[] { "table" },
            (view, _) =>
            {
                opened.Add(view.Version);
                if (phase.StartsWith("commit-") && view.Version == "v2")
                {
                    var file = PathOf(Read().active, "table/x");
                    switch (phase.Substring(7))
                    {
                        case "missing": File.Delete(file); break;
                        case "corrupt": File.WriteAllText(file, "xx"); break;
                        case "proof": File.Copy(Path.Combine(root, "expired"), PathOf(Read().active, ".grant"), true); break;
                    }
                }
                return Task.FromResult(new ReadinessProbe());
            }, Authorize, policy, Observe, binding);
        string Version() => manager.Active?.Files.Version;
        bool Saw(string stage) => events.Any(e => e.Stage == stage);
        async Task<string> Update() => (await manager.UpdateAsync(url)).ToString();
        void Expect(bool ok)
        {
            if (!ok) throw new Exception(phase + " active=" + Version() + " events=" +
                string.Join(",", events.Select(e => e.Stage + "/" + e.Version + "/" + e.Reason)));
        }

        if (phase == "maintenance-exit" || phase == "abandon")
        {
            Expect(await manager.RestoreAsync() && Version() == "v1");
            try { await manager.CleanRetiredAsync(); throw new Exception("Pruned during startup"); }
            catch (InvalidOperationException) { }
            if (phase == "abandon")
            {
                manager.AbandonStartup();
                Expect(events.Single(e => e.Stage == "abandoned").StartupAttemptId == manager.Active.StartupAttemptId);
                return;
            }
            string id = Guid.NewGuid().ToString("N");
            string dir = Path.Combine(root, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".gg-owned"), id);
            for (int i = 0; i < 256; ++i) File.WriteAllText(Path.Combine(dir, i.ToString()), "x");
            manager.ConfirmHealthy();
            var cleanup = manager.CleanRetiredAsync();
            // Exit as soon as the first deletion is visible. A fast filesystem may
            // finish the tree before the observer runs, but must never leave pending.
            while (!cleanup.IsCompleted && Directory.Exists(dir))
            {
                try { if (Directory.GetFiles(dir).Length < 257) break; }
                catch (DirectoryNotFoundException) { break; }
                Thread.Yield();
            }
            if (cleanup.IsCompleted) await cleanup;
            Environment.Exit(77);
        }
        if (phase.StartsWith("kill-") || phase == "handoff" || phase == "inspect" || phase == "trace")
        {
            var ok = await manager.RestoreAsync();
            if (phase == "trace")
            {
                var q = events.Single(e => e.Stage == "quarantined");
                Expect(!ok && q.Sequence == 1 && q.Channel == "qa" && q.Platform == "test" &&
                    q.StartupAttemptId == File.ReadAllText(Path.Combine(root, "attempt")) &&
                    Guid.TryParseExact(q.OperationId, "N", out _));
                return;
            }
            Expect(ok && Version() == "v1" && !Saw("quarantined"));
            var id = manager.Active.StartupAttemptId;
            if (phase == "handoff")
            {
                File.WriteAllText(Path.Combine(root, "attempt"), id);
                Environment.Exit(77);
            }
            Expect(phase == "inspect");
            manager.ConfirmHealthy();
            var start = events.Single(e => e.Stage == "startup");
            var good = events.Single(e => e.Stage == "healthy");
            Expect(start.StartupAttemptId == id && good.StartupAttemptId == id &&
                start.OperationId != good.OperationId && Guid.TryParseExact(id, "N", out _));
            return;
        }
        if (phase.StartsWith("loss-"))
        {
            string initial = File.ReadAllText(selector);
            if (phase.Contains("-poll-"))
            {
                Expect(await Update() == mode);
                initial = File.ReadAllText(selector);
                inspectBaseline = false;
            }
            try
            {
                if (phase.Contains("-cold-")) await manager.RestoreAsync();
                else await Update();
            }
            catch (IOException) when (Saw("rollback-unavailable")) { }
            Expect(revoked && manager.Active == null && File.ReadAllText(selector) == initial &&
                Saw("rollback-unavailable") && !Saw("installed") && !Saw("queue-reused"));
            return;
        }
        if (phase == "bad" || phase.StartsWith("bad-"))
        {
            Expect(await manager.RestoreAsync());
            var id = manager.Active.StartupAttemptId;
            Expect(await manager.ReportUnhealthyAndRollbackAsync(Guid.NewGuid().ToString("N"), "stale") ==
                UpdateStatus.Declined && manager.Active != null);
            if (phase == "bad-missing") File.Delete(PathOf(Read().previous, "table/x"));
            if (phase == "bad-unwritable")
            {
                // POSIX can rename over an exclusively opened file. Block replacement
                // on every platform, leaving the sibling intent path writable.
                var journal = Path.Combine(root, "release-safety.json");
                File.Move(journal, journal + ".saved");
                Directory.CreateDirectory(journal);
                try
                {
                    await manager.ReportUnhealthyAndRollbackAsync(id, "first-screen");
                    throw new Exception("Expected primary denial write failure");
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    Expect(manager.Active == null && manager.PersistenceError != null &&
                        File.Exists(journal + ".withdrawal"));
                }
                finally { Directory.Delete(journal); File.Move(journal + ".saved", journal); }
                return;
            }
            var expected = phase is "bad-missing" or "bad-first" ?
                UpdateStatus.NoUsableRelease : UpdateStatus.RestartRequired;
            for (int i = 0; i < 2; ++i)
                Expect(await manager.ReportUnhealthyAndRollbackAsync(id, "first-screen") == expected);
            Expect(manager.Active == null && opened.Count == 1 && events.Count(e => e.Stage == "quarantined") == 1);
            try { await manager.RestoreAsync(); throw new Exception("Reopened a rejected runtime"); }
            catch (InvalidOperationException) { }
            return;
        }
        if (phase == "target" || phase == "again")
        {
            Task<UpdateStatus> Command() => manager.RollbackToAsync("v2", "v1", "incident-17");
            if (phase == "again")
            {
                Expect(await manager.RestoreAsync() && Version() == "v1");
                manager.ConfirmHealthy();
                Expect(await Command() == UpdateStatus.Current && opened.Count == 1 &&
                    await manager.RollbackToAsync("v1", "v2", "incident-17") == UpdateStatus.Declined);
                return;
            }
            if (mode == "Immediate") Expect(await Update() == "Installed");
            else Expect(await manager.RestoreAsync());
            Expect(Version() == "v2" && await manager.RollbackToAsync("v3", "v1", "stale") == UpdateStatus.Declined);
            var result = await Command();
            Expect(mode == "Immediate" ? result == UpdateStatus.Installed : result.ToString() == mode);
            if (mode == "Immediate") manager.ConfirmHealthy();
            int count = opened.Count;
            Expect(await Command() == (mode == "Immediate" ? UpdateStatus.Current : result) && opened.Count == count);
            return;
        }
        if (phase == "rescue-required")
        {
            Expect(!await manager.RestoreAsync() && opened.Count == 0);
            return;
        }
        if (phase == "held-intent")
        {
            var path = Path.Combine(root, "release-safety.json");
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
            try
            {
                await Update();
                throw new Exception("Expected a failed primary decision write");
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Expect(File.Exists(path + ".withdrawal") && manager.Active == null && opened.Count == 0);
            }
            finally { Directory.Delete(path); File.Move(path + ".saved", path); }
            return;
        }
        if (phase == "require-online")
        {
            Expect(!await manager.RestoreAsync() && opened.Count == 0 && manager.Active == null);
            return;
        }
        if (phase == "held-busy" || phase.StartsWith("renew-"))
        {
            var name = phase == "held-busy" ? ".catalog" : phase.Substring(6);
            using var busy = new FileStream(PathOf(Read().previous, name), FileMode.Open, FileAccess.Read, FileShare.None);
            Expect(await Update() == "RollbackUnavailable" && Version() == "v2" && Saw("renewed"));
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "held-offline" || phase == "offline-current")
        {
            Expect(await manager.RestoreAsync() && Version() == "v2" && opened.SequenceEqual(new[]{"v2"}));
            if (phase == "held-offline")
                Expect(manager.HasQueuedRelease && events.Any(e => e.Stage == "promotion-held" &&
                    e.Version == "v3" && e.Sequence == 4 && !string.IsNullOrEmpty(e.OperationId)));
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "resume" || phase == "retry")
        {
            Expect(await Update() == (phase == "resume" ? "Current" : "Installed"));
            Expect(Version() == (phase == "resume" ? "v3" : "v2") && Saw("activation-check"));
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "policy" || phase == "stop" || phase == "held-exit")
        {
            var initial = Read();
            bool refused;
            try { refused = await Update() == "Declined" || Saw("queue-deferred"); }
            catch (UnauthorizedAccessException) { refused = true; }
            Expect(refused && !allow && Version() == "v1" && Read().active.id == initial.active.id &&
                Read().queued?.id == initial.queued?.id && !Saw("queued") && !Saw("installed"));
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "install" || phase == "stage" || phase == "promote")
        {
            var expected = phase == "install" ? "Installed" : phase == "stage" ? mode : "Current";
            Expect(await Update() == expected);
            manager.ConfirmHealthy();
            return;
        }
        if (phase.StartsWith("fallback-"))
        {
            var before = Read();
            if (phase.Contains("online")) Expect(await Update() == "RollbackUnavailable");
            else Expect(await manager.RestoreAsync());
            Expect(Version() == "v1" && opened.SequenceEqual(new[]{"v1"}) && Saw("rollback-unavailable")
                && Saw("fallback-restored") && manager.HasQueuedRelease && Read().queued.id == before.queued.id);
            manager.ConfirmHealthy();
            return;
        }
        if (phase.StartsWith("poll-"))
        {
            Expect(await Update() == mode);
            manager.ConfirmHealthy();
            Expect(await Update() == mode);
            var firstCheck = events.Single(e => e.Stage == "rollback-check");
            Expect(firstCheck.Role == "active" && firstCheck.Sequence == 2 && firstCheck.HashedFiles == 1);
            events.Clear();
            Expect(await Update() == mode);
            var measured = events.Where(e => e.Stage == "rollback-check" || e.Stage == "queue-check").ToArray();
            Expect(measured.Length == 2 && measured.All(e => e.OperationId != firstCheck.OperationId &&
                e.OperationId == measured[0].OperationId && e.ReusedFiles == 1 && e.HashedFiles == 0));
            var before = Read();
            var file = PathOf(before.active, "table/x");
            string fault = phase.Substring(5);
            using var busy = fault == "busy" ? new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            if (fault == "missing") File.Delete(file);
            if (fault == "corrupt") File.WriteAllText(file, "xx");
            if (fault == "proof") File.Copy(Path.Combine(root, "expired"), PathOf(before.active, ".grant"), true);
            events.Clear();
            Expect(await Update() == "RollbackUnavailable" && Saw("rollback-unavailable") &&
                !Saw("queue-reused") && Version() == "v1" && Read().queued.id == before.queued.id);
            busy?.Dispose();
            if (fault == "busy") Expect(await Update() == mode);
            return;
        }
        if (phase.StartsWith("previous-"))
        {
            var before = File.ReadAllText(selector);
            string path = PathOf(Read().previous, phase.Substring(9));
            using var busy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Expect(await Update() == "RollbackUnavailable" && Version() == "v2" && Saw("rollback-unavailable")
                && File.ReadAllText(selector) == before && !Saw("transfer") && !Saw("superseded"));
            Expect(events.All(e => e.Stage != "rollback-unavailable" || e.Version != "v2"));
            manager.ConfirmHealthy();
            return;
        }
        if (phase.StartsWith("commit-") || phase == "window")
        {
            var initial = Read();
            bool blocked = false;
            try { blocked = await Update() == "RollbackUnavailable"; }
            catch (IOException) when (Saw("rollback-unavailable")) { blocked = true; }
            Expect(blocked && Read().active.id == initial.active.id && !Saw("installed") && Saw("rollback-unavailable"));
            if (phase == "window") Expect(!opened.Contains("v2"));
            else Expect(opened.Contains("v2"));
            if (mode != "Immediate") Expect(Read().queued?.id == initial.queued?.id);
            return;
        }
        throw new InvalidOperationException(phase);
    }
}
