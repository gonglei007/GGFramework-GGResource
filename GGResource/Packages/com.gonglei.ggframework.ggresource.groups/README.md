# GGResource Groups

Install in Unity 6000.3 using **Package Manager → Install package from git URL**.

```text
https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.groups#groups-v0.1.0-preview.1
```

Reference `GGFramework.GGResource.Groups` from your assembly definition. The package uses Unity objects, and the host supplies the async reader.

```csharp
using GGFramework.GGResource.Groups;
using UnityEngine;

// `read` is the host's ReadGroupResource delegate.
var groups = new ResourceGroups(read);
groups.Add("lobby", new GroupResourceRequest<ResourceTag>("atlas", ResourceTag.UI, "shared", 0));
var page = groups.Listen("lobby", ResourceTag.UI, "atlas", entry => Use(entry.assetObject), retain: true);
groups.Start("lobby", null, error =>
{
    if (error != null) Debug.LogException(error);
});

// When the page closes:
page.Dispose();
// When the lobby exits:
groups.Clear("lobby");
// When the owning host exits:
groups.Dispose();
```

- Run all calls and reader callbacks on Unity's main thread. The reader delivers zero or more Unity objects followed by completion. Pass an exception to completion when a read fails. An empty batch completes immediately. A batch reports progress through all queued entries and returns the first failure.
- The reader owns loaded assets by default. Keep the backend alive through the lifetime of its assets and release its Bundles after clearing the final group. For runtime-created Unity objects use `Put` with ownership enabled. The cache releases them after the last entry and retained handle are gone.
- A retained listener binds to one entry, even when a newer object replaces it. `Clear(group)` force-releases that group's entries and handles and ignores late results. Clear the group after its users have exited. Dispose the host reader when all groups have exited.
- Legacy name-based retains bind to the current entry at the time of each call. If an entry with an outstanding name-based retain is replaced, group teardown releases the retired entry. Use retained listeners for handles that can be released individually across replacements.

## Asset lookup and lifetime on `main`

`FindAsset(group, tag, name)` borrows the current asset without retaining it. Use it for immediate access on the Unity main thread. `AcquireAsset(group, tag, name, callback)` delivers the asset and returns an `IDisposable` handle. Dispose that handle when the consumer exits. `Clear(group)` tears down that group's handles and entries. A different group can continue using a shared asset through its own references.

```mermaid
flowchart TD
    A["Group A references the shared asset"] --> Active["Shared asset stays available"]
    B["Group B references the shared asset"] --> Active
    Active --> ClearA["Release group A"]
    ClearA --> Keep["Group B can still use the asset"]
    Keep --> Last["Release the last entry and retained handle"]
    Last --> Owner["Groups releases owned objects<br/>The reader releases its own backing resources"]
```

`FindAsset` and `AcquireAsset` are available on `main` from `32e10dd`. The published preview and the revision pinned by Demo (`747d8a0`) use `Listen(..., retain: true)`, as shown above. [Demo group isolation](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/resource-groups-showcase.md)
