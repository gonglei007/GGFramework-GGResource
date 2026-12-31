# JSON 发布配置与 Release Manager

**preview.14 预发布版**　[回退预检、候选修复、确认超时和 CDN 深度检查](protected-release.md#preview14-投产检查)。核心、Editor 和所选适配器请统一使用 0.1.0-preview.14。

[preview.14 的运行时选择与发布配置](runtime-adapters.md)。HybridCLR 配置需要补齐 hybrid 契约并由主包生成 host。旧的无绑定配置沿用原行为。

请同时安装 GGResource 的 [HotUpdate.Editor 和运行时 preview.10](hot-update.md#upm-安装与版本兼容)。旧的 `hotupdate-editor-v0.1.0-preview.8` 标签没有这个窗口。编辑器包增加 Unity Newtonsoft JSON 3.2.2 依赖，运行时协议和旧单组 `ReleasePublisher.Build -ggRelease` 入口保持不变。

preview.14 请同时更新运行时和编辑器包。正式环境使用受保护发布工具。创建新契约时必须另选独立的发布前缀，旧契约的历史检查点不能用新主包覆盖。操作说明见[升级前检查](protected-release.md#preview13-升级前检查)。

## 第一次发布

在 Unity 工程中创建 `HotData/table/items.csv` 和 `HotData/scripts/Hotfix/Reward.lua`，分别写入非空内容。将以下配置存为项目根目录下的 `release.json`。

```json
{
  "schema": 1,
  "output": "Build/Releases",
  "version": "v1",
  "groups": [
    {
      "group": "table", "version": "v1", "source": "HotData/table",
      "include": ["**/*.csv"], "exclude": ["**/debug/**"],
      "clients": ["1.2.*"], "zip": true
    },
    {
      "group": "asset", "version": "v1", "source": "HotData/scripts",
      "include": ["Hotfix/**/*.lua"], "exclude": [],
      "clients": ["1.*.*"], "zip": false
    }
  ]
}
```

1. 选择 **GGFramework → Hot Update → Release Manager**，点「打开 JSON」。也可以直接在窗口添加、移除和编辑资源组，再用「另存 JSON」保存。
2. 点「预览差异」。首次发布会列出两组新增文件，预览不写输出目录。确认后点「发布到本地目录」。查看 `Build/Releases/release-sets/v1.json` 和 `current.json`。
3. 修改 items.csv，点「生成下一版」。工具扫描已有的 vN 版本集和待构建组的版本目录，按最大序号加一，不复用已回滚的版本号。也可手填独立的组版本和版本集标识。
4. 只更新表时，将 asset 勾选为复用并填回 v1。JSON 也可以直接使用 `{"group":"asset","version":"v1","reuse":true}`。该组沿用完整描述和兼容范围，重新校验已有快照。发布 v2 后应看到 table@v2 与 asset@v1。
5. 在 [Demo 中体验三组发布](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/hot-release.md#用-json-发布三组资源)。Bundle 组接收已构建的 Bundle 及其 manifest，资源导入和 BuildPipeline 仍由产品控制。

## 配置与差异

| 字段 | 规则 |
| --- | --- |
| schema / output / version | 格式版本为 1。输出及源目录相对 Unity 项目根目录，使用 /，目录不允许重叠、越界或链接。每个平台和渠道使用独立输出目录。 |
| group / version | 组名大小写不重复，版本目录和版本集不可覆盖。版本集名保留 current、protected，组名保留 release-sets。 |
| source / include / exclude | 包含至少一个规则。匹配区分大小写，* 和 ? 不跨目录，** 匹配任意层级，排除优先。窗口用英文逗号分隔。忽略 .meta，拒绝空组、零字节文件和发布器保留名称。 |
| clients | 三段客户端版本模式，默认 *.*.*。所有组至少存在一个共同适用版本。 |
| zip / reuse | zip 开启额外的全量 achieve.zip。每个新组保留散文件，有基线时生成文件级 delta.zip。reuse 组无需提供源文件。 |

差异基线是本地 release-sets/current.json 中各组固定的版本。窗口列出新增、修改、删除和整组移除。散文件估算以保留组的旧内容为基础，按 SHA-256 跨组去重，不计清单、压缩、断点、重试和额外缓存。实际传输量由客户端计划决定。

发布会重新检查配置、源文件与基线。待构建的快照在临时目录完成校验后才移入版本目录，最后切换组合入口，不推进各组独立的 current.json。发布途中如遇磁盘故障，已经移入的不可变快照可能保留。核实后复用或选择新版本号，勿覆盖历史。若版本集文件已经生成，可用 [RollbackSet 重新校验并选中](hot-update.md#跨分组版本集)。

## 批处理与源站

```text
Unity -batchmode -nographics -quit -projectPath <项目绝对路径> -executeMethod GGFramework.GGHotUpdate.Editor.ReleasePublisher.BuildProfile -ggProfile release.json
```

本地发布完成后，可以填写普通 HTTPS 源站（本机测试可用 HTTP），点「选择发布脚本并上传」，选择可信 GGResource 克隆中的 [Tools/HotUpdate/publish.py](../Tools/HotUpdate/publish.py)。确认目标和版本后，脚本上传不可变文件、回读验证，最后条件更新普通入口。Console 显示结果。保持窗口打开，待上传完成后再重新编译或退出编辑器。

编辑器进程需能从 PATH 找到 Python 3.9+（Windows 使用 python.exe，其余平台使用 python3）。凭据通过进程环境变量 `GG_RELEASE_TOKEN` 提供，源站、凭据与脚本路径都不写入配置。只做本地验证可在 GGResource 根目录执行以下命令，按实际目录替换路径。

```text
python Tools/HotUpdate/publish.py <输出目录绝对路径> release-sets v2 https://example.invalid/channel
```

生产签名、撤回和灰度继续使用[受保护发布流程](protected-release.md)。窗口中的普通上传不会推进 protected.json。

## 回归

在消费项目 manifest.json 的 testables 中添加 `com.gonglei.ggframework.gghotupdate.editor`，运行 Edit Mode 的 `ReleaseProfileTests`。测试覆盖窗口加载、JSON、增删改、复用、新旧入口隔离、过期预览、快照损坏和越界输入。原有发布工具测试见 [Tools/HotUpdate](../Tools/HotUpdate)。
