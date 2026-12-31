# 传输与部署

SharpLink 的内置传输共用 `SharpLink.Abstractions.ITransportConnection`。5.0 Node 的连接两端都要使用 Protocol v4，握手不会回退到旧协议。传输只负责交付有序字节，帧解析、心跳和 RPC 生命周期由框架处理。

## 5.0 节点和 QUIC

普通 TCP 使用 `ListenTcp` 或 `DialTcp` 配置端点，见[快速开始](getting-started.md)。需要 QUIC 时安装 `SharpLink.Transport.Quic` 5.0.0，导入同名命名空间。平台须具备 MsQuic 与 TLS 1.3。用 `QuicNodeExtensions.IsSupported` 检查运行环境，系统不自动切换至明文连接。

每个 `OpenSessionAsync` 打开一个独立双向流。会话共享底层连接的 TLS 验证和拥塞控制，各自协商协议、凭据与路由。结束一个会话不应终止同连接的其他会话。底层连接中断会同时影响其全部会话。通过 `DialConnections`、`ListenConnections`、`SessionsPerConnection` 和 `PendingSessions` 限制连接、会话和排队量。调用方负责在节点关闭后释放证书。详见[双会话回环](../samples/Quic/README.md)。

在仓库中运行 `dotnet run --project test/SharpLink.QuicTests -c Release -f net10.0 -- --require-quic` 检查实际握手、多路复用、兄弟流隔离、双向调用、证书拒绝与关闭。加上该标志后，不支持 QUIC 的平台会返回失败。

## TCP 与 TLS

以下示例使用 `SharpLink.Server` 的 `SharpLinkServerBuilder` 和 `SharpLink.Client` 的 `SharpLinkClientBuilder`。在本机开发时可使用回环地址。

```csharp
serverBuilder.UseTcp(19090);
clientBuilder.UseTcp("127.0.0.1", 19090);
```

跨主机部署应选择明确的监听地址、受信证书和应用认证器。下面的 TLS 选项来自 `System.Net.Security`，`listenAddress` 为 `System.Net.IPAddress`，`serverIp` 为 IP 地址字符串。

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

`UseTcp(port)` 默认监听 `IPAddress.Loopback`。监听其他地址时，用 `UseTcp(port, address)` 直接绑定最终地址。应用也可以用 `new SocketServerTransportListener(new IPEndPoint(address, port))` 创建监听器，再将它交给 `UseTransport`。构建器会沿用已绑定的套接字。端口传 0 时，系统在绑定时分配端口。请在 `Build()` 前从 `serverBuilder.Transport!.LocalEndPoint` 读取实际端点。

