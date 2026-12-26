# 集中构建目录试用

默认仍由项目使用本地 bin 和 obj。集中模式要求可执行的 python3。Linux 和 macOS 上环境变量须严格写成 `SharpLinkBuildRoot`。试用时在仓库根目录执行以下命令。每个并行任务各执行一次 init，并在同一个 Shell 内保留环境变量，直到完成所有读取产物的步骤。

~~~bash
SharpLinkBuildRoot="$(python3 eng/build_layout.py init)"
export SharpLinkBuildRoot
tree="$(python3 eng/build_layout.py tree)"
dotnet restore Sharplink.slnx
dotnet build Sharplink.slnx -c Release --no-restore
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj \
  -c Release --no-build --results-directory "$tree/evidence/unit"
dotnet pack Sharplink.slnx -c Release --no-build -o "$tree/packages/feed"
bash eng/verify-packages.sh "$tree/packages/feed"
python3 eng/build_layout.py bin test/SharpLink.Benchmarks
python3 eng/build_layout.py obj src/SharpLink.Runtime
~~~

init 在系统临时目录创建独占的绝对路径。可用 init --parent 指向已有的外部目录。避免把根目录放在源码树中，或只给单条 dotnet 命令传属性。Python 和 Shell 入口从环境读取 SharpLinkBuildRoot。CI 首先在 Linux 试用，较长的路径尚未在 Windows 验证。

集中模式需要 python3。MSBuild 在还原和构建前校验 Python 与 MSBuild 选取同一分区。请使用工作树的真实绝对路径，避免符号链接别名。启用集中模式时，不能同时指定 ArtifactsPath、--artifacts-path 或 UseArtifactsOutput=true。脚本如需独立的 SDK 布局，应只在对应命令中清空 SharpLinkBuildRoot。

## 隔离与清理

在 trees-v2 下按工作树绝对路径分区。路径中的每个下划线都会转义为两个下划线，末尾另外追加单下划线开头的 `_sharplink`。即使嵌套工作树的原始路径包含 `_sharplink/bin`，它的输出也不会进入父工作树的清理范围。项目由相对路径和完整项目文件名标识。同名项目、共享目录中的不同项目、同一提交的两个工作树互相独立。

| 分区内目录 | 内容 | clean |
| --- | --- | --- |
| bin、obj、generated | SDK 输出、还原图、编译器生成文件及随输出写入的测试报告 | 删除 |
| packages | 打包结果及显式指定的 feed | 保留 |
| locks | 使用 --use-lock-file 产生的项目锁文件 | 保留 |
| publish、evidence | 通过 -o 和 --results-directory 显式指定的发布文件和测试证据 | 保留 |

SDK 负责在编译输出中追加配置、TFM 和适用的 RID。生成文件沿用中间目录的维度。NuGet 的 project.assets.json、生成的 props、targets 和锁文件属于整个项目还原图。并发执行不同 RID、配置或依赖组合的还原时，每个任务都要使用独立的 init 目录。使用 --locked-mode 前，先在同一目录准备锁文件。试用模式保持现有审计和锁定策略。

需保留的发布文件和报告请显式指定到表中的保留目录。默认 dotnet publish 的结果仍可能位于 bin 内。结束所有进程后，可清理当前工作树并重建。

~~~bash
python3 eng/build_layout.py clean
dotnet build Sharplink.slnx -c Release
unset SharpLinkBuildRoot
~~~

清理仅接受 init 创建且标记匹配的目录，拒绝重定向的路径。它会保留其他工作树和任务的输出。临时目录随宿主回收，长期证据需提前归档。

## 固定路径入口

- SDK 装包读取对应配置的 netstandard2.0 生成器、私有依赖和 notices。Benchmarks 复制对应配置和 TFM 的 DynamicServices。测试通过仅写入测试程序集的元数据定位源码和同级项目。
- feature-matrix、性能脚本、API 工具、生成程序集检查和历史回归按目标工作树解析路径。没有目录机制的旧提交继续使用项目目录，当前提交缺少输出时不会回退到旧文件。每次历史回归都给测试进程分配独立的报告目录。公共 API 证据压缩包仍使用原来的相对路径。
- PR Fast 和 Release Gate 在 artifacts/test-results 下收集单测报告。移动端、专用计量工作流、固定历史快照仍按默认布局运行。M02 和生成 ABI 混用脚本在各自进程中关闭试用模式，以保持历史源码转换和负对照约定。
- 显式 --artifacts-path、包消费者临时工程和独立 API 夹具使用各自的输出约定。项目引用 Trim 检查从实际生成器输出加载分析器。NativeAOT 试用直接发布到独立目录。

## GitHub 验证

Central build layout 工作流可在 PR 或手动触发时执行。查看上传的 stages.tsv 和 disk.tsv 可核对各阶段耗时及分区字节数。任务检查并行工作树、同名项目、增量构建、生成器和打包字节、双框架 API、锁文件、清理重建、源码残留、Trim、NativeAOT 和历史负对照。共享运行器的耗时只用于观察构建开销。
