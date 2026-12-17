# CodeTree C# 工程分析

为 DeepSeek Harness 注册两个 Host 工具，并附带一条系统提示和 `/codetree` 命令：

- **`codetree_analyze`**：对 C# 解决方案跑一次完整分析（`dotnet build` + Roslyn 语义索引 + git diff + 审阅/测试/指标），写出结构化 JSON，返回紧凑摘要。
- **`codetree_query`**：只读查询上一份 `analysis.json`，**不重新构建、不重新索引**，适合连续追问。
- **系统提示**：在 C# 工程的编译错误、调用关系、改动影响、代码评审任务里引导 Agent 先用 CodeTree。
- **`/codetree`**：在会话中直接显示当前工作区最近一次分析的摘要（不调用模型）。

## 一、分析能力

- **真实编译诊断**：运行 `dotnet build`（可用 `build: false` 或 `buildLog` 关闭/复用外部日志），把真实的错误/警告按文件、行列挂到所属函数叶子；同时保留诊断行列与函数起始行，二者不混淆。
- **Roslyn 语义调用图**：
  - `exact`：非虚/非接口调用、构造、静态调用，精确到重载与类型；
  - `possible`：
    - `interface` / `virtual`：接口/虚方法的全部实现/重写（通过接口映射与重写链展开）；
    - `delegate`：方法组转换为委托（事件订阅 `+= Handler`、回调参数、`Action a = Foo` 等）；
  - 每条边记录调用点 `file:line:col`（调用点所在文件取调用者叶子文件）；
  - 未连边调用：区分外部库 / 委托调用（`DelegateInvoke`）/ 其它，并保存非外部调用点清单（最多 1000 条）以及外部调用 Top 30（含计数）。
  - 语义解析失败时回退语法名字匹配，并在输出顶部明确标记 `FALLBACK (syntax-name matching only, not precise)`，不会伪装成精确结果。
- **git 改动与影响**：
  - 默认对比 `HEAD`，支持 `base` 指定分支/提交做 PR 级对比；包含重命名检测（`-M`）与未跟踪 `.cs`；
  - 改动行区间映射到函数叶子并保留 `changedRanges`；
  - 从错误叶子反向可达计算影响：仅沿精确边可达 = 确定受影响；只沿可能边可达 = 可能受影响；
  - 从改动叶子反向可达也会汇总受影响测试。
- **测试映射（启发式，静态调用图近似）**：
  - 测试叶子识别：项目名含 `test`/`spec`，或方法/类型带测试特性（`Fact`/`Theory`/`Test`/`TestMethod`/`DataTestMethod`/`TestCase`/`TestFixture`/`TestClass` 等）；
  - 给出“误差影响的测试”和“受改动影响的测试”；沿调用图反向收集，不做运行时覆盖率。
- **指标/结构查询**：
  - `hotspots`：类型方法数 Top、函数扇入/扇出 Top（按不同邻居去重）、跨类型依赖 Top（按调用点数）、边种类统计、review 热点（改动/错误/受影响按扇入排序）；
  - `cycles`：类型级强连通分量（SCC）和项目依赖环；
  - `deadcode`：零入边函数候选（排除 `Main` 与测试，**启发式**：XAML/事件/反射等入口未连边，删除前必须核实）。
- **审阅状态**：按 Roslyn 文档注释 ID（`docId`）持久化到 `<root>/.codetree/review.json`，支持标记已审/取消/备注；`codetree_query review` 可查看。
- **缓存**：
  - `codetree_query` 完全复用 `analysis.json`，毫秒级（不需要 .NET 启动之外的重新分析）；
  - MSBuild 引用查询结果按 csproj + `project.assets.json` 时间戳缓存到 `<root>/.codetree/cache/msbuild-refs.json`，重复 `codetree_analyze` 可跳过昂贵的引用查询；
  - 未变输入复用：`codetree_analyze` 对源码/csproj/sln/props/targets 的大小与修改时间、`review.json`、git HEAD 与工作区状态、`base` 做 SHA-256 指纹；指纹未变且没有 focus/标记操作时直接返回缓存摘要/JSON（`force: true` 可强制重建）。focus 或 mark/unmark 会执行一次完整分析；
  - 注意：完整分析仍会重新运行构建与 Roslyn 解析以刷新诊断与调用图；代码或 git 基准变化后指纹会失效并自动重新分析。

## 二、`codetree_analyze` 参数

| 参数 | 说明 |
|---|---|
| `root` | C# 解决方案目录或 `.sln/.slnx` 文件；相对路径按会话工作目录解析；省略时用会话工作目录（向上最多 6 层找解决方案） |
| `build` | 是否运行 `dotnet build`，默认 `true`；`false` 时只做结构、语义、diff 与审阅（更快、不写工程） |
| `force` | 忽略“输入未变”缓存，强制执行构建与重新分析（默认 `false`） |
| `base` | git 对比基准（默认 `HEAD`）；可传分支/提交做 PR 级改动影响分析 |
| `focus` | 一个或多个函数名子串（数组）；对匹配函数给出精确/可能的调用者、被调用者、受影响叶子 |
| `top` | 摘要里每个列表最多条数，1–100，默认 20 |
| `markReviewed` / `unmarkReviewed` | 按函数名子串（或 docId 子串）标记/取消“已审”（第一个匹配项），写入 `.codetree/review.json` |
| `reviewNote` | 配合标记写入的备注 |
| `out` | 完整 JSON 路径，默认 `<root>/.codetree/analysis.json`；root 在会话工作区外时默认写到会话工作区 `.codetree/analysis.json` |
| `buildLog` | 已有构建日志路径（配合 `buildExitCode`），不运行 `dotnet build`；用于沙箱无法写入工程目录时 |
| `buildExitCode` | `buildLog` 对应的退出码（默认 0） |

