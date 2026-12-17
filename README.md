# CodeTree

CodeTree 是一个 C# 工程分析工具：用真实的 `dotnet build` 收集编译诊断，用 Roslyn 语义模型建立调用图，再叠加 git diff、影响范围、测试映射与 review 状态。它可以作为 WPF 图形工具使用，也可以通过 CLI 或 DeepSeek Harness 插件提供给 AI 模型调用。

> 核心理念：**让编译器做机械诊断，把结构化事实交给 AI/人查阅**，而不是让模型翻阅大量代码去猜调用关系和编译错误。

## 特性

- **编译诊断**：真实运行 `dotnet build`，把错误/警告按文件、行列挂到函数、类型或项目节点。
- **Roslyn 语义调用图**：
  - `exact`：非虚/非接口调用、构造、静态调用，精确到重载与类型；
  - `possible`：接口/虚方法分派，以及方法组转委托（事件订阅、回调、赋值等）；
  - 每条边保存调用点行列；未连边调用按“外部库 / 委托调用 / 其它”分类并保留明细。
- **改动影响**：支持 `HEAD`、`--base <git-ref>`（PR 级对比）、重命名检测、未跟踪文件；改动行区间映射到函数，计算“确定受影响”和“可能受影响”的叶子。
- **测试映射**：按测试项目名/测试特性识别测试叶子，从受影响叶子反向查找相关测试（静态调用图口径）。
- **结构与指标**：类型/函数扇入扇出热点、跨类型依赖、类型/项目循环依赖、死代码候选（启发式）、未解析调用 Top。
- **Review 状态**：按 Roslyn 文档注释 ID（`docId`）持久化 `<root>/.codetree/review.json`，支持已审/备注。
- **缓存**：输入未变时复用分析结果（`force` 可强制重建）；MSBuild 引用查询有磁盘缓存；只读查询直接复用 JSON。
- **多种界面**：WPF 自绘工程树/调用图、CLI、HTML 查看器原型，以及 DSH 插件工具。

## 仓库结构

```
CodeTree.slnx              解决方案（core / cli / html 原型 / wpf）
codetree-core/             共享分析核心（net10.0，无 UI 依赖）
  Builder.cs               树索引、dotnet build 诊断解析、调用收集
  SemanticIndexer.cs       MSBuild 引用查询 + Roslyn 语义调用图、未解析分类、引用缓存
  ReviewModel.cs           语义边、影响范围、git diff、测试映射、review、汇总
  GitDiff.cs               git diff / 未跟踪文件解析
  ReviewStore.cs           review.json 读写
codetree-cli/              headless CLI（analyze + query）
codetree/                  最初的 CLI + HTML 查看器原型
codetree-wpf/              WPF 图形界面（横向分叉树 + 语义调用图 + review）
dsh-plugins/codetree-dsh/  DeepSeek Harness Host 插件（codetree_analyze / codetree_query）
```

## 构建

需要 .NET 10 SDK（运行构建与 MSBuild 引用查询）和 git。

```powershell
dotnet build CodeTree.slnx -c Release
```

## CLI

```powershell
# 分析一个 C# 解决方案（输出摘要 + <root>/.codetree/analysis.json）
dotnet run --project codetree-cli -c Release -- analyze --root <你的工程目录>

# 只读查询已有分析（不重新构建）
dotnet run --project codetree-cli -c Release -- query --file <root>/.codetree/analysis.json --op summary
dotnet run --project codetree-cli -c Release -- query --file <root>/.codetree/analysis.json --op paths --from A.B --to C.D --direction up
```

`analyze` 常用参数：`--root`、`--solution`、`--config`、`--no-build`、`--build-log` + `--build-exit-code`、`--base`、`--focus`（可重复）、`--out`、`--top`、`--mark-reviewed` / `--unmark-reviewed` / `--review-note`、`--force`、`--json`。

`query` 操作：`summary`、`search`、`node`、`callers`、`callees`、`impact`、`paths`、`errors`、`changes`、`hotspots`、`cycles`、`deadcode`、`tests`、`review`、`unresolved`。参数：`--file`、`--symbol`、`--from`、`--to`、`--direction`、`--depth`、`--limit`、`--exact-only`。

## WPF 图形界面

```powershell
dotnet run --project codetree-wpf -c Release -- --root <你的工程目录>
```

要求 Windows + .NET 10 Windows Desktop Runtime/SDK。界面交互与命令行参数见 [codetree-wpf/README.md](codetree-wpf/README.md)。

## DSH 插件

`dsh-plugins/codetree-dsh` 是 DeepSeek Harness 的 Host-only 插件，注册两个工具：

- `codetree_analyze`：构建 + 语义索引 + diff/review/测试/指标分析，返回摘要并写 JSON；
- `codetree_query`：只读查询已有分析（summary/search/node/callers/callees/impact/paths/errors/changes/hotspots/cycles/deadcode/tests/review/unresolved）。

此外还会添加一段系统提示，并注册 `/codetree` 命令显示最近一次分析摘要。

插件包不自带预编译的 `bin/codetree-cli.exe`，使用前需要自行发布（或在 Release 中下载）：

```powershell
dotnet publish codetree-cli/CodeTree.Cli.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
  -o dsh-plugins/codetree-dsh/bin
```

随后用 DSH 的插件管理器安装/启用 `dsh-plugins/codetree-dsh` 目录（或 `dsh plugin add` 该目录）。完整参数、查询操作和 JSON schema 见 [dsh-plugins/codetree-dsh/docs/DETAIL.md](dsh-plugins/codetree-dsh/docs/DETAIL.md)。

## 数据来源与可信度

| 信息 | 来源 | 口径 |
|---|---|---|
| 归属树、位置、行范围 | Roslyn 语法树 | 精确 |
| 编译 error/warning | 真实 `dotnet build` | 精确（编译器诊断） |
| 调用边 | Roslyn 语义模型 + MSBuild 引用 | `exact` 精确到重载/类型；`possible` 为接口/虚分派或委托方法组 |
| 改动与行区间 | `git diff`（可选 base） | 精确到行 |
| 受影响叶子/测试/热点/环 | 静态调用图 | 确定/可能分档；测试映射为启发式 |
| 死代码候选 | 零入边函数 | 启发式（XAML/事件/反射未连边，删除前需核实） |

## Token 效率实测

在同一个 C# Review 夹具、同一模型（`deepseek-flash`）和全新子代理会话中，使用 `codetree_analyze` 与只用普通 shell/文件工具相比：

| 指标 | 有插件 | 无插件 | 差异 |
|---|---:|---:|---:|
| 总 token（input + cacheRead + output） | 85,720 | 1,018,835 | −91.6%（约 1/11.9） |
| 模型步骤 | 3 | 18 | −83% |
| 工具调用 | 2 | 17 | −88% |

完整方法、轮次、原始数据与注意事项见 [docs/token-benchmark.md](docs/token-benchmark.md) 和 [docs/token-benchmark.json](docs/token-benchmark.json)。

## 已知限制

- 目前仅支持 C#；C/C++ 尚未支持。
- 委托调用（`DelegateInvoke`）、反射、`dynamic`、XAML 事件挂接、生成代码不在精确图内；委托调用保留未解析明细，方法组转换尽量补成 `possible` 边。
- 测试映射不依赖运行时覆盖率；死代码是启发式候选。
- WPF 界面仅支持 Windows；CLI 发布产物默认 win-x64。

## License

MIT License，见 [LICENSE](LICENSE)。
