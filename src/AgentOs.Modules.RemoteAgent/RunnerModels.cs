// The models a runner says its run used. The runner is a program on a member's own computer, so what it sends is input to
// check, not a fact: the names end up in the metrics, in telemetry and on screen.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AgentOs.Domain.Llm;

namespace AgentOs.Modules.RemoteAgent;

/// <summary>Checks the per-model usage a runner reports (<see cref="RemoteExecResult.Models"/>).</summary>
internal static partial class RunnerModels
{
    /// <summary>More models than any real run uses; the rest are ignored.</summary>
    internal const int MaxModels = 16;

    /// <summary>The reported models that read like models, in the order given (the main one first). Never null.</summary>
    internal static IReadOnlyList<ModelUsage> Clean(IReadOnlyList<ModelUsage>? reported)
    {
        if (reported is not { Count: > 0 }) { return []; }
        var clean = new List<ModelUsage>(Math.Min(reported.Count, MaxModels));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in reported)
        {
            if (clean.Count == MaxModels) { break; }
            if (m?.Model is not { } name || !ModelId().IsMatch(name) || !seen.Add(name)) { continue; }
            var input = Math.Max(0, m.InputTokens);
            var read = Math.Clamp(m.CacheReadTokens, 0, input);
            var output = Math.Max(0, m.OutputTokens);
            clean.Add(new ModelUsage(name, input, output, read, Math.Clamp(m.CacheWriteTokens, 0, input - read), Math.Clamp(m.ReasoningTokens, 0, output)));
        }
        return clean;
    }

    // A model id as providers write them: letters, digits and . _ : / @ - (128 characters fit the metrics column).
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:/@-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelId();
}
