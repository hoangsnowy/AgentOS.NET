// Autopilot and a member's computer that isn't connected: what waits, what goes on, what is said, and that a run which
// found no computer is picked up again without costing the ticket a fix round.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Orchestration;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class ComputerWaitTests
{
    private const string NoRunner = "LLM call failed: No remote dev runner connected for you. Register a runner (POST /runners), start the AgentOS.NET remote agent";

    private static readonly IReadOnlySet<Guid> NoTasks = new HashSet<Guid>();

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

    [Fact]
    public void Observe_NothingLeftToHold_EndsSilently_WhileTheComputerIsStillAway()
    {
        var wait = new ComputerWait();
        var board = Guid.NewGuid();
        wait.Observe(board, waits: true, connected: false);

        wait.Observe(board, waits: false, connected: false).ShouldBeNull();
        wait.IsWaiting(board).ShouldBeFalse();
    }

    [Theory]
    [InlineData("RemoteAgent", "Claude", true)]     // forced for every agent
    [InlineData("Claude", "RemoteAgent", false)]    // the forced provider wins over the profile
    [InlineData(null, "RemoteAgent", true)]
    [InlineData("", "remoteagent", true)]
    [InlineData(null, "Claude", false)]
    public async Task CodingNeedsComputer_FollowsTheProviderTheRunWillUse(string? force, string profile, bool expected)
    {
        var settings = Substitute.For<ISettings>();
        settings.GetAsync(AppConfigKeys.LlmForceProvider, "t", Arg.Any<CancellationToken>())
            .Returns(new SettingValue(force, force is null ? SettingSource.Default : SettingSource.Tenant));
        var profiles = Substitute.For<IAgentProfiles>();
        profiles.ResolveAsync(AgentRoles.IssueWork, Arg.Any<AgentOptions>(), Arg.Any<CancellationToken>()).Returns(new AgentOptions { Provider = profile });

        (await ComputerWait.CodingNeedsComputerAsync(settings, profiles, "t")).ShouldBe(expected);
    }

    [Fact]
    public void WithoutComputer_HoldsEveryAgentRun_AndLetsMergesGoOn()
    {
        var task = Guid.NewGuid();
        AutopilotAction[] picked =
        [
            new AutopilotAction.Merge(task, 1, Guid.NewGuid(), 11, "merge"),
            new AutopilotAction.UpdateBranch(task, 2, Guid.NewGuid(), 12, "update"),
            new AutopilotAction.NeedsPerson(Guid.NewGuid(), 3, "why", "stopped"),
            new AutopilotAction.StartTicket(4, "start"),
            new AutopilotAction.FixChecks(Guid.NewGuid(), 5, "red", 1, "fix"),
            new AutopilotAction.ResumeTask(Guid.NewGuid(), 6, "resume"),
        ];

        AutopilotPlanner.WithoutComputer(picked, codingNeedsComputer: true, NoTasks).Select(a => a.Why).ShouldBe(["merge", "update", "stopped"]);
    }

    // The team's agents run on the servers, but this task was started on the member's computer.
    [Fact]
    public void WithoutComputer_ServerAgents_HoldsOnlyTheTasksThatRunOnTheComputer()
    {
        var mine = Guid.NewGuid();
        AutopilotAction[] picked =
        [
            new AutopilotAction.FixChecks(mine, 1, "red", 1, "on the computer"),
            new AutopilotAction.FixChecks(Guid.NewGuid(), 2, "red", 1, "on the servers"),
            new AutopilotAction.StartTicket(3, "start"),
        ];

        AutopilotPlanner.WithoutComputer(picked, codingNeedsComputer: false, new HashSet<Guid> { mine }).Select(a => a.Why)
            .ShouldBe(["on the servers", "start"]);
    }

    [Fact]
    public void Decide_ARunThatFoundNoComputer_ResumesFirst_WithoutAFixRound()
    {
        var cut = new PlanTask(Guid.NewGuid(), 125, "Failed", [], FixRounds: 2) { CutShortByOfflineComputer = true };

        var actions = AutopilotPlanner.Decide(AutopilotMode.Build, [new PlanTicket(1, true, true, 1, [], false)], [cut]);

        var resume = actions[0].ShouldBeOfType<AutopilotAction.ResumeTask>();
        resume.IssueNumber.ShouldBe(125);
        resume.AfterOfflineComputer.ShouldBeTrue();
        resume.Why.ShouldBe("Picked #125 up again — your computer is connected again (no fix round used).");
        actions.OfType<AutopilotAction.FixChecks>().ShouldBeEmpty();
    }

    [Fact]
    public void CutShortByOfflineComputer_ReadsTheStoredErrors()
    {
        var session = new RemoteSessionEntity { Id = Guid.NewGuid(), Status = "Failed" };
        ILookup<Guid, SessionRepoEntity> Repo(string error, string status = "Failed") =>
            new[] { new SessionRepoEntity { SessionId = session.Id, Status = status, Error = error } }.ToLookup(r => r.SessionId);

        ProjectOrchestrator.CutShortByOfflineComputer(session, Repo(NoRunner)).ShouldBeTrue();
        ProjectOrchestrator.CutShortByOfflineComputer(session, Repo("error CS1002: ; expected")).ShouldBeFalse();
        ProjectOrchestrator.CutShortByOfflineComputer(session, Repo(NoRunner, "Done")).ShouldBeFalse();   // an old error of a repo that went on
        ProjectOrchestrator.CutShortByOfflineComputer(new RemoteSessionEntity { Id = session.Id, Error = NoRunner },
            Array.Empty<SessionRepoEntity>().ToLookup(r => r.SessionId)).ShouldBeTrue();
        TaskFailure.IsOfflineComputer(null).ShouldBeFalse();
    }
}
