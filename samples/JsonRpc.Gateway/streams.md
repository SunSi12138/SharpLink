# JSON-RPC streams/1

在这个目录下构建本地网关，设置只用于本次测试的凭据，再执行两个客户端。两个程序分别运行 NDJSON 和 Content-Length，会话结束后检查退出码及额外输出。

```sh
dotnet build JsonRpc.Gateway.csproj -c Release -p:UseSharpLinkPackages=false
export SHARPLINK_SAMPLE_TOKEN="$(python3 -c 'import secrets; print(secrets.token_urlsafe(24))')"
python3 -B python/streams.py dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
node node/streams.mjs dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
```

每种 stdio 分帧首先在独立连接上重放 [RFC-523](../../doc/rfc/5.0/RFC-523-jsonrpc-streams.md#可重放轨迹) 的[九条消息](double.jsonl)。协商窗口为 1，客户端在第 1、3、5、7 步发送，其他步骤逐条比对收到的 JSON 值。客户端先归还输出信用，再读取输入信用。此顺序描述客户端的操作，不能据此推断双方写入系统管道的先后。随后另开连接，检查先读输入信用、穿插一次 Unary 调用、再归还输出信用的情形。

要用 WebSocket 运行包含并行 Unary 调用的逐帧检查，按[手动调用](README.md#手动调用)启动网关，在客户端终端设置相同凭据，依次执行 `python3 -B python/client.py` 和 `node node/client.mjs`。两个脚本各自建立单独的双工测试连接。

## 取消后的名额检查

收到取消响应时，处理器可能仍在退出。网关在实际清理结束前保留并发名额。逐帧脚本收到取消响应并发送该场景的迟到通知后，在同一连接上调用示例方法 `IMath.WaitForDrainAsync`。这个调用本身占用两个名额中的一个。它等到计数只剩自身，返回 1，然后脚本才启动下一场景。每次并行报价仍须在首次请求时返回 42，默认网关的上限保持为 2，满额立即拒绝。

此检查要求独立运行示例进程、启用 .NET 计量、一次只运行一个脚本。脚本内的并发调用照常执行。示例启动时开始监听 `sharplink.admission.permits.active`，此项统计整个进程，其他网关或客户会影响读数。多租户应用应直接跟踪各自的执行和资源释放，不能用这一读数判断具体会话是否清空。

## 业务调用

[Python](python/quickstart.py) 和 [Node.js](node/quickstart.mjs) 都使用同一连接上的 `RpcClient`。在首次调用 `stream` 或 `upload` 时，客户端会自动协商。普通参数放在第二个参数，有限的输入序列按 Schema 名称放在第三个参数。输出和各个输入分别拥有一个信用。下面两组代码分别返回 `[6, 10, 16]` 和 `42`。

```python
doubled = list(peer.stream("IMath.Double", {}, {"x": [3, 5, 8]}))
total = peer.upload("IMath.Sum", {}, {"y": [22], "x": [12, 8]})
```

```js
const doubled = [];
for await (const item of peer.stream('IMath.Double', {}, { x: [3, 5, 8] })) doubled.push(item);
const total = await peer.upload('IMath.Sum', {}, { y: [22], x: [12, 8] });
```

Python 提前结束迭代时请显式调用 `close()`，或使用 [contextlib.closing](python/stdio.py)。Node.js 使用 [for await 循环中的 break](node/stdio.mjs)。如果原请求还没有终态，两个模块都会发送一次取消，读到原请求 ID 的结果或错误才释放调用。最后一项和取消相遇时，网关可能已经选定成功。此时仍要核对输入槽已关闭、输出 `complete` 和最终项数。取消后收到的信用不会重新启动上传。

### 单项字节数

Node.js 的 [parseJson](node/json.mjs) 和 Python 的 [decode_message](python/rpc.py) 都按收到的原始 JSON 值核对大小。例如，字符串中的转义形式可能比解码后的内容长。自定义 Node.js 传输若直接传入普通对象，客户端只能按示例发送器的编码估算接收大小。

WebSocket 和两种 stdio 读取器按收到的 `params.data` 原始 JSON 值计算 UTF-8 字节数，保留值内的空格和转义。180 个 `true` 组成的紧凑数组占 901 字节，协商上限为 1024 字节时可以接收。用 Python 上传同一列表时，样例编码器在逗号后加空格，实际需要 1080 字节，因此在开流前拒绝。每次获取信用后还会复查即将发送的项。网关另行检查二进制大小。

自定义 Python 传输可在接收时把完整消息的 UTF-8 字节交给 `rpc.decode_message`。只返回普通字典时，客户端只能按紧凑 JSON 估算接收大小。若发送编码与默认 `json.dumps` 不同，请像 [stdio](python/stdio.py) 一样提供 `encode_json(value)`，返回实际发送的 UTF-8 字节。

## 逐帧检查

客户端先验证空批次、含无效项和显式 null ID 的批次、混合通知和同值异型 ID。协商前直接开流会返回 `-32601`。客户端通过 `sharplink.capabilities` 协商，只有返回的扩展名包含 `streams/1` 时才启用。协商成功后将开流请求放入批次仍会返回 `-32601`。每个连接使用协商后的 `window`、`maxActiveStreams` 和 `maxItemBytes`。网关还按 `MaxBufferedStreamBytes` 限制该连接排队的二进制数据。

* `IMath.Double` 在上传结束前返回首项。输出无剩余额度时插入一次 Unary 调用，验证普通请求仍能返回。
* 两次取消分别发生在读到 `accepted` 之前和末个输入发送后。后者已消费第一项，输出信用耗尽。客户端校验原请求 ID 的 `-32001`，再补发迟到的信用并检查后续普通请求的响应。
* `IMath.Sum` 先完成命名输入 y，再上传 x。输入名区分大小写，声明顺序不影响槽位。
* `IMath.Reverse` 由网关发起 `PeerMath.Double`。监听端使用 `l:` 序号，拨号端使用 `d:` 序号。两个方向拥有独立的请求 ID。`IMath.ReverseSum` 再发起反向双输入上传。客户端等 y 结束后才给 x 补充信用，最终计算 12 + 8 + 22 并回传 42。
* 对带输入的 OneWay，使用 `sharplink.stream.open`，其 `params` 为 `{"method":"契约.方法","params":{}}`，流描述仍放在请求根对象的 `_meta.streams`。最终 null 只代表网关接收完成。

`$/stream/complete` 仅关闭指定方向。每次调用只处理一次原请求 ID 的最终 result 或 error。处理器提前返回时，收到 `$/stream/stop` 的输入槽必须停止生产。取消整次调用可发送 `$/cancelRequest` 加原请求 ID，或发送 `$/stream/cancel` 加 call。断连后禁止自动重放。

通过 `RegisterService(registration, "json")` 挂载 Node 注册句柄时，先在 Node 声明 `Gateway("json")` 和身份策略。网关负责验证入口凭据，Node 再检查授权范围和准入。需要发现时，在 Node 端同时配置 `AllowDiscovery("json")`。代理和 Schema 挂载只向上游传播 `ForwardedMetadataKeys` 中列出的元数据，默认不传播。

## 跨进程检查

[Python](python/lifecycle.py) 与 [Node.js](node/lifecycle.mjs) 分别用 NDJSON（`--stdio`）和 Content-Length（`--stdio-content-length`）运行以下场景，每次启动独立的临时网关。沿用上面的凭据和发布路径，可分别运行以下命令。两个脚本也由 [smoke.py](smoke.py) 调用。

```sh
python3 -B python/lifecycle.py dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
node node/lifecycle.mjs dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
```

* `--rollover` 通过独立认证的 TCP 会话挂载报价目录。首笔 3 件的总价为 6。发布每件 3 分的新价格，并撤回原 `IQuotes` 契约。等目录仅剩 `IPriceBook` 后，原契约的方法返回 `-32601`。同一连接上，新旧两条流分别上传 4 件，新流返回 12，旧流返回 8。两个方向分别半关闭，网关退出前等待旧服务释放。
* `--expiry` 给通过认证的会话设置 4 秒有效期。客户端读取首项后保持输入打开。原流和后续普通请求都必须返回 `-32006` 与 `AuthenticationExpired`。
* `--bounded` 分别搭配两种 stdio 分帧。两条活动上传占满准入名额，第三条流在队列里取消，不能出现 `accepted`。客户端还在第一项和第二项输出后分别取消，随后补发迟到的输入结束通知。反向的 `PeerMath.Double` 分别在确认前、输入信用耗尽时、首项输出和末项输出后取消。每次反向调用取消前，并行报价必须返回 42。客户端逐次核对回调取消通知和外层请求唯一的错误终态。
* `IMath.JoinAsync` 在同一次双工调用里重放[动态矩阵](../../eng/dynamic-matrix/Service.cs)的双输入场景。窗口为 1，先上传 3 和 4 并关闭 left，收到 7。暂不补输出信用，上传 right 的 8，确认服务端已读取并且并行报价返回 42，补信用后收取 −8。上传 9 并关闭 right，再次核对读取和报价。第一次调用在 −9 等待信用时取消，只能收到原 ID 的 `-32001`。补发迟到信用后，第二次调用走完 7、−8、−9，输出结束和最终响应的计数都必须为 3。第三次先关 right 再关 left，检查双空流的输出计数为 0。
* 只有 `--bounded` 接入 `IQuotes.WaitForMarkAsync` 观察双输入处理进度。标记 8 和 9 表示 right 已被读到，−1、−2、−3 分别表示相应调用已退出输入枚举。客户端逐次等到退出标记才继续，网关关闭前再核对左右读者与输出迭代器的进入和退出次数。
* 在 `--bounded` 中，排队的二进制流项合计上限为 4 字节。让 `IMath.Sum` 等待 x，y 暂存一个 Int32。此时另一条上传或反向输出再提交一个整数会收到 `-32004`。取消占用者后重新上传，求和返回 42。最后在 y 暂存和反向输入等待信用时关闭标准输入，分别核对 `Cancelled` 和 `Unavailable`。网关检查节点活动调用数、队列和已登记的对端会话，客户端检查没有多余帧且进程正常退出。这里验证的是会话缓冲配额，未测量整个进程的内存峰值。
