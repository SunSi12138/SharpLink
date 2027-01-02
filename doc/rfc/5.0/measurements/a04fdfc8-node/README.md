# 单进程混合长稳 · a04fdfc8

[被测提交](https://github.com/SunSi12138/SharpLink/commit/a04fdfc8800a83e9f34e4430ebe5eedb716314af) 在 Linux x86-64、.NET SDK 11.0.101、本机 Release net10.0 上运行。2027-01-02 07:17:54 UTC 启动负载，进程 256559 绑定 CPU 4。该测试检查生命周期，不用于比较各版本性能。原始记录中的 `run` 与 `attempt` 均为空，仅代表这次本地运行。后续候选及受保护分支的作业须分别验证。

## 结果

60 个完整业务窗口累计 3,600.3974674 秒。最短 60.0001534 秒，最长 60.0296530 秒。其他操作占 14.6945748 秒，合计 3,615.0920422 秒。每轮记录两端物理会话结束、插件可回收上下文失活、租约及双方准入归零。

- 回调、双工、退订与退订确认各 286,857 次。轮换、回调排空和短暂断开各 60 次。共 120 个会话结束、2,294,976 次租约观察。
- 终态两节点均为 `Stopped`。错误、在用会话、租约、排队、活跃调用、身份分区、丢弃通知均为 0。无最后未释放对象。

| 采样时点 | 托管字节 | RSS 字节 | 句柄 | 线程 |
|---|---:|---:|---:|---:|
| 启动前 | 82,032 | 35,393,536 | 49 | 7 |
| 首轮空闲 | 287,696 | 83,075,072 | 88 | 12 |
| 60 轮空闲中位数 | 442,256 | 101,586,944 | 102 | 12 |
| 各列空闲峰值 | 478,072 | 104,210,432 | 104 | 12 |
| 第 60 轮空闲 | 478,072 | 96,718,848 | 102 | 12 |
| 停机后 | 398,840 | 97,431,552 | 101 | 12 |
| 停机后减首轮空闲 | +111,144 | +14,356,480 | +13 | 0 |

托管读数取自 `GC.GetTotalMemory(true)`。按连续十轮分段，托管中位数依次为 413,036、422,240、440,904、447,884、458,364、465,216 字节，末轮仍为峰值。RSS 在第 32 轮见顶，句柄在第 40 轮首次达到 104。停机后这三项均低于各自峰值，仍高于首轮空闲。逻辑计数归零和 60 个插件上下文回收均有逐轮记录。仅凭进程计数无法区分运行时、缓存和产品对象的贡献，仍需在后续候选复核托管增长及句柄差额。

## 复核方法

在仓库根目录使用 [逐轮记录](checkpoints.jsonl) 和 [停机报告](final.json) 重新执行负载与逐轮校验。

```sh
python3 -B - <<'PY'
import json, runpy
from pathlib import Path
rules = runpy.run_path("eng/release_promotion.py")
p = Path("doc/rfc/5.0/measurements/a04fdfc8-node")
report = json.loads((p / "final.json").read_text())
assert report["commit"] == "a04fdfc8800a83e9f34e4430ebe5eedb716314af"
assert report["run"] is report["attempt"] is None
rules["validate_node_workload"](report)
rules["validate_checkpoints"](p, report)
PY
```

复跑时从干净的被测提交构建，使用新的空输出目录。

```sh
dotnet build eng/soak -c Release -m:1 --disable-build-servers
out=$(mktemp -d)
env -u GITHUB_RUN_ID -u GITHUB_RUN_ATTEMPT GITHUB_SHA="$(git rev-parse HEAD)" \
  taskset -c 4 dotnet eng/soak/bin/Release/net10.0/SharpLink.RcSoak.dll 3600 "$out"
```

| 工件 | SHA-256 |
|---|---|
| `checkpoints.jsonl` | `49593949089892126a9c59cfb31f8e6246717fed06cf49b6643cc0081de28643` |
| `final.json` | `cfe5c7800d25e58906f1230fdc95783828574f54d69515f047e292453a4fb036` |
| 本机存档 `SharpLink-local-node-1h-a04fdfc880.tar.gz`，另含构建日志、执行日志和环境 | `5eb71cda3f7da0b2f410c408d115aea4eb2e83ef5116cf7f494af56c31cbf293` |
