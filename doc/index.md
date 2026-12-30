# SharpLink 文档

本文档适用于 SharpLink `4.1.0`。从 4.0 升级需要调整接口并重新编译，从 3.x 升级还需要分组部署。请先阅读[迁移指南](migration.md)。公开 API 的精确参数、返回值和异常语义同时通过 NuGet 包内 XML 文档提供。

## 学习路径

1. [快速开始](getting-started.md)：包引用、契约、服务、Client/Server 生命周期。
2. [公开 RPC 语义](public-rpc-semantics.md)：面向 code review 的 deadline、readiness、OneWay、replacement 与 retry 边界。
3. [Control-plane result 与异常契约](control-plane-results.md)：运行时配置更新、集群操作的结构化结果与异常边界。
4. [Desired Session Configuration 与 Rolling Refresh](session-refresh.md)：new-session-only runtime publication、generation 与蓝绿 Session replacement。
5. [契约与序列化](contracts-and-codecs.md)：五类 RPC、DTO 规则、原生 Codec、SharpPack 与 Adapter。
6. [调用、流式与取消](calls-and-streaming.md)：deadline、metadata、背压、OneWay 和取消契约。
7. [传输与部署](transports.md)：TCP/TLS、UDS、NamedPipe、AnonymousPipe、SharedMemory 与 NativeAOT。
8. [安全](security.md)：认证、授权、TLS、原始结构体序列化边界和错误信息边界。
9. [服务发现与韧性](resilience.md)：连接池、静态/动态端点、负载均衡、Retry、Circuit Breaker。
10. [服务端接入控制](admission-control.md)：并发、速率、排队和分区限制。
11. [Hosting 与服务生命周期](hosting-and-services.md)：Generic Host、DI、健康检查、排空与动态模块。
12. [拦截器与可观测性](observability.md)：Interceptor、Activity、Meter 与日志事件。
13. [多集群与动态模块](dynamic-modules-and-multicluster.md)：编译期路由、动态注册/替换/注销和 ALC 所有权。
14. [在现有连接上协调服务换代](coordinated-version-change.md)：启用协调、选择参与者、确认恢复和排空。应用自定义清单见 [部署清单 RPC](generation-control.md)。
15. [限制与调优](limits-and-tuning.md)：默认值、硬上限和性能 Profile。
16. [故障排查](troubleshooting.md)：常见配置、协议、资源和生命周期错误。
17. [双向 Peer RPC](peer-rpc.md)介绍身份、同连接回调和排空。
18. [Schema 和动态客户端](schema-dynamic-client.md)介绍如何发现契约、绑定并调用。
19. [JSON-RPC 网关](json-rpc.md)包含 Python 与 Node.js 的请求和流式示例。
20. [SharpLink CLI](cli.md)介绍安装、检查契约和生成客户端接口。
21. [迁移到 4.1](migration.md)涵盖 API 变更、重新生成和滚动升级。
22. [共享运行时上下文](shared-runtime-context.md)说明多个客户端和服务端如何共用资源与安排释放顺序。
23. [在 JIT 宿主中使用本地生成的 DTO](dynamic-client-emit.md)介绍可选的 Emit 扩展及其适用范围。

深入资料：[架构总览](architecture.md)（[Generator](architecture-generator.md) / [Runtime](architecture-runtime.md) / [Client](architecture-client.md) / [Server](architecture-server.md)）、[生产项目引用边界](project-reference-boundaries.md)、[测试项目引用边界](test-project-reference-boundaries.md)、[构建计划与 Builder 单次使用](runtime-phase-11-build-plan.md)、[Protocol v3](protocol-v3.md)、[3.x 的 Protocol v2](protocol-v2.md)、[Desired Session Configuration 与 Rolling Refresh](session-refresh.md)、[UnsafeBlit 兼容性](codec-compatibility.md)、[UnsafeBlit padding 安全评估](unsafe-blit-padding-security.md)、[负载工具](loadtest.md)、[性能基线](performance.md)、[Issue #430 Zstd 可行性与性能证据](issue-430-zstd-evidence.md)、[发布流程](releasing.md)。

工程与 CI 资料：[ADR 约定](adr/README.md)、[CI validation tiers](ci-validation-tiers.md)、[PR Fast gate](pr-fast.md)。

## 历史设计记录

[#775 N0：单一契约通道合同冻结](issue-775-n0-contract.md) 保留早期 API/ABI、wire、容量和排队边界的设计背景。当前调用与部署说明以上述用户文档为准。

## 特性与可运行证据

| 能力 | 文档 | Demo |
|---|---|---|
| 基本 Unary、DTO、SharpPack | 快速开始、契约与序列化 | `demo/HelloWorld` |
| 五类调用与背压 | 调用、流式与取消 | `demo/Streaming`、`demo/Oneway` |
| 取消与 deadline | 公开 RPC 语义、调用、流式与取消 | `demo/Cancel`、`demo/Timeout` |
| Generic Host、健康检查 | Hosting 与服务生命周期 | `demo/HostApplication` |
| 结构化日志 | 拦截器与可观测性 | `demo/Log` |
| 认证、身份、scope/tenant | 安全 | `demo/Security` |
| 协商压缩 | 契约与序列化、限制与调优 | `demo/Compression` |
| 并发接入控制 | 服务端接入控制 | `demo/AdmissionControl` |
| Interceptor 与 ActivitySource | 拦截器与可观测性 | `demo/InterceptorsTelemetry` |
| 静态端点、负载均衡、Retry、Breaker | 公开 RPC 语义、服务发现与韧性 | `demo/Resilience` |
| 五种内置传输 | 传输与部署 | `demo/TransportMatrix` |
| 编译期多集群路由 | 公开 RPC 语义、多集群与动态模块 | `demo/MultiCluster` |
| 分离契约/服务/客户端部署 | 快速开始 | `demo/SeparatedContracts`、`SeparatedServer`、`SeparatedClient` |

动态程序集需要独立可卸载 `AssemblyLoadContext` 和外部插件文件，无法在单文件入门 Demo 中真实证明卸载。该能力由 `SharpLink.DynamicContracts`、`SharpLink.DynamicServices` 与 IntegrationTests 的注册、替换、排空、回滚和 collectible ALC 场景验证。

## 文档接受标准

- `src/` 所有公开 API 在开启 XML 文档时以 CS1591 为错误，缺口必须为 0。
- 每个发布 NuGet 包必须包含与主程序集同名的 XML 文件。
- 所有 Demo 必须在 Release 下构建并运行成功。
- 文档链接、命令、默认值和限制必须可由当前代码或自动化测试验证。
- 性能数字只在固定环境、精确提交和明确负载下发布，不把历史开发机结果当作当前版本承诺。
- [Runtime interceptor replacement](runtime-interceptors.md)
