using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeTree;

public sealed class GitDiffResult
{
    public bool IsRepo;
    public bool HasHead = true;
    public bool HasChanges;
    public string Summary = "";
    public string BaseRef = "HEAD";
    /// <summary>项目根目录相对路径 → 新文件里改动的行区间（闭区间）。</summary>
    public Dictionary<string, List<(int Start, int End)>> Files = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Untracked = new();
}

public static class GitDiffReader
{
    public static GitDiffResult Read(string root, string? baseRef = null)
    {
        var res = new GitDiffResult();
        res.BaseRef = string.IsNullOrWhiteSpace(baseRef) ? "HEAD" : baseRef!.Trim();
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
        {
            res.Summary = "根目录不存在";
            return res;
        }
        var probe = Run(root, "rev-parse", "--is-inside-work-tree");
        if (probe.code != 0 || probe.stdout.Trim() != "true")
        {
            res.Summary = "未检测到 git 仓库：无改动叠加（结构与诊断仍可查看）";
            return res;
        }
        res.IsRepo = true;

        var refCheck = Run(root, "rev-parse", "--verify", res.BaseRef);
        if (refCheck.code != 0)
        {
            res.HasHead = false;
            res.Summary = res.BaseRef == "HEAD"
                ? "git 仓库尚无提交：无改动叠加"
                : $"git 基准 '{res.BaseRef}' 无效：无改动叠加（{refCheck.stderr.Trim()}）";
            return res;
        }

        var diff = Run(root, "-c", "core.quotepath=false", "diff", "--relative", "--unified=0", "-M", res.BaseRef, "--");
        string diffError = "";
        if (diff.code == 0)
            ParseUnified(diff.stdout, res);
        else
            diffError = diff.stderr.Trim();

        var untracked = Run(root, "-c", "core.quotepath=false", "ls-files", "--others", "--exclude-standard");
        if (untracked.code == 0)
        {
            foreach (var raw in untracked.stdout.Replace("\r\n", "\n").Split('\n'))
            {
                var f = raw.Trim();
                if (f.Length == 0) continue;
                if (!f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                res.Untracked.Add(f.Replace('\\', '/'));
            }
        }

        int hunks = res.Files.Values.Sum(v => v.Count);
        res.HasChanges = res.Files.Count > 0 || res.Untracked.Count > 0;
        string baseLabel = res.BaseRef == "HEAD" ? "HEAD" : res.BaseRef;
        if (diffError.Length > 0)
        {
            res.Summary = $"git diff 失败（基准 {baseLabel}）：{diffError}";
            return res;
        }
        res.Summary = res.HasChanges
            ? $"git 改动：{res.Files.Count} 个文件 · {hunks} 个行区间" +
              (res.Untracked.Count > 0 ? $" · {res.Untracked.Count} 个新文件（未跟踪）" : "") +
              $"（对比 {baseLabel}）"
            : $"git 工作干净：无改动（对比 {baseLabel}）";
        return res;
    }

    private static void ParseUnified(string text, GitDiffResult res)
    {
        string? current = null;
        var hunk = new Regex(@"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@");
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var p = raw[4..].Trim();
                if (p == "/dev/null") { current = null; continue; }
                if (p.StartsWith("b/", StringComparison.Ordinal)) p = p[2..];
                current = p.Replace('\\', '/');
                if (!res.Files.ContainsKey(current)) res.Files[current] = new();
                continue;
            }
            if (current == null) continue;
            if (raw.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var m = hunk.Match(raw);
                if (!m.Success) continue;
                int start = int.Parse(m.Groups[1].Value);
                int count = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1;
                if (count <= 0) count = 1;
                if (start <= 0) start = 1;
                res.Files[current].Add((start, start + count - 1));
            }
        }
    }

    private static string? _gitExe;

    private static string ResolveGit()
    {
        if (_gitExe != null) return _gitExe;
        var cands = new List<string>();
        var env = Environment.GetEnvironmentVariable("CODETREE_GIT");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) cands.Add(env);

        // DSH 的 dsh-ops 自带 git（niubash 运行时）：宿主进程的 PATH 里不一定有 git
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrEmpty(dshHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) dshHome = Path.Combine(home, ".dsh");
        }
        if (!string.IsNullOrEmpty(dshHome))
        {
            try
            {
                var shells = Path.Combine(dshHome, "dsh-ops", "shells");
                if (Directory.Exists(shells))
                {
                    foreach (var prep in Directory.EnumerateDirectories(shells))
                    {
                        foreach (var rel in new[]
                                 {
                                     "winuxcmd/usr/bin/git.exe", "winuxcmd/usr/bin/git",
                                     "usr/bin/git.exe", "usr/bin/git", "bin/git.exe", "bin/git",
                                 })
                        {
                            var p = Path.Combine(prep, rel.Replace('/', Path.DirectorySeparatorChar));
                            if (File.Exists(p)) cands.Add(p);
                        }
                    }
                }
            }
            catch { }
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf))
        {
            cands.Add(Path.Combine(pf, "Git", "cmd", "git.exe"));
            cands.Add(Path.Combine(pf, "Git", "bin", "git.exe"));
        }
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localApp))
            cands.Add(Path.Combine(localApp, "Programs", "Git", "cmd", "git.exe"));
        cands.Add("git");

        foreach (var c in cands)
        {
            if (c != "git" && !File.Exists(c)) continue;
            if (RunExe(c, Environment.CurrentDirectory, "--version").code == 0)
            {
                _gitExe = c;
                return c;
            }
        }
        _gitExe = "git";
        return _gitExe;
    }

    private static (int code, string stdout, string stderr) Run(string workdir, params string[] args)
        => RunExe(ResolveGit(), workdir, args);

    private static (int code, string stdout, string stderr) RunExe(string exe, string workdir, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = workdir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (-1, "", "无法启动 git");
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            return (p.ExitCode, so.GetAwaiter().GetResult(), se.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }
}
