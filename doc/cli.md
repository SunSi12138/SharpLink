# 用 sharplink 审查契约和调试 RPC

`SharpLink.Cli` 是 .NET 10 工具。它通过原生 TCP 会话读取已授权的纯数据 Schema。拉取过程不接收程序集，也不在工具进程中编译或运行远端代码。

```sh
dotnet tool install --global SharpLink.Cli --version 5.0.0
sharplink --help
```

## 开放只读自省

契约声明 `[RpcContract, SharpLinkDiscoverable]`，由 SDK 生成 Schema。以下示例中 `verifier` 负责验证客户端凭据，认证结果需要包含 `schema.read` 权限。

```csharp
await using var node = SharpLinkNode.CreateBuilder()
    .ListenTcp("shop", IPAddress.Loopback, 5050)
    .Authenticate("shop", verifier)
    .AllowDiscovery("shop").Build();
await using var registration = await node.CreateServiceAsync<ICalculator>(
    new Calculator(), Expose.On("shop").RequireScope("schema.read"));
await node.StartAsync();
```

命令接受主机名、IPv4 或方括号包裹的 IPv6 地址。下列示例使用本机回环地址。访问 TLS 端点时添加 `--tls rpc.example.com`，主机名用于证书校验。未指定 `--tls` 时连接使用明文 TCP。请让凭据管理器设置 `SL_TOKEN`，工具将该变量的值按 UTF-8 发送给服务端认证器。

```sh
sharplink list 127.0.0.1:5050 --auth-env SL_TOKEN
sharplink get 127.0.0.1:5050 Shop.ICalculator --auth-env SL_TOKEN --output schema.json
sharplink pull --schema schema.json --output Calculator.cs
```

`list` 输出 JSON 数组，其中 `contractId` 为十进制字符串，避免 JavaScript 丢失 64 位整数精度。后续命令接受完整契约名、唯一短名或该 ID。已知非零 ID 时，`get`、单契约 `pull` 和 `call` 直接查询该契约。即使完整目录超过服务端的 `MaxSchemaListBytes`，已授权的单份查询仍然可用。`pull --assembly` 始终需要完整目录。`get` 输出经过校验的 UTF-8 JSON，保留 64 位数字的精度。离线拉取可直接读取该文件。

CLI 通过 5.0 Node 连接 Protocol v4，使用空的本地契约目录。解释执行复用 Schema 客户端的解析、投影与指纹校验。匿名连接和凭据连接都只允许 CLI 发起调用，不接受反向调用，也不发布本地服务。远端授权可以在获取文档后变化，绑定与调用仍会重新检查权限。

## 连接严格可移植端点

使用 `--portable-only` 在握手时要求 [PortableOnly](portable-wire-profile.md)。服务端也可配置 `RequirePortableWireProfile("shop")`。任一端要求后，双方都会限制可见契约以及可绑定的路由。协商失败时不会降级重试。离线 `pull --schema` 不接受此开关。

```sh
sharplink list 127.0.0.1:5050 --portable-only --auth-env SL_TOKEN
sharplink get 127.0.0.1:5050 Shop.ICalculator --portable-only --auth-env SL_TOKEN
sharplink pull 127.0.0.1:5050 Shop.ICalculator --portable-only --auth-env SL_TOKEN --output Calculator.cs
sharplink call 127.0.0.1:5050 Shop.ICalculator AddAsync --portable-only --auth-env SL_TOKEN --json '[19,23]'
```

发现和拉取仍按服务端自省授权返回描述。严格模式下，`call` 会先检查整个契约，服务端还会在分配路由前核对生成器提供的可移植性标记。即使目标方法只收发整数，契约中另一个方法使用扩展类型也会阻止调用。

## 生成引用程序集

要重建原程序集身份，可直接拉取指定契约所属的完整程序集。

```sh
sharplink pull 127.0.0.1:5050 Shop.ICalculator --assembly --auth-env SL_TOKEN --output Contracts.cs
```

工具依次检查各方法的声明顺序、类型、字段编号、编码布局、契约及方法 ID 和方法签名。它合并相同 DTO 声明，并对照服务端公告的程序集指纹检查完整性。若有未公开的契约、灰度切换造成元数据变化，或无法复原布局，命令返回失败。省略 `--assembly` 时只生成指定契约及其可达 DTO，仍会校验方法签名，但单个契约不能保证重现整个程序集的指纹。

审查并提交生成的 `.cs` 文件。将文件放入引用同版本 `SharpLink.Sdk` 的独立契约项目，设置 `AssemblyName` 与文件头中的原程序集名一致，再通过正常的 `dotnet build` 生成代理和编解码器。生成的接口不主动开启自省。工具统一使用 `ValueTask` 表达非流式异步返回值，保留方法的取消、幂等、单向和超时语义。服务端上下文注入参数不属于请求载荷。

当前支持 ASCII 标识符、常规整数和浮点数、布尔值、字符串、Guid、DateTime、[PortableTimestamp 和 PortableUuid](portable-scalars.md)、具有完整声明的整数枚举、可空值、数组、List、Memory、ReadOnlyMemory、ImmutableArray、字符串键字典及带编号字段的原生 DTO。对不能证实布局一致的类型会停止生成，包括缺少枚举成员定义的枚举、不透明的 SharpPack 格式化器、联合类型、自定义编解码器和直接内存布局。默认限制为每份 Schema 256 KiB，生成源码合计 1 MiB。

