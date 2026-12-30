# SharpLink 架构总览

SharpLink 把**如何建立连接**与**谁发起调用**分开。拨号端建立并维护物理连接，监听端接入连接。普通 RPC 由拨号端调用监听端的服务。双方协商 [Peer RPC](peer-rpc.md) 后，监听端也能通过同一条连接调用拨号端显式提供的服务。两个方向各有调用方和服务方，共享物理传输。

## 子系统导航

| 子系统 | 主要职责 | 详细说明 |
| --- | --- | --- |
| Generator | 编译期契约分析、诊断，生成 Proxy、Stub、Activator、Codec 和 Manifest | [Generator 架构](architecture-generator.md) |
| Client | 选择端点和连接、准备契约、发起调用、重连与重试策略 | [Client 架构](architecture-client.md) |
| Server | 接入、服务注册与激活、认证、准入、调用排空、双向会话编排 | [Server 架构](architecture-server.md) |
| Runtime | 帧与传输、会话路由、待完成调用、流与信用、实例级编解码资源 | [Runtime 架构](architecture-runtime.md) |

## 生产依赖方向

箭头从使用方指向直接引用的项目。虚线表示仅在编译期使用的分析器。规范边界见 [项目引用策略](project-reference-boundaries.yml) 和[依赖说明](project-reference-boundaries.md)。

```mermaid
graph LR
    Runtime[SharpLink.Runtime] --> Abstractions[SharpLink.Abstractions]
    Client[SharpLink.Client] --> Runtime
    Client --> Abstractions
    Server[SharpLink.Server] --> Client
    Server --> Runtime
    Server --> Abstractions
    Hosting[SharpLink.Hosting] --> Client
    Hosting --> Server
    Hosting --> Runtime
    Hosting --> Abstractions
    Schema[SharpLink.Schema] --> Abstractions
    Dynamic[SharpLink.DynamicClient] --> Client
    Dynamic --> Schema
    Cli[SharpLink.Cli] --> Abstractions
    Cli --> Client
    Cli --> Schema
    Cli --> Dynamic
    JsonRpc[SharpLink.Interop.JsonRpc] --> Server
    JsonRpc --> Schema
    Zstd[SharpLink.Compression.Zstd] --> Runtime
    Serializer[SharpLink.Serializer.SharpPack] --> Abstractions
    Sdk[SharpLink.Sdk] --> Abstractions
    Sdk -. analyzer-only .-> Generator[SharpLink.Generator]
```

- 契约项目通过 `SharpLink.Sdk` 获得分析器和 `SharpLink.Abstractions`。生成代码通过 Abstractions 访问框架。发布应用无需加载 Roslyn 和 Generator。
- `SharpLink.Runtime` 只依赖 Abstractions。Client 和 Server 都使用 Runtime 提供的会话机制。Server 引用 Client 来发起反向调用，并向 `SharpLinkClientBuilder` 提供注册反向服务的扩展。只发起普通调用的应用可单独使用 Client。
- `SharpLink.Hosting` 负责 [Generic Host 与服务生命周期](hosting-and-services.md)。SharpPack 序列化适配器与 Zstd 压缩分别按需引入。
- `SharpLink.Schema` 提供契约描述与编解码能力。`SharpLink.DynamicClient` 提供 `BuildSchemaOnlyClient()` 和 `SharpLinkDynamicClient.CreateAsync`，使用已获准读取的 Schema 把 JSON 参数转换为原生调用。[命令行工具](cli.md) 可查询和拉取描述，独立于库包发布。
- `SharpLink.Interop.JsonRpc` 通过显式注册的路由提供 HTTP、WebSocket 或标准输入输出入口。原生监听端口继续使用 Protocol v3。网关独立管理认证、发现权限、并发和回调 ID，详见 [JSON-RPC](json-rpc.md)。

包的消费方式见 [NuGet 包边界](nuget-package-boundaries.md)。源码共享和分析器引用不表示应用需要加载同名运行时程序集。

## 编译期到运行时的数据流

