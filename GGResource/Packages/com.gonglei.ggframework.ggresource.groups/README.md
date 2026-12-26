# GGResource Groups

按组组织 Unity 对象的读取队列、缓存、订阅和释放。包 ID 为 `com.gonglei.ggframework.ggresource.groups`，程序集为 `GGFramework.GGResource.Groups`。支持 Unity 6000.3 起的工程，本轮验证使用 6000.7.0f1。无需安装 Core、Loxodon 或其他 GGResource 包。

在 Package Manager 中选择 **Install package from git URL**。有自定义 asmdef 时引用上面的程序集。

```text
https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.groups#groups-v0.1.0-preview.3
```

<a id="asset-lookup-and-lifetime-on-main"></a>

## 借用、持有与取消

所有调用和后端回调都在 Unity 主线程执行。名称按组、Tag 和资源名匹配。读取后端按路径及选择器查找资源，交付对象使用去掉扩展名的 `asset.name` 注册。

| 操作 | 时机和责任 |
| --- | --- |
| `FindAsset` / `Find` | 立即借用对象或条目，未命中返回 null，不增加引用。需要条目元数据时使用后者。 |
| `AcquireAsset` / `Listen(..., retain: true)` | 一次订阅，交付前先计入一份持有。命中缓存时在返回句柄之前同步回调。未命中则等候后续发布。两者都不会启动读取。 |
| `EntryCount` / `ListenAsset` | 只读计数或一次性借用资产。计数不创建表，取消监听不会释放缓存对象。 |
| `Listen(...)` | 默认只监听一次，回调内借用条目。需要跨帧使用时显式持有。 |
| 句柄 `Dispose()` | 交付前撤销本次等待，交付后归还当时绑定的条目。重复调用安全。其他监听及在途读取继续。 |
| `Add` / `Start` | 登记并处理请求。每组串行，不同组可并行。再次 Start 会重新遍历已登记请求，缓存命中可同步完成。 |
| `Reset` / `Start(..., replaceBatch: true)` | 令旧批次失效，前者还移除请求列表。缓存与按键订阅保留。宿主负责取消不再需要的等待。 |
| `Clear(group)` / 管理器 `Dispose()` | 前者强制结束本组所有等待、持有与批次，组名可重用。后者清理所有组并关闭管理器。两者都无法中止后端 I/O。 |

```mermaid
flowchart TD
    A["订阅同一个资源"] --> B{"已缓存？"}
    B -->|"是"| C["同步交付并持有"]
    B -->|"否"| D["等待宿主加载或 Put"]
    D -->|"提前 Dispose"| E["仅撤销该订阅"]
    D -->|"交付"| C
    C --> F["Dispose 归还绑定条目"]
    F --> G{"仍有其他条目或持有？"}
    G -->|"有"| H["其他持有者继续使用"]
    G -->|"无"| I["回收自有对象，后端对象由宿主清理"]
```

## 最小用法

```csharp
using GGFramework.GGResource.Groups;
using UnityEngine;

// 宿主提供 ReadGroupResource read。先取得句柄，再启动这一页的批次。
var groups = new ResourceGroups(read);
var visible = true;
var page = groups.AcquireAsset("shop", ResourceTag.UI, "icon", icon =>
{
    if (visible) Debug.Log(icon.name);
});
// 命中时，上面的回调可能已经触发了关页逻辑。
if (!visible) page.Dispose();
else
{
    groups.Add("shop", new GroupResourceRequest<ResourceTag>("icon", ResourceTag.UI, "ui", 0));
    groups.Start("shop", null, error =>
    {
        if (error != null || !groups.FindAsset("shop", ResourceTag.UI, "icon"))
        {
            page.Dispose();
            if (error != null) Debug.LogException(error);
        }
    });
}

// 关页时执行
visible = false;
page.Dispose();
// 该组所有使用者都退出后执行
groups.Clear("shop");
// 宿主最终退出时执行
groups.Dispose();
```

