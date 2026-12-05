using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laraue.Apps.Boards.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class AddOnboardingHintsAndSignUpVia : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "sign_up_via",
                table: "users",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "issue_onboarding_hints",
                columns: table => new
                {
                    issue_id = table.Column<long>(type: "bigint", nullable: false),
                    hint = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_issue_onboarding_hints", x => x.issue_id);
                    table.ForeignKey(
                        name: "fk_issue_onboarding_hints_issues_issue_id",
                        column: x => x.issue_id,
                        principalTable: "issues",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // BRD-398 removes the setup window: sign-up creates the "Getting started" board instead. Organizations whose
            // owner never finished the window are marked as set up at their creation, like AddOrganizationSetup did
            // for the ones from before BRD-293, so the funnel's setup_completed step doesn't count them and their data
            // stays as it is.
            migrationBuilder.Sql(
                """
                UPDATE organizations
                SET setup_completed_at = created_at
                WHERE setup_completed_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "issue_onboarding_hints");

            migrationBuilder.DropColumn(
                name: "sign_up_via",
                table: "users");
        }
    }
}
