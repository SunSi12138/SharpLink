# Exp 2 实验报告：Peer RPC（对称会话）与双向互调防死锁验证

- **实验时间**：2026-12-28
- **运行环境**：`SunSiDesktop`（Windows 10.0.26200 x64，32 核，.NET `10.0.15` Release JIT）
- **原型源码**：`Exp2.PeerRpcProbe/Program.cs`
- **关联 RFC**：[RFC-002-peer-rpc.md](../RFC-002-peer-rpc.md)
- **结论**：**GO（全部通过，并实证捕获一条关键协议不变量，已补录进 RFC-002）**

---

## 1. 功能与边界用例结果（3/3 PASS）

| 用例 | 验证内容 | 结果 |
|---|---|---|
| **T1** | 对称双向 RPC（Dialer 奇数 ID / Listener 偶数 ID）+ 双向 OneWay + 反向 64 KiB 流 + 奇偶违规拦截 | **PASS**：Dialer 发奇数（21 条）、Listener 发偶数（22 条），双向 OneWay 20/20、Listener→Dialer 64 KiB 流完整通过；故意发错奇偶性（Dialer 发偶数 `id=42`）被立即检测拦截 |
| **T2** | 多 Peer 定向寻址隔离（10 个 Dialer 连入 1 个 Listener，并发各发 50 次反向 RPC） | **PASS**：**500/500** 反向调用精确命中目标 `PeerId`，**0 跨节点串流** |
| **T3** | 双端同时发起 `GoAway` 优雅排空（双方向各有 8 个 40ms 在途调用） | **PASS**：`GoAway` 后双方新请求立即以 `Draining` 拒绝，**16/16** 双向在途调用全部干净排空完成 |

---

## 2. 双向重入死锁混沌压测（核心）

压测约束：`AdmissionLimit = 4`、`SendQueueLimit = 64 KiB`、双端并发重入（A→B→A 深度 2，远超并发槽上限）+ 双端同时打满 64 KiB 大流 + 期间穿插心跳 `Ping`：

| 方案 | 表现 | 详情 |
|---|---|---|
| **Control（Naive：单 FIFO 发送队列 + Response 与 Admission 耦合）** | **复现死锁 / 超时（>1.2s）** | 双方入站槽位被等待反向回包的调用占满，回包又卡在队列/准入上，稳定死锁 |
| **RFC-002（Priority 通道 + Response 独立预留配额 + Admission 与 Response 解耦）** | **10/10 轮全部 PASS，0 死锁，0 租约泄漏** | 单轮中位耗时 `154.2 ms`（最大 `172.4 ms`）；满载大流冲击下心跳 `Ping` 最大延迟仅 **`19.62 ms`**（0 心跳饥饿） |

---

## 3. 实验捕获的关键协议不变量（重要发现）

首次运行 T1 反向 64 KiB 流时，因初版原型误将 `FrameStreamData` 放入 `PriorityBulk` 队列、而将 `FrameStreamComplete` 放入 `PriorityResponse` 高优队列，导致 **`FrameStreamComplete` 超车了同一条流尚未发出的 `FrameStreamData`（仅收到 6,144 / 65,536 B 即提前 EOF）**。

**修正与不变量沉淀（已更新至 RFC-002）**：
- **同流保序铁律**：`FrameStreamComplete` 必须与其所属流的 `FrameStreamData` 处于**同一优先级 FIFO 队列**（禁止跨队列超车）；
- 只有**跨请求/跨流**的 `FrameResponse`（Unary 回包）和连接级 `Control`（`Ping`/`Pong`/`Cancel`/`WindowUpdate`/`GoAway`）允许超车 `BulkStream`。

---

## 4. 单向模式零税回归证明（`Peer=off` vs `Peer=on`，跑单向 Unary）

| 指标 | `Peer=off`（单向） | `Peer=on`（对称开启） | 差异 |
|---|---:|---:|---:|
| GC 分配（`c=1`, 20k RPCs） | `0.016 B/RPC` | **`0.010 B/RPC`** | **`-0.006 B/RPC`（零税）** |
| 8-Arm `ABBAABBA`（`c=1`, 60k/arm） | QPS `16,032` / P50 `60.25 us` / P99 `106.10 us` | QPS **`16,734`** / P50 **`58.50 us`** / P99 **`102.80 us`** | QPS **`+4.38%`**（零回退） |
| 8-Arm `ABBAABBA`（`c=16`, 160k/arm） | QPS `44,000` / P50 `364.20 us` / P99 `622.70 us` | QPS **`44,645`** / P50 **`362.30 us`** / P99 **`610.85 us`** | QPS **`+1.47%`**（零回退） |

---

## 5. 审阅结论

- **决策：GO**。奇偶 `RequestId` 分域、定向 `IPeerSession` 隔离、同时双向 `GoAway`、优先级防死锁以及单向零税约束全部通过实证检验。
- 正式实现进入 SharpLink `RpcSession.SendPump` 时，必须把 **“`FrameStreamComplete` 与同流 `FrameStreamData` 共享 FIFO 车道”** 写入单元测试与门禁。
