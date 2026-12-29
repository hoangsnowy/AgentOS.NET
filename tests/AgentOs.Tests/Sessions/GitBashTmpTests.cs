// Git Bash's one /tmp for all of a user's programs, and the runner keeping it on the member's own temp folder. The behaviour is
// tested with a private copy of the installed Git Bash runtime: another folder means another shared /tmp, so neither the
// member's open windows nor other tests are involved.

using System;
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

    public void Dispose() => _ = TestFiles.TryIo(() => Directory.Delete(_root, recursive: true));

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Join([_root, .. parts])).FullName;

    // ── Which Git Bash ──

    private string FakeGit(string name)
    {
        var bin = Folder(name, "usr", "bin");
        foreach (var file in Programs.Append("msys-2.0.dll")) { File.WriteAllText(Path.Join(bin, file), ""); }
        return Path.Join(_root, name);
    }

    [Theory]
    [InlineData("cmd", "git.exe")]
    [InlineData("bin", "bash.exe")]
    [InlineData("mingw64/bin", "git.exe")]
    [InlineData("usr/bin", "bash.exe")]
    public void FindGitRoot_TheOneOnThePath(string folder, string program)
    {
        var git = FakeGit("Git");
        var onPath = Folder(["Git", .. folder.Split('/')]);
        File.WriteAllText(Path.Join(onPath, program), "");

        GitBashTmp.FindGitRoot(name => name == "PATH" ? string.Join(Path.PathSeparator, Folder("tools"), onPath) : null).ShouldBe(git);
    }

    [Fact]
    public void FindGitRoot_ClaudeCodesOwnBash_ComesFirst()
    {
        var portable = FakeGit("PortableGit");
        var installed = FakeGit("Git");
        File.WriteAllText(Path.Join(Folder("Git", "cmd"), "git.exe"), "");

        GitBashTmp.FindGitRoot(name => name switch
        {
            GitBashTmp.BashPathVariable => Path.Join(portable, "bin", "bash.exe"),
            "PATH" => Path.Join(installed, "cmd"),
            _ => null,
        }).ShouldBe(portable);
    }

    // C:\Windows\System32\bash.exe is WSL: it has no /tmp of ours.
    [Fact]
    public void FindGitRoot_ABashThatIsNotGits_IsNone()
    {
        File.WriteAllText(Path.Join(Folder("System32"), "bash.exe"), "");

        GitBashTmp.FindGitRoot(name => name == "PATH" ? Path.Join(_root, "System32") : null).ShouldBeNull();
        GitBashTmp.FindGitRoot(_ => null).ShouldBeNull();
        using var none = new GitBashTmp(null);
        none.Ensure().ShouldBeFalse();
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

    private static Process Start(string git, string program, string temp, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Join(git, "usr", "bin", program), args) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["TEMP"] = temp;
        psi.Environment["TMP"] = temp;
        return Process.Start(psi)!;
    }

    // A Git Bash window (any program of it counts) opened with this temp folder, once it is up.
    private static Process Window(string git, string temp)
    {
        var window = Start(git, "cat.exe", temp);
        window.StandardInput.WriteLine("up");
        window.StandardInput.Flush();
        window.StandardOutput.ReadLine().ShouldBe("up");
        return window;
    }

    private static void Close(Process window)
    {
        window.StandardInput.Close();
        window.WaitForExit(5_000).ShouldBeTrue();
        window.Dispose();
    }

    // What /tmp is for a program started with this temp folder.
    private static string TmpFor(string git, string temp)
    {
        using var ask = Start(git, "cygpath.exe", temp, "-w", "/tmp");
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
        tmp.Ensure().ShouldBeTrue();
        tmp.Ensure().ShouldBeTrue();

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
        Close(first);

        TmpFor(git, member).ShouldBe(member, StringCompareShould.IgnoreCase);
        tmp.Ensure().ShouldBeTrue();
        TmpFor(git, run).ShouldBe(member, StringCompareShould.IgnoreCase);
    }
}
