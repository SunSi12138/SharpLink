# RFC-519　Schema 与解释型动态调用

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-508](./RFC-508-proxy.md) · [RFC-518](./RFC-518-codecs.md)

让动态发现、授权绑定和解释执行共享可验证的方法视图。

## 发现、绑定和执行分为三步

`SharpLink.Schema` 提供不可变的、纯数据的契约图。`SharpLink.DynamicClient` 通过原生会话调用，在本地接受 UTF-8 JSON 或 JsonNode，网络传输原生帧。它不依赖 JSON-RPC、运行时发射程序集或 Roslyn，可在 NativeAOT 运行。

1. 发现操作返回属于某个发布者、目录修订与契约指纹的描述。按授权后的可见方法裁剪类型图。把结构缓存和可见权限分开，身份变化时重查可见性。
2. 验证类型索引、递归、字段槽、方法形态、参数名、方法签名与最大展开范围。预编译只读方法计划，包含普通参数、每个输入流、结果或输出项。资源上限默认以 4.1 的 256 KiB、512 种类型、256 个方法、32 层为起点，嵌套预算跨整份文档生效。
3. 在实际选择的会话方向按来源指纹与投影后的方法集申请严格绑定。Schema 缓存命中不能跳过授权。目标更换后允许同一身份范围内重新验证，不允许把旧快照的路由复制到新会话。

同一会话在灰度期间列举契约、读取文档和按程序集指纹绑定时，接收端按会话与契约选取同一个权重桶。各步都重查当前权重、健康状态与授权。若期间选中的程序集指纹改变，旧文档不能换代执行，调用方需重新发现。该桶不跨会话承诺稳定，也不取代 RFC-505 的显式业务键和租户选路。

## 共用调用计划

`BindMethod(name)` 返回绑定到验证视图的只读计划。命名参数使用精确名称，位置参数忽略注入槽。UTF-8 和节点入口都使用同一校验和编解码事实。输入流按名字提供，所有必需流恰好一次。分配枚举器前拒绝重复、未知或缺少的流。所有输出流只允许一个读者，逐项解码后再返信用。

| 变化 | 动作 |
|---|---|
| 授权范围收窄 | 丢弃身份相关视图，阻止新调用 |
| 目录修订变化但精确指纹相同 | 核对授权及可见方法后可复用结构计划 |
| 所属程序集指纹变化 | 旧计划失效，要求重新发现，不按同名方法静默替换 |
| 新代仅增加一个方法 | 由调用方显式刷新，可在双代同时持有独立视图 |

## 验收

NativeAOT 无本地契约 DLL 的客户端通过本机管道进行发现、普通调用、双输入和双工。对照静态客户端逐项核验结果。多租户下交换连接、变更权限、滚动版本和禁用发现时不能复用已失效的视图。记录冷发现、首次绑定、稳定调用三段耗时。

## 4.1 设计依据

- [doc/schema-dynamic-client.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/schema-dynamic-client.md)
- [src/SharpLink.Shared/SchemaChannelProjection.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Shared/SchemaChannelProjection.cs)
- [src/SharpLink.Schema/SharpLinkSchemaValidator.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Schema/SharpLinkSchemaValidator.cs)
- [src/SharpLink.DynamicClient/SharpLinkDynamicClient.Streams.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.DynamicClient/SharpLinkDynamicClient.Streams.cs)
