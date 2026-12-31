# RFC-523　JSON-RPC 上传、多输入与双工流

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-522](./RFC-522-jsonrpc.md) · [RFC-510](./RFC-510-streams.md)

规定可互操作的双向流扩展、半关闭、信用、错误与消息样例。

## 设计约束

4.1 已有输出流、反向输出流和信用通知，但不能在同一调用里持续上传并接收输出。5.0 在 WebSocket 和 stdio 引入 `streams/1`。使用一条带 id 的 JSON-RPC 请求打开整个调用；过程消息全部是通知；原 id 仅接收一次最终结果或错误。这样，上传后返回普通结果无需再发第二个请求，双工也不需要把半关闭伪装成调用结束。

## 协商和标识

双方在会话中先用 `sharplink.capabilities` 交换扩展名、最大活动流数、单项字节上限与窗口，取较小值。未协商时不列出扩展形态。HTTP、批次项、无 id 通知不能打开长流。带输入的 OneWay 使用带 id 的 `sharplink.stream.open` 封装，最终回执仅表示网关本地接收完毕，不能推断远端业务结果。

`call` 在会话内不复用，由发起方按 `d:` 或 `l:` 前缀加递增序号构造。与 id 分离，防止迟到的流通知污染其他请求。`slot` 等于 Schema 中的输入名或保留输出名 `$out`，方向由槽的发送者决定。普通参数放 `params`，流描述放 `_meta.streams`。接收方校验全部槽、准入与限额后，先提交 accepted，再允许输入。接收方授予输入信用，发起方在打开时授予输出信用。

## 可重放轨迹

下面展示 `IMath.Double` 的完整双工调用。假定双方已经协商，窗口为 1。每行一个 JSON 值。事件 1、3、5、7 由拨号端发出，其余由监听端发出。第 4 行在上传结束之前返回第一项，第 7 行只关闭输入。

```jsonl
{"jsonrpc":"2.0","id":17,"method":"IMath.Double","params":{},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x"],"outputCredit":1}}}
{"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"d:7","inputCredit":{"x":1}}}
{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:7","slot":"x","seq":0,"data":3}}
{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:7","slot":"$out","seq":0,"data":6}}
{"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:7","slot":"$out","credit":1}}
{"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:7","slot":"x","credit":1}}
{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"x","count":1}}
{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"$out","count":1}}
{"jsonrpc":"2.0","id":17,"result":{"call":"d:7","count":1}}
```

## 形态和状态机

| 形态 | open | 成功终态 |
|---|---|---|
| 上传后返回值 | 一个或多个 inputs，不带 outputCredit | 原 id 的 result 为方法返回值 |
| 双工 | inputs 与 outputCredit 都有 | 输出 complete 后以原 id 返回 call 与输出项总数 |
| 仅输出 | inputs 为空，有 outputCredit | 同双工 |
| 反向发起 | 回调方互换，使用自身前缀和独立请求 id | 同形态规则 |

每槽独立 `Open → HalfClosed`。item 从 seq=0 开始，发送消耗一项额度，消费释放后用正增量补充，未用信用不能超过协商窗口。信用与会话字节配额同时生效。每个输入最多有一个生产者。complete 的 count 等于下一 seq，不占信用。多个输入独立结束，不能等待全部上传完才启动处理器。若处理器提前返回，通过 `$/stream/stop` 指明 call、slot，停止该槽，忽略已在途的尾部并释放缓冲，不等待对端确认才交付最终响应。

## 异常与终止

- 打开失败直接返回原 id 的错误，没有 accepted。开始前不允许发送 item。活动 call 内错序、重复结束、无信用发送、未知槽位或 count 不符，取消全部相关生产者并向原请求返回一次 -32602。对通知本身不回包。
- `$/cancelRequest` 按原 id、`$/stream/cancel` 按 call 结束整次工作。超时包括等待信用；对应终态为 -32001 或 -32002。已交付部分输出后失败时，以原 id 的 error 为准，枚举器读完已收到项后抛出错误，不再发送成功终态。
- 业务终态与取消同拍由接收方一次裁决。已结束 call 的迟到通知不能重建会话状态。断连时双方取消本地工作，无重放。保留有界的序号高水位及活动项表，不为所有历史调用永久留表项。

## 验收

以示例为首个向量，再交换方向、增加输入 y、切换 stdio 两种分帧。分别在 accepted 前、信用耗尽、首个输出后和最后一项后取消。模拟慢读者和反向回调，验证并行 Unary 可以完成。Python、Node.js 各实现一端，逐条检查序号、信用、最终响应唯一性、内存水位和断开后释放。

## 4.1 设计依据

- [src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Session.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.Session.cs)
- [src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.ReverseStream.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Interop.JsonRpc/JsonRpcBridgeDispatcher.ReverseStream.cs)
- [test/SharpLink.IntegrationTests/JsonRpcGatewayTests.PeerStreams.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/JsonRpcGatewayTests.PeerStreams.cs)
- [doc/json-rpc.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/json-rpc.md)
