// What the runner sends back for one request — the twin of the server's RemoteExecResult (IRemoteAgentBroker.cs), joined to
// it only by the JSON names (CliModelUsageTests checks them). In its own file so the tests can link it.

using System;
using System.Collections.Generic;

namespace AgentOs.RemoteAgent;

/// <summary>The outcome of one request: the answer or the error, and what the run used.</summary>
internal sealed record RunnerReply(string Id, bool Ok, string Content, string? Error)
{
    // Real usage reported by the CLI (cache reads/writes are a subset of the input); null = not reported.
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? CacheReadTokens { get; init; }
    public int? CacheWriteTokens { get; init; }
    public int? ReasoningTokens { get; init; }

    /// <summary>The models that did the work, the main one first; null = the CLI didn't say.</summary>
    public IReadOnlyList<CliModelTokens>? Models { get; init; }

    /// <summary>This run continued an earlier one's CLI session (<c>--resume &lt;id&gt;</c> in its kept folder) — not a fresh
    /// conversation.</summary>
    public bool Resumed { get; init; }

    /// <summary>The same reply, carrying what the run used.</summary>
    internal RunnerReply With(CliRunUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return this with
        {
            InputTokens = usage.Tokens?.Input,
            OutputTokens = usage.Tokens?.Output,
            CacheReadTokens = usage.Tokens?.CacheRead,
            CacheWriteTokens = usage.Tokens?.CacheWrite,
            ReasoningTokens = usage.Tokens?.Reasoning,
            Models = usage.Models.Count > 0 ? usage.Models : null,
        };
    }
}