使用 `pull --assembly --verbose` 时，标准错误会显示所选契约 ID 和程序集指纹。获取、解析或合并某份文档失败时，错误行显示本次查询的契约 ID，可能与所选契约不同。例如，`Check types[3].` 指向该文档的第四个类型，`Check $.` 指向整份文档。若同时提示源码上限，表示加入该文档会使源码总量超限。若列表查询与文档读取之间的目录修订发生变化，工具会提示 `Check catalogRevision.`，即使契约本身没有变化，也请重新拉取。`Check publisherEpoch.` 表示发布节点的代次发生变化。`Check assemblyHash.` 带有契约 ID 时表示该契约的程序集指纹在查询期间发生变化，或文档内的指纹与查询结果不符。最终指纹校验失败时，错误行不附契约 ID，请检查是否有未公开的契约或版本变化。

参数名可以使用 `file`、`record`、`required` 等 C# 上下文关键字。`pull` 会把这些普通参数和流参数写成 `@file`、`@record`、`@required`，Schema 中的原名保持不变。其他不支持的标识符仍会使生成失败。

对于由官方 SharpPack 适配器生成独立格式化器的顺序类，工具还会依据字段名、顺序、类型和原程序集名重新计算格式化器签名。支持其中的字符串、标量可空值、数组和字符串键字典。请在消费项目中同时引用同版本的 `SharpLink.Serializer.SharpPack`。无法根据这些元数据核验的自定义布局会停止生成。

### 枚举声明

生成器提供的 `enums` 表以类型索引关联枚举。成员值用十进制字符串记录，可准确保留 `ulong.MaxValue` 与同值别名。业务调用使用底层整数。无法获得完整成员声明时，`pull` 会拒绝生成该类型。

## 调试调用

```sh
sharplink call 127.0.0.1:5050 Shop.ICalculator AddAsync --json '[19,23]' --auth-env SL_TOKEN
sharplink call 127.0.0.1:5050 Shop.ICalculator SumAsync --json '{"offset":2}' --streams '{"rows":[18,22]}' --auth-env SL_TOKEN
sharplink call 127.0.0.1:5050 Shop.ICalculator RepeatAsync --streams '{"rows":[17,25]}' --auth-env SL_TOKEN
```

`--json` 接受按声明顺序排列的数组或按参数名索引的对象，只包括普通参数。使用 `--streams` 按流参数名提供 JSON 数组。两者都使用 Schema 中的参数原名，例如 `file`，不要加 C# 的 `@` 前缀。单向和无返回值调用输出 `null`。服务端流和双工流逐行输出 JSON，最后一行汇报已完成的项数与状态。例如：

```jsonl
{"type":"item","seq":0,"data":17}
{"type":"item","seq":1,"data":25}
{"type":"terminal","count":2,"status":"ok"}
```

终态 `ok` 对应退出码 0，`timeout` 对应 6，`cancelled` 对应用户中断 130，其他失败为 `error`。消费脚本应同时核对最终 `status`、项数和退出码。流在输出部分数据后仍可能失败。调用会执行服务方法，请确认其业务影响。添加 `--verbose` 可以在标准错误上查看端点及调用的契约 ID、程序集指纹和方法形态。标准输出只包含业务数据或拉取的源码。诊断不会回显凭据、参数或远端异常消息。

默认超时 30 秒。可通过 `--timeout` 指定 1 到 86400 秒。`get` 与 `pull` 使用同目录临时文件，在完整校验和写入成功后移动到 `--output` 指定的位置。替换已有文件需要 `--force`。离线 `pull --schema` 仅读取本地文档，不打开连接或加载目标程序集。

| 退出码 | 说明 |
| --- | --- |
| 0 | 成功 |
| 2 | 参数、输入或契约无法表示 |
| 3 | 目标不可用或连接中断 |
| 4 | 认证、授权、查询或绑定被拒绝 |
| 5 | 执行、流或写入失败 |
| 6 | 超时 |
| 130 | 用户中断 |

## 在 CI 独立验收工具

先按常规流程还原项目并将同一提交构建的库包保存在 `artifacts/nuget`，确保已安装仓库指定的 SDK 和 .NET 10 运行时及目标包。工具独立输出到空的 `artifacts/cli`，默认解决方案打包会跳过它。

```sh
sha=$(git rev-parse HEAD)
dotnet pack src/SharpLink.Cli/SharpLink.Cli.csproj -c Release --no-restore -o artifacts/cli \
  -p:PackSharpLinkCli=true -p:RepositoryCommit="$sha"
python3 -m unittest discover -s eng/tests -p 'test_verify_cli_package.py'
python3 eng/verify-cli-package.py artifacts/cli --commit "$sha" --libraries artifacts/nuget
python3 -B samples/SchemaModes/run.py --libraries artifacts/nuget --tools artifacts/cli
```

使用预发布版本时，给验证器加上 `--version` 并传入实际包版本。跨任务传递产物时，使用 `--sha256` 对照独立可信构建清单里的摘要。仓库提交号是包内声明，仅凭该字段无法证明来源。对未信任的产物先用 `--inspect-only` 检查归档，完整验证会安装并执行工具及 SDK 分析器。

完整验证在临时目录创建只含候选工具的本地源，使用独立 NuGet 缓存安装并比对已安装版本、命令和入口文件。它还会比对随工具分发的七个 SharpLink 运行库与同批库包的内容，从 SDK 包直接读取生成器和依赖，用相同程序集名分别编译原契约和离线拉取的源码，并核对两次生成的程序集指纹。验证契约覆盖小型对象、含数组的订单、二进制载荷和枚举。成功标记为 `CLI_PACKAGE_OFFLINE_PASS`。


[跨进程集成测试](../test/SharpLink.IntegrationTests/SharpLinkCliRoundTripTests.cs) 还会从经过认证的回环 TCP 端点拉取源码，在独立的 .NET 10 项目中编译，然后用新代理调用服务。它逐项检查三个 DTO 的返回值，包括十个字符串和 4 KiB 二进制数据，并验证无符号 64 位枚举和 SharpPack 顺序类的往返结果。
