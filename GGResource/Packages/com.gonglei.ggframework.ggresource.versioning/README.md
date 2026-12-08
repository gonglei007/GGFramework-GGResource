# GGResource Bundle Version Store

在 Unity 6000.3 的 Package Manager 中选择 **Install package from git URL**，输入以下地址。

```text
https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.versioning#versioning-v0.1.0-preview.1
```

自定义程序集引用 `GGFramework.GGResource.Versioning`。构造 `BundleVersionStore<TManifest>` 时传入项目自己的版本库根目录、清单相对路径和解析函数。解析函数返回 `BundleVersionManifest<TManifest>`，其中包含原清单、版本号与 `BundleVersionEntry` 列表。每条记录声明 Bundle 名、相对文件路径、字节数和依赖的 Bundle 名。

1. 调用 `CreateStagingDirectory()`，在目录内写齐清单和全部 Bundle。
2. 调用 `Activate(staging, expectedSha256)`，为清单和每个 Bundle 提供发布时计算的 SHA-256。校验成功后，版本库提升目录并原子替换选择记录。
3. 调用 `ReadActiveVersion()` 取得快照，从 `DirectoryPath` 读取整套 Bundle，使用 `Manifest` 保留的宿主清单。如果当前版本文件缺失或尺寸不匹配，会尝试上一版本。两者都不可用时返回 `null`。

发布前中断留下的 `selection.json.next` 和未选中的目录不会被读取。再次激活时使用新暂存目录。启动读取会核对清单摘要、文件路径、尺寸与清单依赖，逐个 Bundle 的 SHA-256 校验在激活时执行。包保留原选择文件和版本目录布局。

完整 GGResource 通过适配器保留 `GGFramework.GGResource.BundleVersionStore.OpenDefault()` 和 Loxodon 的数据类型。[完整工程快速开始](../../../documents/quickstart.md) · [Demo 热更体验](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/showcase-guide.md)
