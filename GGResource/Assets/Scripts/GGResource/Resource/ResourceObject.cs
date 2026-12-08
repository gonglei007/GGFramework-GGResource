using GGFramework.GGResource.Groups;
using UnityEngine;

public class ResourceObject : GroupResource
{
    public ResourceObject(string bundleName, string assetName, Object assetObject)
        : base(bundleName, assetName, assetObject) { }
}
