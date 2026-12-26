# 大载荷基准

在仓库根目录用锁定的 SDK 和 .NET 10 JIT 运行。每次选择新文件名。
这是独立的性能观察工具，未接入分配预算或工作流。

~~~bash
project=eng/perf/payload/SharpLink.PayloadBenchmarks.csproj
dotnet build "$project" -c Release -f net10.0
dotnet run --project "$project" -c Release --no-build -- smoke artifacts/perf/payload-01.json
python3 eng/perf/payload/summarize.py artifacts/perf/payload-01.json

# 只跑选定前缀或完整 ID，多个选择取并集。省略筛选会运行全部 212 格。
dotnet run --project "$project" -c Release --no-build -- full artifacts/perf/payload-02.json \
  sharppack/encode/order-1024k sharppack/decode/order-1024k \
  rpc/tcp/off/bytes-8k rpc/tcp/zstd/bytes-8k rpc/tcp/zstd/random-8k \
  transport/sharedmemory transport/sharedmemory-64k transport/namedpipe
python3 eng/perf/payload/summarize.py artifacts/perf/payload-02.json > artifacts/perf/payload-02.csv
~~~

- `smoke` 每格预热 2 次，记录一个 4 次操作的窗口，仅核对路径和数据。
- `full` 每格 5 个连续窗口，每窗操作数为 8 MiB 除以逻辑大小后向下取整，
  限制在 128 到 4096。正式采样前预热操作数的 1/8，限制在 16 到 128。
  1 MiB 及复杂集合场景会反复分配大对象，建议分批、独占机器运行。
- 同进程、并发 1、固定顺序。每格使用独立连接或独立的编解码测量窗口。
  筛选按完整路径段匹配，未知项报错。初始化时所有载荷都要经过 SharpPack 往返检查。
  每次操作都核对完整结果。任何不匹配、连接失败或超时都令进程失败。
  仅在进程退出码为 0 且汇总脚本通过时采用报告。

## 场景与对照

共 25 种输入。`int` 回显 42。其余形如 `order-64k`，后缀为 8、64、256、1024 KiB。
`logicalBytes` 统一按单份输入计算，RPC 往返只计一次。

| 前缀 | 输入和计量单位 |
| --- | --- |
| list | List<int> 的元素数乘 4，值循环 0 到 63 |
| order | SharpPack 编码总字节数。每 KiB 8 个子对象，含中文、整数数组和可空折扣，另含标签字典和补齐大小的二进制附件 |
| ascii、unicode | UTF-8 字节数相同，分别重复 a 和 汉🙂!。内置 RPC 字符串采用 UTF-16，两者传输字节数会不同 |
| bytes | 重复 0 到 15，沿用 [8 KiB 请求样本](../../../test/SharpLink.Benchmarks/RpcAdmissionCompressionFeatureRunner.cs) |
| random | 用固定种子 7301 的 Random 填充，检验压缩尝试后回退 |

- `sharppack/{encode,decode}/输入` 共 50 格。调用 SharpPackRpcCodec 和独立上下文，
  编码复用已扩容的 ArrayBufferWriter，结果与初始化字节逐一比较。
  解码从单段只读序列还原并深度比较。报告 `sharpPackBytes` 记录编码长度。
- `rpc/{tcp,sharedmemory,namedpipe}/{off,zstd}/输入` 共 150 格。
  使用生成的 Unary 代理，连接和 PrepareAsync 在计时前完成，禁用每请求超时，
  每格外层限制 3 分钟。TCP 只用 loopback。order 走 SharpPack，其他输入保留
  SharpLink 的默认编码路径。int 是单参数回显，不能直接对照历史 Add 的预算。
  双端均协商 Zstd，关闭响应压缩。只切换请求策略，最小载荷 256 B，沿用默认节省阈值。
  每窗检查 `witness` 中真实的提供方计数。off 和 int 不尝试压缩。
  zstd 下其余输入逐次尝试，random 应回退，其余须由服务端逐次解压。
  client.inputBytes 和 server.decodedInputBytes 分别是压缩器和解压器的输入总量，不含协议头。
- `transport/{sharedmemory,sharedmemory-64k,namedpipe}/bytes-大小` 共 12 格。
  直接用 ITransportConnection 单向传输，从申请连续段、复制、刷新到读齐并确认刷新完成。
  接收方对未读齐的序列只推进 examined，读齐后逐段比较再消费。共享内存分别使用
  每方向 8 MiB 和 64 KiB 的环。超过小环的连续申请触发写端暂存，接收方须观察到分段读取。
  `witness.partialReads` 统计未完成的读取，无法据此推算实际拷贝次数或内核拷贝量。

## 解释报告

`samples` 保留按操作顺序记录的 `latencyTicks` 和整窗 `elapsedTicks`，均使用报告的
`frequency` 换算。P50、P99 用最近秩，单位微秒。单次延迟包括调用和等待，
不含事后结果比较。整窗吞吐和进程分配包含计时循环、比较及读缓冲释放。
`logicalMiBPerSecond` 以每秒操作数乘逻辑大小再除以 2²⁰ 计算，不能作为链路带宽。

`allocatedBefore/After` 用 GC.GetTotalAllocatedBytes(precise: true) 采集，包含双端、
探针和进程后台活动，覆盖调用方逻辑完成窗口。未单独验证排空或归因到客户端、服务端、
非托管内存。collections 按 0、1、2 代排列。环境含运行时、架构、GC 与程序集版本和 SHA-256。

汇总工具检查场景、预热与操作数、窗口、原始计数与派生值，复核各窗的压缩与分段读取见证。
用 `python3 -B eng/perf/payload/test_summarize.py` 可通过合成数据自检。汇总工具复用
[feature_latency.py](../../feature_latency.py) 重算分位数。CSV 每列取各窗口指标的中位数，
P99 列也按窗口取中位数。跨提交比较请保持硬件、SDK、运行时、筛选和环境一致，
用新进程重复并交换版本顺序。保留原始 JSON 和对应提交号。
