// The question a task waits with. While a task is Blocked on something the Orchestrator agent asked, its stored error text is
// that question, the answer somebody gave on the Board, and what was found. So the Board shows the question itself, a restart
// doesn't ask again, and the run that follows the answer still gets the findings. Every run that ends replaces the text: a
// blocked task that has it was asked, and no run has ended since — also when the answer's run was cut short (a plan limit, a
// computer that went away, a restart), which is why the answer is kept here and not only handed to the run.

using System;
using System.Collections.Generic;
using System.Linq;
using AgentOs.Modules.Sessions.Persistence.Entities;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>The question a blocked task waits with, as its stored error text holds it.</summary>
/// <param name="Question">What the Orchestrator agent asks, on one line.</param>
/// <param name="Answer">What a person answered on Board › Tasks, until a run has used it.</param>
/// <param name="Found">What the question is about: the findings, the failed checks.</param>
public sealed record OpenQuestion(string Question, string? Answer, string? Found)
{
    private const string AskedPrefix = "Autopilot asks you: ";
    private const string AnswerPrefix = "\n\nYour answer: ";
    private const string FoundPrefix = "\n\nWhat was found: ";

    /// <summary>The text a task stores.</summary>
    public string Text => AskedPrefix + OneLine(Question)
        // Without blank lines, so the findings after it are found again.
        + (string.IsNullOrWhiteSpace(Answer) ? "" : AnswerPrefix + string.Join('\n', Answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        + (string.IsNullOrWhiteSpace(Found) ? "" : FoundPrefix + Found.Trim());

    /// <summary>The question in <paramref name="text"/>, or null when it holds none.</summary>
    public static OpenQuestion? In(string? text)
    {
        if (text is null || !text.StartsWith(AskedPrefix, StringComparison.Ordinal)) { return null; }
        var (question, rest) = Cut(text[AskedPrefix.Length..], "\n");
        string? answer = null;
        if (rest.StartsWith(AnswerPrefix, StringComparison.Ordinal)) { (answer, rest) = Cut(rest[AnswerPrefix.Length..], FoundPrefix); }
        return new OpenQuestion(question.Trim(), answer, rest.StartsWith(FoundPrefix, StringComparison.Ordinal) ? rest[FoundPrefix.Length..] : null);
    }

    /// <summary>The question a task waits with, from its changes.</summary>
    public static OpenQuestion? Of(IEnumerable<SessionRepoEntity> changes) => changes.Select(c => In(c.Error)).FirstOrDefault(q => q is not null);

    /// <summary>What the Coding agent is told: <paramref name="request"/>, and when the task waited with a question
    /// (<paramref name="texts"/>, one of each change), that question and what was found — an answer alone may be just "yes".</summary>
    public static string WithContext(string request, IEnumerable<string?> texts)
    {
        var open = texts.Select(In).OfType<OpenQuestion>().ToList();
        if (open.Count == 0) { return request; }
        var found = open.Select(q => q.Found).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal);
        return $"{request}\n\nThe task waited with this question: {open[0].Question}" + string.Concat(found.Select(f => FoundPrefix + f));
    }

    /// <summary><paramref name="text"/> without its line breaks and repeated blanks.</summary>
    internal static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // The text before the first `mark`, and what follows, from the mark on.
    private static (string Before, string From) Cut(string text, string mark)
    {
        var at = text.IndexOf(mark, StringComparison.Ordinal);
        return at < 0 ? (text, "") : (text[..at], text[at..]);
    }
}
