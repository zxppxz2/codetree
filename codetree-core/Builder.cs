using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CodeTree;

/// <summary>外部工具定位（.NET / git），便于在受限的插件宿主里工作。</summary>
public static class ToolPaths
{
    public static string Dotnet()
    {
        var env = Environment.GetEnvironmentVariable("CODETREE_DOTNET");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var pf = Environment.GetEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrEmpty(pf))
        {
            var p = Path.Combine(pf, "dotnet", "dotnet.exe");
            if (File.Exists(p)) return p;
        }
        return "dotnet";
    }
}

public sealed class Diag
{
    public string sev { get; set; } = "";
    public string code { get; set; } = "";
    public string msg { get; set; } = "";
    public int line { get; set; }
    public int col { get; set; }
}

public sealed class Node
{
    public int id { get; set; }
    public int parent { get; set; } = -1;
    public string kind { get; set; } = "";
    public string name { get; set; } = "";
    public string full { get; set; } = "";
    public string? file { get; set; }
    public int line { get; set; }
    public int endLine { get; set; }
    public int col { get; set; }
    public string? sig { get; set; }
    public string? project { get; set; }
    public List<int> children { get; set; } = new();
    public List<Diag> diags { get; set; } = new();
    public int err { get; set; }
    public int warn { get; set; }
    public int impCount { get; set; }
    public int leafCount { get; set; }
    public bool impacted { get; set; }
    public bool projImp { get; set; }

    // ── 以下字段仅 WPF 版（语义调用图 / git diff / review 状态）使用，不进入 HTML 版 JSON ──
    [JsonIgnore] public string? docId { get; set; }
    [JsonIgnore] public bool changed { get; set; }
    [JsonIgnore] public int changedCount { get; set; }
    [JsonIgnore] public bool reviewed { get; set; }
    [JsonIgnore] public string? reviewNote { get; set; }
    [JsonIgnore] public bool impactedExact { get; set; }
    [JsonIgnore] public int impExactCount { get; set; }
    [JsonIgnore] public bool isTest { get; set; }
    [JsonIgnore] public List<string> attrs { get; set; } = new();

    [JsonIgnore] public string ident { get; set; } = "";
    [JsonIgnore] public string ownerType { get; set; } = "";
    [JsonIgnore] public List<(string? qual, string name)> calls { get; set; } = new();
}

public sealed class ProjectInfo
{
    public string Name = "", CsprojAbs = "", DirAbs = "", RelCsproj = "";
    public int NodeId;
    public List<string> RefCsprojAbs = new();
    public List<string> Files = new();
}

public sealed class RawDiag
{
    public string File = "";
    public int Line, Col;
    public string Sev = "", Code = "", Msg = "", Proj = "";
}

public sealed class Analyzer
{
    public string Root = "";
    public string SolutionAbs = "";
    public string Config = "Release";
    public string Title = "";
    public string Note = "";
    public bool NoBuild = false;
    public string? BuildLogOverride = null;
    public int? BuildExitOverride = null;
    public bool BuildExternal;
    public string? SaveLogPath = null;
    public string? TempDir = null;

    public List<Node> Nodes = new();
    public List<ProjectInfo> Projects = new();
    public List<(int From, int To)> Edges = new();
    public List<(int From, int To)> ProjectRefEdges = new();
    public bool BuildRan, BuildOk;
    public int BuildExit;
    public long BuildMs;
    public string BuildCmd = "";
    public string SolutionName = "";
    public string BuildLog = "";

    readonly Dictionary<string, Node> _fileByRel = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<int>> _byName = new();
    readonly Dictionary<string, List<int>> _byType = new();

    SyntaxTree _tree = null!;
    string _rel = "";
    string _proj = "";

    // ───────────────────────────── 入口 ─────────────────────────────

