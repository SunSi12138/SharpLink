# Generator 子系统架构

返回[架构总览](architecture.md)。生产项目的引用规则见[项目引用边界](project-reference-boundaries.md)。

## 职责

`SharpLink.Generator` 在编译时分析契约、服务和 DTO。应用引用 `SharpLink.Sdk` 后，Roslyn 将生成源码和业务源码一起编译进目标程序集。运行中的应用直接调用这些生成类型，注册或替换动态模块时也无需再次运行生成器。

| 输入 | 生成结果 | 运行时用途 |
| --- | --- | --- |
| `[RpcContract]` 接口及其继承方法 | 方法描述、代理、按契约生成的 Stub、参数编解码器 | 代理发起类型安全的调用，Stub 解码请求并调用服务实现 |
| `[RpcService]` 服务 | 服务描述、依赖列表和构造委托 | Server 在对应作用域内创建实例并管理其生命周期 |
| 可达的 DTO 和编解码策略 | 闭合的 Codec 工厂、依赖和最终 `CodecHash` | 运行时按所属程序集注册并解析编解码器 |
| `[SharpLinkDiscoverable]` 契约 | 为标记的契约生成静态 UTF-8 JSON Schema | 本地查询、受控的远程发现和跨语言工具 |
| 程序集及引用依赖 | Manifest、定位特性和注册入口 | 启动时注册静态实现，动态加载时验证兼容性与归属 |

生成器检查方法签名、流参数、取消与截止时间、泛型、契约继承、服务构造条件和编解码策略。诊断会指出无法生成的声明。适配器选择来自 Roslyn 元数据，生成器不加载第三方序列化器执行用户代码。

## 依赖边界与 Generated ABI 6

`SharpLink.Generator` 没有指向 SharpLink 生产程序集的 `ProjectReference`。`SharpLink.Sdk` 对它的引用设置为 `OutputItemType=Analyzer` 和 `ReferenceOutputAssembly=false`。Roslyn 和生成器的构建依赖应留在编译器侧。

自 4.0 起，生成代码使用的桥接接口和清单类型位于 `SharpLink.Abstractions.Generated`，包括 `IRpcContractChannel`、`IRpcStub`、`IRpcGeneratedServerBridge` 和 `ISharpLinkGeneratedAssemblyManifest`。生成代码自行引用这些类型，普通业务契约无需导入该命名空间。应用自定义编解码器仍实现 `SharpLink.Abstractions.IRpcCodec<T>`。

清单定位特性记录所属类型、API 版本、协议主版本、生成器版本和精确 ABI 标识。4.1 继续使用 API 6、Protocol 3 和 `sharplink-4.0-api6-route64-schema-v1`。引用程序集的启动注册、集群路由和编解码器依赖检查共享同一组兼容条件。

升级到 4.1 时，先按[迁移指南](migration.md)调整应用代码，再清理旧生成物，使用 4.1 SDK 重新编译契约、服务、插件和应用。即使从 4.0 升级也需要重建。编译时遇到旧命名空间的清单定位特性会报告 `SHARPLINK068`。动态加载器先从旧程序集元数据读取版本，遇到不兼容的清单会返回 `IncompatibleManifest`。详见[迁移指南](migration.md)。

## 从编译到一次调用

1. 生成器展开契约方法，根据参数与返回值建立模型，解析可达类型的最终 Codec 图。方法签名哈希包含实际选择的编解码器身份。
2. 生成器输出确定命名的实现、描述和清单。静态应用通过生成的注册入口取得工厂，NativeAOT 路径无需按调用扫描程序集或动态构造泛型。
3. Client 在握手时声明需要的契约和方法。Server 在认证后校验方法并为该物理会话分配路由。未提前取得路由的普通代理可在首次调用时绑定。
4. 代理通过调用通道发送请求。请求携带当前方法的 8 字节 `RpcRouteId`，路由由会话分配，不能固化进生成源码。Server 找到绑定的服务和方法后，通过 Stub 进入服务实现。
5. 启用 [Peer RPC](peer-rpc.md) 后，监听端也能通过指定会话上的生成代理发起独立调用。反向服务需要拨号端显式注册。

绑定规则和帧格式见 [Protocol v3](protocol-v3.md)。程序集、方法和编解码器的兼容性判断见[契约与序列化](contracts-and-codecs.md)。

## 可选 Schema

`[SharpLinkDiscoverable]` 只作用于标记的接口。生成器根据契约和最终编解码器布局输出 `SharpLink.GeneratedSchemas.g.cs`。未标记的契约没有对应文档，整个程序集都未标记时不会生成该文件。无法验证布局、方法名重载或超出有界格式限制时，生成器报告 `SHARPLINK067`。

`SharpLinkGeneratedSchemas.Get<TContract>()` 按本地契约类型及其程序集实例查询，缺失时返回空跨度。读取静态 Schema 无需反射，也不会启用远程访问。服务端发布条件和示例见[契约与序列化](contracts-and-codecs.md#生成和读取-schema)。

## 运行时所有权

- [Runtime](architecture-runtime.md) 管理会话、帧、发送队列、流和出站请求表 `OutboundPendingTable`。运行时上下文还管理与注册身份关联的 Codec 工厂、适配器作用域和缓存。
- [Client](architecture-client.md) 管理本地契约与代理注册、端点选择、连接池、重连和连接上的绑定。它跟踪已发起调用的生命周期。
- [Server](architecture-server.md) 管理监听、认证、服务注册、调用准入、作用域和排空。生成的构造委托负责创建实例。
- Client 和 Server 各自控制动态程序集的发布、替换和注销。旧调用持有的租约释放后，框架才能回收相关资源。详见[动态模块与多集群](dynamic-modules-and-multicluster.md)。

## 性能和变更归属

静态路径优先使用闭合泛型和直接调用。可空注解在成员、参数和响应的使用处保留，同一闭合 CLR 类型共享最终绑定。生成的 DTO 在精确计长时可暂存字段，写出时复用该快照，避免重复求值。每个池最多保留 8 个已清空的快照，运行时上下文还通过 `SharpLinkRuntimeOptions.MaxPooledDtoSnapshotBytes` 限制保留快照的估算总预算，默认 1 MiB，设为 0 可关闭保留。正在使用的快照不计入该预算。

契约分析、诊断、生成源码结构和 ABI 变更归生成器负责。连接和协议状态机、认证、重试、准入及遥测策略由相应运行时子系统负责。新增生成路径时，应分别检查静态编译、动态注册和裁剪后的依赖闭包。
