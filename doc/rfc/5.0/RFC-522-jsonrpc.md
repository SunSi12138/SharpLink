# RFC-522　JSON-RPC 网关与会话适配

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-513](./RFC-513-identity.md) · [RFC-514](./RFC-514-admission.md) · [RFC-519](./RFC-519-schema.md)

统一 HTTP、WebSocket、stdio 的方法表、代理转发和回调行为。

## 网关只负责边界转换

以 [JSON-RPC 2.0](https://www.jsonrpc.org/specification) 的请求、响应、通知与批次语义为基础，另行协商 SharpLink 扩展。原生会话协议不在 JSON 入口复用。所有 JSON 入口通过同一份方法描述表进行参数校验和业务路由，适配器不复制一套服务生命周期。

| 入口 | 普通请求、通知、批次 | 需要持续双向会话的能力 |
|---|---|---|
| HTTP POST | 支持，纯通知以 204 完成 | 不发布回调、取消和流方法 |
| WebSocket 文本 | 每个完整文本消息处理一个 JSON 值 | 可协商回调、服务端流、上传和双工 |
| stdio | NDJSON 或预先选定 Content-Length | 与 WebSocket 共用会话状态机，诊断写 stderr |

## 挂载方式与失败边界

本地服务挂载引用现有注册句柄，沿用暴露范围、租约与实际准入。生成代理挂载绑定明确的上游目标。Schema 挂载在授权后生成只读映射并按目录修订交换。手写 handler 必须声明支持的形态；没有实现输入流适配时，禁止把方法当普通 Unary 展示。重名在挂载事务中整体拒绝。

本地代理转发不会自动把外部主体变成后端主体。网关按入口身份授权，再由上游按自己的会话授权；传播的元数据使用显式白名单。下游取消要能停止仍在等待的上游操作。快照换代使新调用使用新表，旧流持有旧映射。后端不可达不得改投另一个同名契约。

### 进程内会话

直接调用 `JsonRpcBridgeDispatcher` 时，`LocalSessionId` 标识该调度器实例的本地会话，直到异步释放。多个调度器可挂载同一节点上的同一注册，各自持有会话级实例。查询候选健康窗口时传入对应调度器的 `LocalSessionId`。释放一个调度器只结束它自己的会话。远端连接仍按验证后的各自会话进行授权、计量和清理。

## 消息与错误

普通请求的 `params` 仅接受数组、对象或省略。位置与精确命名共用 Schema 参数槽。无 id 的合法通知即使业务失败也无响应。显式 null id 与省略不同。批次内互相独立，空批次返回单个无效请求错误，纯通知批次无内容。读者先识别响应、控制通知和反向请求，再提交业务队列，避免回调等待被自身请求阻塞。

| 错误 | JSON-RPC code |
|---|---|
| JSON 解析、请求结构、方法、参数、内部错误 | -32700、-32600、-32601、-32602、-32603 |
| 取消、期限、不可用、容量 | -32001、-32002、-32003、-32004 |
| 认证拒绝、到期、权限拒绝 | -32005、-32006、-32007 |

保留结构化 `error.data.code` 与受限的 detailCode。限制消息、整批响应、JSON 深度、转码后字节和待答回调数。无法返回整个批次时明确结果可能已产生，不重放写操作。

## 验收

Python 与 Node.js 分别跑通知混合批次、无效批次、数值和字符串 ID、反向调用、身份到期、旧流跨挂载更新和双向关闭。普通客户端无需扩展协商即可调用 Unary。流式扩展必须在能力交集和方法表均允许时才可打开，见 [RFC-523](./RFC-523-jsonrpc-streams.md)。

## 4.1 设计依据

- [doc/json-rpc.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/json-rpc.md)
- [src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Batch.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Batch.cs)
- [src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Mount.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Mount.cs)
- [test/SharpLink.IntegrationTests/JsonRpcGatewayTests.Peers.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/JsonRpcGatewayTests.Peers.cs)