客户端的 `UseTcp(string ip, int port)` 及其 TLS 重载接收 IP 地址字符串。需要按 DNS 名解析时，请使用 [`UseDnsEndpoints`](resilience.md#动态解析器与-dns)。

非回环地址上的内置 TCP 监听器在 `Build()` 时分别检查强制 TLS 加密和必需应用认证。缺少强制加密时需要显式调用 `AllowUnencrypted()`，缺少必需应用认证时需要显式调用 `AllowUnauthenticated()`。跨主机部署请优先采用上面的配置。启用 [Peer RPC](peer-rpc.md) 时正反两个方向共享同一条 TLS 连接，应用身份分别认证。另见[安全配置](security.md)。

TLS 先于 SharpLink 握手完成，拥有独立超时（默认 10 秒）。Client 默认使用 .NET 证书校验。直接 TCP TLS 的选项需要指定 `TargetHost`。多 endpoint TLS factory 保留显式 `TargetHost`，未指定时才取 endpoint `Authority`，TCP 再回退到地址 `Host`。

## Unix-domain socket

UDS 适合同机 Unix 进程。路径生命周期属于部署者。异常退出可能留下 socket 文件，重启脚本应只清理自己拥有且确认无监听者的路径。运行前检查 `Socket.OSSupportsUnixDomainSockets`。

## NamedPipe

NamedPipe 适合同机 IPC。Windows 地址包含 server name 和 pipe name。其他受支持平台使用 .NET NamedPipe 实现。逻辑 pipe name 禁止路径语法，避免把名称误当文件路径。

## AnonymousPipe

服务端通过 `SharpLink.Runtime` 中的 `IAnonymousPipeAllocator.AllocateAsync` 创建一次性 offer。句柄是凭据，请勿记录、复用或放入异常文本。

- 跨进程时，安全地把两个句柄传给子进程。子进程继承后，父进程调用 `CompleteHandleTransfer()` 关闭本地的客户端句柄副本。
- 同进程时，调用 `clientBuilder.UseTransport(offer.CreateLocalClientTransportFactory())`。工厂接管句柄后由连接清理，释放 offer 不会关闭这些句柄。传递两个句柄字符串可能导致双方重复关闭同一个底层句柄。

AnonymousPipe 不支持自动重连或多 endpoint 池。每个新连接都需要新 offer。

## SharedMemory

SharedMemory 是显式选择的同用户、同机器传输，数据走两个有界 ring，控制通道负责握手和通知。它不是跨机器协议，也不是持久化队列。名称映射和控制端点必须由同一安全主体访问。

每方向容量必须是 64 KiB 到 256 MiB 的 2 次幂。默认按 Profile 为 LowLatency 1 MiB、Balanced 8 MiB、Throughput 32 MiB。无法直接写入 ring 的帧通过有界 spill/staging 路径处理，仍受 send queue 和 protocol frame 上限约束。

## 自定义 transport

在 `SharpLink.Abstractions` 中实现 `IClientTransportFactory` 或 `IServerTransportListener`。每次 `ConnectAsync` 或 `AcceptAsync` 都要返回一个独立的 `ITransportConnection`。连接成功返回后，所有权转移给客户端或服务端，创建者不得再次释放它。返回前失败时，由创建者逆序清理已经取得的资源。使用双向调用时，请给每条活跃连接分配稳定且唯一的 `Id`，供监听端按会话精确寻址。

### 可选写入能力

实现普通 `Input` 和 `Output` 即可接入。需要优化批量写入的传输可选用同一命名空间下的两个接口。

- `IVectoredWriteTransport.WriteVectoredAsync` 按顺序接收多个帧缓冲，允许直接提交分段数据。
- `IMultiLaneTransport.WriteLaneAsync` 和 `WriteLaneVectoredAsync` 接收单帧或连续同优先级的帧。两种能力都提供时，发送端优先使用 `IMultiLaneTransport`。

发送端串行提交，接收端的单个 `Input` 必须按提交顺序交付，即使优先级发生变化也要保持顺序。若底层有多条独立流，必须先实现跨流保序才能声明该能力。同一 RPC 流的 `StreamData` 和 `StreamComplete` 都走 `BulkStream` 队列，结束帧不能越过数据帧。提交完成后不得保留借用的缓冲，写入失败或取消时不要自行重发整批数据。接口约定见[传输能力定义](../src/SharpLink.Abstractions/TransportCapabilities.cs)。

明文 TCP 按 16 KiB 块接收。建立连接和低频通信时，先等待套接字可读，再租用接收块。连续 32 次探测间隔均小于 100 毫秒时，后续读取跳过额外探测。下次请求读取空缓冲区时，如果间隔已达 100 毫秒，就恢复先等可读、再租用缓冲区的方式。

默认读取器共用的接收缓存最多保留 64 个空闲块，合计 1 MiB。缓存不足时从 `ArrayPool<byte>.Shared` 租用数组。首次交给读取器和跨读取器复用前均清零。缓存放不下的数组会清零并归还共享池。估算内存时，还需另计共享池的留存、正在读取或等待消费者调用 `AdvanceTo` 的块。100 毫秒是下次读取时判断的间隔。一次突发后，已经发起的直接读取仍可能持有 16 KiB 直至下一次数据、心跳、取消或关闭。

内置明文 TCP 传输不会为凑批延迟发送。单帧直接发送。一次刷新中有多个帧且总长度不超过 16 KiB 时，发送端会把它们合并成一次连续写入。空刷新标记不计入帧数。

当一批超过 16 帧、仅在加入末帧后才超过 16 KiB，且总长度不超过 32 KiB 时，发送端会合并末帧之前的数据，再与原始末帧一同按两段提交给套接字。该优化要求所有帧都使用数组缓冲，且缓冲长度与记录的帧长度一致。其他大批次按原始分段发送。若套接字只接受部分数据，发送端会继续提交剩余字节。自定义向量传输始终收到原始帧缓冲。

### 最小连接实现

下面是最小的 stream-backed 连接形状。真实实现还应按项目策略保留并聚合多个 cleanup
异常，但无论某一步是否失败，都必须继续释放其余资源。

```csharp
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;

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

会话直接持有传输连接。`Fault`、shutdown 和 `DisposeAsync` 可以竞争，但
transport 的 `DisposeAsync` 只会启动一次，所有显式 Session disposal 等待者观察同一个
结果。EOF 或物理错误应由 transport 完成/fault Input/Output 暴露。不要再维护第二个
`isConnected` 回调。不要让多个 Client/Server 隐式共享一个可释放 factory/listener。

内置流式 transport（包括 TLS）和 AnonymousPipe 在发送泵已停止且所有输出操作实际结束后，
若该泵故障赢得 Session 的终止状态，清理会丢弃尚未成功完成的输出缓冲，不会通过 disposal
再次发送它们。写入失败前可能已有部分字节到达对端，因此调用结果仍可能未知。这不是自动重试。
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

[TransportMatrix 示例](../demo/TransportMatrix/Program.cs) 在一个进程内依次完成 TCP、NamedPipe、UDS（平台支持时）、SharedMemory 和 AnonymousPipe 请求。跨进程所有权见 `demo/SeparatedServer`/`SeparatedClient`。TLS、断连和平台异常场景由 IntegrationTests 覆盖。

## NativeAOT

发布前对实际应用入口执行 NativeAOT，而不只编译类库。契约、DTO、Adapter 与动态模块必须保持生成器可发现。NativeAOT 不支持运行时加载未知插件程序集，动态模块模式适用于 JIT 部署。
