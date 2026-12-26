# 受保护热更新接入与值班手册

当前预发布版为 GGHotUpdate 和 GGHotUpdate.Editor 0.1.0-preview.8。传输层仍是 Transport 0.1.0-preview.6。示例面向配置表、AssetBundle 和 Lua 组成的完整版本集。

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
| release-selection.json 与 .bak | 指向当前安装和一个回退目标 | 候选未确认时，保留可用的已确认回退副本。两个指针都不可用时转入包内救援 |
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

在 GGResource 根目录执行。示例变量由发布作业提供，expires 是未来的 Unix 秒。Windows 可通过 --openssl 指定 Git for Windows 的 usr/bin/openssl.exe。上传凭据从 GG_RELEASE_TOKEN 读取。

```sh
python Tools/HotUpdate/publish.py "$OUTPUT" release-sets "$SET_ID" "$ORIGIN" \
  --sign-key "$PRIVATE_KEY_PATH" --key-id qa-2026 --channel qa --platform Android \
  --client 1.2.3 --require-group table --require-group bundle --require-group asset \
  --sequence "$SEQUENCE" --expires "$EXPIRES" --rollout 10
```

默认仅本地验证并打印签名入口的 SHA-256，不检查源站历史。首次初始化或旧环境迁移请先按上方发布作业表选择模式。执行正式变更时在相同参数后加 `--apply`。发布器校验所有文件，上传不可变分组和版本集，保存 release-sets/grants/序号.json 及签名检查点，最后使用强 ETag 条件写入 protected.json 并回读。源站需要支持 GET、PUT、If-Match、If-None-Match。相同序号只有完全相同的授权可以重试。不要用同一个版本 ID 表示不同的内容。

| 操作 | 选择的内容 | 授权要求 |
| --- | --- | --- |
| 放量 | 同一版本集 | 提高序号并设置新的 rollout，0 至 100 |
| 暂停新增安装 | 当前版本集 | 新序号，rollout 设 0。已激活的健康内容可以继续使用 |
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
