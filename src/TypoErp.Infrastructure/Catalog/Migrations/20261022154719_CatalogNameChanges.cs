using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class CatalogNameChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NameChanges",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CatalogRoot = table.Column<string>(type: "text", nullable: false),
                    RelativePath = table.Column<string>(type: "text", nullable: false),
                    IsDirectory = table.Column<bool>(type: "boolean", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NameChanges", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_NameChanges_CompletedAt",
                schema: "catalog",
                table: "NameChanges",
                column: "CompletedAt"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "NameChanges", schema: "catalog");
        }
    }
}
