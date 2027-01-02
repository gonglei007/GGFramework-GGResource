# 受保护热更新接入与值班手册

## preview.17 接入检查

本节适用于 0.1.0-preview.17 的核心、Editor、ToLua、HybridCLR 预发布包。宿主需重新构建，签名授权和分组内容格式沿用 preview.16。下方历史版本中的启动记账、清理时机和时延数据适用于各自的旧版本。

### 启动、授权与磁盘维护

1. 启动前写入失败计数所需的 pending 和启动 ID。工厂返回后先清除 pending，再执行完整校验、选择文件切换、镜像同步和本轮下载收尾。公开调用在交还运行时前重新写入同一个启动 ID。工厂内部崩溃和业务接管后的未确认退出仍计次。交接写入失败时管理器关闭运行时并抛错，检查 PersistenceError 和磁盘状态。
2. 严格模式在预检和异步工作完成后同步检查候选及回退基线的宿主授权、有效期和回退窗口。授权函数应无副作用。外部策略会并发变化时，设置 manager.AuthorizationRevision 读取单调修订号，在宿主线程串行应用策略。调用期间修订号改变会阻止此次提交。基线已被拒绝时会停止相应的 Active。捕获 IOException 或收到 RollbackUnavailable 后，先核实 Active 是否可用，再决定继续业务、重试或救援。不可卸载的 DLL 已载入时先退出进程。
3. 只有首屏读取配置、加载资源和调用业务入口通过后才 ConfirmHealthy。用户明确取消才用 AbandonStartup。受保护目录在空闲时由宿主 await manager.CleanRetiredAsync(token)。禁止启动未确认、仅内存恢复、镜像错误或其他操作进行中时清理。清理持有写租约，检查内存和主备选择中的 active、previous、queued，跳过外部目录、链接和未提交的下载。在目录之间可取消，单个递归删除完成后才能响应取消。清理失败记录 LastCleanupError，安排重试。原有空间不足时经 ReviewPlan 批准的清理和废弃下载恢复仍可执行。

### 业务判坏和事故回退

- 业务确定当前未确认版本有问题时，传入 Active.StartupAttemptId 和不含敏感信息的原因码，调用 ReportUnhealthyAndRollbackAsync。先写入本地隔离，关闭当前运行时，再检查已确认的 previous。RestartRequired 表示需重新启动，下一进程排除坏版后复验上一版。NoUsableRelease 表示暂时没有可确认的退路，检查占用、撤回、在线要求和包内救援。旧启动 ID、未保护或仅内存运行时返回 Declined。重复报告同一失败只重查可用性。持久化异常时停止业务，恢复存储后重试，不能假设已成功写入。隔离不会自动解除，修复内容使用新版本 ID。
- 值班指令调用 RollbackToAsync(expectedVersion, targetVersion, operationId, token)。操作 ID 由可信宿主生成，使用不超过 128 字符的发布标识符。同一指令重试必须使用同一个 ID。目标必须是通过校验的健康整套版本。立即模式返回 Installed 后仍要业务确认。延迟模式返回 NextLaunch 或 RestartRequired 后重新启动验证，服务端仍可覆盖本地排队。命中目标且无其他排队时返回 Current。错版、过期操作或未确认目标返回 Declined，内容损坏、授权过期和存储异常应捕获处理。选择文件和镜像保存已接受的命令，不能当作跨安装或服务端的去重数据库。原 RollbackAsync 仍交换当前和上一版，不可盲目重放。
- 用 ReleaseEvent 的 Channel、Platform、Sequence、Version 和 StartupAttemptId 串联 startup、activated、healthy、abandoned、startup-rejected 和 quarantined。OperationId 标识一次 API 调用，与传给 RollbackToAsync 的事故操作 ID 分开记录。跨进程隔离带上一次启动 ID 和恢复时序号。旧日志没有启动 ID，迁移时保留为空。
- 安全日志从旧版和 schema 7 校验后升级至 schema 8，保护撤回、隔离、健康历史和尝试 ID。旧客户端不能直接读回新日志。主包降级前演练独立安装根和可信救援，不要通过删除安全日志恢复旧包。选择文件新增命令记录，写入须与指针切换同时成功。

### preview.17 性能复测

2027-01-02 在 Windows 构建机运行 .NET 进程夹具，使用签名版本集、临时目录、本地传输和轻量工厂。每个文件 128 字节，v1、v2 已确认，v3 排队。首轮复核两个目录，再轮询 10 次，P95 为 10 次中的最大值。晋升和回退各开新进程一次，时间单位为毫秒。另行清理在回退返回并确认健康后单独计时，包含扫描和删除。该阶段中断不应增加失败次数。

| 每版文件数 | 首轮查询 | 后续 P50 | 后续 P95 | 每轮分配 MiB | 晋升 v3 | 回退 v2 | 另行清理 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1000 | 193.0 | 58.4 | 285.9 | 5.5 | 3076.4 | 2158.3 | 143.5 |
| 10000 | 938.2 | 516.9 | 534.4 | 53.4 | 2982.3 | 2060.4 | 759.9 |
| 50000 | 31793.4 | 3100.5 | 4431.0 | 299.0 | 15993.9 | 21464.3 | 11372.0 |

单目录另测 6 种布局，每种轮询 100 次。5 万个小文件的 P95 为 2756.8 毫秒。2 GiB 单文件的缓存命中 P95 为 0.10 毫秒，变更后的重验为 1444.1 毫秒。使用相同输入独立复测时应记录主机负载和文件系统缓存状态。

5 万文件仍有明显的等待与内存分配开销。回退交接和后续维护都要单独留出时间。优先合并小文件并依据终端预算限制轮询频率。历史版本的主机负载和统计口径不同，不能从单次样本推断固定提速比例或移动设备时延。

## preview.16 投产检查

四个包均为 0.1.0-preview.16。核心、Editor 和已启用的适配器要同时更新。安装地址见[运行时接入](runtime-adapters.md)。只更新发布工具不能改变旧主包的恢复行为。

### 停发和换目标

已接受的序号和指纹共同标识最近一次发布决策。现在每次推进序号都会先持久化写入意图，沿用原有的 `.withdrawal` 旁文件。即使没有新增撤回 ID，主日志写入中断后也能先重放决策，再处理选择文件。两个位置都不可写时更新失败，不能对外宣称该决策已落盘。恢复存储后先联网核对。

