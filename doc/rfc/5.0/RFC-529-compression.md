# RFC-529　请求、响应与压缩提供程序

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-507](./RFC-507-wire.md) · [RFC-512](./RFC-512-control-plane.md)

按发送方向统一协商、更新和容量核算，保留可选 Zstd。

## 每笔调用有两个独立发送决策

4.1 分别维护请求发送、响应压缩偏好、服务端响应策略和接收解码限额。5.0 按当前消息的发送方和接收方表达这些选择。Listener 发起的反调和 Dialer 发起的普通请求使用同一逻辑。提供者注册在上下文构建时冻结，具体可用线配置在会话内协商，没有交集时使用未压缩载荷或拒绝必需能力。

| 信息 | 时点与所有者 |
|---|---|
| 提供者、格式标识、版本 | Context 构建后只读，Zstd 包按需安装 |
| 可解码配置与帧上限 | Session 协商，不能热插入未协商格式 |
| 响应偏好 | 接收方带修订发送，发送方确认后仅作用于后续选择 |
| 阈值、最小节省量 | 本地物理尝试捕获，编码后再检查实际收益 |
| 解码并行、压缩字节、展开字节 | 接收 Node 的独立容量账 |

## 编码和回收

首轮沿用 4.1 的候选阈值，载荷至少 1024 B、至少节省 64 B 且节省比例不少于 5%，评测时计入额外线头。发送端在首次提交前可以选用原始数据，提交后不得改编码重发。控制帧和协商本身禁用业务压缩。用同一条流的每个已声明可独立编码的项作选择单位，保持项序与信用单位。

接收时先验证协商配置和展开长度，再申请展开预算。解码等待期间保留压缩载荷预算，成功后分阶段归还；解码器失败、取消或字节数不符必须清理两份账。原始载荷上限和线长度上限各自检查。等待解码的工作不得阻塞控制消息。提供者故障不得触发用另一格式猜测解码。

## 验收

覆盖阈值两侧、无提供者、只单向获准、偏好消息乱序、响应更新时的长流、不可压缩数据、展开额度不足和插件停止。对正反调用交换相同数据，分别记录网络字节、CPU、分配和尾延迟。所有错误路径要断言解码名额与缓冲归零。

## 4.1 设计依据

- [src/SharpLink.Runtime/Compression/CompressionSendPolicyState.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/Compression/CompressionSendPolicyState.cs)
- [src/SharpLink.Runtime/RpcSession.ResponseCompressionPreference.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/RpcSession.ResponseCompressionPreference.cs)
- [src/SharpLink.Compression.Zstd/SharpLinkZstdCompressionProvider.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Compression.Zstd/SharpLinkZstdCompressionProvider.cs)
