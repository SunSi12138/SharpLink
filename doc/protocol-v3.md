# SharpLink Protocol v3

SharpLink 4.0 使用 Protocol v3，当前 minor 为 0。本文说明如何配置连接、判断契约是否可用，以及排查帧解析、绑定和 Peer 回调问题。协议设计见 [RFC-001](rfc/4.0/RFC-001-protocol-v3-and-auto-binding.md)。

实现其他语言的编解码器时，可按[可移植二进制规范](portable-wire-profile.md)核对帧头、Schema 和载荷字节。

## 版本边界

| 项目 | SharpLink 3.x | SharpLink 4.0 |
|---|---|---|
| 线协议 | [Protocol v2](protocol-v2.md) | Protocol v3 |
| 帧首字节 | `0x89` | `0x8A` |
| 固定帧头 | 15 字节 | 16 字节 |
| 普通请求路由前缀 | 8 字节绑定 ID 加 8 字节方法 ID | 8 字节 `RpcRouteId` |
| 进程内生成接口 | Generated API 5 | Generated API 6 |

主版本由帧首字节区分。v3 服务端在握手阶段识别到旧版首字节时，在认证前尝试发送 v3 的 `Unimplemented` 握手错误并关闭连接。旧客户端可能只报告帧格式错误或连接关闭。其他无效首字节按协议错误处理。连接不会降级或扫描字节流寻找下一个帧头。

升级时使用独立的 3.x 和 4.0 端点组，并重新生成双方的契约、服务和插件。4.0 内的同连接灰度无法跨越此协议边界。详见[迁移指南](migration.md)和 [RFC-005](rfc/4.0/RFC-005-v4-breaking-cleanup-and-architecture-refactor.md)。

## 建连与就绪

下面的客户端要求订单契约在所有新连接上都可用，同时尝试提前绑定可选的审计服务。示例假设这两个接口已由 4.0 SDK 生成，且应用已提供取消令牌 `ct`。

```csharp
using SharpLink.Client;

await using var client = SharpLinkClientBuilder.Create()
    .UseTcp("127.0.0.1", 7400)
    .UseRequestTimeout(TimeSpan.FromSeconds(5))
    .UseProtocol(options =>
    {
        options.MaxFramePayloadBytes = 4 * 1024 * 1024;
        options.MaxHandshakeBindEntries = 256;
    })
    .RequireContract<IOrders>()
    .RegisterContract<IAudit>()
    .Build();

await client.ConnectAsync(ct);
var orders = client.GetProxy<IOrders>();
```

### 握手顺序

1. 拨号端发送 `HandshakeRequest`，声明最高 minor、支持及必需的能力、帧上限、流与连接接收窗口、响应压缩偏好及代次、压缩配置列表和认证载荷。认证载荷之后可附带所需契约与反向服务摘要。
2. 监听端先校验协议及协商参数，再执行认证。认证成功后，按当前注册表检查声明的契约和方法，通过 `HandshakeResponse` 返回协商结果及各项绑定回执。协商或认证失败时可返回握手错误。格式错误或传输中断也可能直接关闭连接。
3. 客户端验证回执与声明的顺序、契约、指纹、方法集合、会话身份及路由槽位，再安装成功的授权。未返回整组回执时，只有全部声明均为可选项才允许继续。非空回执列表必须与声明逐项对应。
4. 服务端发送初始 `ContractManifest`。客户端读取快照后，按需为握手未容纳的声明串行发送 Bind。检查必需项成功后，这条连接才能加入 Ready 集合。

**连接 Ready 只保证已满足建连条件。** 可选契约缺失不会阻止建连。业务调用前仍可能需要选择连接、绑定或检查权限。启用 Peer 时，反向会话另有建连过程。

### 协商规则

