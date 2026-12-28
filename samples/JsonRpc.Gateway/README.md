# 用 Python 和 Node.js 调用 SharpLink 报价服务

这个 SharpLink 4.0 样例把 `IQuotes` 注册到 JSON-RPC 网关。Python 和 Node.js 客户端都只用标准库，分别通过 HTTP 和 WebSocket 验证报价、通知、流控、反向折扣计算和取消。网关只监听本机回环地址。

接入自己的服务时，请看 [JSON-RPC 网关指南](../../doc/json-rpc.md)。需要从 .NET 发送客户端流或双工流时，请看 [原生 Schema 与 DynamicClient](../../doc/schema-dynamic-client.md)。

## 一键验证

在仓库根目录运行。需要仓库指定的 .NET SDK、.NET 10 ASP.NET Core 运行时、Python 3.9+ 和 Node.js 20+。NativeAOT 版本还需要本机的 C++ 链接工具链。

```sh
python3 samples/JsonRpc.Gateway/smoke.py
python3 samples/JsonRpc.Gateway/smoke.py --aot
```

脚本将网关发布到临时目录，生成只供本次运行使用的随机凭据，让 Kestrel 在 IPv4 回环地址选择空闲端口。Python 和 Node.js 依次访问同一进程，随后脚本关闭网关。两个客户端全部通过时输出 `JSONRPC_SMOKE_OK`。启动失败、超时、错误码不符或回调顺序异常都会让脚本以非零状态退出。

已有发布产物时可跳过构建。把路径换成本机的 DLL 或 NativeAOT 可执行文件。

```sh
python3 samples/JsonRpc.Gateway/smoke.py --gateway /path/to/JsonRpc.Gateway.dll
```

仓库内的项目使用源码引用。单独复制本目录时，项目默认使用 `SharpLink.Sdk` 和 `SharpLink.Interop.JsonRpc` 4.0.0 包，可用 MSBuild 属性 `SharpLinkPackageVersion` 指定同一批次的版本。已按目标配置还原依赖时可给脚本添加 `--no-restore`。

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
python3 -B python/client.py
node node/client.mjs
```

报价以分为单位。3 件商品每件 250 分，curl 应收到下面的响应。

```json
{"jsonrpc":"2.0","id":1,"result":750}
```

把请求体替换为下面的内容，可以查看参数、返回类型和方法签名。网关按生成的 Schema 匹配方法名，调用时保留接口首字母 `I` 和方法后缀 `Async`。

```json
{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":{"contract":"IQuotes"}}
```

两个客户端分别输出 HTTP 和 WebSocket 通过信息后，在网关终端按 Ctrl+C 退出。

## 客户端验证了什么

| 阶段 | 客户端动作 | 可以观察到的结果 |
| --- | --- | --- |
| HTTP 认证与错误 | 不带凭据请求，再用负数量或未知方法请求 | HTTP 401 对应 `-32005`，方法错误分别为 `-32602`、`-32601` |
| 通知与批处理 | 省略 `id` 发送 `MarkAsync`，用 `WaitForMarkAsync` 读取标记 | HTTP 通知返回 204，批量响应只含有 ID 的调用 |
| WebSocket 报价流 | 向 `/rpc/ws` 发送 `IQuotes.WatchAsync` | 先收到 `streamId`，初始信用为 1，首项序号为 0 |
| 反向调用 | 暂不补充信用，再请求 `DiscountAsync` | C# 发出 `Client.Discount`，客户端用原始 `s:` 开头的 ID 返回 375 |
| 并发准入 | 在回复折扣前额外请求一次 HTTP 报价 | 流与回调占满两个名额，第三次请求得到 `-32004`、`ResourceExhausted`、`detailCode=3` |
| 恢复和结束 | 每消费一项就按需发 `$/stream/credit`，每次授予 1 项 | 依次收到 110、111、112，随后 `$/stream/complete` 的 `count` 为 3 |
| 两种取消 | 用 `$/stream/cancel` 停止第二条流，再等 `Client.Ready` 回调后用 `$/cancelRequest` 取消等待 | 流结束时计数为 1，两种取消都返回 `-32001`，同连接上的下一次报价成功 |

## 常见问题

| 现象 | 检查方法 |
| --- | --- |
| 网关启动时提示设置凭据，或手动调用返回 401 | 确认两端的 `SHARPLINK_SAMPLE_TOKEN` 一致。环境变量只放令牌值，客户端会添加 `Bearer ` 前缀 |
| 收到第一个价格后停住 | 本样例的信用窗口为 1。检查客户端是否回复了 `Client.Discount`，并在处理完首项后用收到的 `streamId` 补充一个信用 |
| 客户端断言偶尔失败 | 两个客户端共享一个标记和两个准入名额，请依次运行。不要在验证并发准入时同时运行其他探测请求 |
| 自己的客户端收到 `-32002` | 本例调用期限为 20 秒，包含流等待和回调时间。等待原请求结束的同时也要读取服务端发来的请求 |

## 代码入口与边界

- [Program.cs](Program.cs) 显式配置凭据提取、SharpLink 认证、契约可见范围、准入和窗口。仅监听 `127.0.0.1`。示例令牌只适合本机开发。
- [Quotes.cs](Quotes.cs) 使用 `[RpcContract]`、`[SharpLinkDiscoverable]` 和生成的服务桩。项目关闭了默认的 JSON 反射序列化。
- [Python 入口](python/client.py) 和 [Node.js 入口](node/client.mjs) 展示调用顺序。各自的 `quotes` 文件负责核对 ID、流序号和结构化错误，`wire` 文件实现带认证头的本机 HTTP 与 WebSocket 文本传输。
- 这两个演示客户端只对受控场景的消息顺序作断言。生产客户端还需按请求 ID 和流 ID 分派任意交错的消息，并使用支持 TLS 的完整 WebSocket 库。