- 前向候选必须持有与最近决策相符的有效授权，命中当前分桶，且自身是目标版本。stable 只作为稳定通道。旧指纹可用于已安装版本的恢复和显式回退，不能用于前向晋升。版本号相同但描述不同的发布仍会报告冲突。
- 例如 v1 是上一版，v2 正在使用，v3 已排队。收到序号 4、比例为 0 的新授权后，如果选择文件还没更新进程就退出，离线启动只恢复符合条件的 v2 或 v1。看到 `promotion-held` 时保留候选，等待联网重新核对。不要仅凭 `HasQueuedRelease` 弹出重启提示。只有本轮返回 NextLaunch 或 RestartRequired 才提示安装。
- 如果新授权继续指向同一个候选，但断电时还没完成候选续签，离线也会暂停晋升。联网后通过完整核对才能恢复。显式撤回、隔离、过期和强制在线规则始终有效。已处于断网状态的客户端不能提前获知新决策。
- 旧日志和选择文件不用迁移，升级前已排队的包按同一规则复核。旧主包不具备新的判断逻辑。存在需要阻止安装或继续运行的问题版本时仍应显式撤回。

### 启动和提交

1. 检查能读取的版本描述。上一版目录或授权文件被占用时，当前版仍可用匹配的新授权通过完整校验并独立续签。返回 RollbackUnavailable 时仅在 Active 已就绪的情况下继续业务，停止晋升并限频重试。当前版本自身损坏、过期且不能续签时仍走回退或包内救援。
2. 工厂执行前持久化 pending。此时发生不可逆加载崩溃或未确认退出仍会计次。工厂成功后，先持久化清空 pending，再发出 commit-verifying，执行选择文件准备和完整校验。这段时间进程退出不增加候选失败次数。
3. 在切换前恢复同一次尝试。在旧版预检和异步工作结束后重验候选宿主策略、窗口、有效期与取消状态。宿主的 Authorize 会多次执行，应能同步读取当前策略，不应有副作用。正式切换后至 ConfirmHealthy 之间仍按未确认启动计次。已加载不可卸载代码时遵守重启约束。
4. 成功提交后收到 activation-check。VerificationMilliseconds 和 HashedFiles 表示激活前首次完整校验，CommitMilliseconds 包含选择文件准备、最终复验、切换和提交后的整理。两个数都不含业务工厂耗时。关联 OperationId、Sequence、Version 和 Role，再与 transfer、factory-failed、rollback-unavailable、healthy 和 quarantined 一起上报。不要在日志中写入完整授权或凭据。

### 存储和回归

轮询仍读取并核对目录摘要、授权、文件元数据、可读性和目录成员。只有相同目录摘要在同一有效轮询缓存中可复用已完成的清单比对。变化的授权、重启、切换和最终激活走完整校验。建议合并大量小文件，按目标机型实测确定轮询频率。

在 GGResource 根目录运行以下命令。完整基准需要额外的临时磁盘空间。

```sh
python -B -m unittest discover -s Tools/HotUpdate -p "test_*.py" -v
python -B Tools/HotUpdate/measure_manager.py --counts 1000 10000 50000 --repeat 10 --output manager.json
python -B Tools/HotUpdate/measure_poll.py --full --repeat 100 --output poll.json
```

管理器基准在临时目录建立 v1、v2、v3，各有指定数量的 128 字节文件。使用真实授权、本地传输夹具和轻量业务工厂。首轮之后统计双目录轮询，另开两个进程测量恢复 v3 和整体回退 v2。allocatedPerPoll 为进程内所有托管线程分配量。单目录基准只统计当前线程。两者都没有模拟生产网络和移动设备。

### preview.16 本地实测

Windows 构建机同时运行其他 Unity 任务。每版使用一组 128 字节散文件，v1、v2 先标记已提交并确认健康，v3 仅排队。下表时间单位为毫秒。首轮之后查询 10 次，包含缓存过期的重验，P95 对应这 10 次中的最大值。晋升、回退各启动一个新进程，记录 RestoreAsync 总耗时，包含清理。

| 每版文件数 | 首轮查询 | 后续 P50 | 后续 P95 | 每轮托管分配 MiB | 晋升 v3 | 回退 v2 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 419 | 210 | 253 | 7.1 | 3878 | 3534 |
| 10,000 | 4575 | 2674 | 3690 | 70.3 | 11268 | 11564 |
| 50,000 | 41828 | 11530 | 14942 | 426.2 | 36862 | 89885 |

5 万文件时，回退中约 75 秒花在包含旧目录整理的提交阶段。该规模不宜直接按散文件高频轮询。应先按业务访问方式合并小文件，限制轮询频率，并在真实设备上复测恢复耗时、磁盘压力和分配量。这些样本不足以承诺线上时延。

另用单目录校验器对六种布局各重复 100 次。5 万文件后续 P95 约 4.00 秒，当前线程每轮平均分配约 62.5 MiB。单个 2 GiB 文件首次校验约 1.51 秒。两个探针的卷、路径长度、并发负载和分配量统计口径不同，不能将差值直接归因于某项优化。

## preview.15 投产检查

使用同一版本的核心、Editor 和所需适配器，纯资源不装代码适配器。当前标签见[运行时接入](runtime-adapters.md)。本次没有修改签名信封、选择文件或历史日志格式。先升级宿主才能获得新的恢复行为。发布机单独更新 Tools/HotUpdate。

### 升级和启动

- 生产主包建议设 `requireRollback = true`，并显式配置 `minimumRollbackSeconds`。值为 0 时严格模式使用 60 秒，兼容模式只检查有效期。负数拒绝启动。剩余秒数必须**大于**窗口。窗口要留足切换、健康检查和重启所需时间，不能代替 stable 续签。发布参数 `--min-validity-seconds` 单独约束新授权。
- 即时升级在严格模式或当前版被声明为 stable 时，先验证旧版，再创建候选运行时，写入临时选择文件并重新校验候选和旧版，最后替换选择文件。失败释放新实例并恢复启动记账。首装没有旧基线。已加载的 HybridCLR 代码无法在进程内卸载，收到重启要求时终止该次初始化，下一进程重验。
- 受保护的前向队列在写入、重复查询和下次启动晋升时检查当前版。显式返回 previous 不要求再保留待替换版本。兼容模式原有撤回优先规则仍生效。队列晋升受阻时单独恢复 active，失败再尝试 previous。只有通过验证的整套配置、资源和逻辑才能打开。永久损坏可修复选择文件，暂时读错时保留原盘面。
- 已知旧版授权失效且没有可启动的副本时，不得靠跳过授权继续。按宿主策略使用有效的内置授权救援。禁止删除历史日志、绕过 requireOnline、使用旧序号覆盖指针。

