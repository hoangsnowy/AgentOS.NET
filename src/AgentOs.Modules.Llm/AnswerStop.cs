// Why a model stopped, across providers. Microsoft.Extensions.AI knows "length" and "content filter"; Anthropic has more reasons
// (a context that is full, a schema that was not met), so Claude's are read from the raw message. A tool loop ends with
// the turn that broke off (UsageNormalizingChatClient takes its tool calls out), so the last turn always tells.

using AgentOs.Domain.Llm;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace AgentOs.Modules.Llm;

internal static class AnswerStop
{
    /// <summary>Why <paramref name="response"/> ended.</summary>
    public static LlmStop Of(ChatResponse response)
    {
        if (response.RawRepresentation is Message { StopReason: { } reason })
        {
            // As the API writes them: the newest models can stop for a reason that this version of the SDK has no name for.
            switch (reason.Raw())
            {
                case "max_tokens": return LlmStop.OutputLimit;
                case "model_context_window_exceeded": return LlmStop.ContextLimit;
                case "refusal": return LlmStop.Refused;
                case "schema_enforcement_failed": return LlmStop.SchemaNotMet;
            }
        }
        return response.FinishReason == ChatFinishReason.Length ? LlmStop.OutputLimit
            : response.FinishReason == ChatFinishReason.ContentFilter ? LlmStop.Refused
            : LlmStop.Completed;
    }

    /// <summary>The response when it can be used, or when the caller takes any (<see cref="LlmRequest.AcceptIncomplete"/>).</summary>
    /// <exception cref="LlmIncompleteException">The answer breaks off or is a refusal.</exception>
    public static LlmResponse Usable(this LlmResponse response, LlmRequest request)
        => response.Stop == LlmStop.Completed || request.AcceptIncomplete ? response : throw new LlmIncompleteException(response, request.MaxTokens);
}
