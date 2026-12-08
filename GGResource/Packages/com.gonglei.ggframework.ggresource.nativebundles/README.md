# GGResource Native AssetBundles

`NativeBundleLoader` preloads ordinary Unity AssetBundles from a local directory or an HTTP(S) directory. It owns the loaded bundles and unloads them when disposed.

In Unity 6000.3, choose **Window → Package Management → Package Manager → Install package from git URL** and enter:

```text
https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.nativebundles#nativebundles-v0.1.0-preview.1
```

If your scripts use an assembly definition, reference `GGFramework.GGResource.NativeBundles`.

```csharp
using System;
using System.Collections;
using GGFramework.GGResource;
using UnityEngine;

public sealed class BundleExample : MonoBehaviour
{
    private NativeBundleLoader loader;

    private IEnumerator Start()
    {
        loader = new NativeBundleLoader(new Uri("https://example.com/bundles/"));
        yield return loader.Load("lobby", new[] { "shared" });
        var request = loader.GetLoadedBundle("lobby").LoadAssetAsync<GameObject>("LobbyPanel");
        yield return request;
        if (request.asset is GameObject panel) Instantiate(panel, transform);
    }

    private void OnDestroy() => loader?.Dispose();
}
```

Prepare bundles for the target platform. Use an absolute `file:` URI for local files, or an HTTP(S) directory URI for downloads. Pass dependencies in load order, with the deepest dependency first. Run one preload at a time on the Unity main thread. Keep the loader alive while its assets are in use.

The package provides Bundle loading and ownership. Group references, manifests, checksum verification, version selection and encrypted Bundles are handled by the surrounding application or full GGResource module.
