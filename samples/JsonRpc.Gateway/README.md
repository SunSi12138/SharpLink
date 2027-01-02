# 用 Python 和 Node.js 调用 SharpLink 报价服务

这个 SharpLink 5.0 样例把 `IQuotes` 和 `IMath` 注册到 JSON-RPC 网关。Python 和 Node.js 客户端都只用标准库，通过 HTTP、WebSocket 和标准输入输出验证报价、通知、流控、反向折扣计算和取消。网关只监听本机回环地址。

先看 [Python 业务调用](python/quickstart.py) 或 [Node.js 业务调用](node/quickstart.mjs)。两个入口都从 HTTP 获取 750 分的总价，通过 WebSocket 标记订单、收取三笔报价，并在服务端反向请求时给出 375 分的折扣价。收到 `Client.Ready` 后，客户端取消正在等待的请求。两个客户端还会调用 `IMath.Double` 做双工传输，向 `IMath.Sum` 上传两个命名输入，再用 `IMath.Subtract` 逐对计算 x − y。按 y、x 的顺序传入 [4, 7] 和 [10, 2]，两种客户端都应收到 [6, −5]。协议处理和传输代码放在独立模块中。

接入自己的服务时，请看 [JSON-RPC 网关指南](../../doc/json-rpc.md)。要逐帧查看协商、上传、多输入和反向双工，请看 [streams/1 示例](streams.md)。

## 一键验证

在仓库根目录运行。需要仓库指定的 .NET SDK、.NET 10 ASP.NET Core 运行时、Python 3.9+ 和 Node.js 20+。NativeAOT 版本还需要本机的 C++ 链接工具链。

```sh
python3 samples/JsonRpc.Gateway/smoke.py
python3 samples/JsonRpc.Gateway/smoke.py --aot
```

