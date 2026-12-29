using System;
using System.Net.Http;

namespace AgentOs.SharedKernel.Http;

/// <summary>What a caller tells the shared HTTP client defaults (ServiceDefaults) about one request.</summary>
public static class OutgoingRequests
{
    private static readonly HttpRequestOptionsKey<bool> SendOnceKey = new("AgentOs.SendOnce");

    /// <summary>Never send this request a second time: it creates something, and an attempt that timed out may have done so
    /// already. The caller finds out what happened. Every other request is retried after a transient failure.</summary>
    public static HttpRequestMessage SendOnce(this HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(SendOnceKey, true);
        return request;
    }

    /// <summary>True for a request marked with <see cref="SendOnce"/>.</summary>
    public static bool IsSendOnce(this HttpRequestMessage? request)
        => request is not null && request.Options.TryGetValue(SendOnceKey, out var once) && once;
}