缓存命中时应先完成生命周期登记，或在回调返回后复查页面代次并立即归还过期句柄。不要在回调里依赖尚未赋值的句柄。按键交付时先为同一批监听者绑定持有，再依次调用。回调中可撤销后续等待。同步命中的回调抛错会归还并向调用者抛出，延迟交付的错误会归还该份持有并记录异常，其他监听者继续。

### 完成、空结果与重试

后端先交付零到多个对象，最后调用一次 `completed(error)`。优先级 0 先结算，全部完成后报告首个错误。空队列立即成功。后端返回 null 对象不会触发订阅。为兼容旧后端，零个对象后 `completed(null)` 仍表示读取已结束，无法保证指定对象存在。缺失时建议后端显式返回异常。整包空结果不会标记为完整缓存。已交付的对象不会因后续错误自动回滚。

请求与按键监听各有生命周期。失败或空结果后，放弃等待的宿主应立即释放句柄，再登记下一次等待，否则旧订阅仍能收到同名发布。清组、批次替换或退出后，旧批次不能再写缓存、改动复用请求的加载状态或报告完成。后端仍须负责自身的中止和清理。

### 所有权与兼容

- 默认读取结果由后端持有。所有依赖组退出后，宿主才能卸载 Bundle。运行时创建的副本可用 `Put`（默认接管）或泛型构造参数 `ownsLoadedAssets: true` 移交。只对可销毁的对象移交所有权，包括迟到的结果。共享检查限定在同一个管理器内。
- 同名替换后旧句柄仍指向旧条目。最后一份持有归还时移除对应条目，自有对象在最后一组也归还后销毁。播放模式下观察原生对象销毁需等到帧末。清组优先于持有，应放在消费者退出之后。
- 旧 `Retain` 和 `Release` 均按调用时的当前条目配对。按名释放不会扣减句柄持有，但能移除零引用缓存。被替换的按名持有条目保留至清组。跨替换请使用句柄。旧的可变 `GetTable` 仍兼容，直接改字典会绕过生命周期管理。

## 升级与回退

从 [preview.1](https://github.com/gonglei007/GGFramework-GGResource/tree/groups-v0.1.0-preview.1) 或 `747d8a0` 切换时只改 manifest 的 Groups 地址，等待 Unity 更新锁，确认 source 为 git 且 hash 等于标签解引用提交。原有 Listen、Retain、Release 调用可保留。回退时先撤回使用新 API 的消费代码，再成组恢复 manifest 与 packages-lock，重新打开工程检查实际版本。不要并装源码副本。

[变更记录](CHANGELOG.md) · [独立宿主与 Demo 调用审查](https://github.com/gonglei007/GGFramework-GGResource/blob/main/documents/groups-lifetime.md) · [Demo 双组示例](https://github.com/gonglei007/GGFramework-Demo/blob/main/documents/resource-groups-showcase.md)

Groups preview.4 兼容旧 Retain / Release，同键按持有顺序释放具体实例。没有待配对的 Retain 时仍允许移除无持有的缓存。Clear 结束本组全部持有，之后不能再用旧名称释放。新调用统一使用 AcquireAsset 返回的句柄，允许乱序和重复释放。

### preview.5 迁移

业务查询用 FindAsset，观察用 ListenAsset，持有用 AcquireAsset，释放该次持有用返回的句柄。诊断使用 EntryCount 或 Inspect 的实时只读 IResourceInfo。读取不延长生命周期。资源生产者通过 RegisterAsset 注册，只有组所有者调用 Clear。

旧 GetTable 返回独立字典，写入副本不再更新缓存。GetTable、Find、FindBundle、Listen 在 0.1.x 保留兼容入口，最早在 0.2.0 移除。条目标识和引用计数已禁止外部写入，旧版直接读写 refCount 字段的 DLL 需要重新编译。乱序释放请使用句柄。
