# GGResource Loading 0.1.1

将以下依赖合并到 Unity 工程 Packages/manifest.json，提交生成的锁文件。先安装 Core 和 Groups。取消目标绑定时立即撤销其订阅，保留其他目标和预加载。

```json
{
  "dependencies": {
    "com.gonglei.ggframework.core": "https://github.com/gonglei007/GGFramework-Core.git#v0.4.0-preview.3",
    "com.gonglei.ggframework.ggresource.groups": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.groups#groups-v0.1.0-preview.3",
    "com.gonglei.ggframework.ggresource.loading": "https://github.com/gonglei007/GGFramework-GGResource.git?path=/GGResource/Packages/com.gonglei.ggframework.ggresource.loading#loading-v0.1.1",
    "com.unity.modules.unitywebrequest": "1.0.0"
  }
}
```

Unity 6000.3.13f1 起。宿主显式安装 Core 0.4.0-preview.3、GGResource Groups 0.1.0-preview.3 和 UnityWebRequest 模块。

| 框架机制 | 宿主决策 | 兼容约束 |
| --- | --- | --- |
| GroupedAssetLoader 按键合并请求、限制并发、绑定最新目标 | 指定组、标签、并发、预算、显示及释放回调 | 主线程操作。每个加载器同时服务一个组。Load 不传目标时预加载，直接设置其他资源前调用 Unbind |
| WebAssetReader 管理 UnityWebRequest、协程与取消 | 提供请求工厂和解码函数，决定地址、超时、资源类型与权重 | 自定义读取器也可同步完成。每次读取至多回调一次，成功转交独占资源，迟到结果也由加载器释放，返回的句柄只管本次读取 |
| Core 缓存独占资源，Groups 只借用 | 内容不可见后调用 BeginGroup，低内存调用 TrimUnused | 预算约束闲置资源。可见项固定至换组，同名换组也使旧令牌失效。CancelPending 保留已固定项，Release 清空，Dispose 终止使用 |

回收回调不得重入缓存。解码函数在返回前对中间对象负责。关闭宿主前取消读取，销毁时释放加载器。失败时检查 Error 或订阅 Failed。避免把存档、路由、图集优先级或具体游戏资源路径写入加载器。

Loading 0.1.2 依赖 Groups preview.4，使用实例绑定的资源句柄。

本版 0.1.3 对齐 Groups 0.1.0-preview.5。绑定仍通过 FindAsset 和 ListenAsset 借用资源，解绑不转移所有权。
