# RFC-521　Emit 流式调用与后端选择

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-520](./RFC-520-emit-types.md) · [RFC-510](./RFC-510-streams.md)

对每个方法预先选择执行方式，覆盖多输入流、双工与回收。

## 静态决定每个方法走哪条路径

4.1 可用 `ForMethods` 选择一部分方法，流式动态调用仍走解释器。5.0 将后端选择放在方法计划构建时，扩展到 Unary、OneWay、带输入的 OneWay、单/多输入、输出和 Duplex。所有方式复用原生绑定、信用和取消规则。

| 策略 | 构造时动作 | 调用期间 |
|---|---|---|
| Interpreted | 只建立 Schema 计划 | UTF-8 或 JsonNode |
| EmitRequired | 所选子图有任一不支持项就报出路径 | DTO 与编译 Codec |
| PreferEmit | 对每个方法预检宿主与类型能力，公布选择结果及原因 | 按计划固定，不因异常切换或重发 |

解释包只定义可选执行提供者接口。未显式安装 Emit 提供者时，PreferEmit 选择解释器。调用方在构造数据前读取 `plan.Backend` 和 `plan.ValueShape`。直接 DTO 入口不得悄悄把对象反射转成 JSON。需要统一外观的调用方显式选用带转换的适配层，基准单独计量转换。

## 流式入口

```csharp
var method = plan.BindMethod("JoinAsync");
var inputs = new Dictionary<string, IAsyncEnumerable<object?>>
{
    ["left"] = Left(ct),
    ["right"] = Right(ct)
};
await foreach (var row in method.InvokeDuplexAsync(args, inputs, ct))
    Consume(row);
```

示例要求已确认发射后端。请求与每条流分别持有精确的 Codec。枚举输出前不产生第二次请求。两路输入独立获得信用后才拉取下一项；单项临时写入器在提交或失败时归还。任一生产者失败立即终止本次调用并通知其他生产者，不得自动改用解释器重试。读者退出、计划释放及旧代撤销共享一次关闭裁决，最后一条流释放前禁止回收类型。

## 验收

用同一服务在静态代理、解释器和 Emit 上重放 [RFC-510](./RFC-510-streams.md) 的事件。混合命名输入、空流、首项前失败、末项后失败、取消阻塞生产者、重复枚举、不同计划的 DTO 混用和 Dispose 竞争均有断言。分别测量首项延迟、每项分配、吞吐、P99 与卸载后的存活类型。强制后端不支持的情况必须在网络发送前确定。

## 4.1 设计依据

- [samples/SchemaModes/README.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/samples/SchemaModes/README.md)
- [src/SharpLink.DynamicClient/SharpLinkDynamicClient.Streams.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.DynamicClient/SharpLinkDynamicClient.Streams.cs)
- [src/SharpLink.DynamicClient.Emit/Codec.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.DynamicClient.Emit/Codec.cs)
