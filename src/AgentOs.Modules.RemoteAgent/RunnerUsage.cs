// What a runner says its run used: tokens, and which models. The runner is a program on a member's own computer, so this is
// input to check, not a fact: it ends up in the metrics, in telemetry and on screen. The counts must be possible, and the
// split per model must describe the same tokens as the totals, or Insights' breakdown by model would disagree with every
// other number on the page.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AgentOs.Domain.Llm;

namespace AgentOs.Modules.RemoteAgent;

/// <summary>The checked usage of a run on a member's computer.</summary>
/// <param name="Model">The model that led the run; null when the runner names none that reads like a model id.</param>
/// <param name="Tokens">What the run used, all models together; null when the runner didn't say, or said the impossible.</param>
/// <param name="Split">What each model used, when there was more than one and they add up to <paramref name="Tokens"/>.</param>
internal sealed partial record RunnerUsage(string? Model, TokenUsage? Tokens, IReadOnlyList<ModelUsage> Split)
{
    /// <summary>More models than any real run uses: a longer list is not believed.</summary>
    internal const int MaxModels = 16;

    /// <summary>Checks what the runner reported in <paramref name="result"/>.</summary>
    internal static RunnerUsage Read(RemoteExecResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var tokens = Totals(result);
        // The first entry is the main one. When it is unusable no other takes its place: a helper didn't lead the run.
        return result.Models is { Count: > 0 } models && IsModelId(models[0]?.Model)
            ? new RunnerUsage(models[0].Model, tokens, models.Count > 1 && tokens is not null && AddsUp(models, tokens) ? models : [])
            : new RunnerUsage(null, tokens, []);
    }

    private static TokenUsage? Totals(RemoteExecResult result)
    {
        if (result is not { InputTokens: >= 0 and var input, OutputTokens: >= 0 and var output }) { return null; }
        // The classes are parts of the totals: never more than the whole.
        var read = Math.Clamp(result.CacheReadTokens ?? 0, 0, input);
        return new TokenUsage(input, output, read, Math.Clamp(result.CacheWriteTokens ?? 0, 0, input - read),
            Math.Clamp(result.ReasoningTokens ?? 0, 0, output));
    }

    // All or nothing: every name is a model id and appears once, every count is possible, and together they are the totals.
    private static bool AddsUp(IReadOnlyList<ModelUsage> models, TokenUsage totals) =>
        models.Count <= MaxModels
        && models.All(IsPossible)
        && models.Select(m => m.Model).Distinct(StringComparer.Ordinal).Count() == models.Count
        && models.Sum(m => (long)m.InputTokens) == totals.Input
        && models.Sum(m => (long)m.OutputTokens) == totals.Output
        && models.Sum(m => (long)m.CacheReadTokens) == totals.CacheRead
        && models.Sum(m => (long)m.CacheWriteTokens) == totals.CacheWrite;

    private static bool IsPossible(ModelUsage? m) =>
        m is { CacheReadTokens: >= 0, CacheWriteTokens: >= 0, OutputTokens: >= 0, ReasoningTokens: >= 0 } && IsModelId(m.Model)
        && (long)m.CacheReadTokens + m.CacheWriteTokens <= m.InputTokens && m.ReasoningTokens <= m.OutputTokens;

    private static bool IsModelId(string? name) => name is not null && ModelId().IsMatch(name);

    // A model id as providers and gateways write them (128 characters fit the metrics column).
    [GeneratedRegex(@"\A[A-Za-z0-9@][A-Za-z0-9._:/@-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelId();
}
