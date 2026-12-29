using System;
using GGFramework.Core.Memory;
using GGFramework.Core;

namespace GGFramework.MemoryIntegration
{
    public static class GGResourceMemory
    {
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
