# GGHotUpdate、GGLua 与发布工具

**preview.14 预发布版**　[回退预检、候选修复、确认超时和 CDN 深度检查](protected-release.md#preview14-投产检查)。核心、Editor 和所选适配器请统一使用 0.1.0-preview.14。

**preview.13** 加强不可逆加载失败隔离、稳定版授权续签、候选自愈和历史主包契约校验。联调前阅读[升级与故障演练](protected-release.md#preview13-升级前检查)。

[preview.14 预发布版 · 可选运行时、签名契约与跨重启回滚](runtime-adapters.md)。下文 preview.10 标签仍为历史发布示例。

[热更新交互架构图](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html) · [文件校验失败](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#digest) · [Lua 候选虚拟机加载失败](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#syntax) · [Demo 验证步骤](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/hot-release.md)

## I4-01 下载前审核

本节对应 preview.12 之后的源码，旧标签没有 `ReviewPlan`。安装时将运行时、Editor 及所选适配器固定在同一提交。[Demo 启动示例](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/hot-release.md)使用同一份计划决定是否清理。

```csharp
var options = new UpdateOptions { ReserveBytes = 16L * 1024 * 1024 };
options.ReviewPlan = (plan, token) =>
{
    token.ThrowIfCancellationRequested();
    var choice = plan.ShortfallBytes == 0 ? PlanDecision.Proceed
        : plan.ReclaimableBytes >= plan.ShortfallBytes ? PlanDecision.CleanRetiredAndProceed
        : PlanDecision.Decline;
    return Task.FromResult(choice);
};
var status = await manager.UpdateAsync(endpoint, options, cancellationToken);
```

仅在需要准备安装时回调。描述符与各组清单已校验，尚未请求资源正文。直接复用当前版本或已入队版本时不会触发。旧的 `Confirm` 仍只在有缺失对象时调用，任一拒绝均返回 `Declined`。未设置审核时保留原有兼容路径。启用审核要求清单和所选压缩包都有明确长度。

| 计划字段 | 读法 |
| --- | --- |
| `Files` | 按组和相对路径对比已验证的安装清单。区分新增、修改、未变、移除，来源另列已有文件、缓存、散文件或压缩包。首次安装或基线未通过校验时按新增计算。移除仅表示新目录不再复制该路径。 |
| `MissingObjects / DownloadBytes` | 缺失对象按摘要去重。首选传输量扣除可续传前缀，不含清单、重试、压缩包降级或源站忽略 Range 带来的额外流量。 |
| `RequiredBytes` | 新增空间预算为完整安装副本（别名逐路径计算）+ 暂存对象及压缩包增量 + `ReserveBytes`。解压与安装错峰，复用较大的工作空间。预留量应覆盖目录、元数据、文件系统分配等开销。已安装版占用已反映在剩余空间中。 |
| `AvailableBytes / ShortfallBytes` | 以缓存所在卷实际余量计算缺口。等待策略或确认后复测。容量不足抛出 `IOException`，不发起正文请求。 |
| `Retired / ReclaimableBytes` | 只列出可回收的安装目录 ID 和逻辑字节估计。单组客户端、未确认或仅内存恢复的版本不提供提前清理。 |

只有显式选择 `CleanRetiredAndProceed` 才在本轮传输前清理审核过的目录。写锁下复核内存、主记录和镜像的活动、上一版及排队指针，跳过未完成、非自有、有链接或大小变化的目录。不能读取指针时停止清理。清理后按实测余量决定能否继续，已清理的退役目录不会因后续取消而恢复。正常启动的中断恢复及健康提交后的旧版回收仍独立执行。GGNetwork 继续负责传输，取消后等待写入结束并清理本次候选，已验证的缓存和可续传前缀按缓存策略保留。

## preview.12 远端验收

2026-12-30，Windows / Unity 6000.7.0f1。`main` 上两次 Unity Regression 均通过，`results.json` 中的两个阶段均无跳过项。发布工具和共享 CI 的测试在 Unity 之外运行。

| GitHub Actions | Edit Mode | Play Mode | 发布工具 | 共享 CI |
| --- | ---: | ---: | ---: | ---: |
| [9af2ff8 · 运行时与测试](https://github.com/gonglei007/GGFramework-GGResource/actions/runs/52761985709) | 56/56 | 3/3 | 44/44 | 7/7 |
| [26d6029 · 四个包的标签提交](https://github.com/gonglei007/GGFramework-GGResource/actions/runs/52762169901) | 56/56 | 3/3 | 44/44 | 7/7 |

[四个安装标签](runtime-adapters.md)均指向 [26d6029](https://github.com/gonglei007/GGFramework-GGResource/commit/26d6029806ea2dcaa7d2e594a51c9f4e64e882c0)。发布工具覆盖授权与目标不匹配、重复轮询 100 次不重复入队、授权过期后续签等边界。

[Demo f6bb8c9 的集成回归](https://github.com/gonglei007/GGFramework-Demo/actions/runs/52763531967)单独验证了运行时组合。Windows 下 ToLua 脚本奖励为 7 → 14 → 7，纯资源工程的金币为 10 → 20 → 10，HybridCLR 在重启后切换或回滚，入口异常后能离线恢复已确认的 v1。三种 Android ARM64 APK 均通过构建和静态检查，设备安装、冷启动、断网与强杀恢复待验。

## preview.10 预发布版

运行时与 Editor 同步为 `0.1.0-preview.10`。用相邻 Demo 的 `python tools/pack-hot-update.py --use-local-hot-update` 打包验证。两个包需同时升级，授权格式、安全日志版本、旧安装目录和 Transport 依赖均保持不变。请按[安装示例](#upm-安装与版本兼容)引用两个 preview.10 Git 标签。

- `UpdateStatus.NoUsableRelease` 追加在枚举末尾。在可信在线决定下，本机禁用目标且没有可用 Active 和可选稳定版时，宿主应检查回退策略，进入包内救援或显示修复入口。原先仅处理异常的调用方应显式处理这个结果。
- 灰度未命中仍返回 `Declined`。当前版本与签名 stable 的描述完全一致且授权复验通过时，只更新安装目录中的 `.grant`。不会因此将临时运行版本提升为磁盘首选。
- 已证明内容损坏的选择记录不再仅凭历史健康标识入选。新候选尚未确认时保留退役目录，后续成功加载健康版本再清理。
- [受保护环境的操作顺序](protected-release.md#preview10-故障处置)说明如何区分可修复的选择记录损坏、存储异常和安全日志损坏。业务 VM 的执行预算由宿主实现，框架捕获确定性内容错误并保持提交边界。

## preview.9 预发布版

GGHotUpdate 和 GGHotUpdate.Editor 在 `0.1.0-preview.9` 引入下列能力。

[生产保护手册](protected-release.md#preview9-稳定版分流与上线验收)包含双版本授权、最低剩余有效期、包内文件布局、边缘复核与故障矩阵。接入时先更新客户端再启用稳定版分流，旧客户端无法识别新安装所需的稳定版。

| 场景 | 行为 |
| --- | --- |
| 冷启动暂时无法创建旧运行时 | 在已提交指针中按持久化健康记录保留回滚目标。恢复时仍全量验证 |
| 先 RestoreAsync 再 UpdateAsync | 首次在线请求之前暂停当前待确认版本的启动计数，结束时若仍交还同一实例则重新登记 |
| 相同镜像根路径内出现两个不同的 404 | 15 秒窗口内触发 30 秒降级。首次缺件立即切换到其他镜像。窗口按下载会话独立计算 |
| 版本文件可加载但 Lua 规则不能执行 | 在 prepare 返回前对隔离 VM 运行无副作用的业务检查。抛出 InvalidDataException 时保留旧选择 |

## preview.8 预发布版

运行时和编辑器包同步至 `0.1.0-preview.8`。请按[安装示例](#upm-安装与版本兼容)同时引用两个 Git 标签。发布历史升级、启用联网限制及故障处置见[生产保护手册](protected-release.md#preview8-上线与故障恢复)。

每次下载会话独立跟踪镜像根地址。遇到超时、408、429、5xx 或需要丢弃残片的校验错误，将该镜像的优先级降低 30 秒。健康镜像优先，所有备选仍然失败时可回试降级节点。冷却结束后优先路由可再次探测。preview.8 的 404 仅对当前对象换源，preview.9 会对短时间内多个不同路径的缺件降级，401 和 403 立即中止。相同散文件摘要仍合并为一个任务。基础请求重试使用 `RetryBudget`，换源单独使用 `MirrorSwitchBudget`，默认分别为 16 和 32。两个预算和会话截止时间共同限制请求，进度和 transfer 事件分别提供 Retries 与 MirrorSwitches。

### 双镜像验收

在同级目录准备 GGFramework-GGNetwork 与 .NET SDK 8+，从 GGResource 根执行以下命令。脚本编译实际的下载器和 RangeTransport，以本机 HTTP/1.1 服务提供故障主镜像和健康备源。版本集只使用一组小文件，用 .NET 字段序列化器代替 Unity JSON。签名与真实 Lua 由其他用例覆盖。

```sh
python -B Tools/HotUpdate/verify_mirrors.py --files 1000
python -B Tools/HotUpdate/verify_mirrors.py --files 1000 --status 404
python -B Tools/HotUpdate/verify_mirrors.py --files 1000 --short --concurrency 2
```

前两项默认并发 4 并复用连接，分别模拟持续 503 和持续 404。第三项显式关闭连接并持续返回 503。期望安装完成，默认会话换源次数不超过 32。理想情况下仅首个清单换源一次。若备用源本身也反复断流，两个全局预算仍可能耗尽，客户端会保留旧版。发布前应分别测试真实 CDN 的连接复用、关闭和网络中断。首次本机 HTTP/1.0 隐式断开试验曾在数百个文件后耗尽预算，不能将 HTTP/1.1 通过结果外推到所有代理或设备。

## preview.7 启动恢复与撤回

上一版 GGHotUpdate 与 GGHotUpdate.Editor 的版本为 `0.1.0-preview.7`。Transport 仍为 preview.6，Versioning 仍为 preview.1。接入、日志升级、断网与紧急撤回的故障处理见[生产保护手册](protected-release.md#preview7-启动与恢复)。可按[安装示例](#upm-安装与版本兼容)同时升级。

- 同一次启动先恢复 v1 再进入 v2 工厂，各版本独立累计未确认次数。v2 达到阈值后禁止再次进入工厂。
- v1、v2 依次确认后撤回 v2，安装 v3 时保留仍有效的 v1。只有重新验签、完整性校验及业务授权均通过才能执行。
- 使用更高序号给完全相同的版本集续签，只原子更新授权文件。清单、组、兼容信息或镜像发生变化时仍执行原有校验及安装流程。
- 发布工具与 Editor 保留版本集名 `current` 和 `protected`，不区分大小写。

## preview.6 生产保护

preview.6 引入以下生产保护能力。新接入可参考[受保护发布与启动自救](protected-release.md)，包括签名命令、发布分桶、紧急撤回、跨进程启动确认、监控事件和预发验收。普通入口保留双向回滚，生产模式需要显式传入 ReleaseProtection，并使用独立的持久化目录与 protected.json。

本版同时修复断点空间重复预留、主备恢复后过期目录滞留、版本集兼容范围无交集和散文件来源耗尽后继续派发的问题。普通和受保护模式均生效。

## preview.5 可靠性与迁移

preview.5 的运行时和编辑器包均为 `0.1.0-preview.5`，沿用 Transport `0.1.0-preview.6` 和 Versioning `0.1.0-preview.1`。在 Unity 里请按[安装示例](#upm-安装与版本兼容)同时升级两个包。切勿将开发归档与旧版编辑器混用。

### 统一热更新架构图

发布端用一份版本集清单指定哪些分组一起生效。冷启动先由 [ReleaseSetStore](../HotUpdate/Runtime/ReleaseSet.cs) 核对目录引用，再由 [HotUpdateManager](../HotUpdate/Runtime/HotUpdateManager.cs) 恢复运行时。需要换版时，三组候选通过校验并提交主记录后才一起切换。

[![GGHotUpdate preview.5 统一热更新架构图，从分组发布、候选目录清理到整套提交](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.png)](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.png)

[高清 PNG](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.png) · [SVG 源文件](https://github.com/gonglei007/GGFramework-Docs/blob/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-architecture-preview5.svg) · [演示候选目录清理](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#cleanup) · [对照备份不可读](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#defer)

### 热更新原理图

图中从 v1 升级到 v2 后，再模拟 v2 暂时不可用。对照运行时和磁盘首选两列，观察主记录写入失败与仅备份失败的区别。129 KiB 是交互页中扣除缓存与断点后的示例计划量。

[![GGHotUpdate preview.5 热更新原理图，对照 v1 升级到 v2、临时回退和回滚持久化](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.png)](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.png)

[高清 PNG](https://raw.githubusercontent.com/gonglei007/GGFramework-Docs/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.png) · [SVG 源文件](https://github.com/gonglei007/GGFramework-Docs/blob/d78b05f6dea1c02ef80607a8ef3630d7fa8e67b9/images/hot-update-principle-preview5.svg) · [演示临时回退](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#fallback) · [演示回滚持久化](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#persist)

### 离线回退与在线确认

假设选择记录为 v2 / v1。临时 I/O 故障或宿主拒绝 v2 时，允许本次离线运行 v1，并保留原选择记录。此时 `IsMemoryOnly` 为真。

- 仅离线恢复时，下次启动仍优先复验 v2。
- 服务器已切到 v1 且版本集 ID、分组版本和摘要均匹配时，`UpdateAsync` 复用已加载的 v1，重新验证文件和授权，原子替换主记录后才返回 `Current`。成功后连续离线重启均选择 v1。
- 写主记录失败会抛出异常，保留运行时和内存回退状态，在 `PersistenceError` 记录错误。存储恢复后可重试。主记录已提交时，备份写入失败只记入 `PersistenceError`。

### 进程中断与目录回收

在写入任何载荷前，版本集管理器先在候选目录写入 `.gg-owned`、`.gg-pending`。冷启动取得写租约后、下载空间预检前，读取主记录、备份及内存中的当前和上一套指针。仅清理两枚标记都与目录 ID 一致、未被上述指针引用且不是重解析点的候选目录。记录损坏或无法读取时推迟清理，检查 `LastCleanupError`。成功提交并刷新备份后，清除当前目录的待提交标记，再回收已过期的受管版本。旧版无标记残留需由宿主核实归属，禁止直接清空整个版本库。

### 混合发布

旧分组可与新分组组合。上传前比对描述符时，`archiveBytes` 和 `deltaBytes` 缺失按 0 处理，`deltaFrom` 和 `deltaSha256` 缺失或为 null 按空串处理。非零长度、基线、摘要、镜像、客户端兼容列表及未知字段仍逐项比较，拒绝改写已发布的内容。

在仓库根目录运行 `python -B -m unittest discover -s Tools/HotUpdate -v`。需要 Python 3.10+ 和 .NET SDK 8+。测试以独立进程退出模拟复制、准备主记录、原子替换及镜像完成四个边界，使用真实版本库存储实现和简化 JSON 适配器。Unity、ToLua 和 AssetBundle 另由 Demo 回归验证。

## 下载与恢复

单组 `UpdateClient` 和版本集 `HotUpdateManager<T>` 共用同一个下载器。Windows 和 Android 使用流式 HTTP 传输，支持 HTTPS 及测试用的回环 HTTP。旧版 FileDownloadClient 仍独立可用。

### 一次更新的顺序

1. 从 Unity 主线程发起更新。先检查版本、授权和已安装内容，逐组读取并核对清单。后台线程计算摘要，比较当前目录、种子文件和缓存。相同 SHA-256 的散文件合并为一次请求。
2. 分组比较缺失文件的剩余字节数、全量 ZIP 和与当前组版本匹配的增量 ZIP。相同成本优先散文件，已有部分文件且旧清单缺少 ZIP 长度时优先散文件。正常升级无需开启 `PreferFullArchive`。此开关用于主动选择完整 ZIP 的兼容场景。
3. 按安装副本、缺失对象、归档及保留空间预检磁盘。需要下载时仅调用一次 `Confirm(去重后的文件数, 计划传输字节, token)`。返回 false 时保留当前版本。已知长度会扣除可续传前缀，未知总量为 -1。估算未计入重试或解压失败后的补传，不能当作流量上限。
4. 归档依次处理，避免两个解压任务同时发布同一个对象。只提取清单列出的缺失文件，检查解压长度和每个文件的摘要。归档不完整、损坏或网络获取失败时并发补齐散文件。授权失败和本地写入错误会中止更新。
5. 复制到独立候选目录。下载、文件摘要、解压、复制与安装校验在后台执行。业务校验、候选运行时构造和提交前授权仍由宿主控制。任何组失败均不切换，所有组成功后一次提交。取消时等待在途任务退出后再释放目录。

### 断点、重试与空间

| 选项 | 默认值 | 行为 |
| --- | --- | --- |
| `Concurrency` | 4 | 1 至 32 个工作任务，跨组共享。实际连接数也受平台和源站限制 |
| `TimeoutSeconds` | 30 秒 | 元数据请求总时限。载荷请求从发起时开始计时，每收到一块数据刷新无进展时限 |
| `SessionTimeoutSeconds` | 1800 秒 | 从创建下载器到候选准备结束共享的期限，覆盖描述符、清单、用户确认、重试与复制。超时按 `IOException` 报告，内部异常为 `TimeoutException`。外部取消保留取消语义 |
| `AdaptiveConcurrency` | true | 载荷遇到瞬时网络错误时将后续并发上限减半，最低为 1。连续成功 4 次后逐步加回一个名额，最高为 `Concurrency` |
| `Retries` / `RetryBudget` | 2 / 16 | 每个对象最多重走两轮镜像。描述符、清单、ZIP 和散文件共享整次更新的追加请求预算，换镜像也计数 |
| `MetadataBytes` | 8 MiB | 每份入口或清单的上限 |
| `MaxBytes` / `MaxSetBytes` | 4 / 8 GiB | 单组及整套安装大小上限，传输和解压时另检查每项长度 |
| `ReserveBytes` | 16 MiB | 预检时保留。Android 用 StatFs，宿主可通过 `AvailableBytes` 指定实际存储卷的可用字节 |
| `CacheBytes` | 512 MiB | 单独限制已验证的 .blob。设为 0 同时禁用跨次保留断点 |
| `PartialCacheBytes` | 4 GiB | 按最后写入时间优先保留 .part。设为 0 仅禁用跨次续传。两类缓存分别在开始和结束时裁剪，传输中的峰值可能更高 |

会话超时是协作式取消。宿主的 `Confirm` 应响应传入的令牌，避免弹窗一直占用写租约。同步业务回调、运行时构造及最终提交并不受一个强制中断计时器控制。移动端应按磁盘预算配置两类缓存、保留空间和下载期限。

同一 SHA-256 的散文件跨分组合并请求。首选路径在镜像未命中时，其余分组提供的同摘要路径也可作为来源，共享追加请求预算。任何 401/403 都中断整次调度，取消并等待在途请求退出，保留原始异常及当前运行时。取消无法收回已经发送的请求。

- 只有已知长度且有 SHA-256 的对象能续传。私有目录 `.downloads` 按摘要保存 `.part` 与 `.blob`。重新打开管理器仍可用同一路径续传。206 必须精确覆盖剩余区间，200 从头覆盖，416 或分段信息冲突则丢弃断点。无论是否跨镜像，完整摘要通过前都不可复用。命中缓存时再次检查长度和摘要，安装副本与缓存物理隔离。
- 401/403 立即中止，404 优先换镜像。超时、连接错误、408、429 和 5xx 可切换镜像，重新开始一轮前指数退避并加入抖动。有效的 Retry-After 超过 `TimeoutSeconds`时停止该轮重试。网络和摘要错误共用预算。响应头超过声明长度时拒收，未知长度也按实际流入的块检查。
- 新版本集目录只有在框架持有标记、选择记录和备份写入成功且不再属于当前或回滚版本时才回收。迁移自旧版的未标记目录由宿主另行管理。缓存丢失只会导致重新下载。
- 发布工具将 `archiveBytes`、`deltaFrom`、`deltaBytes`、`deltaSha256` 随描述符发布。上传器在切换入口前验证并上传声明的归档。CDN 应保留原始字节、支持 HTTP Range，并在所有镜像部署相同的不可变内容。即使不支持 Range 也可返回完整 200 响应。

### 显示下载进度

```csharp
var options = new UpdateOptions
{
    Concurrency = 4,
    Confirm = (count, bytes, token) => ShowDownloadDialogAsync(count, bytes, token),
    TransferProgress = p => ShowTransfer(p.ReceivedBytes, p.RemainingBytes,
        p.BytesPerSecond, p.SecondsRemaining, p.ActiveRequests, p.Retries)
};
var status = await manager.UpdateAsync(endpoint, options, token);
```

示例中的两个 UI 方法由宿主提供。在 Unity 主线程调用时，进度在入口、传输期间约每 100 ms 及成功结束时回调。`PlannedBytes` 是确认时的估算，`ReceivedBytes` 是本轮实际接收的载荷，包含重传，不含清单。速度为本轮平均值，剩余秒数无法估算时为 null。下载结束后仍须等待更新结果再切换界面。

## preview.3 启动恢复与授权

以下恢复规则自 preview.3 起生效。线上总清单、分组清单及单组客户端协议保持兼容。客户端升级后沿用原来的持久化根目录，传入**新客户端版本**。业务必须在候选工厂中完成数据、资源和脚本的组合校验。

```csharp
using var manager = new HotUpdateManager<GameContent>(root, clientVersion,
    new[] { "table", "bundle", "asset" }, PrepareGameContentAsync, IsTrustedGroup);
bool restored = await manager.RestoreAsync(token);
if (manager.RecoveryError != null) LogRecovery(manager.RecoveryError);
// 即使 restored 为 false，也可以继续检查远端。只需在线更新时可直接调用 UpdateAsync。
var status = await manager.UpdateAsync(endpoint, options, token);
var current = manager.Active;
if (current == null) ShowRepairOrBuiltInContent();
else ShowLobby(current.Runtime);
```

示例中的业务方法由宿主实现。管理器生命周期要覆盖所有读取者。网络异常和取消仍会向调用者抛出，宿主应在捕获网络错误后检查 `Active`，有可用版本时按业务策略进入离线模式。不要把取消当成损坏。没有任何可用版本时由宿主选择内置内容、重试或修复界面。

| 情形 | 恢复或提交行为 |
| --- | --- |
| 第一次运行或没有可恢复的本地版本 | `RestoreAsync` 返回 false。无缓存时 `RecoveryError` 为空。当前与上一套都失败时可通过 `AggregateException` 查看两个原因。`UpdateAsync` 继续获取总清单，安装成功后不把失效版本留作回滚目标 |
| 升级 APK 后缓存不兼容 | 逐套检查要求的分组和客户端范围。未通过的版本不会进入工厂。若远端也不兼容，返回 `Incompatible`，不会凭空创建运行时 |
| 主选择记录缺失、截断或校验失败 | 读取同目录的 `release-selection.json.bak`，重新校验目录、文件、兼容性、授权及运行时，成功后修复主记录。两份都失效时不扫描目录，避免误激活未提交的候选 |
| 当前内容永久损坏、上一套有效 | 整套回退，剔除已损坏的指针。修复写入失败时仍可使用通过检查的运行时，`IsMemoryOnly` 为 true，`PersistenceError` 记录失败原因。下次冷启动重新尝试 |
| 临时读失败、访问受限或策略拒绝 | 可临时使用获准的上一套，标记 `IsMemoryOnly`，磁盘选择保持不变。下次重开重新验证原选择。内容校验失败请用 `InvalidDataException` 表示，临时文件故障请保留 `IOException` |
| 在线安装或显式回滚 | 必须持久化主记录后才切换 `Active`。写入失败抛出异常并释放候选。成功后才刷新镜像，镜像写失败记入 `PersistenceError`，主提交仍然有效 |

**选择记录与迁移**　新记录的校验和覆盖当前及上一套的目录 ID 和目录清单摘要。写入临时文件并刷新后在同一文件系统内替换。主记录是提交点，备份是最近一次成功写出的镜像。两次写之间发生中断，主记录优先。成功恢复主记录时会补建或刷新镜像，包括只有一份且没有校验和的 preview.2 记录。若旧记录已经损坏且还没有备份，需联网重装。安装或修复均需能取得单写者租约，磁盘完全不可访问时无法保证启动。

**授权的生效范围**　优先在创建管理器时传入 `Func<ReleaseInfo, bool>`。该策略与最近一次非空的 `UpdateOptions.Authorize` 同时生效。后者在本次更新的本地恢复前生效，同一实例后续回滚也会沿用。重启时需要重新提供策略。回调应只读、无副作用，允许重复调用。远端在下载前检查，所有新激活在构建运行时之前和提交之前复查，任一组拒绝即拒绝整套。已运行的对象不会因策略变化自动退出，需宿主安排安全切换。文件摘要和本地记录校验和仅用于检测损坏，发布者信任仍由宿主配置。

## 跨分组版本集

GGHotUpdate 和 GGHotUpdate.Editor 从 `0.1.0-preview.2` 起支持跨组更新，GGLua 仍使用已发布的 preview.1。版本集要求所有分组共同准备、共同提交。单组 `UpdateClient`、原有发布目录和 Lua 补丁 API 继续可用。

```mermaid
flowchart TD
    P[ReleasePublisher.PublishSet] --> M[release-sets/current.json]
    M --> H[HotUpdateManager.UpdateAsync]
    H --> T[table 配置]
    H --> B[bundle 二进制资源]
    H --> L[asset 脚本]
    T --> V[同一候选目录下校验内容并创建运行时]
    B --> V
    L --> V
    V -->|全部成功| S[原子替换 release-selection.json]
    S --> A[切换 Active 后释放旧运行时]
    V -->|失败或取消| K[保留旧选择与运行时]
    R[RollbackAsync 校验上一套并重建运行时] --> S
```

### 构建和发布

先用 `ReleasePublisher.Publish` 生成各组的不可变目录，随后锁定一组兼容的版本。分组的版本号可以不同。版本集客户端只读取一个总入口，单组的 `current.json` 不参与选择。

```csharp
ReleasePublisher.PublishSet(output, "season-2", new Dictionary<string, string>
{
    ["table"] = "v2", ["bundle"] = "v7", ["asset"] = "v3"
});
// 需要服务端回滚时，重新选择已存在且完整的版本集。
ReleasePublisher.RollbackSet(output, "season-1");
```

`python Tools/HotUpdate/publish.py Build/Releases release-sets season-2 https://origin.example.com/game` 会在本地核对每组清单、摘要和内容。加 `--apply` 才会上传。所有不可变对象上传并回读成功后，工具通过 ETag 条件写入 `release-sets/current.json`。远端回滚时指定之前的版本集。生产环境使用可信 HTTPS 入口。摘要用于校验内容完整性，不能代替发布者认证。

### 运行时接入

```csharp
using var manager = new HotUpdateManager<GameContent>(root, "1.2.3",
    new[] { "table", "bundle", "asset" }, PrepareGameContentAsync);
await manager.RestoreAsync(token);
var status = await manager.UpdateAsync(endpoint, new UpdateOptions(), token);
var current = manager.Active;
// 业务需要撤回时调用 await manager.RollbackAsync(token)。
```

| 机制 | 宿主职责 | 兼容边界 |
| --- | --- | --- |
| 分组下载、增量复用、ZIP 回退和 SHA-256 | 选择服务端地址、分组、兼容版本和信任策略 | 旧 MD5 仅用于单组迁移。版本集要求 SHA-256，同时限制单组和整套安装大小 |
| `ReleaseView` 和候选工厂 | 从 `DirectoryFor(group)` 读取数据，解析表、检查 Bundle 依赖、加载新 VM 并检查函数。失败时清理半成品 | 工厂返回新的 `IDisposable`，提交前不能修改业务全局状态 |
| 一次发布 `Active` | 同一次读取使用同一个 `Active`，切换后不再借用旧对象 | 成功后才释放旧实例。清理异常记录在 `LastCleanupError`，不改变已提交结果 |
| 整套恢复与显式回滚 | 在 Unity 主线程持有管理器。取消操作后先等待任务结束，再 Dispose | 同一路径只允许一个管理器写入。恢复时复验每个文件的摘要和完整运行时，失败时尝试上一套 |

目录由管理器独占。每套数据位于独立目录，主记录 `release-selection.json` 指向当前和上一套，校验通过后在同一文件系统上替换。手动回滚离线重建上一套，成功后交换两套选择。失败时保留原选择。恢复失败的损坏版本不会再被选为回滚目标。管理器清理本次失败的候选目录，preview.4 还会在成功提交及备份后回收带有框架标记的过期目录。使用方需预留磁盘空间。该机制不撤销业务代码已产生的网络请求或存档写入。

## UPM 安装与版本兼容

配套 [Transport 0.1.0-preview.6](https://github.com/gonglei007/GGFramework-GGNetwork/releases/tag/transport-v0.1.0-preview.6)。Demo 通过 UPM Git 标签直接引用运行时、编辑器包和 Transport 的发布版本。

已发布的 Unity 6000.7 安装示例使用 GGHotUpdate 和 GGHotUpdate.Editor 的 `0.1.0-preview.10` 及 GGLua 的 `0.1.0-preview.1`。三个包均提供 Git 标签和离线 UPM 附件。原有单组客户端仍可使用 [preview.1](https://github.com/gonglei007/GGFramework-GGResource/commit/d97ea7c9b07ff9c4986b860cd9be0573340a65f5)，跨组客户端需同时升级运行时和发布工具。

[GGHotUpdate 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-v0.1.0-preview.10) · [GGLua 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/lua-v0.1.0-preview.1) · [GGHotUpdate.Editor 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-editor-v0.1.0-preview.10)

将下面的依赖合入项目 `Packages/manifest.json`，保留其余包。只使用 GGLua 时可单独安装。GGHotUpdate.Editor 需要 GGHotUpdate，后者需要显式提供 Transport 和 Versioning 的 Git 来源。可对照 [Demo 清单](https://github.com/gonglei007/GGFramework-Demo/blob/main/unity_project/Packages/manifest.json) 与 [依赖锁](https://github.com/gonglei007/GGFramework-Demo/blob/main/unity_project/Packages/packages-lock.json)。

```json
{
  "dependencies": {
    "com.gonglei.ggframework.ggresource.versioning": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.versioning#fb82f48dd87934ad800cc98716f3bf1b920df46a",
    "com.gonglei.ggframework.ggnetwork.transport": "https://github.com/gonglei007/GGFramework-GGNetwork.git?path=/Transport#transport-v0.1.0-preview.6",
    "com.gonglei.ggframework.gghotupdate": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate#hotupdate-v0.1.0-preview.10",
    "com.gonglei.ggframework.gglua": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/Lua#lua-v0.1.0-preview.1",
    "com.gonglei.ggframework.gghotupdate.editor": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate.Editor#hotupdate-editor-v0.1.0-preview.10"
  }
}
```

| 组装位置 | 职责 |
| --- | --- |
| GGHotUpdate | 依赖 GGNetwork Transport 与 GGResource Versioning。检查入口、比对内容、下载、解压、校验、激活和重启回退 |
| GGLua | 无引擎绑定依赖。按类注册脚本，懒加载，查找和调用补丁，管理候选虚拟机及其所有权 |
| GGHotUpdate.Editor | 从成品目录构建全量快照、增量 ZIP、删除列表、完整数据表 ZIP 和版本入口。只在 Editor 编译 |
| 宿主 | 选择语言、分支、渠道、版本、登录服务、用户确认和下载策略，提供 ToLua 或其他解释器、桥接代码和业务校验 |
| 发布机 | 用 `Tools/HotUpdate/publish.py` 向支持条件写入的静态源站上传版本，回读成功后切换入口 |

## 运行时

在 Unity 主线程调用。每个组使用独立的版本目录，按项目需要将下列步骤放进 GGClient 的 StartupStage。界面用 Progress 更新阶段和文件数，Confirm 接收缺失文件数和未压缩字节数，旧清单未提供尺寸时为 -1。取消或失败时调用方可读取之前的版本并决定是否进大厅。需要多组同时切换时，使用上文的 HotUpdateManager。

```csharp
using GGFramework.GGHotUpdate;

var tables = new UpdateClient(Application.persistentDataPath + "/releases", "table");
var options = new UpdateOptions {
    Retries = 2,
    TimeoutSeconds = 30,
    Progress = (stage, done, total) => Debug.Log($"{stage} {done}/{total}"),
    ValidateContent = (version, directory) => ValidateTables(directory)
};
var result = await tables.UpdateAsync(new Uri(baseUrl + "/table/current.json"),
    Application.version, options, cancellationToken);
if (result.Status == UpdateStatus.Installed || result.Status == UpdateStatus.Current)
    LoadTables(result.Directory);
```

`ValidateTables` 和 `LoadTables` 是项目提供的函数。验证阶段只读暂存目录，失败时抛出异常。安装后从 `result.Directory` 读文件，重启时从 `ReadActive()?.DirectoryPath` 下的 `content/` 读。旧的业务目录和旧版号文件不会被覆盖。可将只读、可信的旧目录传给 `SeedDirectory`，首次安装按实际内容复用。目录由宿主管理，当前版和上一版之外的历史目录应等所有读取者释放后再按项目策略回收。

### WJSanGuo2 兼容

- 静态入口发 GET。传入第五个参数 `HotfixQuery` 时对指定的 GetHotfixInfo 路由发 JSON POST，字段为 `deviceId/channel/version/platform/group/clientLang/branch`。版本和组必须与客户端实例匹配。项目专属签名、路由封装和设备信息来源仍由接入方提供。
- 识别 `code=200`、`data.plistName`、`enableClientVersions`、`version`、`dataUrlList`、`tablesMD5`，三段版本逐段匹配通配符。按顺序尝试镜像。客户端支持 HTTPS 和回环 HTTP，旧 HTTP 源站需要在接入层升级。默认使用 SHA-256，旧版 `/路径|MD5[|长度]` 需显式打开 `AllowLegacyMd5`，只用于可信的历史内容迁移。旧表组在首次多文件安装时可尝试 `achieve.zip`，解压或校验失败逐文件补齐。缺少清单摘要的旧格式不能验证发布者，Lua 内容应使用可信入口及独立校验策略。
- 每次获取清单并比对文件内容，修复同版本、同长度的损坏。校验后用 BundleVersionStore 整组切换，未列入新清单的文件留在旧快照。重启检查继承 Version Store 的清单和文件尺寸规则。新版本只允许非空普通文件，路径使用正斜线。每组只允许一个写入者。
- 可用 `Authorize` 校验发布策略，例如对照受信任配置中的清单摘要。摘要本身不能证明来源。激活前会在后台校验内容。业务工厂、UI 和提交仍需评估主线程耗时。

### Lua 适配

实现 `ILuaRuntime.Load/HasFunction/Call`，路径相对已验证的内容目录。用 `LuaPatches.AddHotfixLuaFile("Reward", "Hotfix/Reward_HF.lua")` 注册，通过 `HasPatch("Reward","Grant")` 判断后调用 `CallPatch`，没有补丁就执行原 C# 方法。沿用 `Reward_HF.Grant` 和首返回值约定。每个 VM 的每个文件只加载一次。宿主可在 ValidateContent 中先检查 Lua，再用 `LuaPatchSession<T>.Activate` 创建新 VM 注册并检查所需函数，失败时原 VM 保持可用。文件选择与内存 VM 是两个独立步骤。

Demo 的 `LuaInject` 兼容旧生成绑定，`ReleaseExercise` 以原有 ToLua 插件实际执行数值示例。包不附带原游戏业务脚本、第三方原生库或自动改写任意 C# 方法的工具。接入其他项目时要保留相应的 C# 补丁调用点和平台绑定。

## 构建、发布和回滚

多组项目建议从 [JSON 发布配置与 Release Manager](release-manager.md) 开始。该入口从当前版本集选取差异基线，支持复用指定快照。以下单组构建方式继续可用。

输入示例，source 仅存放准备发布的文件，Bundle 可先由 Unity BuildPipeline 构建。output 必须在 source 外面。每次构建使用新的 version。

```json
{
  "source": "Build/Input/Tables",
  "output": "Build/Releases",
  "group": "table",
  "version": "v2",
  "clients": ["1.2.*"],
  "zip": true
}
```

1. 使用菜单 **GGFramework → Hot Update → Publish release from JSON**，或 Unity 参数 `-batchmode -quit -executeMethod GGFramework.GGHotUpdate.Editor.ReleasePublisher.Build -ggRelease config.json`。默认镜像地址相对组入口，也可传入已含版本目录的 `mirrors` 数组。Unity 生成的 .meta 会跳过。
2. `table/v2/` 存放完整内容、`files.txt`、`release.json`、`delta.zip`、`removed.txt` 以及选配的 `achieve.zip`。preview.4 可直接下载匹配的增量 ZIP，删除列表保留给构建系统。客户端从清单计算自身差异，可跨版本更新。局部重发可以重复上传同一份产物，不能覆盖同一版本的不同内容。
3. `python Tools/HotUpdate/publish.py Build/Releases table v2 https://origin.example.com/game` 默认只做本地校验。显式添加 `--apply` 才会上传。按需通过环境变量 `GG_RELEASE_TOKEN` 提供 Bearer 令牌。源站需支持 GET、PUT、If-None-Match、If-Match 和强 ETag。不可变对象逐个上传回读，最后更新 `table/current.json`，并对入口设置 no-cache。仅上传运行时需要的文件。源站和 CDN 的路径前缀须一致。
4. 本地使用 `ReleasePublisher.Rollback(output,"table","v1")`。远程回滚用同一发布命令选择之前的 v1。发布失败后如入口写入已发生，需先检查源站 current.json 再重试。具体 CDN 的刷新、预热、鉴权与渠道上线审批由发布环境配置。
5. `python -B Tools/HotUpdate/verify_origin.py ../GGFramework-Demo/unity_project/Assets/StreamingAssets/ShowcaseBundles/Releases` 用本地 HTTP 服务验证真实构建产物，包含模拟上传中断及回滚。
