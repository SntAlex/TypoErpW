using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class CatalogEmptyTagDeletions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EmptyTagDeletions",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CatalogRoot = table.Column<string>(type: "text", nullable: false),
                    RelativePath = table.Column<string>(type: "text", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    Deleted = table.Column<bool>(type: "boolean", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmptyTagDeletions", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_EmptyTagDeletions_CompletedAt",
                schema: "catalog",
                table: "EmptyTagDeletions",
                column: "CompletedAt"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "EmptyTagDeletions", schema: "catalog");
        }
    }
}
