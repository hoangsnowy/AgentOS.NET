// AgentOs.Domain/Llm/LlmException.cs
// Sprint 1 — Custom exception for the LLM Gateway.

namespace AgentOs.Domain.Llm;

/// <summary>
/// Exception thrown when the LLM client hits an unrecoverable error (retries exhausted, malformed response, etc.).
/// Upstream code (agents, orchestrator) catches this specific exception to distinguish it from business errors.
/// </summary>
[System.Serializable]
public class LlmException : System.Exception
{
    /// <summary>Name of the provider that caused the error (<c>"Claude"</c>, <c>"AzureOpenAI"</c>, ...).</summary>
    public string? Provider { get; }

    /// <summary>HTTP status code (if the error originated from the HTTP transport).</summary>
    public int? StatusCode { get; }

    /// <summary>The agent had already used its tools when the call failed. Asking again would do its work a second time (run the
    /// commands, push the commit), so neither another key nor another provider is tried.</summary>
    public bool ToolsRan { get; init; }

    /// <summary>A failure of no known kind, so quite possibly a bug of ours. It has to be seen: another provider's answer, or the
    /// offline demo's, would cover it up.</summary>
    public bool Unexpected { get; init; }

    /// <inheritdoc />
    public LlmException()
    {
    }

    /// <inheritdoc />
    public LlmException(string message) : base(message)
    {
    }

    /// <inheritdoc />
    public LlmException(string message, System.Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>
    /// Initializes with provider information + status code.
    /// </summary>
    public LlmException(string message, string provider, int? statusCode = null, System.Exception? innerException = null)
        : base(message, innerException)
    {
        Provider = provider;
        StatusCode = statusCode;
    }
}
