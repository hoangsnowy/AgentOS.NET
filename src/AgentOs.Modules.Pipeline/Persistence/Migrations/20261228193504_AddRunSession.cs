using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentOs.Modules.Pipeline.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261228193504_AddRunSession : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "SessionId",
            schema: "pipeline",
            table: "pipeline_runs",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_pipeline_runs_TenantId_SessionId",
            schema: "pipeline",
            table: "pipeline_runs",
            columns: new[] { "TenantId", "SessionId" },
            filter: "\"SessionId\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_pipeline_runs_TenantId_SessionId",
            schema: "pipeline",
            table: "pipeline_runs");

        migrationBuilder.DropColumn(
            name: "SessionId",
            schema: "pipeline",
            table: "pipeline_runs");
    }
}
