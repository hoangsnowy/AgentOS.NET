// Which AI model gets tickets through, and at what effort. A task's result (merged, how often it was sent back) lives in the
// Sessions module and the calls its Coding agent made in the Pipeline module; this joins them. Pure, so it is tested without
// either.
//
// A task counts for ONE model: the one that wrote most of its code. A fix round on another model, or a helper, doesn't split
// a merge in two. A task whose model was never recorded counts for none, and the page says how many those are.

using System;
using System.Collections.Generic;
using System.Linq;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence;

namespace AgentOs.Web.Services;

/// <summary>The tasks one model wrote the code of. The averages are per merged task, over all its coding runs.</summary>
/// <param name="Model">The model id.</param>
/// <param name="Merged">Tasks merged.</param>
/// <param name="FirstTry">Of those, merged without a change sent back.</param>
/// <param name="FixRounds">Mean fix rounds.</param>
/// <param name="Stuck">Tasks that couldn't finish (not in the averages).</param>
/// <param name="OutputTokens">Mean tokens written.</param>
/// <param name="Minutes">Mean time the Coding agent worked.</param>
internal sealed record ModelDelivery(string Model, int Merged, int FirstTry, double FixRounds, int Stuck, double OutputTokens, double Minutes);

/// <summary>Compares the models that wrote the tenant's tasks.</summary>
/// <param name="Models">One row per model, most merged tasks first.</param>
/// <param name="Unrecorded">Tasks left out because no run says which model wrote them.</param>
internal sealed record ModelComparison(IReadOnlyList<ModelDelivery> Models, int Unrecorded)
{
    internal static ModelComparison Empty { get; } = new([], 0);

    internal static ModelComparison From(IReadOnlyList<TaskOutcome> tasks, IReadOnlyList<AgentTaskWork> coding)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(coding);
        var workOf = coding.ToLookup(w => w.SessionId);
        var written = tasks.Select(t => (Task: t, Model: MainModel(workOf[t.SessionId]),
            Output: workOf[t.SessionId].Sum(w => w.OutputTokens), Minutes: workOf[t.SessionId].Sum(w => w.LatencyMs) / 60_000)).ToList();
        var models = written.Where(w => w.Model is not null).GroupBy(w => w.Model!, StringComparer.Ordinal).Select(g =>
        {
            var merged = g.Where(w => w.Task.Merged).ToList();
            double Average(Func<(TaskOutcome Task, string? Model, long Output, double Minutes), double> of) => merged.Count == 0 ? 0 : merged.Average(of);
            return new ModelDelivery(g.Key, merged.Count, merged.Count(w => w.Task.FixRounds == 0), Average(w => w.Task.FixRounds),
                g.Count(w => !w.Task.Merged), Average(w => w.Output), Average(w => w.Minutes));
        });
        return new ModelComparison([.. models.OrderByDescending(m => m.Merged).ThenBy(m => m.Model, StringComparer.Ordinal)],
            written.Count(w => w.Model is null));
    }

    private static string? MainModel(IEnumerable<AgentTaskWork> work) =>
        work.Where(w => !string.IsNullOrWhiteSpace(w.Model) && w.Model != RemoteAgentLlmClient.ComputerDefaultModel)
            .OrderByDescending(w => w.OutputTokens).ThenBy(w => w.Model, StringComparer.Ordinal).FirstOrDefault()?.Model;
}
