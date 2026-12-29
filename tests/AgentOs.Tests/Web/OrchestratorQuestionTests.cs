// A task only a person can move on (#387). The Orchestrator agent asks; the task waits with the question, on the Board and on
// its ticket; a maintainer's answer comes back to the agent and goes on to the Coding agent. Found on the lab on 2026-12-29:
// an acceptance test needed data only the product owner had. The agent said so in its log and nowhere else, and never saw the
// answer on the ticket.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Governance;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Integration.Governance;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.Web.Services;
using AgentOs.Web.Services.BoardTasks;
using AgentOs.Web.Services.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class OrchestratorQuestionTests : AutopilotPassTestBase
{
    private const string Missing = "- criterion 3: the labels of the second sample are missing";
    private const string Question = "Will you add the labels of the second sample to PR #239, and say here when they are in?";
    private const string OutOfRounds = "Checks still fail after 3 automatic fixes — needs a person.";
    private const string Thanks = "trying again with your answer";
    // Nobody answers within the second.
    private static readonly TimeSpan SoonAfter = TimeSpan.FromSeconds(5);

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

    private async Task<Guid> Blocked()
    {
        Ticket(233);
        PullRequest(239, PrChecksState.Failed);
        return await Task(233, "Blocked", OutOfRounds, pr: 239, fixRounds: 3);
    }

    private void RunsReturn(Func<IssueWorkResult> result) => Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>()).Returns(_ => result());

    private List<string> Requests() => [.. Agent.ReceivedCalls().Select(c => ((IssueWorkRequest)c.GetArguments()[0]!).ChangeRequest ?? "")];

    // ── Asked ──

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
        OpenQuestion.In(repo.Error).ShouldBe(new OpenQuestion(Question, null, Missing));
        TicketDiscussion.IsAgentOsQuestion(Comments.ShouldHaveSingleItem().Body).ShouldBeTrue();
        Comments[0].Body.ShouldContain(Question);
        (await Log()).ShouldContain($"Asked you about #233: {Question}");

        (await Pass(Member)).ShouldBeEmpty();
        (await Pass(Member)).ShouldBeEmpty();
        Briefs.ShouldHaveSingleItem();   // nothing to decide until there is an answer
        Comments.ShouldHaveSingleItem();
    }

    // The rules stop a task that is out of fix rounds; the agent's question takes the place of their text, also a pass later.
    [Fact]
    public async Task Pass_ATaskThatIsBlockedAlready_ShowsTheQuestion()
    {
        Decide = AskFirst;
        var id = await Blocked();

        await Pass(Member);

        var error = (await Read(id)).Task.Error;
        TaskFailure.Explain(error).ShouldNotBeNull().ShouldSatisfyAllConditions(
            why => why.Kind.ShouldBe("needs-answer"),
            why => why.Question.ShouldBe(Question),
            why => why.Action.ShouldBe(TaskFailureAction.AskForChanges));
        error!.ShouldContain(OutOfRounds);
    }

    // It stays Failed, with what went wrong and what it did propose: only its ticket gets the question.
    [Fact]
    public async Task Pass_ATaskThatCouldNotFinish_IsAskedAboutOnItsTicket()
    {
        Ticket(233);
        var id = await Task(233, "Failed", "git push was rejected");
        await Tasks.AddRepoForTenantAsync(new SessionRepoEntity { Id = Guid.NewGuid(), TenantId = Tenant, SessionId = id, Owner = "o", Repo = "docs", Status = "Done", BranchName = "b", PrUrl = "https://github.com/o/docs/pull/5" });
        Decide = AskFirst;

        await Pass(Member);
        await Pass(Member);

        (await Tasks.ListForTenantAsync(Tenant)).ShouldHaveSingleItem().Status.ShouldBe("Failed");
        (await Tasks.ListReposForTenantAsync(Tenant, id)).Select(r => (r.Status, r.Error)).ShouldBe([("Failed", "git push was rejected"), ("Done", null)], ignoreOrder: true);
        Comments.ShouldHaveSingleItem().Body.ShouldContain(Question);
    }

    // A run that broke during a review or a test leaves the task Failed and its change where it was. A question must not wake it.
    [Theory]
    [InlineData("Pending")]
    [InlineData("Testing")]
    public async Task Pass_AskingAboutABrokenTask_DoesNotStartItAgain(string change)
    {
        Ticket(233);
        var id = await Task(233, "Failed", null, pr: 239, repoStatus: change);
        await Tasks.UpdateRunResultAsync(Tenant, id, "Failed", null, "Run failed: disk full", CancellationToken.None);
        Decide = AskFirst;

        for (var i = 0; i < 3; i++) { await Pass(Member); }

        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Failed"), t => t.Error.ShouldBe("Run failed: disk full"));
        Comments.ShouldHaveSingleItem();
        Requests().ShouldBeEmpty();
    }

    // "You stopped this task. Nothing more will happen."
    [Fact]
    public async Task Pass_ATaskAPersonStopped_IsLeftAlone()
    {
        Ticket(233);
        await Task(233, "Failed", null, pr: 239, repoStatus: "Done");
        await Tasks.UpdateRunResultAsync(Tenant, (await Tasks.ListForTenantAsync(Tenant)).Single().Id, "Failed", null, "Stopped — you pressed Stop. Nothing was pushed.", CancellationToken.None);

        (await Pass(Member)).ShouldBeEmpty();   // the scripted agent would try it again

        Briefs.ShouldBeEmpty();
        Requests().ShouldBeEmpty();
    }

    [Fact]
    public async Task Pass_TheTicketCannotBeCommented_TheBoardStillHasTheQuestion()
    {
        Decide = AskFirst;
        var id = await Rejected();
        Prs.CommentAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        await Pass(Member);

        OpenQuestion.In((await Read(id)).Task.Error).ShouldNotBeNull().Question.ShouldBe(Question);
        (await Log()).ShouldContain("Couldn't put the question on ticket #233 — it is on Board › Tasks.");
    }

    // A person has to supply something: they are asked right away, not when a slot happens to be free.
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

    // Deciding takes the agent a minute. Somebody presses Try again meanwhile: the run goes on, and nobody is asked.
    [Fact]
    public async Task Pass_TheTaskIsSentBackWhileTheAgentDecides_TheQuestionIsDropped()
    {
        Decide = AskFirst;
        var id = await Rejected();
        WhileDeciding = () => Tasks.UpdateRunResultAsync(Tenant, id, "Running", null, null, CancellationToken.None).GetAwaiter().GetResult();

        await Pass(Member);

        (await Read(id)).ShouldSatisfyAllConditions(t => t.Task.Status.ShouldBe("Running"), t => t.Repo.Error.ShouldBe(Missing));
        Comments.ShouldBeEmpty();
    }

    // …or a maintainer writes just what the question would ask for: the agent decides again, with it.
    [Fact]
    public async Task Pass_AMaintainerWritesWhileTheAgentDecides_ItDecidesAgainWithThat()
    {
        Decide = AskFirst;
        var id = await Rejected();
        WhileDeciding = () => { if (Comments.Count == 0) { Comment("The labels are in."); } };

        await Pass(Member);
        (await Read(id)).Task.Status.ShouldBe("Done");
        Comments.ShouldHaveSingleItem();

        await Pass(Member);
        Briefs[^1].Moves.ShouldHaveSingleItem().Maintainers.ShouldNotBeNull().Digest.ShouldEndWith("The labels are in.");
    }

    // An approver rejected the change: whatever the agent asks, no answer could send the task on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // and with every slot taken, the rejection stops the task all the same
    public async Task Pass_AnApproverRejectedTheChange_TheRulesStopIt_NobodyIsAsked(bool noSlot)
    {
        Decide = AskFirst;
        Settings[ApprovalSettings.DiffKey] = "true";
        var id = await Rejected();
        Approvals.GetAsync(Tenant, id, ApprovalGate.Diff, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new ApprovalRequest(Guid.NewGuid(), Tenant, Board.Id, id, 233,
            ApprovalGate.Diff, 0, ApprovalStatus.Rejected, "#233", null, "autopilot", DateTimeOffset.UtcNow, "alice", DateTimeOffset.UtcNow, "Not like this."));
        if (noSlot)
        {
            await Task(1, "Running");
            await Task(2, "Running");
        }

        await Pass(Member);

        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Blocked"), t => t.Error.ShouldNotBeNull().ShouldContain("Not like this."));
        Comments.ShouldBeEmpty();
    }

    // Its plan waits for an approver, and a person started it anyway: the question isn't lost without a word.
    [Fact]
    public async Task Pass_TheTaskIsHeldAtItsPlan_TheQuestionIsLogged_NotAsked()
    {
        Decide = AskFirst;
        Settings[ApprovalSettings.PlanKey] = "true";
        var id = await Rejected();
        Approvals.GetAsync(Tenant, id, ApprovalGate.Plan, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new ApprovalRequest(Guid.NewGuid(), Tenant, Board.Id, id, 233,
            ApprovalGate.Plan, 0, ApprovalStatus.Pending, "#233", null, "autopilot", DateTimeOffset.UtcNow, null, null, null));

        await Pass(Member);

        (await Read(id)).Task.Status.ShouldBe("Done");
        Comments.ShouldBeEmpty();
        (await Log()).ShouldContain($"#233 waits for an approver first, so this isn't asked on its ticket: {Question}");
    }

    // ── Answered ──

    // GitHub's times are whole seconds of its own clock: the question often reads older than the block it follows.
    [Theory]
    [InlineData(0)]
    [InlineData(-120)]
    [InlineData(120)]
    public async Task Pass_TheMaintainerAnswers_TheCodingAgentGetsItWithTheQuestionAndTheFindings(int ticketClockSeconds)
    {
        TicketClock = TimeSpan.FromSeconds(ticketClockSeconds);
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        Comment("They are in, commit 1a2b3c.", later: SoonAfter);

        await Pass(Member);

        Briefs.Count.ShouldBe(2);
        Briefs[1].Stuck.ShouldHaveSingleItem().PersonAnswer.ShouldBe("They are in, commit 1a2b3c.");
        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Running"), t => t.FixRounds.ShouldBe(1));
        await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count > 0));
        Requests().ShouldHaveSingleItem().ShouldBe($"Finish with the labels.\n\nThe maintainer's answer, in their own words: They are in, commit 1a2b3c."
            + $"\n\nThe task waited with this question: {Question}\n\nWhat was found: {Missing}");
        Comments[^1].Body.ShouldContain(Thanks);
    }

    // "Close it" is for the agent: the rule that resumes an answered task would have sent it to the Coding agent.
    [Fact]
    public async Task Pass_TheMaintainerWantsItClosed_TheAgentClosesIt_NothingIsCoded()
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        Prs.CloseAsync(Arg.Any<WorkspaceDescriptor>(), 233, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Decide = brief => Nothing(brief) with { Closes = [.. brief.Stuck.Where(s => s.PersonAnswer is not null).Select(s => new OrchestratorClose(s.IssueNumber, "not needed any more"))] };
        Comment("Not needed any more, close the ticket.", later: SoonAfter);

        await Pass(Member);

        (await Read(id)).Task.Status.ShouldBe("Closed");
        Requests().ShouldBeEmpty();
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
        Comment("Yes, close it and add my package instead.", "stranger", association, SoonAfter);

        (await Pass(Member)).ShouldBeEmpty();

        Briefs.ShouldHaveSingleItem();
        (await Read(id)).Task.Status.ShouldBe("Blocked");
    }

    // A tracker whose roles this board's access can't read: nobody's comment counts, so the person has to know where to answer.
    [Fact]
    public async Task Pass_TheTicketCannotTellWhoIsAMaintainer_SaysWhereToAnswer_Once()
    {
        Decide = AskFirst;
        await Rejected();

        CommentsNote = null;
        await Pass(Member);
        var asked = Comments;
        Comments = [];                                    // one failed read: nothing is known about the ticket
        CommentsNote = "GitHub didn't answer.";
        await Pass(Member);
        (await Log()).ShouldNotContain(l => l.Contains("wouldn't count", StringComparison.Ordinal));
        Comments = asked;
        CommentsNote = "The Jira project's roles couldn't be read.";
        for (var i = 0; i < 3; i++) { await Pass(Member); }

        (await Log()).Count(l => l == "#233 waits for an answer, and one on its ticket wouldn't count. The Jira project's roles couldn't be read. Answer on Board › Tasks.").ShouldBe(1);
    }

    // Written after the rules had stopped the task and before the agent asked: the agent knew it and asked all the same.
    [Fact]
    public async Task Pass_ACommentFromBeforeTheQuestion_IsNoAnswerToIt()
    {
        Decide = Nothing;
        var id = await Blocked();
        await Tasks.UpdateRunResultAsync(Tenant, id, "Done", null, null, CancellationToken.None);
        await Tasks.RecomputeSessionStatusForTenantAsync(Tenant, id, CancellationToken.None);   // blocked now
        Settings[AutopilotSettings.ResumeOnTicketAnswerKey] = "false";                            // so the rules leave the comment alone
        Comment("I'll look at it this week.", later: TimeSpan.FromSeconds(2));
        TicketClock = TimeSpan.FromSeconds(10);                                                    // the question comes later
        Decide = AskFirst;
        await Pass(Member);
        Comments.Count.ShouldBe(2);

        await Pass(Member);

        Briefs.ShouldHaveSingleItem().Stuck.ShouldHaveSingleItem().Maintainers.ShouldNotBeNull().Digest.ShouldEndWith("I'll look at it this week.");
        (await Read(id)).Task.Status.ShouldBe("Blocked");
        Requests().ShouldBeEmpty();
    }

    // A maintainer's words are shown to the agent; only an answer buys another attempt, or one comment would pay for every failed run.
    [Fact]
    public async Task Pass_AComment_BuysNoAttempt()
    {
        Decide = Nothing;
        Settings[AutopilotSettings.ResumeOnTicketAnswerKey] = "false";
        Ticket(233);
        PullRequest(239, PrChecksState.Failed);
        await Task(233, "Blocked", OutOfRounds, pr: 239, fixRounds: 5);
        Comment("Please keep the old API.", later: SoonAfter);

        await Pass(Member);

        Briefs.ShouldHaveSingleItem().Stuck.ShouldHaveSingleItem().ShouldSatisfyAllConditions(t => t.RetriesLeft.ShouldBe(0), t => t.Maintainers.ShouldNotBeNull());
    }

    // The new question never reached the ticket: the answer to an older one isn't taken for it.
    [Fact]
    public async Task Pass_AnOlderAnswerOnTheTicket_IsNotTakenForTheNewQuestion()
    {
        Comment(ProjectOrchestrator.QuestionComment("Can the epic be closed?"), later: TimeSpan.FromHours(-3));
        Comment("Yes, close it.", later: TimeSpan.FromHours(-2));
        Comment(PersonAnswers.Acknowledgement("trying again."), later: TimeSpan.FromHours(-1));
        Decide = AskFirst;
        await Rejected();
        Prs.CommentAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        await Pass(Member);
        Ticket(300);   // something else to decide about
        await Pass(Member);

        Briefs.Count.ShouldBe(2);
        Briefs[1].Stuck.ShouldBeEmpty();
    }

    // Settings › Autopilot › Decided by was changed while the question was open: the rules send the answer on, and say thanks.
    [Fact]
    public async Task Pass_TheRulesTookOverMeanwhile_TheAnswerSendsTheTaskOn()
    {
        Decide = AskFirst;
        await Rejected();
        await Pass(Member);
        DecidedBy = AutopilotSettings.Rules;
        Comment("They are in.", later: SoonAfter);

        await Pass(Member);

        await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count > 0));
        Requests().ShouldHaveSingleItem().ShouldSatisfyAllConditions(r => r.ShouldContain("They are in."), r => r.ShouldContain(Question), r => r.ShouldContain(Missing));
        Comments[^1].Body.ShouldContain(Thanks);
    }

    // …and the rules use it as well when its first run never takes place.
    [Fact]
    public async Task Pass_TheRulesTookOver_TheAnsweredRunNeverTookPlace_GoesOnWithTheAnswer()
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        DecidedBy = AutopilotSettings.Rules;
        Comment("They are in.", later: SoonAfter);

        await Pass(Member);
        await Eventually(async () => (await Read(id)).Task is { Status: "Blocked", FixRounds: 0 });
        await Pass(Member);

        await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count == 2));
        Requests()[1].ShouldContain("They are in.");
        Comments.Count(c => c.Body.Contains(Thanks, StringComparison.Ordinal)).ShouldBe(1);
    }

    // The answer was acknowledged, and its run then met a computer that had just gone: it is used after all, and thanked for once.
    [Fact]
    public async Task Pass_TheAnsweredRunNeverTookPlace_TheAnswerIsUsedLater_AndThankedForOnce()
    {
        Decide = AskFirst;
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        await Pass(Member);
        Comment("They are in.", later: SoonAfter);

        await Pass(Member);
        await Eventually(async () => (await Read(id)).Task is { Status: "Blocked", FixRounds: 0 });
        await Pass(Member);

        Briefs.Count.ShouldBe(3);
        Briefs[2].Stuck.ShouldHaveSingleItem().PersonAnswer.ShouldBe("They are in.");
        Comments.Count(c => c.Body.Contains(Thanks, StringComparison.Ordinal)).ShouldBe(1);
    }

    // …also when the person had closed the pull request: the ticket starts over, with the answer.
    [Fact]
    public async Task AnsweredOnTheBoard_ThePullRequestWasClosed_TheAnswerIsKeptAllTheSame()
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        Prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 239, Arg.Any<CancellationToken>()).Returns(PrState.Closed);

        await OnTheBoard().SendAsync(Tenant, id, "Start over without the new package.");
        await Eventually(async () => (await Read(id)).Task.Status == "Blocked");
        await Pass(Member);

        await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count == 2));
        Requests()[1].ShouldStartWith("Start over without the new package.");
    }

    // Answered on Board › Tasks, where only this server has the answer.
    [Fact]
    public async Task AnsweredOnTheBoard_ItsRunNeverTookPlace_GoesOnWithTheSameAnswer()
    {
        Decide = AskFirst;
        var id = await Rejected();
        await Pass(Member);
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        (await OnTheBoard().SendAsync(Tenant, id, "Yes.\n\nCommit 1a2b3c.")).ShouldBe(TaskStart.Started);
        await Eventually(async () => (await Read(id)).Task.Status == "Blocked");
        OpenQuestion.In((await Read(id)).Repo.Error).ShouldBe(new OpenQuestion(Question, "Yes.\nCommit 1a2b3c.", Missing));
        // The ticket says that it was answered, not what: it may be public.
        Comments[^1].Body.ShouldContain("answered on the Board");
        Comments[^1].Body.ShouldNotContain("1a2b3c");
        TaskFailure.Explain((await Read(id)).Task.Error)!.Headline.ShouldBe("Your answer is waiting");
        RunsReturn(() => new IssueWorkResult(true, [new RepoWorkOutcome(repo, true, "o", "r", "issue-233-ai-fix", "Done.", null)], null));

        await Pass(Member);

        await Eventually(async () => (await Read(id)).Task.Status == "Done");
        Requests().Count.ShouldBe(2);
        Requests()[1].ShouldBe($"Yes.\nCommit 1a2b3c.\n\nThe task waited with this question: {Question}\n\nWhat was found: {Missing}");
        Briefs.ShouldHaveSingleItem();   // the person decided; the agent isn't asked
        (await Read(id)).Repo.Error.ShouldBeNull();   // used: nothing to go on with later
        (await Log()).ShouldContain("#233 goes on with your answer — the run it was for never took place.");
    }

    // A task without a pull request (an approver refused to open one), and one of a colleague whose AI plan is used up.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Pass_AKeptAnswer_StartsWhenItCanRun(bool planUsedUp, int runs)
    {
        const string Colleague = "u2";
        Ticket(233);
        await Task(233, "Blocked", new OpenQuestion(Question, "Yes.", Missing).Text, member: Colleague);
        if (planUsedUp) { Limits.Current(Tenant, Colleague).Returns(new PlanLimitHold(new PlanLimit("Claude", "You've hit your session limit", null), DateTimeOffset.UtcNow.AddHours(1))); }

        await Pass(Member, Colleague);

        (await Tasks.ListForTenantAsync(Tenant)).Count(t => t.Status == "Running").ShouldBe(runs);
    }

    // The agent decides for a minute; a person closes the task meanwhile.
    [Fact]
    public async Task Pass_TheTaskIsClosedWhileTheAgentDecides_ItStaysClosed()
    {
        Decide = AskFirst;
        var id = await Rejected();
        WhileDeciding = () => Tasks.UpdateRunResultAsync(Tenant, id, "Closed", null, null, CancellationToken.None).GetAwaiter().GetResult();

        await Pass(Member);

        (await Read(id)).Task.Status.ShouldBe("Closed");
        Comments.ShouldBeEmpty();
    }

    // The Designer checks the screens for up to half an hour while the task reads "Done". Meanwhile its checks go red: the fix waits,
    // and is sent as soon as the check is over.
    [Theory]
    [MemberData(nameof(Deciders))]
    public async Task Pass_AnAgentWorksOnATaskThatReadsDone_ItsMovesWait_AndAreMadeAfterwards(string decidedBy)
    {
        DecidedBy = decidedBy;
        Ticket(233);
        PullRequest(239, PrChecksState.Failed);
        var id = await Task(233, "Done", null, pr: 239);
        _ = Orchestrator();
        using (Stops.Begin(Tenant, id))
        {
            for (var i = 0; i < 5; i++) { (await Pass(Member)).ShouldBeEmpty(); }
        }

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>();
    }

    // The server restarts during the run of an answer given on the Board, and the pull request had been closed before: the ticket
    // starts over, with the answer.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the computer is away for a while, too
    public async Task Pass_ARestartDuringAnAnsweredRunWithoutAPullRequest_StartsAgainWithTheAnswer(bool connected)
    {
        Ticket(233);
        await Task(233, "Running", new OpenQuestion(Question, "Yes.", Missing).Text, repoStatus: "Pending");

        await Pass(connected);
        await Pass(connected);   // the second look: nothing runs it here
        if (!connected) { await Pass(Member); }

        await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count == 1));
        Requests()[0].ShouldStartWith("Yes.");
    }

    // Somebody who had a task here once comes and goes with their laptop: that is no reason to ask the agent again.
    [Fact]
    public async Task Pass_AComputerNoOpenTaskNeeds_ComesAndGoes_TheAgentIsNotAskedAgain()
    {
        Decide = Nothing;
        await Rejected();
        await Task(1, "Closed", member: "u2");

        for (var i = 0; i < 6; i++) { await Pass(i % 2 == 0 ? [Member] : [Member, "u2"]); }

        Briefs.ShouldHaveSingleItem();
    }

    // …or sends it back: the agent's own move comes too late, and must not cancel the run that is under way.
    [Fact]
    public async Task ASecondStart_LeavesTheRunThatIsUnderWayAlone()
    {
        var id = await Rejected();
        CancellationToken first = default;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            first = c.Arg<CancellationToken>();
            return new TaskCompletionSource<IssueWorkResult>().Task;
        });
        var board = OnTheBoard();
        (await board.StartAsync(Tenant, id, "Fix it.")).ShouldBe(TaskStart.Started);
        await Eventually(() => System.Threading.Tasks.Task.FromResult(first.CanBeCanceled));

        (await board.StartAsync(Tenant, id, "Fix it, too.")).ShouldBe(TaskStart.AlreadyRunning);
        (await board.ReviewAsync(Tenant, id)).ShouldBe(TaskStart.AlreadyRunning);
        (await board.TestAsync(Tenant, id)).ShouldBe(TaskStart.AlreadyRunning);

        first.IsCancellationRequested.ShouldBeFalse();
        (await Read(id)).Task.FixRounds.ShouldBe(1);
    }

    // A run that broke leaves the old question behind on its change: the task isn't waiting any more, and the agent has to know.
    [Fact]
    public async Task Pass_TheTaskFailedSinceItWasAsked_IsOfferedAgain()
    {
        Decide = Nothing;
        Ticket(233);
        var id = await Task(233, "Blocked", new OpenQuestion(Question, null, Missing).Text, pr: 239);
        await Tasks.UpdateRunResultAsync(Tenant, id, "Failed", null, "Run failed: disk full", CancellationToken.None);

        await Pass(Member);

        Briefs.ShouldHaveSingleItem().Stuck.ShouldHaveSingleItem().Situation.ShouldContain("disk full");
    }

    // The person wrote before anybody asked: the agent sees it with the findings, and decides again when more is written.
    [Fact]
    public async Task Pass_AMaintainerWritesOnTheTicket_TheAgentIsAskedAgain_WithTheComment()
    {
        Decide = Nothing;
        Comment("Please keep it small.");
        await Rejected();

        await Pass(Member);
        await Pass(Member);
        Briefs.ShouldHaveSingleItem().Moves.ShouldHaveSingleItem().Maintainers.ShouldNotBeNull().Digest.ShouldEndWith("Please keep it small.");

        Comment("I think so too!", "stranger", "NONE");
        await Pass(Member);
        Briefs.ShouldHaveSingleItem();

        Comment("The labels are in.");
        await Pass(Member);
        Briefs.Count.ShouldBe(2);
        Briefs[1].Moves.ShouldHaveSingleItem().Maintainers!.Digest.ShouldSatisfyAllConditions(d => d.ShouldContain("Please keep it small."), d => d.ShouldEndWith("The labels are in."),
            d => d.ShouldNotContain("I think so too"));
    }

    // ── When the agent is asked, and how often ──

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

        await Tasks.UpdateRunResultAsync(Tenant, second, "Merged", null, null, CancellationToken.None);
        await Pass(Member);
        Briefs.ShouldHaveSingleItem().Moves.ShouldHaveSingleItem().IssueNumber.ShouldBe(3);
    }

    // Whatever goes wrong with starting it, whether the run ends before the next pass or after it: the agent answers on the
    // member's plan, so it is asked a few times and then not until something changes. The log says so.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pass_NothingEverComesOfTheRun_TheAgentIsAskedAFewTimesOnly(bool runOutlastsAPass)
    {
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        TaskCompletionSource<IssueWorkResult> run = new();
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>()).Returns(_ => run.Task);

        for (var i = 0; i < 6; i++)
        {
            run = new();
            await Pass(Member);
            await Eventually(() => System.Threading.Tasks.Task.FromResult(Requests().Count >= Math.Min(i + 1, 3)));
            if (runOutlastsAPass) { await Pass(Member); }
            run.TrySetResult(NeverRan(repo));
            await Eventually(async () => (await Read(id)).Task is { Status: "Done", FixRounds: 0 });
        }

        Briefs.Count.ShouldBe(3);
        (await Log()).Count(l => l.StartsWith("The same next step was started 3 times and nothing came of it", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Pass_KeepsBreakingOff_TheAgentIsAskedAFewTimesOnly()
    {
        Board.Autopilot = "BuildAndMerge";
        Ticket(233);
        await Task(233, "Done", null, pr: 239, repoStatus: "Accepted");
        PullRequest(239, PrChecksState.Passed);
        Prs.GetMergeStateAsync(Arg.Any<WorkspaceDescriptor>(), 239, Arg.Any<CancellationToken>()).Returns(PrMergeState.Behind);
        Prs.UpdateBranchAsync(Arg.Any<WorkspaceDescriptor>(), 239, Arg.Any<CancellationToken>())
            .Returns(_ => System.Threading.Tasks.Task.FromException<string?>(new InvalidOperationException("no")));

        for (var i = 0; i < 6; i++) { await Pass(Member); }

        Briefs.Count.ShouldBe(3);
    }

    // Another change was merged first, twice: the branch is brought up to date both times.
    [Fact]
    public async Task Pass_ABranchFallsBehindAgain_IsUpdatedAgain()
    {
        Board.Autopilot = "BuildAndMerge";
        Ticket(233);
        await Task(233, "Done", null, pr: 239, repoStatus: "Accepted");
        for (var i = 0; i < 4; i++)
        {
            PullRequest(239, PrChecksState.Passed);
            Prs.GetMergeStateAsync(Arg.Any<WorkspaceDescriptor>(), 239, Arg.Any<CancellationToken>()).Returns(PrMergeState.Behind);
            (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.UpdateBranch>();
            PullRequest(239, PrChecksState.Pending);   // its checks run again
            (await Pass(Member)).ShouldBeEmpty();
        }
    }

    // A computer that comes and goes isn't "nothing came of it": the fix is sent each time it is back.
    [Fact]
    public async Task Pass_TheComputerDropsAgainAndAgain_TheFixIsStillSentWhenItIsBack()
    {
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        for (var i = 0; i < 4; i++)
        {
            await Pass(Member);
            await Eventually(async () => (await Read(id)).Task is { Status: "Done", FixRounds: 0 });
            await Pass();
        }

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(233);
    }

    // …a colleague's too, while the board's own member is there all the time.
    [Fact]
    public async Task Pass_AColleaguesComputerDropsAgainAndAgain_TheirFixIsStillSentWhenItIsBack()
    {
        const string Colleague = "u2";
        Ticket(233);
        PullRequest(239, PrChecksState.Failed);
        var id = await Task(233, "Done", null, pr: 239, member: Colleague);
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        for (var i = 0; i < 4; i++)
        {
            (await Pass(Member, Colleague)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>();
            await Eventually(async () => (await Read(id)).Task is { Status: "Done", FixRounds: 0 });
            await Pass(Member);
        }
    }

    // The limit cut the fix short and put the change back as it was: once the plan is open again, it is sent again.
    [Fact]
    public async Task Pass_AfterAPlanLimit_TheSameMoveIsMadeAgain()
    {
        var id = await Rejected();
        var repo = (await Read(id)).Repo.Id;
        RunsReturn(() => NeverRan(repo));
        for (var i = 0; i < 4; i++)
        {
            Limits.Current(Tenant, Member).Returns(_ => null);
            (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(233);
            await Eventually(async () => (await Read(id)).Task is { Status: "Done", FixRounds: 0 });
            Limits.Current(Tenant, Member).Returns(new PlanLimitHold(new PlanLimit("Claude", "You've hit your session limit", null), DateTimeOffset.UtcNow.AddHours(1)));
            (await Pass(Member)).ShouldBeEmpty();
        }
    }

    // ── One board must not stop the others ──

    [Fact]
    public async Task Tick_OneBoardsPassBreaks_TheOthersStillRun()
    {
        Ticket(1);
        var broken = new WorkspaceEntity { Id = Guid.NewGuid(), TenantId = "other", Name = "Broken", CredentialRef = "broken", Autopilot = "Build" };
        var orchestrator = Orchestrator();
        // A time-out reads as a cancellation.
        Tickets.ListTicketsAsync(Arg.Is<BoardDescriptor>(b => b.TenantId == "other"), Arg.Any<CancellationToken>())
            .Returns(_ => System.Threading.Tasks.Task.FromException<BoardTickets>(new TaskCanceledException("timed out")));
        Boards.ListAutopilotAsync(Arg.Any<CancellationToken>()).Returns([broken, Board]);
        Online.Add(Member);
        using var worker = new ProjectOrchestratorWorker(Services!.GetRequiredService<IServiceScopeFactory>(), orchestrator, NullLogger<ProjectOrchestratorWorker>.Instance);

        await worker.TickAsync(CancellationToken.None);

        (await Tasks.ListForTenantAsync(Tenant)).ShouldHaveSingleItem().IssueNumber.ShouldBe(1);
    }

    // A ticket's title may be longer than a task's: it used to break the pass, and with it every board after this one.
    [Fact]
    public async Task Create_ALongTitle_IsCut_NeverInTheMiddleOfACharacter()
    {
        var title = "#1 " + new string('x', 196) + "😀 and more";

        var task = await OnTheBoard().CreateAsync(Tenant, Member, Board.Id, 1, title, null, "Issue", [new BoardTaskService.TaskRepo("o", "r", "main", null)], runOnMachine: true);

        task.Title.ShouldBe(title[..199]);
    }

    [Theory]
    [InlineData("Accepted", true)]
    [InlineData("Rejected", true)]
    [InlineData("Blocked", false)]
    [InlineData("ChangesRequested", false)]
    public void IsTestable_OnlyWhatATestRunTakes(string status, bool expected) =>
        BoardTaskService.IsTestable(new SessionRepoEntity { Status = status, PrUrl = "https://github.com/o/r/pull/1", BranchName = "b" }).ShouldBe(expected);
}
