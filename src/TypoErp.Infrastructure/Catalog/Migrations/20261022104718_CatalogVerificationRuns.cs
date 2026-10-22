using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class CatalogVerificationRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VerificationRuns",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    IsFull = table.Column<bool>(type: "boolean", nullable: false),
                    Phase = table.Column<string>(type: "text", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    FinishedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    TotalFiles = table.Column<int>(type: "integer", nullable: true),
                    ProcessedFiles = table.Column<int>(type: "integer", nullable: false),
                    CheckedFiles = table.Column<int>(type: "integer", nullable: false),
                    Result = table.Column<string>(type: "text", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VerificationRuns", x => x.Id);
                    table.CheckConstraint(
                        "CK_VerificationRuns_Progress",
                        "\"CheckedFiles\" >= 0 AND \"ProcessedFiles\" >= \"CheckedFiles\" AND (\"TotalFiles\" IS NULL OR \"TotalFiles\" >= \"ProcessedFiles\")"
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_VerificationRuns_StartedAt_Id",
                schema: "catalog",
                table: "VerificationRuns",
                columns: new[] { "StartedAt", "Id" }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "VerificationRuns", schema: "catalog");
        }
    }
}
