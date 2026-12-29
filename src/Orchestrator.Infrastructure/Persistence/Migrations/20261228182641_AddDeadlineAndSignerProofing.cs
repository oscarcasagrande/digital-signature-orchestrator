using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orchestrator.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeadlineAndSignerProofing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "proofing_session_id",
                table: "signer",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "expires_at",
                table: "signature_process",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_signer_proofing_session_id",
                table: "signer",
                column: "proofing_session_id");

            migrationBuilder.CreateIndex(
                name: "ix_signature_process_expires_at",
                table: "signature_process",
                column: "expires_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_signer_proofing_session_id",
                table: "signer");

            migrationBuilder.DropIndex(
                name: "ix_signature_process_expires_at",
                table: "signature_process");

            migrationBuilder.DropColumn(
                name: "proofing_session_id",
                table: "signer");

            migrationBuilder.DropColumn(
                name: "expires_at",
                table: "signature_process");
        }
    }
}
