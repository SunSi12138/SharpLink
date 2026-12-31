# 用 sharplink 审查契约和调试 RPC

`SharpLink.Cli` 是 .NET 10 工具。它通过原生 TCP 会话读取已授权的纯数据 Schema。拉取过程不接收程序集，也不在工具进程中编译或运行远端代码。

```sh
dotnet tool install --global SharpLink.Cli --version 5.0.0
sharplink --help
```

## 开放只读自省

契约需要同时声明 `[RpcContract]` 和 `[SharpLinkDiscoverable]`，并通过 `SharpLink.Sdk` 的生成器编译。服务端还需注册服务、启用认证并显式开放契约。下面的代码假定应用已经为 `builder` 配置了身份认证器和服务。

```csharp
builder.RequireAuthentication()
    .EnableSchemaIntrospection(options =>
    {
        options.Allow<ICalculator>();
        options.Authorize = identity => identity.HasScope("schema.read");
    });
```

命令接受 IPv4 或方括号包裹的 IPv6 地址。下列示例使用本机回环地址。访问 TLS 端点时添加 `--tls rpc.example.com`，主机名用于证书校验。未指定 `--tls` 时连接使用明文 TCP。请让凭据管理器设置 `SL_TOKEN`，工具将该变量的值按 UTF-8 发送给服务端认证器。

```sh
sharplink list 127.0.0.1:5050 --auth-env SL_TOKEN
sharplink get 127.0.0.1:5050 Shop.ICalculator --auth-env SL_TOKEN --output schema.json
sharplink pull --schema schema.json --output Calculator.cs
```

`list` 输出 JSON 数组，其中 `contractId` 为十进制字符串，避免 JavaScript 丢失 64 位整数精度。后续命令接受完整契约名或该 ID。已知非零 ID 时，`get`、单契约 `pull` 和 `call` 直接查询该契约。即使完整目录超过服务端的 `MaxContracts`，已授权的单份查询仍然可用。`pull --assembly` 始终需要完整目录。`get` 输出经过校验的 UTF-8 JSON，保留 64 位数字的精度。离线拉取可直接读取该文件。

