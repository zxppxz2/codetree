using System.Text;
using CodeTree;

string? root = null, sln = null, config = "Release", buildLog = null, saveLog = null;
string? outHtml = null, dataOut = null, title = null, note = null, template = null, tmpDir = null;
bool noBuild = false;
int? buildExitCode = null;

for (int i = 0; i < args.Length; i++)
{
    string a = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"missing value for {a}");
    switch (a)
    {
        case "--root": root = Next(); break;
        case "--solution": sln = Next(); break;
        case "--config": config = Next(); break;
        case "--build-log": buildLog = Next(); break;
        case "--build-exit-code": buildExitCode = int.Parse(Next()); break;
        case "--save-log": saveLog = Next(); break;
        case "--out": outHtml = Next(); break;
        case "--data-out": dataOut = Next(); break;
        case "--title": title = Next(); break;
        case "--note": note = Next(); break;
        case "--template": template = Next(); break;
        case "--tmp-dir": tmpDir = Next(); break;
        case "--no-build": noBuild = true; break;
        case "-h":
        case "--help":
            Console.WriteLine("""
                CodeTree — 把 C# 工程变成「骨架树 + 编译诊断 + 影响分析」单文件 HTML

                用法:
                  CodeTree --root <工程目录> [选项]

                选项:
                  --solution <file.slnx|.sln>  指定解决方案（默认在 --root 下找）
                  --config <Release|Debug>     构建配置（默认 Release）
                  --build-log <file>           不运行构建，改用已有构建日志
                  --build-exit-code <n>        配合 --build-log，声明该次构建的退出码（默认 0）
                  --save-log <file>            保存本次构建日志
                  --no-build                   不运行构建（无诊断）
                  --out <file.html>            输出 HTML（默认 codetree-out/<solution>.html）
                  --data-out <file.json>       额外输出原始数据 JSON
                  --title <text>               页面标题
                  --note <text>                页面备注（如“演示：注入错误副本”）
                  --template <file>            查看器模板（默认用随程序分发的模板）
                  --tmp-dir <dir>              构建子进程使用的临时目录（默认输出目录旁 .codetree-tmp）
                """);
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument: {a}");
            return 2;
    }
}

root ??= Directory.GetCurrentDirectory();
root = Path.GetFullPath(root);
if (sln != null) sln = Path.GetFullPath(sln);

var analyzer = new Analyzer
{
    Root = root,
    SolutionAbs = sln ?? "",
    Config = config,
    Title = title ?? "",
    Note = note ?? "",
    NoBuild = noBuild,
    BuildLogOverride = buildLog == null ? null : Path.GetFullPath(buildLog),
    BuildExitOverride = buildExitCode,
    SaveLogPath = saveLog == null ? null : Path.GetFullPath(saveLog),
};

if (tmpDir == null)
{
    var baseDir = outHtml != null
        ? Path.GetDirectoryName(Path.GetFullPath(outHtml))!
        : Path.Combine(Directory.GetCurrentDirectory(), "codetree-out");
    tmpDir = Path.Combine(baseDir, ".codetree-tmp");
}
analyzer.TempDir = tmpDir;

try
{
    analyzer.Run();
}
catch (Exception ex)
{
    Console.Error.WriteLine("CodeTree failed: " + ex.Message);
    return 1;
}

outHtml ??= Path.Combine(Directory.GetCurrentDirectory(), "codetree-out",
    Path.GetFileNameWithoutExtension(analyzer.SolutionName) + ".html");
outHtml = Path.GetFullPath(outHtml);

if (template == null)
{
    var cand = Path.Combine(AppContext.BaseDirectory, "viewer", "template.html");
    if (!File.Exists(cand))
        cand = Path.Combine(Directory.GetCurrentDirectory(), "codetree", "viewer", "template.html");
    template = cand;
}
if (!File.Exists(template))
{
    Console.Error.WriteLine("viewer template not found: " + template);
    return 1;
}

var json = analyzer.ToJson();
if (dataOut != null)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dataOut))!);
    File.WriteAllText(dataOut, json, new UTF8Encoding(false));
}

var html = File.ReadAllText(template);
if (!html.Contains("/*__DATA__*/null"))
{
    Console.Error.WriteLine("template is missing the /*__DATA__*/null placeholder");
    return 1;
}
html = html.Replace("/*__DATA__*/null", json.Replace("</", "<\\/"));

Directory.CreateDirectory(Path.GetDirectoryName(outHtml)!);
File.WriteAllText(outHtml, html, new UTF8Encoding(false));

Console.WriteLine($"solution : {analyzer.SolutionName}");
Console.WriteLine($"build    : {(analyzer.BuildRan ? (analyzer.BuildOk ? "OK" : "FAILED") : "skipped")} (exit {analyzer.BuildExit}, {analyzer.BuildMs} ms)");
Console.WriteLine($"stats    : projects={analyzer.CountNodes("project")} files={analyzer.CountNodes("file")} types={analyzer.CountNodes("type")} " +
                  $"members={analyzer.CountNodes("member")} callEdges≈{analyzer.Edges.Count} errors={analyzer.Nodes[0].err} warnings={analyzer.Nodes[0].warn} " +
                  $"impactedLeaves={analyzer.ImpactedLeaves} impactedProjects={analyzer.ImpactedProjects}");
Console.WriteLine($"html     : {outHtml} ({new FileInfo(outHtml).Length / 1024.0:F0} KB)");
return 0;
