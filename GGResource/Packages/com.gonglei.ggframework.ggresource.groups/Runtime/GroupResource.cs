using System;
using Object = UnityEngine.Object;

namespace GGFramework.GGResource.Groups
{
    public delegate void ReadGroupResource(string bundle, string name, Action<Object> asset, Action<Exception> completed);

    public class GroupResourceRequest<TTag>
    {
        public string name;
        public TTag tag;
        public string path;
        public int priority;
        public Object prefab;
        public bool loading;
        public Action onLoaded;

        public GroupResourceRequest(string name, TTag tag, string bundle, int priority)
        {
            this.name = name;
            this.tag = tag;
            path = bundle;
            this.priority = priority;
        }
    }

    /// <summary>Live diagnostics only. Reading this view does not retain the asset.</summary>
    public interface IResourceInfo
    {
        Object Asset { get; }
        int HoldCount { get; }
    }

    public class GroupResource : IResourceInfo
    {
        public readonly string bundleName;
        public readonly string assetName;
        public readonly Object assetObject;
        public int refCount { get; internal set; }
        Object IResourceInfo.Asset => assetObject;
        int IResourceInfo.HoldCount => refCount;
        internal int HandleCount;
        internal bool Retired;
        internal bool Released;
        internal bool Owned = true;

        public GroupResource(string bundleName, string assetName, Object assetObject)
        {
            this.bundleName = bundleName;
            this.assetName = assetName;
            this.assetObject = assetObject;
        }
    }

    public enum ResourceTag { UI, Model, VFX, Other }

    public sealed class ResourceGroups : ResourceGroups<ResourceTag, GroupResourceRequest<ResourceTag>, GroupResource>
    {
        public ResourceGroups(ReadGroupResource read) : base(read, (bundle, name, asset) => new GroupResource(bundle, name, asset)) { }
    }
}
