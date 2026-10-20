using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class InitialCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(name: "catalog");

            migrationBuilder.CreateTable(
                name: "AdditionalTags",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdditionalTags", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "Candidates",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimedProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    PrimaryTag = table.Column<string>(type: "text", nullable: false),
                    Sku = table.Column<string>(type: "text", nullable: false),
                    SkuKey = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    StorageArea = table.Column<string>(type: "text", nullable: false),
                    RelativePath = table.Column<string>(type: "text", nullable: false),
                    DiagnosticsJson = table.Column<string>(type: "jsonb", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Candidates", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "Categories",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    DisplayName = table.Column<string>(type: "text", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Categories", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "PrimaryTags",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    NameKey = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    Capacity = table.Column<int>(type: "integer", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrimaryTags", x => x.Id);
                    table.CheckConstraint("CK_PrimaryTags_Capacity", "\"Capacity\" > 0");
                }
            );

            migrationBuilder.CreateTable(
                name: "Formats",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CategoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Formats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Formats_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalSchema: "catalog",
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "Products",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimaryTagId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sku = table.Column<string>(type: "text", nullable: false),
                    SkuKey = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    CategoryId = table.Column<Guid>(type: "uuid", nullable: true),
                    FormatId = table.Column<Guid>(type: "uuid", nullable: true),
                    StorageArea = table.Column<string>(type: "text", nullable: false),
                    RelativePath = table.Column<string>(type: "text", nullable: false),
                    TrashedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    IsValid = table.Column<bool>(type: "boolean", nullable: false),
                    HasCover = table.Column<bool>(type: "boolean", nullable: false),
                    HasVideoCover = table.Column<bool>(type: "boolean", nullable: false),
                    DiagnosticsJson = table.Column<string>(type: "jsonb", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Products", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Products_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalSchema: "catalog",
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_Products_Formats_FormatId",
                        column: x => x.FormatId,
                        principalSchema: "catalog",
                        principalTable: "Formats",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_Products_PrimaryTags_PrimaryTagId",
                        column: x => x.PrimaryTagId,
                        principalSchema: "catalog",
                        principalTable: "PrimaryTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "ProductFiles",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    NameKey = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    Version = table.Column<string>(type: "text", nullable: true),
                    Sha256 = table.Column<string>(type: "text", nullable: true),
                    ContentCheckedAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    HashTrust = table.Column<string>(type: "text", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductFiles", x => x.Id);
                    table.CheckConstraint(
                        "CK_ProductFiles_Hash",
                        "\"Sha256\" IS NULL OR \"Sha256\" ~ '^[0-9a-f]{64}$'"
                    );
                    table.CheckConstraint("CK_ProductFiles_Size", "\"Size\" >= 0");
                    table.CheckConstraint(
                        "CK_ProductFiles_Trust",
                        "\"HashTrust\" IN ('Unknown', 'Unconfirmed', 'Verified') AND (\"HashTrust\" <> 'Verified' OR (\"Sha256\" IS NOT NULL AND \"ContentCheckedAt\" IS NOT NULL))"
                    );
                    table.ForeignKey(
                        name: "FK_ProductFiles_Products_ProductId",
                        column: x => x.ProductId,
                        principalSchema: "catalog",
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "ProductTags",
                schema: "catalog",
                columns: table => new
                {
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    TagId = table.Column<Guid>(type: "uuid", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductTags", x => new { x.ProductId, x.TagId });
                    table.ForeignKey(
                        name: "FK_ProductTags_AdditionalTags_TagId",
                        column: x => x.TagId,
                        principalSchema: "catalog",
                        principalTable: "AdditionalTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_ProductTags_Products_ProductId",
                        column: x => x.ProductId,
                        principalSchema: "catalog",
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "SkuReservations",
                schema: "catalog",
                columns: table => new
                {
                    SkuKey = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SkuReservations", x => x.SkuKey);
                    table.ForeignKey(
                        name: "FK_SkuReservations_Products_ProductId",
                        column: x => x.ProductId,
                        principalSchema: "catalog",
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_Candidates_ClaimedProductId",
                schema: "catalog",
                table: "Candidates",
                column: "ClaimedProductId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_Candidates_SkuKey",
                schema: "catalog",
                table: "Candidates",
                column: "SkuKey"
            );

            migrationBuilder.CreateIndex(
                name: "IX_Categories_Key",
                schema: "catalog",
                table: "Categories",
                column: "Key",
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_Formats_CategoryId_Key",
                schema: "catalog",
                table: "Formats",
                columns: new[] { "CategoryId", "Key" },
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_PrimaryTags_NameKey",
                schema: "catalog",
                table: "PrimaryTags",
                column: "NameKey"
            );

            migrationBuilder.CreateIndex(
                name: "IX_ProductFiles_ProductId_NameKey",
                schema: "catalog",
                table: "ProductFiles",
                columns: new[] { "ProductId", "NameKey" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_Products_CategoryId",
                schema: "catalog",
                table: "Products",
                column: "CategoryId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_Products_FormatId",
                schema: "catalog",
                table: "Products",
                column: "FormatId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_Products_PrimaryTagId_TrashedAt",
                schema: "catalog",
                table: "Products",
                columns: new[] { "PrimaryTagId", "TrashedAt" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_Products_SkuKey",
                schema: "catalog",
                table: "Products",
                column: "SkuKey"
            );

            migrationBuilder.CreateIndex(
                name: "IX_ProductTags_TagId",
                schema: "catalog",
                table: "ProductTags",
                column: "TagId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_SkuReservations_ProductId",
                schema: "catalog",
                table: "SkuReservations",
                column: "ProductId",
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "Candidates", schema: "catalog");

            migrationBuilder.DropTable(name: "ProductFiles", schema: "catalog");

            migrationBuilder.DropTable(name: "ProductTags", schema: "catalog");

            migrationBuilder.DropTable(name: "SkuReservations", schema: "catalog");

            migrationBuilder.DropTable(name: "AdditionalTags", schema: "catalog");

            migrationBuilder.DropTable(name: "Products", schema: "catalog");

            migrationBuilder.DropTable(name: "Formats", schema: "catalog");

            migrationBuilder.DropTable(name: "PrimaryTags", schema: "catalog");

            migrationBuilder.DropTable(name: "Categories", schema: "catalog");
        }
    }
}
