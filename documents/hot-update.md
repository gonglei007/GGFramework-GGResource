# GGHotUpdate、GGLua 与发布工具

[热更新交互架构图](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html) · [文件校验失败](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#digest) · [Lua 候选虚拟机加载失败](https://gonglei007.github.io/GGFramework-Docs/architecture/hot-update-architecture.html#syntax) · [Demo 验证步骤](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/hot-release.md)

Unity 6000.7 公开预览版 `0.1.0-preview.1`。三个 Git 标签都指向 [d97ea7c](https://github.com/gonglei007/GGFramework-GGResource/commit/d97ea7c9b07ff9c4986b860cd9be0573340a65f5)。Release 附件供离线安装，Demo 直接使用标签。

[GGHotUpdate 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-v0.1.0-preview.1) · [GGLua 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/lua-v0.1.0-preview.1) · [GGHotUpdate.Editor 发布页](https://github.com/gonglei007/GGFramework-GGResource/releases/tag/hotupdate-editor-v0.1.0-preview.1)

将下面的依赖合入项目 `Packages/manifest.json`，保留其余包。只使用 GGLua 时可单独安装。GGHotUpdate.Editor 需要 GGHotUpdate，后者需要显式提供 Transport 和 Versioning 的 Git 来源。可对照 [Demo 清单](https://github.com/gonglei007/GGFramework-Demo/blob/1eca736ca20e755ff4bca524fc6b0f151b74244c/unity_project/Packages/manifest.json) 与 [依赖锁](https://github.com/gonglei007/GGFramework-Demo/blob/1eca736ca20e755ff4bca524fc6b0f151b74244c/unity_project/Packages/packages-lock.json)。

```json
{
  "dependencies": {
    "com.gonglei.ggframework.ggresource.versioning": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.versioning#fb82f48dd87934ad800cc98716f3bf1b920df46a",
    "com.gonglei.ggframework.ggnetwork.transport": "https://github.com/gonglei007/GGFramework-GGNetwork.git?path=/Transport#c9883069717586a478aa5c21b57b15553da566f1",
    "com.gonglei.ggframework.gghotupdate": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate#hotupdate-v0.1.0-preview.1",
    "com.gonglei.ggframework.gglua": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/Lua#lua-v0.1.0-preview.1",
    "com.gonglei.ggframework.gghotupdate.editor": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate.Editor#hotupdate-editor-v0.1.0-preview.1"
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

在 Unity 主线程调用。每个组使用独立的版本目录，按项目需要将下列步骤放进 GGClient 的 StartupStage。界面用 Progress 更新阶段和文件数，Confirm 接收缺失文件数和未压缩字节数，旧清单未提供尺寸时为 -1。取消或失败时调用方可读取之前的版本并决定是否进大厅。若业务要求两组同时切换，需要另外协调组间版本。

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
- 识别 `code=200`、`data.plistName`、`enableClientVersions`、`version`、`dataUrlList`、`tablesMD5`，三段版本逐段匹配通配符。按顺序尝试镜像。客户端支持 HTTPS 和回环 HTTP，旧 HTTP 源站需要在接入层升级。默认使用 SHA-256，旧版 `/路径|MD5[|长度]` 需显式打开 `AllowLegacyMd5`，只用于可信的历史内容迁移。旧表组默认尝试 `achieve.zip`，解压或校验失败逐文件补齐。缺少清单摘要的旧格式不能验证发布者，Lua 内容应使用可信入口及独立校验策略。
- 每次获取清单并比对文件内容，修复同版本、同长度的损坏。校验后用 BundleVersionStore 整组切换，未列入新清单的文件留在旧快照。重启检查继承 Version Store 的清单和文件尺寸规则。新版本只允许非空普通文件，路径使用正斜线。每组只允许一个写入者。
- 可用 `Authorize` 校验发布策略，例如对照受信任配置中的清单摘要。摘要本身不能证明来源。写入前的文件大小检查与激活时的哈希校验同步执行，大型项目需评估主线程时间、下载临时空间与回退版本空间。

### Lua 适配

实现 `ILuaRuntime.Load/HasFunction/Call`，路径相对已验证的内容目录。用 `LuaPatches.AddHotfixLuaFile("Reward", "Hotfix/Reward_HF.lua")` 注册，通过 `HasPatch("Reward","Grant")` 判断后调用 `CallPatch`，没有补丁就执行原 C# 方法。沿用 `Reward_HF.Grant` 和首返回值约定。每个 VM 的每个文件只加载一次。宿主可在 ValidateContent 中先检查 Lua，再用 `LuaPatchSession<T>.Activate` 创建新 VM 注册并检查所需函数，失败时原 VM 保持可用。文件选择与内存 VM 是两个独立步骤。

Demo 的 `LuaInject` 兼容旧生成绑定，`ReleaseExercise` 以原有 ToLua 插件实际执行数值示例。包不附带原游戏业务脚本、第三方原生库或自动改写任意 C# 方法的工具。接入其他项目时要保留相应的 C# 补丁调用点和平台绑定。

## 构建、发布和回滚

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
2. `table/v2/` 存放完整内容、`files.txt`、`release.json`、`delta.zip`、`removed.txt` 以及选配的 `achieve.zip`。增量 ZIP 和删除列表供构建系统使用。客户端从清单计算自身差异，可跨版本更新。局部重发可以重复上传同一份产物，不能覆盖同一版本的不同内容。
3. `python Tools/HotUpdate/publish.py Build/Releases table v2 https://origin.example.com/game` 默认只做本地校验。显式添加 `--apply` 才会上传。按需通过环境变量 `GG_RELEASE_TOKEN` 提供 Bearer 令牌。源站需支持 GET、PUT、If-None-Match、If-Match 和强 ETag。不可变对象逐个上传回读，最后更新 `table/current.json`，并对入口设置 no-cache。仅上传运行时需要的文件。源站和 CDN 的路径前缀须一致。
4. 本地使用 `ReleasePublisher.Rollback(output,"table","v1")`。远程回滚用同一发布命令选择之前的 v1。发布失败后如入口写入已发生，需先检查源站 current.json 再重试。具体 CDN 的刷新、预热、鉴权与渠道上线审批由发布环境配置。
5. `python -B Tools/HotUpdate/verify_origin.py ../GGFramework-Demo/unity_project/Assets/StreamingAssets/ShowcaseBundles/Releases` 用本地 HTTP 服务验证真实构建产物，包含模拟上传中断及回滚。
