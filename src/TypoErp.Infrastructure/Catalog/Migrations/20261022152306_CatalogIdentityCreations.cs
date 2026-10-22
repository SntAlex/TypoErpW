using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class CatalogIdentityCreations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IdentityCreations",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CatalogRoot = table.Column<string>(type: "text", nullable: false),
                    RelativePath = table.Column<string>(type: "text", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    AppliedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityCreations", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_IdentityCreations_AppliedAt",
                schema: "catalog",
                table: "IdentityCreations",
                column: "AppliedAt"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "IdentityCreations", schema: "catalog");
        }
    }
}
