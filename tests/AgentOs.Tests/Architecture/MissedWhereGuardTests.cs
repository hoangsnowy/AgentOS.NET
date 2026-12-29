// CodeQL parity for cs/linq/missed-where, which has no Roslyn twin to switch on in .editorconfig: a foreach whose whole
// body is one if on its item is a filter, and fails here instead of landing as a code-scanning alert after the push.
// Use Where (or OfType); when the test awaits, ToAsyncEnumerable().Where(async (x, ct) => …).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Architecture;

public sealed class MissedWhereGuardTests
{
    private static readonly string[] Scanned = ["src", "tests"];

    [Fact]
    public void Sources_NeverFilterInsideAForeach()
    {
        var root = RepoRoot();
        var offenders = Scanned
            .SelectMany(dir => Directory.EnumerateFiles(Path.Join(root, dir), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                     && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .AsParallel()
            .SelectMany(f => Filters(File.ReadAllText(f))
                .Select(loop => $"{Path.GetRelativePath(root, f)}:{loop.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: foreach ({loop.Identifier} in {loop.Expression})"))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Filters written as a foreach (CodeQL cs/linq/missed-where) — use Where:\n" + string.Join("\n", offenders));
    }

    [Theory]
    [InlineData("foreach (var n in numbers) { if (n > 1) { kept.Add(n); } }")]
    [InlineData("foreach (var n in numbers) if (n > 1) kept.Add(n);")]
    [InlineData("foreach (var n in numbers) { if (onBoard.Contains(n) || !await DoneAsync(n)) { waits.Add(n); } }")]
    public void Filters_FindsALoopThatOnlyFilters(string loop) => Filters(loop).ShouldHaveSingleItem();

    [Theory]
    [InlineData("foreach (var n in numbers.Where(n => n > 1)) { kept.Add(n); }")]
    [InlineData("foreach (var n in numbers) { if (n > 1) { kept.Add(n); } else { other.Add(n); } }")]
    [InlineData("foreach (var n in numbers) { if (n > 1) { kept.Add(n); } count++; }")]
    [InlineData("foreach (var n in numbers) { if (n > 1) { return n; } }")]
    [InlineData("foreach (var n in numbers) { if (Find(n) is { } hit) { kept.Add(hit); } }")]
    [InlineData("foreach (var n in numbers) { if (ready) { kept.Add(n); } }")]
    [InlineData("await foreach (var n in stream) { if (n > 1) { last = n; } }")]
    [InlineData("listener.SetMeasurementEventCallback<long>((_, value, tags, _) => { foreach (var t in tags) { if (t.Key == \"kind\") { kind = t.Value; } } });")]
    public void Filters_IgnoresAnythingElse(string code) => Filters(code).ShouldBeEmpty();

    /// <summary>The loops whose whole body is one <c>if</c> on the item, without <c>else</c>. Not a filter: a body that
    /// leaves the loop (a search), a test that declares a variable (it maps too), an <c>await foreach</c>, and a
    /// measurement's <c>tags</c> (a span, which has no Where).</summary>
    private static IEnumerable<ForEachStatementSyntax> Filters(string source) =>
        CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot()
            .DescendantNodes().OfType<ForEachStatementSyntax>()
            .Where(loop => loop.AwaitKeyword.IsKind(SyntaxKind.None) && loop.Expression is not IdentifierNameSyntax { Identifier.ValueText: "tags" } && IsFilter(loop));

    private static bool IsFilter(ForEachStatementSyntax loop)
    {
        IReadOnlyList<StatementSyntax> body = loop.Statement is BlockSyntax block ? block.Statements : [loop.Statement];
        return body is [IfStatementSyntax { Else: null } test]
            && test.Condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == loop.Identifier.ValueText)
            && !test.Condition.DescendantNodesAndSelf().Any(n => n is SingleVariableDesignationSyntax)
            && !test.Statement.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or BreakStatementSyntax or ThrowStatementSyntax);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Join(dir.FullName, "AgentOs.slnx"))) { return dir.FullName; }
        }
        throw new InvalidOperationException("Repo root (AgentOs.slnx) not found.");
    }
}
