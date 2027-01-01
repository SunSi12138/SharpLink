# RFC-516　Generic Host、依赖注入与作用域

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-501](./RFC-501-node.md) · [RFC-515](./RFC-515-topology.md)

用命名节点管理托管启动、作用域、健康检查和反向释放。

## 一个宿主管理多个命名 Node

4.1 分别注册托管客户端、监听服务与多集群协调器。5.0 以节点名作为 DI 键。宿主按名称构建一次 Node，将所有本地服务声明编译为 [RFC-503](./RFC-503-service-registration.md) 操作，然后调用 `StartAsync`。允许重复配置同一名称，但禁止重复占用同一端点名或静默覆盖服务。

```csharp
services.AddSharpLinkNode("worker", b => b.DialTcp("hub", host, port));
services.AddSharpLinkService<IWorker, Worker>("worker",
    expose: Expose.On("hub"), lifetime: RpcLifetime.Session);
```

需要在运行中变更的组件用 `ISharpLinkNodeAccessor` 按名取得本地已启动节点，再调用同一组 `CreateServiceAsync` / `ReplaceServiceAsync`。不在构造函数内同步等待远端。应用可给数个节点注入同一个外部 Context，默认每个命名节点独立。

## 对象与作用域

| 来源 | 存活范围 | 释放责任 |
|---|---|---|
| 外部传入实例 | 调用方定义 | 框架返回排空结果，不主动释放 |
| DI 中已归容器所有的对象 | 对应根或子作用域 | 由容器释放，运行时不重复 Dispose |
| 框架工厂拥有的 Singleton | 本服务代次 | 旧代最后一次使用结束后释放 |
| Session | 会话、方向与服务代次 | 首次使用时构造，彻底退出后销毁 |
| Call | 单次入站执行 | 流尾和异步清理结束后销毁 |

`Session` 不等于 QUIC 父连接。作用域懒创建的并发赢家唯一，失败不得把半初始化实例放入缓存。管理对象同时支持同步和异步释放时优先走异步路径。注入的外部时钟、认证器和 transport factory 在交付时声明是否转移所有权。

在用户工厂中直接返回 Microsoft DI 解析的服务时，根容器或原作用域保留释放责任。这也适用于从 `GetServices<T>()`、`GetKeyedServices<T>(key)` 返回的已物化服务列表中选取的实例。跟踪仅在本次工厂调用期间生效，不会为了判断归属再解析一次瞬态服务。工厂另行构造并返回的实例仍按所选的服务生命周期释放。

从工厂参数再次解析 `IServiceProvider` 后取到的对象沿用原工厂的归属追踪。普通和带键解析都遵循此规则，根容器创建的单例只由容器释放，经工厂返回的同一实例不会被节点的调用或代次清理重复释放。

## 失败与验收

启动失败反向撤销已启动节点、服务和租约，保留首个故障及清理错误。停止时先禁止新拨号和接入，再按宿主剩余期限并发排空，最后释放容器。只构建未启动的宿主不得已占端口。验证键名冲突、循环依赖、同一服务替换期间遗留长流、只构建即销毁、共享上下文两个节点交错停止。健康检查按节点名暴露本地状态和独立目标就绪结果。

## 4.1 设计依据

- [src/SharpLink.Hosting/HostExtensions.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Hosting/HostExtensions.cs)
- [src/SharpLink.Hosting/HostExtensions.RuntimeContext.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Hosting/HostExtensions.RuntimeContext.cs)
- [src/SharpLink.Hosting/SharpLinkHealthChecks.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Hosting/SharpLinkHealthChecks.cs)
