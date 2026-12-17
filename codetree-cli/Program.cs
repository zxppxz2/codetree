using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodeTree;

Console.OutputEncoding = new UTF8Encoding(false);

if (args.Length > 0 && args[0] == "query")
    return QueryOps.Run(args[1..]);

int argStart = args.Length > 0 && args[0] == "analyze" ? 1 : 0;
string? root = null, config = "Release", buildLog = null, outPath = null;
string? markReviewed = null, unmarkReviewed = null, reviewNote = null, solutionArg = null, baseRef = null;
var focusArgs = new List<string>();
int? buildExitCode = null;
bool noBuild = false, jsonOnly = false, forceRebuild = false;
int top = 20;

for (int i = argStart; i < args.Length; i++)
{
    string a = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException("missing value for " + a);
    switch (a)
    {
        case "--root": root = Next(); break;
        case "--solution": solutionArg = Next(); break;
        case "--config": config = Next(); break;
        case "--build-log": buildLog = Next(); break;
        case "--build-exit-code": buildExitCode = int.Parse(Next()); break;
        case "--out": outPath = Next(); break;
        case "--focus": focusArgs.Add(Next()); break;
        case "--base": baseRef = Next(); break;
        case "--top": top = int.Parse(Next()); break;
        case "--mark-reviewed": markReviewed = Next(); break;
        case "--unmark-reviewed": unmarkReviewed = Next(); break;
        case "--review-note": reviewNote = Next(); break;
        case "--no-build": noBuild = true; break;
        case "--force": forceRebuild = true; break;
        case "--json": jsonOnly = true; break;
        case "-h":
        case "--help":
            Console.WriteLine("""
                codetree-cli — headless CodeTree analysis (C# solution)

                用法:
                  codetree-cli [analyze] --root <dir> [options]
                  codetree-cli query --file <analysis.json> --op <summary|search|node|callers|callees|impact|paths|errors|changes|hotspots|cycles|deadcode|tests|review|unresolved> [options]

                analyze 选项:
                  --root <dir>              工程根目录（默认当前目录；应包含 .sln/.slnx）
                  --solution <file>         显式指定解决方案
                  --config <Release|Debug>  构建配置（默认 Release）
                  --no-build                不运行 dotnet build（无编译诊断，更快且不写工程）
                  --force                   忽略未变输入缓存，强制重新构建/分析
                  --build-log <file>        使用已有构建日志，不运行构建
                  --build-exit-code <n>     配合 --build-log 声明退出码（默认 0）
                  --base <git-ref>          改动基准（默认 HEAD；可传分支/提交做 PR 级对比）
                  --out <file|->            完整 JSON 输出路径（默认 <root>/.codetree/analysis.json；"-" = 标准输出）
                  --json                    只输出 JSON 到 stdout（不打印摘要）
                  --top <n>                 摘要中每个列表最多显示条数（1-100，默认 20）
                  --focus <substr>          额外给出匹配函数的精确/可能 调用者、被调用、受影响叶子（可重复）
                  --mark-reviewed <substr>  把匹配的第一个函数标记为已审（保存到 .codetree/review.json）
                  --unmark-reviewed <substr> 取消已审标记
                  --review-note <text>      配合 --mark-reviewed 写入备注

                退出码: 0 = 分析完成（即使构建有错）；2 = 参数/环境/写入错误。
                """);
            return 0;
        default:
            Console.Error.WriteLine("unknown argument: " + a);
            return 2;
    }
}

