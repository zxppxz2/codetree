using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeTree;

public sealed class UnresolvedSite
{
    public int Caller { get; set; }
    public string? File { get; set; }
    public int Line { get; set; }
    public int Col { get; set; }
    public string Name { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class ExternalCallCount
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class SemanticResult
{
    public bool Success;
    public List<CallEdge> Edges = new();
    public string Summary = "";
    public int ExactEdges, PossibleEdges, UnresolvedExternal, UnresolvedDelegate, UnresolvedOther;
    public List<UnresolvedSite> UnresolvedSites = new();
    public List<ExternalCallCount> ExternalTop = new();
}

internal sealed class RefEntry
{
    public string Path { get; set; } = "";
    public string? ProjectFile { get; set; }
}

internal sealed class MsBuildInfo
{
    public List<string> Defines { get; set; } = new();
    public List<RefEntry> References { get; set; } = new();
    public List<string> Usings { get; set; } = new();
}

internal sealed class MsBuildCacheEntry
{
    public string Stamp { get; set; } = "";
    public MsBuildInfo? Info { get; set; }
}

/// <summary>
/// 语义级调用图：用 Roslyn 的 SemanticModel 解析每个调用点到具体重载/类型。
/// - 非虚、非接口方法、构造、静态方法：精确边（Exact）
/// - 虚方法/接口方法：静态目标 + 所有重写/实现，标为“可能”边
/// - 方法组转换为委托（事件订阅、回调参数、赋值）→ 可能的委托边
/// - 委托调用（DelegateInvoke）、外部库/生成代码：不连边，计入未解析并记录调用点
/// </summary>
public static class SemanticIndexer
{
    private sealed class LeafCtx
    {
        public int NodeId;
        public SyntaxNode Decl = null!;
        public SemanticModel Model = null!;
    }

    private sealed class PendingDispatch
    {
        public int From;
        public string Key = "";
        public int TargetId;
        public bool HasBody;
        public string Kind = "virtual";
        public int Line, Col;
    }

    public static SemanticResult Index(Analyzer a)
    {
        var result = new SemanticResult();
        string tempDir = Environment.GetEnvironmentVariable("CODETREE_TMP")
                         ?? Path.Combine(a.Root, ".codetree", "tmp");
        Directory.CreateDirectory(tempDir);
        try
        {
            IndexCore(a, result, tempDir);
            result.Success = true;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
        return result;
    }

    private static string CachePathOf(string root) => Path.Combine(root, ".codetree", "cache", "msbuild-refs.json");

    private static string StampOf(ProjectInfo p)
    {
        long cs = File.Exists(p.CsprojAbs) ? File.GetLastWriteTimeUtc(p.CsprojAbs).Ticks : 0;
        var assets = Path.Combine(p.DirAbs, "obj", "project.assets.json");
        long assetsTicks = File.Exists(assets) ? File.GetLastWriteTimeUtc(assets).Ticks : 0;
        // v2: cache also stores MSBuild Using items (implicit global usings); older entries miss.
        return "v2:" + cs + ":" + assetsTicks;
    }

    private static Dictionary<string, MsBuildCacheEntry> LoadCache(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, MsBuildCacheEntry>>(File.ReadAllText(path));
                if (d != null) return new Dictionary<string, MsBuildCacheEntry>(d, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }
        return new Dictionary<string, MsBuildCacheEntry>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveCache(string path, Dictionary<string, MsBuildCacheEntry> cache)
    {
        try
        {
            lock (cache)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cache));
                File.Move(tmp, path, true);
            }
        }
        catch { }
    }

    private static string NormalizeName(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 100 ? s[..100] : s;
    }

    private static (int line, int col) Pos(SyntaxNode node)
    {
        var ls = node.SyntaxTree.GetLineSpan(node.Span);
        return (ls.StartLinePosition.Line + 1, ls.StartLinePosition.Character + 1);
    }

    private static bool IsDirectCallee(ExpressionSyntax e)
    {
        var p = e.Parent;
        if (p is InvocationExpressionSyntax inv && inv.Expression == e) return true;
        if (p is MemberAccessExpressionSyntax ma && ma.Name == e && ma.Parent is InvocationExpressionSyntax inv2 && inv2.Expression == ma) return true;
        if (p is MemberBindingExpressionSyntax && p.Parent is InvocationExpressionSyntax) return true;
        return false;
    }

    private static void IndexCore(Analyzer a, SemanticResult result, string tempDir)
    {
        var leafByPos = new Dictionary<(string, int, int), int>();
        var typeByPos = new Dictionary<(string, int, int), int>();
        foreach (var n in a.Nodes)
        {
            if (n.file == null || n.line <= 0) continue;
            var key = (n.file.ToLowerInvariant(), n.line, n.col);
            if (n.kind == "member") leafByPos[key] = n.id;
            else if (n.kind == "type") typeByPos[key] = n.id;
        }

        var byCsproj = a.Projects.ToDictionary(p => p.CsprojAbs, StringComparer.OrdinalIgnoreCase);
        var order = TopoOrder(a.Projects, byCsproj);

        // 并行向 MSBuild 查每个项目的引用路径与预处理符号（带磁盘缓存，csproj / assets 未变时复用）
        var cachePath = CachePathOf(a.Root);
        var cache = LoadCache(cachePath);
        var infos = new ConcurrentDictionary<string, MsBuildInfo>(StringComparer.OrdinalIgnoreCase);
        var errors = new ConcurrentBag<string>();
        Parallel.ForEach(a.Projects, new ParallelOptions { MaxDegreeOfParallelism = 4 }, p =>
        {
            try
            {
                var stamp = StampOf(p);
                MsBuildCacheEntry? hit = null;
                lock (cache)
                    if (cache.TryGetValue(p.CsprojAbs, out var ce) && ce.Stamp == stamp && ce.Info != null) hit = ce;
                if (hit?.Info != null)
                {
                    infos[p.CsprojAbs] = hit.Info;
                    return;
                }
                var info = QueryMsBuild(p, tempDir);
                infos[p.CsprojAbs] = info;
                lock (cache) cache[p.CsprojAbs] = new MsBuildCacheEntry { Stamp = stamp, Info = info };
            }
            catch (Exception ex) { errors.Add(p.Name + ": " + ex.Message); }
        });
        if (!errors.IsEmpty)
            throw new InvalidOperationException("MSBuild 引用查询失败：" + string.Join("; ", errors));
        SaveCache(cachePath, cache);

        var comps = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
        var symbolToLeaf = new Dictionary<string, int>(StringComparer.Ordinal);
        var dispatch = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var edgeSet = new HashSet<(int, int, string)>();
        var pendingDispatch = new List<PendingDispatch>();
        var externalCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        void AddEdge(int from, int to, string kind, bool exact, int line = 0, int col = 0)
        {
            if (from == to) return;
            if (edgeSet.Add((from, to, kind)))
                result.Edges.Add(new CallEdge { From = from, To = to, Kind = kind, Exact = exact, Line = line, Col = col });
        }

        void AddUnresolved(int caller, string? file, int line, int col, string name, string reason)
        {
            if (result.UnresolvedSites.Count >= 1000) return;
            result.UnresolvedSites.Add(new UnresolvedSite
            {
                Caller = caller, File = file, Line = line, Col = col,
                Name = NormalizeName(name), Reason = reason,
            });
        }

        void CountExternal(string name)
        {
            name = NormalizeName(name);
            if (name.Length == 0) return;
            externalCounts[name] = externalCounts.TryGetValue(name, out var c) ? c + 1 : 1;
        }

        static string? Key(ISymbol sym)
        {
            var orig = sym is IMethodSymbol m ? (ISymbol)m.OriginalDefinition : sym;
            return orig.GetDocumentationCommentId();
        }

        void AddDispatch(string from, string to)
        {
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to) return;
            if (!dispatch.TryGetValue(from, out var set))
                dispatch[from] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(to);
        }

        foreach (var proj in order)
        {
            var info = infos[proj.CsprojAbs];
            var parseOpts = new CSharpParseOptions(LanguageVersion.Preview)
                .WithPreprocessorSymbols(info.Defines);
            var trees = new List<SyntaxTree>();
            foreach (var file in proj.Files)
            {
                try
                {
                    if (!File.Exists(file)) continue;
                    trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(file), parseOpts, path: file));
                }
                catch { }
            }
            // SDK 项目通常启用 ImplicitUsings：这些 global using 不在源码文件里，由 MSBuild 的
            // Using 项生成。补一棵合成的 global using 树，否则 File/List/LINQ 等调用会解析失败。
            try
            {
                var gsb = new StringBuilder();
                foreach (var u in info.Usings.Distinct(StringComparer.Ordinal))
                {
                    var name = u.Trim();
                    if (name.Length == 0 || name.Contains(' ') || name.StartsWith("static ", StringComparison.Ordinal)) continue;
                    if (Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.]*$"))
                        gsb.Append("global using global::").Append(name).AppendLine(";");
                }
                if (gsb.Length > 0)
                    trees.Add(CSharpSyntaxTree.ParseText(gsb.ToString(), parseOpts,
                        path: Path.Combine(proj.DirAbs, "obj", "CodeTree.GlobalUsings.g.cs")));
            }
            catch { }

