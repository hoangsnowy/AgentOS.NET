// The question a task waits with. While a task is Blocked on something the Orchestrator agent asked, its stored error text is
// that question, followed by what was found. So the Board shows the question itself, a restart doesn't ask again, and the run
// that follows the answer still gets the findings. Every run replaces the text: a task that has it was asked, and no run has
// finished since.

using System;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>Writes and reads the question a blocked task waits with, in its stored error text.</summary>
public static class OpenQuestion
{
    private const string Prefix = "Autopilot asks you: ";
    private const string FoundPrefix = "What was found: ";
    private const string Separator = "\n\n" + FoundPrefix;

    /// <summary>The most a task's stored error holds.</summary>
    internal const int MaxChars = 2_000;

    /// <summary>The text of a task that waits for an answer to <paramref name="question"/>, about <paramref name="found"/>.</summary>
    public static string Text(string question, string? found)
    {
        ArgumentNullException.ThrowIfNull(question);
        var text = Prefix + string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrWhiteSpace(found)) { text += Separator + found.Trim(); }
        return text.Length <= MaxChars ? text : text[..MaxChars];
    }

    /// <summary>The question in <paramref name="text"/>, or null when the task doesn't wait with one.</summary>
    public static string? In(string? text) =>
        text is not null && text.StartsWith(Prefix, StringComparison.Ordinal) ? text[Prefix.Length..].Split('\n', 2)[0].Trim() : null;

    /// <summary>What the Coding agent is told: <paramref name="request"/>, and when the task waited with a question
    /// (<paramref name="text"/>) that question and what was found — the answer alone may be just "yes".</summary>
    public static string WithContext(string request, string? text)
    {
        if (In(text) is not { } question) { return request; }
        var at = text!.IndexOf(Separator, StringComparison.Ordinal);
        return $"{request}\n\nThe task waited with this question: {question}" + (at < 0 ? "" : text[at..]);
    }
}
