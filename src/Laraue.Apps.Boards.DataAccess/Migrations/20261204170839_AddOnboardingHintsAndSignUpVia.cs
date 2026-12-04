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

            migrationBuilder.AddColumn<int>(
                name: "onboarding_hint",
                table: "issues",
                type: "integer",
                nullable: true);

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
            migrationBuilder.DropColumn(
                name: "sign_up_via",
                table: "users");

            migrationBuilder.DropColumn(
                name: "onboarding_hint",
                table: "issues");
        }
    }
}
