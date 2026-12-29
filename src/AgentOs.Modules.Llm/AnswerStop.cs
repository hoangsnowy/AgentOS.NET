// Why a model stopped, across providers. Microsoft.Extensions.AI knows "length" and "content filter"; Anthropic has reasons of its
// own (refusal, schema_enforcement_failed, model_context_window_exceeded) that its adapter reports as an ordinary stop, so they are
// read from the raw message. In a tool loop the last turn decides: it is the one whose text becomes the answer.

using AgentOs.Domain.Llm;
using Microsoft.Extensions.AI;

namespace AgentOs.Modules.Llm;

internal static class AnswerStop
{
    /// <summary>Why <paramref name="response"/> ended.</summary>
    public static LlmStop Of(ChatResponse response)
    {
        if (response.RawRepresentation is Anthropic.SDK.Messaging.MessageResponse { StopReason: { } reason })
        {
            switch (reason)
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