| 宿主观察 | 应对 |
| --- | --- |
| `UpdateStatus.RollbackUnavailable` | 当前不能确认可回退。先确认 Active 仍可用，再完成该次启动健康检查。若已停止则进入恢复流程，禁止提示重启安装。检查占用、授权和存储，恢复后限频重试 |
| `IOException` 伴随 `rollback-unavailable` | 即时安装、首次入队或没有可启动版本时可能抛出。检查 Active 和持久化状态，不能把异常计为成功 |
| `promotion-deferred` | 本轮停止晋升，原队列保留。不可把它计为候选初始化失败 |
| `fallback-restored` | 新旧整套内容已重新选择。区分 repaired 和 memory-only，继续确认健康，监测下一次真实启动 |
| `queue-check`、`rollback-check` | 用 OperationId 关联同次调用。Sequence 为本机已接受的序号，Role 为验证的指针，Version 在目录不可读时可能为空。分别汇总 VerificationMilliseconds、HashedFiles、ReusedFiles，不能把这些时间当成传输耗时 |

候选和基线的轮询缓存独立，授权变化或更换指针会触发全验。热查询最多复用 30 秒的文件摘要，仍逐文件检查时间、长度和可读性。目录大时仍有线性开销，等长、保留时间戳的改写可能延迟发现。正式激活和恢复不复用轮询结果。文件系统不提供多文件互斥快照，安装根须由管理器独占，外部程序不能就地改写。

### CDN 切换前后

给受保护发布命令追加以下参数。各入口按最终公开 URL 解析相对镜像，生产建议覆盖主要区域。未提供 `--edge-url` 时只有源站回读。

```sh
--apply --edge-url "$EDGE/release-sets/protected.json" --require-range --deep-edge --edge-timeout 300 --edge-report evidence/edge.json
```

1. 校验源站不可变对象和签名信封。pre 用本次信封检查目标版和 stable 的清单、抽样文件、Range 尾段。深度模式还检查最大文件及声明的全量包、差量包。任一节点失败时本次不写历史检查点或公开指针。不可变对象可能已上传，同序号只能重试完全相同的内容。
2. 检查授权剩余时间，条件写历史检查点，再条件写公开指针。源站写入中断需按下文历史恢复流程核对两处状态。边缘报告只描述探测阶段，不能单凭 pre 通过判定已发布。
3. post 回读公开指针，要求信封摘要一致，再复核内容。失败视为可能已生效，暂停扩量，保留报告，修复后使用 `python Tools/HotUpdate/check_edge.py "$URL" "$SHA256" --deep --require-range --edge-timeout 300 --edge-report evidence/recheck.json`。确需回退时发布更高序号指向健康整套版本。
4. 验证 200 全长和 206 范围、长度及摘要。无 Content-Length 时按实际流长检查。拒绝多值、非法数值、混合传输长度和非 identity 编码。两阶段所有入口共用单调时钟预算，默认 300 秒，单次网络等待最多 30 秒。超时后的响应不能通过。DNS 和系统调用可能延迟返回。报告用入口序号定位，记录阶段、摘要、抽样类型、逻辑字节数和耗时，不记录完整 URL 或授权。独立复查需要可信发布任务给出的摘要。

### 自动化

在 GGResource 根执行 `python -B -m unittest discover -s Tools/HotUpdate -p "test_*.py" -v`。跨进程夹具使用 .NET 8 或更新 SDK 和 OpenSSL。Unity 回归失败时查看公开的 `nunit-failures.json`，每阶段最多保留 20 个不同的失败方法，省略参数、日志和错误正文。缺 XML 或中断不改变失败结论。

可用 `python -B Tools/HotUpdate/measure_poll.py --full --repeat 100 --output poll.json` 单独测量本机存储。使用临时文件和真实目录校验器，检查首次全验、热查询、单文件时间戳变化以及同元数据改写后的全验。allocated 是当前线程每轮分配的字节数。该测试不覆盖网络、Unity 帧率和业务初始化。完整模式有 5 万文件和 2 GiB 单文件，请留足临时空间。

### 本地存储实测

Windows 上使用 .NET 校验器，文件为临时生成的零填充数据。每种布局首次全验后再运行 100 轮。计时包含目录解析和文件校验，缓存过期触发的全验也计入分位数。构建机同时进行其他 Unity 导入和测试，数值只表示这次运行的负载。

| 布局 | 首次全验 ms | 后续 P50 ms | 后续 P95 ms | 过期重验次数 |
| --- | ---: | ---: | ---: | ---: |
| 1 千 × 128 B | 123.59 | 44.25 | 54.98 | 0 |
| 1 万 × 128 B | 806.36 | 452.52 | 530.05 | 1 |
| 5 万 × 128 B | 233114.50 | 2676.73 | 11789.60 | 14 |
| 单文件 50 MiB | 46.13 | 0.14 | 0.21 | 0 |
| 单文件 500 MiB | 368.48 | 0.13 | 0.21 | 0 |
| 单文件 2 GiB | 1866.13 | 0.14 | 0.18 | 0 |

5 万文件场景首次全验耗时约 233 秒，每轮当前线程平均分配约 82 MiB。不能据此承诺生产时延。此规模上线前应先合并小文件，降低轮询频率，在目标机型上按实际清单和存储压力复测。最终晋升仍有整套校验成本，不能用热查询耗时估算。不要延长缓存来规避内容校验。

## preview.14 投产检查

本节面向 0.1.0-preview.14 预发布版。四包同步升级，按主包选择适配器。发布标签见[运行时接入](runtime-adapters.md)。保留原来的发布前缀隔离和旧契约迁移流程。无需改授权格式或清空安装目录。

### 在换版前证明可以回退

1. 在启动健康检查通过后确认 v1。签发 v2 时显式指定 `--stable-version v1`，同时保留 v1 的源文件、镜像和有效授权。已经激活 v2 的设备也需要定期给 previous 续签。
2. 生产主包建议在构造管理器前设置 `protection.requireRollback = true;`。已有安装在直接激活或排入新版本前，须有另一个已确认、可读取、通过完整内容、授权、宿主策略及绑定预检的回退版本。首装没有旧指针，允许建立第一份基线。预检不会执行新虚拟机或加载 DLL，不能保证业务初始化成功。
3. 默认值为 false。发布方把当前 active 声明为 stable 时仍检查回退条件。受保护的延迟升级在新进程提升前再次检查，即使离线也要检查。明确请求返回 previous 时不要求保留被替代版本。兼容模式允许从已撤回或已隔离的基线向前恢复，严格模式在缺少合法退路时停止。上线前演练撤回和新主包救援。不要恢复被撤回的文件来解除阻断。`requireOnline` 独立生效，离线许可不会因有 stable 而自动开启。
4. 对比已安装 active、previous 及延迟队列与签名中目标和 stable 的完整身份，未命中灰度也检查。同一版本号不能改内容、地址或契约。冲突时保留原队列并使用新版本号重新签发。已接受的序号下限和撤回记录继续生效，此检查不撤销安全决策。

