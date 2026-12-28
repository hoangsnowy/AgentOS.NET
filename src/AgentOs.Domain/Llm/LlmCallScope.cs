// Metrics first: every LLM call an agent makes inside a scope is recorded — tokens (fresh / cache read / cache write /
// output / reasoning), cost, latency, provider, outcome. The Board's agents (Coding, Reviewer, Testing, Discovery, the
// Autopilot Orchestrator) run outside the 5-agent pipeline, so their calls never reached Insights; the caller opens a
// scope around one agent run and stores what it collected as one run with its calls.

using System;
using System.Collections.Generic;
using System.Threading;

namespace AgentOs.Domain.Llm;

/// <summary>One LLM call as recorded for metrics.</summary>
public sealed record LlmCallRecord(
    string? AgentRole,
    string Model,
    string Provider,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheWriteTokens,
    int ReasoningTokens,
    decimal CostUsd,
    TimeSpan Latency,
    bool Success,
    string? Error,
    DateTimeOffset At)
{
    /// <summary>Why the call was made (<see cref="LlmRequest.Purpose"/>); null = the agent's own work.</summary>
    public string? Purpose { get; init; }

    /// <summary>The split per model when the call ran on more than one (<see cref="LlmResponse.Models"/>); else empty.</summary>
    public IReadOnlyList<ModelUsage> Models { get; init; } = [];
}

/// <summary>The known <see cref="LlmRequest.Purpose"/> values.</summary>
public static class LlmCallPurposes
{
    /// <summary>A run ended without the JSON reply its prompt asks for, and was asked once for it (Insights counts these).</summary>
    public const string ReplyRecovery = "reply-recovery";
}

/// <summary>Collects the LLM calls made in the current async flow while it is open (innermost scope wins). An open
/// scope also marks the flow as a Board agent run on a real project: the gateway never lets the keyless offline demo
/// answer in place of the real model there (see LlmClientFactory).</summary>
public sealed class LlmCallScope : IDisposable
{
    private static readonly AsyncLocal<LlmCallScope?> CurrentScope = new();

    private readonly LlmCallScope? _previous;
    private readonly List<LlmCallRecord> _calls = [];
    private bool _disposed;

    private LlmCallScope(LlmCallScope? previous) => _previous = previous;

    /// <summary>The open scope of this flow, or null.</summary>
    public static LlmCallScope? Current => CurrentScope.Value;

    /// <summary>Open a scope for this async flow; dispose to close it.</summary>
    public static LlmCallScope Begin()
    {
        var scope = new LlmCallScope(CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>The calls recorded so far.</summary>
    public IReadOnlyList<LlmCallRecord> Calls
    {
        get { lock (_calls) { return [.. _calls]; } }
    }

    /// <summary>Record one call.</summary>
    public void Add(LlmCallRecord call)
    {
        ArgumentNullException.ThrowIfNull(call);
        lock (_calls) { _calls.Add(call); }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        if (ReferenceEquals(CurrentScope.Value, this)) { CurrentScope.Value = _previous; }
    }
}
