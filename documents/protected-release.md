# preview.6 受保护热更新接入与值班手册

适用于 GGHotUpdate 和 GGHotUpdate.Editor 0.1.0-preview.6 预发布包。传输层仍是 Transport 0.1.0-preview.6。示例面向配置表、AssetBundle 和 Lua 组成的完整版本集。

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

默认仅本地验证并打印签名入口的 SHA-256。执行正式变更时在相同参数后加 `--apply`。发布器校验所有文件，上传不可变分组和版本集，保存 release-sets/grants/序号.json，最后使用强 ETag 条件写入 protected.json 并回读。源站需要支持 GET、PUT、If-Match、If-None-Match。相同序号只有完全相同的授权可以重试。不要用同一个版本 ID 表示不同的内容。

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
    await manager.UpdateAsync(protectedEndpoint, options, token);
} catch (IOException) when (manager.Active != null) {
    // 仅在业务允许离线使用时继续。网络错误可保留已验证的本地运行时。
}
if (manager.Active == null) {
    ShowRepairOrBuiltInContent();
    return;
}
await EnterGameAndCheckLuaAsync(manager.Active.Runtime, token);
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
