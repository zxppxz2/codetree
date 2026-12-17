# CodeTree.Wpf

把 C# 工程画成一张横向分叉的流程图式树（WPF 原生自绘，不依赖浏览器）：

- 语义级调用图（Roslyn `SemanticModel`，精确到重载/类型；接口/虚分派与方法组转委托标为“可能”）
- git diff 叠加（改动叶子、改动行区间）
- 两档影响范围：沿精确边反向可达 = 确定受影响；仅沿可能边可达 = 可能受影响
- Review 状态持久化：每个叶子可标记“已审”并写备注，保存到 `<root>/.codetree/review.json`（按符号 docId 持久化，代码挪行不失效）
- 编译诊断来自真实 `dotnet build`，错误/警告同时带诊断行列与所属函数位置

## 运行

```powershell
dotnet run --project codetree-wpf -c Release -- --root <你的 C# 工程目录>
```

也可以先 `dotnet publish` 生成独立 exe。运行时需要 .NET 10 SDK（构建与 MSBuild 查询）；界面需要 Windows 桌面运行时。

“运行构建”取消勾选 = 只做结构 + 语义 + git diff，不跑 `dotnet build`（无编译诊断）。

### 命令行参数（开发/验证/截图用）

| 参数 | 说明 |
|---|---|
| `--root <dir>` | 启动时分析的工程根目录；未指定时用 `CODETREE_ROOT` 环境变量，否则向上查找最近的 `.sln/.slnx` |
| `--no-build` | 启动时不运行构建（无编译诊断） |
| `--select <节点 id>` | 启动后选中该节点并居中 |
| `--select-name <子串>` | 选中全名/名字包含该子串的节点并居中 |
| `--zoom <比例>` | 选中后设置缩放（如 `1.0`） |
| `--mark-reviewed <名字子串>` | 启动后把匹配的第一个函数标记为已审（走真实保存流程） |
| `--review-note <text>` | 配合 `--mark-reviewed` 写入备注 |
| `--shot <png>` | 渲染窗口内容到 PNG 后退出；同时写 `<png>.log` |

环境变量 `CODETREE_TMP` 可指定构建/MSBuild 查询子进程的临时目录。

## 界面与交互

- 横向分叉：解决方案/项目 → 目录/文件/类型 → 函数叶子；父子用贝塞尔曲线连接。
- **滚轮**：以光标位置缩放；**拖动**：平移。
- **单击枝干**：展开/折叠；右侧显示枝干汇总。
- **单击叶子**：蓝粗框=选中；蓝虚线=直接调用者；青虚线=直接调用；橙=受影响叶子；无关节点淡化。
- 右侧：诊断卡片、Review 卡片（已审 + 备注）、调用者/被调用（精确/可能分开）、受影响叶子（确定/可能分开），可点击跳转。
- 顶部工具：适应窗口 / 100% / 展开错误路径 / 展开改动路径 / 折叠到项目 / 全部展开；搜索框 + 查找下一个。

## 语义与数据口径

- 每个项目用 MSBuild 查询真实引用（`ReferencePath` + `DefineConstants` + `Using`），构造 `CSharpCompilation`，项目间用 `CompilationReference` 链接（构建失败也能解析）。
- 调用点 `GetSymbolInfo` 解析到具体 `IMethodSymbol`；`base.X()`、构造、静态调用、扩展方法等按 Roslyn 结果处理。
- 非虚调用/静态调用/构造 = 精确边；接口/虚分派展开到实现/重写 = 可能边；方法组转委托 = `delegate` 可能边。
- 委托调用（`DelegateInvoke`）、外部库、反射/dynamic、生成代码、XAML 事件挂接不连精确边，统计在“未连边调用”中并保留非外部调用点。
- 改动叠加：`git diff --relative --unified=0 -M <base> --`（默认 `HEAD`）+ 未跟踪 `.cs`；行区间映射到叶子，函数外的改动挂到最内层类型/文件节点。
- 两档影响：错误叶子为起点，沿精确边反向可达 = 确定；只能沿可能边到达 = 可能。
- 测试映射按测试项目名/测试特性识别测试叶子，沿调用图反向查找，不做运行时覆盖率。
- `.codetree/` 建议加入 `.gitignore`（本地分析/审阅状态）。

## 结构

```
codetree-wpf/
  CodeTree.Wpf.csproj      net10.0-windows + UseWPF
  App.xaml(.cs)            启动、命令行参数
  MainWindow.xaml(.cs)     顶栏/图例/搜索 + 画布 + 详情面板
  TreeCanvas.cs            布局 + DrawingContext 自绘 + 命中测试 + 缩放/平移/聚焦
  Palette.cs               颜色/字体
```

分析核心在 `../codetree-core`：`Builder.cs`（树/诊断）、`SemanticIndexer.cs`（语义调用图）、`ReviewModel.cs`（影响/diff/测试/review）、`GitDiff.cs`、`ReviewStore.cs`。
