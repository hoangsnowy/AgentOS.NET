// "Run on my machine" without YOLO: the scoped flags never bypass permissions, deny history rewrites and
// credential access, and every run gets its own directory under the configured root.

using AgentOs.RemoteAgent;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Sessions;

public sealed class ScopedAutonomyTests
{
    // The server asks per request; the machine's owner can refuse ("off") or grant every request ("scoped").
    [Theory]
    [InlineData("scoped", null, true)]
    [InlineData(" SCOPED ", "", true)]
    [InlineData(null, null, false)]
    [InlineData("full", null, false)]
    [InlineData("scoped", "off", false)]
    [InlineData("scoped", " OFF ", false)]
    [InlineData(null, "scoped", true)]
    public void Grants_RequestAndMachineSetting_MachineOwnerHasTheLastWord(string? requested, string? machine, bool expected) =>
        ScopedAutonomy.Grants(requested, machine).ShouldBe(expected);

    [Fact]
    public void ArgsFor_Claude_AcceptsEditsWithAllowAndDenyLists_NeverBypasses()
    {
        var args = ScopedAutonomy.ArgsFor("claude");

        args.ShouldContain("acceptEdits");
        args.ShouldNotContain("bypassPermissions");
        args.ShouldNotContain("--dangerously-skip-permissions");
        args.ShouldContain("Bash(git clone *)");
        args.ShouldContain("Bash(dotnet *)");
        args.ShouldContain("Bash(cargo *)");                // Rust: cargo build / test / fmt / clippy, like npm
        args.ShouldContain("PowerShell(cargo *)");
        args.ShouldContain("Bash(cargo install*)");         // denied: installs into ~/.cargo, outside the run folder
        args.ShouldContain("Bash(cargo publish*)");
        args.ShouldContain("Bash(git push --force*)");
        args.ShouldContain("Bash(gh auth *)");
        args.ShouldContain("Read(~/.ssh/**)");
        args.ShouldContain("Read(~/AppData/Roaming/**)");
        args.ShouldNotContain("Bash(cat *)");
        args.ShouldNotContain("Bash(node *)");
        args.ShouldContain("Bash(node tools/*)");
        args.ShouldContain("Bash(git merge *)");           // a fix run brings its branch up to date with main
        args.ShouldContain("Bash(node .claude/skills/*)");   // a skill's own script (a design lint a ticket asks for)
        args.ShouldContain("PowerShell(git clone *)");      // Windows: claude's PowerShell tool gets the same rules
        args.ShouldContain("PowerShell(git push --force*)");   // the repo's own scripts (a reference decoder) — not node -e
        // Deny list comes after the allow list so the variadic --allowedTools ends at --disallowedTools.
        Array.IndexOf(args, "--disallowedTools").ShouldBeGreaterThan(Array.IndexOf(args, "--allowedTools"));
    }

    [Fact]
    public void ClaudeLists_NothingIsBothAllowedAndDenied() =>
        ScopedAutonomy.ClaudeAllowed.Intersect(ScopedAutonomy.ClaudeDenied).ShouldBeEmpty();

    // A bare file-tool allow rule applies to every path on the machine; acceptEdits is what keeps edits inside
    // the run directory (found by a live smoke run that wrote into the home directory).
    [Fact]
    public void ClaudeAllowed_NoUnscopedFileTool() =>
        ScopedAutonomy.ClaudeAllowed.ShouldAllBe(rule => rule.StartsWith("Bash(", StringComparison.Ordinal)
            || rule == "BashOutput" || rule == "KillShell"); // its own background shells (the Testing agent's app)

