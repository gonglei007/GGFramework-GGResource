using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace GGFramework.GGHotUpdate
{
    public enum ReleaseFailureKind
    {
        Unknown, Network, Storage, Authorization, Cancelled, InvalidContent, RuntimeInitialization, ExternalService
    }

    public sealed class ActiveRelease<T> where T : class, IDisposable
    {
        public ReleaseView Files { get; }
        public T Runtime { get; }
        public string StartupAttemptId { get; internal set; }
        internal ActiveRelease(ReleaseView files, T runtime) { Files = files; Runtime = runtime; }
    }

    // One owner per root. Call on the Unity thread. The factory prepares an isolated runtime
    // and must dispose its own partial work on failure. Never mutate live objects in the factory.
    public sealed class HotUpdateManager<T> : IDisposable where T : class, IDisposable
    {
        private readonly ReleaseSetStore store;
        private readonly RuntimeBinding binding;
        public bool HasQueuedRelease => selection?.queued != null;
        private bool Delayed => binding != null && binding.Mode != ActivationMode.Immediate;
        private bool Compatible(ReleaseSet set) => binding == null
            ? string.IsNullOrEmpty(set.runtime) && string.IsNullOrEmpty(set.host) && string.IsNullOrEmpty(set.activation)
            : binding.Matches(set);
        private readonly Func<ReleaseView, CancellationToken, Task<T>> prepare;
        private readonly FileStream lease;
        private readonly ReleaseSafety safety;
        private readonly Action<ReleaseEvent> observer;
        public Exception LastObserverError { get; private set; }
        // Optional host classification for exceptions from the isolated factory only.
        public Func<Exception, ReleaseFailureKind> ClassifyFactoryError { get; set; }

        private ReleaseFailureKind Classify(Exception error, CancellationToken token)
        {
            if (token.IsCancellationRequested || error is OperationCanceledException) return ReleaseFailureKind.Cancelled;
            // FileLoadException derives from IOException. Once code is resident a loader
            // rejection is not a recoverable disk read and must charge this candidate.
            if (binding?.RequiresRestart == true &&
                (error is FileLoadException || error is FileNotFoundException || error is BadImageFormatException))
                return ReleaseFailureKind.RuntimeInitialization;
            if (error is UnauthorizedAccessException) return ReleaseFailureKind.Authorization;
            if (error is InvalidDataException) return ReleaseFailureKind.InvalidContent;
            if (error is IOException) return ReleaseFailureKind.Storage;
            try { return ClassifyFactoryError?.Invoke(error) ?? ReleaseFailureKind.Unknown; }
            catch (Exception failure) { LastObserverError = failure; return ReleaseFailureKind.Unknown; }
        }

        private void Report(string stage, string version, string reason = null)
        {
            Emit(new ReleaseEvent(stage, version, reason));
        }

        private string operationId;
        private string attemptContext;
        private ActiveRelease<T> handoff;
        private bool restartOnly;
        // Optional monotonic host revision for policies that can change during evaluation.
        public Func<long> AuthorizationRevision { get; set; }

        private void Emit(ReleaseEvent data)
        {
            data.OperationId = operationId;
            data.Channel = safety?.Channel;
            data.Platform = safety?.Platform;
            if (data.Stage == "startup") attemptContext = safety.PendingId;
            data.StartupAttemptId = attemptContext ?? Active?.StartupAttemptId;
            data.Sequence = safety?.Sequence ?? 0;
            try { observer?.Invoke(data); }
            catch (Exception error) { LastObserverError = error; }
        }

        public void ConfirmHealthy() => FinishStartup(true);
        public void AbandonStartup() => FinishStartup(false);

        private void FinishStartup(bool healthy)
        {
            Enter();
            try
            {
                if (safety == null || Active == null) throw new InvalidOperationException("Expected a protected runtime");
                safety.Finish(Active.Files.Version, healthy);
            }
            finally { busy = false; }
        }
        private readonly Func<ReleaseInfo, bool> authorize;
        private Func<ReleaseInfo, bool> updatePolicy;
        private ReleaseSelection selection;
        private enum Commit { None, Required, Repair, MemoryOnly }
        private bool busy, disposed;
        public ActiveRelease<T> Active { get; private set; }
        public Exception LastCleanupError { get; private set; }
        public Exception RecoveryError { get; private set; }
        // A verified offline runtime can be used even if repairing the selector failed.
        public Exception PersistenceError { get; private set; }
        public bool IsMemoryOnly { get; private set; }
        // Only an explicit bootstrap repair may replace unreadable, structurally invalid selectors.
        public bool CanRepairSelection { get; private set; }
        private readonly System.Collections.Generic.HashSet<string> rejectedPointers =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare)
            : this(root, clientVersion, groups, prepare, null) { }

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare, Func<ReleaseInfo, bool> authorize)
            : this(root, clientVersion, groups, prepare, authorize, null) { }

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare, Func<ReleaseInfo, bool> authorize,
            ReleaseProtection protection, Action<ReleaseEvent> observer = null)
            : this(root, clientVersion, groups, prepare, authorize, protection, observer, null) { }

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare, Func<ReleaseInfo, bool> authorize,
            ReleaseProtection protection, Action<ReleaseEvent> observer, RuntimeBinding binding)
        {
            if (binding != null && (binding.Runtime == "HybridCLR" || binding.Runtime == "ToLua") && protection == null)
                throw new ArgumentException("Explicit code bindings require a signed release policy");
            this.binding = binding;
            this.authorize = authorize;
            this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
            store = new ReleaseSetStore(root, clientVersion, groups);
            lease = store.Acquire();
            this.observer = observer;
            try
            {
                if (protection != null)
                {
                    store.RequireBinding(binding);
                    operationId = Guid.NewGuid().ToString("N");
                    safety = new ReleaseSafety(store.Root, protection, Report, binding);
                    attemptContext = safety.RecoveredAttempt;
                    safety.ReportRecovery();
                    attemptContext = null;
                }
                else if (File.Exists(ReleaseSafety.PathFor(store.Root)) || File.Exists(ReleaseSafety.PathFor(store.Root) + ".withdrawal"))
                    throw new InvalidOperationException("Cannot open a protected release root without its policy");
            }
            catch { lease.Dispose(); throw; }
        }

        private void Enter(bool recovery = false)
        {
            if (disposed) throw new ObjectDisposedException(nameof(HotUpdateManager<T>));
            if (busy) throw new InvalidOperationException("A release operation is already in progress");
            operationId = Guid.NewGuid().ToString("N");
            if (restartOnly && !recovery) throw new InvalidOperationException("Restart after rejecting this runtime");
            attemptContext = null;
            busy = true;
        }

        // No yield, observer or housekeeping after arming the host's startup attempt.
        private void Exit()
        {
            var owner = handoff;
            handoff = null;
            try
            {
                if (owner != null && ReferenceEquals(owner, Active))
                    safety.Begin(owner.Files.Version, owner.StartupAttemptId);
            }
            catch (Exception error)
            {
                PersistenceError = error;
                Active = null;
                Close(owner.Runtime);
                throw;
            }
            finally { busy = false; }
        }

        private void Standby()
        {
            if (Active == null) return;
            if (handoff == Active) Report("standby", Active.Files.Version);
            else if (safety.Suspend(Active.Files.Version)) handoff = Active;
        }

        // Schedule at an idle point after confirmation. The writer lease and busy guard
        // cover enumeration and deletion, including both durable selector copies.
        public async Task CleanRetiredAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                if (Active == null || IsMemoryOnly || PersistenceError != null ||
                    safety != null && (!string.IsNullOrEmpty(safety.PendingId) || !safety.Healthy(Active.Files.Version)))
                    throw new InvalidOperationException("Expected a confirmed durable selection");
                await Task.Run(() => store.Prune(selection, token), token);
                Report("maintenance-complete", Active.Files.Version);
            }
            catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
            {
                LastCleanupError = error;
                throw;
            }
            finally { busy = false; }
        }

        public async Task<bool> RestoreAsync(CancellationToken token = default)
        {
            Enter();
            try { return await RestoreCore(token); }
            finally { Exit(); }
        }

        private ReleaseSelection ReadSelection(out Commit commit)
        {
            RecoveryError = null;
            CanRepairSelection = false;
            rejectedPointers.Clear();
            commit = Commit.None;
            try
            {
                var primary = store.Read(false);
                if (primary != null) return primary;
            }
            catch (Exception e) when (ReleaseSetStore.IsRecoverable(e)) { RecoveryError = e; }
            try
            {
                var backup = store.Read(true);
                if (backup != null)
                {
                    RecoveryError ??= new InvalidDataException("Missing primary selection");
                    commit = ReleaseSetStore.IsStorageError(RecoveryError) ? Commit.MemoryOnly : Commit.Repair;
                    return backup;
                }
            }
            catch (Exception e) when (ReleaseSetStore.IsRecoverable(e))
            {
                // Either storage failure vetoes destructive repair, even if the other copy is corrupt.
                if (RecoveryError == null || ReleaseSetStore.IsStorageError(e)) RecoveryError = e;
            }
            CanRepairSelection = safety != null && RecoveryError is InvalidDataException;
            return new ReleaseSelection();
        }

        private bool queuedReadDeferred;
        private ReleaseSetStore.PollCache pollCache, rollbackCache;
        private ReleaseCatalog inspectedQueue;
        private RollbackUnavailableException rollbackDeferred;

        private sealed class RollbackUnavailableException : IOException
        {
            internal RollbackUnavailableException(Exception cause)
                : base("Cannot verify rollback baseline before promotion", cause) { }
        }

        private void DeferRollback(Exception error)
        {
            rollbackDeferred = error as RollbackUnavailableException ?? new RollbackUnavailableException(error);
            RecoveryError = rollbackDeferred;
            queuedReadDeferred = true;
            Report("promotion-deferred", null, "rollback");
        }

        private void Unavailable(string role, string version, string reason)
        {
            Emit(new ReleaseEvent("rollback-unavailable", version, reason) { Role = role });
        }

        private void Measured(string stage, string role, string version, System.Diagnostics.Stopwatch watch,
            ReleaseSetStore.PollCache cache)
        {
            Emit(new ReleaseEvent(stage, version, null) { Role = role, VerificationMilliseconds = watch.ElapsedMilliseconds,
                HashedFiles = cache.Hashed, ReusedFiles = cache.Reused });
        }
        public bool RollbackSuperseded { get; private set; }
        private void SupersedeQueue(CancellationToken token)
        {
            bool rollback = selection.previous?.id == selection.queued.id;
            SaveQueue(null, token);
            RollbackSuperseded = rollback;
            Report(rollback ? "rollback-superseded" : "superseded", null, "online-target");
        }

        // A valid current decision is allowed to renew the exact saved catalog. VerifySaved
        // compares the complete descriptor and all manifest digests, never just version strings.
        private async Task<ReleaseCatalog> VerifyQueue(string proof, CancellationToken token, ReleaseCatalog poll = null)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var queued = selection.queued;
            bool renew = proof != null && await Task.Run(() =>
                SavedProof(queued, poll ?? store.ReadCatalog(queued)) != proof, token);
            // A changed sidecar or a new queue always starts with a full verification.
            var cache = poll == null ? null : !renew && pollCache?.Fresh == true
                ? pollCache : new ReleaseSetStore.PollCache();
            pollCache = null;
            var data = await Task.Run(() => Verify(queued, token, proof, cache, poll), token);
            if (renew)
            {
                await SaveProof(queued, proof, token);
                Report("renewed", data.release.version);
            }
            pollCache = cache;
            if (cache != null) Measured("queue-check", "queued", data.release.version, watch, cache);
            return data;
        }

        // A publisher conflict must never take the local-corruption path, which
        // retires the candidate. Make this check before writing any new proof.
        private void CheckIdentity(ReleaseSet saved, ReleaseSet offered)
        {
            if (offered == null || saved.version != offered.version ||
                JsonUtility.ToJson(saved) == JsonUtility.ToJson(offered)) return;
            Report("identity-conflict", saved.version, "descriptor");
            throw new InvalidDataException("A published release ID cannot be reused: " + saved.version);
        }

        // Do not require a still-valid OLD proof to rotate a key or renew a stable
        // lane. Verify the signed descriptor and every installed byte against the
        // accepted grant, then persist it before any promotion can retire the VM.
        // Read and compare every known identity before changing sidecars or the queue.
        private async Task<ReleaseCatalog> InspectInstalled(ReleasePointer pointer, ReleaseSet target,
            ReleaseSet stable, CancellationToken token)
        {
            if (pointer == null) return null;
            ReleaseCatalog local;
            try { local = await Task.Run(() => store.ReadCatalog(pointer), token); }
            catch (Exception error) when (ReleaseSetStore.IsRecoverable(error))
            {
                bool missing = error is FileNotFoundException || error is DirectoryNotFoundException;
                if (!missing && ReleaseSetStore.IsStorageError(error) &&
                    (pointer == selection.previous || stable != null || HasQueuedRelease || safety.RequireRollback))
                {
                    Unavailable(pointer == selection.previous ? "previous" : "active", null, "catalog-busy");
                    throw;
                }
                // Known missing/corrupt copies go through normal startup recovery.
                return null;
            }
            CheckIdentity(local.release, target);
            CheckIdentity(local.release, stable);
            return local;
        }

        private async Task RefreshInstalled(ReleasePointer pointer, ReleaseCatalog local,
            ReleaseSet target, ReleaseSet stable, string proof, CancellationToken token)
        {
            if (local == null) return;
            var id = local.release.version;
            if ((target?.version != id && stable?.version != id) || safety.Blocked(id) ||
                !Authorized(local.release)) return;
            try
            {
                bool changed = await Task.Run(() =>
                {
                    if (SavedProof(pointer, local) == proof) return false;
                    Verify(pointer, token, proof);
                    return true;
                }, token);
                if (!changed) return;
                await SaveProof(pointer, proof, token);
                Report("renewed", id);
            }
            catch (InvalidDataException) { return; } // Never renew damaged content.
            catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
            {
                Unavailable(pointer == selection.previous ? "previous" : "active", id, "renewal-storage");
                throw;
            }
        }

        // Fail outside the candidate-rejection path. A blocked rollback must not evict a valid queue.
        private async Task<ReleaseCatalog> EnsureRollback(ReleasePointer previous, string candidate,
            CancellationToken token, bool poll = false, bool final = false)
        {
            if (safety == null || selection.active == null) return null;
            string version = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (previous == null) throw new InvalidDataException("Missing rollback pointer");
                var local = await Task.Run(() => store.ReadCatalog(previous), token);
                version = local.release.version;
                if (!safety.RequireRollback && safety.Blocked(version))
                {
                    if (!final) Unavailable("active", version, "blocked");
                    return null;
                }
                // The proof is always read and verified. Only warm polls can reuse file digests.
                var saved = await Task.Run(() => SavedProof(previous, local), token);
                var cache = !poll ? null : rollbackCache?.Fresh == true &&
                    rollbackCache.PointerId == previous.id && rollbackCache.Proof == saved ? rollbackCache :
                    new ReleaseSetStore.PollCache { PointerId = previous.id, Proof = saved };
                rollbackCache = null;
                var data = await Task.Run(() => Verify(previous, token, saved, cache, local), token);
                if (version == candidate || !safety.Healthy(version) || !BaselineAuthorized(data.release))
                    throw new InvalidDataException("Unconfirmed or ineligible rollback version");
                binding?.Preflight(new ReleaseView(store.PathFor(previous), data.release));
                CheckWindow(data);
                rollbackCache = cache;
                if (poll) Measured("rollback-check", "active", version, watch, cache);
                else if (!final) Report("rollback-ready", version);
                return data;
            }
            catch (Exception error) when (ReleaseSetStore.IsRecoverable(error))
            {
                Unavailable("active", version, ReleaseSetStore.IsStorageError(error) ? "storage" : "invalid");
                throw new RollbackUnavailableException(error);
            }
        }

        private bool BaselineAuthorized(ReleaseSet release)
        {
            if (Authorized(release)) return true;
            if (Active?.Files.Version == release.version)
            {
                var stale = Active;
                Active = null;
                Close(stale.Runtime);
                Report("runtime-stopped", release.version, "policy");
            }
            return false;
        }

        // Preflight, IO and progress callbacks are complete. Host predicates must be
        // pure, or supply a monotonic revision if their snapshot can change mid-call.
        private bool FinalDecision(ReleaseCatalog target, ReleaseCatalog baseline)
        {
            long? revision = AuthorizationRevision?.Invoke();
            bool allowed = Authorized(target.release);
            bool eligible = baseline == null || BaselineAuthorized(baseline.release);
            if (!eligible || revision != AuthorizationRevision?.Invoke())
            {
                Unavailable("active", baseline?.release.version, "policy");
                throw new RollbackUnavailableException(new UnauthorizedAccessException("Rollback policy changed"));
            }
            try { CheckWindow(baseline); }
            catch (InvalidDataException error)
            {
                Unavailable("active", baseline.release.version, "window");
                throw new RollbackUnavailableException(error);
            }
            CheckExpiry(target);
            return allowed;
        }

        private void CheckWindow(ReleaseCatalog data)
        {
            if (data != null && data.expiresUtc - DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= safety.RollbackWindow)
                throw new InvalidDataException("Insufficient remaining rollback grant lifetime");
        }

        private static void CheckExpiry(ReleaseCatalog data)
        {
            if (!string.IsNullOrEmpty(data.proof) && data.expiresUtc <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new InvalidDataException("Candidate grant expired during verification");
        }

        private async Task<ReleaseCatalog> ReadQueue(CancellationToken token)
        {
            try { return await Task.Run(() => store.ReadCatalog(selection.queued), token); }
            catch (Exception error) when (error is InvalidDataException || error is FileNotFoundException ||
                error is DirectoryNotFoundException)
            {
                RecoveryError = error;
                SaveQueue(null, token);
                Report("candidate-rejected", null, "missing-or-invalid-catalog");
            }
            catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
            {
                RecoveryError = error;
                queuedReadDeferred = true;
                Report("queue-deferred", null, "storage");
            }
            return null;
        }

        private async Task<bool> RestoreCore(CancellationToken token, ReleaseSet onlineTarget = null,
            string proof = null, ReleaseSet stable = null, ReleaseSet offered = null, bool bootstrap = false)
        {
            token.ThrowIfCancellationRequested();
            rollbackDeferred = null;
            queuedReadDeferred = false;
            inspectedQueue = null;
            safety?.EnsureDurable();
            if (safety?.NeedsOnline == true) return false;
            Commit commit = Commit.None;
            if (Active == null)
            {
                selection = ReadSelection(out commit);
                try { await Task.Run(() => store.RecoverPending(selection, token), token); }
                catch (Exception error) when (ReleaseSetStore.IsRecoverable(error)) { LastCleanupError = error; }
                if (selection.active == null) return false;
            }
            if (proof != null && commit != Commit.MemoryOnly && !IsMemoryOnly)
            {
                var target = offered ?? onlineTarget;
                bool inspectingPrior = false;
                try
                {
                    var current = await InspectInstalled(selection.active, target, stable, token);
                    inspectingPrior = true;
                    ReleaseCatalog prior = null;
                    try { prior = await InspectInstalled(selection.previous, target, stable, token); }
                    catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
                    {
                        // A busy prior must block promotion, not a matching active renewal.
                        token.ThrowIfCancellationRequested();
                        DeferRollback(error);
                    }
                    inspectingPrior = false;
                    var queued = HasQueuedRelease && Delayed ? await ReadQueue(token) : null;
                    if (queued != null)
                    {
                        CheckIdentity(queued.release, target);
                        CheckIdentity(queued.release, stable);
                    }
                    await RefreshInstalled(selection.active, current, onlineTarget, stable, proof, token);
                    inspectingPrior = true;
                    await RefreshInstalled(selection.previous, prior, onlineTarget, stable, proof, token);
                    inspectingPrior = false;
                    if (rollbackDeferred != null) queuedReadDeferred = true;
                    else if (queued != null && queued.release.version != onlineTarget?.version) SupersedeQueue(token);
                    else if (Active != null) inspectedQueue = queued;
                }
                catch (Exception error) when (ReleaseSetStore.IsStorageError(error) &&
                    (inspectingPrior || HasQueuedRelease || Active == null && selection.previous != null))
                {
                    token.ThrowIfCancellationRequested();
                    DeferRollback(error);
                }
            }
            if (Active != null) return true;
            if (selection.queued != null && commit != Commit.MemoryOnly && Delayed &&
                !queuedReadDeferred && selection.queuedBy != RuntimeBinding.Launch)
            {
                var queued = selection.queued;
                bool returning = queued.id == selection.previous?.id;
                try
                {
                    if (!returning) await EnsureRollback(selection.active, onlineTarget?.version, token);
                    var next = await VerifyQueue(proof, token);
                    if (!returning && safety != null && !next.currentOffer)
                    {
                        // The selector can predate an accepted pause, replacement or renewal.
                        // Keep the bytes for online reconciliation. Never enter the factory.
                        queuedReadDeferred = true;
                        Report("promotion-held", next.release.version, "decision-recheck");
                    }
                    else if (Authorized(next.release))
                    {
                        await Activate(queued, selection.active, Commit.Required, token, !returning);
                        return true;
                    }
                    else SupersedeQueue(token);
                }
                catch (RollbackUnavailableException error)
                {
                    DeferRollback(error);
                    if (binding.RequiresRestart)
                        throw new InvalidOperationException("Restart before restoring prior code", error);
                }
                catch (InvalidDataException error)
                {
                    RecoveryError = error;
                    SaveQueue(null, token);
                    Report("candidate-rejected", null, error.Message);
                    if (binding.RequiresRestart) throw new InvalidOperationException("Restart before restoring prior code", error);
                }
                catch (Exception error) when (ReleaseSetStore.IsStorageError(error) && !binding.RequiresRestart)
                {
                    token.ThrowIfCancellationRequested();
                    RecoveryError = error;
                    queuedReadDeferred = true;
                    Report("queue-deferred", null, "storage");
                    // Leave the selector intact. The baseline still has to pass its own proof and policy.
                }
            }
            try
            {
                await Activate(selection.active, selection.previous, commit, token);
                return true;
            }
            catch (Exception error) when (ReleaseSetStore.IsRecoverable(error))
            {
                token.ThrowIfCancellationRequested();
                RecoveryError = error;
                if (binding?.RequiresRestart == true)
                    throw new InvalidOperationException("Restart before restoring prior code", error);
                RejectDamaged(selection.active, error);
                if (selection.previous == null)
                {
                    if (rollbackDeferred != null && (!bootstrap || ReleaseSetStore.IsStorageError(error)))
                        throw rollbackDeferred;
                    return false;
                }
                // An IO failure or a policy refusal does not prove the content is damaged.
                // Leave the durable choice alone and allow retry after the failure clears.
                bool temporary = ReleaseSetStore.IsStorageError(error) || commit == Commit.MemoryOnly;
                try
                {
                    await Activate(selection.previous, temporary ? selection.active : null,
                        temporary ? Commit.MemoryOnly : Commit.Repair, token);
                    Report("fallback-restored", Active.Files.Version, temporary ? "memory-only" : "repaired");
                    return true;
                }
                catch (Exception fallback) when (ReleaseSetStore.IsRecoverable(fallback))
                {
                    token.ThrowIfCancellationRequested();
                    RejectDamaged(selection.previous, fallback);
                    RecoveryError = new AggregateException(error, fallback);
                    if (rollbackDeferred != null && (!bootstrap || temporary || ReleaseSetStore.IsStorageError(fallback)))
                        throw rollbackDeferred;
                    return false;
                }
            }
        }

        private void RejectDamaged(ReleasePointer pointer, Exception error)
        {
            if (error is InvalidDataException || error is FileNotFoundException || error is DirectoryNotFoundException)
                rejectedPointers.Add(pointer.id);
        }

        private bool Authorized(ReleaseSet release) => Compatible(release) && release.groups.All(info =>
            (authorize == null || authorize(info)) && (updatePolicy == null || updatePolicy(info)));

        // A queued pointer shares the selector's atomic rename and mirror. Active
        // and previous stay untouched, including when the write is interrupted.
        private string[] Commands(string command) => command == null ? selection?.rollbackCommands :
            (selection.rollbackCommands ?? Array.Empty<string>()).Append(command).ToArray();

        private bool SaveQueue(ReleasePointer next, CancellationToken token, ReleaseCatalog target = null,
            ReleaseCatalog baseline = null, string command = null)
        {
            var value = new ReleaseSelection { active = selection.active, previous = selection.previous,
                queued = next, queuedBy = next == null ? null : RuntimeBinding.Launch, rollbackCommands = Commands(command) };
            var temp = store.PrepareSelection(value);
            try
            {
                if (target != null && !FinalDecision(target, baseline)) return false;
                if (command != null) CheckWindow(target);
                token.ThrowIfCancellationRequested();
                store.Select(temp);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            inspectedQueue = null;
            pollCache = rollbackCache = null;
            var retired = selection.queued;
            selection = value;
            try { PersistenceError = store.Mirror(value); }
            catch (Exception error) { PersistenceError = error; }
            if (PersistenceError == null)
            {
                try { store.RetireQueued(retired, value); }
                catch (Exception error) { LastCleanupError = error; }
            }
            return true;
        }

        private async Task<UpdateStatus> Queue(ReleasePointer next, CancellationToken token, string command = null)
        {
            if (IsMemoryOnly || Active == null || command == null && safety != null && !safety.Healthy(Active.Files.Version))
                throw new InvalidOperationException("Confirm a durable baseline before staging another version");
            var data = await Task.Run(() => Verify(next, token), token);
            bool forward = next.id != selection.previous?.id;
            if (forward && safety != null && !data.currentOffer)
                throw new InvalidDataException("Staging requires a current offer");
            if (!Authorized(data.release)) throw new InvalidDataException("Unexpected runtime or authorization");
            binding.Preflight(new ReleaseView(store.PathFor(next), data.release));
            var rollback = forward ? await EnsureRollback(selection.active, data.release.version, token, final: true) : null;
            if (!SaveQueue(next, token, data, rollback, command)) return UpdateStatus.Declined;
            Report("queued", data.release.version, binding.Mode.ToString());
            return binding.Mode == ActivationMode.NextLaunch ? UpdateStatus.NextLaunch : UpdateStatus.RestartRequired;
        }

        public async Task<UpdateStatus> QueueRollbackAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                safety?.EnsureDurable();
                if (!Delayed || safety?.NeedsOnline == true || selection?.previous == null)
                    return UpdateStatus.Declined;
                var result = await Queue(selection.previous, token);
                if (result == UpdateStatus.Declined) return result;
                RollbackSuperseded = false;
                Report("rollback-queued", Active.Files.Version, "subject-to-online-decision");
                return result;
            }
            finally { busy = false; }
        }

        public void CancelQueuedRelease()
        {
            Enter();
            try
            {
                if (HasQueuedRelease && !IsMemoryOnly) SaveQueue(null, CancellationToken.None);
            }
            finally { busy = false; }
        }

        // Explicit business failure is bound to a specific startup, never to whichever
        // version happens to be active when a late callback arrives.
        public async Task<UpdateStatus> ReportUnhealthyAndRollbackAsync(string startupAttemptId, string reason,
            CancellationToken token = default)
        {
            Enter(recovery: true);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(startupAttemptId, "N", out _) || string.IsNullOrWhiteSpace(reason))
                    throw new ArgumentException("Expected a startup attempt and failure reason");
                if (safety == null || safety.NeedsOnline) return UpdateStatus.Declined;
                safety.EnsureDurable();
                if (startupAttemptId == safety.RejectedAttempt)
                {
                    if (!restartOnly) return UpdateStatus.Declined;
                }
                else
                {
                    if (Active == null || IsMemoryOnly || startupAttemptId != safety.PendingId ||
                        startupAttemptId != Active.StartupAttemptId) return UpdateStatus.Declined;
                    var failed = Active;
                    attemptContext = startupAttemptId;
                    // Persist the denial before examining a possibly busy/damaged rollback.
                    // An interruption here must never re-enter the bad version.
                    try { safety.RejectStartup(failed.Files.Version, startupAttemptId); }
                    catch (Exception error) { PersistenceError = error; throw; }
                    finally
                    {
                        restartOnly = true;
                        Active = null;
                        Close(failed.Runtime);
                    }
                    Report("quarantined", failed.Files.Version, "business-failure");
                    Report("startup-rejected", failed.Files.Version, reason);
                }
                attemptContext = startupAttemptId;
                if (selection.previous != null)
                {
                    try
                    {
                        var prior = await Task.Run(() => Verify(selection.previous, token), token);
                        if (safety.Healthy(prior.release.version))
                        {
                            binding?.Preflight(new ReleaseView(store.PathFor(selection.previous), prior.release));
                            CheckWindow(prior);
                            if (FinalDecision(prior, null))
                            {
                                Report("recovery-ready", prior.release.version);
                                return UpdateStatus.RestartRequired;
                            }
                        }
                    }
                    catch (Exception error) when (ReleaseSetStore.IsRecoverable(error)) { RecoveryError = error; }
                }
                Report("rescue-required", safety.RejectedVersion);
                return UpdateStatus.NoUsableRelease;
            }
            finally { busy = false; }
        }

        // Unlike the legacy swap this command names the destination. Receipts travel
        // with the atomic selector so retries cannot exchange the two versions again.
        public async Task<UpdateStatus> RollbackToAsync(string expectedVersion, string targetVersion,
            string operationId, CancellationToken token = default)
        {
            Enter();
            try
            {
                token.ThrowIfCancellationRequested();
                ReleaseSet.Identifier(expectedVersion);
                ReleaseSet.Identifier(targetVersion);
                ReleaseSet.Identifier(operationId);
                if (expectedVersion == targetVersion || operationId.Length > 128)
                    throw new ArgumentException("Invalid rollback command");
                if (safety == null || safety.NeedsOnline || Active == null || IsMemoryOnly)
                    return UpdateStatus.Declined;
                safety.EnsureDurable();
                string command = operationId + ":" + expectedVersion + ":" + targetVersion;
                var receipt = selection.rollbackCommands?.FirstOrDefault(
                    c => c.StartsWith(operationId + ":", StringComparison.Ordinal));
                if (receipt != null && receipt != command || !safety.Healthy(targetVersion))
                    return UpdateStatus.Declined;
                bool current = Active.Files.Version == targetVersion;
                if (!current && Active.Files.Version != expectedVersion) return UpdateStatus.Declined;
                var pointer = current ? selection.active : selection.previous;
                if (pointer == null || current && HasQueuedRelease) return UpdateStatus.Declined;
                var target = await Task.Run(() => Verify(pointer, token), token);
                if (target.release.version != targetVersion) return UpdateStatus.Declined;
                binding?.Preflight(new ReleaseView(store.PathFor(pointer), target.release));
                CheckWindow(target);
                if (!FinalDecision(target, null)) return UpdateStatus.Declined;
                token.ThrowIfCancellationRequested();
                if (current) return UpdateStatus.Current;
                if (receipt != null)
                {
                    if (!Delayed || selection.queued?.id != pointer.id) return UpdateStatus.Declined;
                    return binding.Mode == ActivationMode.NextLaunch ? UpdateStatus.NextLaunch : UpdateStatus.RestartRequired;
                }
                UpdateStatus result;
                if (Delayed) result = await Queue(pointer, token, command);
                else
                {
                    await Activate(pointer, selection.active, Commit.Required, token, command: command);
                    result = UpdateStatus.Installed;
                }
                if (result != UpdateStatus.Declined)
                {
                    RollbackSuperseded = false;
                    Report(Delayed ? "rollback-queued" : "rollback", targetVersion, operationId);
                }
                return result;
            }
            finally { Exit(); }
        }

        public async Task<bool> RollbackAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                token.ThrowIfCancellationRequested();
                safety?.EnsureDurable();
                if (safety?.NeedsOnline == true) return false;
                if (Delayed) throw new InvalidOperationException("Use QueueRollbackAsync and restart");
                if (Active == null) selection = ReadSelection(out _);
                if (selection.previous == null) return false;
                await Activate(selection.previous, selection.active, Commit.Required, token);
                Report("rollback", Active.Files.Version);
                return true;
            }
            finally { Exit(); }
        }

        // Explicit offline recovery from a host-supplied, read-only package tree.
        // No HTTP request, mutable cache substitution or ordinary unsigned entry.
        public Task<bool> InstallBootstrapAsync(string root, string signedGrant,
            CancellationToken token = default, UpdateOptions options = null) =>
            BootstrapAsync(root, signedGrant, false, token, options);

        public Task<bool> RepairFromBootstrapAsync(string root, string signedGrant,
            CancellationToken token = default, UpdateOptions options = null) =>
            BootstrapAsync(root, signedGrant, true, token, options);

        private async Task<bool> BootstrapAsync(string root, string signedGrant, bool repair,
            CancellationToken token, UpdateOptions options)
        {
            Enter();
            try
            {
                if (safety == null) throw new InvalidOperationException("Protected manager required");
                if (safety.NeedsOnline || Active != null) return false;
                var o = options ?? new UpdateOptions();
                UpdateClient.CheckOptions(o);
                if (o.AllowLegacyMd5 || string.IsNullOrEmpty(signedGrant) ||
                    System.Text.Encoding.UTF8.GetByteCount(signedGrant) > o.MetadataBytes)
                    throw new InvalidDataException("Invalid bootstrap settings or proof");
                token.ThrowIfCancellationRequested();
                ReleaseSet release;
                try { release = safety.Bootstrap(signedGrant); }
                catch (ReleaseSafety.ScopeMismatch) { return false; }
                if (o.Authorize != null) updatePolicy = o.Authorize;
                if (!store.Accepts(release) || !Authorized(release)) return false;
                if (await RestoreCore(token, bootstrap: true)) return false;
                if (repair)
                {
                    if (!CanRepairSelection) throw new InvalidOperationException("Selector repair is not applicable");
                    await Task.Run(store.BackupDamagedSelection, token);
                }
                var previous = repair ? null : await RetainedPointer(token);
                var next = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
                string dir = store.PathFor(next);
                using var session = new ReleaseDownload(store.Root, null, o, token);
                store.Begin(next);
                try
                {
                    var contents = await session.PrepareBootstrap(release, Path.GetFullPath(root), dir);
                    await Task.Run(() => store.Save(next, new ReleaseCatalog
                        { release = release, contents = contents, proof = signedGrant }), token);
                    await Activate(next, previous, Commit.Required, token);
                    if (repair) Report("selection-repaired", release.version);
                    Report("bootstrap", release.version);
                    return true;
                }
                finally
                {
                    if (selection.active != next && selection.queued != next && Directory.Exists(dir))
                        try { await Task.Run(() => Directory.Delete(dir, true)); }
                        catch (Exception error) { LastCleanupError = error; }
                }
            }
            finally { Exit(); }
        }

        public async Task<UpdateStatus> UpdateAsync(Uri endpoint, UpdateOptions options = null,
            CancellationToken token = default, Action<string, UpdateResult> groupReady = null)
        {
            Enter();
            string attempted = null;
            var previousPolicy = updatePolicy;
            try
            {
                var o = options ?? new UpdateOptions();
                UpdateClient.CheckOptions(o);
                if (o.AllowLegacyMd5) throw new ArgumentException("Release sets require SHA-256");
                // Keep a supplied policy for later offline rollbacks on this instance.
                if (o.Authorize != null) updatePolicy = o.Authorize;
                safety?.EnsureDurable();
                queuedReadDeferred = false;
                RollbackSuperseded = false;
                if (safety == null) await RestoreCore(token);
                else Standby();
                o.Progress?.Invoke("check", 0, 1);
                UpdateClient.CheckOrigin(endpoint);
                using var session = new ReleaseDownload(store.Root, endpoint, o, token);
                string json;
                ReleaseSet release;
                bool eligible = true;
                ReleaseSet stable = null;
                try
                {
                    json = await session.Descriptor();
                }
                catch (IOException) when (safety != null)
                {
                    await RestoreCore(token);
                    throw;
                }
                if (safety == null)
                    release = JsonUtility.FromJson<ReleaseSet>(json) ?? throw new InvalidDataException("Missing release");
                else
                {
                    try { release = safety.Accept(json, out eligible, out stable, o.RestoreOnStaleGrant); }
                    catch (ReleaseSafety.ScopeMismatch)
                    {
                        updatePolicy = previousPolicy;
                        Report("incompatible", null, "host-contract");
                        return UpdateStatus.Incompatible;
                    }
                    catch (Exception e) when (ReleaseSetStore.IsStorageError(e))
                    {
                        // A learned withdrawal could not be made durable. Do not run the old VM.
                        var stale = Active;
                        Active = null;
                        Close(stale?.Runtime);
                        PersistenceError = e;
                        throw;
                    }
                    // Only a verified, strictly older edge response permits this fallback.
                    // Never accept its content or lower the durable sequence floor.
                    if (release == null)
                    {
                        Report("stale", null, "older-sequence");
                        await RestoreCore(token);
                        throw new InvalidDataException("Stale release sequence");
                    }
                    // Apply withdrawals before touching any cached VM, even out of cohort.
                    if (Active != null && safety.Blocked(Active.Files.Version))
                    {
                        var revoked = Active;
                        Active = null;
                        Close(revoked.Runtime);
                    }
                    await RestoreCore(token, eligible ? release : null, json, stable, release);
                    if (rollbackDeferred != null) return UpdateStatus.RollbackUnavailable;
                    if (queuedReadDeferred && Active != null) return UpdateStatus.Declined;
                    if (HasQueuedRelease && !IsMemoryOnly && !eligible) SupersedeQueue(token);
                    if (eligible) Standby();
                    if (!eligible || (safety.Blocked(release.version) && stable != null && Active == null))
                    {
                        Report("held", release.version, eligible ? "quarantined" : "rollout");
                        if (Active != null)
                        {
                            // Holding a cohort must not strand it on an expired proof. No VM
                            // change, pointer promotion or implicit group upgrade on this path.
                            if (stable?.version == Active.Files.Version)
                            {
                                var held = await Task.Run(() => Verify(selection.active, token), token);
                                if (JsonUtility.ToJson(held.release) == JsonUtility.ToJson(stable) && Authorized(stable))
                                    await Renew(held, json, token);
                            }
                            return UpdateStatus.Declined;
                        }
                        if (stable == null) return UpdateStatus.Declined;
                        release = stable;
                        Report("stable", release.version, "no-local-runtime");
                    }
                    // Only reached after a valid, durable online decision. An invalid signature,
                    // stale grant or failed journal write can never signal safe fallback.
                    if (Active == null && safety.Blocked(release.version))
                    {
                        Report("unavailable", release.version, "blocked");
                        return UpdateStatus.NoUsableRelease;
                    }
                    safety.Check(release.version);
                }
                attempted = release.version;
                Report("checked", release.version);
                if (!store.Accepts(release) || !Compatible(release)) return UpdateStatus.Incompatible;
                if (!Authorized(release)) throw new InvalidDataException("Untrusted group");

                if (HasQueuedRelease && !IsMemoryOnly && Active != null)
                {
                    var saved = inspectedQueue ?? await ReadQueue(token);
                    if (queuedReadDeferred) return UpdateStatus.Declined;
                    if (saved?.release.version == release.version)
                    {
                        CheckIdentity(saved.release, release);
                        try
                        {
                            var ready = await VerifyQueue(safety == null ? null : json, token, saved);
                            if (!Authorized(ready.release)) return UpdateStatus.Declined;
                            var rollback = selection.queued.id != selection.previous?.id
                                ? await EnsureRollback(selection.active, release.version, token, poll: true) : null;
                            if (!FinalDecision(ready, rollback)) return UpdateStatus.Declined;
                            token.ThrowIfCancellationRequested();
                            Report("queue-reused", release.version);
                            return binding.Mode == ActivationMode.NextLaunch ? UpdateStatus.NextLaunch : UpdateStatus.RestartRequired;
                        }
                        catch (RollbackUnavailableException error)
                        {
                            DeferRollback(error);
                            return UpdateStatus.RollbackUnavailable;
                        }
                        catch (InvalidDataException error)
                        {
                            RecoveryError = error;
                            SaveQueue(null, token);
                            Report("candidate-rejected", release.version, "invalid-queued-content");
                            // Fall through to the normal preparation path, once.
                        }
                        catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
                        {
                            token.ThrowIfCancellationRequested();
                            RecoveryError = error;
                            Report("queue-deferred", release.version, "storage");
                            return UpdateStatus.Declined;
                        }
                    }
                    if (HasQueuedRelease) SupersedeQueue(token);
                }
                ReleaseCatalog baseline = null;
                var previous = Active == null ? await RetainedPointer(token) : selection.active;
                if (Active != null)
                {
                    if (safety != null && !safety.Healthy(Active.Files.Version)) previous = selection.previous;
                    ReleaseCatalog local = null;
                    try { local = await Task.Run(() => Verify(selection.active, token), token); }
                    catch (Exception e) when (e is InvalidDataException || e is IOException)
                    {
                        // A transient second read is not evidence of corrupt content. Keep the
                        // healthy pointer even if the VM was already running before the update.
                        if (safety == null || e is InvalidDataException) previous = selection.previous;
                        else Report("rollback-retained", Active.Files.Version, "temporary-read");
                    }
                    baseline = local;
                    bool sameVersion = local != null && Active.Files.Version == release.version;
                    if (sameVersion && !release.groups.All(g => local.release.groups.Any(old => old.group == g.group &&
                        old.version == g.version && old.manifestSha256 == g.manifestSha256)))
                        throw new InvalidDataException("A published release ID cannot be reused");
                    bool identical = sameVersion && JsonUtility.ToJson(local.release) == JsonUtility.ToJson(release);
                    if (sameVersion && (safety == null || identical))
                    {
                        // A verified offline fallback is not necessarily the durable choice.
                        // Reuse its VM, but require a real commit before acknowledging the server.
                        if (IsMemoryOnly)
                        {
                            try { await CommitAsync(Active, selection, Commit.Required, token); }
                            catch (Exception error) when (ReleaseSetStore.IsStorageError(error))
                            {
                                PersistenceError = error;
                                throw;
                            }
                        }
                        if (safety != null) await Renew(local, json, token);
                        if (HasQueuedRelease) SaveQueue(null, token);
                        Report("current", release.version);
                        return UpdateStatus.Current;
                    }
                }

                if (safety != null && Active?.Files.Version == release.version) previous = selection.previous;
                var next = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
                string dir = store.PathFor(next);
                store.Begin(next);
                try
                {
                    if (o.ReviewPlan != null)
                    {
                        session.Baseline = baseline;
                        // Unconfirmed or memory-only choices must not authorize early pruning.
                        if (Active != null && !IsMemoryOnly && PersistenceError == null &&
                            (safety == null || safety.Healthy(Active.Files.Version)))
                        {
                            session.Storage = store;
                            session.Selection = selection;
                        }
                    }
                    var contents = await session.Prepare(release.groups, dir,
                        g => Active?.Files.DirectoryFor(g) ?? (o.SeedDirectory == null ? null : Path.Combine(o.SeedDirectory, g)),
                        g => Active?.Files.GroupVersion(g), null, groupReady);
                    if (contents == null) return UpdateStatus.Declined;
                    if (safety == null) foreach (var item in contents) item.manifest = null;
                    await Task.Run(() => store.Save(next, new ReleaseCatalog { release = release, contents = contents, proof = safety == null ? null : json }), token);
                    bool promised = stable != null && Active?.Files.Version == stable.version &&
                        release.version != stable.version;
                    bool guard = safety?.RequireRollback == true || promised;
                    if (guard && !Delayed)
                        await EnsureRollback(previous, release.version, token);
                    if (Delayed && Active != null) return await Queue(next, token);
                    o.Progress?.Invoke("activate", contents.Length, contents.Length);
                    await Activate(next, previous, Commit.Required, token, guard);
                    Report("installed", release.version);
                    return UpdateStatus.Installed;
                }
                finally
                {
                    Emit(new ReleaseEvent("transfer", release.version, null, session.PayloadBytes,
                        session.Retries, session.ElapsedMilliseconds, session.MirrorSwitches));
                    if (selection.active != next && selection.queued != next && Directory.Exists(dir))
                        try { await Task.Run(() => Directory.Delete(dir, true)); } catch (Exception error) { LastCleanupError = error; }
                    await session.Trim();
                    if (session.CleanupError != null) LastCleanupError = session.CleanupError;
                }
            }
            catch (Exception error)
            {
                Report("failed", attempted, error.GetType().Name);
                throw;
            }
            finally { Exit(); }
        }

        private async Task Renew(ReleaseCatalog local, string json, CancellationToken token)
        {
            if (local.proof == json) return;
            local.proof = json;
            safety.VerifySaved(local);
            await SaveProof(selection.active, json, token);
            Report("renewed", local.release.version);
        }

        private Task SaveProof(ReleasePointer pointer, string json, CancellationToken token)
        {
            string sidecar = Path.Combine(store.PathFor(pointer), ".grant");
            return Task.Run(() =>
            {
                try { if (File.ReadAllText(sidecar) == json) return; }
                catch (FileNotFoundException) { }
                ReleaseSetStore.Replace(sidecar, json, token);
            }, token);
        }

        // Resolve persisted health independently of whether a VM could be opened this time.
        // Unknown storage failures abort replacement instead of pruning the only rescue copy.
        private async Task<ReleasePointer> RetainedPointer(CancellationToken token)
        {
            if (safety == null) return null;
            if (selection.active == null && RecoveryError != null)
                throw new IOException("Cannot establish rollback selection", RecoveryError);
            foreach (var pointer in new[] { selection.active, selection.previous })
            {
                if (pointer == null || rejectedPointers.Contains(pointer.id)) continue;
                try
                {
                    var data = await Task.Run(() => store.ReadCatalog(pointer), token);
                    if (safety.Healthy(data.release.version))
                    {
                        Report("rollback-retained", data.release.version, "persisted-health");
                        return pointer;
                    }
                }
                catch (Exception error) when (error is InvalidDataException || error is FileNotFoundException ||
                    error is DirectoryNotFoundException) { }
            }
            return null;
        }

        private string SavedProof(ReleasePointer pointer, ReleaseCatalog catalog)
        {
            try { return File.ReadAllText(Path.Combine(store.PathFor(pointer), ".grant")); }
            catch (FileNotFoundException) { return catalog.proof; }
        }

        private ReleaseCatalog Verify(ReleasePointer pointer, CancellationToken token, string renewal = null,
            ReleaseSetStore.PollCache poll = null, ReleaseCatalog inspected = null)
        {
            var catalog = store.Verify(pointer, token, poll, inspected);
            if (safety != null)
            {
                catalog.proof = renewal ?? SavedProof(pointer, catalog);
                safety.VerifySaved(catalog, poll != null && poll.VerifiedManifestCatalog == pointer.digest);
                for (int i = 0; i < catalog.contents.Length; i++)
                {
                    string dir = Path.Combine(store.PathFor(pointer), catalog.release.groups[i].group);
                    var files = catalog.contents[i].files;
                    if (Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() != files.Length)
                        throw new InvalidDataException("Unlisted files in protected installation");
                }
                if (poll != null) poll.VerifiedManifestCatalog = pointer.digest;
            }
            else if (!string.IsNullOrEmpty(catalog.proof)) throw new InvalidDataException("Missing release protection");
            return catalog;
        }

        private async Task Activate(ReleasePointer next, ReleasePointer previous, Commit commit, CancellationToken token,
            bool guard = false, string command = null)
        {
            token.ThrowIfCancellationRequested();
            if (binding?.RequiresRestart == true)
                throw new InvalidOperationException("Restart before preparing another release");
            var verification = System.Diagnostics.Stopwatch.StartNew();
            var catalog = await Task.Run(() => Verify(next, token), token);
            var initialMs = verification.ElapsedMilliseconds;
            if (safety != null && !string.IsNullOrEmpty(safety.RejectedVersion) && next == selection.previous &&
                !safety.Healthy(catalog.release.version) && Active == null)
                throw new InvalidDataException("Recovery requires a confirmed rollback");
            bool forward = guard && selection.queued?.id == next.id;
            if (forward && safety != null && !catalog.currentOffer)
                throw new InvalidDataException("Promotion requires a current offer");
            if (!Authorized(catalog.release)) throw new UnauthorizedAccessException("Untrusted saved group");
            var view = new ReleaseView(store.PathFor(next), catalog.release);
            binding?.Preflight(view);
            var undo = safety?.Begin(view.Version);
            T runtime = null;
            try
            {
                runtime = await prepare(view, token) ?? throw new InvalidDataException("Missing release runtime");
                if (ReferenceEquals(runtime, Active?.Runtime)) throw new InvalidOperationException("Expected an isolated runtime");
                var candidate = new ActiveRelease<T>(view, runtime) { StartupAttemptId = safety?.PendingId };
                var pointers = new ReleaseSelection { active = next, previous = previous, rollbackCommands = Commands(command) };
                if ((next == selection.active || queuedReadDeferred) && selection.queued != null &&
                    next.id != selection.queued.id)
                {
                    pointers.queued = selection.queued;
                    pointers.queuedBy = selection.queuedBy;
                }
                safety?.PauseForVerification(view.Version);
                verification.Restart();
                await CommitAsync(candidate, pointers, commit, token, guard, forward, command != null);
                if (safety != null) handoff = candidate;
                Emit(new ReleaseEvent("activation-check", view.Version, null) {
                    Role = forward ? "queued" : "selected", VerificationMilliseconds = initialMs,
                    CommitMilliseconds = verification.ElapsedMilliseconds,
                    HashedFiles = catalog.contents.Sum(item => item.files.Length)
                });
            }
            catch (Exception error)
            {
                if (!ReferenceEquals(runtime, Active?.Runtime)) Close(runtime);
                if (runtime != null) { undo?.Invoke(false); throw; }
                var kind = Classify(error, token);
                // Reflection and other unclassified entry failures must not re-enter a bad DLL forever.
                // Explicit cancellation, transient IO and external-service failures remain uncharged.
                if (kind == ReleaseFailureKind.Unknown && Delayed)
                    kind = ReleaseFailureKind.RuntimeInitialization;
                bool rejected = kind == ReleaseFailureKind.InvalidContent || kind == ReleaseFailureKind.RuntimeInitialization;
                undo?.Invoke(rejected);
                Report("factory-failed", view.Version, kind.ToString());
                if (rejected && !(error is InvalidDataException))
                    throw new InvalidDataException("Rejected release runtime: " + view.Version, error);
                throw;
            }
            Report("activated", view.Version, IsMemoryOnly ? "memory-only" : null);
        }

        private async Task CommitAsync(ActiveRelease<T> candidate, ReleaseSelection pointers,
            Commit commit, CancellationToken token, bool guard = false, bool forward = false, bool targeted = false)
        {
            var old = Active;
            token.ThrowIfCancellationRequested();
            // Flush the selector out of band. Only the final rename and runtime swap
            // are synchronous on Unity's thread, with no yield after reauthorization.
            bool memoryOnly = commit == Commit.MemoryOnly;
            string temp = null;
            try
            {
                if (commit == Commit.Required || commit == Commit.Repair)
                {
                    try { temp = await Task.Run(() => store.PrepareSelection(pointers), token); }
                    catch (Exception error) when (commit == Commit.Repair && ReleaseSetStore.IsStorageError(error))
                    {
                        PersistenceError = error;
                        memoryOnly = true;
                    }
                }
                var verified = await Task.Run(() => Verify(pointers.active, token), token);
                if (forward && safety != null && !verified.currentOffer)
                    throw new InvalidDataException("Promotion decision changed");
                var baseline = guard ? await EnsureRollback(pointers.previous, candidate.Files.Version, token, final: true) : null;
                token.ThrowIfCancellationRequested();
                // The last host decision follows every await and baseline Preflight.
                if (!FinalDecision(verified, baseline)) throw new UnauthorizedAccessException("Release authorization revoked");
                if (targeted) CheckWindow(verified);
                token.ThrowIfCancellationRequested();
                if (temp != null)
                {
                    try { store.Select(temp); temp = null; }
                    catch (Exception error) when (commit == Commit.Repair && ReleaseSetStore.IsStorageError(error))
                    {
                        PersistenceError = error;
                        memoryOnly = true;
                    }
                }
            }
            finally
            {
                if (temp != null)
                    try { File.Delete(temp); } catch (Exception e) { LastCleanupError = e; }
            }
            IsMemoryOnly = memoryOnly;
            inspectedQueue = null;
            pollCache = rollbackCache = null;
            selection = pointers;
            CanRepairSelection = false;
            Active = candidate;
            if (!ReferenceEquals(candidate, old)) Close(old?.Runtime);
            Report("selection-applied", candidate.Files.Version, memoryOnly ? "memory-only" : null);
            if (!IsMemoryOnly)
            {
                try { PersistenceError = await Task.Run(() => store.Mirror(selection)); }
                catch (Exception e) { PersistenceError = e; }
            }
            Report("mirror-checked", candidate.Files.Version, PersistenceError?.GetType().Name);
            if (!IsMemoryOnly && PersistenceError == null)
            {
                // Protected roots prune only on explicit maintenance or an approved space plan.
                bool defer = safety != null;
                try
                {
                    await Task.Run(() =>
                    {
                        if (defer) store.MarkCommitted(selection);
                        else store.Prune(selection);
                    });
                }
                catch (Exception e) { LastCleanupError = e; }
            }
        }

        private void Close(T runtime)
        {
            try { runtime?.Dispose(); }
            catch (Exception error) { LastCleanupError = error; }
        }

        public void Dispose()
        {
            if (disposed) return;
            if (busy) throw new InvalidOperationException("Cancel and await the release operation before disposing");
            disposed = true;
            var old = Active;
            Active = null;
            Close(old?.Runtime);
            lease.Dispose();
        }
    }
}
