using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace GGFramework.GGHotUpdate
{
    public sealed class ActiveRelease<T> where T : class, IDisposable
    {
        public ReleaseView Files { get; }
        public T Runtime { get; }
        internal ActiveRelease(ReleaseView files, T runtime) { Files = files; Runtime = runtime; }
    }

    // One owner per root. Call on the Unity thread. The factory prepares an isolated runtime
    // and must dispose its own partial work on failure. Never mutate live objects in the factory.
    public sealed class HotUpdateManager<T> : IDisposable where T : class, IDisposable
    {
        private readonly ReleaseSetStore store;
        private readonly Func<ReleaseView, CancellationToken, Task<T>> prepare;
        private readonly FileStream lease;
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

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare)
            : this(root, clientVersion, groups, prepare, null) { }

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare, Func<ReleaseInfo, bool> authorize)
        {
            this.authorize = authorize;
            this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
            store = new ReleaseSetStore(root, clientVersion, groups);
            lease = store.Acquire();
        }

        private void Enter()
        {
            if (disposed) throw new ObjectDisposedException(nameof(HotUpdateManager<T>));
            if (busy) throw new InvalidOperationException("A release operation is already in progress");
            busy = true;
        }

        public async Task<bool> RestoreAsync(CancellationToken token = default)
        {
            Enter();
            try { return await RestoreCore(token); }
            finally { busy = false; }
        }

        private ReleaseSelection ReadSelection(out Commit commit)
        {
            RecoveryError = null;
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
            catch (Exception e) when (ReleaseSetStore.IsRecoverable(e)) { RecoveryError ??= e; }
            return new ReleaseSelection();
        }

        private async Task<bool> RestoreCore(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Active != null) return true;
            selection = ReadSelection(out var commit);
            try { await Task.Run(() => store.RecoverPending(selection, token), token); }
            catch (Exception error) when (ReleaseSetStore.IsRecoverable(error)) { LastCleanupError = error; }
            if (selection.active == null) return false;
            try
            {
                await Activate(selection.active, selection.previous, commit, token);
                return true;
            }
            catch (Exception error) when (ReleaseSetStore.IsRecoverable(error))
            {
                token.ThrowIfCancellationRequested();
                RecoveryError = error;
                if (selection.previous == null) return false;
                // An IO failure or a policy refusal does not prove the content is damaged.
                // Leave the durable choice alone and allow retry after the failure clears.
                bool temporary = ReleaseSetStore.IsStorageError(error) || commit == Commit.MemoryOnly;
                try
                {
                    await Activate(selection.previous, temporary ? selection.active : null,
                        temporary ? Commit.MemoryOnly : Commit.Repair, token);
                    return true;
                }
                catch (Exception fallback) when (ReleaseSetStore.IsRecoverable(fallback))
                {
                    token.ThrowIfCancellationRequested();
                    RecoveryError = new AggregateException(error, fallback);
                    return false;
                }
            }
        }

        private bool Authorized(ReleaseSet release) => release.groups.All(info =>
            (authorize == null || authorize(info)) && (updatePolicy == null || updatePolicy(info)));

        public async Task<bool> RollbackAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                token.ThrowIfCancellationRequested();
                if (Active == null) selection = ReadSelection(out _);
                if (selection.previous == null) return false;
                await Activate(selection.previous, selection.active, Commit.Required, token);
                return true;
            }
            finally { busy = false; }
        }

        public async Task<UpdateStatus> UpdateAsync(Uri endpoint, UpdateOptions options = null,
            CancellationToken token = default, Action<string, UpdateResult> groupReady = null)
        {
            Enter();
            try
            {
                var o = options ?? new UpdateOptions();
                UpdateClient.CheckOptions(o);
                if (o.AllowLegacyMd5) throw new ArgumentException("Release sets require SHA-256");
                // Keep a supplied policy for later offline rollbacks on this instance.
                if (o.Authorize != null) updatePolicy = o.Authorize;
                await RestoreCore(token);
                o.Progress?.Invoke("check", 0, 1);
                UpdateClient.CheckOrigin(endpoint);
                using var session = new ReleaseDownload(store.Root, endpoint, o, token);
                var json = await session.Descriptor();
                var release = JsonUtility.FromJson<ReleaseSet>(json) ?? throw new InvalidDataException("Missing release");
                if (!store.Accepts(release)) return UpdateStatus.Incompatible;
                if (!Authorized(release)) throw new InvalidDataException("Untrusted group");

                var previous = Active == null ? null : selection.active;
                if (Active != null)
                {
                    ReleaseCatalog local = null;
                    try { local = await Task.Run(() => store.Verify(selection.active, token), token); }
                    catch (Exception e) when (e is InvalidDataException || e is IOException)
                    {
                        // A repair must not evict the last healthy rollback target.
                        previous = selection.previous;
                    }
                    if (local != null && Active.Files.Version == release.version)
                    {
                        if (!release.groups.All(g => local.release.groups.Any(old => old.group == g.group &&
                            old.version == g.version && old.manifestSha256 == g.manifestSha256)))
                            throw new InvalidDataException("A published release ID cannot be reused");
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
                        return UpdateStatus.Current;
                    }
                }

                var next = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
                string dir = store.PathFor(next);
                store.Begin(next);
                try
                {
                    var contents = await session.Prepare(release.groups, dir,
                        g => Active?.Files.DirectoryFor(g) ?? (o.SeedDirectory == null ? null : Path.Combine(o.SeedDirectory, g)),
                        g => Active?.Files.GroupVersion(g), null, groupReady);
                    if (contents == null) return UpdateStatus.Declined;
                    await Task.Run(() => store.Save(next, new ReleaseCatalog { release = release, contents = contents }), token);
                    o.Progress?.Invoke("activate", contents.Length, contents.Length);
                    await Activate(next, previous, Commit.Required, token);
                    return UpdateStatus.Installed;
                }
                finally
                {
                    if (selection.active != next && Directory.Exists(dir))
                        try { await Task.Run(() => Directory.Delete(dir, true)); } catch (Exception error) { LastCleanupError = error; }
                    await session.Trim();
                    if (session.CleanupError != null) LastCleanupError = session.CleanupError;
                }
            }
            finally { busy = false; }
        }

        private async Task Activate(ReleasePointer next, ReleasePointer previous, Commit commit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var catalog = await Task.Run(() => store.Verify(next, token), token);
            if (!Authorized(catalog.release)) throw new UnauthorizedAccessException("Untrusted saved group");
            var view = new ReleaseView(store.PathFor(next), catalog.release);
            var runtime = await prepare(view, token) ?? throw new InvalidDataException("Missing release runtime");
            var old = Active;
            if (ReferenceEquals(runtime, old?.Runtime)) throw new InvalidOperationException("Expected an isolated runtime");
            var candidate = new ActiveRelease<T>(view, runtime);
            try
            {
                await CommitAsync(candidate, new ReleaseSelection { active = next, previous = previous }, commit, token);
            }
            catch { Close(runtime); throw; }
        }

        private async Task CommitAsync(ActiveRelease<T> candidate, ReleaseSelection pointers,
            Commit commit, CancellationToken token)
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
                var verified = await Task.Run(() => store.Verify(pointers.active, token), token);
                if (!Authorized(verified.release)) throw new UnauthorizedAccessException("Release authorization revoked");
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
            selection = pointers;
            Active = candidate;
            if (!ReferenceEquals(candidate, old)) Close(old?.Runtime);
            if (!IsMemoryOnly)
            {
                try { PersistenceError = await Task.Run(() => store.Mirror(selection)); }
                catch (Exception e) { PersistenceError = e; }
            }
            if (commit == Commit.Required && PersistenceError == null)
            {
                try { await Task.Run(() => store.Prune(selection)); }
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
