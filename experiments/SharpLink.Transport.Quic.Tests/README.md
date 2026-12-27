# QUIC 与 TCP/TLS 1.3 的双向弱网对照

`run-netem.py` 仅用于独立、临时的 Ubuntu runner。它对同一构建的双进程 [SharpLink 实验探针](../SharpLink.Transport.Quic/README.md) 运行固定并发混合负载。正式统计按 Unary、双 Named 输入和 Duplex 分开，计量单位为微秒。

## 环境与运行

需要普通 runner 用户、非交互式 `sudo -n`、Python 3.10+ 标准库、`iproute2`、`ethtool`、`util-linux`（`setpriv`）、`coreutils`、启用 netns、veth 和 `sch_netem` 的 Linux 内核，以及 PATH 中的 `dotnet`、目标运行时和系统 `libmsquic`。使用支持网络命名空间的虚拟机。脚本拒绝以 root 运行，也不会尝试安装软件、提权修改系统策略或加载内核模块。

使用仓库指定的 SDK 构建探针。这里给出默认输出目录的例子，使用自定义构建布局时请把 `--dll` 指向实际产物。

```bash
project=experiments/SharpLink.Transport.Quic.Tests
dotnet build "$project/SharpLink.Transport.Quic.Tests.csproj" -c Release
dll="$project/bin/Release/net10.0/SharpLink.Transport.Quic.Tests.dll"
python3 "$project/run-netem.py" --dll "$dll" --mode smoke --output artifacts/quic-smoke-10
python3 "$project/run-netem.py" --dll "$dll" --mode p99 --output artifacts/quic-p99-10 \
    --rounds 3 --count 3000 --warmup 30 --sessions 3 --concurrency 16 \
    --delay-ms 20 --loss-pct 0.1 --timeout-seconds 180
```

对 `net11.0` 重复时请指定另一组新目录。输出路径必须尚不存在。每轮在全新网络中分别运行两种传输，奇数轮先 TCP、偶数轮先 QUIC。每次都从生成证书、启动新服务端开始，客户端完成后通过 stdin EOF 触发服务端排空。服务端启动限制 30 秒，排空限制 15 秒。客户端进程超时时间独立于 RPC 期限。

| 参数 | smoke 默认值 | p99 默认值 | 含义 |
|---|---:|---:|---|
| `--rounds` | 1 | 3 | 1–20 轮，每轮各一次 TCP 和 QUIC |
| `--count` | 24 | 3000 | 每传输每轮的测量 RPC 总数，须为 3 的倍数，正式模式至少 300，最多 1,000,000 |
| `--warmup` | 3 | 30 | 每次运行另有一次首调，之后串行预热 0–10,000 次 |
| `--sessions` | 3 | 3 | 1–64 个固定 SharpLink 会话，TCP 使用相同数量的 TLS 连接，QUIC 复用一个父连接 |
| `--concurrency` | 6 | 16 | 并发和测量总数均须至少等于会话数，并发上限 1024 |
| `--delay-ms` | 20 | 20 | 两端各自出口增加 1–250 毫秒固定延迟，默认额外 RTT 约 40 毫秒 |
| `--loss-pct` | 0.1 | 0.1 | 每方向独立随机丢包百分比，0.01–1 |
| `--timeout-seconds` | 180 | 180 | 每个客户端 10–1800 秒 |
| `--seed` | 7331 | 7331 | 取值 1–2147483598。轮次 r 的两个方向分别使用 seed + 2(r−1) 和 seed + 2(r−1) + 1，同轮两种传输复用方向种子。内核与 tc 必须支持设置并读回 netem seed |

## 网络边界与清理

