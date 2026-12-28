# RFC-004　JSON-RPC 2.0 跨语言适配

SharpLink 4.0 已采用独立可选包 `SharpLink.Interop.JsonRpc`。网关根据 [RFC-003](./RFC-003-dynamic-capabilities-v2-and-schema-introspection.md) 描述的 Schema 映射请求，提供 HTTP、WebSocket 与标准输入输出入口。

## 1. 设计动机

脚本、浏览器和命令行工具通常已有 HTTP 或 WebSocket 客户端。只把原生帧的业务载荷换成 JSON，外部调用方仍需实现握手、绑定、流控和取消。网关把协议转换放到独立入口，原生会话继续使用 [Protocol v3](./RFC-001-protocol-v3-and-auto-binding.md)。

## 2. 已采用的注册方式

宿主创建 `JsonRpcBridgeDispatcher`，在开始接收请求前完成注册。方法名按 `契约名.方法名` 区分大小写。重复名称会被拒绝，`$/` 和 `sharplink.schema.` 前缀保留给框架。停止入口后释放分派器，服务实例和上游代理仍由宿主管理。

| 入口 | 目标与限制 |
|---|---|
| `RegisterService<TContract>` | 使用可发现契约的生成 Stub 调用本地实例，支持 Unary、OneWay 和服务端流 |
| `RegisterProxy<TContract>` | 转发到已准备的可发现契约代理。传递元数据与剩余时间预算，上游连接使用自身身份 |
| `RegisterContract` | 显式提供经过校验的 Schema 与二进制处理器，仅支持 Unary 和 OneWay |

网关按 Schema 将 JSON 参数转换为二进制载荷，再把返回值或流元素转回 JSON。网络端口需要显式映射，原生监听端口不会自动接受 JSON 请求。

## 3. 传输与消息

### 3.1 入口

| 承载 | 宿主入口 | 语义 |
|---|---|---|
| HTTP POST | `MapSharpLinkJsonRpc` 默认映射 `/rpc` | 普通请求、通知和有界批次。仅含通知时返回 HTTP 204 |
| WebSocket | 同一映射的 `/rpc/ws`，宿主需启用 WebSocket | 独立会话，支持取消、服务端流和反向请求 |
| 标准输入输出 | `RunStdioAsync` | 每行一条 UTF-8 JSON 消息，支持双向会话，输入输出流由宿主管理 |

`HandleMessageAsync` 面向进程内受信任的调用方。同一分派器的本地消息共享取消范围，不能用它代替按网络连接隔离的入口。

### 3.2 请求与发现

```json
{"jsonrpc":"2.0","id":1,"method":"IJsonGateway.AddAsync","params":[19,23]}
```

`params` 可按声明顺序使用数组，或按名称使用对象。无参数方法可省略参数。省略 `id` 表示通知，不返回业务结果或错误，适合 OneWay。活动请求 ID 在会话内必须唯一，客户端字符串 ID 不得占用 `s:` 前缀。

启用 `EnableSchemaIntrospection` 后，`sharplink.schema.list` 返回可见契约名，`sharplink.schema.get` 按 `params.contract` 查询描述。网络发现要求认证，`CanDiscover` 控制契约可见性。网关的公开策略与上游原生服务的自省策略分别配置。

### 3.3 双向会话扩展

| 操作 | 消息约定 |
|---|---|
| 取消请求 | 发送无 ID 的 `$/cancelRequest`，`params.id` 指向本会话的在途请求 |
| 打开服务端流 | 单独发送带 ID 的请求。成功后在 `result.streamId` 中取得流标识，HTTP 和批次内不支持开启流 |
| 接收元素与终止 | `$/stream/item` 携带 `streamId`、从零开始的 `seq` 和 `data`。以 `$/stream/complete` 结束，可含错误 |
| 控制流 | 通过 `$/stream/credit` 按消费量补充 `credit`，通过 `$/stream/cancel` 取消。两者都指定 `streamId` |
| 反向调用 | 处理器使用 `JsonRpcPeer.Current.InvokeAsync` 发出带 `s:` 前缀 ID 的请求。对端按同一 ID 返回 `result` 或 `error` |

这些扩展需要双方约定。JSON 回调采用会话内的字符串 ID，原生 [Peer RPC](./RFC-002-peer-rpc.md) 的奇偶 ID 和二进制路由不会出现在 JSON 消息中。

### 3.4 错误映射

调用方按 `error.code`、`error.data.code` 和 `error.data.detailCode` 判断结果。诊断文本默认隐藏异常详情。HTTP 鉴权和 WebSocket 升级还可能在进入业务分派前失败。

| 原因或 SharpLink 错误 | JSON-RPC code |
|---|---:|
| JSON 解析失败 | -32700 |
| 请求结构错误、ProtocolViolation | -32600 |
| Unimplemented、NotFound | -32601 |
| InvalidArgument、OutOfRange | -32602 |
| 其他内部或未映射错误 | -32603 |
| Cancelled | -32001 |
| DeadlineExceeded | -32002 |
| Unavailable、Aborted | -32003 |
| ResourceExhausted | -32004 |
| AuthenticationRejected | -32005 |
| AuthenticationExpired | -32006 |
| AuthorizationDenied、PermissionDenied | -32007 |

## 4. 认证与资源边界

HTTP 和 WebSocket 的任一端不在回环地址时，要求 HTTPS 和 `Authenticator`。凭据由 `ExtractCredentials` 显式提取。WebSocket 请求带有 Origin 时，必须匹配 `AllowedOrigins` 的单个来源，默认列表为空。通过 `Authorize` 实施方法授权。

HTTP 的 `X-SharpLink-Timeout-Ms` 和消息内的 `_meta.timeoutMs` 可以缩短预算。元数据使用 `X-SharpLink-Meta-` 前缀，不能代替认证。网关独立创建准入控制器，可通过 `ConfigureAdmission` 配置。

| 资源 | 默认上限 |
|---|---|
| 单条 JSON 消息或整个批次 | 1 MiB，嵌套深度 32，批次 32 项 |
| 并发 | 网关全局 256 次调用，双向会话 64 个并发请求 |
| 每个会话 | 8 条活动输出流，32 个待完成回调 |
| 每条输出流 | 16 个未消费元素的信用窗口 |
| 元数据与凭据 | 各 8 KiB |
| 调用或流期限 | 2 分钟，包含准入和信用等待 |

## 5. 未采用的方案与验收标准

4.0 为已定义的[可移植二进制子集](../../portable-wire-profile.md)提供规范和固定字节样例。其他语言的原生二进制 SDK 和通用兼容认证不在本次交付范围内。JSON 网关暂不提供客户端输入流、双工流或标准输入输出的 Content-Length 分帧。

1. 用独立客户端验证 HTTP 普通请求、通知、混合批次及错误响应，核对按名与按位参数的结果。
2. 在 WebSocket 和标准输入输出上验证回调、取消、信用耗尽与恢复、流尾错误和断开清理。不同会话使用相同 ID 时应彼此隔离。
3. 检查认证失败、来源拒绝、未授权发现、重复请求 ID、超限和准入拒绝。错误不得泄露未授权契约或内部异常详情。
4. 分别测量原生服务独立运行和与网关共享进程时的吞吐、分配和尾延迟。针对目标部署方式验证裁剪及 NativeAOT 兼容性。
