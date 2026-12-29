// What leaves for Anthropic: the SDK's own headers, one key (ours) and the API version we are written for. The SDK adds headers from
// the machine's environment (ANTHROPIC_CUSTOM_HEADERS) that no client option turns off, and those can hold another key, an auth
// token, a beta feature or another version, which can mean other rules (2026-10-21 refuses a temperature).

using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOs.Modules.Llm;

internal sealed class ClaudeKeyHandler(string apiKey) : DelegatingHandler
{
    /// <summary>The API version of the SDK in use (Anthropic 12). Moving to the next one goes with moving the SDK: see issue 369.</summary>
    internal const string ApiVersion = "2023-06-01";

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var name in request.Headers.Select(h => h.Key).Where(n => !IsTheSdks(n)).ToList())
        {
            request.Headers.Remove(name);
        }
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        return base.SendAsync(request, cancellationToken);
    }

    private static bool IsTheSdks(string name) =>
        name.StartsWith("X-Stainless-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Accept", StringComparison.OrdinalIgnoreCase);
}