脚本将网关发布到临时目录，生成只供本次运行使用的随机凭据，让 Kestrel 在 IPv4 回环地址选择空闲端口。Python 和 Node.js 依次访问同一进程。随后两个客户端各自启动 NDJSON 和 `Content-Length` 子进程，验证双向 stdio 调用。[跨进程检查](streams.md#跨进程检查)还会验证身份到期、价格更新时旧流继续计价、取消时点和会话缓冲上限。脚本还会用同一发布产物启动一次 `--mount`，通过回环 TCP 自动挂载原生报价服务，验证成功后输出 `JSONRPC_TCP_MOUNT_OK`。使用 `--aot` 时，脚本还会检查该进程报告的 `RuntimeFeature.IsDynamicCodeSupported` 为 `false`。脚本会关闭所有网关。全部通过时输出 `JSONRPC_SMOKE_OK`。启动失败、超时、错误码不符或回调顺序异常都会让脚本以非零状态退出。

已有发布产物时可跳过构建。把路径换成本机的 DLL 或 NativeAOT 可执行文件。

```sh
python3 samples/JsonRpc.Gateway/smoke.py --gateway /path/to/JsonRpc.Gateway.dll
```

仓库内的项目使用源码引用。单独复制本目录时，项目默认使用 `SharpLink.Sdk`、`SharpLink.Core` 和 `SharpLink.Interop.JsonRpc` 5.0.0 包，可用 MSBuild 属性 `SharpLinkPackageVersion` 指定同一批次的版本。已按目标配置还原依赖时可给脚本添加 `--no-restore`。

## 手动调用

下面的示例从本目录启动服务。请在两个终端中设置相同的本地演示凭据。手动运行默认端口为 5088，可通过 `SHARPLINK_SAMPLE_PORT` 在两端同步调整。

```sh
export SHARPLINK_SAMPLE_TOKEN=local-quotes-demo
export SHARPLINK_SAMPLE_PORT=5088
dotnet run --project JsonRpc.Gateway.csproj
```

看到 `JSONRPC_READY` 和监听地址后，在另一个终端进入同一目录并运行以下命令。

```sh
export SHARPLINK_SAMPLE_TOKEN=local-quotes-demo
export SHARPLINK_SAMPLE_PORT=5088
curl -sS "http://127.0.0.1:$SHARPLINK_SAMPLE_PORT/rpc" \
  -H "Authorization: Bearer $SHARPLINK_SAMPLE_TOKEN" \
  -H 'Content-Type: application/json' \
  --data '{"jsonrpc":"2.0","id":1,"method":"IQuotes.TotalAsync","params":{"units":3,"cents":250}}'
python3 -B python/quickstart.py
node node/quickstart.mjs
```

报价以分为单位。3 件商品每件 250 分，curl 应收到下面的响应。

```json
{"jsonrpc":"2.0","id":1,"result":750}
```

把请求体替换为下面的内容，可以查看参数、返回类型和方法签名。网关按生成的 Schema 匹配方法名，调用时保留接口首字母 `I` 和方法后缀 `Async`。

```json
{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":{"contract":"IQuotes"}}
```

要验证完整的错误码、准入和流控交互，可以继续运行逐帧检查。完成后在网关终端按 Ctrl+C 退出。

```sh
python3 -B python/client.py
node node/client.mjs
```

## 64 位整数

[Python 回执用例](python/receipts.py) 直接用标准库的 `int` 接收和发送 `Int64`、`UInt64`。例如，`IQuotes.ReceiptAsync` 接受命名参数 `{"quoteId":18446744073709551615,"orderId":-9223372036854775808}`，也接受按声明顺序排列的 `[-9223372036854775808,18446744073709551615]`。返回的 `QuoteReceipt` 保留 C# 字段名 `OrderId` 和 `QuoteId`。不要把这些数字转换为浮点数。

在 Node.js 22+ 上运行完整的 64 位整数用例。样例按运行时能力检查 `JSON.parse` 的 `context.source` 和 `JSON.rawJSON`。Node.js 20 仍可使用普通报价、通知、流和回调。缺少任一能力时，遇到超出安全整数范围的 64 位整数（包括 Schema 中的 ID 和签名）会显式报错。没有原始数字文本时，部分舍入为大整数的浮点数也会触发此保护。

[编解码模块](node/json.mjs) 保留安全整数的 `Number` 类型。读取超出 ±(2⁵³ − 1) 的 64 位十进制整数时返回 `BigInt`，含小数点或指数的数字仍按浮点数读取。发送时请直接传 `BigInt`，模块会写成 JSON 数字。若传入的 `Number` 会写成超出安全范围的无小数点、无指数整数，模块会拒绝发送，以免把已经舍入的值当作 ID。

浮点数也可能触发这项保护。例如 `1E16` 在支持原始数字文本的运行时可读为 `Number`，但标准序列化会将它写成 `10000000000000000`，已经无法与不安全的整数区分。若契约明确要求 `Float64`，可在支持 `JSON.rawJSON` 的运行时对有限数值显式传入 `JSON.rawJSON(value.toExponential())`。回调返回值无法序列化时，样例客户端会用原请求 ID 回复 `-32603`，网关无需等到超时。连接写入失败仍会向调用方抛出错误。

启动上面的默认网关后，保留客户端终端设置的环境变量。将下面的代码保存到本目录的 `receipt.mjs`，用 `node receipt.mjs` 运行。

```js
import { httpCall } from './node/rpc.mjs';
import { post } from './node/wire.mjs';

const receipt = await httpCall(post, 'IQuotes.ReceiptAsync', {
  orderId: -9223372036854775808n,
  quoteId: 18446744073709551615n,
});
console.log(receipt.OrderId, receipt.QuoteId);
```

`smoke.py` 在 HTTP、WebSocket 和两种 stdio 分帧上检查回执。在支持上述能力的运行时还会检查完整的 64 位边界值和 Schema。旧运行时会检查对大整数的拒绝行为。可单独运行 `node --test node/json.test.mjs` 检查整数、回调和通知。在仓库内运行时还会对照可移植线格式的 UInt64 向量。

### 通过同一连接修订回执

[Python](python/receipts.py) 和 [Node.js](node/receipts.mjs) 客户端还在 WebSocket 和两种 stdio 连接上调用 `IQuotes.ReviewAsync`。该方法接收一份回执，发出原件作为第一个流项，再反向调用 `Client.Revise`。客户端检查收到的 `params.receipt`，返回修改后的回执。网关通过生成的 C# 代理读取回调结果，作为第二个流项发回。两端按字段核对两个不同的对象。

传入 `[null]` 会在开流前收到 `-32602`。若客户端给 `Client.Revise` 返回 `null`，客户端先读到第一项，再从原请求 ID 收到 `-32603` 和 `DataLoss`。失败没有成功的半关闭或计数响应。以上用例使用默认网关。自动挂载模式仍然只允许总价查询和报价流。

## 接收服务器主动发起的请求

另开一条连接到样例专用的 `/rpc/peer`。下面两个客户端在升级后直接等待消息，无须先调用报价服务。

```sh
python3 -B python/peer.py
node node/peer.mjs
```

服务器通过认证后从会话注册表找到连接，调用生成代理的 `Discount(750, ...)`。客户端处理收到的 `Client.Discount` 请求，返回 375。服务器读到该结果后，通过单向通知 `Client.Accepted` 将折扣价发回客户端确认。两个脚本都检查收到的价格。`smoke.py` 也会执行这组交互。

每条演示连接使用独立的注册表，避免使用同一演示凭据的多个客户端之间串话。普通报价入口仍使用 `/rpc/ws`。

## 通过 TCP 自动挂载后端

默认模式只注册本地报价服务。要单独验证 [自动挂载](MountedGateway.cs)，先退出之前的网关。在本目录保留两端相同的示例令牌与端口，然后在第一个终端运行以下命令。

```sh
dotnet run --project JsonRpc.Gateway.csproj -- --mount
```

看到 `JSONRPC_READY` 后，在第二个终端运行 [挂载验证脚本](python/mounted.py)。

```sh
python3 -B python/mounted.py
```

这个模式在同一进程内启动两个回环监听器。原生后端使用临时端口和独立的随机凭据，只发布 `JsonRpc.Gateway.IQuotes`。网关通过 `SharpLinkNode.OpenSessionAsync` 建立独立 TCP 会话，调用 `MountSchemasAsync` 从后端拉取契约，网关上没有本地报价处理器。

脚本检查匿名发现被拒绝，并比较契约声明与当前可调用的方法。HTTP 和尚未协商的 WebSocket 只列出 `TotalAsync`，协商 `streams/1` 后 WebSocket 才列出 `WatchAsync`。两种入口都拒绝 `MarkAsync`。脚本验证两次报价和三笔流数据，完成后可按 Ctrl+C 关闭服务。

## 使用标准输入输出

将前面的 `SHARPLINK_SAMPLE_TOKEN` 保留在环境中，替换下面的发布路径即可单独运行 [Python 子进程用例](python/stdio.py) 或 [Node.js 子进程用例](node/stdio.mjs)。Python 依次验证两种分帧。Node.js 用 `--stdio` 选择每行一条消息的 NDJSON，用 `--stdio-content-length` 选择按 UTF-8 字节数读取消息。使用 NativeAOT 时，把 `dotnet /path/to/JsonRpc.Gateway.dll` 换成可执行文件的路径。

```sh
python3 -B python/stdio.py dotnet /path/to/JsonRpc.Gateway.dll
node node/stdio.mjs --stdio dotnet /path/to/JsonRpc.Gateway.dll
node node/stdio.mjs --stdio-content-length dotnet /path/to/JsonRpc.Gateway.dll
```

脚本把本次调用凭据通过子进程环境变量 `SHARPLINK_STDIO_TOKEN` 传入。网关从 `SHARPLINK_SAMPLE_TOKEN` 读取期望值。标准输出仅发送协议消息，这两种模式都不启动 HTTP 监听器。

Node.js 复用 WebSocket 的 RPC 客户端，在折扣回调内向同一子进程请求报价。收到 110、111 两笔报价后，客户端在流仍打开时发起一次普通调用，确认结果为 42，随后取消流和另一个等待中的请求。最后关闭标准输入，检查网关正常退出。

## 客户端验证了什么

| 阶段 | 客户端动作 | 可以观察到的结果 |
| --- | --- | --- |
| HTTP 认证与错误 | 不带凭据请求，再用负数量或未知方法请求 | HTTP 401 对应 `-32005`，方法错误分别为 `-32602`、`-32601` |
| 通知与批处理 | 省略 `id` 发送 `MarkAsync`，用 `WaitForMarkAsync` 读取标记 | HTTP 通知返回 204，批量响应只含有 ID 的调用 |
| WebSocket 报价流 | 先调用 `sharplink.capabilities`，再带 `_meta.streams` 请求 `IQuotes.WatchAsync` | 先收到 `$/stream/accepted`，输出信用为 1，首项序号为 0 |
| 反向调用 | 暂不补充信用，再请求 `DiscountAsync` | C# 发出 `Client.Discount`，客户端用原始 `s:` 开头的 ID 返回 375 |
| 并发准入 | 在回复折扣前额外请求一次 HTTP 报价 | 流与回调占满两个名额，第三次请求得到 `-32004`、`ResourceExhausted`、`detailCode=3` |
| 恢复和结束 | 每消费一项就按需发 `$/stream/credit`，每次授予 1 项 | 依次收到 110、111、112，随后 `$out` 半关闭，原请求 ID 返回匹配的 `call` 和 `count=3` |
| 两种取消 | 用 `$/stream/cancel` 停止第二条流，再等 `Client.Ready` 回调后用 `$/cancelRequest` 取消等待 | 已收到的首项有效，两次取消分别在原 ID 返回 `-32001`，同连接上的下一次报价成功 |
| 逐对相减 | 在 WebSocket 和两种 stdio 分帧下，x 和 y 都保持打开，收到首项 6 后暂不补输出信用 | 两个输入各自获得信用并提交第二项，并行报价返回 42。补信用后收到 −5 |
| 末项与取消 | 分别正常关闭、只关 x、末项后取消、关完两槽立即取消 | 正常返回 `count=2`，只关 x 时先收到 y 的 `stop`。末项后保留 x 再取消必须返回 `-32001`。最后半关闭与取消相邻时只允许一个终态，成功和取消均可 |

## 常见问题

| 现象 | 检查方法 |
| --- | --- |
| 网关启动时提示设置凭据，或手动调用返回 401 | 确认两端的 `SHARPLINK_SAMPLE_TOKEN` 一致。环境变量只放令牌值，客户端会添加 `Bearer ` 前缀 |
| 收到第一个价格后停住 | 本样例的信用窗口为 1。检查客户端是否回复了 `Client.Discount`，并在处理完首项后使用本次 `call` 为 `$out` 槽补充一个信用 |
| 客户端断言偶尔失败 | 两个客户端共享一个标记和两个准入名额，请依次运行。不要在验证并发准入时同时运行其他探测请求 |
| 自己的客户端收到 `-32002` | 本例调用期限为 20 秒，包含流等待和回调时间。等待原请求结束的同时也要读取服务端发来的请求 |

## 代码入口与边界

- [Program.cs](Program.cs) 显式配置凭据提取、SharpLink 认证、契约可见范围、准入和窗口。仅监听 `127.0.0.1`。示例令牌只适合本机开发。
- [Quotes.cs](Quotes.cs) 使用 `[RpcContract]`、`[SharpLinkDiscoverable]` 和生成的服务桩。项目关闭了默认的 JSON 反射序列化。
- [Python RPC 模块](python/rpc.py) 和 [Node.js RPC 模块](node/rpc.mjs) 接收实现 `send` 和 `receive` 的 JSON 传输对象。它们按原请求 ID 和 `call` 分派消息，在首次调用 `stream` 或 `upload` 时协商 `streams/1`。需要先查询可用的流方法时，显式调用 `negotiate()`。可分别传入同步或异步的 `post` 函数进行 HTTP 调用。
- 在等待调用结果和迭代流时，模块会读取并处理回调。Node.js 的 `Client.Discount` 在同一连接上再次请求 `TotalAsync`，得到折扣价后才答复网关。外层和内层请求各占一个准入名额。Node.js 的回调也可以等待已有的报价 Promise。请求等待期间，同一读取器会继续分派消息，直接调用 `await peer.read()` 则会等本帧回调处理完。有 ID 的反向请求默认最多并发 64 个，超额请求得到 `-32004`。若写回调响应时连接出错，等待中的调用会收到该错误，后续请求需要新建连接和客户端。Python 客户端使用单线程阻塞读取。两个模块都请求每连接最多 2 个流调用、每项 1024 字节、每槽窗口为 1。每个输出槽最多缓存 1 项，消费后才补充信用。输入示例接受有限数组，异步生产者可参考 [逐帧轨迹](streams.md)。
- Python 在分派无 ID 通知时会隔离处理器异常，等待中的报价和流继续读取。可通过 `peer.failed_notifications` 查询失败次数。通知不回包。处理器在读取线程运行，请避免在其中长时间阻塞。
- Node.js 为已订阅的普通通知和 `$/cancelRequest` 分别保留处理额度。它们和有 ID 的反向请求分别受 `maxBuffered` 限制，默认每类 64 个。通知不回包，处理器超额时丢弃，抛错时结束该通知。可分别从 `peer.notifications` 和 `peer.cancellations` 查看正在处理的数量 `active`、丢弃数 `dropped` 和失败数 `failed`。
- Node.js 主动调用 `ws.close()` 时，在途读取器会接收关闭确认，重复调用共享同一次关闭。两种客户端在空闲时关闭 WebSocket 都允许已在途的通知先于关闭确认到达，仍拒绝多出的结果。关闭不等待业务回调结束，迟到的回调无法再写入文本帧。需要确保回调已答复时，请先等待相应的外层请求或显式的 `peer.read()` 完成。
- [Python 嵌套回调用例](python/reentry.py) 使用一对本地套接字和现有分帧模块，验证回调等待内层报价期间收到的开流确认和首项。客户端在发出请求前登记队列，收到原 ID 的最终响应后才结束迭代。Node.js 的同类场景见 [客户端测试](node/json.test.mjs)。可单独运行 `python3 -B python/reentry.py`，也可通过 `smoke.py` 一并检查。
- [Python 逐帧检查](python/client.py) 和 [Node.js 逐帧检查](node/client.mjs) 保留固定顺序的协议断言。各自的 `wire` 文件提供带认证头的本机 HTTP 与 WebSocket 文本传输。生产环境应替换成支持 TLS 的完整传输库。
