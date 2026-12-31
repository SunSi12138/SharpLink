# RFC-524　传输能力、TCP 与本机 IPC

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-502](./RFC-502-runtime-context.md)

把物理连接、会话载体和读写能力分开，统一各传输的生命周期。

## 一个传输可以交付多个会话

4.1 的 TCP、命名管道、UDS、匿名管道和共享内存都能向运行时提供有序数据。QUIC 实验表明“一个操作系统连接就是一个 Peer”过于严格。5.0 将监听与拨号、物理资源所有权、有序会话载体、编解码四层分开。传输层不执行服务绑定或业务重试。

| 抽象 | 对上承诺 | 结束时的责任 |
|---|---|---|
| Listener / Dialer | 接受或打开载体，受统一截止时间控制 | 取消未交付工作，不夺回已转移的载体 |
| PhysicalOwner | 持有 socket、管道句柄、映射或 QUIC 父连接 | 最后一个引用退出后释放，故障通知所有受影响载体 |
| SessionTransport | 有序读取、写入、刷新、终止 | 终止唤醒挂起操作并归还租约 |
| 可选能力 | 向量写、半关闭、分段租用或批量提交 | 不支持时用等价基础路径或明确拒绝必需能力 |

## 行为一致性

TCP/TLS、UDS 和 NamedPipe 以单载体实现。匿名管道明确标记句柄移交完成点。共享内存用有界段租约，只有消费者确认结束读取后才复用段。跨进程引用不能随本地请求取消直接释放。替换会话时新旧载体分别持有自身的物理引用。

提交批次前统一校验大小。向量写只在最后一段完成后返还全部缓冲，取消导致写入状态未知时不重发。Flush 表示本地交付，不能当作对端执行回执。零拷贝仅限消费期间有效的切片。需要跨异步边界保存时附带显式租约或复制。传输不具备半关闭能力时，先完成协议排空再关载体。

## 验收

使用同一套 transport contract tests 覆盖每一种可用后端。逐字节拆分帧头、跨段读、部分刷新、并发写取消、对端退出、关闭监听器后已接入会话继续响应、提前释放、重复 Dispose。可选操作系统能力标为 Unsupported 并报告原因。回环同进程和独立进程分别列出；不能用 TCP 代替缺失平台的 IPC 验证。

## 4.1 设计依据

- [src/SharpLink.Abstractions/ITransportConnection.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/ITransportConnection.cs)
- [src/SharpLink.Abstractions/TransportCapabilities.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/TransportCapabilities.cs)
- [doc/transports.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/transports.md)
- [doc/shared-memory-segment-pool.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/shared-memory-segment-pool.md)
