// Which models a CLI run used, and how many tokens each one took — read from the closing result's `modelUsage`.
//
// The server knows only the model an agent profile ASKED for. When the profile picks none (the default for the Board's
// agents) the CLI on this computer decides, and it may use more than one model: a helper agent on a smaller model, or a
// fallback when the first is overloaded. `modelUsage` is also the only complete token count: the result's own `usage`
// leaves out helper agents, and when a helper finishes in the background the CLI prints a second result whose `usage`
// covers just the last turn (measured on Claude Code 2.1.356).
//
// A resumed session (`--resume`) starts from the earlier run's figures, so a follow-up subtracts them (Since).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentOs.RemoteAgent;

/// <summary>What one model used in a run. The input includes the cache traffic, like every usage the runner reports.</summary>
/// <param name="ReasoningTokens">Thinking tokens — a subset of the output.</param>
/// <param name="Main">The model spoke in the run's own conversation, not only in a helper agent's.</param>
internal sealed record CliModelTokens(string Model, int InputTokens, int OutputTokens, int CacheReadTokens, int CacheWriteTokens,
    int ReasoningTokens = 0, [property: JsonIgnore] bool Main = false);

/// <summary>Reads and combines the per-model usage of a CLI run.</summary>
internal static class CliModelUsage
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

    /// <summary>The models of a run, the main one first (then by output). Without <paramref name="modelUsage"/> (an older
    /// CLI) the last model that spoke in the run's own conversation, with no token counts.</summary>
    /// <param name="modelUsage">The closing result's <c>modelUsage</c> object.</param>
    /// <param name="mainModels">Every <see cref="MainModel"/> seen in the run, in order.</param>
    internal static IReadOnlyList<CliModelTokens> Read(JsonElement? modelUsage, IReadOnlyList<string> mainModels)
    {
        ArgumentNullException.ThrowIfNull(mainModels);
        if (modelUsage is not { ValueKind: JsonValueKind.Object } usage)
        {
            return mainModels.Count == 0 ? [] : [new CliModelTokens(Name(mainModels[^1]), 0, 0, 0, 0, Main: true)];
        }

        var models = new Dictionary<string, CliModelTokens>(StringComparer.Ordinal);
        foreach (var entry in usage.EnumerateObject().Where(e => e.Value.ValueKind == JsonValueKind.Object))
        {
            // The key can carry a cloud provider's prefix or a date; the canonical name is the one prices and people use.
            var canonical = entry.Value.TryGetProperty("canonicalModel", out var c) && c.GetStringOrNull() is { Length: > 0 } known ? known : entry.Name;
            var name = Name(canonical);
            var read = Count(entry.Value, "cacheReadInputTokens");
            var write = Count(entry.Value, "cacheCreationInputTokens");
            var tokens = new CliModelTokens(name, Clamp(Count(entry.Value, "inputTokens") + read + write), Clamp(Count(entry.Value, "outputTokens")),
                Clamp(read), Clamp(write), Clamp(Count(entry.Value, "thinkingTokens")), mainModels.Any(m => Name(m) == Name(entry.Name) || Name(m) == name));
            models[name] = models.TryGetValue(name, out var same) ? Add(same, tokens) : tokens;
        }
        return Order(models.Values);
    }

    /// <summary>What this run added to <paramref name="before"/>, the figures its session already had when it was resumed.
    /// A CLI that starts counting again on resume shows less than before for some model: then nothing is subtracted.</summary>
    internal static IReadOnlyList<CliModelTokens> Since(IReadOnlyList<CliModelTokens> total, IReadOnlyList<CliModelTokens>? before)
    {
        ArgumentNullException.ThrowIfNull(total);
        if (before is not { Count: > 0 }) { return total; }
        var now = total.ToDictionary(m => m.Model, StringComparer.Ordinal);
        var cumulative = before.All(b => now.TryGetValue(b.Model, out var n) && n.InputTokens >= b.InputTokens && n.OutputTokens >= b.OutputTokens
            && n.CacheReadTokens >= b.CacheReadTokens && n.CacheWriteTokens >= b.CacheWriteTokens);
        if (!cumulative) { return total; }
        foreach (var b in before)
        {
            var n = now[b.Model];
            now[b.Model] = n with
            {
                InputTokens = n.InputTokens - b.InputTokens,
                OutputTokens = n.OutputTokens - b.OutputTokens,
                CacheReadTokens = n.CacheReadTokens - b.CacheReadTokens,
                CacheWriteTokens = n.CacheWriteTokens - b.CacheWriteTokens,
                ReasoningTokens = Math.Max(0, n.ReasoningTokens - b.ReasoningTokens),
            };
        }
        return Order(now.Values.Where(m => m.InputTokens + (long)m.OutputTokens > 0));
    }

    /// <summary>All the models' tokens together; null when they carry none.</summary>
    internal static (int Input, int Output, int CacheRead, int CacheWrite, int Reasoning)? Total(IReadOnlyList<CliModelTokens> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        long input = 0, output = 0, read = 0, write = 0, reasoning = 0;
        foreach (var m in models)
        {
            input += m.InputTokens;
            output += m.OutputTokens;
            read += m.CacheReadTokens;
            write += m.CacheWriteTokens;
            reasoning += m.ReasoningTokens;
        }
        return input + output == 0 ? null : (Clamp(input), Clamp(output), Clamp(read), Clamp(write), Clamp(reasoning));
    }

    // The main model first: it is the one the run is filed under. A helper may write more than it does.
    private static List<CliModelTokens> Order(IEnumerable<CliModelTokens> models) =>
        [.. models.OrderByDescending(m => m.Main).ThenByDescending(m => m.OutputTokens).ThenByDescending(m => m.InputTokens)
            .ThenBy(m => m.Model, StringComparer.Ordinal)];

    private static CliModelTokens Add(CliModelTokens a, CliModelTokens b) =>
        new(a.Model, Clamp((long)a.InputTokens + b.InputTokens), Clamp((long)a.OutputTokens + b.OutputTokens),
            Clamp((long)a.CacheReadTokens + b.CacheReadTokens), Clamp((long)a.CacheWriteTokens + b.CacheWriteTokens),
            Clamp((long)a.ReasoningTokens + b.ReasoningTokens), a.Main || b.Main);

    // "claude-opus-5-6[1m]" is the same model with a larger context window.
    private static string Name(string model)
    {
        var variant = model.IndexOf('[', StringComparison.Ordinal);
        return variant > 0 ? model[..variant] : model;
    }

    private static long Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? Math.Clamp(n, 0, int.MaxValue) : 0;

    private static int Clamp(long value) => (int)Math.Min(value, int.MaxValue);

    private static string? GetStringOrNull(this JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;
}
