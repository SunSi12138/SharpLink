# 传输与部署

SharpLink 的协议、错误、心跳和生命周期位于 transport 之上。内置 transport 共享同一 `ITransportConnection` 契约，但地址、所有权和平台限制不同。

## TCP 与 TLS

仅本机开发：

```csharp
serverBuilder.UseTcp(19090);
clientBuilder.UseTcp("127.0.0.1", 19090);
```

跨主机部署应选择明确的监听地址、受信证书和应用认证器。使用默认强制 TLS 加密选项：

```csharp
var serverTlsOptions = new SslServerAuthenticationOptions
{
    ServerCertificate = serverCertificate
};
var clientTlsOptions = new SslClientAuthenticationOptions
{
    TargetHost = certificateHostname
};

serverBuilder
    .UseTcp(19090, serverTlsOptions, listenAddress)
    .UseAuthenticator(serverAuthenticator)
    .RequireAuthentication();
clientBuilder
    .UseTcp(serverIp, 19090, clientTlsOptions)
    .UseAuthenticator(clientAuthenticator);
```

`UseTcp(port)` 默认绑定 `IPAddress.Loopback`。显式指定地址（或使用 `ListenOn(IPAddress)`）与启用 TLS/应用认证是不同的决定。非 loopback 内置 TCP 的两个 Build 门禁相互独立：缺少强制 TLS 加密时才需要 `AllowUnencrypted()`；缺少必需应用认证时才需要 `AllowUnauthenticated()`。生产部署不要默认选择这些例外。

3.0 移除了 Server 两个旧的字符串地址重载：`UseTcp(port, stringIp, backlog)` 与
`UseTcp(port, tlsOptions, stringIp, backlog, tlsHandshakeTimeout)`。需显式解析字符串，
改用 `UseTcp(port, IPAddress.Parse(ip), backlog)` 或
`UseTcp(port, tlsOptions, IPAddress.Parse(ip), backlog, tlsHandshakeTimeout)`；
也可使用 `UseTcp(port).ListenOn(IPAddress.Parse(ip))`。建议持有 `IPAddress`
时直接传值，避免无意义的 `ToString()` / `Parse()` 往返。Client 端
`UseTcp(string ip, int port)` 及其 TLS 重载**保持不变**（当前要求 IP 字符串）。

TLS 先于 SharpLink 握手完成，拥有独立超时（默认 10 秒）。Client 默认使用 .NET 证书校验。直接 TCP TLS 的选项需要指定 `TargetHost`；多 endpoint TLS factory 保留显式 `TargetHost`，未指定时才取 endpoint `Authority`，TCP 再回退到地址 `Host`。

## Unix-domain socket

UDS 适合同机 Unix 进程。路径生命周期属于部署者；异常退出可能留下 socket 文件，重启脚本应只清理自己拥有且确认无监听者的路径。运行前检查 `Socket.OSSupportsUnixDomainSockets`。

## NamedPipe

NamedPipe 适合同机 IPC。Windows 地址包含 server name 和 pipe name；其他受支持平台使用 .NET NamedPipe 实现。逻辑 pipe name 禁止路径语法，避免把名称误当文件路径。

## AnonymousPipe

Server 通过 `IAnonymousPipeAllocator.AllocateAsync` 创建一次性 offer，再把两个句柄安全传给子进程。句柄是凭据：不要记录、复用或放入异常文本。子进程继承后，父进程调用 `CompleteHandleTransfer` 关闭本地 client-handle 副本；同进程客户端必须调用 `offer.CreateLocalClientTransportFactory()` 并将工厂传给 `UseTransport`，以共用安全句柄所有权；不要把两个句柄字符串交给同进程客户端，否则双方可能重复关闭同一个底层句柄。local factory 消费 offer 后，`CompleteHandleTransfer` / offer Dispose 不关闭连接句柄，连接释放负责清理。

AnonymousPipe 不支持自动重连或多 endpoint 池。每个新连接都需要新 offer。

