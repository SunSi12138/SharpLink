# RFC-520　Emit 类型补齐与编译计划

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-519](./RFC-519-schema.md)

补齐字典、可空值、DateTime、Guid 和不可变数组的精确表示。

## 补齐的范围按 Schema 类型判定

4.1 的 Emit 在包含字典、部分可空值或 CLR 专用标量的契约上需要绕开这些方法。5.0 要让已由 Schema 合法表达并具备下述布局的值进入发射路径。保持独立的 `SharpLink.DynamicClient.Emit` 包，运行条件为小端、允许动态编译、未裁剪的 JIT 宿主。纯解释客户端与 CLI 不引用它。

| Schema 节点 | 本地表示和生成规则 | 必测边界 |
|---|---|---|
| Map (19) | 字符串键字典，先有符号计数，再按键、值顺序编码 | -1、0、空串键、重复键、可空值 |
| GeneratedMap (26) | 同一逻辑字典，用生成的键值分帧规则 | 单项长度必须恰好消耗，嵌套 DTO |
| Nullable (9) | 独立存在位并按物理宽度对齐，缺省填零 | null、零值、16 字节值与填充 |
| GeneratedNullable (27) | 按标记和可变负载计划读写 | 嵌套集合、截断的存在值 |
| BuiltInNullable (30) | 使用内建槽，布尔保留 0/1/255 规则 | 三态布尔、非法标记、固定槽 |
| DotNetDateTime (28) | CLR DateTime，保留原始 Kind 语义 | 同 ticks 不同 Kind，禁止隐式 UTC 转换 |
| DotNetGuid (29) | CLR Guid 混合序 | 与 [RFC-518](./RFC-518-codecs.md) 的 Uuid 对照向量交叉验证 |
| Nullable ImmutableArray | 显式外层存在位加内部默认标记 | 无值、default、空、含元素四态往返 |

## 生成与回收

以所选方法的参数、响应和全部流项为根遍历可达图，先验证整份 Schema，再只为所选子图发射类型与委托。成员名来自本地槽号，远端字符串仅作描述。为外层可空的不可变数组提供显式值包装，禁止把两种缺省状态都装箱为 null。JSON 适配使用 `null`、`{"$default":true}`、`[]` 和普通数组分别表示四态。返回类型始终按计划解释。

同一计划只允许自己的 DTO，原生标量按精确类型检查。按类型表复用读写委托，不为每次调用构造动态方法。单计划限制生成类型、成员总数、计划大小和集合展开量。遇到不支持的形状，在分配发射程序集前返回方法名与类型路径。缓存归计划所有，Dispose 禁止新使用，已有流完成后再断开委托和类型强引用。

## 验收

使用 `SchemaModes.IStore.ProductAsync` 做回归。含字典与可空库存的结果应能由完整 Emit 客户端调用，和解释结果逐字段相等。生成嵌套字典、Nullable DTO、日期、Guid 及数组四态语料，在 .NET 10/11 与静态路径互读。单列首次编译、每方法冷调用、热路径分配与多代卸载。不得因一种类型不支持而使已选择且无关的可编译方法失效。

## 4.1 设计依据

- [doc/dynamic-client-emit.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/dynamic-client-emit.md)
- [src/SharpLink.DynamicClient.Emit/Compiler.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.DynamicClient.Emit/Compiler.cs)
- [src/SharpLink.DynamicClient.Emit/SharpLinkEmitClient.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.DynamicClient.Emit/SharpLinkEmitClient.cs)
- [test/SharpLink.IntegrationTests/DynamicClientEmitTests.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/DynamicClientEmitTests.cs)