- minor 取双方支持值的较小者。4.0 的服务端可接受较高的 minor 提议并选择 0。客户端拒绝高于本端支持值或本次提议的响应。
- 必需能力必须包含在拨号端声明的支持集合中。4.0 客户端要求 `ContractManifest`。服务端无法满足必需能力时报 `Unimplemented`。响应选择了未声明能力、遗漏必需能力或扩大接收上限时，客户端按 `ProtocolViolation` 处理。
- 载荷上限、流窗口和连接窗口分别取双方值的较小者。两个窗口均须为正，连接窗口不得小于流窗口。握手尚未完成时，接收端按本地载荷上限检查入站帧。
- 压缩列表最多包含 16 个不同的配置标识，每个最多 64 个 ASCII 字节。双方支持压缩时，按服务端优先级选择第一个与客户端完全匹配的标识。没有交集时，普通连接使用未压缩载荷。若要求必须压缩，协商失败。

### 识别握手载荷

握手请求的最小载荷为 41 字节。成功响应的最小载荷为 23 字节。下表按出现顺序列出各段，长度指字节数，扩展为空时整段省略。

| 段 | 请求 | 成功响应 |
|---|---|---|
| 版本与能力 | minor 2，支持能力 8，必需能力 8 | minor 2，选定能力 8 |
| 资源上限 | 帧载荷、流窗口、连接窗口各 4 | 三个协商值各 4，顺序相同 |
| 响应压缩偏好 | 代次 8，允许标志 1 | 无 |
| 压缩配置 | 数量 1，每个配置均为长度 1 和 ASCII 内容 | 长度 1 和选定标识，未选定时长度为零 |
| 认证 | varuint32 字节数及对应内容 | 无 |
| 绑定扩展 | 两个 uint16 计数，依次为所需契约数和反向服务摘要数，随后按组写入条目 | uint16 回执数量及对应条目 |

反向服务摘要要求拨号端声明 Peer 能力。握手中的支持能力与必需能力分别是 64 位集合。4.0 连接中，位 0 至 6 依次表示请求元数据、压缩、流控、健康检查、取消原因、契约清单和会话刷新。位 7 至 10 用于版本协调及其扩展，位 11 为反向 RPC。接收方按实际协商结果决定可用能力。

4.1 新增的位 12 和 13 选择[线格式](portable-wire-profile.md)。位 14（`SchemaEnumMembers`，`0x4000`）允许在[自省文档](cli.md)中附带枚举成员。位 15（`GoAwayRequestBound`，`0x8000`）协商 GoAway 最后接受的请求边界。能力集合取双方交集。

位 14 只影响返回的 Schema JSON，不改变清单查询帧、业务载荷和授权条件。未协商时禁止发送 `enums`。已协商时该字段仍为可选项。每项的 `typeIndex` 指向类型表的 Enum 节点，`members` 列出 `name` 和十进制字符串 `value`。名称不得重复，数值须在枚举底层整数的范围内。

### 选择绑定方式

| 需求 | 用法 |
|---|---|
| 默认生成代理 | 未显式声明时，客户端尝试提前绑定本地具有有效指纹的静态契约。首次远端调用可按需绑定 |
| 只提前绑定指定服务 | 使用 `RegisterContract<T>()` 和 `RequireContract<T>()`。显式列表替代静态清单的隐式发现，重复注册不能降低必需等级 |
| 关闭隐式提前绑定 | `DisableImplicitContractBinding()` 保留显式声明和普通代理的首次调用绑定 |
| 缺少路由时立即拒绝调用 | 创建代理时设置 `RpcProxyOptions.RequireExplicitPreparation = true`。该注册从后续隐式提议中排除，已共享的准备结果及显式声明仍有效 |
| 预热一组契约 | `WaitForContractsReadyAsync` 在同一超时预算内等待指定契约并准备路由。只等待精确指纹时使用 `WaitForRemoteContractAsync` |
| 跨连接均衡 | 设置 `BalancePreparedEndpoints`。按需绑定的代理可直接选用新连接的握手授权。缺少授权时可再次准备或启用 `AutoPrepareNewConnections` |

