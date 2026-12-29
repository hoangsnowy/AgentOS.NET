namespace AgentOs.Domain.Llm;

/// <summary>Why a model stopped writing.</summary>
public enum LlmStop
{
    /// <summary>It had said what it had to say.</summary>
    Completed = 0,

    /// <summary>It ran into the limit of output tokens (thinking counts toward it): the answer breaks off.</summary>
    OutputLimit = 1,

    /// <summary>Request and answer together no longer fit into the model's context: the answer breaks off.</summary>
    ContextLimit = 2,

    /// <summary>The model, or the provider's safety filter, declined to answer.</summary>
    Refused = 3,

    /// <summary>The model could not produce an answer in the required form; the provider says to discard it.</summary>
    SchemaNotMet = 4,
}

/// <summary>The model answered, but the answer must not be used: it breaks off, or it is a refusal. Thrown instead of returning
/// half an answer that a caller would try to read as a result. The call was paid for, so <see cref="Response"/> carries what it
/// used; whoever accounts for calls records it.</summary>
public sealed class LlmIncompleteException : LlmException
{
    /// <summary>What came back, with its tokens and cost. Its content is not a result.</summary>
    public LlmResponse Response { get; }

    /// <summary>Create for <paramref name="response"/> to a request that allowed <paramref name="maxTokens"/> output tokens.</summary>
    public LlmIncompleteException(LlmResponse response, int maxTokens)
        : base(Explain(response, maxTokens), response?.Provider ?? string.Empty)
    {
        System.ArgumentNullException.ThrowIfNull(response);
        Response = response;
    }

    // Read by the person who runs the agents, so it says what to do.
    private static string Explain(LlmResponse? r, int maxTokens)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        return r?.Stop switch
        {
            LlmStop.OutputLimit => $"{r.Model} reached the limit of {maxTokens.ToString("N0", culture)} output tokens before its answer was finished"
                + (r.ReasoningTokens > 0 ? $" ({r.ReasoningTokens.ToString("N0", culture)} of them went into thinking)" : string.Empty)
                + ". Raise \"Max output\" for this agent in Settings › Agent profiles (Show advanced).",
            LlmStop.ContextLimit => $"The request and its answer don't fit into {r.Model}'s context, so the answer broke off. Give this agent a "
                + "smaller piece of work, or a model with a larger context in Settings › Agent profiles.",
            LlmStop.Refused => $"{r.Model} declined to answer this request. Reword the ticket or story, or choose another model for this agent in "
                + "Settings › Agent profiles.",
            LlmStop.SchemaNotMet => $"{r.Model} could not give its answer in the form that was asked for. Trying again often works.",
            _ => "The model's answer can't be used.",
        };
    }
}
