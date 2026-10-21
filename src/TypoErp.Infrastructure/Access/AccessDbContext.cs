using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace TypoErp.Infrastructure.Access;

public sealed class AccessDbContext(DbContextOptions<AccessDbContext> options)
    : IdentityDbContext<Employee, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<AccessAuditRecord> Audit => Set<AccessAuditRecord>();
    public DbSet<CatalogLeaseReservationRecord> CatalogLeaseReservations =>
        Set<CatalogLeaseReservationRecord>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema("access");
        var audit = builder.Entity<AccessAuditRecord>();
        audit.ToTable("Audit");
        audit.HasKey(x => x.Id);
        audit.Property(x => x.Action).HasMaxLength(100).IsRequired();
        audit.Property(x => x.Result).HasMaxLength(100).IsRequired();
        audit.HasIndex(x => new { x.Action, x.Result });
        audit.HasIndex(x => x.OccurredAt);
        // Audit keeps identifiers even when the employee is subsequently removed.

        var lease = builder.Entity<CatalogLeaseReservationRecord>();
        lease.HasKey(x => x.Id);
        lease.Property(x => x.Id).ValueGeneratedNever();
        lease.HasData(new CatalogLeaseReservationRecord());
        lease.ToTable(
            "CatalogLeaseReservations",
            table =>
            {
                table.HasCheckConstraint("CK_CatalogLease_Singleton", "\"Id\" = 1");
                table.HasCheckConstraint("CK_CatalogLease_Generation", "\"Generation\" >= 0");
                table.HasCheckConstraint(
                    "CK_CatalogLease_State",
                    "(\"EmployeeId\" IS NULL AND \"ReservationId\" IS NULL AND \"AcquiredAt\" IS NULL AND \"HeartbeatAt\" IS NULL AND \"ExpiresAt\" IS NULL) OR "
                        + "(\"EmployeeId\" IS NOT NULL AND \"ReservationId\" IS NOT NULL AND \"AcquiredAt\" IS NOT NULL AND \"HeartbeatAt\" IS NOT NULL AND \"ExpiresAt\" IS NOT NULL AND \"Generation\" > 0 AND \"AcquiredAt\" <= \"HeartbeatAt\" AND \"HeartbeatAt\" < \"ExpiresAt\")"
                );
            }
        );
        // No employee FK: deleting an employee must not reset the generation or erase the lease.
    }
}
