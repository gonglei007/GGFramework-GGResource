// Process-death harness. Keep the real manager, installer, selector, journal and signature
// verification. Replace only the network boundary with deterministic local fixture bytes.
using GGFramework.GGHotUpdate;
using GGFramework.GGNetwork.Transport;
using UnityEngine;

internal sealed class CandidateProbe : IDisposable
{
    public void Dispose() { }

    private sealed class LoadProbe : RuntimeBinding
    {
        internal bool Loaded;
        public override bool RequiresRestart => Loaded;
        internal LoadProbe() : base("None", "matrix", ActivationMode.NextLaunch) { }
        public override void Preflight(ReleaseView files) { }
    }

    private static async Task VerifyRoute(string root, string mode)
    {
        int faults = 0;
        int switches = -1;
        var endpoint = new Uri("https://fixture.invalid/current.json");
        RangeTransport.Fault = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/bad/")) return;
            Interlocked.Increment(ref faults);
            if (mode == "digest") throw new TransferFailure("digest", 200, true);
            throw new TransferFailure("status", mode == "limit" ? 503 : int.Parse(mode));
        };
        var options = new UpdateOptions { Concurrency = 1, RetryBudget = 0, MirrorSwitchBudget = mode == "limit" ? 0 : 32 };
        using var manager = new HotUpdateManager<CandidateProbe>(root, "1.2.3", new[] { "table" },
            (_, _) => Task.FromResult(new CandidateProbe()), null, null, e =>
            {
                if (e.Stage == "transfer")
                {
                    switches = e.MirrorSwitches;
                    if (e.Retries != 0) throw new Exception("Retry limit ignored");
                }
            });
        try
        {
            if (await manager.UpdateAsync(endpoint, options) != UpdateStatus.Installed ||
                mode == "limit" || mode == "401" || mode == "403")
                throw new Exception("Incorrect installation");
            int expected = mode == "404" ? 2 : 1;
            if (faults != expected || switches != expected || manager.LastObserverError != null)
                throw new Exception($"Unexpected route {mode}: {faults}, {switches}");
        }
        catch (UnauthorizedAccessException) when (mode == "401" || mode == "403")
        {
            if (faults != 1 || switches != 0 || manager.Active != null) throw;
        }
        catch (IOException) when (mode == "limit")
        {
            if (faults != 1 || switches != 0 || manager.Active != null) throw;
        }
    }

    internal static async Task Run(string root, string phase)
    {
        RangeTransport.Source = root;
        if (phase.StartsWith("manager-next-"))
        {
            var settings = JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
            string action = phase.Substring("manager-next-".Length);
            RuntimeBinding binding = new ResourcesOnly("matrix", action.StartsWith("restart") ?
                ActivationMode.RestartRequired : ActivationMode.NextLaunch);
            var loader = new LoadProbe();
            if (action == "load") binding = loader;
            if (action == "legacy" || action == "wrong-root")
            {
                try
                {
                    using var wrong = new HotUpdateManager<CandidateProbe>(root, "1.2.3", new[] { "table" },
                        (files, _) => throw new Exception("Unexpected startup"), null, settings, null,
                        action == "legacy" ? null : new ResourcesOnly("other", ActivationMode.NextLaunch));
                }
                catch (InvalidDataException) { return; }
                throw new Exception("Opened another host's protected root");
            }
            var events = new List<string>();
            int calls = 0;
            using var delayed = new HotUpdateManager<CandidateProbe>(root, "1.2.3", new[] { "table" },
                (files, _) =>
                {
                    calls++;
                    if (action == "load" && files.Version == "v2")
                    {
                        loader.Loaded = true;
                        throw new FileLoadException("Fixture assembly cannot load");
                    }
                    if (action == "fault" && files.Version == "v2")
                        throw new System.Reflection.TargetInvocationException(new Exception("invalid entry"));
                    if (action == "reject" && files.Version == "v2") throw new InvalidDataException("bad table");
                    return Task.FromResult(new CandidateProbe());
                }, null, settings, e =>
                {
                    events.Add(e.Stage);
                    if (action == "renew-kill" && e.Stage == "renewed" && e.Version == "v1")
                        Environment.Exit(77);
                }, binding);
            var url = new Uri("https://fixture.invalid/signed.json");
            if (action == "renew-kill" || action == "renew-locked")
            {
                try { await delayed.UpdateAsync(url); }
                catch (Exception e) when (action == "renew-locked" && ReleaseSetStore.IsStorageError(e) &&
                    calls == 0 && delayed.HasQueuedRelease && delayed.Active == null) { return; }
                throw new Exception("Promoted before rollback proof was durable");
            }
            if (action == "load")
            {
                try { await delayed.RestoreAsync(); }
                catch (InvalidOperationException error) when (error.InnerException is InvalidDataException &&
                    loader.Loaded && !delayed.HasQueuedRelease && delayed.Active == null &&
                    events.Contains("factory-failed")) { return; }
                throw new Exception("Expected isolated DLL failure");
            }
            if (action == "conflict")
            {
                try { await delayed.UpdateAsync(url); }
                catch (InvalidDataException) when (calls == 0 && delayed.HasQueuedRelease &&
                    !events.Contains("transfer") && events.Contains("identity-conflict")) { return; }
                throw new Exception("Reused a release ID");
            }
            if (action == "withdrawn-back")
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.Current || delayed.Active.Files.Version != "v2")
                    throw new Exception("Expected v2");
                delayed.ConfirmHealthy();
                try { await delayed.QueueRollbackAsync(); }
                catch (InvalidDataException) when (!delayed.HasQueuedRelease) { return; }
                throw new Exception("Restored a withdrawn baseline");
            }
            if (action == "stable-back")
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.Current || delayed.Active.Files.Version != "v2")
                    throw new Exception("Expected v2");
                delayed.ConfirmHealthy();
                if (await delayed.QueueRollbackAsync() != UpdateStatus.NextLaunch) throw new Exception("No rollback");
                return;
            }
            if (action == "offline-expired")
            {
                try { await delayed.RestoreAsync(); }
                catch (IOException) when (delayed.Active == null && delayed.HasQueuedRelease &&
                    calls == 0 && events.Contains("rollback-unavailable")) { return; }
                throw new Exception("Promoted an offline candidate without a valid baseline");
            }
            if (action.StartsWith("blocked-"))
            {
                var state = JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(Path.Combine(root, "release-selection.json")));
                var path = Path.Combine(root, state.active.id, action.Substring(8));
                using var busy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                try { await delayed.UpdateAsync(url); }
                catch (IOException) when (calls == 0 && delayed.HasQueuedRelease &&
                    events.Contains("rollback-unavailable")) { return; }
                throw new Exception("Unreadable rollback baseline was ignored");
            }
            if (action.StartsWith("dialog-"))
            {
                using var cancel = new CancellationTokenSource();
                bool review = action.Contains("review"), external = action.Contains("cancel");
                var pending = new TaskCompletionSource<bool>();
                async Task<PlanDecision> Decide()
                {
                    await WaitForUI();
                    return PlanDecision.CleanRetiredAndProceed;
                }
                Task<bool> WaitForUI()
                {
                    if (external) cancel.CancelAfter(30);
                    return pending.Task;
                }
                var opts = new UpdateOptions { SessionTimeoutSeconds = external ? 20 : 1 };
                if (review) opts.ReviewPlan = (_, ct) => Decide();
                else opts.Confirm = (_, __, ct) => WaitForUI();
                var operation = delayed.UpdateAsync(url, opts, cancel.Token);
                try
                {
                    if (await Task.WhenAny(operation, Task.Delay(4500)) != operation)
                        throw new Exception("A lost dialog held the writer");
                    await operation;
                    throw new Exception("Late decision accepted");
                }
                catch (IOException ex) when (!external && ex.InnerException is TimeoutException) { }
                catch (OperationCanceledException) when (external && cancel.IsCancellationRequested) { }
                finally { pending.TrySetResult(true); }
                if (calls != 0 || delayed.Active != null || await delayed.RestoreAsync())
                    throw new Exception("Abandoned dialog changed the selection");
                if (await delayed.UpdateAsync(url) != UpdateStatus.Installed || calls != 1)
                    throw new Exception("Writer was not released");
                delayed.ConfirmHealthy();
                return;
            }
            if (action.StartsWith("poll-"))
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch) throw new Exception("Not queued");
                delayed.ConfirmHealthy();
                var state = JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(Path.Combine(root, "release-selection.json")));
                string path = Path.Combine(root, state.queued.id, "table", "x");
                if (action.Contains("locked"))
                {
                    using var busy = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    if (await delayed.UpdateAsync(url) != UpdateStatus.Declined || !delayed.HasQueuedRelease ||
                        !events.Contains("queue-deferred")) throw new Exception("Temporary failure not deferred");
                    return;
                }
                if (action.Contains("cached") && await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch)
                    throw new Exception("Cannot prime queue");
                if (action.Contains("missing")) File.Delete(path);
                if (action.Contains("corrupt"))
                {
                    File.WriteAllText(path, "xx");
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
                }
                if (action.Contains("renew")) File.Copy(Path.Combine(root, "new.json"), Path.Combine(root, "signed.json"), true);
                if (await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch ||
                    await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch) throw new Exception("Queue not ready");
                bool damage = action.Contains("missing") || action.Contains("corrupt");
                if (events.Count(e => e == "transfer") != (damage ? 2 : 1) ||
                    events.Contains("candidate-rejected") != damage || calls != 1)
                    throw new Exception("Wrong queue recovery");
                if (action.Contains("renew") && !damage && events.Count(e => e == "renewed") != 1)
                    throw new Exception("Expected a single queue renewal");
                return;
            }
            if (action == "same-process-missing")
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch) throw new Exception("Not queued");
                delayed.ConfirmHealthy();
                var saved = JsonUtility.FromJson<ReleaseSelection>(File.ReadAllText(Path.Combine(root, "release-selection.json")));
                File.Delete(Path.Combine(root, saved.queued.id, ".catalog"));
                if (await delayed.UpdateAsync(url) != UpdateStatus.NextLaunch || !delayed.HasQueuedRelease ||
                    events.Count(e => e == "transfer") != 2) throw new Exception("Missing queue not repaired");
                return;
            }
            if (action == "mismatch")
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.Incompatible || calls != 0 || delayed.Active != null)
                    throw new Exception("Wrong host touched a runtime");
                return;
            }
            if (action == "bootstrap-mismatch")
            {
                if (await delayed.InstallBootstrapAsync(root, File.ReadAllText(Path.Combine(root, "signed.json"))))
                    throw new Exception("Accepted incompatible bootstrap");
                return;
            }
            if (action == "renew" || action == "online-back" || action == "held-back")
            {
                if (await delayed.UpdateAsync(url) != UpdateStatus.Current || delayed.Active.Files.Version != "v2" ||
                    delayed.HasQueuedRelease || calls != 1) throw new Exception("Unexpected online activation");
                delayed.ConfirmHealthy();
                if (action == "online-back" && await delayed.QueueRollbackAsync() != UpdateStatus.NextLaunch)
                    throw new Exception("Rollback not queued");
                if (action == "held-back" && (!delayed.RollbackSuperseded || !events.Contains("rollback-superseded")))
                    throw new Exception("Rollback not explicitly superseded");
                return;
            }
            if (action == "poll" || action == "restart-queue")
            {
                var status = action == "poll" ? UpdateStatus.NextLaunch : UpdateStatus.RestartRequired;
                if (await delayed.UpdateAsync(url) != status) throw new Exception("Queue failed");
                delayed.ConfirmHealthy();
                string file = Path.Combine(root,"release-selection.json");
                string original = File.ReadAllText(file);
                for (int i = 0; i < (action == "poll" ? 100 : 1); ++i)
                    if (await delayed.UpdateAsync(url) != status || File.ReadAllText(file) != original || calls != 1)
                        throw new Exception("Duplicate queue replaced or activated the candidate");
                if (events.Count(e => e == "transfer") != 1) throw new Exception("Repeated payload preparation");
                delayed.CancelQueuedRelease();
                if (delayed.HasQueuedRelease || Directory.GetDirectories(root).Count(dir =>
                    File.Exists(Path.Combine(dir, ".gg-owned"))) != 1) throw new Exception("Leaked queue");
                return;
            }
            if (action == "install" || action == "queue" || action == "restart-install")
            {
                var status = await delayed.UpdateAsync(url);
                var expected = action == "queue" ? UpdateStatus.NextLaunch : UpdateStatus.Installed;
                if (status != expected || calls != 1 || delayed.HasQueuedRelease != (action == "queue"))
                    throw new Exception($"Unexpected {status} / {calls}");
            }
            else if (!await delayed.RestoreAsync()) throw new Exception("Not restored: " + delayed.RecoveryError);
            if (action == "locked" && (!delayed.HasQueuedRelease || delayed.RecoveryError == null))
                throw new Exception("Storage fault destroyed pending release");
            var version = action == "back" ? "v2" : "v1";
            if (delayed.Active.Files.Version != version ||
                File.ReadAllText(Path.Combine(delayed.Active.Files.DirectoryFor("table"), "x")) != version)
                throw new Exception("Mixed release");
            delayed.ConfirmHealthy();
            if (action == "back" && (await delayed.QueueRollbackAsync() != UpdateStatus.NextLaunch ||
                delayed.Active.Files.Version != "v2")) throw new Exception("Rollback was not deferred");
            return;
        }
        if (phase.StartsWith("manager-route-"))
        {
            await VerifyRoute(root, phase.Substring("manager-route-".Length));
            return;
        }
        var policy = JsonUtility.FromJson<ReleaseProtection>(File.ReadAllText(Path.Combine(root, "keys.json")));
        using var manager = new HotUpdateManager<CandidateProbe>(root, "1.2.3", new[] { "table" },
            (view, _) =>
            {
                if (view.Version == "v1" && (phase == "manager-temporary" || phase == "manager-mixed"))
                    throw new IOException("Temporary v1 read failure");
                if (view.Version == "v2" && phase != "manager-normal" && phase != "manager-temporary" &&
                    phase != "manager-reopen" && phase != "manager-late-io")
                {
                    if (phase == "manager-classify") throw new InvalidOperationException("Bad bundle");
                    if (phase == "manager-reject") throw new InvalidDataException("Rejected content");
                    // The next process must first restore v1 without forgiving the failed v2.
                    Environment.Exit(77);
                }
                return Task.FromResult(new CandidateProbe());
            }, null, policy);
        manager.ClassifyFactoryError = error => error is InvalidOperationException
            ? ReleaseFailureKind.RuntimeInitialization : ReleaseFailureKind.Unknown;
        if (phase == "manager-strict")
        {
            if (!policy.requireRollback || !await manager.RestoreAsync()) throw new Exception("Missing v1");
            var original = manager.Active;
            string path = Path.Combine(original.Files.DirectoryFor("table"), "x");
            FileStream busy = null;
            try
            {
                // Acquire only after planning has finished reading v1 as a download seed.
                await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json"),
                    groupReady: (_, _) => busy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None));
            }
            catch (IOException e) when (busy != null && manager.Active == original &&
                e.Message.Contains("Cannot verify rollback baseline")) { return; }
            finally { busy?.Dispose(); }
            throw new Exception("Strict upgrade without an accessible v1");
        }
        if (phase == "manager-unavailable")
        {
            if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.NoUsableRelease ||
                manager.Active != null) throw new Exception("Expected unavailable status after two failed starts");
            return;
        }
        if (phase == "manager-mixed" || phase == "manager-v3-retry")
        {
            if (phase == "manager-mixed")
            {
                if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.Installed ||
                    !(manager.RecoveryError is AggregateException)) throw new Exception("Expected combined damage and IO");
            }
            else if (!await manager.RestoreAsync()) throw new Exception("Missing v3");
            if (manager.Active.Files.Version != "v3") throw new Exception("Expected v3");
            Environment.Exit(77);
        }
        if (phase == "manager-repair" || phase == "manager-repair-invalid" || phase == "manager-locked")
        {
            using var locked = phase == "manager-locked"
                ? new FileStream(Path.Combine(root, "release-selection.json.bak"), FileMode.Open, FileAccess.Read, FileShare.None)
                : null;
            RangeTransport.Fault = _ => throw new Exception("Repair contacted network");
            if (await manager.RestoreAsync() || manager.CanRepairSelection != (locked == null))
                throw new Exception("Incorrect repair classification");
            string grant = File.ReadAllText(Path.Combine(root, "signed.json"));
            try
            {
                if (!await manager.RepairFromBootstrapAsync(root, grant) || phase != "manager-repair" ||
                    manager.Active.Files.Version != "v1" || manager.CanRepairSelection) throw new Exception("Unexpected repair");
                manager.ConfirmHealthy();
            }
            catch (InvalidDataException) when (phase == "manager-repair-invalid" && manager.Active == null) { }
            catch (InvalidOperationException) when (phase == "manager-locked" && manager.Active == null) { }
            return;
        }
        if (phase == "manager-held")
        {
            if (!await manager.RestoreAsync()) throw new Exception("Expected healthy baseline");
            var original = manager.Active;
            if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.Declined ||
                !ReferenceEquals(original, manager.Active)) throw new Exception("Hold replaced the VM");
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "manager-stable")
        {
            if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.Installed ||
                manager.Active.Files.Version != "v1") throw new Exception("Did not select the stable lane");
            manager.ConfirmHealthy();
            return;
        }
        if (phase.StartsWith("manager-package-"))
        {
            RangeTransport.Fault = _ => throw new Exception("Offline bootstrap contacted a mirror");
            try
            {
                bool installed = await manager.InstallBootstrapAsync(root, File.ReadAllText(Path.Combine(root, "signed.json")));
                if (phase == "manager-package-online" && !installed && manager.Active == null) return;
                if (phase != "manager-package-valid" || !installed || manager.Active.Files.Version != "v1")
                    throw new Exception("Unexpected packaged decision");
                manager.ConfirmHealthy();
            }
            catch (InvalidDataException) when (phase == "manager-package-invalid" && manager.Active == null) { }
            return;
        }
        if (phase == "manager-normal")
        {
            await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json"));
            manager.ConfirmHealthy();
            return;
        }
        if (phase == "manager-late-io")
        {
            if (!await manager.RestoreAsync()) throw new Exception("Missing healthy v1");
            string catalog = Path.Combine(manager.Active.Files.DirectoryFor("table"), "..", ".catalog");
            using var locked = new FileStream(catalog, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.Installed)
                throw new Exception("Missing v2 upgrade");
            Environment.Exit(77);
        }
        if (phase == "manager-temporary" || phase == "manager-reopen")
        {
            if (phase == "manager-temporary")
            {
                if (await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json")) != UpdateStatus.Installed ||
                    !(manager.RecoveryError is IOException)) throw new Exception("Missing temporary restore failure");
            }
            else if (!await manager.RestoreAsync()) throw new Exception("Expected second v2 launch");
            if (manager.Active.Files.Version != "v2") throw new Exception("Wrong launch version");
            Environment.Exit(77);
        }
        if (phase == "manager-restore-kill" || phase == "manager-restore-prompt")
        {
            if (!await manager.RestoreAsync() || manager.Active.Files.Version != "v1")
                throw new Exception("Expected restored v1");
            phase = phase.Replace("restore-", "");
        }
        if (phase == "manager-kill" || phase == "manager-prompt")
        {
            var options = new UpdateOptions
            {
                Progress = (stage, _, _) => { if (stage == "transfer") Environment.Exit(77); },
                Confirm = (_, _, _) => { if (phase == "manager-prompt") Environment.Exit(77); return Task.FromResult(true); }
            };
            await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json"), options);
            throw new Exception("Missing interruption");
        }
        if (phase == "manager-offline" || phase == "manager-blocked")
        {
            bool expected = phase == "manager-offline";
            if (await manager.RestoreAsync() != expected || (manager.Active != null) != expected)
                throw new Exception("Unexpected offline decision");
            if (expected)
            {
                manager.ConfirmHealthy();
                if (File.Exists(Path.Combine(root, "maintenance"))) await manager.CleanRetiredAsync();
            }
            return;
        }
        try
        {
            var options = phase == "manager-renew" ? new UpdateOptions { AvailableBytes = _ => 0 } : null;
            var status = await manager.UpdateAsync(new Uri("https://fixture.invalid/signed.json"), options);
            if (phase == "manager-renew" && status != UpdateStatus.Current)
                throw new Exception("Renewal staged another installation");
            if (phase != "manager-initial" && phase != "manager-renew")
                throw new Exception("Unexpected successful update");
        }
        catch (InvalidDataException ex) when (phase == "manager-rescue" &&
            ex.Message == "Release withdrawn or quarantined: v2") { }
        catch (InvalidDataException ex) when (phase == "manager-classify" && ex.InnerException is InvalidOperationException) { }
        catch (InvalidDataException ex) when (phase == "manager-reject" &&
            ex.Message == "Rejected content") { }
        if (manager.Active?.Files.Version != "v1") throw new Exception("Missing healthy fallback");
        manager.ConfirmHealthy();
    }
}

namespace GGFramework.GGNetwork.Transport
{
    internal sealed class TransferFailure : IOException
    {
        public int Status { get; }
        public bool DiscardPartial { get; }
        public TimeSpan? RetryAfter => null;
        public TransferFailure(string message, int status = 0, bool discard = false, Exception cause = null)
            : base(message, cause) { Status = status; DiscardPartial = discard; }
    }

    internal sealed class RangeTransport : IDisposable
    {
        internal static string Source;
        internal static Action<Uri> Fault;
        public void Dispose() { }
        public Task ReceiveAsync(Uri uri, string part, long offset, long length, long limit, int timeout,
            CancellationToken token, Action<int> progress, byte[] post = null)
        {
            token.ThrowIfCancellationRequested();
            if (offset != 0 || uri.Host != "fixture.invalid") throw new InvalidOperationException();
            Fault?.Invoke(uri);
            var bytes = File.ReadAllBytes(Path.Combine(Source, Path.GetFileName(uri.AbsolutePath)));
            File.WriteAllBytes(part, bytes);
            progress?.Invoke(bytes.Length);
            return Task.CompletedTask;
        }
    }
}
