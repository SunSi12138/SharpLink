# RFC-517　SDK、契约模型与生成 ABI

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　独立设计

代理、服务桩、Schema 与方法签名共用同一份契约事实。

## 统一生成事实，不统一执行成本

4.1 编译器会为契约生成 Proxy、Stub、Codec 和可选 Schema，运行时还有给动态渠道使用的方法投影。5.0 让生成器在所有后端输出前完成一次规范化。普通静态调用直接使用生成的强类型方法，不先构造动态 Schema，也不产生对象数组。

| 输入 | 规范化结果 | 使用者 |
|---|---|---|
| 契约继承、方法、返回值 | 稳定契约与方法 ID、调用形态、实际参数槽 | Proxy、Stub、授权表 |
| 取消令牌、上下文、命名流 | 注入槽、方向、流 ID、项类型 | 分派、Schema、CLI |
| DTO 与自定义 Codec | 闭合类型图、布局标识、可空性、字段 ID | 签名、Codec、预检与文档 |
| 实现类和构造依赖 | 服务描述、工厂、依赖清单 | Node 服务发布计划 |

先冻结最终 Codec 图，再生成签名。按固定顺序展开继承，禁止通过语法树遍历顺序决定 ID。字段重名、冲突流标识、不可描述的发现契约或不确定的服务实现要在编译期定位到具体声明。代理和 Stub 的契约事实逐项一致，生成代码不依赖监听、拨号或会话内部类。

## 版本与打包边界

建议 Generated API 7，清单元数据一次记录 API、协议族、Schema 版本与精确 ABI 字符串，值由一处构建输入生成并由发布验证器读取。加载时先核对版本，再构建候选服务或代码缓存。4.x 清单明确拒绝，不保留旧的桥接签名。生成的主要入口保留 ProxyFactory、StubFactory 和服务工厂的独立性。

SDK 以分析器资产携带生成器。生成器进程不加载用户实现，不直接引用生产运行时。NativeAOT 的模块与工厂使用静态可达的生成引用。未标记可发现的契约只提供调用所需的元数据，不生成可公开枚举的 Schema。

## 验收

- 同一契约重排源码文件、改变构建目录和只修改业务方法体，应产生一致的契约 ID、签名和布局。改变一个可达字段的物理布局，受影响方法签名必须变化。
- 对含两条输入、可空集合和注入参数的契约，反查四份投影，禁止额外的业务参数槽。分别用源码引用与 NuGet 消费者生成。
- 检查产物不引用内部 Runtime 类型或 Roslyn 运行库；旧 ABI 在生成或装载入口得到明确诊断。记录增量编译中单个 DTO 修改传播的节点数量。

## 4.1 设计依据

- [doc/architecture-generator.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/architecture-generator.md)
- [src/SharpLink.Generator/RpcGenerator.ContractModeling.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Generator/RpcGenerator.ContractModeling.cs)
- [src/SharpLink.Generator/RpcGenerator.ProxyEmitter.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Generator/RpcGenerator.ProxyEmitter.cs)
- [src/SharpLink.Generator/RpcGenerator.StubEmitter.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Generator/RpcGenerator.StubEmitter.cs)
