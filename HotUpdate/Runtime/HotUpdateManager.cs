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
        private ReleaseSelection selection;
        private bool busy, disposed;
        public ActiveRelease<T> Active { get; private set; }
        public Exception LastCleanupError { get; private set; }
        public Exception RecoveryError { get; private set; }

        public HotUpdateManager(string root, string clientVersion, string[] groups,
            Func<ReleaseView, CancellationToken, Task<T>> prepare)
        {
            this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
            store = new ReleaseSetStore(root, clientVersion, groups);
            lease = store.Acquire();
            try { selection = store.Read(); }
            catch { lease.Dispose(); throw; }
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

        private async Task<bool> RestoreCore(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Active != null) return true;
            if (selection.active == null) return false;
            try { await Activate(selection.active, selection.previous, false, token); }
            catch (Exception error) when (!(error is OperationCanceledException) && selection.previous != null)
            {
                token.ThrowIfCancellationRequested();
                RecoveryError = error;
                await Activate(selection.previous, null, true, token);
            }
            return true;
        }

        public async Task<bool> RollbackAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                token.ThrowIfCancellationRequested();
                if (selection.previous == null) return false;
                await Activate(selection.previous, selection.active, true, token);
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
                await RestoreCore(token);
                o.Progress?.Invoke("check", 0, 1);
                var json = await UpdateClient.ReadDescriptorAsync(endpoint, null, o, token);
                var release = JsonUtility.FromJson<ReleaseSet>(json) ?? throw new InvalidDataException("Missing release");
                if (!store.Accepts(release)) return UpdateStatus.Incompatible;
                foreach (var info in release.groups)
                    if (o.Authorize != null && !o.Authorize(info)) throw new InvalidDataException("Untrusted group");

                var previous = selection.active;
                if (Active != null)
                {
                    ReleaseCatalog local = null;
                    try { local = store.Verify(selection.active, token); }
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
                        return UpdateStatus.Current;
                    }
                }

                var next = new ReleasePointer { id = Guid.NewGuid().ToString("N") };
                string dir = store.PathFor(next);
                Directory.CreateDirectory(dir);
                try
                {
                    string scratch = Directory.CreateDirectory(Path.Combine(dir, ".transfer")).FullName;
                    var contents = new Installation[release.groups.Length];
                    for (int i = 0; i < contents.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var info = release.groups[i];
                        string source = Active?.Files.DirectoryFor(info.group);
                        if (source == null && o.SeedDirectory != null) source = Path.Combine(o.SeedDirectory, info.group);
                        var result = new UpdateResult { Status = UpdateStatus.Prepared };
                        contents[i] = await UpdateClient.PrepareAsync(endpoint, info, info.group, scratch,
                            Path.Combine(dir, info.group), source, result, o, token);
                        if (contents[i] == null) return UpdateStatus.Declined;
                        groupReady?.Invoke(info.group, result);
                    }
                    Directory.Delete(scratch);
                    store.Save(next, new ReleaseCatalog { release = release, contents = contents });
                    o.Progress?.Invoke("activate", contents.Length, contents.Length);
                    await Activate(next, previous, true, token);
                    return UpdateStatus.Installed;
                }
                finally
                {
                    if (selection.active != next && Directory.Exists(dir))
                        try { Directory.Delete(dir, true); } catch (Exception error) { LastCleanupError = error; }
                }
            }
            finally { busy = false; }
        }

        private async Task Activate(ReleasePointer next, ReleasePointer previous, bool persist, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var catalog = store.Verify(next, token);
            var view = new ReleaseView(store.PathFor(next), catalog.release);
            var runtime = await prepare(view, token) ?? throw new InvalidDataException("Missing release runtime");
            var old = Active;
            if (ReferenceEquals(runtime, old?.Runtime)) throw new InvalidOperationException("Expected an isolated runtime");
            try
            {
                var candidate = new ActiveRelease<T>(view, runtime);
                var pointers = new ReleaseSelection { active = next, previous = previous };
                token.ThrowIfCancellationRequested();
                // The factory may have yielded. Recheck content and cancellation before the commit.
                store.Verify(next, token);
                if (persist) store.Select(next, previous, token);
                selection = pointers;
                Active = candidate;
            }
            catch { Close(runtime); throw; }
            Close(old?.Runtime);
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
