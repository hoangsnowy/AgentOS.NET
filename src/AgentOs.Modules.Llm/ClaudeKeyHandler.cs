// What leaves for Anthropic: the SDK's own headers and one key, ours. The SDK adds headers from the machine's environment
// (ANTHROPIC_CUSTOM_HEADERS) that no client option turns off, and those can hold another key or an auth token.

using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOs.Modules.Llm;

internal sealed class ClaudeKeyHandler(string apiKey) : DelegatingHandler
{
    private const string KeyHeader = "x-api-key";

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var name in request.Headers.Select(h => h.Key).Where(n => !IsTheSdks(n)).ToList())
        {
            request.Headers.Remove(name);
        }
        request.Headers.TryAddWithoutValidation(KeyHeader, apiKey);
        return base.SendAsync(request, cancellationToken);
    }

    private static bool IsTheSdks(string name) =>
        name.StartsWith("X-Stainless-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)
        || name.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)
        || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Accept", StringComparison.OrdinalIgnoreCase);
}
