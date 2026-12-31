# JSON-RPC streams/1

在这个目录下构建本地网关，设置只用于本次测试的凭据，再执行两个客户端。两个程序分别运行 NDJSON 和 Content-Length，会话结束后检查退出码及额外输出。

```sh
dotnet build JsonRpc.Gateway.csproj -c Release -p:UseSharpLinkPackages=false
export SHARPLINK_SAMPLE_TOKEN="$(python3 -c 'import secrets; print(secrets.token_urlsafe(24))')"
python3 -B python/streams.py dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
node node/streams.mjs dotnet bin/Release/net10.0/JsonRpc.Gateway.dll
```

客户端先验证空批次、混合通知和同值异型 ID，然后请求 `sharplink.capabilities`。只有返回的扩展名包含 `streams/1` 时才启用。每个连接使用协商后的 `window`、`maxActiveStreams` 和 `maxItemBytes`。网关还按 `MaxBufferedStreamBytes` 限制该连接排队的二进制数据。

* `IMath.Double` 在上传结束前返回首项。输出无剩余额度时插入一次 Unary 调用，验证普通请求仍能返回。
* `IMath.Sum` 先完成命名输入 y，再上传 x。输入名区分大小写，声明顺序不影响槽位。
* `IMath.Reverse` 由网关发起 `PeerMath.Double`。监听端使用 `l:` 序号，拨号端使用 `d:` 序号。两个方向拥有独立的请求 ID。
* 对带输入的 OneWay，使用 `sharplink.stream.open`，其 `params` 为 `{"method":"契约.方法","params":{}}`，流描述仍放在请求根对象的 `_meta.streams`。最终 null 只代表网关接收完成。

`$/stream/complete` 仅关闭指定方向。每次调用只处理一次原请求 ID 的最终 result 或 error。处理器提前返回时，收到 `$/stream/stop` 的输入槽必须停止生产。取消整次调用可发送 `$/cancelRequest` 加原请求 ID，或发送 `$/stream/cancel` 加 call。断连后禁止自动重放。

通过 `RegisterService(registration, "json")` 挂载 Node 注册句柄时，先在 Node 声明 `Gateway("json")` 和身份策略。网关负责验证入口凭据，Node 再检查授权范围和准入。需要发现时，在 Node 端同时配置 `AllowDiscovery("json")`。代理和 Schema 挂载只向上游传播 `ForwardedMetadataKeys` 中列出的元数据，默认不传播。
