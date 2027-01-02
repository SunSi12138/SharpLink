# 单进程混合长稳 · a9f54acd

[被测提交](https://github.com/SunSi12138/SharpLink/commit/a9f54acd2ccc95645cb071df55e2e296b08109fa) 在 Linux x86-64、SDK 11.0.101 下构建 Release net10.0，负载进程 316625 绑定 CPU 4。原始记录中 `run` 与 `attempt` 均为空。结果只适用于这个本机进程，不用于版本间性能对比或受保护分支的审批。

## 业务和清理

连续 60 轮业务共 3,600.5031703 秒，每轮 60.0000729 至 60.1158737 秒。另计开销 14.8389367 秒。报告计时 3,615.3421070 秒，不含节点启动、最终停机等时段。

回调、双工、退订和退订确认各 284,905 次。轮换、回调排空、短暂断开各 60 次，共 120 个会话结束、2,279,360 次租约观察。每轮检查两端会话结束、插件上下文回收、准入和租约归零。停机后双方均为 `Stopped`，错误、会话、租约、活跃调用、排队、身份分区与丢弃通知均为 0，无最后未释放对象。

| 采样时点 | 托管字节 | RSS 字节 | 句柄 | 线程 |
|---|---:|---:|---:|---:|
| 启动前 | 82,008 | 35,368,960 | 49 | 7 |
| 首轮空闲 | 288,264 | 78,884,864 | 88 | 12 |
| 60 轮空闲中位数 | 441,660 | 92,909,568 | 102 | 12 |
| 各列空闲峰值 | 479,200 | 98,459,648 | 104 | 12 |
| 第 60 轮空闲 | 479,200 | 91,578,368 | 102 | 12 |
| 停机后 | 426,424 | 94,011,392 | 101 | 12 |
| 停机后减首轮空闲 | +138,160 | +15,126,528 | +13 | 0 |

按连续十轮分段，`GC.GetTotalMemory(true)` 的中位数为 417,656、425,916、438,796、455,592、460,624、471,812 字节。停机后相对首轮空闲仍有托管与 RSS 增量。进程统计含运行时、缓存及业务对象，不能从总量推出各自的贡献。

## 句柄差额

外部观察器只记录本次子进程的描述符类别和计数，共 5,879 次采样。以首次观察到每行完整追加的时点为准，从追加前 125 ± 30 毫秒、末行追加后 300 ± 40 毫秒各取最近一条。要求扫描期间逐轮文件大小一致、停机报告尚未写入且未漏读。详见[逐轮摘录](fd-samples.json)，缺样保留 `null`。

第 9 轮缺样，第 18、24、38、40 轮外部计数和进程内计数不同。其余 55 轮相同。相对首轮，第二轮多出 12 个程序集文件描述符，第 31 轮和第 60 轮各多出 14 个。末行追加后观测到程序集文件仍多 14 个，套接字少 1 个，合计多 13 个，与停机后差值相符。相邻采样支持该解释，无法还原同步瞬间的每个句柄。本提交的默认套件另有 5 项失败，见[完整回归记录](../../PROGRESS.md#a9f54acd-的完整回归与回复生命周期)。

## 复核方法

在仓库根目录使用 [逐轮记录](checkpoints.jsonl) 和 [停机报告](final.json) 重新执行负载与逐轮校验。

```sh
python3 -B - <<'PY'
import json, runpy
from pathlib import Path
rules = runpy.run_path("eng/release_promotion.py")
p = Path("doc/rfc/5.0/measurements/a9f54acd-node")
report = json.loads((p / "final.json").read_text())
assert report["commit"] == "a9f54acd2ccc95645cb071df55e2e296b08109fa"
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
| `checkpoints.jsonl` | `0ef3d7362ac628cde3a62f5b73619320cfba086ce94e5f909b363571a18747f0` |
| `final.json` | `f074a4cb01f0ce6efc8f56a40b60b679eea7486aa5613d683418f68bfbe29d8a` |
| `fd-samples.json` | `d0c398d8f22fb3f60c0dfadbbddee875ac5b2cc3587bcf3dd5c8b47359a56f8e` |
| 完整句柄采样（本机归档内） | `6a9e1fb1a813e49f746e2f69bb0f80b873285a855477e3ee5032a95941a38629` |
| 本机归档 `SharpLink-local-node-1h-a9f54acd2c.tar.gz`，另含构建日志、执行日志和环境 | `100e9ca45e723ea8164f9efa6a192e9b1c81176c9e6cc0927046b080dfa53067` |