    // A Read deny rule that covered the run root would lock the agent out of its own checkout (a live smoke run
    // with "Read(~/AppData/**)" could not read README.md under %LOCALAPPDATA%).
    [Fact]
    public void ClaudeDenied_NoReadRuleCoversTheDefaultRunRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Path.GetRelativePath(home, ScopedAutonomy.DefaultRoot()).Replace('\\', '/') + "/";
        var denied = ScopedAutonomy.ClaudeDenied
            .Where(r => r.StartsWith("Read(~/", StringComparison.Ordinal))
            .Select(r => r["Read(~/".Length..^1].Replace("**", string.Empty, StringComparison.Ordinal));
        denied.ShouldAllBe(prefix => !root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // claude parses a trailing ":*" as its legacy prefix syntax and then matches the "*" before it literally.
    [Fact]
    public void ClaudeRules_NoneEndInLegacyPrefixSyntax() =>
        ScopedAutonomy.ClaudeAllowed.Concat(ScopedAutonomy.ClaudeDenied)
            .ShouldAllBe(rule => !rule.EndsWith(":*)", StringComparison.Ordinal));

    [Theory]
    [InlineData("codex")]
    [InlineData("C:\\tools\\codex.cmd")]
    public void ArgsFor_Codex_UsesWorkspaceWriteSandbox(string command) =>
        ScopedAutonomy.ArgsFor(command).ShouldBe(["--sandbox", "workspace-write", "-c", "sandbox_workspace_write.network_access=true"]);

    [Fact]
    public void CreateRunDirectory_PlainId_CreatesEmptyDirUnderRoot()
    {
        var root = Path.Join(Path.GetTempPath(), "agentos-scoped-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = ScopedAutonomy.CreateRunDirectory(root, "3b53273fe53b42e2");

            Directory.Exists(dir).ShouldBeTrue();
            Path.GetDirectoryName(dir).ShouldBe(Path.GetFullPath(root));
            dir.ShouldEndWith("-3b53273fe53b42e2");
            Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty();
        }
        finally
        {
            ScopedAutonomy.TryDelete(root);
        }
    }

    [Theory]
    [InlineData("..\\..\\Windows")]
    [InlineData("../../etc")]
    [InlineData("")]
    public void CreateRunDirectory_CraftedId_StaysUnderRoot(string requestId)
    {
        var root = Path.Join(Path.GetTempPath(), "agentos-scoped-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = ScopedAutonomy.CreateRunDirectory(root, requestId);

            Path.GetDirectoryName(dir).ShouldBe(Path.GetFullPath(root));
            dir.ShouldNotContain("..");
        }
        finally
        {
            ScopedAutonomy.TryDelete(root);
        }
    }

    [Fact]
    public void TryDelete_ReadOnlyFiles_RemovesDirectory()
    {
        var dir = Path.Join(Path.GetTempPath(), "agentos-scoped-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, ".git", "objects"));
        var pack = Path.Join(dir, ".git", "objects", "pack.idx");
        File.WriteAllText(pack, "x");
        File.SetAttributes(pack, FileAttributes.ReadOnly);

        ScopedAutonomy.TryDelete(dir);

        Directory.Exists(dir).ShouldBeFalse();
    }
}

public sealed class TestDataTests
{
    [Fact]
    public void Parse_KeepsOnlyPlainNamesAndExistingAbsolutePaths()
    {
        var dir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, '/');

        var data = TestData.Parse($"CHESS_LIBRARY_PATH={dir}; lower={dir}; PATH={dir}; REL=relative/x; MISSING={dir}/no-such-dir-{Guid.NewGuid():N}; =x; NOEQUALS");

        data.ShouldHaveSingleItem().ShouldBe(("CHESS_LIBRARY_PATH", dir));
    }

    [Theory]
    [InlineData(@"D:\ChessBooks", true, "Read(//d/ChessBooks/**)")]
    [InlineData(@"D:\Chess Books\", true, "Read(//d/Chess Books/**)")]
    [InlineData(@"D:\data\games.pgn", false, "Read(//d/data/games.pgn)")]
    [InlineData("/data/chess", true, "Read(//data/chess/**)")]
    [InlineData(@"D:\", true, null)]                 // never a whole drive
    [InlineData("/", true, null)]
    [InlineData(@"D:\data\..\..", true, null)]
    [InlineData(@"D:\data*", true, null)]            // would match more than the folder
    [InlineData(@"D:\a),Bash(rm", true, null)]       // would end the rule and start another
    public void ReadRule_CoversExactlyThatPathOrNothing(string path, bool isFolder, string? expected) =>
        TestData.ReadRule(path, isFolder).ShouldBe(expected);

    [Fact]
    public void ArgsFor_ClaudeWithTestData_MayReadItAndNothingMore()
    {
        var dir = Directory.CreateTempSubdirectory("agentos-data-").FullName;
        try
        {
            var plain = ScopedAutonomy.ArgsFor("claude");
            var rule = TestData.ReadRule(dir, isFolder: true).ShouldNotBeNull();

            var args = ScopedAutonomy.ArgsFor("claude", [("CHESS_LIBRARY_PATH", dir), ("SAME", dir)]);

            args.Except(plain).ShouldBe([rule]);        // one read rule: no --add-dir, no edit rule
            Array.IndexOf(args, rule).ShouldBeLessThan(Array.IndexOf(args, "--disallowedTools"));
            ScopedAutonomy.ArgsFor("codex", [("CHESS_LIBRARY_PATH", dir)]).ShouldBe(ScopedAutonomy.ArgsFor("codex"));
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    [Fact]
    public void PromptNote_NamesTheDataButNeverThePath()
    {
        var note = TestData.PromptNote([("CHESS_LIBRARY_PATH", @"D:\Chess")]);

        note.ShouldContain("CHESS_LIBRARY_PATH");
        note.ShouldNotContain(@"D:\Chess");
        TestData.PromptNote([]).ShouldBeEmpty();
    }
}
