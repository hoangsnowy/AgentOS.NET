// A failed Board task, explained for someone who isn't a developer (docs/plans/non-tech-ux.md #1).
//
// Raw agent/transport errors ("No paired runner connected for member '…' in tenant '…'", "exit -1:", an agent's
// three-paragraph apology) were shown verbatim in 11px red text. Classify the stored error into a handful of kinds
// a person can act on, each with one sentence and ONE primary action; the raw text stays one click away.
// Pure + ordered (first match wins) so the mapping is unit-tested; a new failure text is a new row here.

using System;

namespace AgentOs.Web.Services;

/// <summary>What the member can do about a failure — the one primary button on the card.</summary>
public enum TaskFailureAction
{
    /// <summary>Run the task again (most failures are worth one more try).</summary>
    TryAgain,
    /// <summary>Settings › AI › Model keys.</summary>
    ConnectAiAccount,
    /// <summary>Board › Computers.</summary>
    ConnectComputer,
    /// <summary>Board › Projects (reconnect GitHub).</summary>
    ReconnectGitHub,
    /// <summary>Insights › budget.</summary>
    RaiseSpendingLimit,
    /// <summary>Board › Tasks › the task's "Ask for changes" panel: Autopilot used up its automatic fixes and waits for
    /// a person's decision (which can also be a maintainer's answer on the ticket).</summary>
    AskForChanges,
}

/// <summary>The explained failure: a short headline, one sentence of what to do, and the action button.</summary>
public sealed record TaskFailureInfo(string Kind, string Headline, string Advice, TaskFailureAction Action, string ActionLabel)
{
    /// <summary>What the Orchestrator agent asks, when the task waits for the answer.</summary>
    public string? Question { get; init; }
}

/// <summary>Maps a stored task/repo error to <see cref="TaskFailureInfo"/>.</summary>
public static class TaskFailure
{
    private const string NeedsDecision = "The AI needs your decision";

    private const string DecisionHow =
        "Read the latest review on the pull request, then tell the AI what to do here — or answer on the ticket and Autopilot picks it up.";

    private const string TellTheAi = "Tell the AI what to do";

    private static readonly string[] StoppedTexts = ["Stopped — you pressed Stop", "Stopped by you"];

    private static readonly (string Kind, string[] Needles, string Headline, string Advice, TaskFailureAction Action, string Label)[] Rules =
    [
        ("stopped", StoppedTexts,
            "You stopped this task", "Nothing more will happen. Try again whenever you're ready.", TaskFailureAction.TryAgain, "Try again"),
        // Autopilot used up its automatic fixes ("… — needs a person.", AutopilotPlanner + the MAF TicketWorkflow): nothing
        // broke, a decision is missing. Before "tests"/"build", whose needles a reason could share.
        ("needs-decision-conflicts", ["conflicts with its base after"],
            NeedsDecision, "The change clashes with newer work, and the AI couldn't settle it by itself. " + DecisionHow,
            TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision-checks", ["Checks still fail after", "Checks failed after"],
            NeedsDecision, "The automated checks kept failing after the AI's fixes. " + DecisionHow, TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision-review", ["Code review still asks for changes after", "Code review asked for changes after"],
            NeedsDecision, "The code review kept asking for changes after the AI's fixes. " + DecisionHow, TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision-acceptance", ["Acceptance testing still fails after", "Acceptance testing failed after"],
            NeedsDecision, "The acceptance test kept failing after the AI's fixes. " + DecisionHow, TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision-design", ["Design review still asks for changes after", "Design review asked for changes after"],
            NeedsDecision, "The design check kept asking for changes after the AI's fixes. " + DecisionHow, TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision-design-eye", ["The design needs a person's eye"],
            NeedsDecision, "The design check wants a person to look at the screens. Approve the design in Design, or tell the AI what to change here — or answer on the ticket and Autopilot picks it up.",
            TaskFailureAction.AskForChanges, TellTheAi),
        ("needs-decision", ["needs a person"],
            NeedsDecision, "The AI stopped after its automatic fixes. " + DecisionHow, TaskFailureAction.AskForChanges, TellTheAi),
        ("no-ai-account", ["API key configured", "Model keys", "LLM client init failed", "No API key"],
            "No AI account is connected", "Connect an AI account (Anthropic, OpenAI…) in Settings, then try again.",
            TaskFailureAction.ConnectAiAccount, "Connect an AI account"),
        ("computer-offline", ["No paired runner connected", "No remote dev runner connected", "runner is offline"],
            "Your computer isn't connected", "Open the AgentOS.NET helper on your computer (or connect one), then try again.",
            TaskFailureAction.ConnectComputer, "Connect a computer"),
        ("github-access", ["rejected the PAT", "Bad credentials", "board credentials", "Reconnect the board"],
            "GitHub access has expired", "Reconnect the project to GitHub, then try again.", TaskFailureAction.ReconnectGitHub, "Reconnect GitHub"),
        ("spending-limit", ["budget exceeded", "monthly LLM budget"],
            "The monthly spending limit is reached", "Raise the limit, or wait for next month.", TaskFailureAction.RaiseSpendingLimit, "Change the limit"),
        ("needs-permission", ["needs approval", "needed approval", "was not approved", "requires approval", "Refused by the runner", "Denied by approval gate"],
            "The AI needed a permission it doesn't have", "Your computer's helper blocked a step. Update the helper, then try again.",
            TaskFailureAction.TryAgain, "Try again"),
        ("not-pushed", ["The work was done but not pushed"],
            "The work was done but never sent", "The AI finished the change on your computer but didn't push it. Try again — the next run is told to push.",
            TaskFailureAction.TryAgain, "Try again"),
        ("timeout", ["timed out", "did not respond within"],
            "It took too long", "The AI ran out of time. Big tasks can — try again, or split the ticket.", TaskFailureAction.TryAgain, "Try again"),
        ("build", ["build failed", "Build FAILED", "error CS", "error TS", "npm ERR"],
            "The code didn't build", "The AI can read the errors and try again.", TaskFailureAction.TryAgain, "Fix it for me"),
        ("tests", ["tests failed", "test failed", "Test run failed"],
            "Some tests failed", "The AI can look at the failing tests and try again.", TaskFailureAction.TryAgain, "Fix it for me"),
        ("not-greenfield", ["Greenfield", "greenfield"],
            "Thorough mode only builds new features", "Use Fast mode for changes to existing code (Advanced › How thorough).",
            TaskFailureAction.TryAgain, "Try again"),
    ];