**摘要包含**：analysisId、构建状态、统计、语义口径、git 改动、审阅进度、错误（函数位置 + 诊断行列）、警告、改动叶子（含行区间）、确定/可能受影响叶子、受影响测试、未解析调用分类与外部 Top、热点概览、focus 结果。

## 三、`codetree_query`（只读查询）

参数：`op`（必填）、`symbol`、`from`、`to`、`direction`、`depth`、`limit`、`exactOnly`、`root`、`out`。

| op | 作用 |
|---|---|
| `summary` | 与 analyze 摘要同源的精简摘要 |
| `search` | 按名字/full/docId 子串搜索函数，返回 id、docId、位置、标记、调用计数 |
| `node` | 解析唯一符号（id / docId / full / 名字；歧义会列出候选）并给详情：诊断、改动区间、审阅备注、直接精确/可能调用者与被调、调用点 |
| `callers` / `callees` | 反向/正向 BFS；`depth`（默认 1）；`exactOnly` 只走精确边；depth=1 时显示调用点与边种类 |
| `impact` | 上游影响：分“精确可达”和“仅可能边可达”，默认不限深度（可用 `depth`） |
| `paths` | 最短调用链：`from`→`to`（`direction=down`）或 `to`→`from`（`direction=up`，调用者链），`auto` 先试 down 再试 up；每跳给调用点 file:line:col 与 exact/possible |
| `errors` | 编译错误列表（函数位置 + 诊断行列 + code + message） |
| `changes` | 改动叶子（含 changedRanges、标记、备注）及函数外改动节点 |
| `hotspots` | 热点指标（见上） |
| `cycles` | 类型级 SCC 环 + 项目依赖环 |
| `deadcode` | 零入边函数候选（启发式，带警告） |
| `tests` | 不带 symbol：存储的测试叶子数与受错误/改动影响的测试；带 symbol：反向可达该函数的测试 |
| `review` | 改动叶子的审阅状态；带 symbol 时显示单个函数的审阅状态 |
| `unresolved` | 未解析调用分类统计、外部调用 Top、非外部调用点清单（delegate-invoke / other） |

符号选择器：数字 id、docId（精确）、完整名（含参数）、`Type.Method` 前缀、方法名；有多个匹配时返回候选列表要求更精确的输入。

## 四、`analysis.json`（schemaVersion 2）

顶层字段：

- `analysisId`、`generatedAt`、`root`、`solution`、`schemaVersion`
- `build`：`ran/ok/exitCode/ms/external/command`
- `stats`：项目/文件/类型/函数叶子数、错误/警告、边计数、精确/可能影响计数
- `semantic`：`ok/summary/exactEdges/possibleEdges/delegateEdges/unresolvedExternal/unresolvedDelegate/unresolvedOther/unresolvedSites/externalTop`
- `diff`：`isRepo/hasHead/hasChanges/summary/baseRef/files/untracked`
- `review`：`changedCount/reviewedChangedCount/changedLeaves/directChangedBranches/errorNodes/warningNodes/exactImpactedLeaves/possibleImpactedLeaves/...Count`
- `tests`：`testLeafCount/forErrors/forChanged`
- `projectDependencies`：`[{from,to}]`
- `leaves`：每个函数叶子 `id/docId/kind/name/full/type/project/file/line/endLine/sig/err/warn/impacted/impactedExact/changed/reviewed/note/test/diags?/changedRanges?`
- `edges`：`[from, to, kind, exact, line, col]`
- `focus`：每次 focus 的节点与精确/可能调用者/被调/受影响列表
- `warnings`：如语义回退原因

## 五、运行要求与限制

- 需要 .NET 10 SDK（构建与 MSBuild 引用查询）与 `git`（diff；非 git 工程跳过）。内置 `codetree-cli.exe` 为自包含单文件，不需要另装 .NET 运行时（构建仍调用本机 dotnet SDK）。
- C# 工程在 DSH 会话工作区之外时，沙箱可能禁止向工程写入（构建失败）：可把工程根作为会话工作区，或用 `build: false`，或先在别处构建后用 `buildLog` + `buildExitCode` 传入；`out` 默认退回会话工作区，临时目录也在会话工作区。
- 临时目录固定使用 DSH 会话工作区的 `.codetree/tmp`（不是目标工程目录），所以目标工程对 .NET 进程只读或 ACL 受限时，语义图仍可分析；`build: true` 仍需要工程目录可写，否则请用 `build: false` 或 `buildLog`。
- 插件会把内置的 `codetree-cli.exe` 复制到用户目录（`%LOCALAPPDATA%\CodeTree\bin\`）再执行，避免工作区文件的 Low 完整性标签使 CLI 及其 `dotnet build` 子进程以 Low integrity 运行而无法写入普通工程目录。
- 委托调用（`DelegateInvoke`）、外部库、反射、`dynamic`、XAML/事件挂接不在精确图里：委托调用计入未解析并保存调用点；方法组转换已尽量补成 `delegate` 可能边；未建边不等于不存在调用。
- 测试识别、死代码、热点与影响都是**静态调用图口径**，不代表运行时行为；死代码候选尤其要核实 XAML/反射/事件/外部入口。
- C/C++ 暂未支持；图形界面仍由 `CodeTree.Wpf.exe` 单独提供（未注册为 DSH Client 插件）。

## 六、示例

```json
{ "root": ".", "build": true, "focus": ["Recalculate", "Write"] }
```

```json
{ "op": "paths", "from": "MyApp.Core.OrderService.BuildInvoice", "to": "MyApp.Tests.TestRunner.Main", "direction": "up" }
```

```json
{ "op": "node", "symbol": "MyApp.Ui.MainWindow.Redraw" }
```
