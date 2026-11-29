using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laraue.Apps.Boards.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizationSetupDemoDataAdded : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "setup_demo_data_added",
                table: "organizations",
                type: "boolean",
                nullable: true);

            // Organizations that went through the setup window (setup_completed_at > created_at; older ones were
            // marked as set up at creation by AddOrganizationSetup). The window adds its demo issues through the web
            // API right before it completes, so a web issue created up to the completion means demo data was added -
            // the rule the funnel's first_issue step uses to leave them out. Deleted issues still count.
            migrationBuilder.Sql(
                """
                UPDATE organizations o
                SET setup_demo_data_added = EXISTS (
                    SELECT 1
                    FROM issues i
                    JOIN statuses st ON st.id = i.status_id
                    JOIN epics e ON e.id = st.epic_id
                    JOIN spaces sp ON sp.id = e.space_id
                    WHERE sp.organization_id = o.id
                      AND i.created_via = 0
                      AND i.created_at <= o.setup_completed_at)
                WHERE o.setup_completed_at IS NOT NULL
                  AND o.setup_completed_at > o.created_at;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "setup_demo_data_added",
                table: "organizations");
        }
    }
}
