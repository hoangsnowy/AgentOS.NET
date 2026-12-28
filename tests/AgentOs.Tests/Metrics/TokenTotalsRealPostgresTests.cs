// REAL-POSTGRES — Insights adds a tenant's tokens up in SQL. The sums were cast to int, so a tenant past 2,147,483,647
// input tokens (agentic runs re-read their context every turn; the lab reached 80% of it in ten weeks) would have got
// "integer out of range" instead of a page. Only real Postgres shows it: the in-memory provider never runs that SQL.
// Creates a throwaway database on the given server and drops it afterwards — zero residue on a shared stack.
//   Gate: RUN_AGENTOS_E2E_REAL=true and AGENTOS_PG_CONN (a user that may CREATE DATABASE — the dev/lab superuser).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Persistence.Repositories;
using AgentOs.SharedKernel.Identity;
using AgentOs.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Metrics;

public sealed class TokenTotalsRealPostgresTests
{
    private static string? ServerConnection =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_AGENTOS_E2E_REAL"), "true", StringComparison.OrdinalIgnoreCase)
            ? Environment.GetEnvironmentVariable("AGENTOS_PG_CONN")
            : null;

    [Fact]
    public async Task CostSummary_OnRealPostgres_AddsUpMoreThanTwoBillionTokens_AndEachModelsOwn()
    {
        var server = ServerConnection ?? string.Empty;
        if (server.Length == 0) { Assert.Skip("RUN_AGENTOS_E2E_REAL + AGENTOS_PG_CONN required."); }

        var database = "agentos_totals_" + Guid.NewGuid().ToString("N")[..12];
        var admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
        var cs = new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = false }.ConnectionString;
        await Exec(admin, $"CREATE DATABASE \"{database}\"");
        try
        {
            var options = new DbContextOptionsBuilder<PipelineDbContext>()
                .UseNpgsql(cs, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory", schema: "pipeline")).Options;
            var now = DateTimeOffset.UtcNow;
            LlmCallRecord call = new("Coding", "claude-opus-5-6", "RemoteAgent", 2_000_000_000, 1_500_000_000, 1_900_000_000, 50_000_000, 0,
                0m, TimeSpan.FromMinutes(20), true, null, now);
            await using (var db = new PipelineDbContext(options, new Tenant("tenant-a")))
            {
                await db.Database.MigrateAsync();
                var repo = new PipelineRunRepository(db, new Tenant("tenant-a"));
                await repo.SaveAgentRunAsync(new AgentRunRecord(Guid.NewGuid(), "Coding · #1", "Coding", true, now, now, [call]), "tenant-a");
                await repo.SaveAgentRunAsync(new AgentRunRecord(Guid.NewGuid(), "Coding · #2", "Coding", true, now, now, [call]), "tenant-a");
            }

            await using (var db = new PipelineDbContext(options, new Tenant("tenant-b")))
            {
                await new PipelineRunRepository(db, new Tenant("tenant-b")).SaveAgentRunAsync(new AgentRunRecord(Guid.NewGuid(), "Coding · #15", "Coding",
                    true, now, now, [AgentRunMetricsTests.TwoModels(now), AgentRunMetricsTests.OneModel(now)]), "tenant-b");
            }

            await using var read = new PipelineDbContext(options, new Tenant("x"));
            var dapper = new PipelineRunRepository(read, new Tenant("x"), new NpgsqlConnectionFactory(cs));
            // The per-model split is unpacked in SQL here and in C# in the in-memory path: both must say the same.
            AgentRunMetricsTests.ShouldCountEachModel(await dapper.GetCostSummaryForTenantAsync("tenant-b"));
            (await dapper.GetCostSummaryForTenantAsync("tenant-b", now.AddMinutes(5))).CallCount.ShouldBe(0);

            var sum = await dapper.GetCostSummaryForTenantAsync("tenant-a");

            sum.TotalTokensIn.ShouldBe(4_000_000_000L);
            sum.TotalTokensOut.ShouldBe(3_000_000_000L);
            sum.TotalCacheReadTokens.ShouldBe(3_800_000_000L);
            IReadOnlyList<CostBucket>[] breakdowns = [sum.ByAgent, sum.ByProvider, sum.ByModel, sum.ByDay];
            foreach (var bucket in breakdowns.Select(b => b.ShouldHaveSingleItem()))
            {
                bucket.TokensIn.ShouldBe(4_000_000_000L);
                bucket.TokensOut.ShouldBe(3_000_000_000L);
                bucket.Calls.ShouldBe(2);
            }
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
        public IReadOnlyList<string> Roles { get; } = ["admin"];
        public bool IsAuthenticated => true;
        public bool IsAdmin => true;
    }
}
