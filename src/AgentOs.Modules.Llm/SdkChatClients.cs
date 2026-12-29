// Factories that produce a Microsoft.Extensions.AI IChatClient from the official SDK clients —
// Azure OpenAI via Azure.AI.OpenAI, Claude via Anthropic — plus a cross-SDK rate-limit predicate.
// Consumed by PooledChatLlmClient (one IChatClient per API key).

using System;
using System.ClientModel;
using System.Net;
using System.Net.Http;
using AgentOs.SharedKernel.Telemetry;
using AgentOs.Domain.Llm;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Azure.AI.OpenAI;
using Microsoft.Extensions.AI;

namespace AgentOs.Modules.Llm;

internal static class SdkChatClients
{
    /// <summary>The longest one model turn may take on a pooled provider: what an agent's answer on a paired computer gets by default.
    /// Without it, Anthropic's SDK gives a turn 30 s per 1,000 output tokens, too little for a model that thinks.</summary>
    public static readonly TimeSpan AnswerDeadline = LlmRequest.AgentAnswerTimeout;

    /// <summary>Claude via Anthropic's own SDK and its <see cref="IChatClient"/> adapter. The SDK's retries are off: the pool tries
    /// the next key instead of this one again. Wrapped so the owning <see cref="AnthropicClient"/> is disposed with the chat
    /// client (the pool owns the result for the process lifetime and disposes it on shutdown).</summary>
    /// <remarks>Every option that the SDK would otherwise read from the machine (environment variables, a signed-in profile) is
    /// given here, and <see cref="ClaudeKeyHandler"/> takes out what no option turns off: a tenant's key and prompts go to
    /// Anthropic's own address, with that key and no other.</remarks>
    /// <param name="apiKey">The tenant's (or the platform's) key.</param>
    /// <param name="http">The transport; null = the SDK's own.</param>
    public static IChatClient CreateClaude(string apiKey, HttpClient? http = null)
    {
        var options = new ClientOptions
        {
            ApiKey = apiKey,
            AuthToken = null,
            Credentials = null,
            BaseUrl = EnvironmentUrl.Production,
            ExtraHeaders = null,
            Handlers = [new ClaudeKeyHandler(apiKey)],
            MaxRetries = 0,
            Timeout = AnswerDeadline + TimeSpan.FromMinutes(1),   // TurnDeadlineChatClient speaks first, in words
        };
        if (http is not null) { options.HttpClient = http; }
        var client = new AnthropicClient(options);
        return new OwningChatClient(client.AsIChatClient(), client);
    }

    /// <summary>Azure OpenAI via the official SDK, surfaced as <see cref="IChatClient"/>.</summary>
    public static IChatClient CreateAzure(string apiKey, string endpoint, string deployment)
        => CreateAzure(apiKey, new AzureEndpoints.Resolved(endpoint, Untrusted: false), deployment);

    /// <summary>Azure OpenAI for a resolved endpoint: one that came from Settings goes through the SSRF-hardened transport
    /// (GAP-01); the operator's bootstrap endpoint uses the default one (Private Link resolves to private addresses).</summary>
    public static IChatClient CreateAzure(string apiKey, AzureEndpoints.Resolved endpoint, string deployment)
        => AzureEndpoints.CreateClient(endpoint, apiKey)
            .GetChatClient(deployment)
            .AsIChatClient();

