# GGResource 快速接入指南

> GGResource 是 GGFramework 的 Unity 资源加载系统，负责对 LoxodonFramework 的 Bundle 加载能力进行封装，
> 提供 **编辑器 Simulation 模拟加载** 与 **运行时 AssetBundle 加载** 双路径支持、资源缓存、加载队列、优先级加载与监听回调等能力。

- 适用 Unity 版本：**Unity 6000.7.0f1**
- 核心依赖：**GGFramework.Core**（`Singleton` / `CoroutineUtil` 单一源，经 UPM 引用 `#v0.1.1`）、**LoxodonFramework**（Bundles / Contexts / Asynchronous / Security.Cryptography）、**CsAsync**（Whilst / Waterfall）、**SimpleJson**
- 核心单例：`ResourceSystem`（位于 `GGResource/Assets/Scripts/GGResource/Systems/ResourceSystem.cs`，继承 `Singleton<ResourceSystem>`；`Singleton<T>` 由 GGFramework.Core 提供，工程内已无本地副本）

---

## 选择安装方式

- 普通本地或 HTTP(S) AssetBundle 加载使用 [Native AssetBundles](native-bundle-loader.md)。
- 分组队列、缓存与引用管理使用 [Groups 包](../GGResource/Packages/com.gonglei.ggframework.ggresource.groups/README.md)。宿主提供读取后端。
- 暂存、校验、激活和回退使用 [Bundle Version Store](../GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/README.md)。宿主提供版本库目录与清单解析器。
- 需要旧 `ResourceSystem`、Loxodon 路径或 Simulation 时，按下文接入完整工程。

## 一、将代码复制到你的工程

### 1. 拷贝项目目录

把以下目录、文件整体复制进目标工程（放入 `Assets/` 下任意位置均可，注意保持相对结构）：

```
Assets/
├── Scripts/
│   └── GGResource/                       # GGResource 框架源码（核心）
│       ├── Systems/ResourceSystem.cs     # 资源系统单例（继承 Core 的 Singleton<T>）
│       └── Resource/
│           ├── GBundleBuilder.cs         # 自定义加载器工厂
│           ├── GMappingPathInfoParser.cs # 路径<->Bundle 映射（运行时）
│           ├── GSimulationAutoMappingPathInfoParser.cs # 编辑器模拟映射
│           ├── ResourceItem.cs           # 加载任务描述
│           └── ResourceObject.cs         # 结果缓存对象
├── LocalPackages/LoxodonFramework/       # LoxodonFramework 依赖（Bundles 等）
└── ...
```

> 依赖包（CsAsync、SimpleJson、LoxodonFramework）需一并就位。请确认工程中已引入
> `Loxodon.Framework.Bundles`、`Loxodon.Framework.Contexts`、`Loxodon.Framework.Security.Cryptography`、
> `Loxodon.Framework.Asynchronous`、`CsAsync`、`SimpleJson` 命名空间。

### 2. 添加 GGFramework.Core 依赖（必需）

`ResourceSystem` 继承的 `Singleton<T>` 已收敛到 **GGFramework.Core** 单一源，工程内不再有本地 `Singleton.cs` 副本。在目标工程的 `Packages/manifest.json` 中加入：

```json
"com.gonglei.ggframework.core": "https://github.com/gonglei007/GGFramework-Core.git#v0.1.1"
```

> Core 的 Runtime 程序集 `autoReferenced: true`，`Assembly-CSharp` 中的 `ResourceSystem` 可直接解析到 `Singleton<T>`，无需额外改 asmdef。

### 完整工程的独立包依赖

复制 `Assets/Scripts/GGResource` 到其他工程时，还需在 Unity Package Manager 使用以下 Git URL。直接打开本仓的 `GGResource` 工程时，工程已经包含它们的内嵌包。

| 包 | 完整源码中的使用方 | Git URL |
| --- | --- | --- |
| Groups | `ResourceSystem` 和资源数据模型 | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.groups#groups-v0.1.0-preview.2` |
| Version Store | 通过 Loxodon 获取默认路径的旧版本库适配器 | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.versioning#versioning-v0.1.0-preview.1` |

Groups preview.2 提供 `FindAsset` 即时借用和 `AcquireAsset` 跨帧持有。后者只订阅一次，读取由宿主启动。详见[调用审查与回退](groups-lifetime.md)。

若源码使用自定义 asmdef，添加 `GGFramework.GGResource.Groups` 和 `GGFramework.GGResource.Versioning` 程序集引用。Native AssetBundles 是可独立选用的加载后端，完整工程的旧 Loxodon 路径可继续使用。

### 3. 添加一条 `using`

