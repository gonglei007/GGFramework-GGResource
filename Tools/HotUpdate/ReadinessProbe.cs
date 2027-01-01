// Process fixture. Each cold phase runs against the same on-disk selector in a fresh CLR.
using GGFramework.GGHotUpdate;
using GGFramework.GGNetwork.Transport;
using UnityEngine;

internal sealed class ReadinessProbe : IDisposable
{
    public void Dispose() { }

    public static async Task Run(string root, string phase)
    {
        RangeTransport.Source = root;
        var policy = JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
        var url = new Uri("https://fixture.invalid/signed.json");
        var selector = Path.Combine(root, "release-selection.json");
        ReleaseSelection Read() => JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(selector));
        string PathOf(ReleasePointer p, string name) => Path.Combine(root, p.id, name);
        var mode = File.ReadAllText(Path.Combine(root, "mode"));
        var binding = mode == "Immediate" ? null : new ResourcesOnly("matrix", Enum.Parse<ActivationMode>(mode));
        var events = new List<ReleaseEvent>();
        var opened = new List<string>();
        bool finalCheck = false, allow = true, candidateSeen = false;
        bool Authorize(ReleaseInfo info)
        {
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