## SharedMemory

SharedMemory 是显式选择的同用户、同机器传输，数据走两个有界 ring，控制通道负责握手和通知。它不是跨机器协议，也不是持久化队列。名称映射和控制端点必须由同一安全主体访问。

每方向容量必须是 64 KiB 到 256 MiB 的 2 次幂；默认按 Profile 为 LowLatency 1 MiB、Balanced 8 MiB、Throughput 32 MiB。无法直接写入 ring 的帧通过有界 spill/staging 路径处理，仍受 send queue 和 protocol frame 上限约束。

## 自定义 transport

稳定扩展面是 `IClientTransportFactory`、`IServerTransportListener` 和
`ITransportConnection`，不是直接构造 `RpcSession`。每次 Connect/Accept 返回一个独立拥有
的连接，并把所有权转移给 Client/Server；成功返回后，factory/listener 不得再释放该连接。
连接失败发生在返回前时，创建者负责逆序清理已物化的资源。

下面是最小的 stream-backed 连接形状。真实实现还应按项目策略保留并聚合多个 cleanup
异常，但无论某一步是否失败，都必须继续释放其余资源。

```csharp
sealed class CustomTransportConnection : ITransportConnection
{
    private readonly Stream _stream;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;

    public CustomTransportConnection(string id, Stream stream)
    {
        Id = id;
        _stream = stream;
        Input = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        Output = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public string Id { get; }
    public PipeReader Input { get; }
    public PipeWriter Output { get; }
    public EndPoint? LocalEndPoint => null;
    public EndPoint? RemoteEndPoint => null;

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await Output.CompleteAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await Input.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
```

Session 是 transport 的唯一直接 owner：`Fault`、shutdown 和 `DisposeAsync` 可以竞争，但
transport 的 `DisposeAsync` 只会启动一次，所有显式 Session disposal 等待者观察同一个
结果。EOF 或物理错误应由 transport 完成/fault Input/Output 暴露；不要再维护第二个
`isConnected` 回调。不要让多个 Client/Server 隐式共享一个可释放 factory/listener。

内置流式 transport（包括 TLS）和 AnonymousPipe 在发送泵已停止且所有输出操作实际结束后，
若该泵故障赢得 Session 的终止状态，清理会丢弃尚未成功完成的输出缓冲，不会通过 disposal
再次发送它们。写入失败前可能已有部分字节到达对端，因此调用结果仍可能未知；这不是自动重试。
正常 `DisposeAsync`、graceful drain 和自定义 transport 保留原有完成契约。先发生的 shutdown
或其他来源故障仍决定 Session 的终止原因。

内置 Windows 命名管道有一项针对会话发送泵的保护。泵已向底层提交写入后，如果
`Stream.WriteAsync` 抛出 `OperationCanceledException`，底层可能已经写出部分字节，且没有
报告实际写入量。即便实际写入量为零，释放时也不会再次提交该批次。若取消后写入仍未返回，
清理会先关闭原生管道以中断写入。无论这次写入成功、取消或因关闭而失败，清理都不会
向已关闭的管道重提数据。写入器会等发送泵停止使用缓冲后再归还数组，包括读侧先发生
故障时。未提前关闭管道时，提交前取消仍保留已 `Advance` 的尾部。直接使用写入器的
调用方仍可按原有规则处理取消。

## 可运行矩阵

`demo/TransportMatrix` 在一个进程内依次完成 TCP、NamedPipe、UDS（平台支持时）、SharedMemory 和 AnonymousPipe 请求。跨进程所有权见 `demo/SeparatedServer`/`SeparatedClient`；TLS、断连和平台异常场景由 IntegrationTests 覆盖。

## NativeAOT

发布前对实际应用入口执行 NativeAOT，而不只编译类库。契约、DTO、Adapter 与动态模块必须保持生成器可发现；NativeAOT 不支持运行时加载未知插件程序集，动态模块模式适用于 JIT 部署。