- 每次只创建两个随机命名的网络命名空间。在服务端空间内创建一对 veth，另一端直接放入客户端空间。仅为各自的 `lo` 和 `rpc0` 配置状态，地址为 `192.0.2.1/30` 和 `192.0.2.2/30`，MTU 1500。没有主机侧网卡、默认路由、桥接、防火墙或 sysctl 修改。
- 仅在两个临时 veth 上关闭并逐项核验 TSO、GSO、GRO 和 `tx-udp-segmentation`，安装相同参数的出口 netem，队列上限 10,000 个包。每次保存运行前后双向 `tc -s` 队列统计和 `ip -j -s link` 的出口计数器，汇总中的 `linkTx` 单独列出每方向的字节、包、丢弃与错误增量。两方向都需要链路发送量大于零且没有设备丢弃或错误。正式模式两个方向都要有丢包计数增量。计数覆盖建连到排空，包含控制流量和队列丢弃。短 smoke 只要求双向确有流量且配置生效。
- 在进入命名空间后，`setpriv` 清空附加组、移除能力边界、启用 `no_new_privs`、恢复 runner 的 UID/GID，再以精简环境启动两个 .NET 进程。测试 CA 的公有证书仅写入单独的私有临时目录，私钥留在服务端进程中。请只归档 `--output` 指定的目录。
- 两组均在 TLS 1.3 上启用 SharpLink 应用认证。脚本为每轮的每对进程独立生成 32 字节随机凭据，经各自的匿名 stdin 管道发送。凭据与网络种子独立，不经过命令行、环境变量、文件或结果。客户端在每个会话握手中提交凭据，服务端启用 `RequireAuthentication` 并做固定时间比较。每个回复都核验认证身份，脚本要求结果中的 `authenticated` 为真。
- 中断、超时或错误时，先停止子进程，再逆序删除本次成功创建的命名空间。强制中止只向反复核对过命名空间归属的进程发送信号。清理错误导致整轮失败。SIGKILL 或机器断电不能靠进程内清理处理，因此限定一次性 runner。

## 结果与边界

- 可在仓库根目录执行 `python3 -B experiments/SharpLink.Transport.Quic.Tests/test_netem.py` 离线检查结果校验逻辑。
- `manifest.json`（schema 2）保留生效参数、传输顺序、系统与工具版本、脚本和程序集 SHA-256。丢包种子在运行前后均从队列读回核对。即使使用相同种子，TCP 和 QUIC 的分包也可能不同。
- `summary.json` 包含各次运行统计。仅 `status=passed` 且退出码为 0 时有效。任一 RPC 错误、超时、平台不支持、拓扑不符、实测未覆盖全部会话或环境配置失败都会中止，保留已写入的证据。失败轮次可查 `round-*/client.stderr`、`server.stderr` 和 stdout。
- 每个 `round-*` 子目录包含探针原始 JSON、按类型分开的操作序号与延迟、建连及首调时间、每个服务端会话成功数、网络配置与计数器、清理记录。逐项验证操作顺序和样本总数。QUIC 额外核对两端各一个父连接且流 ID 集合完全相同。
- 服务端在 `server.stdout` 最后一行独立记录首调（ID −1）、预热（从 −2 递减）和测量（从 0 递增）的完成记录。两种传输都在处理方法中登记 ID、方法、会话和实际消息条数。登记开销计入延迟，报告序列化在关停后执行。脚本逐项核验全部 ID、方法和流长度，并把测量阶段的每条记录与客户端 `serverSessionIds` 及会话合计交叉核对。
- `server` 汇总包括重复 ID、关停后新调用、关停开始与结束时在执行的调用、未正常完成的处理程序和运行时强制停止的调用数。这些计数中任一非零即判失败。旧版探针缺少服务端记录和 UDP 分段卸载核验，比较时需用新版重新采样两种传输。
- smoke 只用于流程验证，汇总只列中位数。正式模式每轮按类型从原始成功延迟取最近秩 P50/P95/P99，默认每项每轮 1000 条样本。`perRoundP99` 对比当轮 P99，`medianPairedP99Ratio` 是各轮 QUIC/TCP 比值的中位数。报告时同时列样本量、各轮结果和失败信息，小样本的尾延迟不稳定。
- 请求按固定并发闭环发出，不包含开放式到达率下的排队等待。统计覆盖应用序列化、服务端验证、调度和网络。未施加带宽上限，不能据此承诺其他网络的 P99 或 0-RTT 性能。