4.1 CLI 默认可与 4.0 服务端握手。获得自省授权后，`list`、`get` 和在线 `pull` 可读取相应的目录或文档。`call` 还需要在独立 Schema 通道上完成[严格指纹绑定](protocol-v3.md#严格指纹绑定)，请先将目标服务端升级到 4.1。

## 连接严格可移植端点

服务端设置 `RequirePortableWireProfile = true` 时，在每条联网命令中加上 `--portable-only`。该开关要求在握手时协商 [PortableOnly](portable-wire-profile.md)，即使只查询目录也需要 4.1 服务端。协商失败时不会降级重试。离线的 `pull --schema` 不接受此开关。

```sh
sharplink list 127.0.0.1:5050 --portable-only --auth-env SL_TOKEN
sharplink get 127.0.0.1:5050 Shop.ICalculator --portable-only --auth-env SL_TOKEN
sharplink pull 127.0.0.1:5050 Shop.ICalculator --portable-only --auth-env SL_TOKEN --output Calculator.cs
sharplink call 127.0.0.1:5050 Shop.ICalculator AddAsync --portable-only --auth-env SL_TOKEN --json '[19,23]'
```

发现和拉取仍按服务端自省授权返回描述。目录中可见的契约可能含有扩展类型。严格模式下，`call` 会先检查整个契约，服务端还会在分配路由前核对生成器提供的可移植性标记。即使目标方法只收发整数，契约中另一个方法使用扩展类型也会阻止调用。

## 生成引用程序集

要重建原程序集身份，可直接拉取指定契约所属的完整程序集。

```sh
sharplink pull 127.0.0.1:5050 Shop.ICalculator --assembly --auth-env SL_TOKEN --output Contracts.cs
```

工具依次检查各方法的声明顺序、类型、字段编号、编码布局、契约及方法 ID 和方法签名。它合并相同 DTO 声明，并对照服务端公告的程序集指纹检查完整性。若有未公开的契约、灰度切换造成元数据变化，或无法复原布局，命令返回失败。省略 `--assembly` 时只生成指定契约及其可达 DTO，仍会校验方法签名，但单个契约不能保证重现整个程序集的指纹。

审查并提交生成的 `.cs` 文件。将文件放入引用同版本 `SharpLink.Sdk` 的独立契约项目，设置 `AssemblyName` 与文件头中的原程序集名一致，再通过正常的 `dotnet build` 生成代理和编解码器。生成的接口不主动开启自省。工具统一使用 `ValueTask` 表达非流式异步返回值，保留方法的取消、幂等、单向和超时语义。服务端上下文注入参数不属于请求载荷。

当前支持 ASCII 标识符、常规整数和浮点数、布尔值、字符串、Guid、DateTime、[PortableTimestamp 和 PortableUuid](portable-scalars.md)、具有完整声明的整数枚举、可空值、数组、List、Memory、ReadOnlyMemory、ImmutableArray、字符串键字典及带编号字段的原生 DTO。对不能证实布局一致的类型会停止生成，包括缺少枚举成员定义的枚举、不透明的 SharpPack 格式化器、联合类型、自定义编解码器和直接内存布局。默认限制为每份 Schema 256 KiB，生成源码合计 1 MiB。

参数名可以使用 `file`、`record`、`required` 等 C# 上下文关键字。`pull` 会把这些普通参数和流参数写成 `@file`、`@record`、`@required`，Schema 中的原名保持不变。其他不支持的标识符仍会使生成失败。

对于由官方 SharpPack 适配器生成独立格式化器的顺序类，工具还会依据字段名、顺序、类型和原程序集名重新计算格式化器签名。支持其中的字符串、标量可空值、数组和字符串键字典。请在消费项目中同时引用同版本的 `SharpLink.Serializer.SharpPack`。无法根据这些元数据核验的自定义布局会停止生成。

### 枚举与旧版端点

4.1 的原生客户端和服务端在握手时协商可选能力 `SchemaEnumMembers`（位 14）。双方都支持时，新生成器可在 Schema 中提供 `enums` 表，每项关联一个类型索引。成员包含名称和标准十进制字符串，可准确保留 `ulong.MaxValue` 和同值别名。CLI 校验名称、数值范围和原始方法签名后才写入声明。业务调用中的枚举仍按底层整数传送。

旧版端点继续使用原格式。旧生成器或未协商该能力的连接会省略枚举声明。如果增加成员会超过服务端的 `MaxSchemaBytes`、协商帧上限或发送队列的单帧容量，服务端会回退到完整的旧格式文档。若 4.1 服务端返回旧格式文档且严格指纹绑定成功，`call` 仍可按整数传入枚举值。缺少枚举声明时，涉及该枚举的 `pull` 会拒绝生成。两种格式都放不下时，服务端返回 `ResourceExhausted`。`call` 也需要先读取 Schema，即使指定契约 ID 也无法调用。需要重建原始枚举时，请用新版 SDK 重新生成契约并确认双方已升级。

## 调试调用

```sh
sharplink call 127.0.0.1:5050 Shop.ICalculator AddAsync --json '[19,23]' --auth-env SL_TOKEN
sharplink call 127.0.0.1:5050 Shop.ICalculator SumAsync --json '{"offset":2}' --streams '{"rows":[18,22]}' --auth-env SL_TOKEN
sharplink call 127.0.0.1:5050 Shop.ICalculator RepeatAsync --streams '{"rows":[17,25]}' --auth-env SL_TOKEN
```

`--json` 接受按声明顺序排列的数组或按参数名索引的对象，只包括普通参数。使用 `--streams` 按流参数名提供 JSON 数组。两者都使用 Schema 中的参数原名，例如 `file`，不要加 C# 的 `@` 前缀。单向和无返回值调用输出 `null`，服务端流和双工流每行输出一个 JSON 值。调用会执行真实服务方法，请先确认其业务影响。

命令默认写入标准输出。`get` 和 `pull` 的 `--output` 只使用本地指定的路径，已有文件需要显式指定 `--force` 才能替换。默认超时 30 秒，可通过 `--timeout` 设置 1 至 86400 秒。成功返回 0，运行失败返回 1，参数错误返回 2，用户取消返回 130。

## 在 CI 独立验收工具

先按常规流程还原项目并将同一提交构建的库包保存在 `artifacts/nuget`，确保已安装仓库指定的 SDK 和 .NET 10 运行时及目标包。工具独立输出到空的 `artifacts/cli`，默认解决方案打包会跳过它。

```sh
sha=$(git rev-parse HEAD)
dotnet pack src/SharpLink.Cli/SharpLink.Cli.csproj -c Release --no-restore -o artifacts/cli \
  -p:PackSharpLinkCli=true -p:RepositoryCommit="$sha"
python3 -m unittest discover -s eng/tests -p 'test_verify_cli_package.py'
python3 eng/verify-cli-package.py artifacts/cli --commit "$sha" --libraries artifacts/nuget
```

使用预发布版本时，给验证器加上 `--version` 并传入实际包版本。跨任务传递产物时，使用 `--sha256` 对照独立可信构建清单里的摘要。仓库提交号是包内声明，仅凭该字段无法证明来源。对未信任的产物先用 `--inspect-only` 检查归档，完整验证会安装并执行工具及 SDK 分析器。

完整验证在临时目录创建只含候选工具的本地源，使用独立 NuGet 缓存安装并比对已安装版本、命令和入口文件。它还会比对随工具分发的五个 SharpLink 运行库与同批库包的内容，从 SDK 包直接读取生成器和依赖，用相同程序集名分别编译原契约和离线拉取的源码，并核对两次生成的程序集指纹。验证契约覆盖小型对象、含数组的订单、二进制载荷和枚举。成功标记为 `CLI_PACKAGE_OFFLINE_PASS`。


[跨进程集成测试](../test/SharpLink.IntegrationTests/SharpLinkCliRoundTripTests.cs) 还会从经过认证的回环 TCP 端点拉取源码，在独立的 .NET 10 项目中编译，然后用新代理调用服务。它逐项检查三个 DTO 的返回值，包括十个字符串和 4 KiB 二进制数据，并验证无符号 64 位枚举和 SharpPack 顺序类的往返结果。
