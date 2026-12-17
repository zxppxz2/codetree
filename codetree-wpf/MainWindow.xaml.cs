using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodeTree;
using Microsoft.Win32;

namespace CodeTree.Wpf;

public partial class MainWindow : Window
{
    private ReviewModel? _model;
    private Analyzer? A => _model?.A;
    private bool _busy;
    private readonly Dictionary<int, List<int>> _projOut = new();
    private readonly Dictionary<int, List<int>> _projIn = new();
    private List<int> _matches = new();
    private int _matchIdx = -1;
    private string _lastQuery = "";

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Canvas.SelectionChanged += n =>
        {
            if (n == null) ShowOverview();
            else if (n.kind == "member") ShowLeaf(n);
            else ShowBranch(n);
        };
        Canvas.ViewChanged += s => ZoomText.Text = $"缩放 {s * 100:F0}%";
        if (App.Options.NoBuild) BuildCheck.IsChecked = false;
        Canvas.FocusMode = FocusCheck.IsChecked == true;
        FocusCheck.Checked += (_, _) => Canvas.FocusMode = true;
        FocusCheck.Unchecked += (_, _) => Canvas.FocusMode = false;
        RootBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter) { ke.Handled = true; _ = AnalyzeAsync(RootBox.Text.Trim()); }
        };
        SearchBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter) { ke.Handled = true; DoSearch(); }
        };

        var root = App.Options.Root ?? DefaultRoot();
        RootBox.Text = root;
        await AnalyzeAsync(root);
        if (!string.IsNullOrEmpty(App.Options.ShotPath))
            await CaptureAndExitAsync();
    }

    private static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("CODETREE_ROOT");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            if (dir.GetFiles("*.slnx").Length > 0 || dir.GetFiles("*.sln").Length > 0)
                return dir.FullName;
        }
        return Environment.CurrentDirectory;
    }

    // ───────────────────────────── 分析 ─────────────────────────────

    private async Task AnalyzeAsync(string root)
    {
        if (_busy || string.IsNullOrWhiteSpace(root)) return;
        _busy = true;
        SetBusy(true, root);
        try
        {
            bool build = BuildCheck.IsChecked == true;
            var model = await Task.Run(() =>
            {
                var an = new Analyzer
                {
                    Root = root,
                    Config = "Release",
                    NoBuild = !build,
                    TempDir = Environment.GetEnvironmentVariable("CODETREE_TMP"),
                };
                an.Run();
                return ReviewModel.Build(an);
            });
            _model = model;
            RebuildProjectAdjacency(model.A);
            Canvas.SetData(model);
            UpdateHeader(model);
            EmptyHint.Visibility = Visibility.Collapsed;
            _matches.Clear();
            _matchIdx = -1;
            _lastQuery = "";
            SearchInfo.Text = "";
            ShowOverview();
        }
        catch (Exception ex)
        {
            if (_model == null) EmptyHint.Visibility = Visibility.Visible;
            MessageBox.Show(this, ex.Message, "分析失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            SetBusy(false, "");
        }
    }

    private void SetBusy(bool on, string root)
    {
        BusyOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = on ? "正在分析、构建与语义解析：" + root : "";
        AnalyzeBtn.IsEnabled = !on;
        BrowseBtn.IsEnabled = !on;
        if (on) Mouse.OverrideCursor = Cursors.Wait;
        else Mouse.OverrideCursor = null;
    }

    private void RebuildProjectAdjacency(Analyzer a)
    {
        _projOut.Clear();
        _projIn.Clear();
        foreach (var (from, to) in a.ProjectRefEdges)
        {
            if (!_projOut.TryGetValue(from, out var l)) _projOut[from] = l = new();
            l.Add(to);
            if (!_projIn.TryGetValue(to, out var r)) _projIn[to] = r = new();
            r.Add(from);
        }
    }

    private void UpdateHeader(ReviewModel m)
    {
        var a = m.A;
        var r = a.Nodes[0];
        StatsText.Text = $"{a.CountNodes("project")} 项目 · {a.CountNodes("file")} 文件 · {a.CountNodes("type")} 类型 · " +
                         $"{a.CountNodes("member")} 函数叶子 · {m.Edges.Count} 调用边" +
                         $"     ✕ {r.err} · ⚠ {r.warn} · ▲ 确定 {m.ExactImpacted.Count} / 可能 {m.PossibleImpacted.Count}" +
                         $" · ✎ {m.ChangedCount}（✓ {m.ReviewedChangedCount}）";
        if (!a.BuildRan)
        {
            BuildBadge.Background = Palette.FolderFill;
            BuildBadgeText.Foreground = Palette.Muted;
            BuildBadgeText.Text = "未运行构建";
        }
        else if (a.BuildOk)
        {
            BuildBadge.Background = Palette.GreenFill;
            BuildBadgeText.Foreground = Palette.Green;
            BuildBadgeText.Text = "✓ 构建成功" + (a.BuildExternal ? "（日志）" : $"，{(a.BuildMs / 1000.0):F1}s");
        }
        else
        {
            BuildBadge.Background = Palette.ErrBadge;
            BuildBadgeText.Foreground = Palette.Err;
            BuildBadgeText.Text = $"✕ 构建失败 (exit {a.BuildExit})";
        }
    }

    // ───────────────────────────── 顶部交互 ─────────────────────────────

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 C# 工程根目录",
            InitialDirectory = Directory.Exists(RootBox.Text) ? RootBox.Text : Environment.CurrentDirectory,
        };
        if (dlg.ShowDialog(this) == true)
        {
            RootBox.Text = dlg.FolderName;
            _ = AnalyzeAsync(dlg.FolderName);
        }
    }

    private void Analyze_Click(object sender, RoutedEventArgs e) => _ = AnalyzeAsync(RootBox.Text.Trim());

    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.FitView();
    private void ResetZoom_Click(object sender, RoutedEventArgs e) => Canvas.ResetZoom();
    private void ExpandErrors_Click(object sender, RoutedEventArgs e) => Canvas.ExpandErrorPaths();
    private void ExpandChanged_Click(object sender, RoutedEventArgs e) => Canvas.ExpandChangedPaths();
    private void Collapse_Click(object sender, RoutedEventArgs e) => Canvas.CollapseToProjects();
    private void ExpandAll_Click(object sender, RoutedEventArgs e) => Canvas.ExpandAll();

    private void Search_Click(object sender, RoutedEventArgs e) => DoSearch();

    private void DoSearch()
    {
        var a = A;
        if (a == null) return;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        if (q != _lastQuery)
        {
            _lastQuery = q;
            _matchIdx = -1;
            int Prio(string k) => k switch { "member" => 0, "type" => 1, "file" => 2, "folder" => 3, "project" => 4, _ => 9 };
            _matches = a.Nodes
                .Where(n => n.kind != "solution" &&
                            (n.name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             n.full.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(n => Prio(n.kind))
                .ThenBy(n => n.project ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n.name, StringComparer.OrdinalIgnoreCase)
                .Select(n => n.id)
                .ToList();
        }
        if (_matches.Count == 0) { SearchInfo.Text = "无匹配"; return; }
        _matchIdx = (_matchIdx + 1) % _matches.Count;
        Canvas.SelectNode(_matches[_matchIdx], center: true);
        SearchInfo.Text = $"{_matchIdx + 1}/{_matches.Count}";
    }

    // ───────────────────────────── 详情面板 ─────────────────────────────

    private void Add(UIElement e) => DetailPanel.Children.Add(e);

    private static TextBlock H2(string text) => new()
    {
        Text = text, FontSize = 16, FontWeight = FontWeights.Bold, Foreground = Palette.Ink,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
    };

    private static TextBlock H3(string text) => new()
    {
        Text = text, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Palette.CanvasInk,
        Margin = new Thickness(0, 14, 0, 4),
    };

    private static TextBlock P(string text, bool muted = false, double size = 12) => new()
    {
        Text = text, FontSize = size, Foreground = muted ? Palette.Muted : Palette.CanvasInk,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1),
    };

    private void AddKv(string key, string value)
    {
        var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var kt = P(key, muted: true, size: 11.5);
        Grid.SetColumn(kt, 0);
        var vt = new TextBlock
        {
            Text = value, FontSize = 11.5, Foreground = Palette.CanvasInk, TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(vt, 1);
        g.Children.Add(kt);
        g.Children.Add(vt);
        Add(g);
    }

    private void AddCallout(string text)
    {
        Add(new Border
        {
            Background = Palette.White, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 4),
            Child = new TextBlock { Text = text, FontSize = 12, Foreground = Palette.CanvasInk, TextWrapping = TextWrapping.Wrap },
        });
    }

    private void AddFootnote(string text)
    {
        Add(new TextBlock
        {
            Text = text, FontSize = 11, Foreground = Palette.Faint, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 18, 0, 0),
        });
    }

    private void AddBanner(string text, Brush fg, Brush bg)
    {
        Add(new Border
        {
            Background = bg, CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 8, 0, 2),
            Child = new TextBlock { Text = text, FontSize = 12, Foreground = fg, TextWrapping = TextWrapping.Wrap },
        });
    }

    private static Border Chip(string text, Brush fg, Brush bg) => new()
    {
        Background = bg, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(0, 0, 5, 5),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = fg },
    };

    private static Border KindTag(string kind)
    {
        string label = kind switch
        {
            "solution" => "SOL", "project" => "PROJ", "folder" => "DIR",
            "file" => "FILE", "type" => "TYPE", "member" => "FN", _ => kind.ToUpperInvariant(),
        };
        (Brush fg, Brush bg) = kind switch
        {
            "project" => (Palette.ProjBlue, Palette.ProjFill),
            "type" => (Palette.TypePurple, Palette.TypeFill),
            "member" => (Palette.LeafGreen, Palette.GreenFill),
            "solution" => (Palette.White, Palette.SolutionFill),
            _ => (Palette.KindGray, Palette.FolderFill),
        };
        return new Border
        {
            Background = bg, CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 1, 4, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = label, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
    }

    private Button MakeListItem(Node item)
    {
        var btn = new Button
        {
            Style = (Style)FindResource("ListItem"),
            Tag = item.id,
            ToolTip = item.full + (string.IsNullOrEmpty(item.file) ? "" : $"\n{item.file}{(item.line > 0 ? ":" + item.line : "")}") +
                      (item.docId == null ? "" : "\n" + item.docId),
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tag = KindTag(item.kind);
        Grid.SetColumn(tag, 0);

        var name = new TextBlock
        {
            Text = item.name, FontSize = 11.5, Foreground = Palette.Ink,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0),
        };
        Grid.SetColumn(name, 1);

        var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.kind == "member" && item.err > 0)
            marks.Children.Add(new TextBlock { Text = "✕", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Palette.Err, Margin = new Thickness(1, 0, 0, 0) });
        if (item.changed)
            marks.Children.Add(new TextBlock { Text = "✎", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Palette.Blue, Margin = new Thickness(1, 0, 0, 0) });
        if (item.reviewed)
            marks.Children.Add(new TextBlock { Text = "✓", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Palette.Green, Margin = new Thickness(1, 0, 0, 0) });
        if (marks.Children.Count > 0) Grid.SetColumn(marks, 2);

        string locText = item.file == null ? "" : Path.GetFileName(item.file) + (item.line > 0 ? ":" + item.line : "");
        var loc = new TextBlock
        {
            Text = locText, FontSize = 10.5, Foreground = Palette.Faint, FontFamily = Palette.MonoFamily,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0),
        };
        Grid.SetColumn(loc, 3);

        g.Children.Add(tag);
        g.Children.Add(name);
        if (marks.Children.Count > 0) g.Children.Add(marks);
        g.Children.Add(loc);
        btn.Content = g;
        btn.Click += (_, _) => Canvas.SelectNode(item.id, center: true);
        return btn;
    }

    private List<int> SortIds(IEnumerable<int> ids)
    {
        var a = A!;
        return ids.Select(id => a.Nodes[id])
            .OrderBy(n => n.project ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.file ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.line)
            .Select(n => n.id)
            .ToList();
    }

    private void AddListSection(string title, IReadOnlyList<int> ids, string? emptyText = null, int cap = 200)
    {
        if (ids.Count == 0)
        {
            Add(H3(title));
            if (emptyText != null) Add(P(emptyText, muted: true));
            return;
        }
        Add(H3($"{title}（{ids.Count}）"));
        var sorted = SortIds(ids);
        foreach (var id in sorted.Take(cap)) Add(MakeListItem(A!.Nodes[id]));
        if (sorted.Count > cap) Add(P($"仅显示前 {cap} 个", muted: true, size: 11));
    }

    private void AddDiagnostics(IEnumerable<Diag> diags)
    {
        var list = diags.ToList();
        if (list.Count == 0) return;
        Add(H3($"诊断（{list.Count}）"));
        foreach (var d in list)
        {
            bool err = d.sev == "error";
            var sp = new StackPanel();
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock
            {
                Text = d.code, FontSize = 11, FontWeight = FontWeights.Bold, FontFamily = Palette.MonoFamily,
                Foreground = err ? Palette.Err : Palette.Warn,
            });
            if (d.line > 0)
            {
                head.Children.Add(new TextBlock
                {
                    Text = $"  L{d.line}:{d.col}", FontSize = 11, FontFamily = Palette.MonoFamily,
                    Foreground = Palette.Muted, Margin = new Thickness(4, 0, 0, 0),
                });
            }
            sp.Children.Add(head);
            sp.Children.Add(new TextBlock
            {
                Text = d.msg, FontSize = 12, Foreground = err ? Palette.ErrDark : Palette.Warn,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
            });
            Add(new Border
            {
                Background = err ? Palette.ErrFill : Palette.WarnFill,
                BorderBrush = err ? Palette.Err : Palette.WarnBorder,
                BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(0, 4, 0, 0),
                Child = sp,
            });
        }
    }

    private void ShowOverview()
    {
        DetailPanel.Children.Clear();
        var m = _model;
        if (m == null) return;
        var a = m.A;
        Add(H2("工程概览"));
        AddKv("根目录", a.Root);
        AddKv("解决方案", a.SolutionName);
        string buildLine = a.BuildRan
            ? $"{a.BuildCmd} → exit {a.BuildExit}" + (!a.BuildExternal ? $"，{a.BuildMs / 1000.0:F1}s" : "")
            : (string.IsNullOrEmpty(a.BuildCmd) ? "未运行（仅结构，无诊断）" : $"{a.BuildCmd} → 未运行");
        AddKv("构建", buildLine);
        AddKv("语义", m.SemanticSummary);
        AddKv("改动", m.DiffSummary);
        AddKv("生成时间", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        AddCallout("怎么看：蓝=本次 git 改动（✎），红=错误，黄=警告，橙=受影响（确定=沿精确调用边反向可达；可能=仅沿虚/接口分派可达），✓=已审。\n点击叶子后：勾选「已审」并写备注会自动保存到工程根目录 .codetree/review.json；右侧还列出它调用的函数、调用者、受影响叶子（均分精确/可能），点击可跳转定位。\n滚轮缩放，空白处拖动平移；单击枝干展开/折叠。");

        if (m.ChangedCount > 0 || m.DirectChangedBranches.Count > 0)
        {
            AddBanner($"Review 进度：改动 {m.ChangedCount} 片叶子（已审 {m.ReviewedChangedCount} / 未审 {m.ChangedCount - m.ReviewedChangedCount}）" +
                      $" · 确定受影响 {m.ExactImpacted.Count} · 可能受影响 {m.PossibleImpacted.Count}" +
                      $" · 错误 {a.Nodes[0].err} · 警告 {a.Nodes[0].warn}", Palette.ProjBlue, Palette.BlueSoft);
        }

        if (m.ChangedLeaves.Count > 0) AddListSection("改动叶子", m.ChangedLeaves.ToList(), cap: 120);
        if (m.DirectChangedBranches.Count > 0) AddListSection("函数外的改动（枝干）", m.DirectChangedBranches.ToList(), cap: 60);
        if (m.ExactImpacted.Count > 0) AddListSection("确定受影响叶子", m.ExactImpacted.ToList(), cap: 120);
        if (m.PossibleImpacted.Count > 0) AddListSection("可能受影响叶子（仅沿虚/接口分派）", m.PossibleImpacted.ToList(), cap: 120);

        var errNodes = a.Nodes.Where(n => n.diags.Any(d => d.sev == "error")).Select(n => n.id).ToList();
        AddListSection("错误节点", errNodes, "✓ 本次构建没有错误。", 100);
        var impProj = a.Nodes.Where(n => n.kind == "project" && n.projImp).Select(n => n.id).ToList();
        if (impProj.Count > 0) AddListSection("受影响项目", impProj);
        var warnNodes = a.Nodes.Where(n => n.diags.Any(d => d.sev == "warning")).Select(n => n.id).ToList();
        if (warnNodes.Count > 0) AddListSection("警告节点", warnNodes, cap: 80);

        if (m.Warnings.Count > 0)
            Add(P("提示：" + string.Join("；", m.Warnings), muted: true, size: 11));

        AddFootnote("语义调用图由 Roslyn SemanticModel 精确绑定到重载/类型；虚方法与接口调用会展开到所有重写/实现并标为“可能”；委托调用（DelegateInvoke）、外部库与生成代码未连边，计入“未解析”。归属树、源码位置、编译诊断与项目引用关系来自真实工程与真实 dotnet build。");
    }

    private void AddReviewCard(Node n)
    {
        var m = _model!;
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var cb = new CheckBox
        {
            Content = "已审", IsChecked = n.reviewed, FontWeight = FontWeights.SemiBold, FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var state = new TextBlock
        {
            Text = n.reviewed ? "已标记为已审" : "尚未审阅",
            Foreground = n.reviewed ? Palette.Green : Palette.Muted,
            FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
        };
        head.Children.Add(cb);
        head.Children.Add(state);
        panel.Children.Add(head);

        var noteBox = new TextBox
        {
            Text = n.reviewNote ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 54, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(6, 4, 6, 4),
            VerticalContentAlignment = VerticalAlignment.Top, FontSize = 12,
        };
        panel.Children.Add(noteBox);

        var foot = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var saveBtn = new Button
        {
            Content = "保存备注", Style = (Style)FindResource("FlatBtn"),
            Padding = new Thickness(10, 3, 10, 3), FontSize = 11.5,
        };
        var saved = new TextBlock
        {
            Text = "", Foreground = Palette.Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap,
        };
        foot.Children.Add(saveBtn);
        foot.Children.Add(saved);
        panel.Children.Add(foot);

        void SaveState()
        {
            var err = SaveReviewState(n, cb.IsChecked == true, noteBox.Text);
            saved.Text = string.IsNullOrEmpty(err) ? "已保存到 .codetree/review.json" : "保存失败：" + err;
            saved.Foreground = string.IsNullOrEmpty(err) ? Palette.Green : Palette.Err;
            state.Text = n.reviewed ? "已标记为已审" : "尚未审阅";
            state.Foreground = n.reviewed ? Palette.Green : Palette.Muted;
        }

        cb.Click += (_, _) => SaveState();
        saveBtn.Click += (_, _) => SaveState();

        Add(new Border
        {
            Background = Palette.White, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 2), Child = panel,
        });
    }

    private void ShowLeaf(Node n)
    {
        var m = _model!;
        DetailPanel.Children.Clear();
        Add(H2(n.name));
        Add(P(n.full, muted: true, size: 11.5));
        Add(P($"{n.file}:{n.line}–{n.endLine} · {n.project}", muted: true, size: 11));
        if (!string.IsNullOrEmpty(n.sig))
        {
            Add(new Border
            {
                Background = Palette.FolderFill, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 6, 0, 4),
                Child = new TextBlock
                {
                    Text = n.sig, FontSize = 11, FontFamily = Palette.MonoFamily,
                    Foreground = Palette.CanvasInk, TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        AddReviewCard(n);
        AddDiagnostics(n.diags);

        bool hasErr = n.diags.Any(d => d.sev == "error");
        var callersExact = m.CallersOf(n.id, true);
        var callersPoss = m.CallersOf(n.id, false);
        var calleesExact = m.CalleesOf(n.id, true);
        var calleesPoss = m.CalleesOf(n.id, false);
        var reachExact = m.ReverseReach(n.id, true);
        var reachAny = m.ReverseReach(n.id, false);
        var reachPoss = reachAny.Where(id => !reachExact.Contains(id)).ToList();

        var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 2) };
        if (hasErr) chips.Children.Add(Chip("✕ 错误根因", Palette.Err, Palette.ErrBadge));
        else if (n.impactedExact) chips.Children.Add(Chip("▲ 受影响（确定）", Palette.Imp, Palette.ImpBadge));
        else if (n.impacted) chips.Children.Add(Chip("▲ 可能受影响", Palette.Imp, Palette.ImpBadge));
        else chips.Children.Add(Chip("● 无自有错误", Palette.Green, Palette.GreenFill));
        if (n.changed) chips.Children.Add(Chip("✎ 改动", Palette.ProjBlue, Palette.ChangedBadge));
        if (n.reviewed) chips.Children.Add(Chip("✓ 已审", Palette.Green, Palette.GreenFill));
        chips.Children.Add(Chip($"调用者 精确 {callersExact.Count} / 可能 {callersPoss.Count}", Palette.CanvasInk, Palette.FolderFill));
        chips.Children.Add(Chip($"它调用 精确 {calleesExact.Count} / 可能 {calleesPoss.Count}", Palette.CanvasInk, Palette.FolderFill));
        chips.Children.Add(Chip($"受影响 确定 {reachExact.Count} / 可能 {reachPoss.Count}", Palette.CanvasInk, Palette.FolderFill));
        Add(chips);

        AddListSection("它调用（精确）", calleesExact, "无 / 未解析到工程内函数。");
        AddListSection("它调用·可能（虚/接口分派）", calleesPoss, "无。");
        AddListSection("谁调用它（精确）", callersExact, "无。");
        AddListSection("谁调用它·可能（虚/接口分派）", callersPoss, "无。");
        AddListSection(hasErr ? "受影响的叶子·确定（出错会波及）" : "受影响的叶子·确定（若此叶变动会波及）",
            reachExact.ToList(), "没有。");
        AddListSection("受影响的叶子·可能（仅沿虚/接口分派）", reachPoss, "没有。");
    }

    private void ShowBranch(Node n)
    {
        var m = _model!;
        var a = m.A;
        DetailPanel.Children.Clear();
        Add(H2(n.name));
        Add(P(n.full, muted: true, size: 11.5));
        var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 2) };
        chips.Children.Add(Chip(n.err > 0 ? $"✕ 错误 {n.err}" : "● 无错误",
            n.err > 0 ? Palette.Err : Palette.Green, n.err > 0 ? Palette.ErrBadge : Palette.GreenFill));
        chips.Children.Add(Chip($"⚠ 警告 {n.warn}", Palette.Warn, Palette.WarnBadge));
        chips.Children.Add(Chip($"▲ 受影响 确定 {n.impExactCount} / 可能 {n.impCount - n.impExactCount}", Palette.Imp, Palette.ImpBadge));
        chips.Children.Add(Chip($"✎ 改动 {n.changedCount}", Palette.ProjBlue, Palette.ChangedBadge));
        chips.Children.Add(Chip($"叶子总数 {n.leafCount}", Palette.CanvasInk, Palette.FolderFill));
        Add(chips);

        if (n.children.Count > 0)
        {
            var btn = new Button
            {
                Style = (Style)FindResource("FlatBtn"), Content = "展开 / 折叠此枝干",
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
            };
            btn.Click += (_, _) =>
            {
                Canvas.ToggleExpand(n.id);
                if (A != null) ShowBranch(a.Nodes[n.id]);
            };
            Add(btn);
        }

        AddDiagnostics(n.diags);

        if (n.projImp)
        {
            AddBanner("▲ 该项目引用了构建失败的项目，因此也会构建失败（被动受影响）。", Palette.Imp, Palette.ImpFill);
        }

        if (n.kind == "project")
        {
            if (_projOut.TryGetValue(n.id, out var refs)) AddListSection("依赖的项目", refs, "无项目引用。");
            if (_projIn.TryGetValue(n.id, out var users)) AddListSection("引用它的项目", users, "无。");
        }

        var errNodes = new List<int>();
        var impExact = new List<int>();
        var impPoss = new List<int>();
        var warnNodes = new List<int>();
        var changedLeaves = new List<int>();
        var st = new Stack<int>();
        st.Push(n.id);
        while (st.Count > 0)
        {
            var cur = a.Nodes[st.Pop()];
            foreach (var c in cur.children) st.Push(c);
            if (cur.id == n.id) continue;
            if (cur.diags.Any(d => d.sev == "error")) errNodes.Add(cur.id);
            if (cur.diags.Any(d => d.sev == "warning")) warnNodes.Add(cur.id);
            if (cur.kind == "member")
            {
                if (cur.impactedExact) impExact.Add(cur.id);
                else if (cur.impacted) impPoss.Add(cur.id);
                if (cur.changed) changedLeaves.Add(cur.id);
            }
        }

        if (changedLeaves.Count > 0)
        {
            int reviewed = changedLeaves.Count(id => a.Nodes[id].reviewed);
            AddBanner($"Review 进度：改动叶子 {changedLeaves.Count}（已审 {reviewed} / 未审 {changedLeaves.Count - reviewed}）",
                Palette.ProjBlue, Palette.BlueSoft);
            AddListSection("子树内改动叶子", changedLeaves, cap: 100);
        }
        if (impExact.Count > 0) AddListSection("确定受影响叶子", impExact, cap: 120);
        if (impPoss.Count > 0) AddListSection("可能受影响叶子", impPoss, cap: 120);
        if (errNodes.Count > 0) AddListSection("子树内错误节点", errNodes, cap: 100);
        if (warnNodes.Count > 0) AddListSection("子树内警告节点", warnNodes, cap: 80);

        if (errNodes.Count == 0 && impExact.Count == 0 && impPoss.Count == 0 && warnNodes.Count == 0 &&
            changedLeaves.Count == 0 && n.diags.Count == 0 && !n.projImp)
        {
            Add(new Border
            {
                Background = Palette.GreenFill, CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock
                {
                    Text = "这个枝干下没有错误，也没有被波及或改动的叶子。",
                    FontSize = 12, Foreground = Palette.Green,
                },
            });
        }
    }

    private string SaveReviewState(Node n, bool reviewed, string? note)
    {
        n.reviewed = reviewed;
        n.reviewNote = string.IsNullOrWhiteSpace(note) ? null : note;
        var err = _model?.SaveReview() ?? "";
        Canvas.RefreshNodeStates();
        if (_model != null) UpdateHeader(_model);
        return err;
    }

    // ───────────────────────────── 截图（开发/验证用） ─────────────────────────────

    private async Task CaptureAndExitAsync()
    {
        var o = App.Options;
        try
        {
            if (_model != null && !string.IsNullOrEmpty(o.MarkReviewed))
            {
                var target = _model.A.Nodes.FirstOrDefault(n => n.kind == "member" &&
                    n.name.Contains(o.MarkReviewed, StringComparison.OrdinalIgnoreCase));
                if (target != null) SaveReviewState(target, true, o.ReviewNote);
            }
            if (_model != null && !string.IsNullOrEmpty(o.ShotPath))
            {
                var sb = new StringBuilder();
                sb.AppendLine("semanticOk=" + _model.SemanticOk);
                sb.AppendLine("semantic=" + _model.SemanticSummary);
                foreach (var wn in _model.Warnings) sb.AppendLine("warning: " + wn);
                sb.AppendLine("diff=" + _model.DiffSummary);
                sb.AppendLine($"edges={_model.Edges.Count} exact={_model.Edges.Count(e => e.Exact)} " +
                              $"errLeaves={_model.ErrorLeaves.Count} exactImpacted={_model.ExactImpacted.Count} possibleImpacted={_model.PossibleImpacted.Count} " +
                              $"changed={_model.ChangedCount} reviewedChanged={_model.ReviewedChangedCount}");
                try { File.WriteAllText(o.ShotPath + ".log", sb.ToString(), new UTF8Encoding(false)); } catch { }
            }
            if (_model != null)
            {
                var a = _model.A;
                if (!string.IsNullOrEmpty(o.SelectName))
                {
                    var q = o.SelectName;
                    var match = a.Nodes.FirstOrDefault(n => n.kind == "member" && n.full.Contains(q, StringComparison.OrdinalIgnoreCase))
                                ?? a.Nodes.FirstOrDefault(n => n.kind == "member" && n.name.Contains(q, StringComparison.OrdinalIgnoreCase))
                                ?? a.Nodes.FirstOrDefault(n => n.name.Contains(q, StringComparison.OrdinalIgnoreCase));
                    if (match != null) Canvas.SelectNode(match.id, center: true);
                }
                else if (o.SelectId is int id && id >= 0 && id < a.Nodes.Count)
                {
                    Canvas.SelectNode(id, center: true);
                }
                if (o.Zoom is double z && z > 0) Canvas.SetZoom(z, centerOnSelection: true);
            }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(350);
            UpdateLayout();
            int w = (int)Math.Ceiling(ActualWidth), h = (int)Math.Ceiling(ActualHeight);
            if (w > 0 && h > 0 && !string.IsNullOrEmpty(o.ShotPath))
            {
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(this);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.ShotPath))!);
                using var fs = File.Create(o.ShotPath);
                enc.Save(fs);
            }
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(o.ShotPath + ".err.txt", ex.ToString()); } catch { }
        }
        Application.Current.Shutdown();
    }
}
