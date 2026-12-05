using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Laraue.Apps.Boards.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class RemoveCodingAgent : Migration
    {
        /// <summary>
        /// Removes the coding agent's traces from the data kept (BRD-381), before its tables go: revokes the keys
        /// issued by agent sign-in (only <c>agent_sign_in_requests</c> tells them apart), turns issues created by an
        /// agent (<c>created_via</c> 3) into MCP ones (2), and deletes the agent run history (<c>property_type</c> 8) -
        /// first the entries holding nothing else, whose items go by cascade, then any items left. The deleted history
        /// can't be restored. Public for the test that runs it on seeded data.
        /// </summary>
        public const string DataCleanupSql = @"
update api_keys
set revoked_at = now()
where revoked_at is null
    and id in (select api_key_id from agent_sign_in_requests where api_key_id is not null);

update issues set created_via = 2 where created_via = 3;

delete from organization_logs l
where exists (
        select 1 from organization_log_items i
        where i.organization_log_id = l.id and i.property_type = 8)
    and not exists (
        select 1 from organization_log_items i
        where i.organization_log_id = l.id and i.property_type <> 8);

delete from organization_log_items where property_type = 8;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DataCleanupSql);

            migrationBuilder.DropTable(
                name: "agent_sign_in_requests");

            migrationBuilder.DropTable(
                name: "issue_agent_runs");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_sign_in_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    api_key_id = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_id = table.Column<long>(type: "bigint", nullable: true),
                    replaces_api_key_id = table.Column<Guid>(type: "uuid", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    client_name = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    device_code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_polled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    machine_name = table.Column<string>(type: "character varying(37)", maxLength: 37, nullable: false),
                    state = table.Column<int>(type: "integer", nullable: false),
                    user_code = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_sign_in_requests", x => x.id);
                    table.ForeignKey(
                        name: "fk_agent_sign_in_requests_api_keys_api_key_id",
                        column: x => x.api_key_id,
                        principalTable: "api_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_agent_sign_in_requests_api_keys_replaces_api_key_id",
                        column: x => x.replaces_api_key_id,
                        principalTable: "api_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_agent_sign_in_requests_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "fk_agent_sign_in_requests_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "issue_agent_runs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    claimed_by_api_key_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    issue_id = table.Column<long>(type: "bigint", nullable: false),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    failure_reason = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    state = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_issue_agent_runs", x => x.id);
                    table.ForeignKey(
                        name: "fk_issue_agent_runs_api_keys_claimed_by_api_key_id",
                        column: x => x.claimed_by_api_key_id,
                        principalTable: "api_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_issue_agent_runs_issues_issue_id",
                        column: x => x.issue_id,
                        principalTable: "issues",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_issue_agent_runs_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_api_key_id",
                table: "agent_sign_in_requests",
                column: "api_key_id");

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_device_code_hash",
                table: "agent_sign_in_requests",
                column: "device_code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_organization_id",
                table: "agent_sign_in_requests",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_replaces_api_key_id",
                table: "agent_sign_in_requests",
                column: "replaces_api_key_id");

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_user_code",
                table: "agent_sign_in_requests",
                column: "user_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_agent_sign_in_requests_user_id",
                table: "agent_sign_in_requests",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_issue_agent_runs_claimed_by_api_key_id",
                table: "issue_agent_runs",
                column: "claimed_by_api_key_id");

            migrationBuilder.CreateIndex(
                name: "ix_issue_agent_runs_created_by_user_id",
                table: "issue_agent_runs",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_issue_agent_runs_issue_id_id",
                table: "issue_agent_runs",
                columns: new[] { "issue_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_issue_agent_runs_issue_id_open",
                table: "issue_agent_runs",
                column: "issue_id",
                unique: true,
                filter: "state IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_issue_agent_runs_state",
                table: "issue_agent_runs",
                column: "state");
        }
    }
}
