using GGFramework.GGResource.Groups;

public class ResourceItem : GroupResourceRequest<ResourceSystem.Tag>
{
    public ResourceItem(string name, ResourceSystem.Tag tag, string path, int priority)
        : base(name, tag, path, priority) { }
}
