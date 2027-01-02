# QUIC 多会话回环

仓库根目录执行 `dotnet run -c Release --project samples/Quic`。示例在系统分配的本机 UDP 端口上监听，以一条 QUIC 连接承载两个独立会话。关闭一个会话后另一个仍可调用。预期依次输出 42 和 21。

独立复制本目录时只需还原 `SharpLink.Transport.Quic` 和它的传递依赖。确认系统支持 MsQuic 与 TLS 1.3。缺少支持时示例返回 2。Linux 需要在运行应用的宿主或容器内安装 libmsquic。

示例为 localhost 临时签发证书，在拨号端将本次根证书设为唯一信任根，保留主机名验证。应用层显式允许匿名，仅用于本机测试。生产部署请提供受信服务器证书与对应主机名，再为 Node 配置身份认证与服务暴露策略。证书由调用方持有，生命周期须覆盖两个节点。

传输使用 `sharplink-v4` ALPN，每个会话占用一个双向 QUIC 流。默认每个拨号端最多一个物理连接，每条连接最多 64 个会话，打开预算 10 秒。使用 `QuicTransportOptions` 调整这些限制。更多验证见 [SharpLink.QuicTests](../../test/SharpLink.QuicTests/Program.cs)。
