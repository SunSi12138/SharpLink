# RFC-502　RuntimeContext 与资源所有权

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　独立设计

同一个节点的正反向调用复用基础资源，按显式租约回收。

## 共享的最小单位

4.1 的反向客户端和反向服务沿用正向配置，每条反向连接仍会创建独立上下文。例如快照留存上限为 1 MiB，正向加两条反向连接就有三份预算。5.0 的 Node 默认持有一个 `SharpLinkRuntimeContext`。同一 Node 的端点、集群子目标和两个调用方向均借用它。独立进程级单例会把互不相关的应用绑在一起，因此只允许显式跨 Node 共享。

| 范围 | 拥有的状态 | 禁止跨界的内容 |
|---|---|---|
| Context | 时钟、静态清单事实、Codec 工厂、字节池、DTO 留存总额 | 服务实例、可调用权限、对端身份 |
| Node | 模块引用、当前服务快照、策略、部署代次、Peer 索引 | 其他 Node 的服务和可见性 |
| Endpoint | 暴露列表、传输配置、连接监督器、入口配额 | 会话路由、协商窗口 |
| Session / 方向 | 已协商能力、方向授权、路由、信用、待完成项 | 连接替换后复用旧表 |
| Call | 捕获的策略和代次、截止时间、租约、缓冲所有权 | 同连接其他调用的资源 |

## 取得与回收

`Build()` 创建自有上下文，或以 `UseRuntimeContext(shared)` 取得租约。共享模式下在 Node 再指定同一个池或时钟应在 Build 时报告冲突。协议默认值可共享，实际协商值只保存在会话。对可回收模块使用程序集实例与代次标识区分缓存，禁止用类型全名作为跨代共享键。

所有者释放时停止接受新 Node；已取得租约的节点仍可创建会话。最后一个 Node 退出并且残留的编解码、发送和流清理租约都已归还后释放缓存。禁止在分派热路径为每帧增减 Context 的全局引用。会话借用其所属 Node 的生命周期，可能逃逸到异步清理的缓冲单独持租约。

## 内存边界与验收

`MaxPooledDtoSnapshotBytes` 只计池中未使用的 DTO 快照。归还前原子预留字节，不足就丢弃。借出时减计数。在用、队列、传输缓冲另行记账，详见 [RFC-511](./RFC-511-send-scheduler.md)。无需清空所有节点缓存才可释放一个已撤模块。

- 以两个 Node、三条会话、两个方向复现 1 MiB 用例。所有空闲快照合计不超过 1 MiB；上限为零时无留存。测量活跃峰值并与留存分列。
- 两个 Node 注册同一插件，撤掉其中一个后另一端仍能解码。释放最后一个使用方后，弱引用探针应能观察到回收。
- 运行故障注入，覆盖建立会话失败、流提前结束、调用超时后迟归还缓冲。每项只归还一次，计数最终归零。

## 4.1 设计依据

- [src/SharpLink.Runtime/SharpLinkRuntimeContext.Sharing.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/SharpLinkRuntimeContext.Sharing.cs)
- [src/SharpLink.Runtime/SharpLinkRuntimeContext.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/SharpLinkRuntimeContext.cs)
- [doc/peer-rpc.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/peer-rpc.md)
- [test/SharpLink.UnitTests/Builder/SharedRuntimeContextTests.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.UnitTests/Builder/SharedRuntimeContextTests.cs)