    public void Run()
    {
        Root = Path.GetFullPath(Root);
        if (string.IsNullOrEmpty(SolutionAbs)) SolutionAbs = FindSolution();
        SolutionAbs = Path.GetFullPath(SolutionAbs);
        SolutionName = Path.GetFileName(SolutionAbs);
        if (string.IsNullOrEmpty(Title)) Title = Path.GetFileNameWithoutExtension(SolutionAbs);

        if (!NoBuild)
        {
            string log;
            if (BuildLogOverride != null)
            {
                log = File.ReadAllText(BuildLogOverride, Encoding.UTF8);
                BuildExternal = true;
                BuildRan = true;
                BuildExit = BuildExitOverride ?? 0;
                BuildCmd = $"dotnet build \"{Path.GetFileName(SolutionAbs)}\" -c {Config} --nologo -v m";
            }
            else
            {
                (BuildExit, log, BuildMs) = ExecuteBuild();
                BuildRan = true;
                BuildOk = BuildExit == 0;
                if (SaveLogPath != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(SaveLogPath))!);
                    File.WriteAllText(SaveLogPath, log, new UTF8Encoding(false));
                }
            }
            BuildLog = log;
            BuildOk = BuildExit == 0;
        }

        BuildTree();
        var raw = ParseLog(BuildLog);
        AttachDiagnostics(raw);
        ResolveCalls();
        ComputeImpact();
        ComputeCounts(0);
        ComputeProjectImpact();
    }

    string FindSolution()
    {
        var slnx = Directory.GetFiles(Root, "*.slnx", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (slnx != null) return slnx;
        var sln = Directory.GetFiles(Root, "*.sln", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (sln != null) return sln;
        throw new InvalidOperationException("未在工程根目录找到 .slnx/.sln，请用 --solution 指定");
    }

    (int exit, string output, long ms) ExecuteBuild()
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolPaths.Dotnet(),
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "build", SolutionAbs, "-c", Config, "--nologo", "-v", "m", "-nodeReuse:false", "-p:NuGetAudit=false" }) psi.ArgumentList.Add(a);
        BuildCmd = $"dotnet build \"{Path.GetFileName(SolutionAbs)}\" -c {Config} --nologo -v m";

        // 某些受限环境下子进程无法在用户 TEMP 建目录（MSBuild 会直接崩），改用独立的临时目录
        var temp = TempDir ?? Path.Combine(Path.GetTempPath(), "codetree-tmp");
        try { Directory.CreateDirectory(temp); } catch { }
        psi.Environment["TMP"] = temp;
        psi.Environment["TEMP"] = temp;

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        sw.Stop();
        string output = (so.GetAwaiter().GetResult() + "\n" + se.GetAwaiter().GetResult());
        try { Directory.Delete(temp, true); } catch { }
        return (p.ExitCode, output, sw.ElapsedMilliseconds);
    }

    // ───────────────────────────── 树构建 ─────────────────────────────

    Node Add(string kind, string name, string full, int parent)
    {
        var n = new Node { id = Nodes.Count, kind = kind, name = name, full = full, parent = parent };
        Nodes.Add(n);
        if (parent >= 0) Nodes[parent].children.Add(n.id);
        return n;
    }

    string Rel(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    static bool IsIgnored(string file, string projDir)
    {
        var rel = Path.GetRelativePath(projDir, file);
        foreach (var seg in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            if (seg.Equals("bin", StringComparison.OrdinalIgnoreCase) || seg.Equals("obj", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    List<string> ReadProjects()
    {
        var list = new List<string>();
        if (SolutionAbs.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var doc = XDocument.Load(SolutionAbs);
            foreach (var e in doc.Descendants())
            {
                if (e.Name.LocalName != "Project") continue;
                var p = (string?)e.Attribute("Path");
                if (string.IsNullOrWhiteSpace(p)) continue;
                list.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SolutionAbs)!, p.Replace('\\', '/'))));
            }
        }
        else
        {
            var re = new Regex("^Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"[^\"]+\",\\s*\"(?<p>[^\"]+\\.csproj)\"", RegexOptions.Multiline);
            foreach (Match m in re.Matches(File.ReadAllText(SolutionAbs)))
                list.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SolutionAbs)!, m.Groups["p"].Value.Replace('\\', '/'))));
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    void BuildTree()
    {
        var rootNode = Add("solution", Title, SolutionName, -1);
        rootNode.file = Path.GetFileName(SolutionAbs);

        foreach (var csproj in ReadProjects())
        {
            if (!File.Exists(csproj))
            {
                Console.Error.WriteLine("warning: project not found: " + csproj);
                continue;
            }
            var dir = Path.GetDirectoryName(csproj)!;
            var name = Path.GetFileNameWithoutExtension(csproj);
            var pnode = Add("project", name, Rel(csproj), rootNode.id);
            pnode.file = Rel(csproj);
            pnode.project = name;

            var info = new ProjectInfo
            {
                Name = name,
                CsprojAbs = Path.GetFullPath(csproj),
                DirAbs = Path.GetFullPath(dir),
                RelCsproj = Rel(csproj),
                NodeId = pnode.id,
            };

            try
            {
                var doc = XDocument.Load(csproj);
                foreach (var e in doc.Descendants().Where(x => x.Name.LocalName == "ProjectReference"))
                {
                    var inc = (string?)e.Attribute("Include");
                    if (string.IsNullOrWhiteSpace(inc)) continue;
                    try { info.RefCsprojAbs.Add(Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', '/')))); } catch { }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"warning: cannot parse {csproj}: {ex.Message}");
            }

            info.Files = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !IsIgnored(f, dir))
                .Where(f => !IsRemovedByCsproj(f, dir, csproj))
                .OrderBy(f => Path.GetRelativePath(dir, f), StringComparer.OrdinalIgnoreCase)
                .ToList();
            Projects.Add(info);

            var folders = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in info.Files)
            {
                var relDir = Path.GetDirectoryName(Path.GetRelativePath(dir, file))?.Replace('\\', '/') ?? "";
                var parent = GetFolder(relDir, dir, pnode, folders, name);
                var rel = Rel(file);
                var fnode = Add("file", Path.GetFileName(file), rel, parent.id);
                fnode.file = rel;
                fnode.project = name;
                _fileByRel[rel] = fnode;
                ParseFile(file, rel, fnode, name);
            }
        }

        SortChildren(rootNode.id);

        var byCsproj = Projects.ToDictionary(p => p.CsprojAbs, StringComparer.OrdinalIgnoreCase);
        foreach (var p in Projects)
            foreach (var r in p.RefCsprojAbs)
                if (byCsproj.TryGetValue(r, out var target))
                    ProjectRefEdges.Add((p.NodeId, target.NodeId));
    }

    Node GetFolder(string relDir, string projDir, Node pnode, Dictionary<string, Node> folders, string projName)
    {
        if (string.IsNullOrEmpty(relDir)) return pnode;
        if (folders.TryGetValue(relDir, out var n)) return n;
        int idx = relDir.LastIndexOf('/');
        string parentRel = idx < 0 ? "" : relDir[..idx];
        string segment = idx < 0 ? relDir : relDir[(idx + 1)..];
        var parent = GetFolder(parentRel, projDir, pnode, folders, projName);
        var dirAbs = Path.Combine(projDir, relDir.Replace('/', Path.DirectorySeparatorChar));
        var fn = Add("folder", segment, Rel(dirAbs), parent.id);
        fn.project = projName;
        folders[relDir] = fn;
        return fn;
    }

    static bool IsRemovedByCsproj(string file, string projDir, string csproj)
    {
        try
        {
            var doc = XDocument.Load(csproj);
            var rel = Path.GetRelativePath(projDir, file).Replace('\\', '/');
            foreach (var e in doc.Descendants().Where(x => x.Name.LocalName == "Compile"))
            {
                var rm = (string?)e.Attribute("Remove");
                if (string.IsNullOrWhiteSpace(rm)) continue;
                foreach (var pat in rm.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (GlobToRegex(pat).IsMatch(rel)) return true;
            }
        }
        catch { }
        return false;
    }

    static Regex GlobToRegex(string glob)
    {
        var g = glob.Replace('\\', '/').Trim();
        if (g.StartsWith("./", StringComparison.Ordinal)) g = g[2..];
        var sb = new StringBuilder("^");
        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c == '*')
            {
                if (i + 1 < g.Length && g[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                    if (i + 1 < g.Length && g[i + 1] == '/') i++;
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase);
    }

    static List<string> AttrNames(SyntaxList<AttributeListSyntax> lists)
    {
        var res = new List<string>();
        foreach (var a in lists.SelectMany(l => l.Attributes))
        {
            var n = a.Name.ToString();
            int idx = n.LastIndexOf('.');
            if (idx >= 0) n = n[(idx + 1)..];
            if (n.EndsWith("Attribute", StringComparison.Ordinal) && n.Length > "Attribute".Length)
                n = n[..^"Attribute".Length];
            if (n.Length > 0) res.Add(n);
        }
        return res.Distinct(StringComparer.Ordinal).ToList();
    }

    void SortChildren(int id)
    {
        var n = Nodes[id];
        if (n.kind is "project" or "folder")
        {
            n.children.Sort((a, b) =>
            {
                int ka = Nodes[a].kind == "folder" ? 0 : 1;
                int kb = Nodes[b].kind == "folder" ? 0 : 1;
                if (ka != kb) return ka - kb;
                return string.Compare(Nodes[a].name, Nodes[b].name, StringComparison.OrdinalIgnoreCase);
            });
        }
        foreach (var c in n.children) SortChildren(c);
    }

    // ───────────────────────────── C# 语法索引 ─────────────────────────────

    void ParseFile(string absPath, string relPath, Node fnode, string projName)
    {
        string text;
        try { text = File.ReadAllText(absPath); }
        catch { return; }
        _tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));
        _rel = relPath;
        _proj = projName;
        var cu = _tree.GetCompilationUnitRoot();

        var globals = cu.Members.OfType<GlobalStatementSyntax>().ToList();
        if (globals.Count > 0)
        {
            var ls = _tree.GetLineSpan(TextSpan.FromBounds(globals[0].SpanStart, globals[^1].Span.End));
            var leaf = Add("member", "<top-level>", relPath + "::<top-level>", fnode.id);
            FillLeaf(leaf, ls.StartLinePosition.Line + 1, ls.EndLinePosition.Line + 1, ls.StartLinePosition.Character + 1,
                "<top-level statements>", "<top-level>", "");
            foreach (var g in globals) CollectCalls(g, leaf, "", null);
        }

        ProcessMembers(cu.Members, "", fnode, "");
    }

    void FillLeaf(Node leaf, int line, int endLine, int col, string sig, string ident, string ownerType)
    {
        leaf.file = _rel;
        leaf.project = _proj;
        leaf.line = line;
        leaf.endLine = endLine;
        leaf.col = col;
        leaf.sig = sig;
        leaf.ident = ident;
        leaf.ownerType = ownerType;
    }

    void ProcessMembers(SyntaxList<MemberDeclarationSyntax> members, string ns, Node parentNode, string parentTypeFull)
    {
        foreach (var mem in members)
        {
            switch (mem)
            {
                case BaseNamespaceDeclarationSyntax nsd:
                    var nsName = nsd.Name.ToString();
                    var fullNs = ns.Length == 0 ? nsName : ns + "." + nsName;
                    ProcessMembers(nsd.Members, fullNs, parentNode, parentTypeFull);
                    break;
                case TypeDeclarationSyntax td:
                    AddType(td, ns, parentNode, parentTypeFull);
                    break;
                case EnumDeclarationSyntax ed:
                    AddSimpleType(ed.Identifier.Text, ed.Span, ns, parentNode, parentTypeFull);
                    break;
                case DelegateDeclarationSyntax dd:
                    AddSimpleType(dd.Identifier.Text, dd.Span, ns, parentNode, parentTypeFull);
                    break;
            }
        }
    }

    void AddSimpleType(string ident, TextSpan span, string ns, Node parentNode, string parentTypeFull)
    {
        var typeFull = parentTypeFull.Length > 0 ? parentTypeFull + "." + ident : (ns.Length > 0 ? ns + "." + ident : ident);
        var ls = _tree.GetLineSpan(span);
        var tn = Add("type", ident, typeFull, parentNode.id);
        tn.file = _rel;
        tn.project = _proj;
        tn.line = ls.StartLinePosition.Line + 1;
        tn.endLine = ls.EndLinePosition.Line + 1;
        tn.col = ls.StartLinePosition.Character + 1;
    }

    void AddType(TypeDeclarationSyntax td, string ns, Node parentNode, string parentTypeFull)
    {
        var ident = td.Identifier.Text;
        var typeFull = parentTypeFull.Length > 0 ? parentTypeFull + "." + ident : (ns.Length > 0 ? ns + "." + ident : ident);
        var ls = _tree.GetLineSpan(td.Span);
        var tn = Add("type", ident, typeFull, parentNode.id);
        tn.file = _rel;
        tn.project = _proj;
        tn.line = ls.StartLinePosition.Line + 1;
        tn.endLine = ls.EndLinePosition.Line + 1;
        tn.col = ls.StartLinePosition.Character + 1;
        tn.attrs = AttrNames(td.AttributeLists);

        string? baseIdent = null;
        if (td.BaseList is { Types.Count: > 0 })
            baseIdent = LastIdent(td.BaseList.Types[0].Type);

        foreach (var mem in td.Members)
        {
            switch (mem)
            {
                case TypeDeclarationSyntax nested:
                    AddType(nested, ns, tn, typeFull);
                    break;
                case EnumDeclarationSyntax en:
                    AddSimpleType(en.Identifier.Text, en.Span, ns, tn, typeFull);
                    break;
                case MethodDeclarationSyntax md:
                    var ml = MakeLeaf(tn, typeFull, md.Identifier.Text + Params(md.ParameterList), CleanSig(md.ToString()), md.Identifier.Text, ident, md.Span);
                    ml.attrs = AttrNames(md.AttributeLists);
                    CollectCalls(md, ml, ident, baseIdent);
                    break;
                case ConstructorDeclarationSyntax cd:
                    var ctor = MakeLeaf(tn, typeFull, cd.Identifier.Text + Params(cd.ParameterList), CleanSig(cd.ToString()), ident, ident, cd.Span);
                    ctor.attrs = AttrNames(cd.AttributeLists);
                    CollectCalls(cd, ctor, ident, baseIdent);
                    break;
                case DestructorDeclarationSyntax dsd:
                    MakeLeaf(tn, typeFull, "~" + dsd.Identifier.Text + "()", CleanSig(dsd.ToString()), "", ident, dsd.Span);
                    break;
                case OperatorDeclarationSyntax od:
                    var ol = MakeLeaf(tn, typeFull, "operator" + od.OperatorToken.Text + Params(od.ParameterList), CleanSig(od.ToString()), "", ident, od.Span);
                    CollectCalls(od, ol, ident, baseIdent);
                    break;
                case ConversionOperatorDeclarationSyntax co:
                    MakeLeaf(tn, typeFull, "operator " + co.Type + "()", CleanSig(co.ToString()), "", ident, co.Span);
                    break;
            }
        }
    }

    Node MakeLeaf(Node parent, string ownerFull, string name, string sig, string ident, string ownerType, TextSpan span)
    {
        var ls = _tree.GetLineSpan(span);
        var leaf = Add("member", name, ownerFull + "." + name, parent.id);
        FillLeaf(leaf, ls.StartLinePosition.Line + 1, ls.EndLinePosition.Line + 1, ls.StartLinePosition.Character + 1, sig, ident, ownerType);
        return leaf;
    }

    static string Params(ParameterListSyntax p)
    {
        var parts = p.Parameters.Select(x => x.Type?.ToString() ?? "").Where(s => s.Length > 0).ToList();
        var s = "(" + string.Join(", ", parts) + ")";
        return s.Length > 70 ? s[..67] + "...)" : s;
    }

    static string CleanSig(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 220 ? s[..217] + "..." : s;
    }

    static string SimpleName(SimpleNameSyntax s) => s.Identifier.Text;

    static string? LastIdent(TypeSyntax? t) => t switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax g => g.Identifier.Text,
        QualifiedNameSyntax q => LastIdent(q.Right),
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        _ => null,
    };

    void CollectCalls(SyntaxNode scope, Node leaf, string typeIdent, string? baseIdent)
    {
        foreach (var node in scope.DescendantNodes())
        {
            if (node is InvocationExpressionSyntax inv)
            {
                string? name = null, qual = null;
                switch (inv.Expression)
                {
                    case MemberAccessExpressionSyntax ma:
                        name = SimpleName(ma.Name);
                        qual = ma.Expression switch
                        {
                            IdentifierNameSyntax id => id.Identifier.Text,
                            ThisExpressionSyntax => typeIdent,
                            BaseExpressionSyntax => baseIdent,
                            _ => null,
                        };
                        break;
                    case MemberBindingExpressionSyntax mb:
                        name = SimpleName(mb.Name);
                        break;
                    case SimpleNameSyntax sn:
                        name = sn.Identifier.Text;
                        break;
                }
                if (!string.IsNullOrEmpty(name)) leaf.calls.Add((qual, name!));
            }
            else if (node is ObjectCreationExpressionSyntax oc)
            {
                var tn = LastIdent(oc.Type);
                if (tn != null) leaf.calls.Add((tn, tn));
            }
        }
    }

    // ───────────────────────────── 调用图（名字匹配近似） ─────────────────────────────

    static void AddMap(Dictionary<string, List<int>> map, string key, int id)
    {
        if (!map.TryGetValue(key, out var l)) map[key] = l = new();
        l.Add(id);
    }

    void ResolveCalls()
    {
        foreach (var n in Nodes)
        {
            if (n.kind != "member" || n.ident.Length == 0) continue;
            AddMap(_byName, n.ident, n.id);
            if (n.ownerType.Length > 0) AddMap(_byType, n.ownerType + "." + n.ident, n.id);
        }

        var set = new HashSet<long>();
        foreach (var n in Nodes)
        {
            if (n.kind != "member") continue;
            foreach (var (qual, name) in n.calls)
            {
                List<int>? targets = null;
                if (qual != null)
                {
                    if (_byType.TryGetValue(qual + "." + name, out var t)) targets = t;
                    else if (_byName.TryGetValue(name, out var all)) targets = all;
                }
                else
                {
                    if (n.ownerType.Length > 0 && _byType.TryGetValue(n.ownerType + "." + name, out var same)) targets = same;
                    else if (_byName.TryGetValue(name, out var all)) targets = all;
                }
                if (targets == null) continue;
                int added = 0;
                foreach (var t in targets)
                {
                    if (t == n.id) continue;
                    if (added >= 6) break;
                    long key = ((long)n.id << 32) | (uint)t;
                    if (set.Add(key))
                    {
                        Edges.Add((n.id, t));
                        added++;
                    }
                }
            }
        }
    }

    // ───────────────────────────── 构建诊断 ─────────────────────────────

    static string NormSev(string s) =>
        s.StartsWith("err", StringComparison.OrdinalIgnoreCase) || s == "错误" ? "error" : "warning";

    public static List<RawDiag> ParseLog(string log)
    {
        var list = new List<RawDiag>();
        var seen = new HashSet<string>();
        foreach (var raw in log.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            string proj = "";
            var pm = Regex.Match(line, @"\s+\[([^\[\]]+\.(?:csproj|proj|slnx|sln|fsproj|vbproj))\]\s*$", RegexOptions.IgnoreCase);
            if (pm.Success)
            {
                proj = pm.Groups[1].Value;
                line = line[..pm.Index].TrimEnd();
            }

            RawDiag? d = null;
            var m1 = Regex.Match(line,
                @"^(?<file>.+?)\((?<ln>\d+)(?:\s*,\s*(?<col>\d+))?\)\s*:\s*(?<sev>error|warning|错误|警告)\s*(?<code>[A-Za-z]+\d+)\s*[:：]\s*(?<msg>.+)$",
                RegexOptions.IgnoreCase);
            if (m1.Success)
            {
                d = new RawDiag
                {
                    File = m1.Groups["file"].Value.Trim(),
                    Line = int.Parse(m1.Groups["ln"].Value),
                    Col = m1.Groups["col"].Success ? int.Parse(m1.Groups["col"].Value) : 0,
                    Sev = NormSev(m1.Groups["sev"].Value),
                    Code = m1.Groups["code"].Value,
                    Msg = m1.Groups["msg"].Value.Trim(),
                    Proj = proj,
                };
            }
            else
            {
                var m2 = Regex.Match(line,
                    @"^(?<file>.+?)\s*:\s*(?<sev>error|warning|错误|警告)\s*(?<code>[A-Za-z]+\d+)\s*[:：]\s*(?<msg>.+)$",
                    RegexOptions.IgnoreCase);
                if (m2.Success)
                {
                    d = new RawDiag
                    {
                        File = m2.Groups["file"].Value.Trim(),
                        Line = 0,
                        Col = 0,
                        Sev = NormSev(m2.Groups["sev"].Value),
                        Code = m2.Groups["code"].Value,
                        Msg = m2.Groups["msg"].Value.Trim(),
                        Proj = proj,
                    };
                }
            }
            if (d == null) continue;
            var key = $"{d.File}|{d.Line}|{d.Col}|{d.Code}|{d.Msg}";
            if (seen.Add(key)) list.Add(d);
        }
        return list;
    }

    void AttachDiagnostics(List<RawDiag> raws)
    {
        foreach (var raw in raws)
        {
            Node? target = null;
            if (!string.IsNullOrEmpty(raw.File))
            {
                try
                {
                    var f = raw.File.Replace('\\', '/');
                    var abs = Path.IsPathRooted(f) ? Path.GetFullPath(f) : Path.GetFullPath(Path.Combine(Root, f));
                    var rel = Path.GetRelativePath(Root, abs).Replace('\\', '/');
                    if (_fileByRel.TryGetValue(rel, out var fn))
                        target = raw.Line > 0 ? FindAtLine(fn.id, raw.Line) ?? fn : fn;
                }
                catch { }
            }
            target ??= FindProjectFor(raw.Proj, raw.File);
            target ??= Nodes[0];

            var d = new Diag { sev = raw.Sev, code = raw.Code, msg = raw.Msg, line = raw.Line, col = raw.Col };
            if (!target.diags.Any(x => x.sev == d.sev && x.code == d.code && x.line == d.line && x.col == d.col && x.msg == d.msg))
                target.diags.Add(d);
        }
    }

    Node? FindAtLine(int id, int line)
    {
        var n = Nodes[id];
        foreach (var c in n.children)
        {
            var r = FindAtLine(c, line);
            if (r != null) return r;
        }
        if ((n.kind == "type" || n.kind == "member") && n.line > 0 && line >= n.line && line <= n.endLine)
            return n;
        return null;
    }

    Node? FindProjectFor(string proj, string file)
    {
        if (!string.IsNullOrEmpty(proj))
        {
            try
            {
                var pabs = Path.IsPathRooted(proj) ? Path.GetFullPath(proj) : Path.GetFullPath(Path.Combine(Root, proj));
                foreach (var p in Projects)
                    if (string.Equals(p.CsprojAbs, pabs, StringComparison.OrdinalIgnoreCase))
                        return Nodes[p.NodeId];
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(file))
        {
            try
            {
                var fabs = Path.IsPathRooted(file) ? Path.GetFullPath(file) : Path.GetFullPath(Path.Combine(Root, file));
                ProjectInfo? best = null;
                foreach (var p in Projects)
                {
                    var d = p.DirAbs.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (fabs.StartsWith(d, StringComparison.OrdinalIgnoreCase) &&
                        (best == null || p.DirAbs.Length > best.DirAbs.Length))
                        best = p;
                }
                if (best != null) return Nodes[best.NodeId];
            }
            catch { }
        }
        return null;
    }

    // ───────────────────────────── 统计 / 影响分析 ─────────────────────────────

    void ComputeImpact()
    {
        var leaves = Nodes.Where(n => n.kind == "member").ToList();
        var leafById = leaves.ToDictionary(n => n.id);
        var rev = new Dictionary<int, List<int>>();
        foreach (var (a, b) in Edges)
        {
            if (!rev.TryGetValue(b, out var l)) rev[b] = l = new();
            l.Add(a);
        }
        static bool HasErr(Node n) => n.diags.Any(d => d.sev == "error");
        var errIds = leaves.Where(HasErr).Select(n => n.id).ToList();
        var visited = new HashSet<int>(errIds);
        var q = new Queue<int>(errIds);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!rev.TryGetValue(cur, out var callers)) continue;
            foreach (var c in callers)
            {
                if (!visited.Add(c)) continue;
                var cn = leafById[c];
                if (!HasErr(cn)) cn.impacted = true;
                q.Enqueue(c);
            }
        }
    }

    void ComputeCounts(int id)
    {
        var n = Nodes[id];
        int err = n.diags.Count(d => d.sev == "error");
        int warn = n.diags.Count(d => d.sev == "warning");
        int imp = n.kind == "member" && n.impacted ? 1 : 0;
        int leaves = n.kind == "member" ? 1 : 0;
        foreach (var c in n.children)
        {
            ComputeCounts(c);
            var cn = Nodes[c];
            err += cn.err;
            warn += cn.warn;
            imp += cn.impCount;
            leaves += cn.leafCount;
        }
        n.err = err;
        n.warn = warn;
        n.impCount = imp;
        n.leafCount = leaves;
    }

    void ComputeProjectImpact()
    {
        var failing = Projects.Where(p => Nodes[p.NodeId].err > 0).Select(p => p.NodeId).ToHashSet();
        if (failing.Count == 0) return;
        var rev = new Dictionary<int, List<int>>();
        foreach (var (from, to) in ProjectRefEdges)
        {
            if (!rev.TryGetValue(to, out var l)) rev[to] = l = new();
            l.Add(from);
        }
        var seen = new HashSet<int>(failing);
        var q = new Queue<int>(failing);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!rev.TryGetValue(cur, out var refs)) continue;
            foreach (var r in refs)
            {
                if (!seen.Add(r)) continue;
                var rn = Nodes[r];
                if (rn.err == 0) rn.projImp = true;
                q.Enqueue(r);
            }
        }
    }

    public int CountNodes(string kind) => Nodes.Count(n => n.kind == kind);
    public int ImpactedLeaves => Nodes.Count(n => n.kind == "member" && n.impacted);
    public int ImpactedProjects => Nodes.Count(n => n.kind == "project" && n.projImp);

    // ───────────────────────────── 输出 ─────────────────────────────

    public string ToJson()
    {
        var meta = new
        {
            title = Title,
            note = Note,
            root = Root,
            solution = SolutionName,
            generatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            build = new { command = BuildCmd, exitCode = BuildExit, ms = BuildMs, ok = BuildOk, ran = BuildRan, external = BuildExternal },
            stats = new
            {
                projects = CountNodes("project"),
                files = CountNodes("file"),
                types = CountNodes("type"),
                members = CountNodes("member"),
                edges = Edges.Count,
                errors = Nodes[0].err,
                warnings = Nodes[0].warn,
                impacted = ImpactedLeaves,
                impactedProjects = ImpactedProjects,
            },
        };
        var payload = new
        {
            meta,
            nodes = Nodes,
            edges = Edges.Select(e => new[] { e.From, e.To }).ToArray(),
            projectRefs = ProjectRefEdges.Select(e => new[] { e.From, e.To }).ToArray(),
        };
        var opts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        return JsonSerializer.Serialize(payload, opts);
    }
}
