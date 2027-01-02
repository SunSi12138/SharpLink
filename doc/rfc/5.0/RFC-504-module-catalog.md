# RFC-504　模块目录、依赖与卸载

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-503](./RFC-503-service-registration.md) · [RFC-517](./RFC-517-generator.md)

区分代码资产和对外提供的服务，支持模块引用、代次切换与可回收加载。

## 资产与发布分离

4.1 的注册接口接受已经加载的 `Assembly`，其中可能只有契约、Codec 或集群路由。5.0 允许服务注册和纯资产导入共享事务机制。只有 `CreateServiceAsync` 可以使服务对外可用。

```csharp
await using var contracts = await node.ImportModuleAsync(contractAssembly, ct);
await using var plugin = await node.CreateServiceAsync(implementationAssembly,
    expose: Expose.On("shop"), cancellationToken: ct);
var retired = await plugin.RemoveServiceAsync(cancellationToken: ct);
await retired.Retirement.WaitAsync(ct);
```

`ImportModuleAsync` 返回资产租约；同一 Node 上导入同一程序集实例复用已验证的资产，取得独立引用。释放只撤销本次引用。`CreateServiceAsync(assembly)` 在同一事务内隐式取得所需资产租约，创建服务组。已有显式导入时共享资产，不能重复发布服务。来自不同加载上下文的同名类型无法互换。

## 依赖图与提交

- 目录项键为上下文内的程序集实例身份和生成清单标识。每个 Node 持有独立引用集合。导出契约、方法和 Codec 的可见性各自验证。静态基座只读。
- 候选按依赖顺序校验 ABI、布局、必需 Codec 和声明的服务。跨模块环形依赖拒绝并报告路径。同名契约仅允许同一个所有者执行换代。外部依赖的修订变化导致本次提交失败。
- 禁止先向全局 Codec 字典插入候选再回滚。先构建候选引用图与目录投影，在 [RFC-503](./RFC-503-service-registration.md) 的快照交换中同时生效。撤销服务后，模块若仍有其他持有者，报告 `InUse` 及持有类别，不强行卸载。
- 替换纯契约依赖时先引入新版资产，逐组切换依赖方，再释放旧版。持有同一契约 ID 的多个版本按模块身份精确解析。没有明确目标时禁止猜测。

## 何时才可以卸载

新请求停止后，等待旧调用、流的物理尾部、代理或编译计划、适配器和依赖方释放。失效的代理不能通过强引用永久占用通用缓存。`ReferencesReleased` 只说明框架的对应持有已归还。应用还要释放保存的 Type、委托、DTO 和 Assembly，自己管理可回收加载上下文。框架不得为验证回收而在业务进程强制 GC。NativeAOT 使用静态清单，动态导入在准备阶段报告 `PlatformNotSupported`。

## 验收

以单独的 contracts.dll 和两个共享它的插件测试，先撤销一个，另一个保持服务。截断升级事务、重复导入、相同名称不同类型身份、跨 Node 引用、最后一个枚举器迟释放均须有独立断言。使用可回收 ALC 和弱引用验证旧代在最后一次释放后可回收。卸载失败的报告须能指出仍在用的类别。

## 4.1 设计依据

- [src/SharpLink.Abstractions/ISharpLinkAssemblyRegistry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/ISharpLinkAssemblyRegistry.cs)
- [src/SharpLink.Server/SharpLinkServer.AssemblyRegistration.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/SharpLinkServer.AssemblyRegistration.cs)
- [src/SharpLink.Client/ClientAssemblyRegistry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Client/ClientAssemblyRegistry.cs)
- [doc/dynamic-modules-and-multicluster.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/dynamic-modules-and-multicluster.md)
