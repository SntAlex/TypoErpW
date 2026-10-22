using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class CatalogValidationSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ValidationSettings",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    ValidationJson = table.Column<string>(type: "jsonb", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ValidationSettings", x => x.Id);
                    table.CheckConstraint("CK_ValidationSettings_Singleton", "\"Id\" = 1");
                }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ValidationSettings", schema: "catalog");
        }
    }
}
