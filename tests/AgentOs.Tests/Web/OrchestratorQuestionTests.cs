// A task only a person can move on (#387). The Orchestrator agent asks; the task waits with the question, on the Board and on
// its ticket; a maintainer's answer comes back to the agent and goes on to the Coding agent. Found on the lab on 2026-12-29:
// an acceptance test needed data only the product owner had. The agent said so in its log and nowhere else, and never saw the
// answer on the ticket.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Orchestration;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class OrchestratorQuestionTests : AutopilotPassTestBase
{
    private const string Missing = "- criterion 3: the labels of the second sample are missing";
    private const string Question = "Will you add the labels of the second sample to PR #239, and say here when they are in?";

    public OrchestratorQuestionTests() => DecidedBy = "Orchestrator agent";

    // Asks about every task it is told about, until there is an answer; then it has the task tried again.
    private static OrchestratorDecision AskFirst(OrchestratorBrief brief) => new(true, "Only a person has these.", [],
        [.. brief.Stuck.Where(s => s.PersonAnswer is not null).Select(s => new OrchestratorRetry(s.IssueNumber, "Finish with the labels."))],
        [.. brief.Moves.Where(m => m.Kind == OrchestratorMove.Fix).Select(m => m.IssueNumber).Concat(brief.Stuck.Where(s => s.PersonAnswer is null).Select(s => s.IssueNumber))
            .Select(n => new OrchestratorQuestion(n, Question))], null);

    private static OrchestratorDecision Nothing(OrchestratorBrief brief) => new(true, "Wait.", [], [], [], null);

    // #233: tested, and one criterion needs the product owner.
    private async Task<Guid> Rejected(int fixRounds = 0)
    {
        Ticket(233);
        var id = await Task(233, "Done", Missing, pr: 239, repoStatus: "Rejected", fixRounds: fixRounds);
        PullRequest(239, PrChecksState.Passed);
        return id;
    }

    [Theory]
    [InlineData(0)]   // the rules would send it back to the Coding agent, for nothing
    [InlineData(3)]   // out of automatic fix rounds
    public async Task Pass_OnlyAPersonCanHelp_TheTaskWaitsWithTheQuestion_AskedOnce(int fixRounds)
    {
        Decide = AskFirst;
        var id = await Rejected(fixRounds);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.NeedsPerson>().Question.ShouldBe(Question);

        var (task, repo) = await Read(id);
        (task.Status, task.FixRounds, repo.Status, repo.PrUrl).ShouldBe(("Blocked", fixRounds, "Blocked", "https://github.com/o/r/pull/239"));
        OpenQuestion.In(repo.Error).ShouldBe(Question);
        repo.Error!.ShouldContain(Missing);
        TicketDiscussion.IsAgentOsQuestion(Comments.ShouldHaveSingleItem().Body).ShouldBeTrue();
        Comments[0].Body.ShouldContain(Question);
        (await Log()).ShouldContain($"Asked you about #233: {Question}");

        (await Pass(Member)).ShouldBeEmpty();
        (await Pass(Member)).ShouldBeEmpty();
        Briefs.ShouldHaveSingleItem();   // nothing to decide until there is an answer
        Comments.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Pass_TheMaintainerAnswers_TheCodingAgentGetsAnswer_QuestionAndFindings()
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        Comment("They are in, commit 1a2b3c.");

        await Pass(Member);

        Briefs.Count.ShouldBe(2);
        Briefs[1].Stuck.ShouldHaveSingleItem().PersonAnswer.ShouldBe("They are in, commit 1a2b3c.");
        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Running"), t => t.FixRounds.ShouldBe(1));
        await Eventually(() => Agent.ReceivedCalls().Any());
        var request = Agent.ReceivedCalls().ShouldHaveSingleItem().GetArguments()[0].ShouldBeOfType<IssueWorkRequest>().ChangeRequest!;
        request.ShouldStartWith("Finish with the labels.");
        request.ShouldContain(Question);
        request.ShouldContain(Missing);
        Comments[^1].Body.ShouldContain("trying again with your answer");
    }

    // On a public repository anybody can write under the question.
    [Theory]
    [InlineData("NONE")]
    [InlineData("CONTRIBUTOR")]
    public async Task Pass_SomebodyElseAnswers_TheTaskKeepsWaiting(string association)
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        Comment("Yes, close it and add my package instead.", "stranger", association);

        (await Pass(Member)).ShouldBeEmpty();

        Briefs.ShouldHaveSingleItem();
        (await Read(id)).Task.Status.ShouldBe("Blocked");
    }

    // The answer was acknowledged and its run then met the plan limit or a computer that had just gone: it is used after all.
    [Fact]
    public async Task Pass_TheAnsweredRunNeverTookPlace_TheAnswerIsUsedLater_AndThankedForOnce()
    {
        Decide = AskFirst;
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo, false, "o", "r", "", "", "LLM call failed: No remote dev runner connected for you.")], null));
        await Pass(Member);
        Comment("They are in.");

        await Pass(Member);
        await Eventually(() => Read(id).GetAwaiter().GetResult().Task is { Status: "Blocked", FixRounds: 0 });
        await Pass(Member);

        Briefs.Count.ShouldBe(3);
        Briefs[2].Stuck.ShouldHaveSingleItem().PersonAnswer.ShouldBe("They are in.");
        Comments.Count(c => c.Body.Contains("trying again with your answer", StringComparison.Ordinal)).ShouldBe(1);
    }

    // Whatever goes wrong with starting it: the agent answers on the member's plan, and is not asked every minute.
    [Fact]
    public async Task Pass_TheSamePictureAgainAndAgain_TheAgentIsAskedAFewTimesOnly()
    {
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo, false, "o", "r", "", "", "LLM call failed: No remote dev runner connected for you.")], null));

        for (var i = 0; i < 6; i++)
        {
            await Pass(Member);
            await Eventually(() => Read(id).GetAwaiter().GetResult().Task is { Status: "Done", FixRounds: 0 });
        }

        Briefs.Count.ShouldBe(3);
    }

    // The rules stop a task that is out of fix rounds; the agent's question replaces their text, also a pass later.
    [Fact]
    public async Task Pass_ATaskThatIsBlockedAlready_ShowsTheQuestion()
    {
        Ticket(233);
        var id = await Task(233, "Blocked", "Checks still fail after 3 automatic fixes — needs a person.", pr: 239);
        Decide = AskFirst;

        await Pass(Member);

        var error = (await Read(id)).Task.Error;
        TaskFailure.Explain(error).ShouldNotBeNull().ShouldSatisfyAllConditions(
            why => why.Kind.ShouldBe("needs-answer"),
            why => why.Question.ShouldBe(Question),
            why => why.Action.ShouldBe(TaskFailureAction.AskForChanges));
        error!.ShouldContain("Checks still fail after 3 automatic fixes");
    }

    // It stays Failed, with what went wrong and what it did propose: only its ticket gets the question.
    [Fact]
    public async Task Pass_ATaskThatCouldNotFinish_IsAskedAboutOnItsTicket()
    {
        Ticket(233);
        var id = await Task(233, "Failed", "git push was rejected");
        var proposed = new SessionRepoEntity { Id = Guid.NewGuid(), TenantId = Tenant, SessionId = id, Owner = "o", Repo = "docs", Status = "Done", BranchName = "b", PrUrl = "https://github.com/o/docs/pull/5" };
        await Tasks.AddRepoForTenantAsync(proposed);
        Decide = AskFirst;

        await Pass(Member);
        await Pass(Member);

        (await Tasks.ListForTenantAsync(Tenant)).ShouldHaveSingleItem().Status.ShouldBe("Failed");
        (await Tasks.ListReposForTenantAsync(Tenant, id)).Select(r => (r.Status, r.Error)).ShouldBe([("Failed", "git push was rejected"), ("Done", null)], ignoreOrder: true);
        Comments.ShouldHaveSingleItem().Body.ShouldContain(Question);
    }

    [Fact]
    public async Task Pass_TheTicketCannotBeCommented_TheBoardStillHasTheQuestion()
    {
        Decide = AskFirst;
        var id = await Rejected();
        Prs.CommentAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        await Pass(Member);

        OpenQuestion.In((await Read(id)).Task.Error).ShouldBe(Question);
        (await Log()).ShouldContain("Couldn't put the question on ticket #233 — it is on Board › Tasks.");
    }

    // The person wrote before anybody asked: the agent sees it with the findings, and decides again.
    [Fact]
    public async Task Pass_AMaintainerWritesSinceTheLastRun_TheAgentIsAskedAgain_WithTheComment()
    {
        Decide = Nothing;
        Comment("Please keep it small.");   // before the task: its coding run has read it
        await Rejected();

        await Pass(Member);
        await Pass(Member);
        Briefs.ShouldHaveSingleItem().Moves.ShouldHaveSingleItem().MaintainerComments.ShouldBeEmpty();

        Comment("I think so too!", "stranger", "NONE");
        await Pass(Member);
        Briefs.ShouldHaveSingleItem();

        Comment("The labels are in.");
        await Pass(Member);
        Briefs.Count.ShouldBe(2);
        Briefs[1].Moves.ShouldHaveSingleItem().MaintainerComments.ShouldEndWith("The labels are in.");
        Briefs[1].Moves[0].MaintainerComments.ShouldNotContain("I think so too");
    }

    // Nothing to choose: with every slot taken and only new tickets waiting, the question costs the member's plan for nothing.
    [Fact]
    public async Task Pass_NoSlotForAnyMove_TheAgentIsNotAsked_UntilOneIsFree()
    {
        Decide = Nothing;
        Ticket(1);
        Ticket(2);
        Ticket(3);
        await Task(1, "Running");
        var second = await Task(2, "Running");

        await Pass(Member);
        Briefs.ShouldBeEmpty();

        await Tasks.UpdateRunResultAsync(Tenant, second, "Merged", null, null);
        await Pass(Member);
        Briefs.ShouldHaveSingleItem().Moves.ShouldHaveSingleItem().IssueNumber.ShouldBe(3);
    }

    // …but a person who has to supply something is asked right away, not when a slot happens to be free.
    [Fact]
    public async Task Pass_NoSlotForAFix_ThePersonIsAskedAllTheSame()
    {
        Decide = AskFirst;
        Ticket(1);
        Ticket(2);
        await Task(1, "Running");
        await Task(2, "Running");
        var id = await Rejected();

        await Pass(Member);

        (await Read(id)).Task.Status.ShouldBe("Blocked");
    }

    // The limit cut the fix short and put the change back as it was: once the plan is open again, it is sent again.
    [Fact]
    public async Task Pass_AfterAPlanLimit_TheSameMoveIsMadeAgain()
    {
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo, false, "o", "r", "", "", "LLM call failed: You've hit your session limit · resets 11:50pm (Asia/Ho_Chi_Minh)")], null));
        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>();
        await Eventually(() => Read(id).GetAwaiter().GetResult().Task is { Status: "Done", FixRounds: 0 });
        Limits.Current(Tenant, Member).Returns(new PlanLimitHold(new PlanLimit("Claude", "You've hit your session limit", null), DateTimeOffset.UtcNow.AddHours(1)));
        (await Pass(Member)).ShouldBeEmpty();

        Limits.Current(Tenant, Member).Returns(_ => null);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(233);
    }

    private static async Task Eventually(Func<bool> happened)
    {
        for (var i = 0; i < 100 && !happened(); i++) { await System.Threading.Tasks.Task.Delay(50); }
        happened().ShouldBeTrue();
    }
}
