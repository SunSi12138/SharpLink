# SendPump 普通帧合并与 TCP 读取

在 GitHub Linux 作业中完整检出两个可信提交，用仓库的 `./.github/actions/setup-dotnet` 安装 SDK 和 .NET 10 运行时。从仓库根目录执行，每次提供新的输出目录。

```bash
# 快速 A/A 自检
bash eng/perf/pump-batching/run.sh artifacts/perf/batch-aa HEAD HEAD 1024

# 基线与原型，两个版本使用同一探针入口
bash eng/perf/pump-batching/run.sh artifacts/perf/batch-ab HEAD~1 HEAD

# 可选，另跑一份进程级 Linux 套接字调用摘要。需要已安装的 strace。
TRACE_SOCKET=1 bash eng/perf/pump-batching/run.sh artifacts/perf/batch-trace HEAD~1 HEAD 4096
```

脚本用 Git 快照构建两个 Release net10.0 版本，固定关闭分层编译。每格依次启动 AB、BA 两对进程，每进程一次预热和一次正式测量。检查 `manifest.txt` 结尾为 `complete`，保存整个输出目录。比较相同用例的 `steady` 和不同顺序的波动。共享 CI 用于验证行为，性能结论需要空闲主机上的多轮 A/A、A/B 和单独的端到端延迟数据。

- 单会话、单生产者，发送端使用真实 RpcSession 和 TCP 回环，直接设置已协商状态。两端均按 SharpLink 默认配置禁用 Nagle 算法，报告中的 `senderNoDelay` 和 `receiverNoDelay` 应均为 true。每连发 burst 个普通 Response 帧后等待一次空刷新标记。burst 是上限，队列排空、阈值和 LowLatency 均可提前刷新。每个读窗口按帧头核对类型、长度与连续编号，保留未读全的后缀。省略业务处理与返回路径。
- `batches` 是唯一发送泵通过 `sharplink.transport.bytes.sent` 上报的非空批次数，`singles` 为单帧批次数。空标记单独刷新时不计入。每窗检查总字节、批次数范围、LowLatency 逐帧写和队列归零。监听器也有成本。
- `reads` 是对端完成的 PipeReader 读取数，`partialReads` 表示解析后仍留有半帧的读取数。`framesPerBatch` 与 `framesPerRead` 可独立变化。两者都不能直接换算 TCP 分段或系统调用次数。
- `cpuUsPerFrame` 含同进程收发、校验、标记和调度成本。`TRACE_SOCKET=1` 单独记录进程全生命周期内所列 Linux 调用，含预热、失败和重试，未覆盖其他读写路径。跟踪会扰动调度，跟踪时的速度和 CPU 不用于性能对比。