在脚本顶部引用即可（ResourceSystem 定义在全局命名空间中）：

```csharp
using UnityEngine;
// ResourceSystem / ResourceItem / ResourceObject 均在默认全局命名空间中
```

---

## 二、资源打包配置（AssetBundle）

运行时双路径中，资源通过 **AssetBundle + BundleManifest** 加载，需要进行 AB 打包。

### 1. 为资源设置 AssetBundle 名称

在 Unity 中选中资源，在 Inspector 设置：

- **AssetBundle 名**（如 `uipanels/prefabs`）
- 建议用**小写**名称（`ResourceSystem` 内部大量使用 `.ToLower()` 做归一化）

### 2. 生成 BundleManifest

`ResourceSystem.CreateResources()`（运行时分支）会在以下目录查找清单文件：

```
persistentDataPath + BundleSetting.ManifestFilename   // 可写目录（优先）
streamingAssetsPath + BundleSetting.ManifestFilename  // 只读目录（兜底）
```

构建出的 Bundle 文件需放入 **StreamingAssets 对应目录**（`streamingAssetsPath/bundles`）或
**Persistent 可写目录**（`persistentDataPath/bundles`）。

> `manifest.ActiveVariants = new string[] { "", "hd" };` 在源码中固定设定，即当前**激活变体为 `hd`**。

### 发布完整热更版本

