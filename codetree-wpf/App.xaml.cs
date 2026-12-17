using System.IO;
using System.Windows;

namespace CodeTree.Wpf;

public sealed class StartupOptions
{
    public string? Root;
    public string? ShotPath;
    public int? SelectId;
    public string? SelectName;
    public double? Zoom;
    public bool NoBuild;
    public string? MarkReviewed;
    public string? ReviewNote;

    public static StartupOptions Parse(string[] args)
    {
        var o = new StartupOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "--root": o.Root = Next(); break;
                case "--shot": o.ShotPath = Next(); break;
                case "--select": if (int.TryParse(Next(), out var id)) o.SelectId = id; break;
                case "--select-name": o.SelectName = Next(); break;
                case "--zoom": if (double.TryParse(Next(), out var z)) o.Zoom = z; break;
                case "--no-build": o.NoBuild = true; break;
                case "--mark-reviewed": o.MarkReviewed = Next(); break;
                case "--review-note": o.ReviewNote = Next(); break;
            }
        }
        return o;
    }
}

public partial class App : Application
{
    public static StartupOptions Options { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Options = StartupOptions.Parse(e.Args);
        var w = new MainWindow();
        MainWindow = w;
        w.Show();
    }
}
