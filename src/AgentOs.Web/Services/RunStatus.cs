// How a stored run ended, in one place for Home and Insights. Two writers use two words for success: the Workflow pipeline
// stores its PipelineStatus ("Done"), a Board agent run stores "Completed". Each page counted only "Done", so a tenant
// whose agents work from the Board read "0%" while every run succeeded.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Web.Shell.UI;

namespace AgentOs.Web.Services;

/// <summary>Reads the status of a stored run (<see cref="PipelineRunSummary.Status"/>).</summary>
internal static class RunStatus
{
    /// <summary>The run did what it was asked.</summary>
    internal static bool Succeeded(string status) => status is "Done" or "Completed";

    /// <summary>Share of the runs that succeeded, as shown ("96%"); "—" without runs.</summary>
    internal static string SuccessRate(IReadOnlyList<PipelineRunSummary>? runs) =>
        runs is null || runs.Count == 0
            ? "—"
            : (int)Math.Round(100.0 * runs.Count(r => Succeeded(r.Status)) / runs.Count) + "%";

    /// <summary>The badge colour of a status.</summary>
    internal static Badge.BadgeVariant Variant(string status) => status switch
    {
        _ when Succeeded(status) => Badge.BadgeVariant.Ok,
        "MaxIterationReached" => Badge.BadgeVariant.Warn,
        "Failed" => Badge.BadgeVariant.Err,
        _ => Badge.BadgeVariant.Default,
    };

    /// <summary>The plain words for a status.</summary>
    internal static string Label(string status) => status switch
    {
        _ when Succeeded(status) => "Complete",
        "MaxIterationReached" => "Iteration limit",
        _ => status,
    };
}
