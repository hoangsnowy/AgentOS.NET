// The route a decision node takes from what the model said. A complete reply names it; a reply that was cut off only when it names a
// single one; a refusal never, although "I can't approve this" holds the word "approve".

using System;
using System.Collections.Generic;
using AgentOs.Domain.Llm;
using AgentOs.Modules.Pipeline.GraphExecution;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.GraphExecution;

public sealed class DecisionRouteTests
{
    private static readonly List<string> Routes = ["reject", "approve"];

    [Theory]
    [InlineData("approve", LlmStop.Completed, "approve")]
    [InlineData("I would approve it.", LlmStop.Completed, "approve")]
    [InlineData("approve, because the change is small and", LlmStop.OutputLimit, "approve")]
    [InlineData("The options are reject and approve. The change is fine, so", LlmStop.OutputLimit, null)]
    [InlineData("I can't approve this request.", LlmStop.Refused, null)]
    [InlineData("approve", LlmStop.SchemaNotMet, null)]
    [InlineData("", LlmStop.OutputLimit, null)]
    public void RouteFrom_TakesOnlyWhatWasSaid(string content, LlmStop stop, string? route)
        => GraphExecutor.RouteFrom(new LlmResponse(content, 1, 1, 0m, TimeSpan.Zero, "m", "Claude") { Stop = stop }, Routes).ShouldBe(route);
}
