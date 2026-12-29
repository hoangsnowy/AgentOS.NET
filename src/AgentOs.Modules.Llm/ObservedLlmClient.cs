// Reports each call to the open LlmCallScope (see AgentOs.Domain.Llm.LlmCallScope). The factory only wraps a client
// when a scope is open, so the pipeline's own metrics path and every unscoped call are untouched.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;

namespace AgentOs.Modules.Llm;

/// <summary>An <see cref="ILlmClient"/> that records its calls into the scope that was open when it was created.</summary>
internal sealed class ObservedLlmClient(ILlmClient inner, LlmCallScope scope) : ILlmClient
{
    public string Provider => inner.Provider;

    public async Task<LlmResponse> SendAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var watch = Stopwatch.StartNew();
        try
        {
            var r = await inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
            scope.Add(Record(request, r, watch.Elapsed, error: null));
            return r;
        }
        catch (LlmIncompleteException ex)
        {
            // No result, but paid for: its tokens count toward the budget and Insights like any other call's.
            scope.Add(Record(request, ex.Response, watch.Elapsed, Clip(ex.Message)));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            scope.Add(new LlmCallRecord(request.AgentRole, request.Model, inner.Provider, 0, 0, 0, 0, 0, 0m, watch.Elapsed,
                false, Clip(ex.Message), DateTimeOffset.UtcNow) { Purpose = request.Purpose });
            throw;
        }
    }

    private static LlmCallRecord Record(LlmRequest request, LlmResponse r, TimeSpan elapsed, string? error)
        => new(request.AgentRole, r.Model, r.Provider, r.InputTokens, r.OutputTokens,
            r.CacheReadTokens, r.CacheWriteTokens, r.ReasoningTokens, r.CostUsd,
            r.Latency > TimeSpan.Zero ? r.Latency : elapsed, error is null, error, DateTimeOffset.UtcNow)
        { Purpose = request.Purpose, Models = r.Models };

    private static string Clip(string message) => message.Length > 500 ? message[..500] : message;
}
