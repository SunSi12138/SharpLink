# SharpLink 文档

**5.0 候选版尚未发布。** 应用引用 `SharpLink.Core`，纯契约项目引用 `SharpLink.Sdk`。使用同一批次的本地候选包，或直接运行仓库中的源码示例。升级时请按[迁移指南](migration.md)重新生成契约、重建应用与插件，将 5.0 和 4.x 部署到独立端点。

## 学习路径

1. [快速开始](getting-started.md)在一个项目里使用 `SharpLinkNode` 调用加法服务，预期输出 `42`。要拆分契约、服务端与客户端，请按 [README](../README.md) 运行 Quick Start。
2. [Hosting 与服务生命周期](hosting-and-services.md)介绍如何启动节点、发布服务、持有注册句柄和停止节点。
3. [公开 RPC 语义](public-rpc-semantics.md)说明怎样选择会话或逻辑目标、准备代理和处理重试。[调用、流式与取消](calls-and-streaming.md)说明截止时间、OneWay 与流的结束条件。
4. [Protocol v4](protocol-v4.md)记录 5.0 原生会话的握手、方向、绑定和帧格式。[传输与部署](transports.md)开头的「5.0 节点和 QUIC」介绍 TCP 和 QUIC 入口。

## 特性与可运行证据

| 目标 | 5.0 文档或 API | 示例或集成测试 |
| --- | --- | --- |
| 分离部署并完成首次调用 | [包与消费者边界](nuget-package-boundaries.md) | [契约](../samples/QuickStart.Contracts/GreetingContracts.cs)、[服务端](../samples/QuickStart.Server/Program.cs)、[客户端](../samples/QuickStart.Client/Program.cs) |
| 在同一会话上回调、上传多个输入流、双工通信 | [调用与流](calls-and-streaming.md) | [双向调用与换代](../test/SharpLink.IntegrationTests/NodeV5Tests.cs) |
| 在 Generic Host 中管理节点和依赖作用域 | [Hosting](hosting-and-services.md) | [命名节点与作用域](../test/SharpLink.IntegrationTests/NodeV5HostingTests.cs) |
| 设置连接池就绪条件并更新端点 | [NodeTargetOptions 与 RpcTarget](../src/SharpLink.Server/Node/NodeTargets.cs) | [等待就绪](../test/SharpLink.IntegrationTests/NodeV5TargetWaitTests.cs)、[变更回执](../test/SharpLink.IntegrationTests/NodeV5TargetChangeTests.cs) |
| 在现有会话上协调服务换代 | [Protocol v4](protocol-v4.md) | [双方确认、切换与旧流排空](../test/SharpLink.IntegrationTests/NodeV5CoordinationTests.cs) |
| 在一个 QUIC 连接上建立多个会话 | [传输与部署](transports.md) | [QUIC 回环](../samples/Quic/README.md) |
| 从 Python 或 Node.js 发起调用 | [JSON-RPC 网关](json-rpc.md) | [报价服务与脚本](../samples/JsonRpc.Gateway/README.md) |

没有预编译契约时，可用 [CLI](cli.md) 检查服务并拉取接口，或从 .NET 使用 [Schema 和动态客户端](schema-dynamic-client.md) 直接调用。在支持动态代码的 JIT 宿主中也可以[生成本地 DTO 与编解码器](dynamic-client-emit.md)。

## 开发与验收

[RFC-501 至 RFC-530](rfc/5.0/README.md)记录设计提案。核对已实现的签名时，请查阅[候选 API 清单](../eng/public-api/5.0.0/)及对应程序集的 XML 文档。各项验证的提交、范围与缺口见[验收进度](rfc/5.0/PROGRESS.md)、[证据索引](rfc/5.0/TEST-EVIDENCE.md)和[配置变更矩阵](rfc/5.0/CHANGE-MATRIX.md)。

