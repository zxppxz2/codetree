using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CodeTree;

namespace CodeTree.Wpf;

/// <summary>
/// 手绘的图形化工程树：横向分叉（root 在左、子节点在右），连边为贝塞尔曲线。
/// 支持滚轮缩放、拖拽平移、单击枝干展开/折叠、点击叶子高亮调用关联并淡化无关节点。
/// 整个画布在一个 DrawingContext 里绘制，节点命中测试用自己的矩形表。
/// </summary>
public sealed class TreeCanvas : FrameworkElement
{
    private const double RowStep = 32.0;
    private const double HGap = 64.0;
    private const double PadL = 8.0;
    private const double PadR = 8.0;
    private const double CaretW = 13.0;
    private const double KindGap = 6.0;
    private const double NodeH = 26.0;
    private const double MinScale = 0.05;
    private const double MaxScale = 3.0;

    private static readonly Typeface UiFace = new(Palette.UiFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiSemi = new(Palette.UiFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoFace = new(Palette.MonoFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly Pen EdgePen = MakePen(Palette.Edge, 1.4);
    private static readonly Pen EdgeErrPen = MakePen(Palette.EdgeErr, 1.4);
    private static readonly Pen EdgeImpPen = MakePen(Palette.EdgeImp, 1.4);
    private static readonly Pen CallerArcPen = MakeDashedPen(Palette.Blue, 1.8);
    private static readonly Pen CalleeArcPen = MakeDashedPen(Palette.Teal, 1.8);
    private static readonly Pen SelRingPen = MakePen(Palette.Blue, 2.6);
    private static readonly Dictionary<(Brush, double), Pen> PenCache = new();

    private sealed class Vis
    {
        public FormattedText Name = null!;
        public FormattedText Kind = null!;
        public List<(FormattedText Text, Brush Bg, double W)> Badges = new();
        public Brush Fill = Palette.White;
        public Brush Border = Palette.FileBorder;
        public Brush NameBrush = Palette.Ink;
        public Brush KindBrush = Palette.KindGray;
        public double Width;
    }

    private Analyzer? _a;
    private ReviewModel? _m;
    private readonly Dictionary<int, Vis> _vis = new();
    private readonly HashSet<int> _expanded = new();
    private readonly Dictionary<int, Rect> _rects = new();
    private readonly List<(int Parent, int Child, Geometry Geo)> _edges = new();
    private readonly Dictionary<int, List<int>> _fwd = new();
    private readonly Dictionary<int, List<int>> _rev = new();
    private Rect _bounds = Rect.Empty;

    private double _scale = 1.0, _tx, _ty, _dip = 1.0;
    private bool _needFit;
    private FormattedText _caretDown = null!, _caretRight = null!;

    private int? _hover;
    private bool _focusMode = true;
    private HashSet<int>? _focusSet, _selCallers, _selCallees, _selAffected;
    private bool _focusDim;

    private bool _mouseDown, _panning;
    private int? _pressNode;
    private Point _pressPoint, _panStart;
    private double _panTx, _panTy;

    public Analyzer? Data => _a;
    public int? SelectedId { get; private set; }
    public event Action<Node?>? SelectionChanged;
    public event Action<double>? ViewChanged;

    public bool FocusMode
    {
        get => _focusMode;
        set
        {
            if (_focusMode == value) return;
            _focusMode = value;
            RecomputeFocus();
            InvalidateVisual();
        }
    }

    public TreeCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        SnapsToDevicePixels = true;
        ToolTipService.SetInitialShowDelay(this, 450);
        ToolTipService.SetShowDuration(this, 20000);
    }

    // ───────────────────────────── 数据 ─────────────────────────────

    public void SetData(ReviewModel model)
    {
        _m = model;
        var a = model.A;
        _a = a;
        _hover = null;
        SelectedId = null;
        try { _dip = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { _dip = 1.0; }
        _vis.Clear();
        foreach (var n in a.Nodes) _vis[n.id] = BuildVisual(n);
        _caretDown = Ft("▾", 10, Palette.KindGray, UiFace);
        _caretRight = Ft("▸", 10, Palette.KindGray, UiFace);

        _fwd.Clear();
        _rev.Clear();
        var seenEdges = new HashSet<(int, int)>();
        foreach (var e in model.Edges)
        {
            if (!seenEdges.Add((e.From, e.To))) continue;
            if (!_fwd.TryGetValue(e.From, out var l)) _fwd[e.From] = l = new();
            l.Add(e.To);
            if (!_rev.TryGetValue(e.To, out var r)) _rev[e.To] = r = new();
            r.Add(e.From);
        }

        // 默认只展开到主干（项目）层级：9 个左右的项目一眼可见、缩放可读；
        // 错误路径可通过右侧“错误节点”列表点击定位，或点工具栏“展开错误路径”。
        _expanded.Clear();
        _expanded.Add(0);

        RebuildLayout();
        RecomputeFocus();
        _needFit = true;
        if (ActualWidth > 10 && ActualHeight > 10)
        {
            _needFit = false;
            FitView();
        }
        InvalidateVisual();
        SelectionChanged?.Invoke(null);
    }

    private Vis BuildVisual(Node n)
    {
        var v = new Vis();
        bool hasErr = n.diags.Any(d => d.sev == "error");
        bool hasWarn = n.diags.Any(d => d.sev == "warning");
        string kindLabel = n.kind switch
        {
            "solution" => "SOL",
            "project" => "PROJ",
            "folder" => "DIR",
            "file" => "FILE",
            "type" => "TYPE",
            "member" => "FN",
            _ => n.kind.ToUpperInvariant(),
        };

        switch (n.kind)
        {
            case "solution":
                v.Fill = Palette.SolutionFill; v.Border = Palette.SolutionFill;
                v.NameBrush = Palette.White; v.KindBrush = Palette.SolutionKind;
                break;
            case "project":
                v.Fill = Palette.ProjFill; v.Border = Palette.ProjBorder;
                v.NameBrush = Palette.Ink; v.KindBrush = Palette.ProjBlue;
                break;
            case "folder":
                v.Fill = Palette.FolderFill; v.Border = Palette.FolderBorder;
                v.NameBrush = Palette.Ink; v.KindBrush = Palette.KindGray;
                break;
            case "file":
                v.Fill = Palette.White; v.Border = Palette.FileBorder;
                v.NameBrush = Palette.Ink; v.KindBrush = Palette.KindGray;
                break;
            case "type":
                v.Fill = Palette.TypeFill; v.Border = Palette.TypeBorder;
                v.NameBrush = Palette.Ink; v.KindBrush = Palette.TypePurple;
                break;
            default:
                v.Fill = Palette.White; v.Border = Palette.FileBorder;
                v.NameBrush = Palette.Ink; v.KindBrush = Palette.LeafGreen;
                break;
        }

        if (n.kind != "solution")
        {
            bool changed = n.kind == "member" ? n.changed : n.changedCount > 0;
            if (hasErr || n.err > 0) { v.Fill = Palette.ErrFill; v.Border = Palette.Err; }
            else if (changed) { v.Fill = Palette.ChangedFill; v.Border = Palette.Blue; }
            else if (n.projImp || n.impCount > 0 || (n.kind == "member" && n.impacted)) { v.Fill = Palette.ImpFill; v.Border = Palette.Imp; }
            else if (hasWarn || n.warn > 0) { v.Fill = Palette.WarnFill; v.Border = Palette.WarnBorder; }
        }

        string shown = Truncate(n.name, 12.5, n.kind == "member" ? 230 : 200, UiFace);
        v.Name = Ft(shown, 12.5, v.NameBrush, UiFace);
        v.Kind = Ft(kindLabel, 9.5, v.KindBrush, UiSemi);

        void AddBadge(string text, Brush bg, Brush? fg = null)
        {
            var ft = Ft(text, 10.5, fg ?? Palette.Ink, UiSemi);
            v.Badges.Add((ft, bg, ft.Width + 8));
        }
        if (n.err > 0) AddBadge("✕ " + n.err, Palette.ErrBadge, Palette.Err);
        if (n.warn > 0) AddBadge("⚠ " + n.warn, Palette.WarnBadge, Palette.Warn);
        if (n.kind == "member")
        {
            if (n.changed) AddBadge("✎ 改动", Palette.ChangedBadge, Palette.ProjBlue);
            if (n.reviewed) AddBadge("✓ 已审", Palette.GreenFill, Palette.Green);
        }
        else if (n.changedCount > 0)
        {
            AddBadge("✎ " + n.changedCount, Palette.ChangedBadge, Palette.ProjBlue);
        }
        if (n.kind == "member" && n.impacted)
            AddBadge(n.impactedExact ? "▲ 受影响" : "▲ 可能", Palette.ImpBadge, Palette.Imp);
        else if (n.impCount > 0) AddBadge("▲ " + n.impCount, Palette.ImpBadge, Palette.Imp);
        if (n.projImp) AddBadge("▲ 依赖", Palette.ImpBadge, Palette.Imp);

        double w = PadL + CaretW + v.Kind.Width + KindGap + v.Name.Width + PadR;
        foreach (var b in v.Badges) w += 5 + b.W;
        v.Width = w + 2;
        return v;
    }

    private FormattedText Ft(string text, double size, Brush brush, Typeface face) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, _dip);

    private string Truncate(string text, double size, double maxW, Typeface face)
    {
        var ft = Ft(text, size, Palette.Ink, face);
        if (ft.Width <= maxW) return text;
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            var trial = Ft(text[..mid] + "…", size, Palette.Ink, face);
            if (trial.Width <= maxW) lo = mid; else hi = mid - 1;
        }
        return lo <= 0 ? "…" : text[..lo].TrimEnd() + "…";
    }

    // ───────────────────────────── 布局 ─────────────────────────────

    private void RebuildLayout()
    {
        _rects.Clear();
        _edges.Clear();
        if (_a == null)
        {
            _bounds = Rect.Empty;
            return;
        }

        var depthWidth = new Dictionary<int, double>();
        void Measure(Node n, int depth)
        {
            double w = _vis[n.id].Width;
            if (!depthWidth.TryGetValue(depth, out var mw) || w > mw) depthWidth[depth] = w;
            if (_expanded.Contains(n.id))
                foreach (var c in n.children) Measure(_a.Nodes[c], depth + 1);
        }
        Measure(_a.Nodes[0], 0);

        var colX = new Dictionary<int, double>();
        double xCursor = 0;
        foreach (var d in depthWidth.Keys.OrderBy(k => k))
        {
            colX[d] = xCursor;
            xCursor += depthWidth[d] + HGap;
        }

        double yCursor = 0;
        void Place(Node n, int depth)
        {
            bool open = _expanded.Contains(n.id) && n.children.Count > 0;
            double cy;
            if (!open)
            {
                cy = yCursor + NodeH / 2;
                yCursor += RowStep;
            }
            else
            {
                foreach (var c in n.children) Place(_a.Nodes[c], depth + 1);
                var first = _rects[n.children[0]];
                var last = _rects[n.children[^1]];
                cy = ((first.Top + first.Height / 2) + (last.Top + last.Height / 2)) / 2;
            }
            var r = new Rect(colX[depth], cy - NodeH / 2, _vis[n.id].Width, NodeH);
            _rects[n.id] = r;
        }
        Place(_a.Nodes[0], 0);

        // 所有节点坐标就绪后再连边（父节点是后序放置的）
        foreach (var id in _rects.Keys.ToList())
        {
            var n = _a.Nodes[id];
            if (n.parent >= 0 && _rects.TryGetValue(n.parent, out var pr) && _rects.TryGetValue(id, out var cr))
            {
                var a = new Point(pr.Right, pr.Top + pr.Height / 2);
                var b = new Point(cr.Left, cr.Top + cr.Height / 2);
                _edges.Add((n.parent, id, MakeBezier(a, b)));
            }
        }

        Rect u = Rect.Empty;
        foreach (var r in _rects.Values) u.Union(r);
        _bounds = u;
    }

    private static Geometry MakeBezier(Point a, Point b)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double dx = b.X - a.X;
            ctx.BeginFigure(a, false, false);
            ctx.BezierTo(new Point(a.X + dx * 0.45, a.Y), new Point(b.X - dx * 0.45, b.Y), b, true, false);
        }
        g.Freeze();
        return g;
    }

    // ───────────────────────────── 绘制 ─────────────────────────────

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Palette.CanvasBg, null, new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)));
        if (_a == null || _rects.Count == 0) return;

        dc.PushTransform(new MatrixTransform(_scale, 0, 0, _scale, _tx, _ty));

        // 1) 归属边
        foreach (var (parent, child, geo) in _edges)
        {
            var cn = _a.Nodes[child];
            Pen pen = cn.err > 0 ? EdgeErrPen
                : (cn.impCount > 0 || cn.projImp || (cn.kind == "member" && cn.impacted)) ? EdgeImpPen
                : EdgePen;
            bool dim = _focusDim && !IsRelated(parent) && !IsRelated(child);
            if (dim) dc.PushOpacity(0.2);
            dc.DrawGeometry(null, pen, geo);
            if (dim) dc.Pop();
        }

        // 2) 选中叶子的直接调用关系弧线
        if (_selCallers != null && SelectedId is int selId && _rects.TryGetValue(selId, out var sr))
        {
            var sc = new Point(sr.X + sr.Width / 2, sr.Y + sr.Height / 2);
            int n = 0;
            foreach (var id in _selCallers)
            {
                if (n++ >= 60) break;
                DrawArc(dc, sc, id, CallerArcPen);
            }
            n = 0;
            foreach (var id in _selCallees!)
            {
                if (n++ >= 60) break;
                DrawArc(dc, sc, id, CalleeArcPen);
            }
        }

        // 3) 节点
        foreach (var (id, r) in _rects)
            DrawNode(dc, _a.Nodes[id], r, _vis[id]);

        dc.Pop();
    }

    private void DrawArc(DrawingContext dc, Point from, int targetId, Pen pen)
    {
        if (!_rects.TryGetValue(targetId, out var tr)) return;
        var to = new Point(tr.X + tr.Width / 2, tr.Y + tr.Height / 2);
        dc.DrawGeometry(null, pen, MakeArcBezier(from, to));
    }

    // 关联弧线：同列（同一类型内互相调用很常见）往右鼓出，避免与节点和归属边重叠
    private static Geometry MakeArcBezier(Point a, Point b)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double dx = b.X - a.X;
            ctx.BeginFigure(a, false, false);
            if (Math.Abs(dx) < 60)
                ctx.BezierTo(new Point(a.X + 90, a.Y), new Point(b.X + 90, b.Y), b, true, false);
            else
                ctx.BezierTo(new Point(a.X + dx * 0.45, a.Y), new Point(b.X - dx * 0.45, b.Y), b, true, false);
        }
        g.Freeze();
        return g;
    }

    private void DrawNode(DrawingContext dc, Node n, Rect r, Vis v)
    {
        bool isSel = SelectedId == n.id;
        var fill = v.Fill;
        var border = v.Border;
        double bw = 1.25;
        bool caller = _selCallers != null && _selCallers.Contains(n.id);
        bool callee = _selCallees != null && _selCallees.Contains(n.id);
        bool affected = _selAffected != null && _selAffected.Contains(n.id);
        bool hasOwnErr = n.diags.Any(d => d.sev == "error");

        if (affected && n.kind == "member" && n.err == 0) fill = Palette.HitFill;
        if (caller) { border = Palette.Blue; bw = 2.0; }
        else if (callee) { border = Palette.Teal; bw = 2.0; }
        else if (affected) { border = Palette.Imp; bw = 1.8; }
        if (_hover == n.id && !isSel) { border = Palette.Blue; bw = 1.8; }
        if (isSel) { border = Palette.Blue; bw = 2.6; }

        bool dim = _focusDim && !IsRelated(n.id);
        if (dim) dc.PushOpacity(0.26);

        dc.DrawRoundedRectangle(fill, PenOf(border, bw), r, 6, 6);

        double x = r.X + PadL;
        if (n.children.Count > 0)
        {
            var caret = _expanded.Contains(n.id) ? _caretDown : _caretRight;
            dc.DrawText(caret, new Point(x + (CaretW - caret.Width) / 2, r.Y + (r.Height - caret.Height) / 2));
        }
        x += CaretW;
        dc.DrawText(v.Kind, new Point(x, r.Y + (r.Height - v.Kind.Height) / 2));
        x += v.Kind.Width + KindGap;
        dc.DrawText(v.Name, new Point(x, r.Y + (r.Height - v.Name.Height) / 2));
        x += v.Name.Width;
        foreach (var b in v.Badges)
        {
            double bx = x + 5, bh = 16, by = r.Y + (r.Height - bh) / 2;
            dc.DrawRoundedRectangle(b.Bg, null, new Rect(bx, by, b.W, bh), 4, 4);
            dc.DrawText(b.Text, new Point(bx + 4, r.Y + (r.Height - b.Text.Height) / 2));
            x = bx + b.W;
        }

        if (dim) dc.Pop();
        if (isSel) dc.DrawRoundedRectangle(null, SelRingPen, new Rect(r.X - 2.5, r.Y - 2.5, r.Width + 5, r.Height + 5), 8, 8);
    }

    private static Pen MakePen(Brush b, double w)
    {
        var p = new Pen(b, w);
        p.Freeze();
        return p;
    }

    private static Pen MakeDashedPen(Brush b, double w)
    {
        var p = new Pen(b, w) { DashStyle = new DashStyle(new double[] { 3, 2.5 }, 0) };
        p.Freeze();
        return p;
    }

    private static Pen PenOf(Brush b, double w)
    {
        if (!PenCache.TryGetValue((b, w), out var p))
        {
            p = new Pen(b, w);
            p.Freeze();
            PenCache[(b, w)] = p;
        }
        return p;
    }

    // ───────────────────────────── 聚焦 / 选择 ─────────────────────────────

    private void RecomputeFocus()
    {
        _focusSet = null;
        _focusDim = false;
        _selCallers = null;
        _selCallees = null;
        _selAffected = null;
        if (_a == null || SelectedId is not int sel) return;
        var n = _a.Nodes[sel];
        if (n.kind != "member") return;

        _selCallers = new HashSet<int>(_rev.TryGetValue(sel, out var cs) ? cs : Array.Empty<int>());
        _selCallees = new HashSet<int>(_fwd.TryGetValue(sel, out var ce) ? ce : Array.Empty<int>());
        _selAffected = ReverseReach(sel);

        if (!_focusMode) return;
        _focusDim = true;
        _focusSet = new HashSet<int> { sel };
        foreach (var id in _selCallers) _focusSet.Add(id);
        foreach (var id in _selCallees) _focusSet.Add(id);
        foreach (var id in _selAffected) _focusSet.Add(id);
        foreach (var id in _focusSet.ToList())
        {
            int p = _a.Nodes[id].parent;
            while (p >= 0 && _focusSet.Add(p)) p = _a.Nodes[p].parent;
        }
    }

    private bool IsRelated(int id) => _focusSet == null || _focusSet.Contains(id);

    public HashSet<int> ReverseReach(int id)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<int>();
        stack.Push(id);
        while (stack.Count > 0)
        {
            int cur = stack.Pop();
            if (!_rev.TryGetValue(cur, out var callers)) continue;
            foreach (var c in callers)
                if (c != id && seen.Add(c)) stack.Push(c);
        }
        return seen;
    }

    public void SelectNode(int id, bool center = false)
    {
        if (_a == null || id < 0 || id >= _a.Nodes.Count) return;
        ExpandAncestorsInternal(id);
        RebuildLayout();
        SelectedId = id;
        RecomputeFocus();
        if (center) CenterOnNode(id);
        InvalidateVisual();
        SelectionChanged?.Invoke(_a.Nodes[id]);
    }

    private void ExpandAncestorsInternal(int id)
    {
        int p = id;
        while (p >= 0)
        {
            _expanded.Add(p);
            p = _a!.Nodes[p].parent;
        }
    }

    public void ToggleExpand(int id)
    {
        if (_a == null) return;
        var n = _a.Nodes[id];
        if (n.children.Count == 0) return;
        if (!_expanded.Remove(id)) _expanded.Add(id);
        RebuildLayout();
        RecomputeFocus();
        InvalidateVisual();
    }

    private void HandleClick(int id)
    {
        if (_a == null) return;
        var n = _a.Nodes[id];
        if (n.children.Count > 0)
        {
            // 展开/折叠时让被点击的节点在屏幕上保持原来的纵向位置，避免它跳走
            double anchorY = _rects.TryGetValue(id, out var oldRect) ? oldRect.Y * _scale + _ty : double.NaN;
            if (!_expanded.Remove(id)) _expanded.Add(id);
            RebuildLayout();
            if (!double.IsNaN(anchorY) && _rects.TryGetValue(id, out var newRect))
            {
                double newScreenY = newRect.Y * _scale + _ty;
                _ty += anchorY - newScreenY;
            }
        }
        SelectedId = id;
        RecomputeFocus();
        InvalidateVisual();
        SelectionChanged?.Invoke(n);
    }

    // ───────────────────────────── 展开策略 ─────────────────────────────

    public void ExpandErrorPaths(bool fit = true)
    {
        if (_a == null) return;
        _expanded.Clear();
        _expanded.Add(0);
        foreach (var n in _a.Nodes)
            if (n.diags.Any(d => d.sev == "error"))
                ExpandAncestorsInternal(n.id);
        RebuildLayout();
        RecomputeFocus();
        if (fit) FitView();
        InvalidateVisual();
    }

    public void ExpandChangedPaths(bool fit = true)
    {
        if (_a == null) return;
        _expanded.Clear();
        _expanded.Add(0);
        foreach (var n in _a.Nodes)
        {
            bool mark = n.diags.Any(d => d.sev == "error")
                        || ((n.kind == "member" || n.kind == "type" || n.kind == "file") && n.changed);
            if (mark) ExpandAncestorsInternal(n.id);
        }
        RebuildLayout();
        RecomputeFocus();
        if (fit) FitView();
        InvalidateVisual();
    }

    public void Redraw() => InvalidateVisual();

    /// <summary>节点状态（改动/已审等）变化后重建节点视觉并重新布局（徽标宽度会变）。</summary>
    public void RefreshNodeStates()
    {
        if (_a == null) return;
        _vis.Clear();
        foreach (var n in _a.Nodes) _vis[n.id] = BuildVisual(n);
        RebuildLayout();
        RecomputeFocus();
        InvalidateVisual();
    }

    public void CollapseToProjects(bool fit = true)
    {
        if (_a == null) return;
        // 只展开根节点：主干只显示项目节点（每个项目的错误/受影响数在徽标上）
        _expanded.Clear();
        _expanded.Add(0);
        RebuildLayout();
        RecomputeFocus();
        if (fit) FitView();
        InvalidateVisual();
    }

    public void ExpandAll(bool fit = true)
    {
        if (_a == null) return;
        _expanded.Clear();
        foreach (var n in _a.Nodes)
            if (n.children.Count > 0) _expanded.Add(n.id);
        RebuildLayout();
        RecomputeFocus();
        if (fit) FitView();
        InvalidateVisual();
    }

    // ───────────────────────────── 视图变换 ─────────────────────────────

    public void FitView()
    {
        if (_bounds.IsEmpty || ActualWidth < 10 || ActualHeight < 10) return;
        double s = Math.Min((ActualWidth - 80) / _bounds.Width, (ActualHeight - 80) / _bounds.Height);
        _scale = Math.Clamp(s, MinScale, 1.25);
        _tx = ActualWidth / 2 - (_bounds.X + _bounds.Width / 2) * _scale;
        _ty = ActualHeight / 2 - (_bounds.Y + _bounds.Height / 2) * _scale;
        InvalidateVisual();
        ViewChanged?.Invoke(_scale);
    }

    public void ResetZoom()
    {
        _scale = 1.0;
        if (!_bounds.IsEmpty)
        {
            _tx = ActualWidth / 2 - (_bounds.X + _bounds.Width / 2);
            _ty = ActualHeight / 2 - (_bounds.Y + _bounds.Height / 2);
        }
        InvalidateVisual();
        ViewChanged?.Invoke(_scale);
    }

    public void ZoomBy(double factor)
    {
        ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);
    }

    public void SetZoom(double scale, bool centerOnSelection = true)
    {
        _scale = Math.Clamp(scale, MinScale, MaxScale);
        if (centerOnSelection && SelectedId is int id && _rects.TryGetValue(id, out var r))
            CenterOnWorld(r.X + r.Width / 2, r.Y + r.Height / 2, 0.62);
        else if (!_bounds.IsEmpty)
            CenterOnWorld(_bounds.X + _bounds.Width / 2, _bounds.Y + _bounds.Height / 2);
        InvalidateVisual();
        ViewChanged?.Invoke(_scale);
    }

    public void CenterOnNode(int id)
    {
        if (_rects.TryGetValue(id, out var r))
            CenterOnWorld(r.X + r.Width / 2, r.Y + r.Height / 2, 0.62);
    }

    private void CenterOnWorld(double wx, double wy, double fx = 0.5)
    {
        _tx = ActualWidth * fx - wx * _scale;
        _ty = ActualHeight / 2 - wy * _scale;
    }

    private void ZoomAt(Point screen, double factor)
    {
        double ns = Math.Clamp(_scale * factor, MinScale, MaxScale);
        if (Math.Abs(ns - _scale) < 1e-9) return;
        double wx = (screen.X - _tx) / _scale;
        double wy = (screen.Y - _ty) / _scale;
        _scale = ns;
        _tx = screen.X - wx * ns;
        _ty = screen.Y - wy * ns;
        InvalidateVisual();
        ViewChanged?.Invoke(_scale);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_needFit && ActualWidth > 10 && ActualHeight > 10)
        {
            _needFit = false;
            FitView();
        }
    }

    // ───────────────────────────── 鼠标交互 ─────────────────────────────

    private int? HitTest(Point screen)
    {
        double wx = (screen.X - _tx) / _scale;
        double wy = (screen.Y - _ty) / _scale;
        foreach (var (id, r) in _rects)
            if (r.Contains(wx, wy)) return id;
        return null;
    }

    private string TooltipText(int id)
    {
        var n = _a!.Nodes[id];
        var s = n.full;
        if (!string.IsNullOrEmpty(n.file)) s += $"\n{n.file}{(n.line > 0 ? ":" + n.line : "")}";
        if (!string.IsNullOrEmpty(n.sig)) s += "\n" + n.sig;
        return s;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_a == null) return;
        ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.15 : 1 / 1.15);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_a == null) return;
        Focus();
        var p = e.GetPosition(this);
        _mouseDown = true;
        _panning = false;
        _pressPoint = p;
        _panStart = p;
        _panTx = _tx;
        _panTy = _ty;
        _pressNode = HitTest(p);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_a == null) return;
        var p = e.GetPosition(this);
        if (_mouseDown)
        {
            if (!_panning && (p - _pressPoint).Length > 4)
            {
                _panning = true;
                _pressNode = null;
                Cursor = Cursors.SizeAll;
            }
            if (_panning)
            {
                _tx = _panTx + (p.X - _pressPoint.X);
                _ty = _panTy + (p.Y - _pressPoint.Y);
                InvalidateVisual();
            }
            return;
        }

        int? hit = HitTest(p);
        if (hit != _hover)
        {
            _hover = hit;
            Mouse.OverrideCursor = hit != null ? Cursors.Hand : null;
            ToolTip = hit is int hid ? TooltipText(hid) : null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_mouseDown) return;
        _mouseDown = false;
        ReleaseMouseCapture();
        Mouse.OverrideCursor = null;
        Cursor = Cursors.Arrow;
        if (!_panning)
        {
            int? id = _pressNode ?? HitTest(e.GetPosition(this));
            if (id is int hid) HandleClick(hid);
        }
        _panning = false;
        _pressNode = null;
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null)
        {
            _hover = null;
            InvalidateVisual();
        }
        if (!_mouseDown)
        {
            Mouse.OverrideCursor = null;
            ToolTip = null;
        }
    }
}