    private static readonly TaskFailureInfo PlanLimit = new("plan-limit", "Your computer's AI plan hit its limit",
        "Your Claude or Codex plan is used up for now. Nothing is lost — Autopilot picks this up again after the reset, or try again then.",
        TaskFailureAction.TryAgain, "Try again");

    private static readonly TaskFailureInfo Unknown = new("unknown", "The AI couldn't finish this task",
        "See the details below. Trying again often works.", TaskFailureAction.TryAgain, "Try again");

    // How a run that found no computer ends (RemoteAgentLlmClient, IRemoteAgentBroker), as the Coding agent reports it.
    private static readonly string[] OfflineErrors = ["No remote dev runner connected", "No paired runner connected"];
    private const string CallFailed = "LLM call failed: ";

    /// <summary>The run never happened, because no computer was connected. Only the transport's own error counts, at the start of
    /// the text: a run that did happen may quote these words (a log, this very code).</summary>
    public static bool IsOfflineComputer(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) { return false; }
        var text = error.StartsWith(CallFailed, StringComparison.Ordinal) ? error[CallFailed.Length..] : error;
        return OfflineErrors.Any(e => text.StartsWith(e, StringComparison.Ordinal));
    }

    /// <summary>A person pressed Stop: the task is theirs until they try it again.</summary>
    public static bool IsStopped(string? error) => error is not null && Array.Exists(StoppedTexts, t => error.StartsWith(t, StringComparison.Ordinal));

    /// <summary>The run never happened and nothing failed: the AI plan said "not now", or no computer was there.</summary>
    public static bool NeverRan(string? error) => AgentOs.Modules.RemoteAgent.PlanLimitDetector.IsPlanLimit(error) || IsOfflineComputer(error);

    private static readonly TaskFailureInfo Findings = new("findings", "The change needs more work",
        "The review or the test found something. Autopilot sends it back to the AI; you can also say yourself what to do.", TaskFailureAction.AskForChanges, TellTheAi);

    /// <summary>What the Board says about a task: <paramref name="hasFindings"/> when its change was reviewed or tested and something was
    /// found — nothing failed then, whatever words the findings (its <paramref name="error"/>) use.</summary>
    public static TaskFailureInfo? Explain(string? error, bool hasFindings) =>
        hasFindings && !string.IsNullOrWhiteSpace(error) ? Findings : Explain(error);

    /// <summary>Explain <paramref name="error"/>; null/blank → null (nothing failed).</summary>
    public static TaskFailureInfo? Explain(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) { return null; }
        // Before every other rule: the text after it is what was found, whatever that says.
        if (Orchestration.OpenQuestion.In(error) is { } question)
        {
            return (question.Answer is null
                ? new TaskFailureInfo("needs-answer", "The AI has a question for you",
                    "Answer here or on the ticket, and Autopilot goes on with it.", TaskFailureAction.AskForChanges, "Answer")
                : new TaskFailureInfo("needs-answer", "Your answer is waiting",
                    "The run it was for was cut short. Autopilot goes on with your answer by itself.", TaskFailureAction.AskForChanges, "Change your answer"))
                with { Question = question.Question };
        }
        // The member's Claude/Codex plan said "not now" — nothing failed (the same detector Autopilot waits on).
        if (AgentOs.Modules.RemoteAgent.PlanLimitDetector.IsPlanLimit(error)) { return PlanLimit; }
        foreach (var r in Rules)
        {
            foreach (var needle in r.Needles)
            {
                if (error.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return new TaskFailureInfo(r.Kind, r.Headline, r.Advice, r.Action, r.Label);
                }
            }
        }
        return Unknown;
    }
}
