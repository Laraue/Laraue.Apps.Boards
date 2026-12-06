using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Laraue.Apps.Boards.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class TelegramMessageAttachmentSetNull : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_telegram_messages_attachments_attachment_id",
                table: "telegram_messages");

            migrationBuilder.AddForeignKey(
                name: "fk_telegram_messages_attachments_attachment_id",
                table: "telegram_messages",
                column: "attachment_id",
                principalTable: "attachments",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_telegram_messages_attachments_attachment_id",
                table: "telegram_messages");

            migrationBuilder.AddForeignKey(
                name: "fk_telegram_messages_attachments_attachment_id",
                table: "telegram_messages",
                column: "attachment_id",
                principalTable: "attachments",
                principalColumn: "id");
        }
    }
}
