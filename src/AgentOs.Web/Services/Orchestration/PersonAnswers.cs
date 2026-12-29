// A maintainer's reply to the Autopilot Orchestrator's question, read back from the ticket's comments. TicketDiscussion says
// which comments are AgentOS.NET's own (their signature) and whose word counts: only a maintainer decides, so what anybody
// else writes under the question is no answer. Once AgentOS acts on a reply it posts a signed acknowledgement — so the same
// reply never buys a second retry, and a failed attempt leads to a new question rather than a loop.

using System;
using System.Collections.Generic;
using System.Linq;
using AgentOs.Domain.Workspaces;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>Reads a maintainer's answer to the Orchestrator's question from a ticket's comments.</summary>
public static class PersonAnswers
{
    private const int MaxAnswerChars = 2_000;

    /// <summary>The maintainers' reply to the latest question, or null when there is none (yet).</summary>
    /// <param name="comments">The ticket's comments.</param>
    /// <param name="actedOnToo">Count a reply AgentOS.NET acknowledged as well: for a task that still waits with its question,
    /// because the run that reply started never took place (a plan limit, a computer that went away, a restart).</param>
    public static string? Latest(IReadOnlyList<TicketDiscussionComment> comments, bool actedOnToo = false)
    {
        ArgumentNullException.ThrowIfNull(comments);
        var ordered = comments.OrderBy(c => c.CreatedAt).ToList();
        var question = ordered.FindLastIndex(c => TicketDiscussion.IsAgentOsQuestion(c.Body));
        if (question < 0 || (!actedOnToo && IsActedOn(ordered, question))) { return null; }
        var replies = ordered.Skip(question + 1).Where(c => c.Role == TicketCommentRole.Maintainer).Select(c => c.Body.Trim()).ToList();
        if (replies.Count == 0) { return null; }
        var text = string.Join("\n\n", TicketAnswers.NewestWithin(replies, MaxAnswerChars));
        return text.Length <= MaxAnswerChars ? text : text[..MaxAnswerChars];
    }

    /// <summary>True when AgentOS.NET wrote on the ticket after its latest question: the reply to it was used.</summary>
    public static bool IsActedOn(IReadOnlyList<TicketDiscussionComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        var ordered = comments.OrderBy(c => c.CreatedAt).ToList();
        return IsActedOn(ordered, ordered.FindLastIndex(c => TicketDiscussion.IsAgentOsQuestion(c.Body)));
    }

    private static bool IsActedOn(List<TicketDiscussionComment> ordered, int question) =>
        question >= 0 && ordered.FindLastIndex(c => TicketDiscussion.IsAgentOsComment(c.Body)) > question;

    /// <summary>The signed acknowledgement posted when AgentOS acts on a reply.</summary>
    public static string Acknowledgement(string action) =>
        $"Thanks — {action}\n\n<sub>Posted by the AgentOS.NET Orchestrator agent after your answer.</sub>\n";

    // A branch an AgentOS attempt pushed for a ticket: issue-N-ai-fix, or issue-N-ai-fix-K for a later attempt.
    private static readonly System.Text.RegularExpressions.Regex AttemptBranch =
        new(@"^issue-(\d{1,7})-ai-fix(?:-\d{1,3})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The ticket number an AgentOS attempt branch belongs to, or null for any other branch.</summary>
    public static int? TicketOfAttemptBranch(string branch) =>
        AttemptBranch.Match(branch ?? "") is { Success: true } m && int.TryParse(m.Groups[1].ValueSpan, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
}
