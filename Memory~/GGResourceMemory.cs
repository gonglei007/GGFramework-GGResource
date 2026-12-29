using System;
using GGFramework.Core.Memory;
using GGFramework.Core;

namespace GGFramework.MemoryIntegration
{
    public static class GGResourceMemory
    {
        // Each cache entry must exclusively own one texture. A trim can remove idle entries only.
        public static MemoryAccount Textures<T>(long budget, bool gpu, Func<System.Collections.Generic.IEnumerable<T>> entries,
            Func<T, UnityEngine.Texture2D> texture, Func<T, bool> pinned, Action trimUnused,
            params Func<UnityEngine.Object>[] shared)
        {
            var unique = new System.Collections.Generic.HashSet<UnityEngine.Object>();
            long Size(UnityEngine.Object asset) => gpu ? TextureFootprint.Bytes(asset as UnityEngine.Texture2D)
                : NativeMemoryProbe.Bytes(asset);
            return new MemoryAccount("GGResource", budget, () =>
            {
                long held = 0, idle = 0;
                try
                {
                    foreach (var resolve in shared)
                    {
                        var asset = resolve();
                        if (asset && unique.Add(asset)) held += Size(asset);
                    }
                    foreach (var entry in entries())
                    {
                        var asset = texture(entry);
                        if (!asset || !unique.Add(asset)) continue;
                        if (pinned(entry)) held += Size(asset);
                        else idle += Size(asset);
                    }
                }
                finally { unique.Clear(); }
                return new MemoryUsage(held, idle);
            }, _ => trimUnused(), gpu ? MemoryBasis.GraphicsFormat : MemoryBasis.UnityObject);
        }

        // Additional assets are owned by groups, never by the weighted cache or its consumers.
        public static MemoryAccount Assets<K,V>(long budget, Func<BudgetedResourceCache<K,V>> cache,
            params Func<UnityEngine.Object>[] groupAssets)
        {
            var unique = new System.Collections.Generic.HashSet<UnityEngine.Object>();
            long groupBytes = 0;
            return new MemoryAccount("GGResource", budget, () =>
            {
                unique.Clear();
                groupBytes = 0;
                try
                {
                    foreach (var resolve in groupAssets)
                    {
                        var asset = resolve();
                        if (asset && unique.Add(asset))
                            groupBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(asset);
                    }
                }
                finally { unique.Clear(); }
                var c = cache();
                return new MemoryUsage(groupBytes + c.PinnedBytes, c.TotalBytes - c.PinnedBytes);
            }, target => cache().Trim(target - groupBytes), MemoryBasis.Mixed);
        }

        public static MemoryAccount Loader(long budget, Func<long> cached, Func<long> pinned, Action trimUnused)
            => new MemoryAccount("GGResource", budget, () =>
            {
                long held = pinned();
                return new MemoryUsage(held, cached() - held);
            }, target => trimUnused(), MemoryBasis.Declared);
    }
}
