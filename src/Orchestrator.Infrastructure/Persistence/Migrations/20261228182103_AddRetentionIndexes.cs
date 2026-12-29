using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orchestrator.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRetentionIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_signature_process_business_status_updated_at",
                table: "signature_process",
                columns: new[] { "business_status", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_event_published_at",
                table: "outbox_event",
                column: "published_at");

            migrationBuilder.CreateIndex(
                name: "ix_inbox_message_received_at",
                table: "inbox_message",
                column: "received_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_signature_process_business_status_updated_at",
                table: "signature_process");

            migrationBuilder.DropIndex(
                name: "ix_outbox_event_published_at",
                table: "outbox_event");

            migrationBuilder.DropIndex(
                name: "ix_inbox_message_received_at",
                table: "inbox_message");
        }
    }
}