- [生产项目引用边界](project-reference-boundaries.md)、[测试项目引用边界](test-project-reference-boundaries.md)、[ADR 约定](adr/README.md)
- [CI 分层](ci-validation-tiers.md)、[PR Fast](pr-fast.md)、[发布流程](releasing.md)
- [5.0 性能验证](../eng/perf/v5/README.md)、[负载工具](loadtest.md)、[历史性能基线](performance.md)、[Zstd 可行性与性能证据](issue-430-zstd-evidence.md)

## 旧版 Builder 与历史资料

以下资料保留了 4.x 的 Client/Server Builder、Protocol v3 或更早版本的示例。维护旧代码时可按主题查阅。5.0 Node 的 API 和默认值请查阅上方学习路径和[节点配置](../src/SharpLink.Server/Node/SharpLinkNodeBuilder.cs)。

- [契约与序列化](contracts-and-codecs.md)、[UnsafeBlit 兼容性](codec-compatibility.md)、[UnsafeBlit padding 安全评估](unsafe-blit-padding-security.md)
- [共享运行时上下文](shared-runtime-context.md)、[双向 Peer RPC](peer-rpc.md)、[Protocol v3](protocol-v3.md)、[Protocol v2](protocol-v2.md)
- [控制操作结果与异常](control-plane-results.md)、[会话配置与滚动更新](session-refresh.md)、[服务发现与韧性](resilience.md)、[接入控制](admission-control.md)
- [安全](security.md)、[拦截器与可观测性](observability.md)、[运行时替换拦截器](runtime-interceptors.md)、[限制与调优](limits-and-tuning.md)、[故障排查](troubleshooting.md)
- [多集群与动态模块](dynamic-modules-and-multicluster.md)、[协调服务换代](coordinated-version-change.md)、[部署清单 RPC](generation-control.md)
- [架构总览](architecture.md)、[Generator](architecture-generator.md)、[Runtime](architecture-runtime.md)、[Client](architecture-client.md)、[Server](architecture-server.md)、[构建计划与 Builder 单次使用](runtime-phase-11-build-plan.md)

### 旧版示例

[demo 目录](../demo/)保留以下示例，便于维护旧版 Builder 和对照迁移前的行为。

- [Unary 与 DTO](../demo/HelloWorld/)、[流式](../demo/Streaming/)、[OneWay](../demo/Oneway/)、[取消](../demo/Cancel/)、[超时](../demo/Timeout/)
- [Host 与健康检查](../demo/HostApplication/)、[日志](../demo/Log/)、[拦截器与遥测](../demo/InterceptorsTelemetry/)、[身份与权限](../demo/Security/)
- [压缩](../demo/Compression/)、[接入控制](../demo/AdmissionControl/)、[韧性](../demo/Resilience/)、[传输矩阵](../demo/TransportMatrix/)、[多集群](../demo/MultiCluster/)
- 分离部署的[契约](../demo/SeparatedContracts/)、[服务端](../demo/SeparatedServer/)和[客户端](../demo/SeparatedClient/)

动态程序集的加载、替换与卸载涉及独立的 `AssemblyLoadContext` 和外部插件文件。相关用例见 [IntegrationTests](../test/SharpLink.IntegrationTests/)、[动态契约](../test/SharpLink.DynamicContracts/)与[动态服务](../test/SharpLink.DynamicServices/)。

## 历史设计记录

[#775 N0 单一契约通道合同冻结](issue-775-n0-contract.md)保留早期 API、ABI、线协议、容量和排队边界的设计背景。

## 文档接受标准

- `src/` 所有公开 API 在开启 XML 文档时以 CS1591 为错误，缺口必须为 0。
- 每个发布 NuGet 包必须包含与主程序集同名的 XML 文件。
- 所有 Demo 必须在 Release 下构建并运行成功。
- 文档链接、命令、默认值和限制必须可由当前代码或自动化测试验证。
- 性能数字只在固定环境、精确提交和明确负载下发布，不把历史开发机结果当作当前版本承诺。
