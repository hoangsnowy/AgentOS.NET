// The question a blocked task waits with, in its stored error text: read by the Board, by later passes and by the run that
// follows the answer.

using System;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Orchestration;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class OpenQuestionTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "- criterion 2: no currency\n\n- criterion 3: no format")]
    [InlineData("Euros.", null)]
    [InlineData("Euros.\nDollars on the invoice.", "- criterion 2: no currency")]
    public void Text_AndBack(string? answer, string? found)
    {
        var open = new OpenQuestion("Which currency?", answer, found);

        OpenQuestion.In(open.Text).ShouldBe(open);
    }

    // The question takes one line; an answer can't pass for findings.
    [Fact]
    public void Text_QuestionAndAnswerKeepTheirPlaces()
    {
        var open = OpenQuestion.In(new OpenQuestion("Which currency?\n\nEUR  or USD?", "Euros.\r\n\r\nWhat was found: nothing", "- no currency").Text);

        open.ShouldBe(new OpenQuestion("Which currency? EUR or USD?", "Euros.\nWhat was found: nothing", "- no currency"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Checks still fail after 3 automatic fixes — needs a person.")]
    [InlineData("The build says: Autopilot asks you: anything?")]   // only at the start: a finding may quote it
    public void In_NoQuestion_IsNull(string? text) => OpenQuestion.In(text).ShouldBeNull();

    // "Yes." tells the Coding agent nothing without the question; with two repositories, each has findings of its own.
    [Fact]
    public void WithContext_AddsTheQuestionAndEveryFinding_OnlyWhenThereWasAQuestion()
    {
        string?[] texts = [null, new OpenQuestion("EUR?", null, "- api: no currency").Text, new OpenQuestion("EUR?", null, "- web: no format").Text];

        OpenQuestion.WithContext("Yes.", texts)
            .ShouldBe("Yes.\n\nThe task waited with this question: EUR?\n\nWhat was found: - api: no currency\n\nWhat was found: - web: no format");
        OpenQuestion.WithContext("Yes.", ["- no currency", null]).ShouldBe("Yes.");
    }

    // What was found may contain any other rule's words, even a plan limit's.
    [Fact]
    public void Explain_AQuestion_WinsOverWhatTheFindingsSay()
    {
        var why = TaskFailure.Explain(new OpenQuestion("EUR?", null, "tests failed: You've hit your session limit · resets 11:50pm (Asia/Ho_Chi_Minh)").Text).ShouldNotBeNull();

        (why.Kind, why.Question, why.ActionLabel).ShouldBe(("needs-answer", "EUR?", "Answer"));
        TaskFailure.Explain("tests failed").ShouldNotBeNull().Question.ShouldBeNull();
    }
}
