using System;
using System.Collections.Generic;
using GGFramework.Core;
using GGFramework.GGResource.Groups;
using Object = UnityEngine.Object;

namespace GGFramework.GGResource.Loading
{
    /// <summary>Begin on the main thread. Complete once, transferring an owned asset or an error.
    /// The returned handle is disposed after completion or on cancellation.</summary>
    public delegate IDisposable BeginAssetRead<T>(string key, Action<T, long, Exception> complete) where T : Object;

    /// <summary>Single active group with a shared, budgeted idle cache. Main thread only.</summary>
    public sealed class GroupedAssetLoader<T, TTarget> : IDisposable where T : Object where TTarget : Object
    {
        sealed class PendingRead
        {
            public IDisposable Handle;
            public readonly Dictionary<TTarget, IDisposable> Readers = new();
        }

        readonly ResourceRequestQueue<string, PendingRead> queue;
        readonly BudgetedResourceCache<string, T> cache;
        readonly Dictionary<TTarget, PendingRead> bindings = new();
        readonly GenerationScope generation = new();
        readonly ResourceGroups groups = new((bundle, path, asset, done) =>
            done(new InvalidOperationException("Use the configured asset reader.")));
        readonly BeginAssetRead<T> read;
        readonly Action<T> release;
        readonly Action<TTarget, T> apply;
        readonly ResourceTag tag;
        bool disposed, cancelling;

        public GroupedAssetLoader(long budgetBytes, int concurrency, ResourceTag tag,
            BeginAssetRead<T> read, Action<T> release, Action<TTarget, T> apply)
        {
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.release = release ?? throw new ArgumentNullException(nameof(release));
            this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
            this.tag = tag;
            queue = new(concurrency, StringComparer.Ordinal);
            cache = new(budgetBytes, release, StringComparer.Ordinal);
        }

        public string Group { get; private set; } = "initial";
        public int GroupEntries => groups.EntryCount(Group, tag);
        public GenerationToken Token => generation.Capture();
        public int CachedCount => cache.Count;
        public int Pending => queue.PendingCount;
        public int PendingReaders => bindings.Count;
        public int ActiveRequests => queue.ActiveCount;
        public int PeakActiveRequests => queue.PeakActiveCount;
        public int RequestCount { get; private set; }
        public int TotalRequests { get; private set; }
        public int CacheHits { get; private set; }
        public int Evictions => cache.Evictions;
        public int CancelledRequests => queue.CancelledCount;
        public long CachedBytes => cache.TotalBytes;
        public long PinnedBytes => cache.PinnedBytes;
        public long BudgetBytes { get => cache.BudgetBytes; set => cache.BudgetBytes = value; }
        public int MaxConcurrency { get => queue.MaxConcurrency; set { queue.MaxConcurrency = value; Pump(); } }
        public string Error { get; private set; }
        public event Action<string> Failed;
        public void ClearError() => Error = null;

        void Publish(string key, T asset)
        {
            if (groups.FindAsset(Group, tag, key) != asset)
                groups.Put(Group, tag, new GroupResource(Group, key, asset), ownsAsset: false);
        }

        public T Cached(string key)
        {
            if (string.IsNullOrEmpty(key) || !cache.TryGet(key, out var asset)) return null;
            Publish(key, asset);
            return asset;
        }

        public void Unbind(TTarget target)
        {
            if (ReferenceEquals(target, null) || !bindings.Remove(target, out var read)) return;
            // A shared read may keep running, but must no longer retain this target.
            if (read.Readers.Remove(target, out var listener)) listener.Dispose();
        }

        /// <summary>A null target requests a preload. A later binding supersedes the old one.</summary>
        public void Load(string key, TTarget target = null)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GroupedAssetLoader<T, TTarget>));
            if (cancelling) throw new InvalidOperationException("Cannot start work during cancellation.");
            Unbind(target);
            if (string.IsNullOrEmpty(key)) return;
            var cached = Cached(key);
            if (cached)
            {
                CacheHits++;
                if (target) apply(target, cached);
                return;
            }
            var lease = queue.GetOrCreate(key, () => new PendingRead());
            if (target)
            {
                bindings[target] = lease.Value;
                var readers = lease.Value.Readers;
                if (!readers.ContainsKey(target))
                    readers.Add(target, groups.ListenAsset(Group, tag, key, asset =>
                    {
                        if (!queue.IsCurrent(lease) || !Matches(target, lease.Value)) return;
                        bindings.Remove(target);
                        if (target) apply(target, (T)asset);
                    }));
            }
            Pump();
        }

        bool Matches(TTarget target, PendingRead read) =>
            bindings.TryGetValue(target, out var current) && ReferenceEquals(current, read);

        void Pump() => queue.Pump(lease =>
        {
            RequestCount++;
            TotalRequests++;
            IDisposable handle;
            try
            {
                handle = read(lease.Key, (asset, bytes, error) => Finish(lease, asset, bytes, error));
            }
            catch (Exception error)
            {
                if (!queue.IsCurrent(lease)) throw;
                Finish(lease, null, 0, error);
                return;
            }
            // A synchronous completion or reentrant navigation already ended this read.
            if (queue.IsCurrent(lease)) lease.Value.Handle = handle;
            else handle?.Dispose();
        });

        void Finish(ResourceRequestQueue<string, PendingRead>.Lease lease, T asset, long bytes, Exception error)
        {
            if (!queue.IsCurrent(lease))
            {
                if (asset) release(asset);
                return;
            }
            var key = lease.Key;
            bool stored = false;
            try
            {
                if (error != null) throw error;
                if (!asset) throw new InvalidOperationException("Reader returned no asset");
                cache.Add(key, asset, bytes);
                stored = true;
                Publish(key, asset);
                cache.TrimToBudget();
            }
            catch (Exception failure)
            {
                if (!stored && asset) release(asset);
                if (queue.IsCurrent(lease))
                {
                    Error = key + ": " + failure.Message;
                    Failed?.Invoke(Error);
                }
            }
            finally
            {
                if (queue.Complete(lease))
                {
                    foreach (var reader in lease.Value.Readers)
                    {
                        reader.Value.Dispose();
                        if (Matches(reader.Key, lease.Value)) bindings.Remove(reader.Key);
                    }
                    try { lease.Value.Handle?.Dispose(); }
                    finally { Pump(); }
                }
            }
        }

        public void CancelPending()
        {
            if (disposed) return;
            if (cancelling) return;
            cancelling = true;
            try { CancelReads(); }
            finally { cancelling = false; }
        }

        void CancelReads()
        {
            generation.Advance();
            var removed = queue.CancelAll();
            groups.Clear(Group);
            bindings.Clear();
            Error = null;
            RequestCount = 0;
            List<Exception> failures = null;
            foreach (var lease in removed)
            {
                try { lease.Value.Handle?.Dispose(); }
                catch (Exception error) { (failures ??= new()).Add(error); }
            }
            if (failures != null) throw new AggregateException(failures);
        }

        public void BeginGroup(string group)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GroupedAssetLoader<T, TTarget>));
            if (cancelling) throw new InvalidOperationException("Cannot start work during cancellation.");
            CancelPending();
            Group = group ?? "";
            cache.UnpinAll();
            cache.TrimToBudget();
        }

        public void TrimUnused() => cache.Trim(0);

        public void Release()
        {
            if (disposed) return;
            try { CancelPending(); }
            finally { Group = ""; cache.Clear(); }
        }

        public void Dispose()
        {
            if (disposed) return;
            try { Release(); }
            finally
            {
                disposed = true;
                groups.Dispose();
                generation.Dispose();
            }
        }
    }
}