| 事件 | 值班处理 |
| --- | --- |
| `rollback-ready` | 记录已通过预检的版本。还要等待新版本健康确认 |
| `rollback-unavailable` | `catalog-busy`、`renewal-storage`、`storage` 先查文件占用、权限和磁盘。遇到 `invalid` 检查授权期限、健康状态、完整性和主包契约。遇到 `blocked` 核对撤回与隔离 |
| `identity-conflict` | 暂停放量，核对同号描述符，禁止就地重写旧版 |
| `queue-deferred` | 保留候选，解除占用后重新检查。避免高频重试 |
| `candidate-rejected` | 区分目录无效、载荷损坏和运行时失败。热轮询发现同目标载荷缺失或损坏会在本次请求重新准备一次 |
| `renewed`、`queue-reused` | 授权变化才重写候选授权。复用队列仍需在新进程激活 |

### 确认框与轮询

`ReviewPlan` 和 `Confirm` 的异步等待受 `SessionTimeoutSeconds` 和调用方取消约束。会话超时抛出内部为 `TimeoutException` 的 `IOException`，外部取消仍为 `OperationCanceledException`。宿主应及时返回 Task、响应取消、关闭旧界面并忽略迟到选择。框架不能打断回调内的同步阻塞，也不会替宿主撤销副作用。

同一管理器反复轮询同一候选时，最多 30 秒内可复用已校验文件的摘要结论。仍检查长度、修改时间、创建时间和可读性。授权变化或重建队列重新全验。完全保留元数据的同长度改写可能延至下一次全验才发现。启动、激活、回退不使用此缓存。

### 检查 CDN 实际下载路径

先在隔离渠道执行。把 `EDGE` 设为公开入口前缀，把 `SHA256` 设为本次已签名 protected.json 原始字节的预期摘要。

```sh
python Tools/HotUpdate/check_edge.py "$EDGE/release-sets/protected.json" "$SHA256" --deep --require-range
```

默认抽查每组最小文件。`--deep` 对目标和 stable 的每个镜像再取最大文件、已声明的全量 ZIP 和增量 ZIP，按 256 KiB 流式核对长度和摘要，并比较后半段 Range 返回值。只有一个文件时不重复取样。`--require-range` 要求 206，未指定时允许完整的 200 回包。输出按 lane、group、mirror、kind 定位。结束时再次检查授权是否过期。这是抽样，未覆盖全部散文件。按全量下载加尾段请求估算带宽，给大包留出有效期。

在受保护发布命令中追加 `--apply --edge-url "$EDGE/release-sets/protected.json" --deep-edge --require-range`，可重复指定入口。**preview.14 只在切换后探测，preview.15 还会在切换前校验不可变内容**。失败立即停止扩大灰度，保存摘要与失败镜像，修复分发后独立复测。需要回切时签发更高序号指向健康版本，禁止拷回旧序号指针。

## preview.13 升级前检查

本节针对四个 0.1.0-preview.13 预发布包。保留已发布包的标签和旧授权。不要把升级写成清空缓存或删除安全记录。

1. **划分发布环境。** 渠道、平台、runtime、host、activation 共同决定一个独立的源站前缀和安装根。上传前会对比已验签的历史契约，包括恢复分支的检查点和公开指针。无绑定与有绑定切换也必须使用新前缀。保留旧前缀，直到旧主包停止服务。首次发布仍须人工核对主包契约，离线签发无法读取源站。
2. **迁移旧目录。** 在写启动计数前检查绑定标记。缺少标记时核对旧的 active，主选择记录损坏时再核对备份。无绑定构造函数不能接管已绑定的 preview.11 目录。不同契约、无法识别的旧安装或回退旧客户端时使用独立目录，先验证其首装授权。
3. **给回滚版本续签。** 发布 v2 前明确传入 `--stable-version v1`，即使 rollout 是 100 也建议保留。客户端仅按有效签名内实际包含的完整描述符更新本地授权。匹配 active、previous 或 queued 时，更新前校验已安装文件和清单。稳定版的授权先于候选激活落盘。续签不会解除撤回或隔离。授权没有包含的版本不能凭相同组名续命。需在线授权的项目回退时仍要先切换服务端目标。
4. **处理不可逆加载。** 进入 DLL 加载后，绑定异常及不可逆阶段的 FileLoadException 等会计入候选失败。记录 `factory-failed`、`candidate-rejected` 和 `quarantined`，停止当前启动，退出后在新进程恢复健康版本。失败达到 failureLimit 后禁止再试同一版本。普通临时读错误、调用方取消仍按原策略处理。
5. **区分缺失和占用。** 排队目录或 .catalog 已丢失时，清理无效指针后按最新目标重新准备。临时占用触发 `queue-deferred`，保留候选并复查可用空间和文件占用。收到 `identity-conflict` 时停止发布，核对本地和服务端整套描述符。不得同号替换内容或强行删除本地候选。用新版本号与更高授权序号重新发布。

### 上线演练

在隔离环境用真实签发工具和两个连续版本验证。先确认 v1，再令 v2 的授权包含 v1。模拟旧授权到期、密钥轮换和续签写入被阻止。写入失败时不应提交 v2。写入后强杀进程，重新启动并检查整套回滚。分别模拟候选文件被占用、候选目录丢失和错误主包发布，核对事件与源站写入记录。

在仓库根目录执行 `python -B -m unittest discover -s Tools/HotUpdate -p "test_*.py" -v`。跨进程测试使用临时测试密钥和真实管理器，本地 HTTP 源站测试检查条件写入。Android 的设备运行、切网、闪存故障和真实边缘节点仍需独立验收。

## preview.12 受保护主包迁移

- 签发前核对候选和 stable 的 runtime、host、activation。三项必须同时匹配客户端。误投返回 Incompatible，不能提高序号、撤回本机版本、满足强制在线条件或触发旧队列。内置授权同样检查。首次打开受保护根时记录 release-binding.json。已有 preview.11 根必须能识别匹配的 active。新主包、不同契约或从无绑定模式迁移时，使用独立根并提供有效首装授权，保留旧根供旧主包回退。不要手删安全日志降低序号。
- 同版本同内容复用排队结果。续签必须覆盖相同的完整描述符。先用新授权核对清单和本地内容，再更新授权并尝试本次启动激活。取消只回收选择记录不再引用且带所有权标识的待选目录。镜像落盘失败时优先保留文件。
- 记录 queue-deferred、candidate-rejected、rollback-superseded、factory-failed。临时读故障且尚未装载 DLL 时保留候选并复核基线。延迟工厂未分类异常按运行时初始化失败计数，已装载 DLL 后必须退出进程。业务应显式分类临时外部依赖。不要在同进程降级 DLL。
- requireOnline 项目要先让服务端授权回退目标，再安排 QueueRollbackAsync。若服务端目标覆盖本地回退，检查 RollbackSuperseded 和事件，并向用户显示实际运行版本。确认健康后再结束发布观察。

