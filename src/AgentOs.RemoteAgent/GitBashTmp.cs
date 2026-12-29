// Git Bash on Windows has ONE /tmp for all of a user's Git Bash programs: the first of them to start maps it to its own TEMP,
// the others take that over, and it stays until the last one has exited. A scoped run's shell starts with the run's temp folder
// as TEMP (so its files go with the run). When such a shell came first, the member's own Git Bash windows got the run's folder
// as /tmp — and lost it, with whatever they had put there, when the run ended (seen on the lab, 2026-12-29: "could not find
// /tmp, please create!").
//
// So the runner keeps one tiny Git Bash program running with the member's own TEMP for as long as it runs itself: /tmp stays
// the member's. For a run it is therefore never its own folder, and the guard refuses it (ScopedWriteGuard.cs).

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentOs.RemoteAgent;

/// <summary>Keeps Git Bash's <c>/tmp</c> on the member's own temp folder while the runner runs (Windows). Thread-safe.</summary>
internal sealed class GitBashTmp : IDisposable
{
    /// <summary>Claude Code's own variable for the Git Bash it uses.</summary>
    internal const string BashPathVariable = "CLAUDE_CODE_GIT_BASH_PATH";

    private const int AnswerMs = 5_000;

    private readonly string? _gitRoot;
    private readonly string _temp;
    private readonly object _gate = new();
    private Process? _holder;
    private string? _elsewhere;   // what /tmp was when it wasn't the member's
    private string? _told;

    /// <summary>For the Git Bash installed in <paramref name="gitRoot"/> (null: there is none, nothing is ever held);
    /// <paramref name="temp"/> is the member's temp folder (default: this process's).</summary>
    internal GitBashTmp(string? gitRoot, string? temp = null)
    {
        _gitRoot = gitRoot;
        _temp = temp ?? Path.GetTempPath();
    }

    /// <summary>This runner's.</summary>
    internal static GitBashTmp Shared { get; } =
        new(OperatingSystem.IsWindows() ? FindGitRoot(Environment.GetEnvironmentVariable) : null);

    /// <summary>
    /// Hold it from now on, unless it is held already. False: there is no Git Bash here, or <c>/tmp</c> is another folder right
    /// now because of a Git Bash program that started before — holding would keep that one alive, so the next run asks again.
    /// </summary>
    internal bool Ensure()
    {
        if (_gitRoot is null) { return false; }
        lock (_gate)
        {
            if (_holder is { HasExited: false }) { return true; }
            Release();
            _elsewhere = null;
            try
            {
                // It waits for input that never comes, and exits by itself when this runner is gone (its input closes).
                _holder = Start("cat.exe");
                if (_holder is not null && IsUp(_holder))
                {
                    _elsewhere = TmpNow();
                    if (IsMembersTemp(_elsewhere)) { return true; }
                }
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or AggregateException)
            {
                _ = ex; // best effort: without it a run's shell may set /tmp, as it did before
            }
            Release();
            return false;
        }
    }

    /// <summary><see cref="Ensure"/>, and what to tell the member about it: a line when something changed since the last time, else null.</summary>
    internal string? EnsureAndTell()
    {
        if (_gitRoot is null) { return null; }
        lock (_gate)
        {
            var line = Ensure() ? $"[agent] Git Bash's /tmp stays {_temp} while this runner runs."
                : string.IsNullOrEmpty(_elsewhere) ? "[agent] Git Bash couldn't be asked what its /tmp is; trying again from time to time."
                : $"[agent] Git Bash's /tmp is {_elsewhere} until every Git Bash program that is open now has closed; this runner keeps it on {_temp} after that.";
            if (line == _told) { return null; }
            _told = line;
            return line;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate) { Release(); }
    }

    /// <summary>
    /// The Git for Windows folder whose Bash the CLI uses, looked for in Claude Code's order: the one it is told about, where the
    /// installer puts it, the git on the PATH (a bash there may be WSL's or MSYS2's own); then a member's own installation. Null
    /// when there is none.
    /// </summary>
    internal static string? FindGitRoot(Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(env);
        var onPath = (env("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(dir => File.Exists(Path.Join(dir, "git.exe")));
        string? In(string variable, params string[] folder) => env(variable) is { Length: > 0 } parent ? Path.Join([parent, .. folder]) : null;
        IEnumerable<string?> folders =
        [
            env(BashPathVariable) is { Length: > 0 } bash ? Path.GetDirectoryName(bash) : null,
            In("ProgramFiles", "Git"),
            In("ProgramFiles(x86)", "Git"),
            .. onPath,
            In("LOCALAPPDATA", "Programs", "Git"),
        ];
        return folders.Select(f => RootAbove(f is null ? null : Path.TrimEndingDirectorySeparator(f))).FirstOrDefault(root => root is not null);
    }

    // <root>\cmd, <root>\bin, <root>\usr\bin and <root>\mingw64\bin all lead to <root>.
    private static string? RootAbove(string? folder)
    {
        for (var up = 0; up < 3 && !string.IsNullOrEmpty(folder); up++, folder = Path.GetDirectoryName(folder))
        {
            var bin = Path.Join(folder, "usr", "bin");
            if (File.Exists(Path.Join(bin, "msys-2.0.dll")) && File.Exists(Path.Join(bin, "cat.exe")) && File.Exists(Path.Join(bin, "cygpath.exe")))
            {
                return folder;
            }
        }
        return null;
    }

    // It has taken /tmp over, or set it, once it answers. A started process alone isn't enough: until its runtime is up, a run's
    // shell could still be the first.
    private static bool IsUp(Process holder)
    {
        holder.StandardInput.WriteLine("up");
        holder.StandardInput.Flush();
        var answer = holder.StandardOutput.ReadLineAsync();
        return answer.Wait(AnswerMs) && answer.Result == "up";
    }

    // What /tmp is for every Git Bash program right now.
    private string? TmpNow()
    {
        using var ask = Start("cygpath.exe", "-w", "/tmp");
        if (ask is null) { return null; }
        ask.StandardInput.Close();
        if (!ask.WaitForExit(AnswerMs))
        {
            ask.Kill();
            return null;
        }
        return ask.StandardOutput.ReadToEnd().Trim();
    }

    // By a file, not by name: TEMP may be a short name (C:\Users\ADMINI~1\…) or a link.
    private bool IsMembersTemp(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) { return false; }
        var name = "agentos-net-" + Guid.NewGuid().ToString("N");
        var file = Path.Join(_temp, name);
        File.WriteAllBytes(file, []);
        try
        {
            return File.Exists(Path.Join(folder, name));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private Process? Start(string program, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Join(_gitRoot, "usr", "bin", program), args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _gitRoot,
        };
        psi.Environment["TEMP"] = _temp;
        psi.Environment["TMP"] = _temp;
        psi.Environment["LC_ALL"] = "C.UTF-8";   // folder names as UTF-8, whatever the member's locale is
        return Process.Start(psi);
    }

    private void Release()
    {
        if (_holder is not { } holder) { return; }
        _holder = null;
        try
        {
            holder.StandardInput.Close();
            if (!holder.WaitForExit(AnswerMs)) { holder.Kill(); }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            _ = ex; // it is gone already
        }
        finally
        {
            holder.Dispose();
        }
    }
}
