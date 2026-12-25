# GGResource Groups 变更记录

## 0.1.0-preview.3

新增 EntryCount 和 ListenAsset。Loading 查询数量和订阅资产时不再访问可变表与条目。

## 0.1.0-preview.2 · 2026-12-20

- 首次将 `FindAsset` 即时借用与 `AcquireAsset` 一次性持有接口纳入发布标签。兼容旧 Listen、Retain、Release 和条目查询。
- 重置、清组或替换批次时结束活动请求的 loading 状态，忽略旧完成回调对新请求的写入。
- 清组归零已失效条目的持有数。保留的旧句柄再次释放不会影响新条目。
- 回收失效读取迟到的自有对象，仍由其他组引用的对象推迟到最后一组退出。默认借用后端的资源仍交由后端释放。
- 新增 12 个边界用例和独立旧接口宿主。[安装、生命周期与回退](README.md)

## [0.1.0-preview.1](https://github.com/gonglei007/GGFramework-GGResource/tree/groups-v0.1.0-preview.1)

首个独立分组队列、缓存与订阅预览版。