详见[主包指纹与运行时接入](runtime-adapters.md)。

GGHotUpdate 和 GGHotUpdate.Editor 的[预发布版本](hot-update.md#upm-安装与版本兼容)均为 0.1.0-preview.10。传输层仍是 Transport 0.1.0-preview.6。示例面向配置表、AssetBundle 和 Lua 组成的完整版本集。

## preview.10 故障处置

### 从隔离状态启动

当版本被本机隔离或列入已知撤回集合时，即使它再次出现在签名授权中也不能运行。全量发布也建议提供独立的稳定版。若已经取得合法授权但没有可用历史版本或稳定版，受保护管理器可返回 `NoUsableRelease`，同时报告 `unavailable`。既有可用 Active 时仍保持原有拒绝语义。首装命中灰度、候选尚未达到隔离阈值时，工厂异常仍按原规则计数。

以下示例只处理获得可信决定后的恢复。网络失败的离线路径仍要受 `requireOnline`、宿主回退开关、用户取消和持久化错误约束。不要把未验签、过期、序号冲突或密钥不匹配的响应当作救援许可。

```csharp
var status = await manager.UpdateAsync(endpoint, options, token);
if (status == UpdateStatus.NoUsableRelease && allowFallback &&
    manager.Active == null && manager.PersistenceError == null)
{
    if (manager.CanRepairSelection)
        await manager.RepairFromBootstrapAsync(packageRoot, fullGrant, token, options);
    else
        await manager.InstallBootstrapAsync(packageRoot, fullGrant, token, options);
}
// Active 仍为空时停止业务启动，提供重试或重装引导。
// 只有完成业务交接后才调用 ConfirmHealthy()。
```

### 恢复矩阵

| 观测 | 操作及验收 |
| --- | --- |
| 0% 或未命中灰度，当前版本等于 stable | 复验内容、签名和完整描述，原子更新 .grant。选择指针及 VM 不变，收到 renewed。提升 minimumSequence 至本次授权序号后，允许离线的客户端仍可恢复 |
| v2 内容已损坏，v1 本次工厂遇到临时 I/O | 排除已证实损坏的指针。安装 v3 时保留历史健康 v1，连续两次启动未确认后复验 v1 |
| 主备选择均不可用且至少一份结构损坏 | 先调用 RestoreAsync 或处理更新失败。只有 CanRepairSelection 为真才使用 RepairFromBootstrapAsync。复读两份记录，在原路径附加 .damaged 保存副本，随后按常规验签、验证完整内容、准备 VM 和原子提交。副本按名称覆盖保存最近一次现场 |
| 主备中存在可用记录 | 普通恢复。如有临时故障，等待主存储恢复，不主动重建选择 |
| 任一选择记录锁定或无访问权限 | 不授权修复，等存储恢复后再试。下载和普通安装不能强制覆盖未知指针 |
| 安全日志缺失、校验失败或撤回意图冲突 | 停止受保护启动，保留现场并走人工修复流程。禁止清空安全状态或扫描目录选取未知版本 |

仍需授权有效、未撤回且策略允许的完整基线。包内安装不使用网络。异常时保留原选择，提交后检查 PersistenceError 和备份状态。新候选在首次确认前只清除提交标记，退役目录推迟到后续成功复验已确认版本时清理。连续升级需额外预留空间。清理故障观察 LastCleanupError。主备记录之外不增加可激活的回退版本数。

### Lua 业务验收

宿主必须在 prepare 内隔离候选。Demo 的原生预算适配器覆盖 Windows x64 与 Android ARM64 的 Reward 示例，关闭 JIT，约束初始化、函数探测和调用。超限或返回值不合法时释放候选并抛出 InvalidDataException。其他宿主需为各自虚拟机、原生扩展和业务输出配置独立策略。下载超时仅约束传输和准备阶段，不能替代脚本执行预算。

## preview.9 稳定版分流与上线验收

### 灰度与新安装

发布工具在 `rollout` 为 0–99 时要求 `--stable-version`。签名中的 `release` 为本轮候选版本集，`stable` 为稳定版本集。两者需有不同 ID，均须通过目标客户端、分组、清单、文件和撤回检查。它们共享渠道、平台、授权序号、有效期及撤回集合。全量发布可省略 stable。客户端仍接受只有 release 的旧授权，未命中时只能保留本地内容或通过宿主选择受信任的包内基线。

| 场景 | 决策 |
| --- | --- |
| 命中灰度，候选可用 | 安装候选。0% 永远不命中，100% 包括未分桶用户 |
| 未命中且已有可恢复内容 | 返回 Declined，维持原版本，不强制降级 |
| 未命中且没有可恢复内容 | 安装签名中的稳定版本，报告 stable。再次离线加载会对照相同签名的 stable 描述复验 |
| 候选已在本机隔离，当前无运行时 | 若授权含稳定版则尝试稳定版，仍须通过本机禁用检查 |
| 已撤回或签名不可信 | 不得通过包内副本或普通入口恢复被禁用的内容。缺少可信版本时进入修复页 |

先部署支持双版本的客户端，再对同一客户端兼容范围开放灰度。不要依赖旧客户端读取 stable。业务按安装实例保存 0–99 的稳定分桶。分桶不承担账号权限判定。

### 发布窗口

1. 上传前校验本地内容、上次授权和有效期。正常发布在不可变内容上传并回读后签名。同序号幂等重试会先复算签名来检查一致性。
2. `--min-validity-seconds` 默认为 300，必须为正。按最慢一次源站写入、回读、CDN 传播与时钟误差预留足够余量。工具在签发前后、写入检查点前、切换公开入口前和发布结束时检查剩余时间。仅检查时间无法消除请求在途时的延迟。
3. 检查点已提交而公开入口未切换时，旧入口仍在服务。查明最后签发的授权摘要，使用 `--recover-sha256` 和更高序号重发有效授权，保留全部撤回项。不可变授权已落盘但尚未写入检查点时也应使用新序号。
4. 正式变更追加 `--apply --edge-url "$EDGE/release-sets/protected.json" --require-range`。可重复传入各边缘地址。边缘检查按签名信封摘要复核两套清单、各镜像抽检文件和 206 响应。入口切换后的检查失败必须停止放量，检查实际线上状态。该步骤不会自动撤销已提交的指针。未传边缘参数时只做源站回读。

### 包内基线和回滚

保存发布时签发的 **全量** 信封，目录为 `<root>/<group>/<version>/<plistName>` 及清单内的相对文件。使用与客户端相同的签名范围、兼容性和最低序号。Android 先将 APK 内文件解包到独立目录，再把该目录作为参数。包内源应与热更新安装根目录分离。

```csharp
if (allowFallback && manager.Active == null && manager.PersistenceError == null)
    await manager.InstallBootstrapAsync(packagedRoot, signedGrant, token, options);
```

仅在宿主允许的离线场景调用。方法返回 true 表示新安装，若已恢复本地版本则返回 false，调用者应检查 Active。包内模式不从网络或下载缓存补齐缺件。授权不可过期，不得绕过撤回、隔离或强制在线要求。以前已验签的低序号全量基线可作为离线救援，但不降低序号下限。新基线仍受应用内置 minimumSequence 约束。首次业务就绪仍须 ConfirmHealthy。

安全日志的 healthy / priorHealthy 标识与已提交选择记录共同确定回滚目标。即使工厂暂时无法加载旧版本，也会核对已提交目录的目录清单摘要和版本标识，保留符合健康记录的指针。恢复时重新验证文件、签名、兼容性和宿主策略。无法可靠读取指针时中止替换。不要扫描目录选择未提交的版本。若撤回日志路径持续不可读，保持拒绝启动，修复存储后重读有效日志。无法恢复日志时进入受控修复流程，禁止通过删除撤回记录恢复服务。

### 验收与监控

- 同一版本至少覆盖空安装未命中、0% 暂停、命中、稳定版离线重开、包内基线撤回、临时 I/O 后连续两次候选异常退出、先恢复再下载期间退出。
- 候选工厂在隔离环境验证配置和 Bundle，再执行无副作用 Lua 规则。不得触发实际发奖、网络写入或存档。大厅首次就绪后再确认健康。
- 上报 stable、bootstrap、held、standby、factory-failed、quarantined 与 transfer。分别统计安装来源、镜像切换、基础重试、修复页到达率和授权剩余时间。跨边缘摘要不一致、回滚目标丢失或剩余有效期低于阈值时停止放量。

## preview.8 上线与故障恢复

### 发布作业

每个渠道和平台使用独立的源站前缀。发布工具在源站保存三份签名信封。保存顺序为不可变的 `release-sets/grants/<sequence>.json`、独立的 `release-sets/.history/latest.json`、公开的 `release-sets/protected.json`。两个可变对象使用强 ETag 条件写入并回读，禁用长期缓存。请确保源站允许访问 .history 目录，并将最新授权的摘要和序号存入独立于源站的发布记录。

| 场景 | 在下方签名发布命令中追加的参数和检查 |
| --- | --- |
| 新建空环境 | 确认两份可变记录从未创建后，仅首次使用 `--initialize --apply` |
| 正常发布 | 使用 `--apply`。工具验证检查点签名、渠道、平台、不可变历史摘要、序号和撤回集合 |
| 从 preview.7 升级 | 从可信作业记录核对最近一次授权的 SHA-256，使用 `--recover-sha256 "$LAST_SHA256" --apply` 建立检查点，并保留历史撤回名单 |
| 入口丢失或写入中断 | 停止放量。核对检查点与 grants 下的原件，用检查点摘要显式恢复。若入口仍在，新的授权也必须覆盖其历史。可重发完全相同的授权或用更高序号签发 |
| 轮换密钥 | 首次改用新私钥时带上 `--previous-public-key "$OLD_PUBLIC_PEM"` 验证历史，客户端应已内置新公钥 |
| 两份可变记录都丢失 | 停止普通发布，从独立备份核验最高已签发序号并恢复可信记录。已有环境禁止再次初始化 |

授权已过期仍须保留其撤回决定。检查点和公开入口发生冲突时，普通发布失败，值班者应先核实发布作业记录。维持单渠道单发布作业，避免多个作业同时恢复。若整个源站被还原到一致的旧快照，仍需借助独立台账识别回退。

### 客户端

1. 新撤回先在内存禁用。意图文件不可写时尝试直接原子写主日志，成功会上报 `withdrawal-persisted / primary-only`。两者均不可写则报告 `withdrawal-storage-failed / both`，关闭旧对象。当前实例后续操作须先补写成功。
2. 若没有任何写入成功便退出，磁盘无法保存本次决定。高风险业务应在应用内提前配置 `ReleaseProtection.requireOnline = true`，每次创建管理器后先成功获取并验证在线授权。此前 RestoreAsync 和 RollbackAsync 返回 false。此策略阻止纯离线恢复，无法证明在线边缘一定已刷新，仍须核对边缘摘要和授权有效期。
3. 在线检查先恢复已有运行时。工厂阶段继续计数，等待确认、下载、复制和校验新版本时旧运行时进入 `standby`，在返回旧内容给业务前重新登记启动。强杀下载和强杀工厂应分别测试。
4. 宿主可给管理器的 `ClassifyFactoryError` 赋值。仅将确定性的业务内容异常映射为 `InvalidContent` 或 `RuntimeInitialization`。框架包装为 InvalidDataException 并保留原异常，更新失败计数。I/O、权限、取消、外部服务、未识别异常和分类器异常不计为内容失败。诊断事件为 `factory-failed`，Reason 给出分类。
5. 成功流程将管理器随业务数据移交到首个场景。场景加载、数据接收、账户资料和首页就绪后确认一次。外部取消或认证失败调用 AbandonStartup，内容崩溃保留 pending。快速重试先等待上一次下载任务的 finally 完成并释放写锁。

## preview.7 启动与恢复

### 状态文件和升级

升级时保留原有受保护根目录。旧版安全日志按 preview.6 的原始字段顺序验证校验和后读入，保留渠道、平台、授权序号、撤回名单、已确认版本和未确认次数。下一次写入采用 schema 7。旧日志没有记录的更早健康状态无法推断。应用版本回退时不要让旧运行时直接打开新版日志，也不要删除安全文件来清零序号。业务版本回退使用更高序号重新授权。

| 数据 | 作用 | 故障处理 |
| --- | --- | --- |
| release-safety.json | 保存版本失败次数、当前尝试、最近确认的版本及上一健康标识 | 校验失败时停止受保护恢复，进入修复流程 |
| release-safety.json.withdrawal | 新增撤回项时先写完整的下一份安全状态，主日志提交后移除 | 进程重开在加载运行时前重放。与主日志冲突则拒绝启动 |
| release-selection.json 与 .bak | 指向当前安装和一个回退目标 | 候选未确认时，保留可用的已确认回退副本。两个指针都不可用时按上方矩阵区分损坏与临时故障 |
| 安装目录内 .grant | 仅在同一版本集续签时写入，保留原 .catalog 和指针摘要 | 每次恢复验证签名、范围、撤回和各组清单。无效的续签不能退回更早的授权 |

### 计数和业务确认

1. 上次进程退出留下的未确认尝试只计入对应版本。先恢复 v1 再准备 v2 不会覆盖已记录的 v2 失败次数。达到 failureLimit 后先隔离，再尝试工厂之外的可用版本。
2. 工厂遇到可确定的内容错误应抛出 InvalidDataException。此类拒绝每个管理器对同一版本最多记一次。磁盘错误、已知取消、提交阶段错误不作为内容拒绝累计。工厂仍须自行释放未交付的 VM。
3. 业务拿到候选后，完成表、Bundle、Lua 和首个可用业务场景验证再调用 ConfirmHealthy。明确的用户取消、登录拒绝等外部原因应在释放管理器前调用 AbandonStartup，只放弃本次尝试。正常的外部退出不能抹掉以往真正的失败。未知异常直接退出时保留未确认记录。
4. v1、v2 都确认后，发布 v3 同时撤回 v2。恢复到仍受信任的 v1 后，即便尚未再次确认，v3 的回退目标也应保留 v1。若 v1 已过期、损坏或被策略禁止，则必须使用包内安全内容或修复页。

### 网络与存储决策

- 将下载预算设置在 UpdateOptions.SessionTimeoutSeconds，外部令牌留给用户取消和宿主生命周期。会话截止后抛出 IOException，允许使用原调用令牌恢复本地内容。已取消的调用不会触发离线回退。
- 允许离线启动的业务可显式设置 RestoreOnStaleGrant。只对已验签且序号严格落后的入口尝试恢复本地版本，仍抛出 InvalidDataException 并上报 stale。未启用时保持旧行为。同序号冲突、验签失败、范围错误和过期授权均不触发此策略。
- 新撤回项先进入内存禁用状态，再写撤回意图和主日志。任一写入失败关闭受影响的运行时，后续操作须先完成持久化。若连意图文件都无法创建，且设备在写入恢复前断电，无法靠本地文件证明曾收到撤回。高风险业务应要求重新联网确认，禁止无限期离线运行。
- 续签只有在版本集描述完全相同、当前副本验证通过且用户符合放量条件时生效。返回 Current 并报告 renewed，不会调用安装工厂或预留整套复制空间。仍需要足够的日志和授权写入空间。已过期且无法恢复的副本不适用此快捷路径。
- 发布前预留 current 和 protected 两个版本集名称。执行 `python -B -m unittest discover -s Tools/HotUpdate -p "test_*.py" -v`。CandidateProbe 在独立 .NET 子进程使用真实管理器、文件和签名，网络使用确定性文件夹具，Unity JSON 由字段序列化器替代。验证工厂提交前两次退出、第三次拒绝、从旧版日志升级，以及双公钥续签后移除旧钥、损坏续签时拒绝回退。Unity Demo 另测真实表、Bundle、Lua 和认证阶段。

## 选择入口和迁移方式

| 接入模式 | 远端入口 | 存储与保障 |
| --- | --- | --- |
| 旧版 Manager 构造函数 | release-sets/current.json | 继续支持原安装目录、摘要、整套切换与普通回滚。不会自动启用签名和启动计数 |
| 传入 ReleaseProtection | release-sets/protected.json | 独立的持久目录。验证发布者和整套组合，记录序号、撤回、未确认启动与隔离结果 |

两个入口独立推进。上线受保护模式时，按应用、平台和渠道分开存储，首次从可信入口重新安装。不要用旧目录或临时缓存做受保护根目录。已有普通记录但缺少安全日志时，受保护构造函数会拒绝打开。已经启用保护的根也不能通过普通构造函数打开。单组 UpdateClient 继续用于兼容迁移。

## 发布准备

- 用编辑器先执行 ReleasePublisher.Publish 和 PublishSet。Editor 和上传器都检查各组客户端版本模式是否有共同交集。签名发布还要求传入实际目标客户端和完整分组名单。每个客户端和分组分别重复传参。
- 每个渠道、平台使用独立源站前缀。签名私钥由发布环境管理，保存在制品目录外。使用 OpenSSL 可读的 RSA 私钥，至少 2048 位。将匹配的公钥以可信方式随应用分发。不要把密钥或上传令牌写入场景、Git 或日志。测试签名器只使用临时密钥。
- 签名对象为 UTF-8 JSON 的原始字节，使用 RSA PKCS#1 v1.5 和 SHA-256。外层 SignedRelease 只含 keyId、payload 和 signature，后两个字段为 Base64。keyId 也写在签名载荷里。端上对原始字节验签，随后读取版本集、范围、序号、UTC 失效时间、撤回集合和灰度比例。恢复时重新验证本地授权及原始清单，比较其与安装文件列表的一致性。
- ReleaseKey.modulus 和 exponent 是 RSA 公钥参数无符号大端字节的 Base64。可用可信构建环境中的 RSA.ExportParameters(false) 导出。轮换时先让客户端包含新旧两个公钥，使用新 keyId 签名，覆盖活跃客户端后再移除旧公钥。撤掉旧公钥会使旧签名离线缓存不再可用。
- 分组入口和镜像应使用 HTTPS，回环 HTTP 仅供测试。为所有分组提供同一平台构建的资源。发布元数据使用 UTF-8 无 BOM。每组至少保留一个不超过 8 MiB 的抽检文件。

## 发布、暂停与回退

在 GGResource 根目录执行。示例变量由发布作业提供，expires 是未来的 Unix 秒。Windows 可通过 --openssl 指定 Git for Windows 的 mingw64/bin/openssl.exe。上传凭据从 GG_RELEASE_TOKEN 读取。

```sh
python Tools/HotUpdate/publish.py "$OUTPUT" release-sets "$SET_ID" "$ORIGIN" \
  --sign-key "$PRIVATE_KEY_PATH" --key-id qa-2026 --channel qa --platform Android \
  --client 1.2.3 --require-group table --require-group bundle --require-group asset \
  --sequence "$SEQUENCE" --expires "$EXPIRES" --rollout 10 --stable-version "$STABLE_ID" --min-validity-seconds 300
```

默认仅本地验证并打印签名入口的 SHA-256，不检查源站历史。首次初始化或旧环境迁移请先按上方发布作业表选择模式。执行正式变更时在相同参数后加 `--apply`。发布器校验所有文件，上传不可变分组和版本集，保存 release-sets/grants/序号.json 及签名检查点，最后使用强 ETag 条件写入 protected.json 并回读。源站需要支持 GET、PUT、If-Match、If-None-Match。相同序号只有完全相同的授权可以重试。不要用同一个版本 ID 表示不同的内容。

| 操作 | 选择的内容 | 授权要求 |
| --- | --- | --- |
| 放量 | 同一版本集 | 提高序号并设置新的 rollout，0 至 100 |
| 暂停新增安装 | 当前版本集 | 新序号，rollout 设 0 并指定稳定版本。已激活的健康内容可以继续使用 |
| 普通回滚 | 之前的健康版本集 | 新序号重新签发，允许以后切回 |
| 紧急撤回 | 确认可用的安全版本集 | 新序号，rollout 设 100，追加 `--revoke bad-v2`，重复传入全部历史撤回 ID |

撤回按整套 ID 生效。若多个版本集包含同一有问题的分组，需要一并撤回，并阻止发布作业重新组合该分组。发布工具拒绝丢失历史撤回项，收到授权的客户端也会累积禁用记录。清理 CDN 缓存无法通知当前断网的设备。根据容许的离线时长设置授权有效期，提前续签。过期、时钟错误、密钥被移除或无健康缓存时，宿主应提供包内安全内容或修复页面。

## 客户端接入

```csharp
var policy = new ReleaseProtection {
    channel = "qa", platform = "Android", keys = pinnedPublicKeys,
    minimumSequence = 1, failureLimit = 2, bucket = stableBucket
};
using var manager = new HotUpdateManager<GameContent>(
    persistentRoot, clientVersion, new[] { "table", "bundle", "asset" },
    PrepareIsolatedAsync, AuthorizeGroup, policy, OnReleaseEvent);
try {
    options.SessionTimeoutSeconds = 45;
    options.RestoreOnStaleGrant = allowOffline;
    await manager.UpdateAsync(protectedEndpoint, options, token);
} catch (InvalidDataException) when (allowOffline && manager.Active != null) {
    // 冷启动场景仅继续使用管理器已恢复并验证的本地内容，仍须记录拒绝原因。
} catch (IOException) when (allowOffline && manager.Active != null) {
    // 仅在业务允许离线使用时继续。网络错误可保留已验证的本地运行时。
}
if (manager.Active == null) {
    ShowRepairOrBuiltInContent();
    return;
}
try {
    await EnterGameAndCheckLuaAsync(manager.Active.Runtime, token);
} catch (OperationCanceledException) when (token.IsCancellationRequested) {
    manager.AbandonStartup();
    throw;
}
manager.ConfirmHealthy();
await RunSessionAsync(token);
```

- 宿主为同一安装提供稳定的 0 到 99 分桶。bucket 小于 rollout 的用户可安装。默认 -1 仅接收 100% 放量，灰度不替代账号授权。minimumSequence 是应用内置的最低可接受序号，同时影响旧缓存。旧缓存可以作为已获准的离线回退，旧线上入口不能倒退当前已见序号。业务组策略 AuthorizeGroup 仍适用。
- 在线优先时调用 UpdateAsync，先落盘可信撤回决定，再恢复允许的运行时。单独的 RestoreAsync 仅知道本机已收到的授权。若必须停用已撤回的活动对象，管理器会释放其运行时，宿主应在业务安全点触发更新。签名不符、重放和策略拒绝应上报，不能改走普通入口。
- 构建候选前记录启动尝试。首次关键业务、配置、Bundle 和脚本调用都通过后调用 ConfirmHealthy。未确认退出累计达到 failureLimit 后，下次打开隔离该版本，再尝试上一套。已知的正常取消可由宿主在释放管理器前调用 AbandonStartup。不要在 finally 中无条件确认。进程退出本身不能区分系统回收和崩溃。
- 保存最新选择与备份之外还有 release-safety.json。它使用独立原子替换，记录序号、撤回、隔离和启动状态。校验和用于检测意外损坏。使用应用私有目录，避免跨设备恢复旧快照。设备清除数据、回退整个存储或修改系统时间不能仅靠本地文件抵御，需搭配服务端授权和内置最低序号。
- 启动恢复在主备一致、非只读且持有写租约时清理过期安装。断点按可复用增长量预算。单个散文件的候选来源全部耗尽后，停止新任务，等待在途任务，并按原顺序通知已经完成的前置组。401 和 403 仍立即取消整次调度。

## 预发验收和处置

用可信发布作业输出的摘要逐个检查预发边缘入口。工具只读，不携带发布令牌，不跟随重定向。检查每个镜像的清单和最小文件，比较完整响应和后半段响应。严格模式要求 206 和正确的 Content-Range，去掉 --require-range 可接受完整 200 回退。

```sh
python Tools/HotUpdate/check_edge.py "$CDN/release-sets/protected.json" "$EXPECTED_SHA256" --require-range
python -B -m unittest discover -s Tools/HotUpdate -p "test_*.py" -v
python -B Tools/HotUpdate/verify_origin.py "$DEMO_RELEASE_FIXTURES" --protected
```

自动化需要 Python 3.10+、.NET SDK 8+ 和 PATH 内的 OpenSSL。测试在回环服务器和临时目录执行。DEMO_RELEASE_FIXTURES 指向 Demo 生成的 Assets/StreamingAssets/ShowcaseBundles/Releases。演练依次发布 v1 全量、v2 10%、v2 全量、暂停分发和撤回 v2，逐轮确认三组清单、真实 206 字节区间和过期指针拒绝。发布前应覆盖镜像滞后、网络切换、弱网超时、空间不足、下载中强杀、签名过期、业务初始化崩溃、紧急撤回与断网冷启动。

监控回调接收 checked、held、transfer、installed、current、activated、healthy、abandoned、failed、withdrawn、quarantined、rollback 等事件。transfer 给出载荷字节、重试计数和传输阶段耗时。搭配 UpdateOptions.TransferProgress 采集进度。回调异常记录在 LastObserverError，不中断提交。宿主应另报渠道、客户端版本、启动会话、RecoveryError、PersistenceError 与 LastCleanupError，禁止上传凭据和带鉴权参数的 URL。

值班时对照同渠道旧版本的下载失败率、校验失败率、启动就绪率和隔离率。超出项目阈值时先停止放量，排查是入口、镜像、内容还是业务问题。确认必须撤回时发布新序号，逐边缘核验，检查撤回事件与健康版本恢复，再决定是否放量。仓库未连接业务告警平台或实际 CDN。
