# 普通 AssetBundle 加载后端

`NativeBundleLoader` 在 Unity 主线程中加载普通 AssetBundle。本地目录使用 `AssetBundle.LoadFromFileAsync`，HTTP(S) 目录使用 `UnityWebRequestAssetBundle`。加载器持有已加载的 Bundle，适合在一个页面或资源范围内复用。

## 加载和释放

使用 Unity **6000.3**，在 Package Manager 选择 **Install package from git URL**，输入以下地址。

```text
https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.nativebundles#nativebundles-v0.1.0-preview.1
```

若业务脚本使用程序集定义，添加 `GGFramework.GGResource.NativeBundles` 引用。包内只有加载器的运行时程序集和回归测试，运行时依赖均为 Unity 内置模块。

```csharp
using System;
using System.Collections;
using GGFramework.GGResource;
using UnityEngine;

public class LoadBundleExample : MonoBehaviour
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

- `Load` 接受 Bundle 的相对文件名。调用方按从底层依赖到直接依赖的顺序提供依赖列表，随后加载目标 Bundle。同一加载器会复用已加载的 Bundle，一次执行一批预加载。
- 退出使用范围时释放加载器。它按加载顺序的逆序卸载 Bundle，并取消正在进行的 HTTP 请求。Unity 文件加载发出后会继续执行，释放后的晚到 Bundle 会在完成时卸载。已加载资源及依赖应在加载器有效期间使用。
- 版本选择和文件 SHA-256 校验仍可由 `BundleVersionStore` 负责。旧加密 Bundle、编辑器模拟和原有来源优先级继续使用 Loxodon 路径。

[Demo 体验指南](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/showcase-guide.md)的双组加载演示同一 Bundle 中的资源共享，热更示例演示回环下载、文件校验和回退。
