namespace CodeTree;

public sealed class CallEdge
{
    public int From { get; set; }
    public int To { get; set; }
    /// <summary>call | ctor | virtual | interface | syntax</summary>
    public string Kind { get; set; } = "call";
    public bool Exact { get; set; }
    public int Line { get; set; }
    public int Col { get; set; }
}

public sealed class ReviewOptions
{
    public string? BaseRef { get; set; }
}

/// <summary>
/// WPF 版在 Analyzer 之上的一层：语义调用边、两档影响范围、git 改动、review 状态与计数。
/// </summary>
public sealed class ReviewModel
{
    public Analyzer A = null!;
    public List<CallEdge> Edges = new();
    public Dictionary<int, List<CallEdge>> Out = new();
    public Dictionary<int, List<CallEdge>> In = new();

    public HashSet<int> ErrorLeaves = new();
    public HashSet<int> ExactImpacted = new();    // 非错误叶子，沿精确边反向可达
    public HashSet<int> PossibleImpacted = new(); // 非错误叶子，仅沿可能边可达
    public HashSet<int> ChangedLeaves = new();
    public HashSet<int> DirectChangedBranches = new();

    public bool SemanticOk;
    public string SemanticSummary = "";
    public int UnresolvedExternal, UnresolvedDelegate, UnresolvedOther;
    public List<UnresolvedSite> UnresolvedSites = new();
    public List<ExternalCallCount> ExternalTop = new();
    public GitDiffResult Diff = new();
    public string DiffSummary = "";
    public string? BaseRef;
    public Dictionary<int, List<(int Start, int End)>> ChangedRanges = new();
    public HashSet<int> TestLeaves = new();
    public HashSet<int> AffectedTestsForErrors = new();
    public HashSet<int> AffectedTestsForChanges = new();
    public string? ReviewLoadError;
    public Dictionary<string, ReviewItem> ReviewItems = new();
    public List<string> Warnings = new();

    public int ChangedCount => ChangedLeaves.Count;
    public int ReviewedChangedCount => ChangedLeaves.Count(id => A.Nodes[id].reviewed);
    public int ReviewedAllCount => A.Nodes.Count(n => n.kind == "member" && n.reviewed);

    public static ReviewModel Build(Analyzer a, ReviewOptions? options = null)
    {
        var m = new ReviewModel { A = a, BaseRef = options?.BaseRef };
        m.Init();
        return m;
    }

    private void Init()
    {
        // ── 1) 语义调用图（失败则回退语法近似） ──
        SemanticResult? sem = null;
        try { sem = SemanticIndexer.Index(A); }
        catch (Exception ex) { Warnings.Add("语义解析失败，回退语法近似：" + ex.Message); }

        if (sem != null && sem.Success)
        {
            Edges = sem.Edges;
            SemanticOk = true;
            SemanticSummary = sem.Summary;
            UnresolvedExternal = sem.UnresolvedExternal;
            UnresolvedDelegate = sem.UnresolvedDelegate;
            UnresolvedOther = sem.UnresolvedOther;
            UnresolvedSites = sem.UnresolvedSites;
            ExternalTop = sem.ExternalTop;
        }
        else
        {
            Edges = A.Edges.Select(e => new CallEdge { From = e.From, To = e.To, Kind = "syntax", Exact = false }).ToList();
            SemanticOk = false;
            SemanticSummary = "语义解析不可用，已回退语法级名字匹配（只有“可能”边）";
        }

        foreach (var e in Edges)
        {
            if (!Out.TryGetValue(e.From, out var o)) Out[e.From] = o = new();
            o.Add(e);
            if (!In.TryGetValue(e.To, out var i)) In[e.To] = i = new();
            i.Add(e);
        }

        // ── 2) 复位 WPF 侧字段 ──
        foreach (var n in A.Nodes)
        {
            n.impacted = false;
            n.impactedExact = false;
            n.projImp = false;
            n.changed = false;
            n.changedCount = 0;
            n.impExactCount = 0;
            n.reviewed = false;
            n.reviewNote = null;
        }

        // ── 3) 从错误叶子出发，分“精确 / 可能”两档算影响范围 ──
        foreach (var n in A.Nodes)
            if (n.kind == "member" && n.diags.Any(d => d.sev == "error"))
                ErrorLeaves.Add(n.id);

        var exactAll = ReverseReachFromErrors(exactOnly: true);
        var anyAll = ReverseReachFromErrors(exactOnly: false);
        foreach (var id in exactAll)
            if (!ErrorLeaves.Contains(id)) ExactImpacted.Add(id);
        foreach (var id in anyAll)
            if (!ErrorLeaves.Contains(id) && !ExactImpacted.Contains(id)) PossibleImpacted.Add(id);
        foreach (var n in A.Nodes)
        {
            if (n.kind != "member") continue;
            n.impactedExact = ExactImpacted.Contains(n.id);
            n.impacted = ExactImpacted.Contains(n.id) || PossibleImpacted.Contains(n.id);
        }

        // ── 4) 审阅状态持久化用的 id（语义符号 docId 缺失时退化） ──
        foreach (var n in A.Nodes)
        {
            if (n.kind != "member") continue;
            if (string.IsNullOrEmpty(n.docId))
                n.docId = $"syntax:{n.file}:{n.line}:{n.name}";
        }

        // ── 5) git diff → 改动叶子 / 直接改动的枝干 ──
        Diff = GitDiffReader.Read(A.Root, BaseRef);
        DiffSummary = Diff.Summary;
        ApplyDiff(Diff);

        // ── 6) review 状态 ──
        ReviewItems = ReviewStore.Load(A.Root, out var loadErr);
        ReviewLoadError = loadErr;
        if (loadErr != null) Warnings.Add("review.json 读取失败：" + loadErr);
        foreach (var n in A.Nodes)
        {
            if (n.kind != "member" || n.docId == null) continue;
            if (ReviewItems.TryGetValue(n.docId, out var item))
            {
                n.reviewed = item.reviewed;
                n.reviewNote = item.note;
            }
        }

        // ── 7) 测试识别与受影响测试映射（静态调用图近似，测试项目按名字识别） ──
        foreach (var n in A.Nodes)
        {
            if (n.kind == "member") n.isTest = IsTestLeaf(n);
        }
        foreach (var n in A.Nodes)
            if (n.kind == "member" && n.isTest) TestLeaves.Add(n.id);
        AffectedTestsForErrors = TestsReaching(ErrorLeaves);
        AffectedTestsForChanges = TestsReaching(ChangedLeaves);

        // ── 8) 汇总计数 + 项目级影响 ──
        Rollup(A.Nodes[0]);
        ComputeProjectImpact();
    }

