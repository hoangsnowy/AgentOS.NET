// The question a blocked task waits with, in its stored error text: written once, read by the Board, by later passes and by the
// run that follows the answer.

using System;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Orchestration;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class OpenQuestionTests
{
    [Fact]
    public void Text_HoldsTheQuestionOnOneLine_AndWhatWasFound()
    {
        var text = OpenQuestion.Text("Which currency?\n\nEUR  or USD?", "- criterion 2: no currency\n- criterion 3: no format");

        OpenQuestion.In(text).ShouldBe("Which currency? EUR or USD?");
        text.ShouldEndWith("What was found: - criterion 2: no currency\n- criterion 3: no format");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Checks still fail after 3 automatic fixes — needs a person.")]
    [InlineData("The build says: Autopilot asks you: anything?")]   // only at the start: a finding may quote it
    public void In_NoQuestion_IsNull(string? text) => OpenQuestion.In(text).ShouldBeNull();

    [Fact]
    public void Text_NeverLongerThanATaskCanStore()
    {
        var text = OpenQuestion.Text("Why?", new string('x', 5_000));

        text.Length.ShouldBe(OpenQuestion.MaxChars);
        OpenQuestion.In(text).ShouldBe("Why?");
        OpenQuestion.In(OpenQuestion.Text("Why?", null)).ShouldBe("Why?");
    }

    // "Yes." tells the Coding agent nothing without the question.
    [Fact]
    public void WithContext_AddsTheQuestionAndTheFindings_OnlyWhenThereWasOne()
    {
        OpenQuestion.WithContext("Yes.", OpenQuestion.Text("EUR?", "- no currency"))
            .ShouldBe("Yes.\n\nThe task waited with this question: EUR?\n\nWhat was found: - no currency");
        OpenQuestion.WithContext("Yes.", "- no currency").ShouldBe("Yes.");
        OpenQuestion.WithContext("Yes.", null).ShouldBe("Yes.");
    }

    // What was found may contain any other rule's words, even a plan limit's.
    [Fact]
    public void Explain_AQuestion_WinsOverWhatTheFindingsSay()
    {
        var why = TaskFailure.Explain(OpenQuestion.Text("EUR?", "tests failed: You've hit your session limit · resets 11:50pm (Asia/Ho_Chi_Minh)")).ShouldNotBeNull();

        (why.Kind, why.Question, why.ActionLabel).ShouldBe(("needs-answer", "EUR?", "Answer"));
        TaskFailure.Explain("tests failed").ShouldNotBeNull().Question.ShouldBeNull();
    }
}
