# SharpLink 5.0 验收进度

[Issue #1502](https://github.com/SunSi12138/SharpLink/issues/1502) · [草稿 PR #1503](https://github.com/SunSi12138/SharpLink/pull/1503) · [全部设计](README.md)

起点为 `e42a88f3`。下表记录逐项静态核查的结果和仍需提交的证据。修复或单项测试成功均不代表整份 RFC 通过。未完成独立复审和完整矩阵前保持草稿，不合并、不发布。

## 工作记录

- `e42a88f3` 的四个失败作业中，sessions 和 regression (current) 的 .NET 10 离线子进程未携带 Logging.Abstractions 解析出的 DiagnosticSource 11。package-smoke 和 trial 发现两个 TFM 的 MountSchemasAsync 首参已换为 PeerSession。
- `22478dcd` 补齐离线子进程的 DLL 清单，审阅网关签名并同步 5.0 API 基线和迁移记录。原公开 API 逐字比较保留。
- 独立高推理初审覆盖 501–530，结论为阻断。下表列出实现路径和待验证情形。初审对象为起点代码，最终候选须另行审查。
- 性能只接受 `v3.3.0`（`a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`）与候选在同一台机器、同一运行时和负载下的各自同版双端结果。未运行、跳过、不支持和失败分别记录。无对照场景只列绝对值。

## 逐项跟踪

| RFC | 核查入口 | 仍需验证或补齐 |
|---|---|---|
| 501 | SharpLinkNode | 必需绑定在会话发布和复用时有效，启动各阶段并发停止 |
| 502 | SharpLinkRuntimeContext、NodeV5ModulesTests | 两节点三会话共用 1 MiB 和零留存，超时后的缓冲归还 |
| 503 | NodeRegistry、RpcService | 隐式导入动态组的局部替换，整组写竞争及 AOT 静态路径 |
| 504 | NodeModules | 并发导入共享、依赖修订和最终卸载 |
| 505 | NodeRolloutHealth、PeerCoordination | 同会话定向代次、稳定键和断连后协调结果 |
| 506 | PeerSession、PeerProxy | 排空期间已提交上传，纯出站分配及回调 |
| 507 | ProtocolV4、NodeV5WireTests | 撤回与握手交错，双向关闭边界和独立载荷解码 |
| 508 | PeerPreparation、PeerProxy | 足额准备与慢端点隔离，并发准备和投递集合 |
| 509 | NodeInterceptors、PeerProxy | 拦截器等待覆盖在逻辑期限内，重试目标与代次 |
| 510 | PeerCall | 单槽取消时的在途信用，单向上传结束与取消竞态 |
| 511 | PeerWriter、NodeV5PressureTests | 不可写传输期限、混合帧长度下的调度与字节总账 |
| 512 | Changes、RpcService | 并发修订、结构化失败和超宽限排空 |
| 513 | NodeAdmission、PeerSession | 身份过期释放会话名额，方法级可见性 |
| 514 | NodeAdmission、PeerCall | 多入口配额、缓冲峰值与准入拒绝原因 |
| 515 | NodeTargets | 部分授权、目标撤回后未提交请求、重连与解析器乱序 |
| 516 | NodeHosting | 宿主停止期限、DI 所有权和作用域释放 |
| 517 | GeneratedContractVersion、RpcGeneratedAbi7ProjectionTests | ABI 7 生成物和包外四种方法投影逐项对照 |
| 518 | WireShape、DynamicClientEmitV5Codecs | 静态、解释、Emit 跨进程字节与可移植类型 |
| 519 | PeerSchema、DynamicClient.AotSmoke | 方法投影、目录修订和独立进程无契约 DLL 的动态 AOT |
| 520 | CompositeCodecs | 两个 TFM 的静态互读、冷暖分配与卸载 |
| 521 | DynamicClientEmitV5Streams | Node 各流形态故障重放、回收和尾延迟 |
| 522 | JsonRpcBridgeDispatcher | 协商和授权后的可见方法表，挂载会话撤回 |
| 523 | JsonRpcGatewayTests.V5 | 信用耗尽、反向流和 Python、Node.js 的双工轨迹 |
| 524 | TransportCases | 各载体跨进程、取消与部分写入 |
| 525 | SharpLink.QuicTests | Windows/Linux × .NET 10/11 活连接与包消费，TCP/TLS 和两种父连接的弱网对照 |
| 526 | NodeTelemetry | 物理提交分类、高基数输入和三种观测开销 |
| 527 | package_inventory、verify-v5-consumers | 包身份、独立消费者、三种拓扑裁剪与 AOT、包名可用性 |
| 528 | SharpLinkCliRoundTripTests、SchemaModes | 离线生成、安装的 CLI、跨进程静态调用与中断终态 |
| 529 | PeerCompression | 解压字节在消费前持有，取消和提供者故障回收 |
| 530 | perf/v5、soak、release_promotion | 至少五轮交错实测和原始样本、连续 86400 秒长稳、逐格验证和无发布副作用演练 |

PR 的短探针只能发现启动与回收故障。正式证据需绑定同一候选 SHA 和工作流尝试，连续长稳不得由多次短运行拼接。受保护的 main 专用运行器以及发布环境的审批不在此次草稿的操作范围内。
