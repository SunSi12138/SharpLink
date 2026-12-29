# SharpLink.Transport.Quic 实验

这是独立、不可打包的 `net10.0` / `net11.0` 项目。库只引用 `SharpLink.Abstractions`，使用框架内置的 `System.Net.Quic`。实验没有加入主解决方案、核心包或发布门禁。

默认由一条 TLS 1.3 QUIC 连接承载多个客户端发起的双向流。每次 SharpLink `ConnectAsync` 工厂调用返回一条独立流上的 `ITransportConnection`，服务端经 `AcceptAsync` 交付对应会话。每个会话分别做 SharpLink 握手、应用认证（如启用）、绑定和流控。Unary、双 Named 输入、Duplex 仍使用原有协议帧和生成代理。默认模式下，会话内各 RPC 共享有序字节流，单个 RPC 和 Named 参数没有独立的 QUIC 流。同一物理连接内的 QUIC 流共享拥塞控制和连接级资源。

客户端必须提供证书主机名，默认使用系统信任链。传入 `privateRoot` 时只信任该私有根，关闭联网下载和撤销查询，适用于隔离测试。服务端证书需要私钥，证书对象由调用方在运行期间保持有效。默认两端只接受 `sharplink-v2-exp1` ALPN。下方[四流实验](#四流实验)使用独立的 ALPN。此实验验证服务端身份，未提供客户端证书认证。跨信任边界部署还需显式配置 SharpLink 应用认证和访问控制。自定义传输不会触发内置 TCP 的安全检查。

每个会话的写入器会按需保留最多 80 KiB 连续缓冲，足以容纳 64 KiB 载荷和常见帧头。更大的批次在写入期间持有缓冲，提交结束后只通过本会话的弱引用尝试复用。GC 回收后，再次发送大批次需要重新分配。此上限只针对空闲写入器的强引用，传输层、活动帧和排队字节需另外计入。

## 接入

```csharp
var listener = await QuicServerTransportListener.ListenAsync(endpoint, serverCertificate);
await using var server = SharpLinkServerBuilder.Create().UseTransport(listener).Build();
await server.StartAsync();

var factory = new QuicClientTransportFactory(endpoint, "rpc.example.org");
await using var client = SharpLinkClientBuilder.Create()
    .UseTransport(factory)
    .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = 3)
    .UseRequestTimeout(TimeSpan.FromSeconds(15))
    .Build();
var proxy = client.CreateProxy<IMyService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
await client.ConnectAsync();
await proxy.PrepareAsync(TimeSpan.FromSeconds(15));
```

可通过构造参数 `physicalConnections: 3` 为上述三个会话分别建立物理连接，隔离拥塞控制和故障范围。取值为 1–16，默认 1。工厂按需拨号，用已附着会话数与排队拨号数之和选择负载最低的槽。若会话数多于槽数，仍会复用物理连接。此选择只发生在建立会话时。更多物理连接会占用额外的 TLS、拥塞控制和监听资源，需按实际流量评估。

- 每个槽独立处理拨号。打开流时发现父连接故障，仅将该槽退役，本次错误返回给调用方。后续拨号可以补建连接。已交付流仍各自持有旧连接的引用。`ConnectionsOpened` 为累计成功建连次数，发生替补后可以超过槽数。
- 服务端用 `QuicServerTransportListener.ListenAsync(endpoint, serverCertificate, maxPhysicalConnections: 32)` 设置所有客户端共享的并发物理连接上限。取值为 1–256，默认 16。监听器按接入的物理连接启动接收任务，另设同等容量的监听积压队列。到达上限时，新连接即使已完成 TLS 握手也要等物理连接腾出名额才能交付会话。关闭单条流时，客户端工厂可能仍持有物理连接。请按所有客户端的连接池总规模和重连需求预留容量。`ConnectionsAccepted` 是累计接入次数。
- 每个物理连接最多承载 64 条并行双向流，禁止单向流。整个监听器的待交付队列容量为 64 个会话。TLS 握手先于 SharpLink 连接准入，握手和客户端开流各自受时间限制。客户端单次工厂调用的 10 秒预算包括排队、建连和开流。连接空闲超时为 2 分钟。
- 开流后由 SharpLink 客户端写入握手请求，对端收到数据才看见新流。单流中止不关闭其他会话。关闭物理连接会中断其全部流。停止 factory/listener 后，已交付会话仍持有父连接，最后一个所有者释放才关闭它。
- `Output.FlushAsync` 是本地提交边界，清理不重发未确认字节。写入失败时远端结果可能未知。取消正在进行的底层读写可以终止该流。
- [.NET 10](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Quic/ref/System.Net.Quic.cs) 与 [.NET 11](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Net.Quic/ref/System.Net.Quic.cs) 的公开 API 均未提供 0-RTT 应用数据接口。实验只做标准 TLS 握手和已建立连接上的开流。详见 [Microsoft QUIC 概述](https://learn.microsoft.com/dotnet/fundamentals/networking/quic/quic-overview) 和 [配置](https://learn.microsoft.com/dotnet/fundamentals/networking/quic/quic-options)。

## 运行验证

可在 GitHub Actions 的 Performance Matrix Smoke 手动选择 `quic-loopback`，重复次数为 1，留空 `source_sha`。Windows 和 Linux 分别运行 .NET 10 与 11 的回环验证。Windows 上的测试证书使用由系统管理生命周期的临时私钥容器。自签测试根仅用于本次客户端的自定义信任链，无需导入系统信任存储。

需要仓库锁定的 .NET 11 SDK、对应目标运行时、支持 TLS 1.3 的平台和 MsQuic。Linux 需要可加载的 `libmsquic`，双进程场景还需放行对应 UDP 或 TCP 端口。QUIC 不可用时探针打印 `UNSUPPORTED` 并返回 77，不会改跑 TCP。以下命令从仓库根目录运行，使用默认输出目录。

```bash
project=experiments/SharpLink.Transport.Quic.Tests
dotnet build "$project/SharpLink.Transport.Quic.Tests.csproj" -c Release
probe10=$project/bin/Release/net10.0/SharpLink.Transport.Quic.Tests.dll
probe11=$project/bin/Release/net11.0/SharpLink.Transport.Quic.Tests.dll
dotnet "$probe10" smoke
dotnet "$probe11" smoke
```

`smoke` 用真实 UDP loopback 和内存中临时 CA 签发的 localhost 证书，检查握手、单次 accept 取消、同连接两流同时存在、单流挂起和重置、关闭接入方后已交付流继续读写、最后一个会话释放后对端收到父连接关闭、父连接中止传播、错误根证书和错误主机名。ALPN 先以正确协议握手，再只改变协议名，要求明确的协商失败或 TLS `no_application_protocol` 警报。容量检查用两个客户端分别占满默认 16 个和自定义 18 个物理连接名额，验证双向收发、超额等待、单个名额回收和并发关闭。另用两条物理连接填满 64 个待交付名额，等第 65 条流阻塞后关闭监听器，检查未交付流全部释放、已交付流仍可双向收发。随后分别在共享和独占 QUIC 连接下建立三个会话，以 6 个并发调用方执行 24 次混合 RPC，要求三个会话都实际完成业务请求。成功时输出 `QUIC_SMOKE_PASS`。

## 四流实验

`quic-lanes` 用 `IMultiLaneTransport` 将**同一会话**内的四个优先级分别映射到独立 QUIC 双向流。每个会话独占一条物理连接。两端须显式选择 `sharplink-lanes-exp1`，协商不匹配时建连失败。无需修改业务契约或 SharpLink 帧格式。可把上方接入示例中的监听器与工厂替换为以下两行。

```csharp
var listener = await QuicServerTransportListener.ListenLanesAsync(endpoint, serverCertificate);
var factory = QuicClientTransportFactory.CreateLanes(endpoint, "rpc.example.org", dialSlots: 3);
```

| 优先级 | 客户端发起的双向流 ID | 典型提交 |
|---|---:|---|
| `Control` | 0 | 握手、窗口更新、有序取消 |
| `UnaryResponse` | 4 | Unary 响应 |
| `Request` | 8 | 请求、普通 `Output` 管道提交 |
| `BulkStream` | 12 | 同一流的 `StreamData` 与 `StreamComplete`，保持 FIFO |

- 服务端每条连接允许四条双向流，不接受单向流。每条流由客户端先发一个字节的优先级序号（0–3），服务端逐一核对流 ID 与序号，收齐后才交付会话。客户端单次拨号（含排队、握手和开流）与服务端 TLS 完成后的四流组装各有 10 秒预算。监听器保留默认 16 条物理连接和 64 个待交付会话的上限。客户端 `dialSlots`（1–16，默认 1）只限制并行拨号，存活会话数由 SharpLink 连接池限制。
- 每方向从 1 起按提交顺序独立编号。一次单帧或同优先级连续向量批次共用 12 字节头，依次为大端有符号 64 位顺序号、大端有符号 32 位总字节数（1–134217728）。向量按原顺序逐段写出，等待最后一段写完才归还内存。单批写入限时 10 秒。提交由发送泵串行驱动，直接使用管道时应先完成刷新再切换写入接口。
- 接收端每条流最多预读一个头，只按期望编号从对应流向单一 `Input` 分段读载荷。没有按声明长度分配的重排队列。管道消费速度会反向限制流量，底层 QUIC 窗口和解析中的帧仍占用资源。乱序到达的取消、窗口更新与流数据必须等待早先的请求。**跨流仍有队头阻塞**，四条流也共享拥塞控制和连接级流量窗口。本实验不保证优先级抢占或延迟收益。
- 空闲流可以等待首字节。部分头、已知缺失的下一序号和每次载荷读取分别有 10 秒进展超时，连接保留 2 分钟空闲超时。重复或过期序号、非法长度、意外 FIN、重置、超时和底层读写取消均使整个会话终止。未确认的提交不会重放。停止工厂或监听器不会收回已交付的会话。
- `lanes-smoke` 独立运行真实 QUIC 回环，检查 ALPN 隔离、错误流标记、跨流乱序、向量提交、重复或过期序号、非法长度、截断、重置、缺序超时、取消挂起的读取或受流控阻塞的写入、1 MiB 分段读取和并发释放。随后分别在 `quic-split` 与 `quic-lanes` 上运行三会话、六并发、24 次混合 RPC，使用应用认证和服务端独立记录校验。成功输出 `QUIC_LANES_SMOKE_PASS`，缺序用例会实际等待 10 秒。原 `smoke` 和历史结果仅覆盖原有模式。弱网脚本和 GitHub 手动工作流可显式选择[四流对照](../SharpLink.Transport.Quic.Tests/README.md#同一会话的优先级四流对照)。

```bash
dotnet "$probe10" lanes-smoke
dotnet "$probe11" lanes-smoke
```

## 双进程和跨版本

下方独立命令用于回环互操作。使用非回环地址时，请通过[弱网对照脚本](../SharpLink.Transport.Quic.Tests/README.md)启动两端。两种传输都需要脚本通过独立 stdin 管道提供一次性应用凭据，缺失凭据会阻止启动。单进程 `smoke` 也启用应用认证，先验证错误凭据被明确拒绝，再验证正常 RPC。

```text
server <quic|quic-split|quic-lanes|tcp> <bind-ip> <port> <ca.cer> [count]
client <quic|quic-split|quic-lanes|tcp> <server-ip> <port> <ca.cer> <sessions> <concurrency> <count> <unary|named|duplex|mixed> [warmup]
```

可选的服务端 `count` 与客户端测量数一致时，探针在最后一次计量操作结束时采集服务端进程 CPU。`quic-split` 与 `quic-lanes` 均为每会话一条物理连接，探针使用默认监听容量和单个客户端连接池，最多 16 个会话。

服务端每次签发新证书，只把公有根证书写入指定的新文件。请使用可信私有目录及可信传递方式，避免根证书被替换。输出 `READY <port>` 后可连接，端口 0 自动选择。保持标准输入开启，收到换行或 EOF 后排空退出。可在 Bash 中用下列方式运行一次 10 客户端到 11 服务端的测试。

```bash
run_dir=$(mktemp -d)
coproc SERVER { dotnet "$probe11" server quic 127.0.0.1 0 "$run_dir/ca.cer"; }
server_pid=$SERVER_PID
read -r status port <&"${SERVER[0]}"
test "$status" = READY && dotnet "$probe10" client quic 127.0.0.1 "$port" "$run_dir/ca.cer" 3 6 120 mixed 12
client_status=$?
printf '\n' >&"${SERVER[1]}"
wait "$server_pid" && test "$client_status" -eq 0
```

要在相同物理连接数下比较单流与四流，可按以下 Bash 命令运行。每组都使用新进程和临时证书，回环 CLI 仅验证服务端证书，应用认证由上方独立烟测覆盖。保留每轮 JSON 与两端退出状态。重复时交换顺序并保持运行时与工作量一致。

```bash
(
  set -e
  for mode in quic-split quic-lanes; do
    run_dir=$(mktemp -d)
    coproc SERVER { dotnet "$probe11" server "$mode" 127.0.0.1 0 "$run_dir/ca.cer"; }
    server_pid=$SERVER_PID
    read -r status port <&"${SERVER[0]}"
    test "$status" = READY
    client_status=0
    dotnet "$probe10" client "$mode" 127.0.0.1 "$port" "$run_dir/ca.cer" 3 6 120 mixed 12 || client_status=$?
    printf '\n' >&"${SERVER[1]}"
    wait "$server_pid"
    test "$client_status" -eq 0
  done
)
```

两组都应得到 `errors=0`、`topologyValid=true`、`physicalConnections=3`。单流和四流的 `streamsOpened` 应分别为 3 和 12。四流的会话 ID 以首条流 `/0` 为标识，`laneBatches` 按会话记录客户端从建连到停止的各优先级收发批次数（数组顺序见上表），包含握手、首调和预热。混合测量至少三次时检查四个优先级均有实际流量。四流不支持单流专用的 `SHARPLINK_QUIC_IO` 或 `SHARPLINK_QUIC_MAPPING` 对照。

分别交换两端运行时，覆盖 10→10、10→11、11→10 和 11→11。两端传输参数同时改为 `tcp` 即使用 TLS 1.3 TCP 对照。两项使用同样的证书校验策略、会话池大小和业务契约。进程退出码非零时整轮无效。

- `sessions` 固定 1–64，`concurrency` 与 `count` 都必须至少为会话数，上限分别为 1024、1,000,000。`warmup` 为 0–1,000,000（默认 12）。代理启用 `BalancePreparedEndpoints`，在显式准备好的会话中优先选择低负载会话。串行调用不保证轮转。先单独执行一次 Unary，再串行预热，最后按固定并发闭环发出 `count` 次 RPC。`mixed` 按 Unary、Named、Duplex 循环。Named 校验两路输入，Duplex 逐条回显。每方向 8 条 4096 字节业务消息，校验操作 ID、方向、顺序、数量与完整内容。回复另含实际处理方法和服务端注入的会话标识，Duplex 的所有回包必须来自同一会话。
- `sessionIds` 记录客户端建连，`serverSessionIds` 按操作序号记录回复中的会话，`callsPerServerSession` 按实际回复中的 `SharpLinkCallContextValue.SessionId` 统计测量窗口内验证成功的 RPC，排除首调和预热。未命中所有会话即视为拓扑验证失败。启用认证的弱网对照还由服务端独立登记并在关停后核验业务完成记录。共享 QUIC 要求两端各自只有一个父连接 ID 且双方流 ID 集合完全相等。独占 QUIC 逐会话校验不同父连接及首个双向流。
- 最后一行 JSON 保存 `connectUs`（整个池就绪）、`prepareUs`、`firstCallUs`、`physicalConnections`、`sessionIds`、`topologyValid`、`errors` 和成功吞吐 `throughput`（RPC/s）。`operations` 和 `latencyUs` 按操作序号对齐，失败样本为 null，P50/P95/P99 按成功样本的最近秩计算。混合负载应再按操作类型拆分，另报错误数。任一错误、池连接不足或新增拨号都会使该轮返回失败。
- 探针不改变网络配置。弱网对照需另行控制和记录双向延迟、抖动、丢包与带宽，保持相同会话数、并发和工作量，交换测试顺序、重复采样。闭环结果不包含固定到达率下的排队等待。没有预设 QUIC 的 P99 优势。