            var refs = new List<MetadataReference>();
            foreach (var r in info.References)
            {
                if (r.ProjectFile != null)
                {
                    string pf;
                    try { pf = Path.GetFullPath(r.ProjectFile); } catch { continue; }
                    if (byCsproj.TryGetValue(pf, out var target) && comps.TryGetValue(target.CsprojAbs, out var targetComp))
                        refs.Add(targetComp.ToMetadataReference());
                }
                else if (File.Exists(r.Path))
                {
                    try { refs.Add(MetadataReference.CreateFromFile(r.Path)); } catch { }
                }
            }

            var comp = CSharpCompilation.Create(
                proj.Name, trees, refs,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true,
                    nullableContextOptions: NullableContextOptions.Enable,
                    concurrentBuild: false));
            comps[proj.CsprojAbs] = comp;

            var leaves = new List<LeafCtx>();
            var types = new List<INamedTypeSymbol>();
            var projectMethods = new List<IMethodSymbol>();

            void RegisterMethod(SyntaxNode node, SemanticModel model, string relFile)
            {
                var span = node.SyntaxTree.GetLineSpan(node.Span);
                var key = (relFile.ToLowerInvariant(), span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
                if (!leafByPos.TryGetValue(key, out int leafId)) return;
                if (model.GetDeclaredSymbol(node) is not IMethodSymbol sym) return;
                string? docId = Key(sym);
                if (docId != null)
                {
                    symbolToLeaf[docId] = leafId;
                    a.Nodes[leafId].docId = docId;
                }
                projectMethods.Add(sym);
                leaves.Add(new LeafCtx { NodeId = leafId, Decl = node, Model = model });
            }

            void RegisterType(TypeDeclarationSyntax td, SemanticModel model, string relFile)
            {
                var span = td.SyntaxTree.GetLineSpan(td.Span);
                var k = (relFile.ToLowerInvariant(), span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
                if (typeByPos.TryGetValue(k, out int tid))
                {
                    if (model.GetDeclaredSymbol(td) is { } ts && a.Nodes[tid].docId == null)
                        a.Nodes[tid].docId = ts.GetDocumentationCommentId();
                }
                if (model.GetDeclaredSymbol(td) is INamedTypeSymbol nts) types.Add(nts);
            }

            void WalkMembers(SyntaxList<MemberDeclarationSyntax> members, SemanticModel model, string relFile)
            {
                foreach (var mem in members)
                {
                    switch (mem)
                    {
                        case BaseNamespaceDeclarationSyntax ns:
                            WalkMembers(ns.Members, model, relFile);
                            break;
                        case TypeDeclarationSyntax td:
                            RegisterType(td, model, relFile);
                            WalkMembers(td.Members, model, relFile);
                            break;
                        case MethodDeclarationSyntax or ConstructorDeclarationSyntax or DestructorDeclarationSyntax
                            or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax:
                            RegisterMethod(mem, model, relFile);
                            break;
                    }
                }
            }

            foreach (var tree in trees)
            {
                var model = comp.GetSemanticModel(tree);
                string relFile = Path.GetRelativePath(a.Root, tree.FilePath).Replace('\\', '/');
                var cuRoot = tree.GetCompilationUnitRoot();
                WalkMembers(cuRoot.Members, model, relFile);
                // 顶层语句（C# 9+）：Builder 在文件节点下建了一个 `<top-level>` 叶子；这里把每条
                // GlobalStatement 注册为同一个叶子的调用范围，否则 Program.cs 顶层调用全部丢失。
                var globals = cuRoot.Members.OfType<GlobalStatementSyntax>().ToList();
                if (globals.Count > 0)
                {
                    var span = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(globals[0].SpanStart, globals[^1].Span.End);
                    var ls = tree.GetLineSpan(span);
                    var key = (relFile.ToLowerInvariant(), ls.StartLinePosition.Line + 1, ls.StartLinePosition.Character + 1);
                    if (leafByPos.TryGetValue(key, out int topLeafId))
                        foreach (var g in globals)
                            leaves.Add(new LeafCtx { NodeId = topLeafId, Decl = g, Model = model });
                }
            }

            // 接口实现关系（FindImplementationForInterfaceMember 在同一项目的语义宇宙里做）
            foreach (var t in types)
            {
                foreach (var iface in t.AllInterfaces)
                {
                    foreach (var im in iface.GetMembers().OfType<IMethodSymbol>())
                    {
                        var ifaceKey = Key(im);
                        if (ifaceKey == null || !symbolToLeaf.ContainsKey(ifaceKey)) continue;
                        if (t.FindImplementationForInterfaceMember(im) is IMethodSymbol impl)
                        {
                            var implKey = Key(impl);
                            if (implKey != null) AddDispatch(ifaceKey, implKey);
                        }
                    }
                }
            }

            // 重写链
            foreach (var m in projectMethods)
            {
                if (m.IsOverride && m.OverriddenMethod != null)
                {
                    var baseKey = Key(m.OverriddenMethod);
                    var derivedKey = Key(m);
                    if (baseKey != null && derivedKey != null) AddDispatch(baseKey, derivedKey);
                }
            }

            // 解析调用点
            foreach (var lc in leaves)
            {
                int leafId = lc.NodeId;
                string? leafFile = a.Nodes[leafId].file;
                foreach (var node in lc.Decl.DescendantNodes())
                {
                    if (node is InvocationExpressionSyntax inv)
                    {
                        var (ln, cl) = Pos(inv);
                        var si = lc.Model.GetSymbolInfo(inv);
                        ISymbol? sym = si.Symbol ?? (si.CandidateSymbols.Length == 1 ? si.CandidateSymbols[0] : null);
                        if (sym is not IMethodSymbol m)
                        {
                            result.UnresolvedOther++;
                            AddUnresolved(leafId, leafFile, ln, cl, inv.Expression.ToString(), "other");
                            continue;
                        }
                        if (m.MethodKind == MethodKind.DelegateInvoke)
                        {
                            result.UnresolvedDelegate++;
                            AddUnresolved(leafId, leafFile, ln, cl, inv.Expression.ToString(), "delegate-invoke");
                            continue;
                        }
                        var key = Key(m);
                        if (key == null)
                        {
                            result.UnresolvedOther++;
                            AddUnresolved(leafId, leafFile, ln, cl, inv.Expression.ToString(), "other");
                            continue;
                        }
                        if (!symbolToLeaf.TryGetValue(key, out int targetId))
                        {
                            result.UnresolvedExternal++;
                            CountExternal((m.ContainingType?.ToDisplayString() ?? "") + "." + m.Name);
                            continue;
                        }

                        bool baseCall = inv.Expression is MemberAccessExpressionSyntax ma
                                        && ma.Expression is BaseExpressionSyntax;
                        if (!baseCall && IsDispatchCall(m))
                        {
                            pendingDispatch.Add(new PendingDispatch
                            {
                                From = leafId,
                                Key = key,
                                TargetId = targetId,
                                HasBody = !m.IsAbstract && m.ContainingType.TypeKind != TypeKind.Interface,
                                Kind = m.ContainingType.TypeKind == TypeKind.Interface ? "interface" : "virtual",
                                Line = ln,
                                Col = cl,
                            });
                        }
                        else
                        {
                            AddEdge(leafId, targetId, "call", true, ln, cl);
                        }
                    }
                    else if (node is ObjectCreationExpressionSyntax oc)
                    {
                        var (ln, cl) = Pos(oc);
                        if (lc.Model.GetSymbolInfo(oc).Symbol is not IMethodSymbol ctor)
                        {
                            result.UnresolvedOther++;
                            AddUnresolved(leafId, leafFile, ln, cl, oc.Type.ToString(), "other");
                            continue;
                        }
                        var key = Key(ctor);
                        if (key != null && symbolToLeaf.TryGetValue(key, out int tid))
                            AddEdge(leafId, tid, "ctor", true, ln, cl);
                        else
                        {
                            result.UnresolvedExternal++;
                            CountExternal(oc.Type.ToString());
                        }
                    }
                    else if (node is IdentifierNameSyntax or GenericNameSyntax or MemberAccessExpressionSyntax)
                    {
                        // 方法组 → 委托（事件订阅、回调参数、赋值等）→ 可能的委托边
                        var expr = (ExpressionSyntax)node;
                        if (IsDirectCallee(expr)) continue;
                        TypeInfo ti;
                        try { ti = lc.Model.GetTypeInfo(expr); } catch { continue; }
                        if (ti.ConvertedType?.TypeKind != TypeKind.Delegate) continue;
                        var targets = new List<IMethodSymbol>();
                        try
                        {
                            var si2 = lc.Model.GetSymbolInfo(expr);
                            if (si2.Symbol is IMethodSymbol sm) targets.Add(sm);
                            else targets.AddRange(lc.Model.GetMemberGroup(expr).OfType<IMethodSymbol>());
                        }
                        catch { continue; }
                        if (targets.Count == 0) continue;
                        var (ln, cl) = Pos(expr);
                        foreach (var sm in targets.Take(4))
                        {
                            var k = Key(sm);
                            if (k != null && symbolToLeaf.TryGetValue(k, out int tid))
                                AddEdge(leafId, tid, "delegate", false, ln, cl);
                        }
                    }
                }
            }
        }

        // 所有项目的接口实现/重写都收集完后，再展开“可能”分派边
        foreach (var pd in pendingDispatch)
        {
            var targets = new HashSet<int>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push(pd.Key);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!seenKeys.Add(cur)) continue;
                if (symbolToLeaf.TryGetValue(cur, out int tid)) targets.Add(tid);
                if (dispatch.TryGetValue(cur, out var next))
                    foreach (var nk in next) if (!seenKeys.Contains(nk)) stack.Push(nk);
            }
            if (!pd.HasBody) targets.Remove(pd.TargetId);
            if (targets.Count == 0)
            {
                result.UnresolvedExternal++;
                CountExternal(pd.Key);
                continue;
            }
            foreach (var tid in targets) AddEdge(pd.From, tid, pd.Kind, false, pd.Line, pd.Col);
        }

        result.ExactEdges = result.Edges.Count(e => e.Exact);
        result.PossibleEdges = result.Edges.Count(e => !e.Exact);
        int delegateEdges = result.Edges.Count(e => e.Kind == "delegate");
        int dispatchEdges = result.PossibleEdges - delegateEdges;
        result.ExternalTop = externalCounts
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
            .Take(30)
            .Select(kv => new ExternalCallCount { Name = kv.Key, Count = kv.Value })
            .ToList();
        int unresolved = result.UnresolvedExternal + result.UnresolvedDelegate + result.UnresolvedOther;
        result.Summary = $"语义调用边：精确 {result.ExactEdges} · 可能 {result.PossibleEdges}（虚/接口分派 {dispatchEdges} + 委托/方法组 {delegateEdges}）" +
                         $"；未连边调用 {unresolved} 处（外部库 {result.UnresolvedExternal} / 委托调用 {result.UnresolvedDelegate} / 其它 {result.UnresolvedOther}）";
    }

    private static bool IsDispatchCall(IMethodSymbol m)
    {
        if (m.IsStatic) return false;
        if (m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor) return false;
        if (m.ContainingType.TypeKind == TypeKind.Interface) return true;
        if (m.ContainingType.TypeKind == TypeKind.Struct) return false;
        if (!(m.IsVirtual || m.IsAbstract || m.IsOverride)) return false;
        if (m.ContainingType.IsSealed || m.IsSealed) return false;
        return true;
    }

    private static List<ProjectInfo> TopoOrder(List<ProjectInfo> projects, Dictionary<string, ProjectInfo> byCsproj)
    {
        var result = new List<ProjectInfo>();
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Visit(ProjectInfo p)
        {
            if (state.TryGetValue(p.CsprojAbs, out int s))
            {
                if (s != 0) return;
            }
            state[p.CsprojAbs] = 1;
            foreach (var r in p.RefCsprojAbs)
                if (byCsproj.TryGetValue(r, out var dep)) Visit(dep);
            state[p.CsprojAbs] = 2;
            result.Add(p);
        }
        foreach (var p in projects) Visit(p);
        return result;
    }

    private static MsBuildInfo QueryMsBuild(ProjectInfo p, string tempDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolPaths.Dotnet(),
            WorkingDirectory = p.DirAbs,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[]
        {
            "msbuild", p.CsprojAbs, "-t:ResolveReferences",
            "-getItem:ReferencePath", "-getItem:Using", "-getProperty:DefineConstants",
            "-p:Configuration=Release", "-p:BuildProjectReferences=false", "-nologo", "-v:q",
        }) psi.ArgumentList.Add(arg);
        psi.Environment["TMP"] = tempDir;
        psi.Environment["TEMP"] = tempDir;

        using var proc = Process.Start(psi)!;
        var so = proc.StandardOutput.ReadToEndAsync();
        var se = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        string stdout = so.GetAwaiter().GetResult();
        string stderr = se.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
            throw new Exception($"msbuild exit {proc.ExitCode}: {Trim(stderr + stdout)}");

        int idx = stdout.IndexOf('{');
        if (idx < 0) throw new Exception("msbuild 未返回 JSON: " + Trim(stdout + stderr));
        using var doc = JsonDocument.Parse(stdout[idx..]);
        var info = new MsBuildInfo();
        if (doc.RootElement.TryGetProperty("Properties", out var props) &&
            props.TryGetProperty("DefineConstants", out var dc))
        {
            info.Defines = (dc.GetString() ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }
        if (doc.RootElement.TryGetProperty("Items", out var items) &&
            items.TryGetProperty("ReferencePath", out var refs))
        {
            foreach (var r in refs.EnumerateArray())
            {
                string? path = r.TryGetProperty("FullPath", out var fp) ? fp.GetString()
                    : (r.TryGetProperty("Identity", out var id) ? id.GetString() : null);
                if (string.IsNullOrEmpty(path)) continue;
                string? projFile = null;
                if (r.TryGetProperty("MSBuildSourceProjectFile", out var msp) &&
                    !string.IsNullOrEmpty(msp.GetString()))
                    projFile = msp.GetString();
                info.References.Add(new RefEntry { Path = path, ProjectFile = projFile });
            }
        }
        if (doc.RootElement.TryGetProperty("Items", out var items2) &&
            items2.TryGetProperty("Using", out var usings))
        {
            foreach (var u in usings.EnumerateArray())
            {
                string? id = u.TryGetProperty("Identity", out var ident) ? ident.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id)) info.Usings.Add(id.Trim());
            }
        }
        return info;
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;
}
