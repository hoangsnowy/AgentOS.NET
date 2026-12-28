namespace AgentOs.Domain.Llm;

/// <summary>What one model used within a call that ran on more than one: an agent CLI on a member's computer may give part
/// of the work to a helper on another model. The input includes the cache traffic, like <see cref="TokenUsage"/>.</summary>
/// <param name="Model">The model id.</param>
/// <param name="InputTokens">All prompt tokens (fresh + cache read + cache write).</param>
/// <param name="OutputTokens">Tokens it generated.</param>
/// <param name="CacheReadTokens">Prompt tokens read from the cache — a subset of the input.</param>
/// <param name="CacheWriteTokens">Prompt tokens written to the cache — a subset of the input.</param>
/// <param name="ReasoningTokens">Thinking tokens — a subset of the output.</param>
public sealed record ModelUsage(string Model, int InputTokens, int OutputTokens, int CacheReadTokens = 0, int CacheWriteTokens = 0,
    int ReasoningTokens = 0);