以下步骤用 `BundleVersionStore` 管理单套 Bundle。若配置表、Bundle 与 Lua 需要一起生效，请看 GGHotUpdate preview.5 的[统一热更新架构图](hot-update.md#统一热更新架构图)和[热更新原理图](hot-update.md#热更新原理图)，或[在线演示跨组激活](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#upgrade)。

在完整 GGResource 工程中，使用 `GGFramework.GGResource.BundleVersionStore.OpenDefault()` 获取 Loxodon 适配后的默认版本库。它与旧 Bundle 目录相邻，默认位于 `persistentDataPath/bundles-versions`。独立接入时，由调用方提供根目录、清单文件名和解析函数。 [独立包接入](../GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/README.md)

1. 在发布端计算 Loxodon 清单及清单列出的每个 Bundle 文件的 SHA-256。摘要表使用清单中的相对路径为键，包括清单本身。客户端从可信的发布元数据获取这张表。
2. 调用 `CreateStagingDirectory()`，把清单和全部 Bundle 下载或复制到该目录。全部写入结束后调用 `Activate(staging, expectedSha256)`。校验内容包括清单、依赖、文件尺寸和摘要。提交成功后，这个目录会成为版本库的一部分。
3. 下次启动时照常调用 `ResourceSystem.Init(...)`。初始化时会固定所选目录，清单和 Bundle 从该目录读取。如果当前版本的清单或文件缺失、尺寸不符，会尝试上一份可用版本。版本库无可用记录时，沿用原有本地目录和包内资源链路。

切换只提交一份版本选择文件。在提交前退出时，重启继续使用旧版本。启动时复核清单摘要、文件存在性和尺寸，全部 Bundle 的 SHA-256 在提交时校验。较早的版本目录及中断留下的目录，可在确认没有加载器引用后统一回收。

---

## 三、初始化 ResourceSystem

### 1. 创建单例

`ResourceSystem` 继承自 `Singleton<T>`（MonoBehaviour 单例）。首次访问 `ResourceSystem.Instance` 时会在场景中自动创建
名为 `(singleton) ResourceSystem` 的 GameObject，并挂上 `DontDestroyOnLoad`。

可直接通过 `ResourceSystem.Instance` 获取实例：

```csharp
// 获取并初始化单例
ResourceSystem rs = ResourceSystem.Instance;
rs.Init("myframework_bundle");   // 传入框架 Bundle 名
```

### 2. 编辑器 Simulation 模式

编辑器下可通过 `Loxodon.Framework.Bundles.SimulationSetting.IsSimulationMode` 在 **Simulation（直接加载 Asset）**
与 **运行时 AssetBundle** 两种模式间切换（即菜单：`Loxodon::Framework::Bundle::SimulateInEditor`）：

```csharp
#if UNITY_EDITOR
Loxodon.Framework.Bundles.SimulationSetting.IsSimulationMode = true; // 打开模拟模式
#endif
```

> Simulation 模式不读取真实 Bundle，而是通过 `GSimulationAutoMappingPathInfoParser` 依据 AssetBundle 名称自动映射
> 到 `AssetDatabase` 中的资源，便于编辑器内快速开发调试。`IsSimulationMode` 的 setter 实现是取反，
> 需注意调用行为。

---

## 四、最小示例：按 Tag / Group 加载资源

### 方式 A：通过 `AddResourceItem` + `StartLoading` 批量按优先级加载

`ResourceItem` 构造参数：`(string name, ResourceSystem.Tag tag, string path, int priority)`

- `priority = 0` → 初始（高优先级）资源，会被加入 `p0ResourceSet`，全部完成后触发 `onHighResourceLoaded`
- `priority = -1` → 不加载
- `priority > 0` → 按数值升序入队加载

```csharp
using UnityEngine;

public class ResourceDemo : MonoBehaviour
{
    ResourceSystem rs;

    void Start()
    {
        rs = ResourceSystem.Instance;
        rs.Init("framework");

        rs.Group = "lobby"; // 切换当前业务组，未设置时使用 all。

        // 1. 加入要加载的资源
        rs.AddResourceItem(new ResourceItem("UI_MainPanel", ResourceSystem.Tag.UI,   "uipanels/prefabs/mainpanel",  0));
        rs.AddResourceItem(new ResourceItem("Hero_Model",   ResourceSystem.Tag.Model,"characters/hero",             5));

        // 2. 注册回调并开始加载
        rs.StartLoading(
            error =>
            {
                if (error == null) Debug.Log("高优先级资源加载完成");
                else Debug.LogException(error);
            },
            error =>
            {
                if (error != null)
                {
                    Debug.LogException(error);
                    return;
                }

                var panels = rs.GetResourceTable("lobby", ResourceSystem.Tag.UI);
                if (panels.TryGetValue("UI_MainPanel", out var panel))
                    Instantiate(panel.assetObject);
            }
        );
    }
}
```

### 双组加载与释放

当加载后端向大厅和房间返回同一个 Unity 对象时，分别清理两个组会得到以下结果：

```mermaid
flowchart TD
    Both["大厅和房间都持有同一个对象"]
    Both -->|"ClearObjects(lobby)"| Room["大厅缓存已清除<br/>房间仍持有并可访问对象"]
    Room -->|"ClearObjects(room)，释放最后一个持有"| Released["房间缓存已清除<br/>对象可销毁"]
```

在资源系统初始化且示例资产能被当前后端解析后，给大厅和房间提交两批资源。两次调用 `StartLoading` 各自捕获其业务组，切换当前组后，已发出的结果仍回到原组。

```csharp
rs.Group = "lobby";
rs.AddResourceItem(new ResourceItem("UI_MainPanel", ResourceSystem.Tag.UI, "uipanels/prefabs/mainpanel", 0));
rs.StartLoading(null, error =>
{
    if (error != null) Debug.LogException(error);
    else Debug.Log("大厅资源已就绪");
});

rs.Group = "room";
rs.AddResourceItem(new ResourceItem("UI_MainPanel", ResourceSystem.Tag.UI, "uipanels/prefabs/mainpanel", 0));
rs.StartLoading(null, error =>
{
    if (error != null) Debug.LogException(error);
    else Debug.Log("房间资源已就绪");
});

// 两组加载完成且大厅界面已关闭后执行。
rs.ClearObjects("lobby");
rs.Group = "room";
Debug.Log(rs.GetObject(ResourceSystem.Tag.UI, "UI_MainPanel") != null); // True
```

如果后端给两组返回同一个 Unity 对象，清理大厅只释放大厅的持有。房间仍可使用该对象，最后一个持有者释放后才销毁。可在 [Demo 双组体验](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/resource-groups-showcase.md)观察并行加载和两次独立清理。

### 方式 B：按 Tag/Group 构建过滤表

资源按 `Group`（组）+ `Tag`（分类）组织，形成一张张资源表：

```csharp
// 取"组 all / Tag UI"的资源表
System.Collections.Generic.Dictionary<string, ResourceObject> table =
    rs.GetResourceTable(rs.Group, ResourceSystem.Tag.UI);

foreach (var kv in table)
    Debug.LogFormat("资源名: {0}, Bundle名: {1}", kv.Key, kv.Value.bundleName);
```

### 方式 C：异步加载单个 float 资源

用于“随时、独立打成 bundle”的资源。若该资源是 `GameObject` 类型，加载完成后会自动 `Instantiate`：

```csharp
// 单参数重载：bundle 名 / asset 名取同名
rs.LoadFloatAssetAsync("UIFloat_Tips", (UnityEngine.Object obj) =>
{
    if (obj == null) return;
    // obj 可能是实例化的 GameObject 或原生资源
});
```

---

## 五、下一步

更多进阶用法（加载来源顺序、Tag/Group 分类体系、优先级机制、监听 `ListenObject`、加密 Bundle、WebGL 差异、
完整 API 参考）请参阅 **[manual.md](./manual.md)**。
