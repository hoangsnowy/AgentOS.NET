// A maintainer's reply to the Autopilot Orchestrator's question, read back from the ticket's comments. TicketDiscussion says
// which comments are AgentOS.NET's own (their signature) and whose word counts: only a maintainer decides, so what anybody
// else writes under the question is no answer. Once AgentOS acts on a reply it posts a signed acknowledgement — so the same
// reply never buys a second retry, and a failed attempt leads to a new question rather than a loop.

using System;
using System.Collections.Generic;
using System.Linq;
using AgentOs.Domain.Workspaces;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>The maintainers' reply to a question, and whether AgentOS.NET has acknowledged it already.</summary>
public sealed record PersonAnswer(string Text, bool Acknowledged);

/// <summary>Reads a maintainer's answer to the Orchestrator's question from a ticket's comments.</summary>
public static class PersonAnswers
{
    private const int MaxAnswerChars = 2_000;

    /// <summary>The reply to the latest question on the ticket that nobody acted on yet, or null. For a task that keeps no question
    /// of its own: one that couldn't finish.</summary>
    public static PersonAnswer? Latest(IReadOnlyList<TicketDiscussionComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        var ordered = comments.OrderBy(c => c.CreatedAt).ToList();
        var own = ordered.FindLastIndex(IsOwn);
        return own >= 0 && TicketDiscussion.IsAgentOsQuestion(ordered[own].Body) ? Reply(ordered.Skip(own + 1), acknowledged: false) : null;
    }

    /// <summary>
    /// The reply to <paramref name="question"/>, which a task has been waiting with since <paramref name="blockedAt"/>: what the
    /// maintainers wrote below the comment that asks it, and anything since the block — the question may have come later, or never
    /// have reached the ticket. A reply AgentOS.NET acknowledged counts as well: the task still waits, so the run it started never
    /// took place.
    /// </summary>
    public static PersonAnswer? To(string question, DateTimeOffset? blockedAt, IReadOnlyList<TicketDiscussionComment> comments)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(comments);
        var ordered = comments.OrderBy(c => c.CreatedAt).ToList();
        var asked = ordered.FindLastIndex(c => IsOwn(c) && TicketDiscussion.IsAgentOsQuestion(c.Body)
            && OpenQuestion.OneLine(c.Body).Contains(question, StringComparison.Ordinal));
        // GitHub keeps whole seconds.
        var since = blockedAt is { } at ? DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds()) : DateTimeOffset.MaxValue;
        return Reply(ordered.Where((c, i) => (asked >= 0 && i > asked) || c.CreatedAt >= since),
            acknowledged: asked >= 0 && ordered.Skip(asked + 1).Any(IsOwn));
    }

    // AgentOS.NET posts with the board's account. The signature alone isn't enough: a stranger who copies a question below the
    // maintainer's answer would hide it.
    private static bool IsOwn(TicketDiscussionComment c) => TicketDiscussion.IsAgentOsComment(c.Body)
        && (TicketDiscussion.IsMaintainerAssociation(c.AuthorAssociation) || TicketDiscussion.IsBot(c));

    private static PersonAnswer? Reply(IEnumerable<TicketDiscussionComment> comments, bool acknowledged)
    {
        var replies = comments.Where(c => c.Role == TicketCommentRole.Maintainer).Select(c => c.Body.Trim()).ToList();
        if (replies.Count == 0) { return null; }
        var text = string.Join("\n\n", TicketAnswers.NewestWithin(replies, MaxAnswerChars));
        return new PersonAnswer(text.Length <= MaxAnswerChars ? text : text[..MaxAnswerChars], acknowledged);
    }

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
