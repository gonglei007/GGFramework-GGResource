# GGResource

**preview.14 预发布版**　[回退预检、候选修复、确认超时和 CDN 深度检查](documents/protected-release.md#preview14-投产检查)。核心、Editor 和所选适配器请统一使用 0.1.0-preview.14。

**从 preview.13 升级**　[故障恢复与升级要求](documents/protected-release.md#preview13-升级前检查)。四个包使用同一版本，按需安装适配器。

[选择纯资源、ToLua 或 HybridCLR](documents/runtime-adapters.md)。按主包选择适配器、签名契约和激活时机，跨重启恢复整套配置、资源和代码。

**preview.10 预发布版**　[启动救援与选择记录修复](documents/protected-release.md#preview10-故障处置)覆盖全量版隔离、稳定版续签和回滚目标保护。请同时升级运行时和编辑器。

**preview.9 预发布版**　[稳定版分流与上线验收](documents/protected-release.md#preview9-稳定版分流与上线验收)涵盖冷启动、包内基线、发布有效期、镜像缺件和健康版本保留。

**preview.8 预发布版**　[上线与故障恢复](documents/protected-release.md#preview8-上线与故障恢复)涵盖发布检查点、双路径撤回、镜像容灾和启动确认。

**preview.7 预发布版**　[恢复与迁移指南](documents/protected-release.md#preview7-启动与恢复)说明按版本隔离、撤回重放、跨三版救援和低空间续签。运行时与 Editor 必须配套升级。

**preview.6 生产保护**　[受保护发布与启动自救](documents/protected-release.md)涵盖签名、紧急撤回、灰度、连续启动失败隔离和 CDN 验收。

**统一热更新**　[preview.5 迁移说明](documents/hot-update.md#preview5-可靠性与迁移)涵盖回滚持久化、异常退出清理、下载取消与混合发布。已发布版本见下方链接。

[安装与发布指南](documents/hot-update.md) 介绍整套激活、离线回滚和启动恢复。GGHotUpdate [运行时](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-v0.1.0-preview.14) 和 [发布工具](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-editor-v0.1.0-preview.14) 均为 `0.1.0-preview.14`，配套 [Transport preview.6](https://github.com/gonglei007/GGFramework-GGNetwork/releases/tag/transport-v0.1.0-preview.6)，支持跨组并发控制、断点续传和增量 ZIP。GGLua 沿用 [preview.1](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/lua-v0.1.0-preview.1)。

[统一热更新架构图](documents/hot-update.md#统一热更新架构图) · [热更新原理图](documents/hot-update.md#热更新原理图) · [在线交互体验](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html)

<details>
<summary>展开 preview.5 两张图，点击查看高清原图</summary>

<p align="center">
  <a href="https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.png"><img src="https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.png" width="400" alt="GGHotUpdate preview.5 统一热更新架构图，从分组发布、候选目录清理到整套提交"></a>
  <a href="https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.png"><img src="https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.png" width="400" alt="GGHotUpdate preview.5 热更新原理图，对照 v1 升级到 v2、临时回退和回滚持久化"></a>
</p>

</details>

基于 Loxodon Framework 的 Unity 资源管理模块，提供 AssetBundle / Simulation 双路径、异步加载、优先级、缓存和引用计数。

[![Unity 工程 6000.7.0f1](https://img.shields.io/badge/Unity_project-6000.7.0f1-222222?logo=unity)](https://github.com/gonglei007/GGFramework-GGResource/blob/main/GGResource/ProjectSettings/ProjectVersion.txt) [![Groups v0.1.0-preview.3](https://img.shields.io/badge/Groups-v0.1.0--preview.3-2563eb)](https://github.com/gonglei007/GGFramework-GGResource/tree/groups-v0.1.0-preview.3) [![Native Bundles v0.1.0-preview.1](https://img.shields.io/badge/Native%20Bundles-v0.1.0--preview.1-2563eb)](https://github.com/gonglei007/GGFramework-GGResource/tree/nativebundles-v0.1.0-preview.1) [![Version Store v0.1.0-preview.1](https://img.shields.io/badge/Version%20Store-v0.1.0--preview.1-2563eb)](https://github.com/gonglei007/GGFramework-GGResource/tree/versioning-v0.1.0-preview.1)

**[发布状态](https://github.com/gonglei007/GGFramework-Docs/blob/main/roadmap/package-status.md#ggresource)**　Groups、Native AssetBundles 和 Bundle Version Store 为公开预览。Groups preview.3 增加 `EntryCount`、`ListenAsset`，保留 `FindAsset` 和 `AcquireAsset`，并兼容旧接口。

## 项目导航

[Demo 体验](https://github.com/gonglei007/GGFramework-Demo) · [架构文档](https://github.com/gonglei007/GGFramework-Docs) · [Core](https://github.com/gonglei007/GGFramework-Core) · **GGResource** · [GGNetwork](https://github.com/gonglei007/GGFramework-GGNetwork) · [GGUI](https://github.com/gonglei007/GGFramework-GGUI) · [GGUser](https://github.com/gonglei007/GGFramework-GGUser)

> **先体验整体框架**：[打开独立 Demo](https://github.com/gonglei007/GGFramework-Demo#快速开始)，体验资源、HTTP、UI、用户 SDK 与 Lua 的集成流程。[操作指南](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/showcase-guide.md) · [验收记录](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/showcase-verification.md)。

## 动态资源加载

[Loading 0.1.1](GGResource/Packages/com.gonglei.ggframework.ggresource.loading/README.md) 使用独立标签 `loading-v0.1.1`。它组合 Core 的并发队列和缓存与 Groups 的分组订阅，提供按键去重、目标重绑、跨组复用和释放。宿主注入请求、解码、资源权重、显示与销毁策略。独立包最低 Unity 6000.3.13f1，依赖 Core 0.4.0-preview.3 与 Groups 0.1.0-preview.3。[候选包测试记录](documents/loading-validation-20261220.json)

## 模块关系

本工程通过 UPM 固定使用 **Core v0.4.0-preview.3**，资源后端由工程内 Loxodon Framework 等依赖提供。GGUI 完整工程和 Demo 旧场景保留资源兼容源码。Demo 大厅通过 UPM 使用 Groups、Native AssetBundles 和 Bundle Version Store，升级时调整对应固定依赖。

完整依赖图、工程锁定版本和源码副本边界由[架构文档中心](https://github.com/gonglei007/GGFramework-Docs#模块关系)统一维护。 [框架迭代计划与当前任务](https://github.com/gonglei007/GGFramework-Docs/blob/main/roadmap/project-milestone-backlog.md)

## 快速开始

需要发布配置表、资源包和脚本时，打开 [JSON 发布配置与 Release Manager](documents/release-manager.md)。可以逐组设置包含和排除规则，预览新增、修改、删除及下载量，再发布一套版本。窗口自 `HotUpdate.Editor` preview.9 起提供，已发布的 preview.8 标签仍保留原单组入口。

只需要普通 AssetBundle 加载时，可在 Unity Package Manager 安装独立的 **Native AssetBundles 0.1.0-preview.1**。它支持本地文件和 HTTP(S)、按顺序预载依赖，以及释放时统一卸载。[安装地址与示例](documents/native-bundle-loader.md)

需要按业务组管理请求、缓存和引用时，可安装 **GGResource Groups 0.1.0-preview.2** 并注入读取后端。完整工程的 `ResourceSystem` 也使用同一运行时。[分组包安装与生命周期](GGResource/Packages/com.gonglei.ggframework.ggresource.groups/README.md)

需要完整版本的校验、激活和回退时，可安装 **GGResource Bundle Version Store 0.1.0-preview.1**。版本库接受宿主提供的清单和根目录，完整工程继续通过 Loxodon 适配器获取默认路径。 [版本库安装与接入](GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/README.md)

### 完整 GGResource 工程

在准备存放代码的目录运行：

```powershell
git clone https://github.com/gonglei007/GGFramework-GGResource.git
# 在 Unity Hub 中打开 GGFramework-GGResource/GGResource
```

1. 用 Unity **6000.7.0f1** 打开 `GGResource` 工程，等待包解析完成。
2. 从集成 Demo 的资源页体验本地加载、缓存引用、Simulation 和真实 Bundle。跟着[双组加载与释放](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/resource-groups-showcase.md)观察各组独立释放及共享资源保留，或运行[热更切换与回退](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/showcase-guide.md#资源示例)。本仓的 [Demo.unity](GGResource/Assets/Demo/Demo.unity) 可作为完整工程的场景参考。
3. 在自己的工程中按[快速接入指南](documents/quickstart.md)复制框架与依赖，保留 manifest 中的 Core 固定引用。
4. 为测试资产设置 AssetBundle 名称；编辑器可用 `Loxodon::Framework::Bundle::SimulateInEditor` 菜单切换模拟模式，运行时先准备 Bundle 与清单。
5. 准备好资源后调用 `ResourceSystem.Instance.Init("Game")`，再按资产清单使用 `AddResourceItem` / `StartLoading`。具体路径格式、回调与清理方式见[技术手册](documents/manual.md)。

## 简介

GGResource 是一个面向游戏客户端的**资源管理系统**，基于 Loxodon Framework 的 AssetBundle 体系构建。它提供按分组 / 标签分类、优先级排序、异步加载队列、缓存与状态回调，并支持编辑器模拟模式，让资源加载更方便、可控、可调试。

### 独立包如何组合

接入 Groups preview.3 时，`FindAsset` 适合临时借用，`AcquireAsset` 适合由调用方持有并显式释放。Loading 用 EntryCount 和 ListenAsset 只读访问，Demo 通过 AcquireAsset 显式持有。[调用审查与独立宿主](documents/groups-lifetime.md) · [查询、持有与分组释放](GGResource/Packages/com.gonglei.ggframework.ggresource.groups/README.md#借用持有与取消)

```mermaid
flowchart TD
    Host["宿主 · 路径、清单与生命周期"]
    Store["Version Store · 校验、激活、回退"]
    Loader["Native AssetBundles · 加载和卸载 Bundle"]
    Groups["Groups · 分组队列、缓存、引用"]
    Host -->|"提交暂存版本"| Store
    Store -->|"返回可读的版本目录"| Host
    Host -->|"提供本地路径或 HTTP(S) 地址"| Loader
    Host -->|"注入资源读取后端"| Groups
    Groups -.->|"后端可以使用已加载的 Bundle"| Loader
```

图中连线表示宿主组合时的数据与调用关系。三个包可以独立安装，Groups 的读取后端也可以接 Unity Resources。

### 架构示意

```mermaid
flowchart LR
    subgraph 编辑器
        Sim[模拟模式 Simulation<br/>AssetDatabase 直接加载]
    end
    subgraph 运行时
        UR[URL 远程<br/>Persistent 更新包<br/>StreamingAssets 内置]
        RS[ResourceSystem<br/>Tag/Group 分类 + 优先级 + 缓存 + 回调]
    end
    RS --> OBJ[资源实例<br/>ResourceObject]
    OBJ --> Biz[游戏业务]

    Sim -.开发调试.-> RS
    RS -.按序选择来源.-> UR
```

> **双路径**：编辑器用模拟模式（不打 Bundle 即可跑通），运行时走 AssetBundle；`GBundleBuilder` 按 `缓存 → Persistent → StreamingAssets → URL` 顺序选择来源，支持加密 Bundle。

## 功能与特性

**多来源加载**

- 加载来源按 **Persistent → StreamingAssets → 网络 URL** 的顺序选择，支持远程热更资源
- 运行时 AssetBundle 与编辑器模拟（Simulation）双路径统一封装

**分类与优先级加载**

- 资源按 **Tag**（UI / Model / VFX / Other）与 **Group** 分类管理
- 支持加载优先级排序与队列插队，保证关键资源优先加载
- 提供加载进度（已加载 / 总数）与就绪状态回调

**异步加载与事件回调**

- 异步加载资产，支持随时加载的独立 Bundle（float 资源）
- 回调体系：`onHighResourceLoaded`（高优先级完成）、`onResourceLoaded`（单个完成）、`onAllResourceLoaded`（全部完成）
- `ListenObject` 监听对象资源就绪

**缓存与去重**

- 按 `group-tag` 分桶的资源缓存表，加载去重与依赖记录

**加密与平台兼容**

- 预置 `IStreamDecryptor` 与 Loxodon `CryptographBundleLoader` 对接，支持**加密 Bundle**
- WebGL 分支、Android 文件读取、`UNITY_EDITOR` 条件编译

## 工程内容

<table>
    <tr><th>目录</th><th>内容</th><th>说明</th></tr>
    <tr>
        <td>GGResource/Assets/Scripts/GGResource</td>
        <td>框架代码</td>
        <td>可以直接复制到目标工程中使用。</td>
    </tr>
    <tr>
        <td>GGResource/Assets/Demo</td>
        <td>演示工程</td>
        <td>演示场景与资源加载参考。</td>
    </tr>
</table>

## 核心模块

| 模块 | 说明 |
| ---- | ---- |
| `Systems/ResourceSystem` | 核心资源管理系统（单例）：加载队列、优先级、缓存、回调 |
| `Resource/GBundleBuilder` | Bundle 加载器工厂：按缓存 / 路径 / 网络选择载体，支持加密 |
| `Resource/GMappingPathInfoParser` | 运行时路径 ↔ Bundle 映射解析器 |
| `Resource/GSimulationAutoMappingPathInfoParser` | 编辑器模拟模式解析器（不打 Bundle 即可调试） |
| `Resource/ResourceItem` / `ResourceObject` | 加载任务描述与结果缓存对象 |

## 依赖

* **GGFramework.Core** — `Singleton` / `CoroutineUtil` 等基础类的单一源，经 UPM git URL 引用（`#v0.4.0-preview.3`）；工程内原本地 `Singleton.cs` 副本已删除
* **Loxodon Framework** — 底层 AssetBundle 加载 / 协程 / 加密（位于 `Assets/LocalPackages`）
* **CsAsync** — 异步任务流库（`Waterfall` / `Whilst` / `Each`），用于串联加载队列（位于 `Assets/LocalPackages`）
* **SimpleJson** — 轻量 JSON 序列化库

## 设计模式

* **单例** — `ResourceSystem : Singleton<ResourceSystem>`（`Singleton<T>` 由 `GGFramework.Core` 提供）
* **工厂方法** — `GBundleBuilder` 按条件返回对应加载器
* **策略 / 接口分离** — `IPathInfoParser`（运行 / 模拟两套实现）、`ILoaderBuilder`、`IResources`
* **观察者 / 回调** — 加载回调事件、`ListenObject` 资源就绪监听
* **控制反转（IoC）** — 通过 Loxodon 容器注册 `IResources` 服务

## 注意

* `Group` 默认是 `all`。可以用业务组隔离队列、进度和缓存，并用 `ClearObjects(group)` 清理指定组。两组持有同一个运行时对象时，最后一个持有者释放后才销毁对象。见[双组加载与释放](documents/quickstart.md#双组加载与释放)。
* 核心源码注释较少，部分旧实现（队列 / Lua 回调）保留在注释中，可为后续演进作参考

## 文档

* [统一热更新、启动恢复与整套回滚](documents/hot-update.md)
* [如何快速接入?](documents/quickstart.md)
* [技术手册](documents/manual.md)
* [普通 AssetBundle 加载后端](documents/native-bundle-loader.md)

## 进群沟通

| | | |
| --- | -------- | -------- |
| QQ群: | 242500383 | [![GLTOP游戏研发与技术1群](https://pub.idqqimg.com/wpa/images/group.png)](https://qm.qq.com/cgi-bin/qm/qr?k=fy4Z65nE-5Jd1ay8FkJpDc9iPJyW3d38&jump_from=webapi) |

## 更多资料

* [游戏开发图谱](https://github.com/gonglei007/GameDevMind)

## 自动化 Unity 回归与 CI

本仓契约：[ci/unity-regression.json](ci/unity-regression.json)。EditMode 至少 35 项、PlayMode 至少 2 项。PlayMode 检查最后引用释放后的原生对象销毁，以及显式独占组清理后的缓存/原生对象释放；不初始化 Loxodon 或宣称全量内存无泄漏。

- 从已审查的 Demo 仓库根目录，按[一次性 Windows runner 使用说明](https://github.com/gonglei007/GGFramework-Demo/blob/main/tools/ci/README.md#ci-触发与-runner-启动)运行 [Start-OneShotRunner.ps1](https://github.com/gonglei007/GGFramework-Demo/blob/main/tools/ci/Start-OneShotRunner.ps1)。先用 `-ShowPaths` 预览 SSD 工作目录和 UPM 缓存，再指定 `-Repository gonglei007/GGFramework-GGResource` 和 `-Commit`（本次运行在目标仓库的完整提交 SHA）。每轮结束后自动注销 runner，不安装服务或上传 Unity 许可证。
- **CI 执行器**固定使用 [Demo `285e4c5`](https://github.com/gonglei007/GGFramework-Demo/tree/285e4c50eb0d8df8690527396999ea7cc7ee8d45/tools/ci)。[本地复现与报告说明](https://github.com/gonglei007/GGFramework-Demo/blob/285e4c50eb0d8df8690527396999ea7cc7ee8d45/tools/ci/README.md)与该版本对应。契约检查通过后，仍需核对目标提交的 Unity 作业及报告。
