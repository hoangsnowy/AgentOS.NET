// The longest one model turn may take. An SDK's own time-out can end with the first byte, and an answer that stalls after it would
// hold the agent forever. It sits beneath the tool loop, so each turn has its own time: a server run that builds and tests for an
// hour in many short turns is no stall, and stopping it would make the pool run its commands again on the next key.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace AgentOs.Modules.Llm;

internal sealed class TurnDeadlineChatClient(IChatClient inner, TimeSpan deadline) : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        turn.CancelAfter(deadline);
        try
        {
            return await base.GetResponseAsync(messages, options, turn.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (turn.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(CultureInfo.InvariantCulture, $"No complete answer within {deadline.TotalMinutes:0.#} minutes."), ex);
        }
    }
}
