// Which models a CLI run used, and how many tokens each one took — read from the closing result's `modelUsage`.
//
// The server knows only the model an agent profile ASKED for. When the profile picks none (the default for the Board's
// agents) the CLI on this computer decides, and it may use more than one model: a helper agent on a smaller model, or a
// fallback when the first is overloaded. `modelUsage` is also the only complete token count: the result's own `usage`
// leaves out helper agents, and when a helper finishes in the background the CLI prints a second result whose `usage`
// covers just the last turn (measured on Claude Code 2.1.356).
//
// A resumed session (`--resume`) starts from the earlier run's figures, so a follow-up subtracts them (Since). The CLI's
// own keys are kept until then: it restores an earlier model's entry without its `canonicalModel`.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentOs.RemoteAgent;

/// <summary>What one model used in a run. The input includes the cache traffic, like every usage the runner reports.</summary>
/// <param name="ReasoningTokens">Thinking tokens — a subset of the output.</param>
internal sealed record CliModelTokens(string Model, int InputTokens, int OutputTokens, int CacheReadTokens, int CacheWriteTokens,
    int ReasoningTokens = 0)
{
    /// <summary>The model spoke in the run's own conversation, not only in a helper agent's.</summary>
    [JsonIgnore]
    public bool Main { get; init; }

    /// <summary>The CLI's own key for the entry (a cloud provider's id, a dated id…); empty once entries are merged.</summary>
    [JsonIgnore]
    public string Key { get; init; } = string.Empty;
}

/// <summary>What one run used.</summary>
/// <param name="Models">One entry per model, the main one first; empty when the CLI named none.</param>
/// <param name="Tokens">All of them together; null when the CLI reported no usage.</param>
/// <param name="Session">The session's entries as the CLI counts them, for a run that continues it.</param>
internal sealed record CliRunUsage(IReadOnlyList<CliModelTokens> Models,
    (int Input, int Output, int CacheRead, int CacheWrite, int Reasoning)? Tokens, IReadOnlyList<CliModelTokens> Session);

/// <summary>Reads and combines the per-model usage of a CLI run.</summary>
internal static partial class CliModelUsage
{
    // What the CLI writes as the model of a message it made up itself (an error it shows as the assistant's).
    private const string Synthetic = "<synthetic>";

    /// <summary>The model of an assistant event of the run's own conversation; null for a helper agent's, or a message no
    /// model wrote.</summary>
    internal static string? MainModel(JsonElement assistantEvent)
    {
        if (assistantEvent.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String) { return null; }
        return assistantEvent.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("model", out var model) && model.GetStringOrNull() is { Length: > 0 } name && name != Synthetic
            ? name
            : null;
    }

    /// <summary>What a run used, from its closing event.</summary>
    /// <param name="final">The last result the CLI printed: its <c>modelUsage</c> covers every result before it.</param>
    /// <param name="mainModels">Every <see cref="MainModel"/> seen in the run, in order.</param>
    /// <param name="before">The <see cref="CliRunUsage.Session"/> of the run whose session this one resumed; null for a new one.</param>
    internal static CliRunUsage Of(CliProgress.Result final, IReadOnlyList<string> mainModels, IReadOnlyList<CliModelTokens>? before)
    {
        ArgumentNullException.ThrowIfNull(final);
        var session = Read(final.ModelUsage, mainModels, before);
        var run = Since(session, before);
        // Without per-model counts the last turn's own usage is the best there is.
        return new CliRunUsage(ByModel(run), Total(run) ?? final.Tokens(), session);
    }

    /// <summary>The entries of the session so far, one per key of <paramref name="modelUsage"/>. Without it (an older CLI) the
    /// last model that spoke in the run's own conversation, with no token counts.</summary>
    /// <param name="modelUsage">The closing result's <c>modelUsage</c> object.</param>
    /// <param name="mainModels">Every <see cref="MainModel"/> seen in the run, in order.</param>
    /// <param name="before">The entries the session had when it was resumed: they name a key that lost its canonical name.</param>
    internal static IReadOnlyList<CliModelTokens> Read(JsonElement? modelUsage, IReadOnlyList<string> mainModels,
        IReadOnlyList<CliModelTokens>? before = null)
    {
        ArgumentNullException.ThrowIfNull(mainModels);
        if (modelUsage is not { ValueKind: JsonValueKind.Object } usage)
        {
            return mainModels.Count == 0 ? [] : [new CliModelTokens(Name(mainModels[^1]), 0, 0, 0, 0) { Main = true, Key = mainModels[^1] }];
        }

        var main = mainModels.Select(Name).ToHashSet(StringComparer.Ordinal);
        var entries = new List<CliModelTokens>();
        foreach (var entry in usage.EnumerateObject().Where(e => e.Value.ValueKind == JsonValueKind.Object))
        {
            var name = entry.Value.TryGetProperty("canonicalModel", out var c) && c.GetStringOrNull() is { Length: > 0 } canonical
                ? Name(canonical)
                : before?.FirstOrDefault(b => b.Key == entry.Name)?.Model ?? Name(entry.Name);
            var read = Count(entry.Value, "cacheReadInputTokens");
            var write = Count(entry.Value, "cacheCreationInputTokens");
            entries.Add(new CliModelTokens(name, Clamp(Count(entry.Value, "inputTokens") + read + write), Clamp(Count(entry.Value, "outputTokens")),
                Clamp(read), Clamp(write), Clamp(Count(entry.Value, "thinkingTokens")))
            {
                Main = main.Contains(name) || main.Contains(Name(entry.Name)),
                Key = entry.Name,
            });
        }
        return entries;
    }

