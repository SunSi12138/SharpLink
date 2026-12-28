# RFC-001　Protocol v3、会话路由与自动绑定

适用版本为 SharpLink 4.0。已采用 16 字节帧头、方法级路由、握手绑定、首次调用绑定和可选响应元数据。本文描述协议约束与验收方法，性能预期需要在目标环境测量。

## 1. 设计动机

3.x 的普通请求用绑定 ID 和方法 ID 共 16 字节标识目标。调用方要在第一次使用代理前显式准备契约，连接池扩容和端点替换又会引入新的物理会话。4.0 把已知契约的绑定提前到连接建立阶段，把普通请求的路由前缀缩至 8 字节。需要控制启动顺序、连接选择或版本的应用仍可显式准备。

Protocol v3 使用 major 3、minor 0。v2 与 v3 不能混连，识别到旧版握手时拒绝连接，不降级。升级需要分别部署两组端点，详见[迁移指南](../../migration.md)。

## 2. 已采用的帧格式

多字节整数按小端序编码。偏移以帧首字节为基准，底层缓冲区可以分段。

| 偏移 | 字节数 | 字段 | 约束 |
|---:|---:|---|---|
| 0 | 1 | `magic` | v3 为 `0x8A`，旧版 v2 为 `0x89` |
| 1 | 1 | `frameType` | 按帧类型校验标志和载荷 |
| 2 | 1 | `flags` | 仅使用相应帧允许的组合 |
| 3 | 1 | `priorityAndReserved` | 低两位为优先级，高六位必须为零 |
| 4 | 4 | `payloadLength` | 非负 int32，不超过配置或协商后的载荷上限 |
| 8 | 8 | `requestId` | uint64，调用 ID 非零，控制帧按各自规则校验 |

| 标志 | 掩码 | 含义 |
|---|---|---|
| `Error` | `0x01` | 载荷为错误信息 |
| `Truncated` | `0x02` | 错误信息已截断 |
| `HasTimeBudget` | `0x04` | 请求包含剩余时间预算 |
| `HasMetadata` | `0x08` | 请求、响应或流尾包含元数据 |
| `Compressed` | `0x10` | 载荷使用协商的压缩方式 |
| `Cancellable` | `0x20` | 调用可取消 |
| `OneWay` | `0x40` | 不期待响应帧 |
| `HasReturn` | `0x80` | 期待返回值，与 `OneWay` 互斥 |

普通 `Request` 以 `RpcRouteId` 开头，随后依次是可选的剩余时间预算（int64，单位为 tick）、可选元数据和业务载荷。`OneWayInputRequest` 在路由前另有一个输入流数量字节。元数据以 4 字节长度开头。未置相应标志时省略该字段及其长度。

### 路由与失效

`RpcRouteId` 的低 24 位是槽位，高 40 位是代次，两者都不能为零。接收端先检查槽位和代次，再按当前授权分派。槽位复用后，迟到的旧帧不能调用新服务。位宽描述编码空间，实际容量还受会话资源和帧大小限制。

绑定控制面保留契约级回执，记录会话身份、绑定 ID、目标版本及各方法的路由。`BindAck` 固定部分为 116 字节，每个方法映射占 16 字节。普通调用只携带该方法的路由。重连、换址或切换调用方向时必须使用对应会话的授权。兼容性和双代路由见 [RFC-003](./RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)。

## 3. 建连与调用

| 使用方式 | 行为 |
|---|---|
| 默认配置 | 未显式声明时，尝试为具有有效指纹的静态契约提前绑定 |
| `RegisterContract<T>()` | 声明可选契约。远端暂缺服务时允许连接就绪 |
| `RequireContract<T>()` | 每条连接进入 Ready 前都要满足该声明，缺失或不兼容时报 `FailedPrecondition` |
| `DisableImplicitContractBinding()` | 关闭静态清单的隐式声明，保留显式声明与按需绑定 |
| `RpcProxyOptions.RequireExplicitPreparation` | 禁止该代理在缺少可用路由时触发首次调用绑定，并将该注册从后续隐式声明中排除。已有共享授权和显式声明继续有效 |

有显式声明时握手使用声明列表。必需契约优先。请求携带契约标识、指纹和方法签名，响应逐项报告授权或失败。双方校验条目、帧大小和回执后安装路由。`MaxHandshakeBindEntries` 默认 256，握手还受请求和响应容量约束。放不下的声明可在连接就绪前通过额外的 Bind 处理，因此只有握手已覆盖的绑定能省去一次单独往返。

下例假定应用已配置客户端、超时策略和生成契约。

```csharp
await client.ConnectAsync(ct);
var orders = client.GetProxy<IOrderService>();
var result = await orders.CreateAsync(request, ct);
```

首次调用优先复用已有授权。缺少可用路由时，同一准备操作的并发等待者共享绑定工作，分别遵守原调用期限和取消令牌。对延迟枚举的输出流，使用者还应在首次读取时处理绑定失败。连接就绪只说明满足连接条件，未声明或可选服务仍可能不可用。

需要预热时可用 `WaitForContractsReadyAsync` 等待一组契约，也可用 `CreateProxy<T>()` 和 `PrepareAsync` 选择路由。普通代理固定到一条已准备连接。`BalancePreparedEndpoints` 允许在准备好的连接之间均衡。新连接握手取得授权与扩展已有均衡集合是两个步骤，可再次显式准备，或使用 `AutoPrepareNewConnections` 在首次成功准备后跟踪新连接。

## 4. 响应元数据与发送顺序

服务端通过注入的 `SharpLinkCallContextValue` 写入响应元数据。标量响应及空确认使用 `SetResponseHeaders`，输出流使用 `SetResponseTrailers`，后者位于 `StreamComplete` 的流 ID 之后。空元数据不占线字节。写入受 `MaxMetadataBytes` 限制，默认 16 KiB，超限报告 `ResourceExhausted`。重复写入非空值、用错响应形态或使用已结束的上下文会失败。

客户端拦截器在调用下游前通过 `next.Observe()` 获取 `SharpLinkInvocationObservation`，在响应完成后读取 `ResponseHeaders`，在输出流读完后读取 `ResponseTrailers`。

优先级依次为 `Control`、`UnaryResponse`、`Request`、`BulkStream`，编码为 0 至 3。发送队列为响应和控制帧预留容量。取消帧必须跟在对应请求之后，流结束帧必须跟在同流数据之后。反向调用见 [RFC-002](./RFC-002-peer-rpc.md)。

## 5. 未采用的方案与验收标准

4.0 未采用跨主版本回退、持久化路由或任意 DTO 字段增删兼容。跨语言接入使用 [RFC-004](./RFC-004-cross-language-and-jsonrpc-interop.md) 所述的可选适配层，不能仅凭帧头格式推断某个本机内存布局可跨语言交换。

1. 分段输入、保留位、错误长度和旧版握手应产生可区分的处理结果。越界、已撤销或代次不符的路由不得进入新处理器。
2. 分别覆盖静态声明、超限拆分、可选缺失、必需缺失、严格代理和并发首调。单个等待者取消后，其他等待者仍能完成。
3. 重连和换址后校验新会话授权。已获授权的首次调用不得重复发送 Bind。
4. 验证响应头、流尾、空元数据及上限。比较相同负载下的首调往返、稳态分配、吞吐与尾延迟，分别记录已准备和按需绑定路径。
