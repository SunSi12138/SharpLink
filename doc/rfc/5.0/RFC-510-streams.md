# RFC-510　流的所有权、信用与终止

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-509](./RFC-509-calls.md)

对齐命名输入、输出、双工、单向上传的半关闭和物理清理规则。

## 用一套状态机表达五种调用形态

每条流由 `(SessionId, Origin, RequestId, StreamId)` 唯一定位。流参数用契约槽确定身份，不按枚举器启动先后编号。每个输入独立半关闭，输出和调用终态各有唯一所有者。发送端每个流只有一个生产所有者，接收端同一时间只允许一个读取者。

| 形态 | 请求者发送 | 请求者接收 | 完成约束 |
|---|---|---|---|
| Unary | 头与参数 | 结果或错误 | 一次有效响应 |
| OneWay | 头、可选多路输入 | 无业务响应 | 本端已提交并完成输入生产，无远端成功保证 |
| ClientStream | 参数加命名输入 | 单个结果 | 可提前响应，同时停止剩余输入 |
| ServerStream | 头与参数 | 输出项、尾部 | 末项不等于成功结束 |
| Duplex | 命名输入 | 并行输出 | 任一输入结束不关闭其他方向 |

## 信用、完成和取消

1. 建立流时分配有界接收槽，按每流项数与会话字节双重限额开放信用。接收者消费或明确丢弃并释放缓冲后才能返还。初始零信用的流要有独立下发信用的路径。
2. 已预留尚未发送的项在取消或编码失败时退还本地预留。已提交的项等待接收方消费，不允许重复返还。End 与错误尾不消耗数据信用，必须排在此前所有已提交项之后。
3. 方法提前返回时停止未读输入，通知远端停止生产。终态已对用户可见后仍要处理迟到项和物理尾部，直到终止确认或会话关闭。对不响应取消的用户枚举器只请求一次释放，等待真正完成后才归还服务租约。
4. 放弃输出枚举会终止这次调用，其他调用继续运行。客户端输入完结只表达写半关闭。绑定、代次、剩余期限在整条调用内固定。禁止在后台无界读取输入来消除相互等待。

## 反例与验收

以窗口 1 启动命名输入 a、b 和输出 c。a 先结束，c 先返一项，b 在接收方处理 c 时继续，三者互不等待无关流的额度。测试零项、单项超限、最后一次信用与取消同拍、慢消费者、显式半关闭、服务退役中长流和连接中断。断言每流恰好一个终态，项顺序完整，所有计数回到基线。静态、解释、Emit 和网关适配器复用这组事件轨迹。

## 4.1 设计依据

- [doc/call-stream-ownership.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/call-stream-ownership.md)
- [doc/terminal-stream-credit.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/terminal-stream-credit.md)
- [doc/output-stream-physical-lifetime.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/output-stream-physical-lifetime.md)
- [test/SharpLink.IntegrationTests/DirectionalCreditIntegrationTests.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/DirectionalCreditIntegrationTests.cs)
