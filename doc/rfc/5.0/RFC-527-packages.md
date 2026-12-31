# RFC-527　程序集边界、NuGet 与安装体验

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-501](./RFC-501-node.md) · [RFC-517](./RFC-517-generator.md)

一个常规应用入口，保留可独立消费的契约、可选能力与工具。

## 一个常规应用入口

5.0 提议发布 `SharpLink` 作为应用包，承载 Node、基础传输装配和会话目标。去除要求用户按角色挑选 Client 或 Server 的安装步骤。不保留 4.x Client/Server 转发包。主包名能否发布应在 Preview 前验证；若不可用，使用 `SharpLink.Core` 并同步替换全部安装样例。内部目录可继续区分接入、出站和分派实现。

| 包或项目 | 最小产品依赖方向 | 用途 |
|---|---|---|
| Abstractions | 无 SharpLink 依赖 | 契约、基础类型及生成桥接 |
| Sdk | Abstractions，编译期携带 Generator | 独立契约项目只需此包 |
| Runtime | Abstractions | 帧、调度、上下文和共用执行原语 |
| SharpLink | Runtime、Abstractions、Sdk 的编译资产 | 业务应用安装入口 |
| Hosting | SharpLink | Generic Host 和 DI 适配 |
| Schema / DynamicClient | Schema 只依赖 Abstractions；DynamicClient 依赖 Schema 和 SharpLink | 解释执行与动态调用 |
| DynamicClient.Emit | DynamicClient | 可选动态代码，不传给 AOT 消费者 |
| Interop.JsonRpc | SharpLink、Schema 和网关所需共享框架 | JSON 网关 |
| Serializer.SharpPack / Compression.Zstd / Transport.Quic | 分别通过契约或运行时提供者接口接入 | 各自独立发布，QUIC 纳入 5.0 |
| Cli | 动态客户端和 Schema | 独立 dotnet tool，不进入常规库包 |

## 构建与运行的分界

主包显式携带或通过 buildTransitive 引入一次 SDK 生成入口。构建先验证主包单独引用能生成应用清单，再验证同时引用 SDK 和主包也只有一次 Generator。若无法可靠去重，保留应用显式引用两包并记录原因。Generator 不得成为业务运行时依赖。基础 Node 提供工厂抽象，完整 DI 容器由 Hosting 提供。

程序集是否继续拆分用裁剪结果决定。先测纯出站工具、入站服务、双向节点三个消费者的依赖图、包字节、无裁剪与 AOT 体积、首调、常驻内存。若纯出站明显退化，允许内部保留按需根化的组件，保持一个公开入口。

## 验收

更新包清单、引用白名单、NuGet 依赖闭包、生成器资产检查与 API 基线。构建隔离的本地包源，禁止项目引用遮蔽打包缺陷。纯契约不能拉入 Runtime，普通应用不能拉入 ASP.NET Core、Emit、QUIC 或 Zstd。发布 CLI 和类库分别校验。旧 API 移除登记到 5.0 决策清单，5.x 各小版本再按新基线核对。

## 4.1 设计依据

- [eng/package_inventory.py](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/eng/package_inventory.py)
- [doc/nuget-package-boundaries.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/nuget-package-boundaries.md)
- [doc/project-reference-boundaries.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/project-reference-boundaries.md)
- [eng/verify-package-identities.py](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/eng/verify-package-identities.py)
