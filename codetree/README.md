# CodeTree（最初原型 · CLI + HTML 查看器）

> 当前主版本是 WPF 版（`../codetree-wpf`）与共享核心（`../codetree-core`）。本目录保留最初的 CLI + 单文件 HTML 查看器原型，适合快速导出静态页面；`CodeTree.csproj` 已引用 `codetree-core` 的项目引用以便复用核心类型。

把 C# 工程变成「骨架树 + 编译诊断 + 影响分析」的单文件 HTML：

- 主干：解决方案 → 项目 → 目录 → 文件 → 类型
- 叶子：方法 / 构造函数 / 运算符 / 析构函数 / 顶层语句（`<top-level>`）
- 真实 `dotnet build` 的 error/warning 挂到对应节点
- 影响范围从错误叶子沿近似调用图反向可达的全部叶子

## 快速开始

```powershell
dotnet build -c Release
dotnet run -c Release --no-build -- --root <你的工程目录> --out ..\dist\codetree.html
```

参数：

| 参数 | 说明 |
|---|---|
| `--root <dir>` | 工程根目录（找 `.slnx` / `.sln`） |
| `--solution <file>` | 显式指定解决方案 |
| `--config Release\|Debug` | 构建配置（默认 Release） |
| `--build-log <file>` / `--build-exit-code <n>` | 复用已有构建日志，不重复跑构建 |
| `--save-log <file>` | 保存本次构建日志 |
| `--no-build` | 不构建、不解析诊断（只看结构） |
| `--out <file.html>` | 输出 HTML（默认 `codetree-out/<solution>.html`） |
| `--data-out <file.json>` | 额外输出原始数据 JSON |
| `--title` / `--note` | 页面标题 / 说明标签 |
| `--tmp-dir <dir>` | 构建子进程临时目录 |
| `--template <file>` | 自定义查看器模板 |

生成的 HTML 自包含（数据内嵌、无 CDN、无网络请求），双击即可打开。

## 查看器用法

- 左树：点击枝干展开/折叠；点击叶子高亮受它影响的叶子，右侧列出诊断、调用者/被调用者、影响范围。
- 右栏：概览、错误节点、受影响项目/叶子、警告节点；选中任意节点查看详情。
- 搜索框：立即搜索函数、类型、文件、路径。
- 按钮：`展开错误路径`、`全部展开`、`折叠到枝干`。

## 说明与限制

- 本原型使用基于语法/名字匹配的近似调用图（重载不区分，虚调用/委托/反射不解析），仅用于演示影响面。
- 完整语义调用图、精确/可能两档影响、测试映射与 review 状态请使用 `../codetree-cli` 或 `../codetree-wpf`。
- 属性、事件、索引器、局部函数暂不作为独立叶子。
- 覆盖其他语言（C/C++）需要替换语法/语义前端（如 Clang）。
