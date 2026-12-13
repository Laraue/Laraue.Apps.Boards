using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laraue.Apps.Boards.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class GrantOwnersFullAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Some owners of team organizations ended up without administrative access (for example,
            // ManageAttributes was off). Give every current owner of a non-personal organization all the
            // administrative permissions. 127 = AdminAccessLevel.All.
            migrationBuilder.Sql(
                """
                UPDATE organization_users AS ou
                SET admin_access_level = 127
                FROM organizations AS o
                WHERE o.id = ou.organization_id
                  AND o.owner_id = ou.user_id
                  AND o.type <> 1
                  AND ou.left_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The previous permissions are not kept, so there is nothing to restore.
        }
    }
}
