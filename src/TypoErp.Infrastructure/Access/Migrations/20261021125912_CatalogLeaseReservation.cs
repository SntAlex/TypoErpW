using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TypoErp.Infrastructure.Access.Migrations
{
    /// <inheritdoc />
    public partial class CatalogLeaseReservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CatalogLeaseReservations",
                schema: "access",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcquiredAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    HeartbeatAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    ExpiresAt = table.Column<DateTimeOffset>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogLeaseReservations", x => x.Id);
                    table.CheckConstraint("CK_CatalogLease_Generation", "\"Generation\" >= 0");
                    table.CheckConstraint("CK_CatalogLease_Singleton", "\"Id\" = 1");
                    table.CheckConstraint(
                        "CK_CatalogLease_State",
                        "(\"EmployeeId\" IS NULL AND \"ReservationId\" IS NULL AND \"AcquiredAt\" IS NULL AND \"HeartbeatAt\" IS NULL AND \"ExpiresAt\" IS NULL) OR (\"EmployeeId\" IS NOT NULL AND \"ReservationId\" IS NOT NULL AND \"AcquiredAt\" IS NOT NULL AND \"HeartbeatAt\" IS NOT NULL AND \"ExpiresAt\" IS NOT NULL AND \"Generation\" > 0 AND \"AcquiredAt\" <= \"HeartbeatAt\" AND \"HeartbeatAt\" < \"ExpiresAt\")"
                    );
                }
            );

            migrationBuilder.InsertData(
                schema: "access",
                table: "CatalogLeaseReservations",
                columns: new[]
                {
                    "Id",
                    "AcquiredAt",
                    "EmployeeId",
                    "ExpiresAt",
                    "Generation",
                    "HeartbeatAt",
                    "ReservationId",
                },
                values: new object[] { 1, null, null, null, 0L, null, null }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "CatalogLeaseReservations", schema: "access");
        }
    }
}
