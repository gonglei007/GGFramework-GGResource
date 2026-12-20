# Groups 生命周期审查与独立验证

2026-12-20 · I1-01～03 · [包说明与升级方法](../GGResource/Packages/com.gonglei.ggframework.ggresource.groups/README.md) · [边界用例](../GGResource/Packages/com.gonglei.ggframework.ggresource.groups/Tests/Editor/GroupLifetimeTests.cs)

## 调用点与责任

审查基线为 [GGResource d28e6c2](https://github.com/gonglei007/GGFramework-GGResource/tree/d28e6c21ac586721bb97b6ee03a5be5f43c6508c) 和 [Demo 1e2bd5d 的锁文件](https://github.com/gonglei007/GGFramework-Demo/blob/1e2bd5db7ec4d8ec441646ac5b40fa1c0960bc1c/unity_project/Packages/packages-lock.json)。Demo 的 Groups 仍指向 preview.1 的提交 `747d8a0`。以下为当前调用和 I1-04 的迁移边界。

| 入口 | 当前持有及退出顺序 | 下一批检查 |
| --- | --- | --- |
| [本地 Resources](https://github.com/gonglei007/GGFramework-Demo/blob/1e2bd5db7ec4d8ec441646ac5b40fa1c0960bc1c/unity_project/Assets/FrameworkShowcase/ResourceGroups/FrameworkShowcase.LocalResources.cs) | `Find` 读取条目及引用数。首次成功或缓存命中各按名 Retain 一次，按钮逐次 Release。Reset 只重置请求，宿主退出 Dispose。复制的 TextAsset 归 Groups。 | 保留计数展示与缺失恢复。按名方式适用于不发生替换的固定键，跨替换改用独立句柄。 |
| [双组示例](https://github.com/gonglei007/GGFramework-Demo/blob/1e2bd5db7ec4d8ec441646ac5b40fa1c0960bc1c/unity_project/Assets/FrameworkShowcase/ResourceGroups/FrameworkShowcase.ResourceGroups.cs) | 两组各自 Add、Start。Find、FindBundle 核对条目隔离与共享对象。后端拥有原始 TextAsset，Put 移交运行时副本。先清大厅再清房间，最后关闭后端。 | 保留条目身份断言。即时对象查询可用 FindAsset，跨帧使用须有有效持有者。 |
| [配置商店](https://github.com/gonglei007/GGFramework-Demo/blob/1e2bd5db7ec4d8ec441646ac5b40fa1c0960bc1c/unity_project/Assets/FrameworkShowcase/FrameworkShowcase.Shop.cs) | 每个商品 Listen 并持有，宿主另行启动 Resources 协程，按代次检查后复制并 Put。换表和关页先使旧代次失效，再归还句柄并清组。无效表保留原图。 | 只用对象，可改用 AcquireAsset。取消等待不会停止协程，必须保留代次检查。 |
| [特效](https://github.com/gonglei007/GGFramework-Demo/blob/1e2bd5db7ec4d8ec441646ac5b40fa1c0960bc1c/unity_project/Assets/FrameworkShowcase/Effects/FrameworkShowcase.Effects.cs) | Listen 持有后启动批次。读取失败或无 Prefab 归还注册，成功交给 EffectPrefabLease。关闭时取消未决任务，卸场后关闭组。原 Prefab 属于 Resources。 | 可换用 AcquireAsset。测同步命中和异步关闭，保留预制体租约与场景释放顺序。 |
| [Loading 0.1.0](../GGResource/Packages/com.gonglei.ggframework.ggresource.loading/README.md) | Core 缓存管理对象，Groups 通过 Put(ownsAsset: false) 借用。目标解绑时取消 Listen，换组时清组。 | 保留原包声明的 Groups preview.1。完整工程使用嵌入的 preview.2 联测，避免重复销毁。 |
| [完整工程兼容层](../GGResource/Assets/Tests/EditMode/ResourceSystemTests.cs) | ResourceSystem 保留旧 GetResourceTable、ListenObject、AcquireObject、按名计数及 ClearObjects。旧版可变字典依赖条目元数据。 | 不移除兼容 API。独立包无需 Loxodon，旧工程资源路径不随本次发布切换。 |

## 实测边界

- 加载请求和消费者等待相互独立。取消一个等待者时，同键其他消费者仍能交付。失败或空结果时显式取消旧订阅再重试。只重置批次会保留等待。缓存同步命中、延迟回调抛错、回调内撤销另一份订阅均有独立测试。
- 在修复前的源码加入 12 例后，16 例中 4 例失败。回调内清组后旧条目计数仍为 1，Reset 未复位 loading，替换批次的旧完成可覆盖新 loading，清组后迟到的自有副本未销毁。修复后 16/16 通过。共享对象需等其他组也释放后再销毁。
- 多份句柄、重复释放、同名替换、按名称计数与句柄混用、退出后迟到对象与重复完成均有覆盖。保留旧语义，按名持有的旧条目在被替换后由清组回收。

## 复验方式

1. Unity 6000.7.0f1 新建独立工程。把 [固定旧接口宿主](../Tools/GroupsSmoke) 中的两个文件复制到 `Assets/Editor`。在 manifest 添加 `com.unity.test-framework` 1.6.0 和 Groups Git 地址，将 Groups 的完整包 ID 加入顶层 `testables` 数组。
2. 先用 `groups-v0.1.0-preview.1`，再用候选提交，最后切回旧标签。不清理 Library，不改宿主。每一步重新打开项目并跑 Edit Mode。另用空目录安装新标签验证首次解析。
3. 检查 packages-lock 中 Groups 的 source、hash 和缓存内 package.json，核对 Git 标签所指提交。预期旧版 4 个包测试加宿主 1 个，新版 16 个包测试加宿主 1 个。Git 标签解引用可用 `git ls-remote --tags origin "groups-v*"` 查看。
4. 干净克隆的完整 GGResource 工程另跑 Edit Mode 与 Play Mode。初始基线本地分别通过 47/47 和 3/3。合入 [Loading 基线](https://github.com/gonglei007/GGFramework-GGResource/commit/94e8900b8c82e3c4f984387419f0734648c69364) 后重新验证，Edit Mode 通过 51/51，Play Mode 通过 3/3。独立工程的 Edit Mode 与完整工程的 Play Mode 分开统计，Demo 双端升级验证属于 I1-04～06。
