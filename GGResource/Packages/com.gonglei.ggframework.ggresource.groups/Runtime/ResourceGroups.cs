using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GGFramework.GGResource.Groups
{
    /// <summary>All operations and backend callbacks run on the Unity main thread.</summary>
    public class ResourceGroups<TTag, TRequest, TEntry> : IDisposable
        where TRequest : GroupResourceRequest<TTag>
        where TEntry : GroupResource
    {
        private sealed class GroupState
        {
            public readonly List<TRequest> Requests = new();
            public Batch Batch;
        }

        private sealed class Batch
        {
            public List<(TRequest Request, bool High)> Pending;
            public int Completed, Total, HighRemaining;
            public bool Pumping, Finished;
            public TRequest Active;
            public Exception FirstError, HighError;
            public Action<Exception> High, Done;
            public Action<TRequest, string, Object> AssetLoaded;
        }

        private sealed class Waiter : IDisposable
        {
            public bool Retain;
            public Action<TEntry> Callback;
            public Action Release;

            public void Dispose()
            {
                Callback = null;
                var release = Release;
                Release = null;
                release?.Invoke();
            }
        }

        private readonly ReadGroupResource read;
        private readonly Func<string, string, Object, TEntry> createEntry;
        private readonly bool ownsLoadedAssets;
        private readonly Dictionary<string, GroupState> groups = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Group, TTag Tag), Dictionary<string, TEntry>> tables = new();
        private readonly HashSet<(string Group, TTag Tag, string Bundle)> completeBundles = new();
        private readonly Dictionary<(string Group, TTag Tag, string Name), List<Waiter>> listeners = new();
        // Legacy name-only releases have no identity. Match them to Retain calls in FIFO order.
        private readonly Dictionary<(string Group, TTag Tag, string Name), Queue<TEntry>> nameHolds = new();
        private readonly Dictionary<TEntry, string> retiredEntries = new();
        private readonly HashSet<Object> deferredOwned = new();
        private bool disposed;

        public ResourceGroups(ReadGroupResource read, Func<string, string, Object, TEntry> createEntry,
            bool ownsLoadedAssets = false)
        {
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.createEntry = createEntry ?? throw new ArgumentNullException(nameof(createEntry));
            this.ownsLoadedAssets = ownsLoadedAssets;
        }

        public (int Completed, int Total, bool HighComplete, bool Complete) Progress(string group)
        {
            return groups.TryGetValue(group, out var state) && state.Batch is Batch batch
                ? (batch.Completed, batch.Total, batch.HighRemaining == 0, batch.Finished)
                : default;
        }

        public void Add(string group, TRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            State(group).Requests.Add(request);
        }

        public void Start(string group, Action<Exception> high, Action<Exception> done,
            Action<TRequest, string, Object> assetLoaded = null, bool replaceBatch = false)
        {
            var state = State(group);
            if (!replaceBatch && state.Batch != null && !state.Batch.Finished)
                throw new InvalidOperationException("A batch is already running in this group.");

            var pending = state.Requests.Where(request => request.priority >= 0)
                .OrderBy(request => request.priority).Select(request => (request, request.priority == 0)).ToList();
            var batch = new Batch
            {
                Pending = pending, Total = pending.Count, HighRemaining = pending.Count(item => item.Item2),
                High = high, Done = done, AssetLoaded = assetLoaded
            };
            StopActiveRead(state.Batch);
            state.Batch = batch;
            if (batch.HighRemaining == 0) Notify(batch.High, null);
            Pump(group, state, batch);
        }

        public void Prioritize(string group, string bundle)
        {
            if (!groups.TryGetValue(group, out var state) || state.Batch == null) return;
            var pending = state.Batch.Pending;
            int index = pending.FindIndex(item => item.Request.path == bundle);
            if (index <= 0) return;
            var request = pending[index];
            pending.RemoveAt(index);
            pending.Insert(0, request);
        }

        public void Reset(string group)
        {
            if (groups.Remove(group, out var state)) StopActiveRead(state.Batch);
        }

        // The backend may still finish. Only this batch may change its request's loading flag.
        private static void StopActiveRead(Batch batch)
        {
            if (batch?.Active == null) return;
            batch.Active.loading = false;
            batch.Active = null;
        }

        public void Resume(string group)
        {
            if (groups.TryGetValue(group, out var state) && state.Batch != null)
                Pump(group, state, state.Batch);
        }

        private GroupState State(string group)
        {
            if (disposed) throw new ObjectDisposedException(nameof(ResourceGroups<TTag, TRequest, TEntry>));
            if (!groups.TryGetValue(group, out var state)) groups.Add(group, state = new GroupState());
            return state;
        }

        private bool Current(string group, GroupState state, Batch batch) =>
            groups.TryGetValue(group, out var current) && ReferenceEquals(current, state) &&
            ReferenceEquals(current.Batch, batch) && !batch.Finished;

        private void Pump(string group, GroupState state, Batch batch)
        {
            if (batch.Pumping) return;
            batch.Pumping = true;
            try
            {
                while (Current(group, state, batch) && batch.Active == null)
                {
                    if (batch.Pending.Count == 0)
                    {
                        batch.Finished = true;
                        var done = batch.Done;
                        batch.Done = batch.High = null;
                        batch.AssetLoaded = null;
                        Notify(done, batch.FirstError);
                        return;
                    }

                    var (request, high) = batch.Pending[0];
                    batch.Pending.RemoveAt(0);
                    batch.Active = request;
                    Read(group, request, () => Current(group, state, batch), batch.AssetLoaded, error =>
                    {
                        if (!Current(group, state, batch)) return;
                        batch.FirstError ??= error;
                        batch.Completed++;
                        if (high)
                        {
                            batch.HighError ??= error;
                            if (--batch.HighRemaining == 0) Notify(batch.High, batch.HighError);
                        }
                        batch.Active = null;
                        Pump(group, state, batch);
                    });
                }
            }
            finally { batch.Pumping = false; }
        }

        private void Read(string group, TRequest request, Func<bool> current,
            Action<TRequest, string, Object> loaded, Action<Exception> done)
        {
            string bundle = request.path;
            string selector = request.name;
            var tag = request.tag;
            var key = (group, tag, bundle);
            var table = GetOrCreateTable(group, tag);
            if (selector == null ? completeBundles.Contains(key) :
                table.TryGetValue(selector, out var cached) && cached != null &&
                cached.bundleName == bundle && cached.assetObject != null)
            {
                done(null);
                return;
            }

            bool finished = false;
            var wholeBundle = selector == null ? new List<TEntry>() : null;
            request.loading = true;
            void Complete(Exception error)
            {
                if (finished) return;
                finished = true;
                if (!current()) return;
                request.loading = false;
                if (error == null && wholeBundle != null && wholeBundle.Count > 0 &&
                    wholeBundle.All(entry => table.TryGetValue(entry.assetName, out var value) &&
                        ReferenceEquals(entry, value) && entry.assetObject != null))
                    completeBundles.Add(key);
                done(error);
            }

            try
            {
                read(bundle, selector, asset =>
                {
                    if (asset == null) return;
                    if (finished || !current())
                    {
                        // A runtime copy can arrive after reset, teardown or even completion.
                        if (ownsLoadedAssets) ReleaseAsset(asset, true);
                        return;
                    }
                    string name = Path.GetFileNameWithoutExtension(asset.name);
                    if (!table.TryGetValue(name, out var entry) || entry?.bundleName != bundle || entry.assetObject != asset)
                        entry = Put(group, tag, createEntry(bundle, name, asset), ownsLoadedAssets);
                    wholeBundle?.Add(entry);
                    if (!current()) return;
                    request.prefab = asset;
                    try { loaded?.Invoke(request, name, asset); }
                    catch (Exception error) { Debug.LogException(error); }
                }, Complete);
            }
            catch (Exception error) { Complete(error); }
        }

        /// <summary>Compatibility snapshot. Changes to the copy never mutate this group.</summary>
        [Obsolete("Use FindAsset or AcquireAsset to consume resources and Put to register them.")]
        public Dictionary<string, TEntry> GetTable(string group, TTag tag) =>
            tables.TryGetValue((group, tag), out var table)
                ? new Dictionary<string, TEntry>(table, StringComparer.Ordinal)
                : new Dictionary<string, TEntry>(StringComparer.Ordinal);

        private Dictionary<string, TEntry> GetOrCreateTable(string group, TTag tag)
        {
            var key = (group, tag);
            if (!tables.TryGetValue(key, out var table)) tables.Add(key, table = new(StringComparer.Ordinal));
            return table;
        }

        /// <summary>Count registered entries without creating or exposing a table.</summary>
        public int EntryCount(string group, TTag tag) =>
            tables.TryGetValue((group, tag), out var table) ? table.Count : 0;

        /// <summary>Borrow the next matching asset once. Disposal only cancels a pending callback.</summary>
        public IDisposable ListenAsset(string group, TTag tag, string name, Action<Object> callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            return Observe(group, tag, name, entry => callback(entry.assetObject));
        }

        /// <summary>Read-only diagnostics for this instance, even after replacement.</summary>
        public IResourceInfo Inspect(string group, TTag tag, string name) => Lookup(group, tag, name);

        /// <summary>For producers. Consumers should borrow or acquire by name.</summary>
        public IResourceInfo RegisterAsset(string group, TTag tag, string bundle, string name,
            Object asset, bool ownsAsset = true) => Put(group, tag, createEntry(bundle, name, asset), ownsAsset);

        [Obsolete("Use FindAsset or Inspect. Entry access is for legacy integrations only.")]
        public TEntry Find(string group, TTag tag, string name) => Lookup(group, tag, name);

        private TEntry Lookup(string group, TTag tag, string name) =>
            tables.TryGetValue((group, tag), out var table) && table.TryGetValue(name, out var entry) ? entry : null;

        /// <summary>Looks up an asset without retaining it or exposing the resource entry.</summary>
        public Object FindAsset(string group, TTag tag, string name) => Lookup(group, tag, name)?.assetObject;

        /// <summary>Subscribes once without starting a read. Cache hits invoke callback inline.
        /// Dispose cancels this wait or releases its exact entry. Clear invalidates every hold in the group.</summary>
        public IDisposable AcquireAsset(string group, TTag tag, string name, Action<Object> callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            return Observe(group, tag, name, entry => callback(entry.assetObject), retain: true);
        }

        [Obsolete("Use FindAsset for a known asset or EntryCount for group diagnostics.")]
        public TEntry[] FindBundle<T>(string group, TTag tag, string bundle)
        {
            if (!tables.TryGetValue((group, tag), out var table)) return null;
            var result = table.Values
                .Where(entry => entry != null && entry.bundleName == bundle && entry.assetObject != null && entry.assetObject is T)
                .ToArray();
            return result.Length == 0 ? null : result;
        }

        public TEntry Put(string group, TTag tag, TEntry entry, bool ownsAsset = true)
        {
            if (disposed) throw new ObjectDisposedException(nameof(ResourceGroups<TTag, TRequest, TEntry>));
            if (entry == null) return null;
            var table = GetOrCreateTable(group, tag);
            table.TryGetValue(entry.assetName, out var previous);
            if (ReferenceEquals(previous, entry)) return entry;
            if (entry.Retired || entry.Released || tables.Values.Any(other => other.Values.Contains(entry)))
                entry = createEntry(entry.bundleName, entry.assetName, entry.assetObject);
            entry.Owned = ownsAsset;
            table[entry.assetName] = entry;
            if (previous != null)
            {
                completeBundles.Remove((group, tag, previous.bundleName));
                previous.Retired = true;
                if (previous.refCount > 0) retiredEntries.Add(previous, group);
                else ReleaseEntry(previous);
            }
            Publish(group, tag, entry.assetName, entry);
            return entry;
        }

        [Obsolete("Use ListenAsset to borrow or AcquireAsset to retain.")]
        public IDisposable Listen(string group, TTag tag, string name, Action<TEntry> callback, bool retain = false) =>
            Observe(group, tag, name, callback, retain);

        private IDisposable Observe(string group, TTag tag, string name, Action<TEntry> callback, bool retain = false)
        {
            if (disposed) throw new ObjectDisposedException(nameof(ResourceGroups<TTag, TRequest, TEntry>));
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            var key = (group, tag, name);
            var waiter = new Waiter { Callback = callback, Retain = retain };
            var entry = Lookup(group, tag, name);
            if (entry?.assetObject != null)
            {
                Bind(group, tag, name, entry, waiter);
                waiter.Callback = null;
                try { callback(entry); }
                catch { waiter.Dispose(); throw; }
            }
            else
            {
                if (!listeners.TryGetValue(key, out var pending)) listeners.Add(key, pending = new());
                pending.Add(waiter);
                waiter.Release = () =>
                {
                    pending.Remove(waiter);
                    if (pending.Count == 0) listeners.Remove(key);
                };
            }
            return waiter;
        }

        public void Publish(string group, TTag tag, string name, TEntry entry)
        {
            if (entry?.assetObject == null || !listeners.Remove((group, tag, name), out var pending)) return;
            foreach (var waiter in pending) Bind(group, tag, name, entry, waiter);
            foreach (var waiter in pending)
            {
                var callback = waiter.Callback;
                waiter.Callback = null;
                if (entry.Released) { waiter.Dispose(); continue; }
                try { callback?.Invoke(entry); }
                catch (Exception error) { waiter.Dispose(); Debug.LogException(error); }
            }
        }

        private void Bind(string group, TTag tag, string name, TEntry entry, Waiter waiter)
        {
            waiter.Release = null;
            if (!waiter.Retain) return;
            entry.HandleCount++;
            entry.refCount++;
            waiter.Release = () =>
            {
                if (entry.Released) return; // Clear already invalidated this hold.
                entry.HandleCount--;
                entry.refCount--;
                if (entry.refCount == 0) Release(group, tag, name, entry);
            };
        }

        public void Retain(string group, TTag tag, string name)
        {
            var entry = Lookup(group, tag, name);
            if (entry == null) return;
            var key = (group, tag, name);
            if (!nameHolds.TryGetValue(key, out var held)) nameHolds[key] = held = new Queue<TEntry>();
            held.Enqueue(entry);
            entry.refCount++;
        }

        public void Release(string group, TTag tag, string name)
        {
            var key = (group, tag, name);
            TEntry entry;
            if (nameHolds.TryGetValue(key, out var held))
            {
                entry = held.Dequeue();
                if (held.Count == 0) nameHolds.Remove(key);
            }
            else
            {
                // Preserve eviction of an unheld cache entry for legacy DestroyObject callers.
                entry = Lookup(group, tag, name);
            }
            if (entry == null || entry.Released) return;
            if (entry.refCount > entry.HandleCount) entry.refCount--;
            if (entry.refCount == 0) Release(group, tag, name, entry);
        }

        private void Release(string group, TTag tag, string name, TEntry entry)
        {
            if (entry.Released) return;
            if (tables.TryGetValue((group, tag), out var table) &&
                table.TryGetValue(name, out var current) && ReferenceEquals(entry, current))
            {
                table.Remove(name);
                completeBundles.Remove((group, tag, entry.bundleName));
            }
            ReleaseEntry(entry);
        }

        private void ReleaseEntry(TEntry entry)
        {
            if (entry.Released) return;
            entry.Released = true;
            retiredEntries.Remove(entry);
            entry.refCount = entry.HandleCount = 0;
            ReleaseAsset(entry.assetObject, entry.Owned);
        }

        private void ReleaseAsset(Object asset, bool owned)
        {
            if (ReferenceEquals(asset, null)) return;
            if (owned) deferredOwned.Add(asset);
            if (!deferredOwned.Contains(asset)) return;
            if (retiredEntries.Keys.Any(other => other.assetObject == asset) ||
                tables.Values.Any(table => table.Values.Any(other =>
                    other != null && !other.Released && other.assetObject == asset))) return;
            deferredOwned.Remove(asset);
            DestroyOwned(asset);
        }

        private static void DestroyOwned(Object asset)
        {
            if (asset == null) return;
#if UNITY_EDITOR
            if (UnityEditor.AssetDatabase.Contains(asset)) return;
#endif
            if (Application.isPlaying) Object.Destroy(asset);
            else Object.DestroyImmediate(asset);
        }

        private static void Notify(Action<Exception> callback, Exception result)
        {
            try { callback?.Invoke(result); }
            catch (Exception error) { Debug.LogException(error); }
        }

        public void Clear(string group)
        {
            if (group == null) return;
            Reset(group);
            foreach (var key in nameHolds.Keys.Where(key => key.Group == group).ToArray())
                nameHolds.Remove(key);
            completeBundles.RemoveWhere(key => key.Group == group);
            foreach (var key in listeners.Keys.Where(key => key.Group == group).ToArray())
            {
                var pending = listeners[key];
                listeners.Remove(key);
                foreach (var waiter in pending) { waiter.Release = null; waiter.Dispose(); }
            }

            var released = retiredEntries.Where(entry => entry.Value == group).Select(entry => entry.Key).ToList();
            foreach (var pair in tables)
            {
                if (pair.Key.Group != group) continue;
                released.AddRange(pair.Value.Values);
                pair.Value.Clear();
            }
            foreach (var entry in released)
                if (entry != null) ReleaseEntry(entry);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (var group in groups.Keys.Concat(tables.Keys.Select(key => key.Group))
                .Concat(listeners.Keys.Select(key => key.Group)).Concat(retiredEntries.Values).Distinct().ToArray())
                Clear(group);
            tables.Clear();
        }
    }
}
