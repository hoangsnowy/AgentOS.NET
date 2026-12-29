// Regression guard for text contrast (WCAG AA, 4.5:1). Until 2026-12-30 every primary button had white text on --accent, which is
// 3.8:1 in light and 2.7:1 in dark, and errors stood at 2.9:1 on the sign-in card. Colour under white text is a -fill token,
// colour as text is a -text token, on the desktop and on the Keycloak pages.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed partial class ContrastTokensTests
{
    private const double Minimum = 4.5;
    private static readonly string Desktop = Path.Join("src", "AgentOs.Web", "wwwroot", "app.css");
    private static readonly string Workflow = Path.Join("src", "AgentOs.Web", "wwwroot", "orchestration.css");
    private static readonly string Keycloak = Path.Join("infra", "keycloak", "themes", "agentos", "login", "resources", "css", "agentos.css");

    [GeneratedRegex("""(?<selector>[^{}]+)\{(?<body>[^{}]*)\}""")]
    private static partial Regex Rule();

    [GeneratedRegex("""(?<name>--[a-z0-9-]+):\s*(?<value>#[0-9a-fA-F]{6})\b""")]
    private static partial Regex Token();

    [GeneratedRegex("""/\*.*?\*/""", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex("""background(-color)?:\s*var\(--(accent|accent-hover|err|state-danger|syn-blue)\)""")]
    private static partial Regex PlainFill();

    [GeneratedRegex("""(?<![-a-z])color:\s*(#fff(fff)?\b|white|var\(--txt-on-accent\))""")]
    private static partial Regex WhiteText();

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void DesktopTokens_ReachTheMinimum(string theme)
    {
        var tokens = Tokens(Desktop, theme);

        foreach (var fill in new[] { "--accent-fill", "--accent-fill-hover", "--accent-fill-active", "--err-fill" })
        {
            Ratio("#ffffff", tokens[fill]).ShouldBeGreaterThanOrEqualTo(Minimum, $"white on {fill} ({theme})");
        }
        foreach (var text in new[] { "--accent-text", "--ok-text", "--warn-text", "--err-text", "--txt-dim", "--txt-faint" })
        {
            Ratio(tokens[text], tokens["--bg-2"]).ShouldBeGreaterThanOrEqualTo(Minimum, $"{text} on --bg-2 ({theme})");
        }
        // An error chip or box: the text on a 12 % tint of its own colour.
        Ratio(tokens["--err-text"], Mix(tokens["--err"], tokens["--bg-2"], .12)).ShouldBeGreaterThanOrEqualTo(Minimum, $"--err-text on its tint ({theme})");
    }

    [Fact]
    public void KeycloakTokens_AreTheDesktopsLightOnes()
    {
        var desktop = Tokens(Desktop, "light");
        var keycloak = Tokens(Keycloak, "light");

        foreach (var name in new[] { "--accent-fill", "--accent-fill-hover", "--accent-fill-active", "--err-text", "--ok-text", "--warn-text", "--txt-dim" })
        {
            keycloak[name].ShouldBe(desktop[name], name);
        }
    }

    [Fact]
    public void Stylesheets_NeverPutWhiteTextOnAPlainHue()
    {
        var offenders = new[] { Desktop, Workflow, Keycloak }
            .SelectMany(file => Rules(file)
                .Where(r => PlainFill().IsMatch(r.Body) && WhiteText().IsMatch(r.Body))
                .Select(r => $"{Path.GetFileName(file)}: {r.Selector}"))
            .ToList();

        offenders.ShouldBeEmpty("White text needs --accent-fill / --err-fill under it:\n" + string.Join("\n", offenders));
    }

    private static List<(string Selector, string Body)> Rules(string file)
        => [.. Rule().Matches(Comment().Replace(File.ReadAllText(Path.Join(RepoRoot(), file)), string.Empty))
            // An @import before the rule belongs to nobody's selector.
            .Select(m => (m.Groups["selector"].Value.Split(';')[^1].Trim(), m.Groups["body"].Value))];

    // The light values, with the dark theme's own laid over them; one level of var() is followed.
    private static Dictionary<string, string> Tokens(string file, string theme)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var bodies = Rules(file).Where(r => r.Selector == ":root" || (theme == "dark" && r.Selector == ":root[data-theme=\"dark\"]")).Select(r => r.Body).ToList();
        foreach (var token in bodies.SelectMany(b => Token().Matches(b)))
        {
            values[token.Groups["name"].Value] = token.Groups["value"].Value;
        }
        if (!values.ContainsKey("--accent-text") && values.TryGetValue("--accent-active", out var active)) { values["--accent-text"] = active; }
        return values;
    }

    private static double Ratio(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }

    private static double Luminance(string hex)
    {
        var (r, g, b) = Channels(hex);
        return (.2126 * Linear(r)) + (.7152 * Linear(g)) + (.0722 * Linear(b));

        static double Linear(double v) => v / 255 <= .03928 ? v / 255 / 12.92 : Math.Pow(((v / 255) + .055) / 1.055, 2.4);
    }

    private static string Mix(string over, string under, double share)
    {
        var (a, b) = (Channels(over), Channels(under));
        return string.Create(CultureInfo.InvariantCulture, $"#{Part(a.R, b.R):x2}{Part(a.G, b.G):x2}{Part(a.B, b.B):x2}");

        int Part(double x, double y) => (int)Math.Round((x * share) + (y * (1 - share)));
    }

    private static (double R, double G, double B) Channels(string hex)
        => (Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Join(dir.FullName, "AgentOs.slnx"))) { return dir.FullName; }
        }
        throw new InvalidOperationException("Repo root (AgentOs.slnx) not found.");
    }
}
