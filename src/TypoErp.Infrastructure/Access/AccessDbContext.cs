using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace TypoErp.Infrastructure.Access;

public sealed class AccessDbContext(DbContextOptions<AccessDbContext> options)
    : IdentityDbContext<Employee, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<AccessAuditRecord> Audit => Set<AccessAuditRecord>();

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
    }
}
