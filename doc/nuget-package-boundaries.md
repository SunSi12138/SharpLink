# NuGet 包与消费者边界

本页记录 3.0 候选包的实际交付边界。生产项目引用规则另见[项目引用边界](project-reference-boundaries.md)：源码的 assembly/analyzer 引用不等于 NuGet 消费者会还原或装载的程序集。

资产和依赖对照来自 [实包归档及三平台执行收据](https://github.com/SunSi12138/SharpLink/actions/runs/48829140248)，包中的仓库提交为 [`ea0b0f59`](https://github.com/SunSi12138/SharpLink/commit/ea0b0f59d9caed4ecdda1483cb322bc82c191dd9)、候选版本为 `3.0.0`。三平台对同一批八个包验证了各自的 SHA-256。它们是候选工件，不是已发布版本，也不替代最终冻结包验收。

## 资产和依赖闭包

八包各提供同名程序集的 `lib/net10.0`、`lib/net11.0` DLL 与 XML，另随同名符号包提供两个目标的 PDB。这些 SharpLink 包本身没有 `ref/`、`runtimes/` 或 native 资产；这不代表任意第三方依赖或消费者发布目标没有平台资产。除 SDK 外，这批包不含 analyzer 或 `build`/`buildTransitive` 资产。

从空缓存用实际 ZIP 包分别为每个包独立还原 net10.0、net11.0，共 16 个外部 `PackageReference` 格。下表为实际监测到的 SharpLink 闭包（不重复首列本身）；第三方列只列 nuspec **直接**依赖，运行时内置程序集不列为 NuGet 包。Microsoft.Extensions 和 RateLimiting 的表内版本均为 11.0.0。

| 包 | 两个 TFM 的 SharpLink 闭包 | 两个 TFM 均有的第三方依赖 | 仅 net10.0 额外声明 |
|---|---|---|---|
| `SharpLink.Abstractions` | 无 | 无 | 无 |
| `SharpLink.Sdk` | Abstractions | 无 | Microsoft.Extensions.DependencyInjection.Abstractions |
| `SharpLink.Runtime` | Abstractions | 无 | Microsoft.Extensions.DependencyInjection.Abstractions、Microsoft.Extensions.Logging.Abstractions |
| `SharpLink.Client` | Runtime、Abstractions | 无 | 无 |
| `SharpLink.Server` | Runtime、Abstractions | Microsoft.Extensions.DependencyInjection、System.Threading.RateLimiting | Microsoft.Extensions.Logging.Abstractions |
| `SharpLink.Hosting` | Client、Server、Runtime、Abstractions | Microsoft.Extensions.Diagnostics.HealthChecks | Microsoft.Extensions.DependencyInjection.Abstractions、Microsoft.Extensions.Hosting.Abstractions |
| `SharpLink.Compression.Zstd` | Runtime、Abstractions | ZstdSharp.Port（精确 `[0.9.1]`） | 无 |
| `SharpLink.Serializer.SharpPack` | Abstractions | SharpPack（声明 `2.0.0`，本次还原 2.0.0） | 无 |

- **Contracts/SDK 与独立 Runtime**：仅 SDK 不拉 Runtime。需要独立生成编解码时应用自行引用 Runtime 和所需契约/SDK；不需要 Client 或 Server。Client 和 Server 都不会拉入对端或 SDK；使用生成代码的应用按需显式引用 SDK。net10 的 Runtime 引用还会带入 `System.Diagnostics.DiagnosticSource`；依赖数量不应跨 TFM 或将第三方传递项误当 SharpLink 直接依赖。
- **Hosting 保留双端**：包公开 `AddSharpLinkClient`、`AddSharpLinkMultiClusterClient`、`AddSharpLinkServer` 并返回现有的具体 builder。两端是 [#337 记录的项目引用例外](project-reference-boundaries.md#temporary-exceptions-and-technical-debt)，不是 Client/Server 互相引入。拆包或迁移这些入口会影响外部应用，目前没有证据支持这样做。
- **SDK 的生成器保持编译期**：SDK 的 `analyzers/dotnet/cs` 有 Generator 和它的九个私有 DLL（含 `System.Text.Json`），另有许可证/通知及同一 targets 在 `build/`、`buildTransitive/` 的入口。SDK nuspec 不依赖 Generator、Runtime 或 System.Text.Json；应用可以自行选择运行时 JSON 包，既有 Package Smoke 分开验证无 JSON 包和应用显式引用 JSON 11 的情况。
- **可选包保持独立**：Zstd 和 SharpPack 均不随默认 Client、Server 或 SDK 引入。SharpPack 元包没有自身 DLL；SharpPack.Core 提供运行时 DLL，SharpPack.Generator 的 analyzer、targets 和 tooling 只用于构建，不是执行 RPC 时的依赖。现有实包消费者可仅引用 SharpLink 的 SharpPack 适配包并声明 `[SharpPackable]`。不能把元包直接替换为 Core 而仍声称这一用法保持不变。
- **类型转发**：3.0 已移除 SDK 的 20 个历史转发，契约类型仍定义在 Abstractions。下面列出实际包对照；其他公开类型不因没有仓库内引用就认定可删除。

## 从已发布 2.0.3 升级

旧端为 NuGet 正式发布的八个 [2.0.3 包](https://www.nuget.org/packages/SharpLink.Sdk/2.0.3)，nuspec 源提交为 `4f9295ff`，八份 `.nupkg` SHA-256 与[既有发布包溯源](evidence/published-api-2.0.3-to-7bb8fec.json)一致。新端为 [3.0.0 候选八包和符号包](https://github.com/SunSi12138/SharpLink/actions/runs/48857422241/artifacts/16561591268)，实际打包提交为 [`f16428f9`](https://github.com/SunSi12138/SharpLink/commit/f16428f9d4a82db4af10e69734fff689554cc892)；Windows、Linux、macOS 三份收据的 16 个文件哈希均与该候选归档一致。这是包资产对照，不是近似源码对照，也不是最终发布验收。

| 边界 | 2.0.3 → 当前候选 | 升级时怎么做 |
|---|---|---|
| 包 ID、程序集和目标 | 仍是同名的八包、八程序集；程序集版本 `2.0.3.0` → `3.0.0.0`。由只有 `lib/net10.0` 改为 net10.0、net11.0 两份 DLL/XML。两边这八个包本身都不带 RID/native/ref 资产。 | .NET 10 不必为升级强制切到 .NET 11；两套实际目标分别用受支持 SDK/runtime 验证。所有 SharpLink 包、生成器及部署产物一起升级，不混装两个 major。 |
| .NET 10 原有依赖 | 归包不变：SDK/Runtime/Server/Hosting 各自声明的 Microsoft.Extensions 项，以及 Server 的 RateLimiting，最低版本从 10.0.12 到 11.0.0。Client/Server 的 SharpLink 依赖仍只有 Runtime 和 Abstractions，Hosting 仍引入双端。 | 如果应用自己锁住对应的 10.x 依赖，先核对并调整约束。这些是 NuGet 最低依赖版本，不是应用目标框架要求。 |
| 新增 .NET 11 目标 | 与候选 net10.0 比：SDK/Runtime 不再显式引用 DI.Abstractions，Runtime/Server 不再显式引用 Logging.Abstractions，Hosting 不再显式引用 DI.Abstractions 和 Hosting.Abstractions；Server 的 DI 容器/RateLimiting 与 Hosting 的 HealthChecks 仍直接依赖。 | 同一包用 NuGet 自动选择 TFM；不要复制 .NET 10 的依赖列表并据此认定 .NET 11 会拉同样的包。 |
| SDK 编译资产与类型位置 | 两边都有 Generator 与 `build/`、`buildTransitive/` 的 SDK targets；候选额外带九个私有 analyzer DLL，未变成 nuspec 运行时依赖。真实 SDK DLL 的转发从 20→0；候选两 TFMs 都是 0，目标类型仍在 Abstractions。 | 纯契约继续只引用 SDK，不另装 Generator 或因这一变化装 Runtime/STJ。按[迁移指南](migration.md#当前-30-边界)清理和重新生成；配置/反射里旧的 `…, SharpLink.Sdk` 程序集限定名改到 `SharpLink.Abstractions`。不能重编译的旧插件继续用匹配的 2.x 环境。 |
| 旧 Runtime 裁剪资产 | 已发包的 `buildTransitive/SharpLink.Runtime.targets` 和 `SharpLink.Runtime.TrimSuppressions.xml` 都不再打包；旧反射式 UnsafeBlit 开关与那套 partial-trim 抑制不再由消费者导入。 | 用[生成式 UnsafeBlit/Codec 迁移](unsafe-blit-3.0-migration.md)，不要把旧 targets、switch 或 suppressions 手工复制回来。现有 [Package Smoke](https://github.com/SunSi12138/SharpLink/actions/runs/48857422576) 校验 late-trim 不注入旧资产。 |
| 可选包 | ZstdSharp.Port 精确 `[0.8.8]` → `[0.9.1]`；SharpPack 精确 `[1.1.0]` → 最低 `2.0.0`，现有候选消费者实际还原 2.0.0。仍不随默认 Client/Server/SDK 安装。 | 只升级启用了对应适配包的消费者；对齐应用自己的锁定、重新生成，按实际用到的 codec/压缩验证。依赖版本差异不是旧新 RPC/wire 互通证明。 |

依赖列以两边实包的 nuspec 为准，实际 SDK 转发和程序集身份用[既有提取器](3.0-published-api-evidence.md)核对；历史 API 文本 diff 不替代冻结提交的逐项签审。对照旧包时只比较共同的 net10.0：2.0.3 没有能与 net11.0 比较的同目标资产。

## 用什么来验证

- [PR Package Smoke](../.github/workflows/pr-package-smoke.yml) 使用构建的实包。现有路径验证 SDK-only 和独立客户端/服务端消费、动态控制面及两个可选包；Hosted 扩展场景用 Generic Host 实际启动和停止两端，不走源码引用，由消费者实现公开 transport SPI，并通过已准备的契约 channel 使用包装了该所有者 codec 的自定义 codec 发出真实请求。它不验证替换服务端的线协议或全局 codec 注册。
- 候选的三平台 full/partial Trim 和 NativeAOT 记录只覆盖其实际还原的包。独立 trim 用 Abstractions/Runtime/SDK，AOT 加 Client/Server；不能把它解释为所有可选包、任意外部扩展、或任意平台的 NativeAOT 保证。动态程序集注册、热换代和可收集 ALC 属于支持的 JIT 场景，不以 NativeAOT 动态装载作为要求。
- 最终 [#1194 冻结验收](https://github.com/SunSi12138/SharpLink/issues/1194) 必须对同一候选提交和实际包重复适用门禁，完成 [#805](https://github.com/SunSi12138/SharpLink/issues/805) 公开 API/转发签审、真实已发布 2.0.3 的迁移差异、实包跨进程与支持矩阵。16 格是实际还原，不能替代每个场景的构建、发布或运行证据。