    /// <summary>Any OpenAI-compatible <c>/v1/chat/completions</c> server — vLLM, Ollama, LM Studio, llama.cpp,
    /// Azure AI Foundry, a corporate gateway — via the official OpenAI SDK with a custom endpoint (E0.8).
    /// Many self-hosted servers take no key; the SDK still needs a credential, so a blank key becomes a dummy.</summary>
    public static IChatClient CreateOpenAiCompatible(string? apiKey, string endpoint, string model)
        => new OpenAI.OpenAIClient(
                new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) || apiKey == OpenAiCompatibleNoKey ? "not-needed" : apiKey),
                new OpenAI.OpenAIClientOptions { Endpoint = new Uri(endpoint) })
            .GetChatClient(model)
            .AsIChatClient();

    /// <summary>Pool placeholder for a keyless OpenAI-compatible server (the pool needs one entry to route).</summary>
    public const string OpenAiCompatibleNoKey = "(no key)";

    /// <summary>True when an exception represents an HTTP 429 / rate-limit / overloaded across the
    /// Azure (ClientResultException) and Anthropic (AnthropicApiException) SDK shapes.</summary>
    public static bool IsRateLimited(Exception? ex) => IsRateLimitShaped(ex);

    /// <summary>The <c>error.type</c> metric value for an SDK failure: <see cref="LlmTelemetry.ErrorTypes.RateLimited"/> for a
    /// 429-shaped error, else the <see cref="Classify"/> kind.</summary>
    public static string ErrorTypeOf(Exception? ex) => IsRateLimited(ex) ? LlmTelemetry.ErrorTypes.RateLimited : ErrorTypeOf(Classify(ex));

    /// <summary>The <c>error.type</c> metric value for a classified failure (see <see cref="LlmTelemetry.ErrorTypes"/>).</summary>
    public static string ErrorTypeOf(LlmErrorKind kind) => kind switch
    {
        LlmErrorKind.Transient => LlmTelemetry.ErrorTypes.Transient,
        LlmErrorKind.Auth => LlmTelemetry.ErrorTypes.Auth,
        LlmErrorKind.BadRequest => LlmTelemetry.ErrorTypes.BadRequest,
        _ => LlmTelemetry.ErrorTypes.Other,
    };

    /// <summary>Classifies an SDK exception so the pooled client can decide whether to fail over to the next
    /// key. <see cref="LlmErrorKind.Transient"/> (429 / 5xx / timeout) and <see cref="LlmErrorKind.Auth"/>
    /// (401/403 — a different key may be valid) warrant a key retry; <see cref="LlmErrorKind.BadRequest"/>
    /// (a malformed request — retrying the same payload just fails again) and
    /// <see cref="LlmErrorKind.Other"/> are non-retryable. Inspects the whole inner-exception chain because
    /// each SDK wraps the HTTP failure differently (ClientResultException / AnthropicApiException / HttpRequestException / message).</summary>
    public static LlmErrorKind Classify(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case ClientResultException cre:
                    if (FromStatus(cre.Status) is { } k1) { return k1; }
                    break;
                case AnthropicApiException api:
                    if (FromStatus((int)api.StatusCode) is { } k3) { return k3; }
                    break;
                // No answer at all: the connection could not be made, or broke.
                case AnthropicIOException:
                    return LlmErrorKind.Transient;
                case HttpRequestException hre when hre.StatusCode is { } sc:
                    if (FromStatus((int)sc) is { } k2) { return k2; }
                    break;
                // A non-cancellation timeout surfaces as OperationCanceledException/TimeoutException; a transport
                // failure as a SocketException, or as an IOException when it hits the answer half-way. All are
                // transient — another key/attempt may succeed. (Caller cancellation is handled separately, before
                // classification.)
                case OperationCanceledException:
                case TimeoutException:
                case System.IO.IOException:
                case System.Net.Sockets.SocketException:
                    return LlmErrorKind.Transient;
            }

            var msg = e.Message;
            if (string.IsNullOrEmpty(msg))
            {
                continue;
            }
            if (msg.Contains("429", StringComparison.Ordinal)
                || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
            {
                return LlmErrorKind.Transient;
            }
            if (msg.Contains("401", StringComparison.Ordinal)
                || msg.Contains("403", StringComparison.Ordinal)
                || msg.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("invalid x-api-key", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("authentication", StringComparison.OrdinalIgnoreCase))
            {
                return LlmErrorKind.Auth;
            }
            if (msg.Contains("service unavailable", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("server error", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return LlmErrorKind.Transient;
            }
        }
        return LlmErrorKind.Other;
    }

    /// <summary>The HTTP status an SDK error carries, anywhere in its chain; null when the provider never answered.</summary>
    public static int? StatusOf(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case ClientResultException { Status: > 0 } cre: return cre.Status;
                case AnthropicApiException api: return (int)api.StatusCode;
                case HttpRequestException { StatusCode: { } status }: return (int)status;
            }
        }
        return null;
    }

    // HTTP status → error kind. Returns null when the status carries no failover signal (let the chain /
    // message heuristics decide).
    private static LlmErrorKind? FromStatus(int status) => status switch
    {
        408 or 429 => LlmErrorKind.Transient,
        402 => LlmErrorKind.Auth,   // no credit left on this key's account; another key may have some
        >= 500 and <= 599 => LlmErrorKind.Transient,
        401 or 403 => LlmErrorKind.Auth,
        >= 400 and <= 499 => LlmErrorKind.BadRequest,
        _ => null,
    };

    // Narrow check kept only so the legacy IsRateLimited helper stays 429-specific (not any transient).
    private static bool IsRateLimitShaped(Exception? ex)
    {
        // The status decides when there is one: the message can carry the provider's whole answer, in which a "429" can be anything.
        if (StatusOf(ex) is { } status) { return status is 429 or 529; }
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message;
            if (!string.IsNullOrEmpty(msg)
                && (msg.Contains("429", StringComparison.Ordinal)
                    || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>How an LLM SDK error should be treated by the pooled client's key-failover loop.</summary>
public enum LlmErrorKind
{
    /// <summary>429 / 5xx / timeout / transport — retry on the next key.</summary>
    Transient,

    /// <summary>401/402/403 — this key is bad or has no credit; a different key in the pool may work, so retry.</summary>
    Auth,

    /// <summary>400/404/413/422 and the other 4xx — the request itself is wrong; retrying the same payload won't help.</summary>
    BadRequest,

    /// <summary>Unclassified — treated as non-retryable.</summary>
    Other,
}