    /// <summary>What this run added to <paramref name="before"/>, the entries its session already had when it was resumed.
    /// A CLI that starts counting again on resume shows less than before for some model: then nothing is subtracted.</summary>
    internal static IReadOnlyList<CliModelTokens> Since(IReadOnlyList<CliModelTokens> session, IReadOnlyList<CliModelTokens>? before)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Nothing counted before (a first run, or a CLI without modelUsage): there is nothing to take off.
        if (before is null || Total(before) is null) { return session; }
        var now = new Dictionary<string, CliModelTokens>(StringComparer.Ordinal);
        foreach (var m in session) { now[m.Key] = m; }
        var cumulative = before.All(b => now.TryGetValue(b.Key, out var n) && n.InputTokens >= b.InputTokens && n.OutputTokens >= b.OutputTokens
            && n.CacheReadTokens >= b.CacheReadTokens && n.CacheWriteTokens >= b.CacheWriteTokens);
        if (!cumulative) { return session; }
        foreach (var b in before)
        {
            var n = now[b.Key];
            now[b.Key] = n with
            {
                InputTokens = n.InputTokens - b.InputTokens,
                OutputTokens = n.OutputTokens - b.OutputTokens,
                CacheReadTokens = n.CacheReadTokens - b.CacheReadTokens,
                CacheWriteTokens = n.CacheWriteTokens - b.CacheWriteTokens,
                ReasoningTokens = Math.Max(0, n.ReasoningTokens - b.ReasoningTokens),
            };
        }
        return [.. now.Values.Where(m => m.InputTokens + (long)m.OutputTokens > 0)];
    }

    /// <summary>One entry per model, the run's main one first (it is what the run is filed under, even when a helper wrote
    /// more), then by output.</summary>
    internal static IReadOnlyList<CliModelTokens> ByModel(IReadOnlyList<CliModelTokens> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return [.. entries.GroupBy(m => m.Model, StringComparer.Ordinal)
            .Select(g => new CliModelTokens(g.Key, Clamp(g.Sum(m => (long)m.InputTokens)), Clamp(g.Sum(m => (long)m.OutputTokens)),
                Clamp(g.Sum(m => (long)m.CacheReadTokens)), Clamp(g.Sum(m => (long)m.CacheWriteTokens)), Clamp(g.Sum(m => (long)m.ReasoningTokens)))
            { Main = g.Any(m => m.Main) })
            .OrderByDescending(m => m.Main).ThenByDescending(m => m.OutputTokens).ThenByDescending(m => m.InputTokens)
            .ThenBy(m => m.Model, StringComparer.Ordinal)];
    }

    /// <summary>All the entries' tokens together; null when they carry none.</summary>
    internal static (int Input, int Output, int CacheRead, int CacheWrite, int Reasoning)? Total(IReadOnlyList<CliModelTokens> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        long input = 0, output = 0, read = 0, write = 0, reasoning = 0;
        foreach (var m in entries)
        {
            input += m.InputTokens;
            output += m.OutputTokens;
            read += m.CacheReadTokens;
            write += m.CacheWriteTokens;
            reasoning += m.ReasoningTokens;
        }
        return input + output == 0 ? null : (Clamp(input), Clamp(output), Clamp(read), Clamp(write), Clamp(reasoning));
    }

    // One name for one model, however the CLI, the API or a cloud provider spells it: claude-opus-5-6[1m] (a larger context
    // window), claude-haiku-4-5-20251001, claude-haiku-4-5@20251001, us.anthropic.claude-haiku-4-5-20251001-v1:0.
    private static string Name(string model)
    {
        var cloud = model.LastIndexOf("anthropic.", StringComparison.Ordinal);
        var id = cloud >= 0 ? model[(cloud + "anthropic.".Length)..] : model;
        var plain = Spelling().Replace(id, string.Empty);
        return plain.Length > 0 ? plain : model;
    }

    [GeneratedRegex(@"([-@]\d{8})?(-v\d+(:\d+)?)?(\[[^\]]*\])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Spelling();

    private static long Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? Math.Clamp(n, 0, int.MaxValue) : 0;

    private static int Clamp(long value) => (int)Math.Min(value, int.MaxValue);

    private static string? GetStringOrNull(this JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;
}
