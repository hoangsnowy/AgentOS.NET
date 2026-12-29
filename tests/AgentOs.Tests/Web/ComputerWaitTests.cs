// Autopilot and a computer that isn't connected: what waits, what goes on, what is said — as pure rules, and as whole passes
// over a board (AutopilotPassTestBase).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Memory;
using AgentOs.Domain.Pipeline;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.AppConfig;
using AgentOs.Modules.Integration;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Pipeline;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Sessions.Persistence.Repositories;
using AgentOs.Modules.Workspaces.Persistence;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Approvals;
using AgentOs.Web.Services.BoardTasks;
using AgentOs.Web.Services.Orchestration;
using AgentOs.Web.Services.Preview;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class ComputerWaitTests : AutopilotPassTestBase
{
    private const string Colleague = "u2";
    private const string NoRunner = "LLM call failed: No remote dev runner connected for you. Register a runner (POST /runners), start the AgentOS.NET remote agent";

    // ── The rules ──

    [Fact]
    public void Observe_LogsOnceWhenTheWaitStarts_AndOnceWhenTheComputerIsBack()
    {
        var wait = new ComputerWait();
        var board = Guid.NewGuid();

        wait.Observe(board, waits: false, connected: true).ShouldBeNull();
        wait.Observe(board, waits: true, connected: false).ShouldBe(ComputerWait.Sentence);
        wait.IsWaiting(board).ShouldBeTrue();
        wait.Observe(board, waits: true, connected: false).ShouldBeNull();   // every later pass
        wait.Observe(board, waits: false, connected: true).ShouldBe(ComputerWait.Back);
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: false, connected: true).ShouldBeNull();
    }

    // Work that comes and goes while the computer stays away, or a pass that couldn't read the board: not a new wait.
    [Fact]
    public void Observe_WorkComesAndGoes_WhileTheComputerIsAway_SaysItOnce()
    {
        var wait = new ComputerWait();
        var board = Guid.NewGuid();
        wait.Observe(board, waits: true, connected: false).ShouldNotBeNull();

        wait.Observe(board, waits: false, connected: false).ShouldBeNull();
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: true, connected: false).ShouldBeNull();
        wait.IsWaiting(board).ShouldBeTrue();
        wait.Hide(board);
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: false, connected: true).ShouldBe(ComputerWait.Back);
    }

    // Its owner's computer is off: the task keeps its place but no slot, and what needs no computer goes on.
    [Fact]
    public void Decide_TasksWithoutTheirComputer_TakeNoSlot_AndMergesGoOn()
    {
        PlanTask Red(int n) => new(Guid.NewGuid(), n, "Done", [new PlanChange(Guid.NewGuid(), n + 20, PrChecksState.Failed, "red")], 0);
        var passed = new PlanTask(Guid.NewGuid(), 3, "Done", [new PlanChange(Guid.NewGuid(), 23, PrChecksState.Passed, null, ChangeTesting.Accepted)], 0) { HasComputer = false };
        PlanTicket ready = new(9, true, true, 1, [], false);

        var actions = AutopilotPlanner.Decide(AutopilotMode.BuildAndMerge, [ready], [Red(1) with { HasComputer = false }, Red(2) with { HasComputer = false }, passed, Red(4)]);

        actions.OfType<AutopilotAction.FixChecks>().ShouldHaveSingleItem().IssueNumber.ShouldBe(4);
        actions.OfType<AutopilotAction.Merge>().ShouldHaveSingleItem().IssueNumber.ShouldBe(3);
        actions.OfType<AutopilotAction.StartTicket>().ShouldHaveSingleItem().Number.ShouldBe(9);
        AutopilotPlanner.Decide(AutopilotMode.Build, [ready], [], canStart: false).ShouldBeEmpty();
        // The Thorough engine codes on the servers, computer or not.
        AutopilotPlanner.Decide(AutopilotMode.Build, [], [Red(1) with { HasComputer = false, CodesOnServer = true }]).ShouldHaveSingleItem();
    }

    [Fact]
    public void WaitsForComputer_CountsWorkNoSlotIsFreeFor_AndChangesWaitingForReview()
    {
        PlanTicket ready = new(1, true, true, 1, [], false);
        PlanTask Running(int n) => new(Guid.NewGuid(), n, "Running", [], 0);
        var review = new PlanTask(Guid.NewGuid(), 9, "Done", [new PlanChange(Guid.NewGuid(), 29, PrChecksState.Passed, null, Review: ChangeReview.NotReviewed)], 0) { HasComputer = false };
        bool Waits(bool canStart, IReadOnlyList<PlanTicket> tickets, params PlanTask[] tasks) =>
            AutopilotPlanner.WaitsForComputer(AutopilotMode.Build, tickets, tasks, AutopilotLimits.Default, canStart);

        Waits(false, [ready], Running(7), Running(8)).ShouldBeTrue();
        Waits(true, [ready], Running(7), Running(8)).ShouldBeFalse();   // waits for a slot, not for a computer
        Waits(true, [], review).ShouldBeTrue();
        Waits(true, [], review with { CodesOnServer = true }).ShouldBeTrue();   // its review still needs one
        Waits(false, [], Running(7)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(NoRunner, true)]
    [InlineData("No paired runner connected for member 'u1' in tenant 't1'.", true)]
    [InlineData(ComputerWait.CutShort, true)]
    [InlineData("Tests failed: expected 'No remote dev runner connected' in the log", false)]   // a run that did happen quotes it
    [InlineData("error CS1002: ; expected", false)]
    [InlineData(null, false)]
    public void IsOfflineComputer_OnlyTheTransportsOwnError(string? error, bool expected) => TaskFailure.IsOfflineComputer(error).ShouldBe(expected);

    // ── Whole passes ──

    [Fact]
    public async Task Pass_NoComputer_StartsNoTicket_SaysSoOnce_ThenStartsItWhenTheComputerIsBack()
    {
        Ticket(125);

        (await Pass(connected: false)).ShouldBeEmpty();
        (await Pass(connected: false)).ShouldBeEmpty();

        (await Tasks.ListForTenantAsync(Tenant)).ShouldBeEmpty();
        Computers.IsWaiting(Board.Id).ShouldBeTrue();
        (await Log()).ShouldBe([ComputerWait.Sentence]);

        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(125);
        (await Tasks.ListForTenantAsync(Tenant)).ShouldHaveSingleItem().RunOnMachine.ShouldBeTrue();
        Computers.IsWaiting(Board.Id).ShouldBeFalse();
        (await Log()).ShouldContain(ComputerWait.Back);
    }

    [Fact]
    public async Task Pass_ARunThatFoundNoComputer_ResumesByRuleOnceItIsBack()
    {
        Ticket(125);
        await Task(125, "Failed", NoRunner);

        (await Pass(connected: false)).ShouldBeEmpty();
        Computers.IsWaiting(Board.Id).ShouldBeTrue();

        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.ResumeTask>().IssueNumber.ShouldBe(125);
    }

    // The Board lets a person start the ticket again; the old attempt must not start next to it.
    [Fact]
    public async Task Pass_AnOlderAttempt_IsNotResumedNextToANewerOne()
    {
        Ticket(125);
        await Task(125, "Failed", NoRunner, daysAgo: 2);
        await Task(125, "Blocked", "needs a person");

        (await Pass(connected: true)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pass_TheTicketIsClosedMeanwhile_TheCutShortTaskIsNotResumed()
    {
        await Pass(connected: false);   // the look at stopped tasks was just now, so only the resume rule sees the closed ticket
        Ticket(90, open: false);
        var id = await Task(90, "Failed", NoRunner);

        (await Pass(connected: true)).ShouldBeEmpty();

        (await Read(id)).Task.Status.ShouldBe("Failed");
    }

    // ── A team: each task runs on its own member's computer ──

    public static TheoryData<string> Deciders => [AutopilotSettings.Rules, "Orchestrator agent"];

    [Theory]
    [MemberData(nameof(Deciders))]
    public async Task Pass_AColleaguesTasksWithoutTheirComputer_DoNotHoldUpTheBoard(string decidedBy)
    {
        DecidedBy = decidedBy;
        Ticket(1);
        Ticket(2);
        Ticket(3);
        Ticket(4);
        await Task(1, "Failed", NoRunner, member: Colleague);   // two of them: enough to fill both slots
        await Task(4, "Failed", NoRunner, member: Colleague);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(3);
        Computers.IsWaiting(Board.Id).ShouldBeTrue();   // the colleague's work does wait, and the Board says so

        (await Pass(Member, Colleague)).OfType<AutopilotAction.ResumeTask>().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Pass_TheColleagueIsBack_TheAgentIsAskedAboutTheirChange()
    {
        DecidedBy = "Orchestrator agent";
        Ticket(2);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldBeEmpty();
        (await Pass(Member, Colleague)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(2);
    }

    [Fact]
    public async Task Pass_TheAutopilotMemberIsAway_AColleaguesChangeIsStillReviewed()
    {
        Ticket(2);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Passed);

        (await Pass(Colleague)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.RunReview>().IssueNumber.ShouldBe(2);
    }

    // The agent reads the board for a while on the computer: when that one goes meanwhile, its answer must not count as done.
    [Fact]
    public async Task Pass_TheComputerGoesWhileTheAgentDecides_TheMoveIsMadeOnceItIsBack()
    {
        DecidedBy = "Orchestrator agent";
        Ticket(3);
        WhileDeciding = Online.Clear;

        (await Pass(Member)).ShouldBeEmpty();
        (await Tasks.ListForTenantAsync(Tenant)).ShouldBeEmpty();

        WhileDeciding = null;
        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(3);
        Briefs.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Pass_ABlockedTaskWithoutItsComputer_IsNotGivenToTheAgentToRetry()
    {
        DecidedBy = "Orchestrator agent";
        Ticket(1);
        Ticket(3);
        var id = await Task(1, "Blocked", "needs a person", member: Colleague);

        await Pass(Member);

        Briefs.ShouldHaveSingleItem().Stuck.ShouldBeEmpty();
        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Blocked"), t => t.FixRounds.ShouldBe(0));
    }

    // The computer goes between the last check and the run: the round is given back, so the board looks as before — the agent
    // must be asked again all the same.
    [Fact]
    public async Task Pass_AFixThatFoundNoComputer_IsSentAgainOnceItIsBack()
    {
        DecidedBy = "Orchestrator agent";
        Ticket(2);
        var id = await Task(2, "Done", pr: 22);
        PullRequest(22, PrChecksState.Failed);
        var repo = (await Read(id)).Repo;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo.Id, false, "o", "r", "", "", NoRunner)], null));

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>();
        for (var i = 0; i < 100 && (await Read(id)).Task is not { Status: "Done", FixRounds: 0 }; i++) { await System.Threading.Tasks.Task.Delay(50); }
        await Pass();

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(2);
    }

    [Theory]
    [MemberData(nameof(Deciders))]
    public async Task Pass_AColleaguesTaskOutOfFixRounds_GoesToAPerson_EvenWhileTheyAreAway(string decidedBy)
    {
        DecidedBy = decidedBy;
        Ticket(2);
        var id = await Task(2, "Done", pr: 22, member: Colleague, fixRounds: AutopilotLimits.Default.MaxFixRounds);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.NeedsPerson>().IssueNumber.ShouldBe(2);

        (await Read(id)).Task.Status.ShouldBe("Blocked");
        (await Pass(Member)).ShouldBeEmpty();
    }

    // The Thorough engine runs on the servers: a restart cuts it short, a missing computer doesn't.
    [Fact]
    public async Task Pass_AThoroughTaskCutShortByARestart_StartsAgain_WithoutAnyComputer()
    {
        Ticket(5);
        await Task(5, "Running", repoStatus: "Pending", brain: "Quality");

        await Pass(connected: false);
        await Pass(connected: false);

        (await Log()).ShouldContain("#5 was cut short by a restart — started it again.");
        Computers.IsWaiting(Board.Id).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoardTicketSteps_ComputerAway_LooksAtTheAutopilotMembersComputer(bool online)
    {
        _ = Orchestrator();
        if (online) { Online.Add(Member); }
        Online.Add(Colleague);
        var steps = new BoardTicketSteps(null!, Services!.GetRequiredService<IServiceScopeFactory>(), Board, "token", null, Broker);

        steps.ComputerAway(new TicketFlow(Tenant, Board.Id, Guid.NewGuid(), 1, true)).ShouldBe(!online);
    }

    // Cut short by a server restart while the computer is away: it must not stay "Working" for good.
    [Fact]
    public async Task Pass_AnOrphanWithoutItsComputer_IsMarked_AndGoesOnWhenItIsBack()
    {
        Ticket(125);
        var id = await Task(125, "Running", repoStatus: "Pending");

        await Pass(connected: false);
        await Pass(connected: false);   // the second look: nothing runs it here

        var (task, repo) = await Read(id);
        task.Status.ShouldBe("Failed");
        repo.Error.ShouldBe(ComputerWait.CutShort);
        TaskFailure.Explain(repo.Error)!.Kind.ShouldBe("computer-offline");   // the Board's card says what to do
        Computers.IsWaiting(Board.Id).ShouldBeTrue();
        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.ResumeTask>();
    }

    [Fact]
    public async Task Pass_AStoppedTaskWhosePullRequestAPersonMerged_IsMerged()
    {
        Ticket(205);
        var id = await Task(205, "Blocked", "open requests", pr: 207);
        Prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 207, Arg.Any<CancellationToken>()).Returns(PrState.Merged);

        await Pass(connected: false);

        (await Read(id)).Task.Status.ShouldBe("Merged");
        (await Log()).ShouldContain("#205 is done: PR #207 was merged outside Autopilot.");
    }

    // The computer went away between the decision and the run: the change request never ran, so it costs nothing and the
    // findings it was about are still there for the next time.
    [Fact]
    public async Task AskForChanges_ComputerGone_GivesTheRoundBack_AndKeepsTheFindings()
    {
        var id = await Task(125, "Done", "- Viewer.tsx:42: off-by-one", pr: 238, repoStatus: "ChangesRequested");
        var repo = (await Read(id)).Repo;
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo.Id, false, "o", "r", "", "", NoRunner)], null));
        Prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 238, Arg.Any<CancellationToken>()).Returns(PrState.Open);
        var tasks = new BoardTaskService(Services!.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ISessionRunFeed>(), new TaskStopRegistry(), Options.Create(new PipelineOptions()));

        var run = await tasks.BeginStartAsync(Tenant, id, "Fix the off-by-one.");
        await run.Completion;

        var (task, after) = await Read(id);
        task.FixRounds.ShouldBe(0);
        task.Status.ShouldBe("Done");
        (after.Status, after.Error, after.PrUrl).ShouldBe(("ChangesRequested", "- Viewer.tsx:42: off-by-one", "https://github.com/o/r/pull/238"));
    }
}
