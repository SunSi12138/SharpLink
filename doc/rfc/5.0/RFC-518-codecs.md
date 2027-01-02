# RFC-518　Codec、SharpPack 与可移植类型

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-517](./RFC-517-generator.md)

统一类型布局判定、可空语义和跨实现字节验证。

## 一个类型不能只靠 CLR 名字确定编码

一个可空 Int32 至少可能经过 SharpPack 对齐槽、生成布局或内建布局。选择哪种布局必须来自生成器最终计划，解释器、Emit 和网关均读取同一份类型描述。`WireShape` 包含 Kind、引用类型下标、可空标记、字段/元素顺序、标量表示、布局标识和允许的解释方式。

| 类型族 | 必须保留的差异 |
|---|---|
| String / GeneratedString | UTF-8 长度和字符计数与 UTF-16LE 字节长度不可互读 |
| Map / GeneratedMap | 计数加连续键值与逐项分帧各自验证 |
| Nullable / BuiltInNullable / GeneratedNullable | 对齐填充、定宽槽与存在标记各自编码 |
| Timestamp / DotNetDateTime | UTC ticks 与包含 CLR Kind 的类型不同 |
| Uuid / DotNetGuid | 网络序与 CLR 混合序不同 |
| 不可变数组 | 外层无值、默认数组、空数组、非空数组可区分 |

## 选择与验证

静态代码优先使用生成的闭合 Codec。手写 Codec 必须声明稳定的物理身份，不能被客户端根据同名类型推测。可移植模式仅允许双方声明的公共子集，遍历整个方法可达图，包括流元素，任何一个非可移植节点都给出类型路径。仅能由本地静态代码处理的契约仍可正常运行。

对标识 `00112233-4455-6677-8899-aabbccddeeff`，网络序前八字节为 `00 11 22 33 44 55 66 77`，混合序为 `33 22 11 00 55 44 77 66`。对 SharpPack Nullable Int32 的 7，向量为 `01 00 00 00 07 00 00 00`。让每个执行后端独立读写这些向量。空槽填充固定为零，禁止把未初始化的填充写到线上。

集合与字符串要在分配前检查剩余字节、计数乘法、单项大小、整体展开预算。字典键按原文比较，禁止重复及 null 键。字典插入顺序不同的合法值允许语义等价；同一有序输入的编码测试仍需逐字节比较。

## 验收

提供按目标框架、平台和布局版本标记的向量，含零长、跨段、截断、尾随、极值、枚举和嵌套类型。验证静态、解释型、Emit 互读及跨进程回显。布局专用优化必须另有跨架构证据；缺证据时使用经过验证的逐字段路径。

## 4.1 设计依据

- [doc/contracts-and-codecs.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/contracts-and-codecs.md)
- [doc/portable-scalars.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/portable-scalars.md)
- [src/SharpLink.Shared/RpcBuiltinCollectionWireCatalog.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Shared/RpcBuiltinCollectionWireCatalog.cs)
- [src/SharpLink.Schema/SharpLinkSchema.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Schema/SharpLinkSchema.cs)
