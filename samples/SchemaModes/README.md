# 用同一份 Schema 调用一个服务

这个例子用同一个要求认证的本机 TCP 服务对照六条调用路径。服务只发布 [IStore 的数据描述](Contract.cs)，不分发程序集、源码或脚本。

| 调用路径 | 客户端如何获得类型 | 示例代码 |
|---|---|---|
| CLI 调试 | 安装本批次 CLI，按唯一短名调用大整数、字节数组和两个命名输入的双工方法 | [run.py](run.py) |
| 手写基线 | SDK 从手写契约生成代理，在服务端进程内通过 TCP 调用 | [Host.cs](Host.cs)、[Typed.cs](Typed.cs) |
| Mode 1 | CLI 获取描述并在本地生成契约，独立项目用 SDK 编译同一份调用代码 | [Pulled.cs](Pulled.cs)、[Typed.cs](Typed.cs) |
| Mode 2a | 运行时发现契约，以 `JsonNode` 构造参数 | [Interpreted.cs](Interpreted.cs) |
| Mode 2b | 运行时发现契约，以 UTF-8 JSON 构造参数 | [Interpreted.cs](Interpreted.cs) |
| Mode 3 | 在 JIT 客户端为完整契约生成本地 DTO 和编解码器 | [Emitted.cs](Emitted.cs) |

所有调用都使用原生 RPC。Mode 2 和 Mode 3 分别只直接引用 `SharpLink.DynamicClient` 和 `SharpLink.DynamicClient.Emit`，均不引用业务契约程序集。它们各自在独立进程中[发现服务并核对描述和指纹](Discovery.cs)。

## 运行

需要 Python 3.10 或更高版本、仓库 `global.json` 指定的 .NET SDK 和 .NET 10 运行时。请在仓库根目录执行。已有本次构建的库包和工具包时，只需最后一条命令。

```sh
dotnet pack Sharplink.slnx -c Release -o artifacts/nuget
dotnet pack src/SharpLink.Cli/SharpLink.Cli.csproj -c Release -p:PackSharpLinkCli=true -o artifacts/cli
python3 -B samples/SchemaModes/run.py
```

Windows 可用 `py -3.12 -B samples/SchemaModes/run.py`。可传 `--libraries 目录` 和 `--tools 目录` 选择同版本库包与工具包，`--sha256 摘要` 核对工具包。默认构建 net10.0 示例，传 `--framework net11.0` 可切换示例目标框架。CLI 始终使用 .NET 10。

脚本在独立临时目录安装本批次工具和 NuGet 包，通过 nuget.org 还原外部依赖。它只监听回环地址的随机端口，为本次调用生成认证令牌，通过环境变量交给客户端。结束后服务退出并清理项目和工具。

正常结束时，五种 .NET 调用方式的契约所有者指纹相同，服务端统计为 `Tiny=11, Order=10, Bulk=11, Product=1`，另有 3 次正常的双工请求和 3 次终态检查。五条 .NET 路径都用[两组不同输入](Inputs.cs)逐字段校验结果，包含超过 53 位的整数、嵌套地址、10 项字符串列表和带嵌套元数据的 4096 字节载荷。服务端修改时间戳、地址和元数据，并反转列表与字节序列。

## 验证中断和退出码

脚本调用 `ProbeAsync` 时，每路提供两项。服务只读取各路第一项，依次返回 `19` 和 `17`，使两路上传仍在等待下一次读取。脚本检查每次调用的完整 stdout，要求这两项后面只有一条 `count=2` 的终态记录。它还检查 `--verbose` 在 stderr 上报告两路上传各自只取一项便取消退出。服务端独立核对超时和中断两次调用的取消令牌。

| 调用结束原因 | 终态 | 退出码 |
|---|---|---|
| 两路输入全部完成（`CombineAsync`，共 4 项） | `ok` | 0 |
| 服务抛出 `DataLoss` | `error` | 5 |
| `--timeout 5` 到期 | `timeout` | 6 |
| 读到完整前缀后向工具进程发送中断 | `cancelled` | 130 |

POSIX 下只向工具进程发送 SIGINT。Windows 下使用独立进程组和 Ctrl+Break，无控制台时尝试临时分配一个。无法发送信号、30 秒内没有前缀、信号发出后 15 秒内进程未退出都会使检查失败。脚本还验证错误的输入流名称、未监听的端口和未知契约分别返回 2、3、4，且 stdout 为空。

## 复用调用方式

脚本内部对已安装的 `sharplink` 执行下列命令获取契约。手动使用时请设置自己的 `endpoint`（如 `127.0.0.1:5000`），通过 `SCHEMA_MODES_TOKEN` 提供该服务的认证令牌，并按需替换契约名。

```sh
sharplink get "$endpoint" SchemaModes.IStore --auth-env SCHEMA_MODES_TOKEN --output schema.json
sharplink pull --schema schema.json --output Contract.cs
```

示例先逐字节核对 CLI 获取的规范化 Schema 和本机手写契约生成的描述，再运行离线 `pull`。新项目仅使用本地生成的 `Contract.cs`，将程序集名设为原来的 `SchemaModes.Contracts`，并核对重新计算的程序集指纹。连接自己的服务时，请在编译前审阅生成的声明。跨主机使用认证时应配置 TLS。

`ProductAsync` 返回含可空库存和标签字典的对象。示例通过完整的 [Emit 客户端](../../doc/dynamic-client-emit.md) 调用一次，检查结果的两个槽，再将同一结果按原生布局编码，交给解释器逐字段核对。服务端计数可检测重复请求。
