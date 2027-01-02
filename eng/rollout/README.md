# 5.0 独立端点与整组回退演练

在仓库根目录运行。需要仓库指定的 SDK、.NET 10 和 11 运行时、同批 5.0 候选包及已缓存的第三方依赖。输出目录须为空或尚未创建。

```sh
python3 -B eng/rollout/run.py artifacts/nuget --output artifacts/rollout
```

默认按当前 HEAD 和 `eng/release-versions.json` 的 release 核对 Core、Runtime、Sdk、Abstractions。可用 `--commit` 指定打包提交的完整 SHA，`--version` 指定 5.0 包版本。第三方源默认取 `NUGET_PACKAGES` 或 `~/.nuget/packages`，可用 `--dependencies` 指向本地 NuGet 目录。还原使用独立空缓存和本地源。默认逐一运行两个框架，`--framework net10.0` 或 `--framework net11.0` 可单独排查。

1. 分开重建 A、B 的契约、插件和应用。核对包内程序集与部署文件，连同各自配置归档。
2. 每组独立启动服务端与客户端进程，使用两个回环 TCP 端口。业务请求从 A 切到 B 后排空并退出 A。删除 A 部署目录，从归档逐文件恢复并核对摘要。重启 A 双端并建立新会话，切回 A 后排空 B。
3. 对 B 和恢复后的 A 分别断开 east。此时对 east 的双向请求须失败，west 仍可双向调用。重连后 east 须更换会话，west 须保持原会话，旧固定代理须拒绝调用。两租户主体和权限相同，握手仅用合成标签。

每个框架输出 `A.zip`、`B.zip` 和 `receipt.json`。成功时依序记录 3 次切换、24 次成功调用、8 次预期拒绝和 6 个进程正常退出。收据按调用号逐条核对接收端记录的组、主体、租户与物理会话。漏投、误投、重复执行或清理失败都会中止演练。停机先确认节点已进入 Stopped，记录此时还在收尾的会话数 draining。等待 DisposeAsync 完成后，直接检查每个已观察的会话已关闭，核对准入、排队、身份分区、丢弃数与活动会话均为零。脚本不发布包，不使用生产凭据。结果独立于性能和一小时长稳验证。

PR 的 packages 作业从同一批已核验的库包运行此演练，并将两组部署和回执保存为 v5-endpoint-rollout。回执包含候选提交、包摘要、脚本和部署源码摘要，以及工作流运行和尝试号。本地运行时这两个工作流字段为空。
