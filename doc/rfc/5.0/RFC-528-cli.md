# RFC-528　CLI、契约导出与互操作样例

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-519](./RFC-519-schema.md) · [RFC-527](./RFC-527-packages.md)

统一列举、拉取、调用与可复现的跨进程验证。

## 从发现到固定契约

保留 `list / get / pull / call` 四个显式动作。CLI 只依赖解释型执行，默认无 Emit、无服务发布能力。名称解析与方法投影必须复用 [RFC-519](./RFC-519-schema.md)。用户能看到选中的端点、契约身份和调用形态，详细诊断只写 stderr，stdout 支持稳定的机器读取。

```sh
sharplink list localhost:5050 --auth-env SL_TOKEN
sharplink get localhost:5050 Shop.IStore --auth-env SL_TOKEN --output store.json
sharplink pull --schema store.json --output Store.cs
sharplink call localhost:5050 Shop.IStore AddAsync --json '[19,23]' --auth-env SL_TOKEN
```

`pull` 只生成可审阅的源文件。离线模式不得联网、加载目标程序集或自动运行生成的代码。只在全部布局可重建时提交输出文件。无法表示的自定义 Codec、缺失枚举、重名标识符或超限文档返回具体路径，旧文件保持原样。重新生成的声明通过相同 ABI 生成后，核对业务签名及布局；需精确程序集身份时显式拉取全程序集并检查指纹。

## 批处理与流

普通值输出一个 JSON 值。流模式逐行输出 item 与一次 terminal 记录，包含已完成计数和最终状态。`--streams` 将命名输入映射到独立枚举器。取消时停止生产者并请求终止。已输出前缀后发生错误仍返回非零退出码，不用最后一项代替成功证据。建议退出码 0 成功、2 参数或输入错误、3 目标不可用、4 远端拒绝、5 执行或流错误、6 超时、130 用户中断。

## 验收

用独立临时目录安装本次打包的工具与 SDK，运行解释、导出、编译、静态调用四步，逐项对照含大整数、字节数组和命名输入的响应。验证离线模式、stderr 隔离、输出写入中断、已有文件保持、未知契约与不可表示类型。配套 Python 和 Node.js 的 JSON-RPC 用例标明协议入口，不能将网关客户端称为完整原生 SDK。

## 4.1 设计依据

- [doc/cli.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/cli.md)
- [src/SharpLink.Cli/Program.Commands.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Cli/Program.Commands.cs)
- [src/SharpLink.Cli/ContractSource.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Cli/ContractSource.cs)
- [samples/SchemaModes/README.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/samples/SchemaModes/README.md)