root = Path.GetFullPath(root ?? Directory.GetCurrentDirectory());
if (File.Exists(root) && (root.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || root.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
{
    solutionArg ??= root;
    root = Path.GetDirectoryName(root)!;
}
if (!Directory.Exists(root))
{
    Console.Error.WriteLine("root does not exist: " + root);
    return 2;
}
// 没显式指定解决方案、当前目录也没有时，向上找最多 6 层（会话 cwd 可能是项目子目录）
static bool HasSolution(string dir) =>
    Directory.GetFiles(dir, "*.slnx", SearchOption.TopDirectoryOnly).Length > 0 ||
    Directory.GetFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).Length > 0;
if (solutionArg == null && !HasSolution(root))
{
    var dir = Directory.GetParent(root);
    for (int depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
    {
        if (HasSolution(dir.FullName)) { root = dir.FullName; break; }
    }
}
if (markReviewed != null && unmarkReviewed != null)
{
    Console.Error.WriteLine("--mark-reviewed and --unmark-reviewed are mutually exclusive");
    return 2;
}
top = Math.Clamp(top, 1, 100);

// ── 输出路径（提前计算，用于未变输入的缓存复用） ──
string outAbs;
if (outPath == "-") outAbs = "-";
else if (outPath == null) outAbs = Path.Combine(root, ".codetree", "analysis.json");
else outAbs = Path.IsPathRooted(outPath) ? outPath : Path.GetFullPath(Path.Combine(root, outPath));

string ComputeFingerprint()
{
    using var sha = System.Security.Cryptography.SHA256.Create();
    var fb = new StringBuilder();
    fb.Append("v3|").Append(root).Append('|').Append(config).Append('|').Append(noBuild).Append('|')
      .Append(baseRef ?? "").Append('\n');
    if (buildLog != null)
    {
        var logAbs = Path.GetFullPath(buildLog);
        fb.Append("log|").Append(File.Exists(logAbs) ? new FileInfo(logAbs).LastWriteTimeUtc.Ticks : 0)
          .Append('|').Append(buildExitCode).Append('\n');
    }
    try
    {
        var rv = Path.Combine(root, ".codetree", "review.json");
        fb.Append("review|").Append(File.Exists(rv) ? new FileInfo(rv).LastWriteTimeUtc.Ticks : 0).Append('\n');
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f =>
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                if (rel.StartsWith(".codetree/", StringComparison.Ordinal) ||
                    rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                    rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                    return false;
                var ext = Path.GetExtension(f);
                return ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".targets", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            fb.Append(Path.GetRelativePath(root, f).Replace('\\', '/')).Append('|').Append(fi.Length)
              .Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        foreach (var gitArgs in new[] { new[] { "rev-parse", "HEAD" }, new[] { "status", "--porcelain" } })
        {
            try
            {
                var gpsi = new ProcessStartInfo
                {
                    FileName = "git", WorkingDirectory = root, UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (var a in gitArgs) gpsi.ArgumentList.Add(a);
                using var gp = Process.Start(gpsi);
                if (gp != null)
                {
                    var go = gp.StandardOutput.ReadToEnd();
                    var ge = gp.StandardError.ReadToEnd();
                    gp.WaitForExit();
                    fb.Append("git|").Append(string.Join(" ", gitArgs)).Append('|').Append(gp.ExitCode).Append('|').Append(go).Append(ge).Append('\n');
                }
            }
            catch { }
        }
    }
    catch { }
    return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(fb.ToString())));
}

var fingerprint = ComputeFingerprint();
if (!forceRebuild && outAbs != "-" && focusArgs.Count == 0 && markReviewed == null && unmarkReviewed == null && File.Exists(outAbs))
{
    try
    {
        var cached = File.ReadAllText(outAbs, Encoding.UTF8);
        using var cdoc = JsonDocument.Parse(cached);
        if (cdoc.RootElement.TryGetProperty("fingerprint", out var fp) &&
            fp.ValueKind == JsonValueKind.String && fp.GetString() == fingerprint)
        {
            if (jsonOnly)
            {
                Console.Out.Write(cached);
                Console.Out.Write('\n');
                return 0;
            }
            Console.Out.Write(QueryOps.SummaryFromJson(cached, top, hotspots: true) + "\n");
            Console.Out.Write($"\n(cached: inputs unchanged since last analysis; pass --force to rebuild)\nFull JSON: {outAbs}\n");
            return 0;
        }
    }
    catch { /* old/corrupt cache -> full analysis */ }
}

Analyzer analyzer;
try
{
    analyzer = new Analyzer
    {
        Root = root,
        SolutionAbs = solutionArg == null ? "" : Path.GetFullPath(solutionArg),
        Config = config,
        NoBuild = noBuild,
        BuildLogOverride = buildLog == null ? null : Path.GetFullPath(buildLog),
        BuildExitOverride = buildExitCode,
        TempDir = Environment.GetEnvironmentVariable("CODETREE_TMP") ?? Path.Combine(root, ".codetree", "tmp"),
    };
    analyzer.Run();
}
catch (Exception ex)
{
    Console.Error.WriteLine("CodeTree analysis failed: " + ex.Message);
    return 2;
}

ReviewModel model;
try
{
    model = ReviewModel.Build(analyzer, new ReviewOptions { BaseRef = baseRef });
}
catch (Exception ex)
{
    Console.Error.WriteLine("CodeTree review model failed: " + ex.Message);
    return 2;
}

var nodes = analyzer.Nodes;

List<Node> FindMembers(string query) =>
    nodes.Where(n => n.kind == "member" &&
                     (n.full.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                      n.name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                      (n.docId != null && n.docId.Contains(query, StringComparison.OrdinalIgnoreCase))))
        .OrderBy(n => n.project ?? "", StringComparer.OrdinalIgnoreCase)
        .ThenBy(n => n.file ?? "", StringComparer.OrdinalIgnoreCase)
        .ThenBy(n => n.line)
        .ToList();

// ── 可选的 review 标记 ──
if (markReviewed != null || unmarkReviewed != null)
{
    var q = markReviewed ?? unmarkReviewed!;
    var matches = FindMembers(q);
    if (matches.Count == 0)
    {
        Console.Error.WriteLine($"no function matched '{q}'");
        return 2;
    }
    if (matches.Count > 1)
        Console.Error.WriteLine($"note: {matches.Count} functions match '{q}', using the first: {matches[0].full}");
    var target = matches[0];
    target.reviewed = markReviewed != null;
    if (reviewNote != null) target.reviewNote = reviewNote;
    var saveErr = model.SaveReview();
    if (!string.IsNullOrEmpty(saveErr))
    {
        Console.Error.WriteLine("failed to save review state: " + saveErr);
        return 2;
    }
}

// ── 可选的 focus（支持多个） ──
var focusNodes = new List<Node>();
var seenFocusIds = new HashSet<int>();
foreach (var q in focusArgs)
{
    if (string.IsNullOrWhiteSpace(q)) continue;
    var matches = FindMembers(q).Take(5).ToList();
    if (matches.Count == 0) Console.Error.WriteLine($"note: focus '{q}' matched no function");
    foreach (var fn in matches)
        if (seenFocusIds.Add(fn.id)) focusNodes.Add(fn);
}
if (focusNodes.Count > 20) focusNodes = focusNodes.Take(20).ToList();

string OwnerTypeOf(Node n)
{
    var p = n.parent;
    while (p >= 0)
    {
        var pn = nodes[p];
        if (pn.kind == "type") return pn.full;
        if (pn.kind is "project" or "folder" or "file") break;
        p = pn.parent;
    }
    return "";
}

Dictionary<string, object?> DiagRef(Diag d) => new()
{
    ["sev"] = d.sev, ["code"] = d.code, ["msg"] = d.msg, ["line"] = d.line, ["col"] = d.col,
};

Dictionary<string, object?> LeafRef(Node n, bool withDiags = true, bool withSig = false)
{
    var d = new Dictionary<string, object?>
    {
        ["id"] = n.id,
        ["docId"] = n.docId,
        ["kind"] = n.kind,
        ["name"] = n.name,
        ["full"] = n.full,
        ["type"] = OwnerTypeOf(n),
        ["project"] = n.project,
        ["file"] = n.file,
        ["line"] = n.line,
        ["endLine"] = n.endLine,
        ["err"] = n.err,
        ["warn"] = n.warn,
        ["impacted"] = n.impacted,
        ["impactedExact"] = n.impactedExact,
        ["changed"] = n.changed,
        ["reviewed"] = n.reviewed,
        ["note"] = n.reviewNote,
        ["test"] = n.isTest,
    };
    if (withSig) d["sig"] = n.sig;
    if (withDiags && n.diags.Count > 0) d["diags"] = n.diags.Select(DiagRef).ToList();
    if (model.ChangedRanges.TryGetValue(n.id, out var rs) && rs.Count > 0)
        d["changedRanges"] = rs.Select(r => new[] { r.Start, r.End }).ToList();
    return d;
}

List<Dictionary<string, object?>> SortRefs(IEnumerable<int> ids, bool withDiags = true)
{
    var list = ids.Select(id => nodes[id]).OrderBy(n => n.project ?? "", StringComparer.OrdinalIgnoreCase)
        .ThenBy(n => n.file ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(n => n.line).ToList();
    return list.Select(n => LeafRef(n, withDiags)).ToList();
}

List<Dictionary<string, object?>> NodeWithDiags(IEnumerable<Node> list) => list
    .OrderBy(n => n.project ?? "", StringComparer.OrdinalIgnoreCase)
    .ThenBy(n => n.file ?? "", StringComparer.OrdinalIgnoreCase)
    .ThenBy(n => n.line)
    .Select(n =>
    {
        var d = LeafRef(n);
        d["diags"] = n.diags.Select(DiagRef).ToList();
        return d;
    }).ToList();

var errorNodes = nodes.Where(n => n.diags.Any(d => d.sev == "error")).ToList();
var warningNodes = nodes.Where(n => n.diags.Any(d => d.sev == "warning")).ToList();

var focusList = new List<Dictionary<string, object?>>();
var focusSb = new StringBuilder();
string JoinNames(IEnumerable<int> ids, int take = 12)
{
    var list = ids.ToList();
    var s = string.Join("; ", list.Take(take).Select(id => nodes[id].full));
    if (list.Count > take) s += $" … (+{list.Count - take})";
    return s;
}
foreach (var fn in focusNodes)
{
    var callersExact = model.CallersOf(fn.id, true);
    var callersAny = model.CallersOf(fn.id, false);
    var callersPoss = callersAny.Where(id => !callersExact.Contains(id)).ToList();
    var calleesExact = model.CalleesOf(fn.id, true);
    var calleesAny = model.CalleesOf(fn.id, false);
    var calleesPoss = calleesAny.Where(id => !calleesExact.Contains(id)).ToList();
    var reachExact = model.ReverseReach(fn.id, true);
    var reachAny = model.ReverseReach(fn.id, false);
    var reachPoss = reachAny.Where(id => !reachExact.Contains(id)).ToList();

    List<Dictionary<string, object?>> Refs(IEnumerable<int> ids) =>
        SortRefs(ids.OrderBy(id => nodes[id].project ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => nodes[id].file ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => nodes[id].line)
            .Take(300));

    focusList.Add(new Dictionary<string, object?>
    {
        ["query"] = focusArgs.FirstOrDefault(q => FindMembers(q).Any(x => x.id == fn.id)) ?? fn.name,
        ["node"] = LeafRef(fn),
        ["callersExact"] = Refs(callersExact),
        ["callersExactCount"] = callersExact.Count,
        ["callersPossible"] = Refs(callersPoss),
        ["callersPossibleCount"] = callersPoss.Count,
        ["calleesExact"] = Refs(calleesExact),
        ["calleesExactCount"] = calleesExact.Count,
        ["calleesPossible"] = Refs(calleesPoss),
        ["calleesPossibleCount"] = calleesPoss.Count,
        ["affectedExact"] = Refs(reachExact),
        ["affectedExactCount"] = reachExact.Count,
        ["affectedPossible"] = Refs(reachPoss),
        ["affectedPossibleCount"] = reachPoss.Count,
    });

    focusSb.AppendLine($"Focus: {fn.full} [{fn.file}:{fn.line}] (id={fn.id})");
    focusSb.AppendLine($"  callers exact {callersExact.Count}: {JoinNames(callersExact)}");
    if (callersPoss.Count > 0) focusSb.AppendLine($"  callers possible {callersPoss.Count}: {JoinNames(callersPoss)}");
    focusSb.AppendLine($"  callees exact {calleesExact.Count}: {JoinNames(calleesExact)}");
    if (calleesPoss.Count > 0) focusSb.AppendLine($"  callees possible {calleesPoss.Count}: {JoinNames(calleesPoss)}");
    focusSb.AppendLine($"  affected exact {reachExact.Count}: {JoinNames(reachExact)}");
    if (reachPoss.Count > 0) focusSb.AppendLine($"  affected possible {reachPoss.Count}: {JoinNames(reachPoss)}");
}

var analysisId = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";

var payload = new Dictionary<string, object?>
{
    ["schemaVersion"] = 2,
    ["fingerprint"] = fingerprint,
    ["analysisId"] = analysisId,
    ["generatedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
    ["root"] = analyzer.Root,
    ["solution"] = analyzer.SolutionName,
    ["build"] = new Dictionary<string, object?>
    {
        ["ran"] = analyzer.BuildRan, ["ok"] = analyzer.BuildOk, ["exitCode"] = analyzer.BuildExit,
        ["ms"] = analyzer.BuildMs, ["external"] = analyzer.BuildExternal, ["command"] = analyzer.BuildCmd,
    },
    ["stats"] = new Dictionary<string, object?>
    {
        ["projects"] = analyzer.CountNodes("project"),
        ["files"] = analyzer.CountNodes("file"),
        ["types"] = analyzer.CountNodes("type"),
        ["functionLeaves"] = analyzer.CountNodes("member"),
        ["errors"] = nodes[0].err,
        ["warnings"] = nodes[0].warn,
        ["edges"] = model.Edges.Count,
        ["exactEdges"] = model.Edges.Count(e => e.Exact),
        ["possibleEdges"] = model.Edges.Count(e => !e.Exact),
        ["changedLeaves"] = model.ChangedCount,
        ["reviewedChangedLeaves"] = model.ReviewedChangedCount,
        ["exactImpactedLeaves"] = model.ExactImpacted.Count,
        ["possibleImpactedLeaves"] = model.PossibleImpacted.Count,
    },
    ["semantic"] = new Dictionary<string, object?>
    {
        ["ok"] = model.SemanticOk,
        ["summary"] = model.SemanticSummary,
        ["exactEdges"] = model.Edges.Count(e => e.Exact),
        ["possibleEdges"] = model.Edges.Count(e => !e.Exact),
        ["delegateEdges"] = model.Edges.Count(e => e.Kind == "delegate"),
        ["unresolvedExternal"] = model.UnresolvedExternal,
        ["unresolvedDelegate"] = model.UnresolvedDelegate,
        ["unresolvedOther"] = model.UnresolvedOther,
        ["unresolvedSites"] = model.UnresolvedSites.Select(s => new Dictionary<string, object?>
        {
            ["caller"] = s.Caller, ["file"] = s.File, ["line"] = s.Line, ["col"] = s.Col, ["name"] = s.Name, ["reason"] = s.Reason,
        }).ToList(),
        ["externalTop"] = model.ExternalTop.Select(x => new Dictionary<string, object?>
        {
            ["name"] = x.Name, ["count"] = x.Count,
        }).ToList(),
    },
    ["diff"] = new Dictionary<string, object?>
    {
        ["isRepo"] = model.Diff.IsRepo,
        ["hasHead"] = model.Diff.HasHead,
        ["hasChanges"] = model.Diff.HasChanges,
        ["summary"] = model.DiffSummary,
        ["baseRef"] = model.Diff.BaseRef,
        ["files"] = model.Diff.Files.Select(kv => new Dictionary<string, object?>
        {
            ["path"] = kv.Key,
            ["ranges"] = kv.Value.Select(r => new[] { r.Start, r.End }).ToList(),
        }).ToList(),
        ["untracked"] = model.Diff.Untracked,
    },
    ["review"] = new Dictionary<string, object?>
    {
        ["changedCount"] = model.ChangedCount,
        ["reviewedChangedCount"] = model.ReviewedChangedCount,
        ["reviewedAllCount"] = model.ReviewedAllCount,
        ["changedLeaves"] = SortRefs(model.ChangedLeaves),
        ["directChangedBranches"] = model.DirectChangedBranches.Select(id => LeafRef(nodes[id])).ToList(),
        ["errorNodes"] = NodeWithDiags(errorNodes),
        ["warningNodes"] = NodeWithDiags(warningNodes),
        ["exactImpactedLeaves"] = SortRefs(model.ExactImpacted),
        ["possibleImpactedLeaves"] = SortRefs(model.PossibleImpacted),
        ["exactImpactedLeavesCount"] = model.ExactImpacted.Count,
        ["possibleImpactedLeavesCount"] = model.PossibleImpacted.Count,
    },
    ["tests"] = new Dictionary<string, object?>
    {
        ["testLeafCount"] = model.TestLeaves.Count,
        ["forErrors"] = model.AffectedTestsForErrors.OrderBy(x => x).ToList(),
        ["forChanged"] = model.AffectedTestsForChanges.OrderBy(x => x).ToList(),
    },
    ["projectDependencies"] = analyzer.ProjectRefEdges.Select(e => new Dictionary<string, object?>
    {
        ["from"] = nodes[e.Item1].name, ["to"] = nodes[e.Item2].name,
    }).ToList(),
    ["leaves"] = nodes.Where(n => n.kind == "member").Select(n => LeafRef(n, withDiags: true, withSig: true)).ToList(),
    ["edges"] = model.Edges.Select(e => new object?[] { e.From, e.To, e.Kind, e.Exact, e.Line, e.Col }).ToList(),
    ["focus"] = focusList,
    ["warnings"] = model.Warnings,
};

var jsonOpts = new JsonSerializerOptions
{
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    WriteIndented = false,
};
string json = JsonSerializer.Serialize(payload, jsonOpts);

if (outAbs != "-")
{
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outAbs))!);
        File.WriteAllText(outAbs, json, new UTF8Encoding(false));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("failed to write JSON output: " + ex.Message);
        return 2;
    }
}

if (jsonOnly)
{
    Console.Out.Write(json);
    Console.Out.Write('\n');
    return 0;
}

// ───────────────────────── 文字摘要（与 codetree_query summary 同一实现） ─────────────────────────
var summary = QueryOps.SummaryFromJson(json, top, hotspots: true);
Console.Out.Write(summary + "\n");
if (focusSb.Length > 0)
{
    Console.Out.Write("\n" + focusSb.ToString().TrimEnd() + "\n");
}
if (outAbs != "-")
    Console.Out.Write("\nFull JSON: " + outAbs + "\n");
return 0;