    private static readonly HashSet<string> TestAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Fact", "Theory", "Test", "TestMethod", "DataTestMethod", "TestCase", "TestCaseSource", "TestFixture", "TestClass",
    };

    private bool IsTestLeaf(Node n)
    {
        if (n.attrs.Any(a => TestAttrs.Contains(a))) return true;
        if (IsTestProjectName(n.project)) return true;
        if (n.parent >= 0)
        {
            var pn = A.Nodes[n.parent];
            if (pn.kind == "type" && pn.attrs.Any(a => a.Equals("TestFixture", StringComparison.OrdinalIgnoreCase) || a.Equals("TestClass", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool IsTestProjectName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var part in name.Split('.', '-', '_'))
        {
            if (part.Equals("test", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("spec", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("specs", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>从 targets 沿调用图反向 BFS，收集能（直接或间接）到达 targets 的测试叶子。</summary>
    public HashSet<int> TestsReaching(IEnumerable<int> targets)
    {
        var result = new HashSet<int>();
        var seen = new HashSet<int>();
        var q = new Queue<int>();
        foreach (var t in targets)
        {
            if (!seen.Add(t)) continue;
            q.Enqueue(t);
            if (t >= 0 && t < A.Nodes.Count && A.Nodes[t].isTest) result.Add(t);
        }
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!In.TryGetValue(cur, out var incoming)) continue;
            foreach (var e in incoming)
            {
                if (!seen.Add(e.From)) continue;
                if (A.Nodes[e.From].isTest) result.Add(e.From);
                q.Enqueue(e.From);
            }
        }
        return result;
    }

    private HashSet<int> ReverseReachFromErrors(bool exactOnly)
    {
        var seen = new HashSet<int>();
        var q = new Queue<int>(ErrorLeaves);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            if (!In.TryGetValue(cur, out var incoming)) continue;
            foreach (var e in incoming)
            {
                if (exactOnly && !e.Exact) continue;
                if (seen.Add(e.From)) q.Enqueue(e.From);
            }
        }
        return seen;
    }

    private void ApplyDiff(GitDiffResult diff)
    {
        if (!diff.HasChanges) return;

        var leavesByFile = new Dictionary<string, List<Node>>(StringComparer.OrdinalIgnoreCase);
        var branchesByFile = new Dictionary<string, List<Node>>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in A.Nodes)
        {
            if (n.file == null) continue;
            if (n.kind == "member")
            {
                if (!leavesByFile.TryGetValue(n.file, out var l)) leavesByFile[n.file] = l = new();
                l.Add(n);
            }
            else if (n.kind == "type" || n.kind == "file")
            {
                if (!branchesByFile.TryGetValue(n.file, out var l)) branchesByFile[n.file] = l = new();
                l.Add(n);
            }
        }

        foreach (var (file, ranges) in diff.Files)
        {
            leavesByFile.TryGetValue(file, out var leaves);
            if (ranges.Count == 0) continue;

            if (leaves != null)
            {
                foreach (var n in leaves)
                {
                    var hits = ranges
                        .Where(r => r.Start <= n.endLine && r.End >= n.line)
                        .Select(r => (Math.Max(r.Start, n.line), Math.Min(r.End, n.endLine)))
                        .ToList();
                    if (hits.Count > 0)
                    {
                        n.changed = true;
                        ChangedLeaves.Add(n.id);
                        if (!ChangedRanges.TryGetValue(n.id, out var list))
                            ChangedRanges[n.id] = list = new List<(int Start, int End)>();
                        list.AddRange(hits);
                    }
                }
            }

            // 落在函数之外（字段、using、类声明等）的改动：标到最内层枝干
            if (branchesByFile.TryGetValue(file, out var branches))
            {
                foreach (var (start, end) in ranges)
                {
                    bool insideLeaf = leaves != null && leaves.Any(n => start <= n.endLine && end >= n.line);
                    if (insideLeaf) continue;
                    Node? best = null;
                    foreach (var b in branches)
                    {
                        if (b.line <= 0 || start < b.line || start > b.endLine) continue;
                        if (best == null || (b.endLine - b.line) < (best.endLine - best.line)) best = b;
                    }
                    if (best != null)
                    {
                        best.changed = true;
                        DirectChangedBranches.Add(best.id);
                    }
                }
            }
        }

        // 未跟踪的新 .cs 文件：整个文件的叶子都算改动
        foreach (var uf in diff.Untracked)
        {
            if (leavesByFile.TryGetValue(uf, out var leaves))
            {
                foreach (var n in leaves)
                {
                    n.changed = true;
                    ChangedLeaves.Add(n.id);
                    if (!ChangedRanges.TryGetValue(n.id, out var list))
                        ChangedRanges[n.id] = list = new List<(int Start, int End)>();
                    list.Add((n.line, n.endLine));
                }
            }
            else if (branchesByFile.TryGetValue(uf, out var branches))
            {
                foreach (var b in branches.Where(b => b.kind == "file"))
                {
                    b.changed = true;
                    DirectChangedBranches.Add(b.id);
                }
            }
        }
    }

    private void Rollup(Node n)
    {
        int err = n.diags.Count(d => d.sev == "error");
        int warn = n.diags.Count(d => d.sev == "warning");
        int imp = 0, impEx = 0, leaves = 0, changed = 0;
        if (n.kind == "member")
        {
            leaves = 1;
            if (n.impacted) imp = 1;
            if (n.impactedExact) impEx = 1;
            if (n.changed) changed = 1;
        }
        else if (n.changed)
        {
            changed = 1;
        }
        foreach (var cid in n.children)
        {
            var c = A.Nodes[cid];
            Rollup(c);
            err += c.err;
            warn += c.warn;
            imp += c.impCount;
            impEx += c.impExactCount;
            leaves += c.leafCount;
            changed += c.changedCount;
        }
        n.err = err;
        n.warn = warn;
        n.impCount = imp;
        n.impExactCount = impEx;
        n.leafCount = leaves;
        n.changedCount = changed;
    }

    private void ComputeProjectImpact()
    {
        var failing = A.Nodes
            .Where(n => n.kind == "project" && n.err > 0)
            .Select(n => n.id)
            .ToHashSet();
        if (failing.Count == 0) return;

        var rev = new Dictionary<int, List<int>>();
        foreach (var (from, to) in A.ProjectRefEdges)
        {
            if (!rev.TryGetValue(to, out var l)) rev[to] = l = new();
            l.Add(from);
        }
        var seen = new HashSet<int>(failing);
        var q = new Queue<int>(failing);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            if (!rev.TryGetValue(cur, out var refs)) continue;
            foreach (var r in refs)
            {
                if (!seen.Add(r)) continue;
                var rn = A.Nodes[r];
                if (rn.err == 0) rn.projImp = true;
                q.Enqueue(r);
            }
        }
    }

    // ── 查询辅助 ──

    public HashSet<int> ReverseReach(int id, bool exactOnly)
    {
        var seen = new HashSet<int>();
        var q = new Queue<int>();
        q.Enqueue(id);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            if (!In.TryGetValue(cur, out var incoming)) continue;
            foreach (var e in incoming)
            {
                if (exactOnly && !e.Exact) continue;
                if (e.From == id) continue;
                if (seen.Add(e.From)) q.Enqueue(e.From);
            }
        }
        return seen;
    }

    public List<int> CallersOf(int id, bool exact) =>
        (In.TryGetValue(id, out var l) ? l : new List<CallEdge>())
        .Where(e => e.Exact == exact).Select(e => e.From).Distinct().ToList();

    public List<int> CalleesOf(int id, bool exact) =>
        (Out.TryGetValue(id, out var l) ? l : new List<CallEdge>())
        .Where(e => e.Exact == exact).Select(e => e.To).Distinct().ToList();

    public string SaveReview()
    {
        var items = new Dictionary<string, ReviewItem>();
        foreach (var n in A.Nodes)
        {
            if (n.kind != "member" || n.docId == null) continue;
            if (n.reviewed || !string.IsNullOrWhiteSpace(n.reviewNote))
                items[n.docId] = new ReviewItem { reviewed = n.reviewed, note = n.reviewNote };
        }
        ReviewItems = items;
        return ReviewStore.Save(A.Root, items) ?? "";
    }
}