契约源码经过 Generator 生成描述符、类型安全的调用入口和清单。普通应用面对业务契约和扩展接口。`IRpcContractChannel`、`IRpcGeneratedServerBridge`、Stub 与清单描述符等生成代码专用接口位于同一程序集的 `SharpLink.Abstractions.Generated` 命名空间。

升级或替换模块时有三项独立检查。

| 时机 | 校验内容 | 失败时的处理 |
| --- | --- | --- |
| 构造本地清单前 | Generated API 6 和 ABI 标识 `sharplink-4.0-api6-route64-schema-v1` | 拒绝不匹配的生成物，需用配套 SDK 重新生成契约、代理、服务或插件 |
| 建立连接 | [Protocol v3](protocol-v3.md) 版本、能力、认证和资源限制 | 拒绝不兼容连接，v3 不回退到 v2 |
| 绑定契约 | 契约标识、指纹、调用方所需方法及签名 | 按契约返回结果，必需契约失败会阻止连接就绪 |

## 跨子系统调用链

1. `SharpLinkClientBuilder` 和 `SharpLinkServerBuilder` 分别构建实例。每个实例管理自己的 `SharpLinkRuntimeContext`，在其中安装清单和 Codec。弱引用 Catalog 只帮助定位生成清单。
2. 拨号端在握手时提交契约声明。服务方为可用的方法分配会话路由。调用方可显式预热，也可在首次使用时补充绑定。
3. 生成 Proxy 进入调用侧的强类型中间件。Client 选择有权调用目标方法的连接，将本次尝试与请求 ID、期限和取消状态绑定。Runtime 负责发送。
4. 接收端按调用方向和方法路由找到对应服务注册，完成准入。服务侧中间件可短路或继续执行生成 Stub。服务实例和模块代次由本次调用持有。
5. Runtime 按请求 ID 交付结果。流调用还按流 ID 分派元素、回收信用和传递终止状态。反向调用复用同样的机制，具有独立的绑定、认证和在途状态。

两端通过 `AddInterceptor` 使用同一套 `ISharpLinkInterceptor` 与 `SharpLinkInterceptorRegistration`。调用包围、请求或响应变换、流元素变换和完成观察的时机见[拦截器](runtime-interceptors.md)与[调用语义](calls-and-streaming.md)。

## 生命周期所有权

| 范围 | 所有者与释放条件 |
| --- | --- |
| 实例配置 | Builder 在构建时校验和冻结配置。允许在线更新的策略由实例单独发布，[控制面结果](control-plane-results.md)区分成功、冲突和关闭 |
| 契约或服务代次 | Client 或 Server 发布注册。退出新调用选择的旧代次须等待相关调用与资源租约释放，见[代次生命周期](generation-lifecycle.md) |
| 物理连接 | 拨号端管理重连与替换，监听端管理接入。Runtime 负责帧读取、发送泵和底层传输。物理故障同时影响两个方向 |
| 调用与流 | 发起方管理调用意图、期限和消费，服务方管理准入和执行。逻辑终止、传输排空、资源最终释放可能在不同时刻发生 |

## 性能与 NativeAOT

静态调用依赖生成入口与实例内缓存。可卸载的动态模块需要独立管理注册和租约，见[动态模块与多集群](dynamic-modules-and-multicluster.md)。稳态分配、待完成调用表容量和池化缓冲区保留量应分别测量。部署时结合[限制与调优](limits-and-tuning.md)、[传输](transports.md)、[安全](security.md)和[可观测性](observability.md)校验所选扩展。

## 版本与历史资料

[4.1.0 公开 API 清单](../eng/public-api/4.1.0)和同版签名包是后续 4.x 的[兼容基线](releasing.md#版本与兼容性)。[迁移指南](migration.md)说明 4.0 和 3.x 应用升级步骤。[ADR 0001](adr/0001-2.0-public-api-and-packages.md)保留 2.0 对业务 API、扩展 SPI 和生成基础设施的分类依据。[3.0.0 清单](../eng/public-api/3.0.0)、[3.3.0 清单](../eng/public-api/3.3.0)和 [4.0.0 清单](../eng/public-api/4.0.0)供历史对照。
