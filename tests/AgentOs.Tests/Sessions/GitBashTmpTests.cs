// Git Bash's one /tmp for all of a user's programs, and the runner keeping it on the member's own temp folder. The behaviour is
// tested with a private copy of the installed Git Bash runtime: another folder means another shared /tmp, so neither the
// member's open windows nor other tests are involved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AgentOs.RemoteAgent;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Sessions;

public sealed class GitBashTmpTests : IDisposable
{
    private static readonly string[] Programs = ["cat.exe", "cygpath.exe"];

    private readonly string _root = Directory.CreateTempSubdirectory("agentos-gitbash-").FullName;
    private readonly List<Process> _started = [];

    // Also after a failed assertion: no program and no copy is left behind.
    public void Dispose()
    {
        foreach (var program in _started)
        {
            _ = TestFiles.TryIo(() =>
            {
                if (!program.HasExited)
                {
                    program.Kill();
                    program.WaitForExit(5_000);
                }
            });
            program.Dispose();
        }
        _ = TestFiles.TryIo(() => Directory.Delete(_root, recursive: true));
    }

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Join([_root, .. parts])).FullName;

    // ── Which Git Bash ──

    private string FakeGit(string name)
    {
        var bin = Folder(name, "usr", "bin");
        foreach (var file in Programs.Append("msys-2.0.dll")) { File.WriteAllText(Path.Join(bin, file), ""); }
        return Path.Join(_root, name);
    }

    [Theory]
    [InlineData("cmd", false)]
    [InlineData("bin", false)]
    [InlineData("mingw64/bin", false)]
    [InlineData("mingw64/bin", true)]   // as some installers write it: with a separator at the end
    public void FindGitRoot_TheOneOnThePath(string folder, bool separatorAtTheEnd)
    {
        var git = FakeGit("Git");
        var onPath = Folder(["Git", .. folder.Split('/')]);
        File.WriteAllText(Path.Join(onPath, "git.exe"), "");
        if (separatorAtTheEnd) { onPath += Path.DirectorySeparatorChar; }

        GitBashTmp.FindGitRoot(name => name == "PATH" ? string.Join(Path.PathSeparator, Folder("tools"), onPath) : null).ShouldBe(git);
    }

    // Claude Code's order. Holding another Git's /tmp would do nothing for the one its Bash uses.
    [Fact]
    public void FindGitRoot_TheOneClaudeCodeUses()
    {
        var told = FakeGit("PortableGit");
        var installed = FakeGit("programs/Git");
        var onPath = FakeGit("msys64");
        File.WriteAllText(Path.Join(Folder("msys64", "cmd"), "git.exe"), "");
        var env = new Dictionary<string, string>
        {
            [GitBashTmp.BashPathVariable] = Path.Join(told, "bin", "bash.exe"),
            ["ProgramFiles"] = Path.Join(_root, "programs"),
            ["PATH"] = Path.Join(onPath, "cmd"),
        };

        GitBashTmp.FindGitRoot(env.GetValueOrDefault).ShouldBe(told);
        env.Remove(GitBashTmp.BashPathVariable);
        GitBashTmp.FindGitRoot(env.GetValueOrDefault).ShouldBe(Path.GetFullPath(installed));
        env.Remove("ProgramFiles");
        GitBashTmp.FindGitRoot(env.GetValueOrDefault).ShouldBe(onPath);
    }

    // C:\Windows\System32\bash.exe is WSL's, and MSYS2 has a bash of its own: neither says where Git is.
    [Fact]
    public void FindGitRoot_ABashOnThePath_IsNotGit()
    {
        var msys = FakeGit("msys64");
        File.WriteAllText(Path.Join(msys, "usr", "bin", "bash.exe"), "");

        GitBashTmp.FindGitRoot(name => name == "PATH" ? Path.Join(msys, "usr", "bin") : null).ShouldBeNull();
        GitBashTmp.FindGitRoot(_ => null).ShouldBeNull();
        using var none = new GitBashTmp(null);
        none.Ensure().ShouldBeFalse();
        none.EnsureAndTell().ShouldBeNull();
    }

    // ── What /tmp is ──

    private string PrivateGitBash()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Git Bash is on Windows."); }
        if (GitBashTmp.FindGitRoot(Environment.GetEnvironmentVariable) is not { } installed)
        {
            Assert.Skip("Git for Windows isn't installed here.");
            return "";
        }
        var bin = Folder("private", "usr", "bin");
        foreach (var file in Directory.EnumerateFiles(Path.Join(installed, "usr", "bin"), "msys-*.dll")
            .Concat(Programs.Select(f => Path.Join(installed, "usr", "bin", f))))
        {
            File.Copy(file, Path.Join(bin, Path.GetFileName(file)));
        }
        File.Copy(Path.Join(installed, "etc", "fstab"), Path.Join(Folder("private", "etc"), "fstab"));
        return Path.Join(_root, "private");
    }

    private Process Start(string git, string program, string temp, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Join(git, "usr", "bin", program), args) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["TEMP"] = temp;
        psi.Environment["TMP"] = temp;
        var started = Process.Start(psi)!;
        _started.Add(started);
        return started;
    }

    // A Git Bash window (any program of it counts) opened with this temp folder, once it is up.
    private Process Window(string git, string temp)
    {
        var window = Start(git, "cat.exe", temp);
        window.StandardInput.WriteLine("up");
        window.StandardInput.Flush();
        var answer = window.StandardOutput.ReadLineAsync();
        answer.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        answer.Result.ShouldBe("up");
        return window;
    }

    private static void Close(Process window)
    {
        window.StandardInput.Close();
        window.WaitForExit(5_000).ShouldBeTrue();
    }

    // What /tmp is for a program started with this temp folder.
    private string TmpFor(string git, string temp)
    {
        var ask = Start(git, "cygpath.exe", temp, "-w", "/tmp");
        var answer = ask.StandardOutput.ReadToEnd().Trim();
        ask.WaitForExit(5_000).ShouldBeTrue();
        return answer;
    }

    [Fact]
    public void Ensure_TmpStaysTheMembers_WhateverTempARunsShellStartsWith()
    {
        var git = PrivateGitBash();
        var member = Folder("members-temp");
        var run = Folder("run.tmp");
        TmpFor(git, run).ShouldBe(run, StringCompareShould.IgnoreCase);   // alone, a shell's own TEMP is its /tmp

        using var tmp = new GitBashTmp(git, member);
        tmp.EnsureAndTell().ShouldNotBeNull().ShouldContain(member);
        tmp.EnsureAndTell().ShouldBeNull();   // said once

        TmpFor(git, run).ShouldBe(member, StringCompareShould.IgnoreCase);
        tmp.Dispose();
        TmpFor(git, run).ShouldBe(run, StringCompareShould.IgnoreCase);   // nothing of it is left running
    }

    // Another program set /tmp before the runner came: holding now would keep that folder for as long as the runner runs.
    [Fact]
    public void Ensure_TmpIsAnotherFolderAlready_DoesNotKeepIt_AndHoldsAtTheNextRun()
    {
        var git = PrivateGitBash();
        var member = Folder("members-temp");
        var run = Folder("run.tmp");
        var first = Window(git, run);
        TmpFor(git, member).ShouldBe(run, StringCompareShould.IgnoreCase);   // the bug: the member's window gets the run's folder
        using var tmp = new GitBashTmp(git, member);

        tmp.Ensure().ShouldBeFalse();
        tmp.EnsureAndTell().ShouldNotBeNull().ShouldContain(run);   // which folder it is, so that the member can tell why
        Close(first);

        TmpFor(git, member).ShouldBe(member, StringCompareShould.IgnoreCase);
        tmp.Ensure().ShouldBeTrue();
        TmpFor(git, run).ShouldBe(member, StringCompareShould.IgnoreCase);
    }
}