首次调用的期限包含绑定等待。并发调用可以共享同一准备操作，单个等待者取消不会取消其他等待者。普通代理默认固定到一条连接。严格代理和成功手动执行过 `PrepareAsync` 的代理仍按[已准备的连接集合](resilience.md#自动准备新连接)选路。

## 容量与大小限制

客户端和服务端都可用 Builder 的 `UseProtocol` 配置 `SharpLinkProtocolOptions`。除帧大小与流控窗口外，下表中的选项按本地限制执行，不能假设对端采用相同值。

| 选项 | 默认值 | 约束与用途 |
|---|---:|---|
| `MaxFramePayloadBytes` | 4 MiB | 1 KiB 至 64 MiB，包含载荷内所有前缀，不计 16 字节帧头 |
| `KnownPeerHandshakeFramePayloadBytes` | 1 KiB | 1 KiB 至 64 MiB，客户端确认所有目标都能接受的握手载荷预算 |
| `MaxMethodRoutesPerConnection` | 65,536 | 1 至 16,777,215，服务端按会话方向限制活动方法路由总数 |
| `RequirePortableWireProfile` | `false` | 要求 [PortableOnly](portable-wire-profile.md) 并验证可移植契约，不能与反向 RPC 组合 |
| `MaxHandshakeBindEntries` | 256 | 0 至 65,535，分别限制握手契约总数和声明方法总数 |
| `MaxMetadataBytes` | 16 KiB | 正数，限制单个元数据块和握手认证载荷 |
| `MaxErrorMessageBytes` | 64 KiB | 正数，限制错误消息的 UTF-8 字节数 |
| `HandshakeTimeout` | 10 秒 | 正值，最多 2,147,483,647 毫秒 |
| `MaxPendingRequestsPerConnection` | 65,536 | 正整数且为 2 的幂，最多 1,048,576 |
| `MaxConcurrentStreamsPerConnection` | 1,024 | 正数，限制连接上的活动流数 |

流控选项另设 `StreamReceiveWindowBytes` 和 `ConnectionReceiveWindowBytes`，默认分别为 1 MiB 和 16 MiB。发送队列、准入策略和应用层限制仍可能先于帧上限生效。

### 计算握手与绑定开销

以下大小均为载荷字节数。`N` 为某份声明中的方法数，`M` 为回执中的路由数，`C` 为清单中的契约数。

| 结构 | 占用 |
|---|---|
| 初始及更新契约清单 | `12 + 24 × C`，须以完整快照放入[帧和发送队列](limits-and-tuning.md#完整契约清单的容量) |
| 握手请求扩展 | 4 字节计数头，每个所需契约 `51 + 16 × N`，每个反向服务摘要 48 字节 |
| 握手响应扩展 | 2 字节计数头，后跟各项 BindAck |
| 独立 Bind | 48 字节基础字段，可附加 `16 × N` 字节的方法 ID 与签名列表 |
| 单个 BindAck | `116 + 16 × M`，每条映射含方法 ID 与路由句柄 |

没有声明时省略请求扩展，没有回执时省略响应扩展。所需契约和反向服务摘要合计不得超过条目上限。所有所需契约的方法数之和、回执中的路由总数也分别受该上限约束。客户端优先放入必需契约，按请求和预计响应空间决定能放下的完整声明。协商前的[握手绑定预算](limits-and-tuning.md#握手绑定预算)取本机载荷上限与 `KnownPeerHandshakeFramePayloadBytes` 的较小值。只有确认所有目标都支持更大的帧时才提高默认预算。剩余的所需契约可在初始清单到达后单独绑定。

将客户端的 `MaxHandshakeBindEntries` 设为 0 可让声明走握手后的绑定。该值不随连接协商。只降低服务端限制可能使对端的握手扩展超限，建议两端同步配置。独立 Bind 仍须在单帧内返回完整回执。

例如，双方协商的载荷上限为 1,024 字节时，独立 Bind 请求携带 57 个签名仅需 960 字节，但成功回执需要 1,028 字节。此时一份回执最多容纳 56 条路由。仅改变捎带条目上限无法解决问题，应调整两端的帧上限或拆分契约。

## 固定帧头与路由

多字节整数字段使用小端序。偏移从帧起始处计算。分段到达的合法半帧等待补齐，接收端在等待完整载荷前检查声明长度。

| 偏移 | 字节 | 字段 | 规则 |
|---:|---:|---|---|
| 0 | 1 | `magic` | `0x8A` |
| 1 | 1 | `frameType` | 表示消息种类及部分反向控制操作 |
| 2 | 1 | `flags` | 按帧类型校验 |
| 3 | 1 | `priorityAndReserved` | 低两位为优先级，高六位必须为零 |
| 4 | 4 | `payloadLength` | 非负 int32，不得超过当前上限 |
| 8 | 8 | `requestId` | uint64。连接级帧用零，调用和成对控制事务用非零值 |

`RpcRouteId` 低 24 位为槽位，高 40 位为代次，二者均不能为零。每个会话方向最多容纳 1,024 个绑定。服务端按 `MaxMethodRoutesPerConnection` 限制跨绑定的活动方法路由总数，默认 65,536，最大 16,777,215。单项 BindAck 的 65,536 条路由上限独立生效。

独立 Bind 的基础字段为契约 ID、128 位程序集指纹和目标版本。目标版本占 24 字节，包含注册标识和发布序号，全零表示未指定目标。附加的方法列表按剩余长度解析，每项为 8 字节方法 ID 与 8 字节签名。握手声明在基础字段后另带 1 字节必需标志和 2 字节方法计数。

绑定回执依次包含状态、契约 ID、指纹、服务端标识、注册表代次标识、物理会话标识、绑定 ID、版本目标、路由数及各方法路由。失败回执不能携带有效绑定、目标或路由。

普通请求只携带一个方法的路由。槽位复用后，旧代次不得分派到新服务。释放或撤销使用绑定 ID。已准入的调用持有原注册直至完成。断线、换址或切换方向后不能复用旧路由。

同一契约 ID 下，生成代理在程序集指纹不同的情况下可以提交全部本地方法签名。服务端一次检查整组方法，缺少任一必需方法或签名不匹配即拒绝。按 Schema 发现的动态客户端要求精确的所属程序集指纹。详见[绑定身份](rpc-wire-identity.md)及 [RFC-003](rfc/4.0/RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)。

## 业务帧与控制帧

以下数字是正向帧类型。可选字段只在相应标志置位时出现。

| 帧类型 | 载荷与行为 |
|---|---|
| `0/1 HandshakeRequest/Response` | 握手提议、协商结果或错误 |
| `2/3 Ping/Pong` | 8 字节单调时钟时间戳 |
| `4 Request` | 8 字节路由，随后为可选剩余预算、可选元数据、业务载荷 |
| `5 Response` | 可选响应头，随后为返回载荷、空确认或错误 |
| `6 Cancel` | 协商取消原因时含 1 字节原因，否则为空 |
| `7 StreamData` | uint16 流 ID 和单个元素 |
| `8 StreamComplete` | uint16 流 ID、可选流尾元数据及可选错误 |
| `9 WindowUpdate` | uint16 流 ID 和 uint32 信用增量，范围为 1 至 2,147,483,647 |
| `10 GoAway` | 最后接受的请求 ID 和二进制关闭原因 |
| `11/12 HealthCheck/HealthResponse` | 检查载荷为空，响应为 1 字节状态 |
| `13 ContractManifest` | 注册表代次、条目数、按契约 ID 严格递增的契约与所属程序集指纹 |
| `14/15/16` | 响应压缩偏好更新、确认及会话刷新请求 |
| `244/245 Bind/BindAck` | 契约绑定与回执，使用独立的非零事务 ID |
| `246/247 Release/Invalidated` | 释放一个绑定或批量撤销绑定，帧头 ID 为零 |
| `249 OneWayInputRequest` | 1 字节输入流数量，取值 1 至 127，后接普通请求布局，必须设置 OneWay |
| `250–254` | 版本协调、清单查询与回复、目标声明与回复。Schema 查询复用清单查询通道 |

### 标志、元数据和错误

- `HasTimeBudget (0x04)` 表示携带 int64 剩余时间，单位为 .NET tick。传递相对时长可以避免依赖两端时钟同步。嵌套调用要沿用父期限时，显式传递 `ParentDeadline`。
- `HasMetadata (0x08)` 表示存在元数据块。外层以 int32 指定块长度，块内条目数与每段 UTF-8 键值的长度使用 varuint32。服务端用 `SetResponseHeaders` 或 `SetResponseTrailers` 写入。客户端拦截器先调用 `next.Observe()`，在响应或输出流完成后分别读取对应字段。
- `Cancellable (0x20)` 表示调用可取消。`OneWay (0x40)` 和 `HasReturn (0x80)` 互斥。OneWay 没有业务响应，本地提交成功不能证明远端已完成。
- `Error (0x01)` 使用 `code:uint16 + detailCode:uint16 + messageLength:varuint32 + UTF-8 message`。发送端按 UTF-8 边界截断消息时设置 `Truncated (0x02)`。业务分支应读取错误码和细分码。详见[错误详情](error-details.md)。
- `Compressed (0x10)` 只能用于协商允许的业务载荷，不能与 Error 同用。路由、时间预算、元数据或流 ID 等前缀保持原样，后接 uint32 原始业务长度及压缩数据。接收端同时检查线载荷长度和解压后的前缀加业务长度，压缩不能绕过帧上限。

### 优先级与流控

`Control`、`UnaryResponse`、`Request`、`BulkStream` 分别编码为 0、1、2、3。发送泵为响应和控制消息预留容量。取消必须排在对应请求之后，流完成帧与同流数据帧保持 FIFO，防止终止先于数据到达。

流数据同时消耗流与连接窗口，压缩元素按原始元素长度计算信用。接收方消费或丢弃元素后归还信用。发送端在信用不足时等待更新。排查流停顿时，还应确认消费者在持续读取，或在提前退出时正确释放枚举器。

## 同一物理连接上的反向会话

只有双方协商 `PeerBidirectionalRpc` 后才打开反向逻辑传输。正向握手和初始清单交换完成后，监听端通过该传输建立反向客户端，拨号端承载反向服务。反向认证、绑定和在途调用单独管理。握手中的服务摘要不授予反向调用权限。

- 拨号端发起的调用使用奇数 ID，监听端使用偶数 ID。响应、取消、流数据、流完成、窗口更新以及健康检查按相应 ID 的奇偶性分派。收到方向错误的新请求会触发协议错误。
- 不按调用奇偶分派的反向控制帧对帧类型执行 `XOR 0x40`。例如反向握手请求为 `0x40`，反向 Bind 为 `0xB4`。绑定事务有自己的序号空间。不能把所有偶数事务 ID 都解释成反向业务调用。
- 物理读循环向反向会话转交完整帧，两个方向共享物理发送泵。反向帧仍受物理连接已协商的载荷上限约束。
- 监听端在反向会话可用后才登记 `IPeerSession`。`TryGetSessionById` 精确选择原连接，`TryGetSession` 在同一认证主体的活跃连接间选择。监听端调用 `IPeerSession.InitiateGoAwayAsync` 时先标记排空并等待反向调用，再发送正向 GoAway。断开后重新取得会话与代理。

配置与关闭顺序见 [RFC-002](rfc/4.0/RFC-002-peer-rpc.md)。[JSON-RPC 网关](rfc/4.0/RFC-004-cross-language-and-jsonrpc-interop.md) 使用独立入口和消息 ID 规则，不能直接连接原生二进制端口。
