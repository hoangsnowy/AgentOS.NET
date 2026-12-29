// Regression guard: every form control says what it is, and the keyboard reaches it. Until 2026-12-30 the checkbox of every Toggle
// was display: none, so no switch in Settings could be used without a mouse, and seventeen controls had no name for a screen reader
// (a placeholder is an example, not a name).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed partial class ControlNamesGuardTests
{
    // An attribute's value may hold a ">" (a lambda), so quoted parts are read as a whole.
    [GeneratedRegex("""<(?<close>/?)(?<name>input|select|textarea|label|Field|Toggle)\b(?<attributes>(?:[^>"']|"[^"]*"|'[^']*')*)>""")]
    private static partial Regex Tag();

    [GeneratedRegex("""@\*.*?\*@""", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex("""\b(aria-label|aria-labelledby|title|Label|AriaLabel|Title)="[^"]""")]
    private static partial Regex Name();

    [GeneratedRegex("""\bid="(?<id>[^"]+)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Id();

    [GeneratedRegex("""[^{}]*\binput\b[^{}]*\{[^}]*(display:\s*none|visibility:\s*hidden)[^}]*\}""")]
    private static partial Regex HiddenInputRule();

    [Fact]
    public void EveryFormControl_HasAName()
    {
        var src = Path.Join(RepoRoot(), "src");
        var nameless = Directory.EnumerateFiles(src, "*.razor", SearchOption.AllDirectories)
            .SelectMany(f => Nameless(File.ReadAllText(f)).Select(tag => $"{Path.GetFileName(f)}: {tag}"))
            .ToList();

        nameless.ShouldBeEmpty("Put the control in a <Field> or a <label>, or give it an aria-label (AriaLabel on a Toggle):\n" + string.Join("\n", nameless));
    }

    [Theory]
    [InlineData("""<input placeholder="main" />""", false)]
    [InlineData("""<input aria-label="Base branch" />""", true)]
    [InlineData("""<Field Label="Name"><input /></Field>""", true)]
    [InlineData("""<Field Label="Name"><input /></Field><select></select>""", false)]
    [InlineData("""<label for="a">Name</label><input id="a" />""", true)]
    [InlineData("""<input id="a" />""", false)]
    [InlineData("""<Toggle CheckedChanged="(v) => _on = v" />""", false)]
    [InlineData("""<Toggle CheckedChanged="(v) => _on = v" AriaLabel="Focus mode" />""", true)]
    [InlineData("""@* <input /> *@""", true)]
    public void Nameless_FindsOnlyControlsWithoutAName(string markup, bool named)
        => Nameless(markup).Count.ShouldBe(named ? 0 : 1);

    // Out of sight, not out of reach: display: none and visibility: hidden take a control out of the tab order.
    [Fact]
    public void Stylesheet_NeverHidesAnInputFromTheKeyboard()
    {
        var css = File.ReadAllText(Path.Join(RepoRoot(), "src", "AgentOs.Web", "wwwroot", "app.css"));

        HiddenInputRule().Matches(css).Select(m => m.Value.Trim()).ShouldBeEmpty();
        css.ShouldContain(".toggle input:focus-visible + .toggle-track");
    }

    private static List<string> Nameless(string razor)
    {
        var markup = Comment().Replace(razor, string.Empty);
        var found = new List<string>();
        var inLabel = 0;
        foreach (Match tag in Tag().Matches(markup))
        {
            var attributes = tag.Groups["attributes"].Value;
            var closes = tag.Groups["close"].Length > 0;
            if (tag.Groups["name"].Value is "label" or "Field")
            {
                if (!attributes.TrimEnd().EndsWith('/')) { inLabel += closes ? -1 : 1; }
                continue;
            }
            var id = Id().Match(attributes).Groups["id"].Value;
            var labelled = inLabel > 0 || Name().IsMatch(attributes)
                || (id.Length > 0 && markup.Contains($"for=\"{id}\"", StringComparison.Ordinal));
            if (!closes && !labelled && !attributes.Contains("type=\"hidden\"", StringComparison.Ordinal)) { found.Add(tag.Value); }
        }
        return found;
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
