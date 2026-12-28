// Which model gets tickets through: a task's result from the Sessions module, its coding work from the Pipeline module, and
// the join. The two queries run against both the in-memory provider and, when a server is given, real Postgres (their
// grouping and COALESCE are translated to SQL there).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Domain.Pipeline;
using AgentOs.Domain.Sessions;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Persistence.Repositories;
using AgentOs.Modules.Pipeline.Pipeline;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Sessions.Persistence.Repositories;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Services;
using AgentOs.Web.Services.BoardTasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Metrics;

public sealed class ModelComparisonTests
{
    private const string Opus = "claude-opus-5-6";
    private const string Sonnet = "claude-sonnet-5-6";

    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), D = Guid.NewGuid();

    private static AgentTaskWork Work(Guid task, string model, long output, double minutes = 10) => new(task, model, output, minutes * 60_000);

    [Fact]
    public void From_ComparesTheModels_PerMergedTask()
    {
        var c = ModelComparison.From(
            [new(A, 0, true), new(B, 3, true), new(C, 5, false), new(D, 1, true)],
            [Work(A, Opus, 10_000, 20), Work(B, Opus, 30_000, 40), Work(C, Opus, 900_000, 900), Work(D, Sonnet, 8_000, 5)]);

        c.Unrecorded.ShouldBe(0);
        c.Models.ShouldBe([
            // The stuck task is counted, but its endless attempts don't distort what a merge costs.
            new ModelDelivery(Opus, 2, 1, 1.5, 1, 20_000, 30),
            new ModelDelivery(Sonnet, 1, 0, 1, 0, 8_000, 5),
        ]);
    }

    [Fact]
    public void From_ATaskOnTwoModels_CountsOnce_ForTheOneThatWroteMost_WithAllItsWork()
    {
        var row = ModelComparison.From([new(A, 1, true)], [Work(A, Sonnet, 1_000, 5), Work(A, Opus, 9_000, 15)]).Models.ShouldHaveSingleItem();

        row.ShouldBe(new ModelDelivery(Opus, 1, 0, 1, 0, 10_000, 20));
    }

    [Fact]
    public void From_TasksWithoutARecordedModel_AreLeftOut_AndCounted()
    {
        var c = ModelComparison.From([new(A, 0, true), new(B, 0, true), new(C, 0, true)],
            [Work(A, "computer-default", 5_000), Work(B, "", 5_000)]);

        c.Models.ShouldBeEmpty();
        c.Unrecorded.ShouldBe(3);
        // A recorded model beats an unrecorded run of the same task.
        ModelComparison.From([new(A, 0, true)], [Work(A, "computer-default", 5_000), Work(A, Opus, 10)]).Models.ShouldHaveSingleItem().Model.ShouldBe(Opus);
        ModelComparison.From([], []).ShouldSatisfyAllConditions(x => x.Models.ShouldBeEmpty(), x => x.Unrecorded.ShouldBe(0));
    }

    [Fact]
    public void From_OnlyStuckTasks_HasNoAverages() =>
        ModelComparison.From([new(A, 4, false)], [Work(A, Opus, 5_000)]).Models.ShouldBe([new ModelDelivery(Opus, 0, 0, 0, 1, 0, 0)]);

    // The link the comparison stands on: the Board stores each agent run with the task it worked on.
    [Fact]
    public async Task Board_StoresARun_WithItsTask()
    {
        var runs = Substitute.For<IPipelineRunRepository>();
        AgentRunRecord? stored = null;
        await runs.SaveAgentRunAsync(Arg.Do<AgentRunRecord>(r => stored = r), "t1", Arg.Any<CancellationToken>());
        using var services = new ServiceCollection().AddSingleton(runs).BuildServiceProvider();
        var board = new BoardTaskService(services.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ISessionRunFeed>(), new TaskStopRegistry(),
            Options.Create(new PipelineOptions()));

        await board.RecordedAsync("t1", new RemoteSessionEntity { Id = A, TenantId = "t1", MemberUserId = "u1", IssueNumber = 7, Title = "x" }, AgentRoles.IssueWork, () =>
        {
            LlmCallScope.Current!.Add(Call(Opus, 5));
            return Task.CompletedTask;
        });

        stored.ShouldNotBeNull().SessionId.ShouldBe(A);
    }

    // ── The two queries ────────────────────────────────────────────────────────────────────────

    private static LlmCallRecord Call(string model, int output, bool ok = true) =>
        new(AgentRoles.IssueWork, model, "RemoteAgent", 100, output, 0, 0, 0, 0m, TimeSpan.FromMinutes(10), ok, ok ? null : "x", DateTimeOffset.UtcNow);

    private static AgentRunRecord Run(Guid? task, string agent, params LlmCallRecord[] calls) =>
        new(Guid.NewGuid(), "Coding · #1", agent, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, calls) { SessionId = task };

    private static async Task CheckWorkAsync(DbContextOptions<PipelineDbContext> options)
    {
        await using var db = new PipelineDbContext(options, new Tenant("t1"));
        var repo = new PipelineRunRepository(db, new Tenant("t1"));
        await repo.SaveAgentRunAsync(Run(A, AgentRoles.IssueWork, Call(Opus, 2_000_000_000), Call(Sonnet, 7)), "t1");
        await repo.SaveAgentRunAsync(Run(A, AgentRoles.IssueWork, Call(Opus, 2_000_000_000), Call(Opus, 999, ok: false)), "t1");   // a fix round; a failed call
        await repo.SaveAgentRunAsync(Run(A, AgentRoles.Reviewer, Call(Sonnet, 5) with { AgentRole = AgentRoles.Reviewer }), "t1");
        await repo.SaveAgentRunAsync(Run(B, AgentRoles.IssueWork, Call(Opus, 3)), "t1");   // not asked for
        await repo.SaveAgentRunAsync(Run(null, AgentRoles.IssueWork, Call(Opus, 3)), "t1");   // belongs to no task
        await repo.SaveAgentRunAsync(Run(A, AgentRoles.IssueWork, Call(Opus, 11)), "t2");   // another tenant's

        var work = await repo.GetAgentWorkForTenantAsync("t1", AgentRoles.IssueWork, [A, C]);

        work.OrderBy(w => w.Model).ShouldBe([new(A, Opus, 4_000_000_000, 1_200_000), new(A, Sonnet, 7, 600_000)]);
        (await repo.GetAgentWorkForTenantAsync("t1", AgentRoles.IssueWork, [])).ShouldBeEmpty();
        (await repo.GetAgentWorkForTenantAsync("t3", AgentRoles.IssueWork, [A])).ShouldBeEmpty();
    }

    private static async Task CheckOutcomesAsync(DbContextOptions<SessionsDbContext> options)
    {
        var now = DateTimeOffset.UtcNow;
        RemoteSessionEntity Task(Guid id, string status, int rounds, int daysAgo, int? mergedDaysAgo = null, int? blockedDaysAgo = null, string tenant = "t1") => new()
        {
            Id = id, TenantId = tenant, Title = "#1", Status = status, FixRounds = rounds, CreatedAtUtc = now.AddDays(-daysAgo),
            MergedAtUtc = mergedDaysAgo is { } m ? now.AddDays(-m) : null, BlockedAtUtc = blockedDaysAgo is { } b ? now.AddDays(-b) : null,
        };
        var old = Guid.NewGuid();
        await using var db = new SessionsDbContext(options);
        db.Sessions.AddRange(
            Task(A, "Merged", 2, daysAgo: 9, mergedDaysAgo: 1, blockedDaysAgo: 8),   // was stuck once, then merged
            Task(B, "Blocked", 3, daysAgo: 60, blockedDaysAgo: 2),
            Task(C, "Failed", 0, daysAgo: 3),
            Task(old, "Merged", 0, daysAgo: 60, mergedDaysAgo: 50),
            Task(D, "Running", 1, daysAgo: 1),
            Task(Guid.NewGuid(), "Merged", 0, daysAgo: 1),   // merged before merges were dated
            Task(Guid.NewGuid(), "Merged", 0, daysAgo: 1, mergedDaysAgo: 1, tenant: "t2"));
        await db.SaveChangesAsync();
        var repo = new SessionRepository(db, new Tenant("t1"));

        (await repo.ListOutcomesForTenantAsync("t1", now.AddDays(-7))).ShouldBe([new(A, 2, true), new(B, 3, false), new(C, 0, false)], ignoreOrder: true);
        (await repo.ListOutcomesForTenantAsync("t1")).ShouldBe([new(A, 2, true), new(B, 3, false), new(C, 0, false), new(old, 0, true)], ignoreOrder: true);
    }

    [Fact]
    public async Task Queries_InMemory()
    {
        await CheckWorkAsync(new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"cmp-{Guid.NewGuid()}").Options);
        await CheckOutcomesAsync(new DbContextOptionsBuilder<SessionsDbContext>().UseInMemoryDatabase($"cmp-{Guid.NewGuid()}").Options);
    }

    // Gate: RUN_AGENTOS_E2E_REAL=true and AGENTOS_PG_CONN (a user that may CREATE DATABASE). A throwaway database, dropped after.
    [Fact]
    public async Task Queries_OnRealPostgres()
    {
        var server = string.Equals(Environment.GetEnvironmentVariable("RUN_AGENTOS_E2E_REAL"), "true", StringComparison.OrdinalIgnoreCase)
            ? Environment.GetEnvironmentVariable("AGENTOS_PG_CONN") ?? string.Empty
            : string.Empty;
        if (server.Length == 0) { Assert.Skip("RUN_AGENTOS_E2E_REAL + AGENTOS_PG_CONN required."); }

        var database = "agentos_compare_" + Guid.NewGuid().ToString("N")[..12];
        var admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
        var cs = new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = false }.ConnectionString;
        await Exec(admin, $"CREATE DATABASE \"{database}\"");
        try
        {
            var pipeline = new DbContextOptionsBuilder<PipelineDbContext>()
                .UseNpgsql(cs, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory", schema: "pipeline")).Options;
            var sessions = new DbContextOptionsBuilder<SessionsDbContext>()
                .UseNpgsql(cs, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory", schema: "sessions")).Options;
            await using (var db = new PipelineDbContext(pipeline, new Tenant("t1"))) { await db.Database.MigrateAsync(); }
            await using (var db = new SessionsDbContext(sessions)) { await db.Database.MigrateAsync(); }

            await CheckWorkAsync(pipeline);
            await CheckOutcomesAsync(sessions);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Exec(admin, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }
    }

    private static async Task Exec(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Tenant(string id) : ITenantContext
    {
        public string TenantId { get; } = id;
        public string? UserId => "u";
        public string? UserName => "u";
        public IReadOnlyList<string> Roles { get; } = [];
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }
}
