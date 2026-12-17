using System.Text;
using System.Text.Json;

/// <summary>读取 codetree-cli analyze 产出的 analysis.json，做只读查询（不再运行构建/语义分析）。</summary>
static class QueryOps
{
    sealed class Edge
    {
        public int From, To, Line, Col;
        public string Kind = "";
        public bool Exact;
    }

    sealed class Ctx
    {
        public JsonDocument Doc = null!;
        public JsonElement Root;
        public Dictionary<int, JsonElement> Leaves = new();
        public List<Edge> Edges = new();
        public Dictionary<int, List<Edge>> Fwd = new();
        public Dictionary<int, List<Edge>> Rev = new();
    }

    // ───────────────────────────── 通用 ─────────────────────────────

    static string S(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return "";
        if (!e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : (v.ValueKind == JsonValueKind.Number ? v.ToString() : "");
    }

    static int I(JsonElement e, string name, int def = 0)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return def;
    }

    static bool B(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && I(e, name) != 0);
    }

    static JsonElement? P(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    static Ctx Load(string file)
    {
        var text = File.ReadAllText(file, Encoding.UTF8);
        return Build(JsonDocument.Parse(text));
    }

    static Ctx Build(JsonDocument doc)
    {
        var root = doc.RootElement;
        var c = new Ctx { Doc = doc, Root = root };
        if (root.TryGetProperty("leaves", out var leaves) && leaves.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in leaves.EnumerateArray())
            {
                int id = I(l, "id", -1);
                if (id >= 0) c.Leaves[id] = l;
            }
        }
        if (root.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in edges.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < 4) continue;
                var e = new Edge
                {
                    From = a[0].GetInt32(),
                    To = a[1].GetInt32(),
                    Kind = a[2].ValueKind == JsonValueKind.String ? a[2].GetString() ?? "" : "",
                    Exact = a[3].ValueKind == JsonValueKind.True || (a[3].ValueKind == JsonValueKind.Number && a[3].GetInt32() != 0),
                };
                if (a.GetArrayLength() > 4 && a[4].ValueKind == JsonValueKind.Number) e.Line = a[4].GetInt32();
                if (a.GetArrayLength() > 5 && a[5].ValueKind == JsonValueKind.Number) e.Col = a[5].GetInt32();
                c.Edges.Add(e);
                if (!c.Fwd.TryGetValue(e.From, out var f)) c.Fwd[e.From] = f = new();
                f.Add(e);
                if (!c.Rev.TryGetValue(e.To, out var r)) c.Rev[e.To] = r = new();
                r.Add(e);
            }
        }
        return c;
    }

    public static string SummaryFromJson(string json, int limit, bool hotspots = false)
    {
        var doc = JsonDocument.Parse(json);
        var c = Build(doc);
        return RenderSummary(c, limit, hotspots);
    }

    static string Flags(JsonElement l)
    {
        var f = new List<string>();
        if (I(l, "err") > 0) f.Add("error");
        if (I(l, "warn") > 0) f.Add("warning");
        if (B(l, "changed")) f.Add("changed");
        if (B(l, "reviewed")) f.Add("reviewed");
        if (B(l, "impactedExact")) f.Add("impacted:exact");
        else if (B(l, "impacted")) f.Add("impacted:possible");
        if (B(l, "test")) f.Add("test");
        return f.Count == 0 ? "-" : string.Join(",", f);
    }

    static string Ranges(JsonElement l)
    {
        if (!l.TryGetProperty("changedRanges", out var rr) || rr.ValueKind != JsonValueKind.Array) return "";
        var parts = new List<string>();
        foreach (var r in rr.EnumerateArray())
            if (r.ValueKind == JsonValueKind.Array && r.GetArrayLength() >= 2)
                parts.Add($"L{r[0].GetInt32()}-{r[1].GetInt32()}");
        return parts.Count == 0 ? "" : " ranges " + string.Join(",", parts);
    }

    static string NameOf(Ctx c, int id) =>
        c.Leaves.TryGetValue(id, out var l) ? $"{S(l, "full")} [{S(l, "file")}:{I(l, "line")}]" : $"#{id}";

    static string OwnerType(JsonElement l)
    {
        var t = S(l, "type");
        if (t.Length > 0) return t;
        var full = S(l, "full");
        int p = full.IndexOf('(');
        var head = p >= 0 ? full[..p] : full;
        int dot = head.LastIndexOf('.');
        return dot > 0 ? head[..dot] : "(unknown)";
    }

    static (JsonElement? leaf, string? error) Resolve(Ctx c, string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return (null, "missing --symbol");
        q = q.Trim();
        if (int.TryParse(q, out int id) && c.Leaves.TryGetValue(id, out var byId)) return (byId, null);
        static string Norm(string s) => s.Replace(" ", "");
        var qn = Norm(q);

        List<JsonElement> Pick(Func<JsonElement, bool> pred) => c.Leaves.Values.Where(pred)
            .OrderBy(l => S(l, "project")).ThenBy(l => S(l, "file")).ThenBy(l => I(l, "line")).ToList();

        var stages = new List<List<JsonElement>>
        {
            Pick(l => S(l, "docId") == q),
            Pick(l => string.Equals(S(l, "full"), q, StringComparison.OrdinalIgnoreCase)),
            Pick(l => Norm(S(l, "full")).StartsWith(qn + "(", StringComparison.OrdinalIgnoreCase)),
            Pick(l => string.Equals(S(l, "name"), q, StringComparison.OrdinalIgnoreCase)),
            Pick(l => Norm(S(l, "full")).StartsWith(qn, StringComparison.OrdinalIgnoreCase) ||
                      S(l, "full").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                      S(l, "docId").Contains(q, StringComparison.OrdinalIgnoreCase)),
        };
        foreach (var hits in stages)
        {
            if (hits.Count == 1) return (hits[0], null);
            if (hits.Count > 1)
            {
                var sb = new StringBuilder($"ambiguous symbol '{q}' ({hits.Count} matches); use id, docId or a fuller name:\n");
                foreach (var h in hits.Take(12))
                    sb.AppendLine($"- id={I(h, "id")} docId={S(h, "docId")} :: {S(h, "full")} [{S(h, "file")}:{I(h, "line")}]");
                if (hits.Count > 12) sb.AppendLine($"... {hits.Count - 12} more");
                return (null, sb.ToString().TrimEnd());
            }
        }
        return (null, $"symbol not found: {q}");
    }

    static Dictionary<int, int> Reach(Ctx c, int start, bool forward, bool exactOnly, int maxDepth)
    {
        var dist = new Dictionary<int, int> { [start] = 0 };
        var q = new Queue<int>();
        q.Enqueue(start);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            int d = dist[cur];
            if (maxDepth >= 0 && d >= maxDepth) continue;
            var adj = forward ? c.Fwd : c.Rev;
            if (!adj.TryGetValue(cur, out var list)) continue;
            foreach (var e in list)
            {
                if (exactOnly && !e.Exact) continue;
                int nxt = forward ? e.To : e.From;
                if (dist.ContainsKey(nxt)) continue;
                dist[nxt] = d + 1;
                q.Enqueue(nxt);
            }
        }
        dist.Remove(start);
        return dist;
    }

    static List<Edge>? FindPath(Ctx c, int from, int to, int maxDepth)
    {
        if (from == to) return new List<Edge>();
        var prev = new Dictionary<int, Edge>();
        var dist = new Dictionary<int, int> { [from] = 0 };
        var q = new Queue<int>();
        q.Enqueue(from);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            int d = dist[cur];
            if (maxDepth >= 0 && d >= maxDepth) continue;
            if (!c.Fwd.TryGetValue(cur, out var list)) continue;
            foreach (var e in list)
            {
                if (dist.ContainsKey(e.To)) continue;
                dist[e.To] = d + 1;
                prev[e.To] = e;
                if (e.To == to)
                {
                    var path = new List<Edge>();
                    int x = to;
                    while (x != from) { var pe = prev[x]; path.Add(pe); x = pe.From; }
                    path.Reverse();
                    return path;
                }
                q.Enqueue(e.To);
            }
        }
        return null;
    }

    static string PathText(Ctx c, List<Edge> path, int limit)
    {
        var sb = new StringBuilder();
        if (path.Count == 0) return "(same symbol)";
        for (int i = 0; i < path.Count && i < limit; i++)
        {
            var e = path[i];
            string fromFile = c.Leaves.TryGetValue(e.From, out var fl) ? S(fl, "file") : "";
            string site = e.Line > 0 ? $"{fromFile}:{e.Line}:{e.Col}" : "?";
            sb.AppendLine($"  {NameOf(c, e.From)}");
            sb.AppendLine($"    -> {NameOf(c, e.To)}  [{(e.Exact ? "exact" : "possible")} {e.Kind}, call site {site}]");
        }
        sb.AppendLine($"  => {NameOf(c, path[^1].To)}");
        if (path.Count > limit) sb.AppendLine($"  ... {path.Count - limit} more hops (showing {limit})");
        return sb.ToString().TrimEnd();
    }

    static int CountTestsReaching(Ctx c, int id)
    {
        var seen = new HashSet<int> { id };
        var q = new Queue<int>();
        q.Enqueue(id);
        var tests = new HashSet<int>();
        if (c.Leaves.TryGetValue(id, out var l0) && B(l0, "test")) tests.Add(id);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            if (!c.Rev.TryGetValue(cur, out var rev)) continue;
            foreach (var e in rev)
            {
                if (!seen.Add(e.From)) continue;
                if (c.Leaves.TryGetValue(e.From, out var l) && B(l, "test")) tests.Add(e.From);
                q.Enqueue(e.From);
            }
        }
        return tests.Count;
    }

    // ───────────────────────────── 入口 ─────────────────────────────

    public static int Run(string[] args)
    {
        string? file = null, op = "summary", symbol = null, fromSym = null, toSym = null, direction = "auto";
        int limit = 20, depth = -1;
        bool exactOnly = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException("missing value for " + a);
            switch (a)
            {
                case "--file": file = Next(); break;
                case "--op": op = Next(); break;
                case "--symbol": symbol = Next(); break;
                case "--from": fromSym = Next(); break;
                case "--to": toSym = Next(); break;
                case "--direction": direction = Next(); break;
                case "--depth": depth = int.Parse(Next()); break;
                case "--limit": limit = int.Parse(Next()); break;
                case "--exact-only": exactOnly = true; break;
                case "-h":
                case "--help":
                    Console.WriteLine("""
                        codetree-cli query --file <analysis.json> --op <op> [options]

                        ops:
                          summary | search | node | callers | callees | impact | paths
                          | errors | changes | hotspots | cycles | deadcode | tests | review | unresolved

                        options:
                          --symbol <name|substr|id|docId>    symbol selector (search/node/callers/callees/impact/paths/tests/review)
                          --from <sym> --to <sym>            for paths (call chain)
                          --direction down|up|auto           paths: down = from calls ... to (default auto tries both)
                          --depth <n>                        BFS depth (callers/callees default 1; impact/paths default all)
                          --limit <n>                        max entries printed (default 20)
                          --exact-only                       only follow exact (compiler-bound) edges
                        """);
                    return 0;
                default:
                    Console.Error.WriteLine("unknown query argument: " + a);
                    return 2;
            }
        }
        if (string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("missing --file <analysis.json>");
            return 2;
        }
        if (!File.Exists(file))
        {
            Console.Error.WriteLine($"analysis file not found: {file}. Run `codetree_analyze` first.");
            return 2;
        }
        limit = Math.Clamp(limit, 1, 300);
        Ctx c;
        try { c = Load(file); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("failed to read analysis file: " + ex.Message);
            return 2;
        }

        try
        {
            string text = op switch
            {
                "summary" => RenderSummary(c, limit),
                "search" => OpSearch(c, symbol, limit),
                "node" => OpNode(c, symbol, limit),
                "callers" => OpCallers(c, symbol, limit, depth < 0 ? 1 : depth, exactOnly),
                "callees" => OpCallees(c, symbol, limit, depth < 0 ? 1 : depth, exactOnly),
                "impact" => OpImpact(c, symbol, limit, depth < 0 ? 99 : depth, exactOnly),
                "paths" => OpPaths(c, fromSym, toSym, limit, depth < 0 ? 8 : depth, direction),
                "errors" => OpErrors(c, limit),
                "changes" => OpChanges(c, limit),
                "hotspots" => OpHotspots(c, limit),
                "cycles" => OpCycles(c, limit),
                "deadcode" => OpDeadcode(c, limit),
                "tests" => OpTests(c, symbol, limit),
                "review" => OpReview(c, symbol, limit),
                "unresolved" => OpUnresolved(c, limit),
                _ => $"unknown op: {op}",
            };
            Console.Out.Write(text.TrimEnd() + "\n");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("query failed: " + ex.Message);
            return 2;
        }
    }

    // ───────────────────────────── summary ─────────────────────────────

    static string RenderSummary(Ctx c, int limit, bool hotspots = false)
    {
        var r = c.Root;
        var sb = new StringBuilder();
        sb.AppendLine($"CodeTree analysis — {S(r, "solution")}");
        sb.AppendLine($"Root: {S(r, "root")}");
        sb.AppendLine($"Analysis: {S(r, "analysisId")} · generated {S(r, "generatedAt")}");
        sb.AppendLine("Provenance: compiler=dotnet build · semantic=Roslyn (exact/possible edges) · diff=git · tests/deadcode/hotspots=static heuristic graph");
        var build = P(r, "build");
        if (build is JsonElement b)
        {
            bool ran = B(b, "ran"), ok = B(b, "ok");
            string line = ran
                ? (ok ? "OK" : "FAILED") + $" (exit {I(b, "exitCode")}" +
                  (B(b, "external") ? ", external log" : $", {I(b, "ms") / 1000.0:F1}s") + ") " + S(b, "command")
                : "not run (--no-build)";
            sb.AppendLine("Build: " + line);
        }
        var st = P(r, "stats");
        if (st is JsonElement s)
        {
            sb.AppendLine($"Stats: {I(s, "projects")} projects, {I(s, "files")} files, {I(s, "types")} types, {I(s, "functionLeaves")} function leaves; " +
                          $"errors {I(s, "errors")}, warnings {I(s, "warnings")}");
            sb.AppendLine($"Edges: {I(s, "edges")} total ({I(s, "exactEdges")} exact, {I(s, "possibleEdges")} possible); " +
                          $"changed {I(s, "changedLeaves")} (reviewed {I(s, "reviewedChangedLeaves")}); " +
                          $"exact impacted {I(s, "exactImpactedLeaves")}, possible impacted {I(s, "possibleImpactedLeaves")}");
        }
        var sem = P(r, "semantic");
        if (sem is JsonElement se)
        {
            sb.AppendLine($"Semantic: {(B(se, "ok") ? "ok" : "FALLBACK (syntax-name matching only, not precise)")} — {S(se, "summary")}");
        }
        var diff = P(r, "diff");
        if (diff is JsonElement d)
            sb.AppendLine("Diff: " + S(d, "summary"));
        var review = P(r, "review");
        int errorCount = 0;
        if (review is JsonElement rv)
        {
            var changed = P(rv, "changedLeaves");
            var exactImp = P(rv, "exactImpactedLeaves");
            var possImp = P(rv, "possibleImpactedLeaves");
            var errNodes = P(rv, "errorNodes");
            var warnNodes = P(rv, "warningNodes");
            sb.AppendLine($"Review: changed {I(rv, "changedCount")} (reviewed {I(rv, "reviewedChangedCount")}, unreviewed {I(rv, "changedCount") - I(rv, "reviewedChangedCount")}); " +
                          $"exact impacted {I(rv, "exactImpactedLeavesCount")}, possible impacted {I(rv, "possibleImpactedLeavesCount")}");
            if (errNodes is JsonElement en && en.ValueKind == JsonValueKind.Array)
            {
                errorCount = en.GetArrayLength();
                sb.AppendLine($"Errors ({errorCount}):");
                foreach (var n in en.EnumerateArray().Take(limit))
                {
                    string kind = S(n, "kind");
                    string head = $"  - {S(n, "full")} [{S(n, "file")}:{I(n, "line")}]" + (kind.Length > 0 && kind != "member" ? $" ({kind})" : "");
                    sb.AppendLine(head);
                    if (n.TryGetProperty("diags", out var dgs) && dgs.ValueKind == JsonValueKind.Array)
                        foreach (var dg in dgs.EnumerateArray())
                            if (S(dg, "sev") == "error")
                                sb.AppendLine($"      {S(dg, "code")}: {S(dg, "msg")}  (diag L{I(dg, "line")}:{I(dg, "col")})");
                }
                if (errorCount > limit) sb.AppendLine($"  - ... {errorCount - limit} more");
            }
            if (warnNodes is JsonElement wn && wn.ValueKind == JsonValueKind.Array && wn.GetArrayLength() > 0)
            {
                sb.AppendLine($"Warnings ({wn.GetArrayLength()}):");
                foreach (var n in wn.EnumerateArray().Take(Math.Min(limit, 20)))
                {
                    sb.AppendLine($"  - {S(n, "full")} [{S(n, "file")}:{I(n, "line")}]");
                    if (n.TryGetProperty("diags", out var dgs) && dgs.ValueKind == JsonValueKind.Array)
                        foreach (var dg in dgs.EnumerateArray())
                            if (S(dg, "sev") == "warning")
                                sb.AppendLine($"      {S(dg, "code")}: {S(dg, "msg")}  (diag L{I(dg, "line")}:{I(dg, "col")})");
                }
            }
            if (changed is JsonElement ch && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0)
            {
                sb.AppendLine($"Changed leaves ({ch.GetArrayLength()}, showing up to {limit}):");
                foreach (var l in ch.EnumerateArray().Take(limit))
                    sb.AppendLine($"  - {S(l, "full")} [{S(l, "file")}:{I(l, "line")}]{Ranges(l)} ({Flags(l)})" +
                                  (S(l, "note").Length > 0 ? $" note=\"{S(l, "note")}\"" : ""));
                if (ch.GetArrayLength() > limit) sb.AppendLine($"  - ... {ch.GetArrayLength() - limit} more (use op=changes)");
            }
            if (exactImp is JsonElement ei && ei.ValueKind == JsonValueKind.Array)
            {
                sb.AppendLine($"Exact impacted leaves ({ei.GetArrayLength()}, showing up to {limit}):");
                foreach (var l in ei.EnumerateArray().Take(limit))
                    sb.AppendLine($"  - {S(l, "full")} [{S(l, "file")}:{I(l, "line")}] ({Flags(l)})");
                if (ei.GetArrayLength() > limit) sb.AppendLine($"  - ... {ei.GetArrayLength() - limit} more");
            }
            if (possImp is JsonElement pi && pi.ValueKind == JsonValueKind.Array && pi.GetArrayLength() > 0)
            {
                sb.AppendLine($"Possible impacted leaves ({pi.GetArrayLength()}, showing up to {limit}):");
                foreach (var l in pi.EnumerateArray().Take(limit))
                    sb.AppendLine($"  - {S(l, "full")} [{S(l, "file")}:{I(l, "line")}] ({Flags(l)})");
                if (pi.GetArrayLength() > limit) sb.AppendLine($"  - ... {pi.GetArrayLength() - limit} more");
            }
        }
        var tests = P(r, "tests");
        if (tests is JsonElement ts)
        {
            var te = P(ts, "forErrors");
            var tc = P(ts, "forChanged");
            sb.AppendLine($"Tests: {I(ts, "testLeafCount")} test leaves; affected by errors {te?.GetArrayLength() ?? 0}, by changes {tc?.GetArrayLength() ?? 0}");
            if (te is JsonElement tee && tee.ValueKind == JsonValueKind.Array && tee.GetArrayLength() > 0)
            {
                var names = new List<string>();
                foreach (var idEl in tee.EnumerateArray().Take(Math.Min(limit, 10)))
                    if (idEl.ValueKind == JsonValueKind.Number && c.Leaves.TryGetValue(idEl.GetInt32(), out var l))
                        names.Add(S(l, "full"));
                if (names.Count > 0) sb.AppendLine("  tests for errors: " + string.Join("; ", names));
            }
            if (tc is JsonElement tcc && tcc.ValueKind == JsonValueKind.Array && tcc.GetArrayLength() > 0)
            {
                var names = new List<string>();
                foreach (var idEl in tcc.EnumerateArray().Take(Math.Min(limit, 10)))
                    if (idEl.ValueKind == JsonValueKind.Number && c.Leaves.TryGetValue(idEl.GetInt32(), out var l))
                        names.Add(S(l, "full"));
                if (names.Count > 0) sb.AppendLine("  tests for changes: " + string.Join("; ", names));
            }
        }
        if (sem is JsonElement se2)
        {
            int ext = I(se2, "unresolvedExternal"), del = I(se2, "unresolvedDelegate"), oth = I(se2, "unresolvedOther");
            if (ext + del + oth > 0)
                sb.AppendLine($"Unresolved calls: external {ext}, delegate-invoke {del}, other {oth}" +
                              (P(se2, "externalTop") is JsonElement et && et.ValueKind == JsonValueKind.Array && et.GetArrayLength() > 0
                                  ? $"; top external: {string.Join(", ", et.EnumerateArray().Take(3).Select(x => $"{S(x, "name")}×{I(x, "count")}"))}"
                                  : ""));
        }
        if (r.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array && w.GetArrayLength() > 0)
        {
            sb.AppendLine("Notes:");
            foreach (var x in w.EnumerateArray()) sb.AppendLine("- " + x.GetString());
        }
        if (hotspots)
            sb.AppendLine(OpHotspots(c, Math.Min(limit, 10)));
        return sb.ToString().TrimEnd();
    }

    // ───────────────────────────── ops ─────────────────────────────

    static string OpSearch(Ctx c, string? q, int limit)
    {
        if (string.IsNullOrWhiteSpace(q)) return "usage: --op search --symbol <substr>";
        var hits = c.Leaves.Values.Where(l =>
                S(l, "name").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                S(l, "full").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                S(l, "docId").Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => S(l, "project")).ThenBy(l => S(l, "file")).ThenBy(l => I(l, "line")).ToList();
        var sb = new StringBuilder($"Search '{q}': {hits.Count} matches\n");
        foreach (var l in hits.Take(limit))
        {
            int lid = I(l, "id");
            int inN = c.Rev.TryGetValue(lid, out var r) ? r.Select(e => e.From).Distinct().Count() : 0;
            int outN = c.Fwd.TryGetValue(lid, out var f) ? f.Select(e => e.To).Distinct().Count() : 0;
            sb.AppendLine($"- {S(l, "full")} [{S(l, "file")}:{I(l, "line")}] ({Flags(l)}) id={lid} docId={S(l, "docId")} callers={inN} callees={outN}");
        }
        if (hits.Count > limit) sb.AppendLine($"... {hits.Count - limit} more");
        return sb.ToString();
    }

    static string OpNode(Ctx c, string? q, int limit)
    {
        var (leaf, err) = Resolve(c, q);
        if (leaf is not JsonElement l) return err ?? "symbol not found";
        int id = I(l, "id");
        var sb = new StringBuilder();
        sb.AppendLine($"{S(l, "full")}");
        sb.AppendLine($"id={id} docId={S(l, "docId")}");
        sb.AppendLine($"project={S(l, "project")} type={S(l, "type")} file={S(l, "file")}:{I(l, "line")}-{I(l, "endLine")}");
        if (S(l, "sig").Length > 0) sb.AppendLine($"sig: {S(l, "sig")}");
        sb.AppendLine($"flags: {Flags(l)}{Ranges(l)}");
        if (S(l, "note").Length > 0) sb.AppendLine($"review note: {S(l, "note")}");
        if (l.TryGetProperty("diags", out var dgs) && dgs.ValueKind == JsonValueKind.Array)
            foreach (var d in dgs.EnumerateArray())
                sb.AppendLine($"diag: {S(d, "sev")} {S(d, "code")}: {S(d, "msg")} (L{I(d, "line")}:{I(d, "col")})");
        sb.AppendLine($"Direct callers (exact):");
        var revListExact = c.Rev.TryGetValue(id, out var revE) ? revE : new List<Edge>();
        int n = 0;
        foreach (var e in revListExact.Where(e => e.Exact))
        {
            if (n++ >= limit) { sb.AppendLine($"  ... {revListExact.Count(e => e.Exact) - limit} more"); break; }
            sb.AppendLine($"  - {NameOf(c, e.From)}  at {Site(c, e)}");
        }
        if (n == 0) sb.AppendLine("  none");
        sb.AppendLine($"Direct callers (possible):");
        var revListPossible = c.Rev.TryGetValue(id, out var revP) ? revP : new List<Edge>();
        n = 0;
        foreach (var e in revListPossible.Where(e => !e.Exact))
        {
            if (n++ >= limit) { sb.AppendLine($"  ... {revListPossible.Count(e => !e.Exact) - limit} more"); break; }
            sb.AppendLine($"  - {NameOf(c, e.From)}  at {Site(c, e)} ({e.Kind})");
        }
        if (n == 0) sb.AppendLine("  none");
        sb.AppendLine($"Direct callees (exact):");
        var fwdListExact = c.Fwd.TryGetValue(id, out var fwdE) ? fwdE : new List<Edge>();
        n = 0;
        foreach (var e in fwdListExact.Where(e => e.Exact))
        {
            if (n++ >= limit) { sb.AppendLine($"  ... {fwdListExact.Count(e => e.Exact) - limit} more"); break; }
            sb.AppendLine($"  - {NameOf(c, e.To)}  at {Site(c, e)}");
        }
        if (n == 0) sb.AppendLine("  none");
        sb.AppendLine($"Direct callees (possible):");
        var fwdListPossible = c.Fwd.TryGetValue(id, out var fwdP) ? fwdP : new List<Edge>();
        n = 0;
        foreach (var e in fwdListPossible.Where(e => !e.Exact))
        {
            if (n++ >= limit) { sb.AppendLine($"  ... {fwdListPossible.Count(e => !e.Exact) - limit} more"); break; }
            sb.AppendLine($"  - {NameOf(c, e.To)}  at {Site(c, e)} ({e.Kind})");
        }
        if (n == 0) sb.AppendLine("  none");
        return sb.ToString();
    }

    static string Site(Ctx c, Edge e)
    {
        string fromFile = c.Leaves.TryGetValue(e.From, out var fl) ? S(fl, "file") : "";
        return e.Line > 0 ? $"{fromFile}:{e.Line}:{e.Col}" : "?";
    }

    static string OpCallers(Ctx c, string? q, int limit, int depth, bool exactOnly)
    {
        var (leaf, err) = Resolve(c, q);
        if (leaf is not JsonElement l) return err ?? "symbol not found";
        int id = I(l, "id");
        var reach = Reach(c, id, forward: false, exactOnly, depth);
        var sb = new StringBuilder($"Callers of {S(l, "full")} (depth {depth}{(exactOnly ? ", exact only" : "")}): {reach.Count} function(s)\n");
        if (depth == 1)
        {
            var edges = (c.Rev.TryGetValue(id, out var rev) ? rev : new()).Where(e => !exactOnly || e.Exact)
                .GroupBy(e => e.From).Select(g => g.First())
                .OrderBy(e => S(c.Leaves[e.From], "project")).ThenBy(e => I(c.Leaves[e.From], "line")).ToList();
            foreach (var e in edges.Take(limit))
                sb.AppendLine($"- {S(c.Leaves[e.From], "full")} [{S(c.Leaves[e.From], "file")}:{I(c.Leaves[e.From], "line")}]  at {Site(c, e)} ({(e.Exact ? "exact" : "possible")} {e.Kind})");
            if (edges.Count > limit) sb.AppendLine($"... {edges.Count - limit} more");
        }
        else
        {
            foreach (var kv in reach.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key).Take(limit))
                sb.AppendLine($"- [depth {kv.Value}] {NameOf(c, kv.Key)} ({Flags(c.Leaves[kv.Key])})");
            if (reach.Count > limit) sb.AppendLine($"... {reach.Count - limit} more");
        }
        return sb.ToString().TrimEnd();
    }

    static string OpCallees(Ctx c, string? q, int limit, int depth, bool exactOnly)
    {
        var (leaf, err) = Resolve(c, q);
        if (leaf is not JsonElement l) return err ?? "symbol not found";
        int id = I(l, "id");
        var reach = Reach(c, id, forward: true, exactOnly, depth);
        var sb = new StringBuilder($"Callees of {S(l, "full")} (depth {depth}{(exactOnly ? ", exact only" : "")}): {reach.Count} function(s)\n");
        if (depth == 1)
        {
            var edges = (c.Fwd.TryGetValue(id, out var fwd) ? fwd : new()).Where(e => !exactOnly || e.Exact)
                .GroupBy(e => e.To).Select(g => g.First())
                .OrderBy(e => S(c.Leaves[e.To], "project")).ThenBy(e => I(c.Leaves[e.To], "line")).ToList();
            foreach (var e in edges.Take(limit))
                sb.AppendLine($"- {S(c.Leaves[e.To], "full")} [{S(c.Leaves[e.To], "file")}:{I(c.Leaves[e.To], "line")}]  at {Site(c, e)} ({(e.Exact ? "exact" : "possible")} {e.Kind})");
            if (edges.Count > limit) sb.AppendLine($"... {edges.Count - limit} more");
        }
        else
        {
            foreach (var kv in reach.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key).Take(limit))
                sb.AppendLine($"- [depth {kv.Value}] {NameOf(c, kv.Key)} ({Flags(c.Leaves[kv.Key])})");
            if (reach.Count > limit) sb.AppendLine($"... {reach.Count - limit} more");
        }
        return sb.ToString().TrimEnd();
    }

    static string OpImpact(Ctx c, string? q, int limit, int depth, bool exactOnly)
    {
        var (leaf, err) = Resolve(c, q);
        if (leaf is not JsonElement l) return err ?? "symbol not found";
        int id = I(l, "id");
        var exact = Reach(c, id, forward: false, exactOnly: true, depth);
        var any = Reach(c, id, forward: false, exactOnly: false, depth);
        var poss = any.Keys.Where(k => !exact.ContainsKey(k)).ToHashSet();
        var sb = new StringBuilder();
        sb.AppendLine($"Impact of {S(l, "full")} [{S(l, "file")}:{I(l, "line")}]:");
        sb.AppendLine($"upstream callers (depth {depth}): exact {exact.Count}, possible-only {poss.Count}{(exactOnly ? " (exact-only)" : "")}");
        sb.AppendLine("Exact impacted:");
        foreach (var kv in exact.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key).Take(limit))
            sb.AppendLine($"- [depth {kv.Value}] {NameOf(c, kv.Key)} ({Flags(c.Leaves[kv.Key])})");
        if (exact.Count > limit) sb.AppendLine($"... {exact.Count - limit} more");
        if (exact.Count == 0) sb.AppendLine("  none");
        sb.AppendLine("Possible-only impacted:");
        foreach (var k in poss.OrderBy(k => k).Take(limit))
            sb.AppendLine($"- {NameOf(c, k)} ({Flags(c.Leaves[k])})");
        if (poss.Count > limit) sb.AppendLine($"... {poss.Count - limit} more");
        if (poss.Count == 0) sb.AppendLine("  none");
        return sb.ToString().TrimEnd();
    }

    static string OpPaths(Ctx c, string? fromQ, string? toQ, int limit, int depth, string direction)
    {
        var (fl, e1) = Resolve(c, fromQ);
        if (fl is not JsonElement from) return e1 ?? "missing/invalid --from";
        var (tl, e2) = Resolve(c, toQ);
        if (tl is not JsonElement to) return e2 ?? "missing/invalid --to";
        int f = I(from, "id"), t = I(to, "id");
        var sb = new StringBuilder();
        sb.AppendLine($"From: {NameOf(c, f)}");
        sb.AppendLine($"To:   {NameOf(c, t)}");
        if (direction is "down" or "auto")
        {
            var p = FindPath(c, f, t, depth);
            if (p != null)
            {
                sb.AppendLine($"Path (down, max {depth} hops):");
                sb.AppendLine(PathText(c, p, limit));
                return sb.ToString().TrimEnd();
            }
        }
        if (direction is "up" or "auto")
        {
            var p = FindPath(c, t, f, depth);
            if (p != null)
            {
                sb.AppendLine($"Path (up: 'to' calls ... 'from', max {depth} hops):");
                sb.AppendLine(PathText(c, p, limit));
                return sb.ToString().TrimEnd();
            }
        }
        sb.AppendLine($"No path found within {depth} hops (direction={direction}).");
        return sb.ToString().TrimEnd();
    }

    static string OpErrors(Ctx c, int limit)
    {
        var review = P(c.Root, "review");
        var errNodes = review is JsonElement rv ? P(rv, "errorNodes") : null;
        if (errNodes is not JsonElement en || en.ValueKind != JsonValueKind.Array) return "No build diagnostics in this analysis (was build=false?).";
        var sb = new StringBuilder($"Errors ({en.GetArrayLength()}):\n");
        foreach (var n in en.EnumerateArray().Take(limit))
        {
            sb.AppendLine($"- {S(n, "full")} [{S(n, "file")}:{I(n, "line")}] kind={S(n, "kind")}");
            if (n.TryGetProperty("diags", out var dgs) && dgs.ValueKind == JsonValueKind.Array)
                foreach (var d in dgs.EnumerateArray())
                    if (S(d, "sev") == "error")
                        sb.AppendLine($"    {S(d, "code")}: {S(d, "msg")}  (diag {S(n, "file")}:{I(d, "line")}:{I(d, "col")})");
        }
        if (en.GetArrayLength() > limit) sb.AppendLine($"... {en.GetArrayLength() - limit} more");
        return sb.ToString().TrimEnd();
    }

    static string OpChanges(Ctx c, int limit)
    {
        var review = P(c.Root, "review");
        if (review is not JsonElement rv) return "No review section in analysis.";
        var changed = P(rv, "changedLeaves");
        var branches = P(rv, "directChangedBranches");
        var sb = new StringBuilder();
        int n = changed is JsonElement ch && ch.ValueKind == JsonValueKind.Array ? ch.GetArrayLength() : 0;
        sb.AppendLine($"Changed leaves ({n}):");
        if (changed is JsonElement ch2 && ch2.ValueKind == JsonValueKind.Array)
            foreach (var l in ch2.EnumerateArray().Take(limit))
                sb.AppendLine($"- {S(l, "full")} [{S(l, "file")}:{I(l, "line")}]{Ranges(l)} ({Flags(l)}) id={I(l, "id")}" +
                              (S(l, "note").Length > 0 ? $" note=\"{S(l, "note")}\"" : ""));
        if (n > limit) sb.AppendLine($"... {n - limit} more");
        if (branches is JsonElement br && br.ValueKind == JsonValueKind.Array && br.GetArrayLength() > 0)
        {
            sb.AppendLine($"Changes outside functions ({br.GetArrayLength()}):");
            foreach (var b in br.EnumerateArray().Take(limit))
                sb.AppendLine($"- {S(b, "full")} [{S(b, "file")}:{I(b, "line")}] kind={S(b, "kind")}");
        }
        return sb.ToString().TrimEnd();
    }

    static string OpHotspots(Ctx c, int limit)
    {
        limit = Math.Max(1, Math.Min(limit, 50));
        var leavesById = c.Leaves;
        var inCount = new Dictionary<int, int>();
        var outCount = new Dictionary<int, int>();
        foreach (var e in c.Edges)
        {
            inCount.TryAdd(e.To, 0);
            outCount.TryAdd(e.From, 0);
        }
        foreach (var kv in c.Fwd) outCount[kv.Key] = kv.Value.Select(e => e.To).Distinct().Count();
        foreach (var kv in c.Rev) inCount[kv.Key] = kv.Value.Select(e => e.From).Distinct().Count();
        var typeStats = new Dictionary<string, (int Methods, int In, int Out)>();
        foreach (var kv in leavesById)
        {
            var t = OwnerType(kv.Value);
            typeStats.TryGetValue(t, out var cur);
            typeStats[t] = (cur.Methods + 1, cur.In + (inCount.TryGetValue(kv.Key, out var i) ? i : 0), cur.Out + (outCount.TryGetValue(kv.Key, out var o) ? o : 0));
        }
        var pairCounts = new Dictionary<string, int>();
        foreach (var e in c.Edges)
        {
            if (!leavesById.TryGetValue(e.From, out var fl) || !leavesById.TryGetValue(e.To, out var tl)) continue;
            var ft = OwnerType(fl); var tt = OwnerType(tl);
            if (ft == tt) continue;
            var k = ft + " -> " + tt;
            pairCounts[k] = pairCounts.TryGetValue(k, out var n) ? n + 1 : 1;
        }
        var sb = new StringBuilder();
        sb.AppendLine("Hotspots (static call graph; counts are distinct neighbors unless noted):");
        sb.AppendLine("Types by method count:");
        foreach (var kv in typeStats.OrderByDescending(kv => kv.Value.Methods).ThenBy(kv => kv.Key).Take(limit))
            sb.AppendLine($"- {kv.Value.Methods} methods: {kv.Key} (fan-in {kv.Value.In}, fan-out {kv.Value.Out})");
        sb.AppendLine("Functions by fan-in (callers):");
        foreach (var kv in leavesById.OrderByDescending(kv => inCount.TryGetValue(kv.Key, out var v) ? v : 0).Take(limit))
        {
            var v = inCount.TryGetValue(kv.Key, out var x) ? x : 0;
            sb.AppendLine($"- {v} callers / {outCount.GetValueOrDefault(kv.Key)} callees: {S(kv.Value, "full")} [{S(kv.Value, "file")}:{I(kv.Value, "line")}]");
        }
        sb.AppendLine("Functions by fan-out (callees):");
        foreach (var kv in leavesById.OrderByDescending(kv => outCount.TryGetValue(kv.Key, out var v) ? v : 0).Take(limit))
        {
            var v = outCount.TryGetValue(kv.Key, out var x) ? x : 0;
            sb.AppendLine($"- {v} callees / {inCount.GetValueOrDefault(kv.Key)} callers: {S(kv.Value, "full")} [{S(kv.Value, "file")}:{I(kv.Value, "line")}]");
        }
        sb.AppendLine("Top cross-type dependencies (call-site counts):");
        foreach (var kv in pairCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(limit))
            sb.AppendLine($"- {kv.Value}: {kv.Key}");
        var kinds = c.Edges.GroupBy(e => e.Kind + (e.Exact ? ":exact" : ":possible")).OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}={g.Count()}");
        sb.AppendLine("Edge kinds: " + string.Join(", ", kinds));
        // review hotspots: changed / error / impacted leaves sorted by fan-in
        var hot = leavesById.Where(kv => B(kv.Value, "changed") || I(kv.Value, "err") > 0 || B(kv.Value, "impacted") || B(kv.Value, "impactedExact"))
            .OrderByDescending(kv => inCount.TryGetValue(kv.Key, out var v) ? v : 0).Take(limit).ToList();
        if (hot.Count > 0)
        {
            sb.AppendLine("Review hotspots (changed/error/impacted, sorted by fan-in):");
            foreach (var kv in hot)
                sb.AppendLine($"- {inCount.GetValueOrDefault(kv.Key)} callers, {CountTestsReaching(c, kv.Key)} test(s): {S(kv.Value, "full")} [{S(kv.Value, "file")}:{I(kv.Value, "line")}] ({Flags(kv.Value)})");
        }
        return sb.ToString().TrimEnd();
    }

    static string OpCycles(Ctx c, int limit)
    {
        var sb = new StringBuilder();
        // type-level SCC
        var typeAdj = new Dictionary<string, HashSet<string>>();
        foreach (var e in c.Edges)
        {
            if (!c.Leaves.TryGetValue(e.From, out var fl) || !c.Leaves.TryGetValue(e.To, out var tl)) continue;
            var a = OwnerType(fl); var b = OwnerType(tl);
            if (a == b) continue;
            if (!typeAdj.TryGetValue(a, out var set)) typeAdj[a] = set = new();
            set.Add(b);
        }
        var sccs = StronglyConnected(typeAdj.Keys, n => typeAdj.TryGetValue(n, out var s) ? s : Enumerable.Empty<string>());
        var cyclic = sccs.Where(scc => scc.Count > 1).OrderByDescending(scc => scc.Count).Take(limit).ToList();
        sb.AppendLine($"Type-level cycles (SCCs, {cyclic.Count} shown{(cyclic.Count >= limit ? "+" : "")}):");
        foreach (var scc in cyclic) sb.AppendLine("- " + string.Join(" <-> ", scc.OrderBy(x => x)));
        if (cyclic.Count == 0) sb.AppendLine("  none");
        // project-level
        var projAdj = new Dictionary<string, HashSet<string>>();
        var projNodes = new HashSet<string>();
        if (c.Root.TryGetProperty("projectDependencies", out var pd) && pd.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in pd.EnumerateArray())
            {
                var a = S(x, "from"); var b = S(x, "to");
                if (a.Length == 0 || b.Length == 0) continue;
                projNodes.Add(a); projNodes.Add(b);
                if (!projAdj.TryGetValue(a, out var set)) projAdj[a] = set = new();
                set.Add(b);
            }
        }
        var pscc = StronglyConnected(projNodes, n => projAdj.TryGetValue(n, out var s) ? s : Enumerable.Empty<string>())
            .Where(scc => scc.Count > 1).OrderByDescending(scc => scc.Count).Take(limit).ToList();
        sb.AppendLine($"Project-level cycles: {(pscc.Count == 0 ? "none" : "")}");
        foreach (var scc in pscc) sb.AppendLine("- " + string.Join(" <-> ", scc.OrderBy(x => x)));
        return sb.ToString().TrimEnd();
    }

    static List<List<string>> StronglyConnected(IEnumerable<string> nodes, Func<string, IEnumerable<string>> next)
    {
        int index = 0;
        var idx = new Dictionary<string, int>();
        var low = new Dictionary<string, int>();
        var onStack = new HashSet<string>();
        var stack = new Stack<string>();
        var result = new List<List<string>>();
        void Visit(string v)
        {
            idx[v] = low[v] = ++index;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in next(v))
            {
                if (!idx.ContainsKey(w))
                {
                    Visit(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w)) low[v] = Math.Min(low[v], idx[w]);
            }
            if (low[v] == idx[v])
            {
                var comp = new List<string>();
                string w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    comp.Add(w);
                } while (w != v);
                result.Add(comp);
            }
        }
        foreach (var v in nodes) if (!idx.ContainsKey(v)) Visit(v);
        return result;
    }

    static string OpDeadcode(Ctx c, int limit)
    {
        var incoming = new HashSet<int>();
        foreach (var e in c.Edges) incoming.Add(e.To);
        var candidates = c.Leaves.Values.Where(l =>
                !incoming.Contains(I(l, "id")) &&
                !B(l, "test") &&
                !S(l, "name").StartsWith("Main", StringComparison.Ordinal) &&
                !S(l, "full").EndsWith(".Main()", StringComparison.Ordinal) &&
                !S(l, "full").Contains("<top-level>", StringComparison.Ordinal))
            .OrderBy(l => S(l, "project")).ThenBy(l => S(l, "file")).ThenBy(l => I(l, "line")).ToList();
        var sb = new StringBuilder($"Dead-code candidates (zero incoming call edges, excluding Main and test leaves): {candidates.Count}\n");
        sb.AppendLine("NOTE: heuristic — XAML/event/reflection/external entry points are NOT linked, so verify before deleting.");
        foreach (var l in candidates.Take(limit))
            sb.AppendLine($"- {S(l, "full")} [{S(l, "file")}:{I(l, "line")}] ({Flags(l)}) id={I(l, "id")}");
        if (candidates.Count > limit) sb.AppendLine($"... {candidates.Count - limit} more");
        return sb.ToString().TrimEnd();
    }

    static string OpTests(Ctx c, string? q, int limit)
    {
        if (!string.IsNullOrWhiteSpace(q))
        {
            var (leaf, err) = Resolve(c, q);
            if (leaf is not JsonElement l) return err ?? "symbol not found";
            int id = I(l, "id");
            var reach = Reach(c, id, forward: false, exactOnly: false, -1);
            var tests = reach.Keys.Where(k => c.Leaves.TryGetValue(k, out var x) && B(x, "test")).ToList();
            if (B(l, "test")) tests.Add(id);
            var sb = new StringBuilder($"Tests reaching {S(l, "full")}: {tests.Distinct().Count()}\n");
            foreach (var t in tests.Distinct().Take(limit)) sb.AppendLine($"- {NameOf(c, t)}");
            if (tests.Count == 0) sb.AppendLine("  none (static call graph only; tests may reach it via reflection/XAML/delegates not linked)");
            return sb.ToString().TrimEnd();
        }
        var root = c.Root;
        if (!root.TryGetProperty("tests", out var ts)) return "No tests section in analysis.";
        var sb2 = new StringBuilder();
        sb2.AppendLine($"Test leaves: {I(ts, "testLeafCount")}");
        foreach (var prop in new[] { "forErrors", "forChanged" })
        {
            if (ts.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                sb2.AppendLine($"{prop} ({arr.GetArrayLength()}):");
                int n = 0;
                foreach (var idEl in arr.EnumerateArray())
                {
                    if (n++ >= limit) { sb2.AppendLine($"... {arr.GetArrayLength() - limit} more"); break; }
                    int id = idEl.GetInt32();
                    sb2.AppendLine($"- {NameOf(c, id)}");
                }
                if (arr.GetArrayLength() == 0) sb2.AppendLine("  none");
            }
        }
        return sb2.ToString().TrimEnd();
    }

    static string OpReview(Ctx c, string? q, int limit)
    {
        if (!string.IsNullOrWhiteSpace(q))
        {
            var (leaf, err) = Resolve(c, q);
            if (leaf is not JsonElement l) return err ?? "symbol not found";
            return $"{S(l, "full")} [{S(l, "file")}:{I(l, "line")}]: reviewed={B(l, "reviewed")}" +
                   (S(l, "note").Length > 0 ? $" note=\"{S(l, "note")}\"" : "");
        }
        var changed = P(P(c.Root, "review") ?? default, "changedLeaves");
        var sb = new StringBuilder();
        if (changed is JsonElement ch && ch.ValueKind == JsonValueKind.Array)
        {
            var list = ch.EnumerateArray().ToList();
            sb.AppendLine($"Changed leaves review status: {list.Count(x => B(x, "reviewed"))} reviewed / {list.Count} changed");
            foreach (var l in list.Take(limit))
                sb.AppendLine($"- [{(B(l, "reviewed") ? "x" : " ")}] {S(l, "full")} [{S(l, "file")}:{I(l, "line")}]" +
                              (S(l, "note").Length > 0 ? $" note=\"{S(l, "note")}\"" : ""));
            if (list.Count > limit) sb.AppendLine($"... {list.Count - limit} more");
        }
        return sb.ToString().TrimEnd();
    }

    static string OpUnresolved(Ctx c, int limit)
    {
        var sem = P(c.Root, "semantic");
        if (sem is not JsonElement se) return "No semantic section in analysis.";
        var sb = new StringBuilder();
        sb.AppendLine($"Semantic ok: {B(se, "ok")}");
        sb.AppendLine($"Unresolved calls: external {I(se, "unresolvedExternal")}, delegate-invoke {I(se, "unresolvedDelegate")}, other {I(se, "unresolvedOther")}");
        if (se.TryGetProperty("externalTop", out var et) && et.ValueKind == JsonValueKind.Array && et.GetArrayLength() > 0)
        {
            sb.AppendLine("Top external callees:");
            foreach (var x in et.EnumerateArray().Take(Math.Min(limit, 15)))
                sb.AppendLine($"- {S(x, "name")} ×{I(x, "count")}");
        }
        if (se.TryGetProperty("unresolvedSites", out var us) && us.ValueKind == JsonValueKind.Array && us.GetArrayLength() > 0)
        {
            var sites = us.EnumerateArray().OrderBy(x => S(x, "reason")).ThenBy(x => S(x, "file")).ThenBy(x => I(x, "line")).ToList();
            sb.AppendLine($"Unresolved call sites (non-external, {sites.Count} stored):");
            foreach (var x in sites.Take(limit))
                sb.AppendLine($"- {S(x, "reason")}: {S(x, "name")} at {S(x, "file")}:{I(x, "line")}:{I(x, "col")} (caller #{I(x, "caller")})");
            if (sites.Count > limit) sb.AppendLine($"... {sites.Count - limit} more");
        }
        return sb.ToString().TrimEnd();
    }
}
