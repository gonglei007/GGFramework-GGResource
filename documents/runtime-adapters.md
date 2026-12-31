# GGHotUpdate 运行时接入

**preview.14 预发布版**　[回退预检、候选修复、确认超时和 CDN 深度检查](protected-release.md#preview14-投产检查)。核心、Editor 和所选适配器请统一使用 0.1.0-preview.14。

使用已发布基线时请统一选择 0.1.0-preview.14，按模式选装适配器。旧根和发布前缀的兼容条件见[升级前检查](protected-release.md#preview13-升级前检查)。

同一应用先在构建时选择运行时，启动时用代码创建对应适配器。客户端不根据网络返回的字符串反射创建类型。旧的无绑定版本集继续用原构造函数，已绑定的版本集必须显式配置匹配的宿主。跨模式迁移建议使用新安装根和独立渠道前缀，并保留旧主包的回退内容。

| 方案 | 附加 UPM 包 | 样例分组 | 已有版本的切换 |
| --- | --- | --- | --- |
| None | 无 | table、bundle | Immediate 或下一次启动 |
| ToLua | HotUpdate.ToLua、GGLua 以及项目自己的 ToLua 原生库和桥 | table、bundle、asset | 独立 VM 试算后立即切换，亦可延迟 |
| HybridCLR 社区版 | HotUpdate.HybridCLR、com.code-philosophy.hybridclr 10.0.0 | table、bundle、code | NextLaunch 或 RestartRequired |

当前已发布的四个包为 0.1.0-preview.14，编辑器另依赖 Mono.Cecil 1.11.6。继续显式提供 Transport preview.6 和 Versioning preview.1。新包目录为仓库根目录下的 `HotUpdate.ToLua` 和 `HotUpdate.HybridCLR`。在 UPM 选择 Install package from git URL，按需安装。

| 包 | Git URL |
| --- | --- |
| GGHotUpdate | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate#hotupdate-v0.1.0-preview.14` |
| GGHotUpdate.Editor | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate.Editor#hotupdate-editor-v0.1.0-preview.14` |
| GGHotUpdate.ToLua | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate.ToLua#hotupdate-tolua-v0.1.0-preview.14` |
| GGHotUpdate.HybridCLR | `https://github.com/gonglei007/GGFramework-GGResource.git?path=/HotUpdate.HybridCLR#hotupdate-hybridclr-v0.1.0-preview.14` |

[包级回归记录](hot-update.md#preview12-远端验收)列出了两次 Unity Regression 的结果。[Demo 运行时矩阵](https://github.com/gonglei007/GGFramework-Demo/actions/runs/52763531967)分别检查主工程 ToLua、纯资源和 HybridCLR。Windows 验证实际运行，Android 验证 APK 内容和签名。

## 构建与发布

1. 先确认目标平台。ToLua 需要本机可加载的绑定，Demo 还使用独立的 ggreward 预算插件。纯资源项目不安装任何代码适配包。HybridCLR 在项目中安装匹配的 IL2CPP 工具链，把业务规则放进独立 asmdef，加入 HybridCLR Settings 的热更新程序集清单，避免 AOT 主包直接引用该程序集。
2. 选择 GGFramework → Hot Update → Release Manager。选择代码运行时、主包兼容 ID 和整套激活策略。HybridCLR 环境可用时，点击生成桥接与 AOT 文件。按目标平台编译业务 DLL，按依赖顺序准备。将 DLL 作为 `code/<程序集名>.dll.bytes` 发布。把该主包实际裁剪出的补充元数据随主包交付，勿从其他平台、Unity 版本或其他构建复制。
3. 预览差异，确认版本集中的字段与客户端一致。由主包流水线生成 schema 1 配置并通过窗口载入。保留原有 output、version、groups，以下路径为示例。

```json
{
  "runtime": "HybridCLR",
  "host": "由下方 Fingerprint() 生成",
  "activation": "NextLaunch",
  "hybrid": {
    "target": "Android", "hybridVersion": "10.0.0",
    "strippedDirectory": "Build/Player/Android/AOT",
    "bridgeFile": "Build/Player/Android/MethodBridge.inc",
    "genericFile": "Assets/HybridCLR/Generate/AOTGenericReferences.cs",
    "assemblies": ["Rules.Base", "Game.Hotfix"],
    "metadata": ["mscorlib"],
    "entryType": "Game.Hotfix.Entry", "entryMethod": "Grant",
    "parameters": ["System.Int32"], "returnType": "System.Int32"
  }
}
```

4. host 应随主包 ABI、裁剪、AOT 泛型、桥接代码或业务接口的不兼容变动而升级。客户端必须内置同一个值。构建主包时，生成桥和裁剪文件后执行 `profile.host = profile.hybrid.Fingerprint()`，将结果写入主包的 PlayerHost 文本资源。归档 profile 和对应输入文件。后续热更使用归档值，禁止为通过校验临时重算或覆盖 host。指纹包含 Unity、目标、架构、裁剪级别、HybridCLR 版本、裁剪程序集内容、桥、泛型文件、白名单和调用约定。热更 DLL 字节由签名清单校验，不参与主包指纹。

5. 预览和发布均用 Cecil 读取托管元数据。code 组只放白名单中同名的可移植 IL 文件。按依赖在前、入口在后排列，引用须存在于前置 DLL 或对应的裁剪程序集，版本一致。最后一个 DLL 必须包含唯一的约定 public static 入口。Unity 裁剪掉 netstandard 2.1 标准外观程序集时，发布工具逐项核对其类型引用在裁剪后的基础类库中是否存在。此规则不放宽业务程序集依赖检查。指纹能发现构建输入变化，不能证明裁剪后每个成员、泛型实例和原生桥均可调用，发布前仍须执行目标 Player。平台与渠道还要由授权校验。签名覆盖完整版本集。候选与稳定版的三个字段必须一致。普通窗口上传不能替代[受保护发布](protected-release.md)。发布脚本中的 --require-group 参数逐个列出真实组名。

## 宿主接入

```csharp
var adapter = new HybridCode(Resources.Load<TextAsset>("PlayerHost").text,
    new[] { "Rules.Base", "Game.Hotfix" }, "Game.Hotfix.Entry",
    () => new[] { Resources.Load<TextAsset>("PlayerMetadata").bytes });
var manager = new HotUpdateManager<GameContent>(
    root, clientVersion, new[] { "table", "bundle", "code" },
    (view, ct) => PrepareGameAsync(view, adapter, ct), null, policy, Observe, adapter);
```

这里的 policy 是带客户端内置公钥的 ReleaseProtection。宿主工厂按同一 ReleaseView 读取配置与资源，最后调用 adapter.Open(view)，按固定的 Entry 接口做无副作用的业务测试。工厂抛错前释放自己取得的会话和资源，成功时把所有权转给 GameContent.Dispose。仅调用 Open 不能替代向管理器传入 binding。初次安装没有旧内容时直接准备并验证候选。

- ToLua 用 `ToLuaCode<TVm>`，其中 TVm 实现 ILuaRuntime、IDisposable。提供按组目录创建独立 VM 的函数和注册、检查回调。Open 返回 LuaPatchSession。调用真实业务入口并验证输出后再交给管理器提交。预算和原生绑定由宿主控制。
- 纯资源用 `new ResourcesOnly(host)`，在宿主工厂只读表和资源。None 不提供脚本解释器，业务逻辑随主包更新。
- 新适配器可继承 `CodeAdapter<TSession>`。Preflight 不得触发加载或改变现有运行时。Open 只在候选工厂调用，无法撤销的加载必须声明 RequiresRestart，并固定延迟策略。

## 延迟激活和恢复

1. 有旧版时，先完成业务交接并 ConfirmHealthy。更新返回 NextLaunch 或 RestartRequired 表示选择记录保存了 queued。前者等自然重启，后者由宿主提示重启。两者都保持当前整套内容，不能把排队当成安装成功。通过 HasQueuedRelease 查看状态，CancelQueuedRelease 取消。
2. 下一进程 RestoreAsync 或受保护的 UpdateAsync 复核记录、授权、文件和业务，再提交新 Active。强制在线的项目先 UpdateAsync。收到暂停或其他目标时不能在线启用过期计划。离线客户端只有在已获授权的有效窗口中才可能离线恢复。
3. 延迟模式通过 QueueRollbackAsync 复验并登记上一套，下一进程加载。若仅重新创建管理器或返回登录场景，仍属于同一进程。Immediate 使用 RollbackAsync。
4. 载入 DLL 后不能依赖 Dispose 卸载程序集。加载或预检失败并且 RequiresRestart 为真时，停止业务并提示重新启动。保留签名日志、失败计数和最后健康选择。不得在已加载部分程序集的进程里继续切换到另一套 DLL。代码有可信来源仍需验证功能，HybridCLR 不提供 Lua 样例的执行预算或安全沙箱。

[官方平台支持](https://www.hybridclr.cn/docs/basic/supportedplatformanduniyversion) · [程序集加载](https://www.hybridclr.cn/docs/basic/runhotupdatecodes) · [Demo 矩阵](https://github.com/gonglei007/GGFramework-Demo/tree/main/tools/runtime-matrix)
