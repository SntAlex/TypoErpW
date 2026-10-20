using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TypoErp.Infrastructure.Access;

public sealed class AccessDbContextFactory : IDesignTimeDbContextFactory<AccessDbContext>
{
    public AccessDbContext CreateDbContext(string[] args) =>
        new(
            new DbContextOptionsBuilder<AccessDbContext>()
                .UseNpgsql(options =>
                    options.MigrationsHistoryTable("__AccessMigrationsHistory", "access")
                )
                .Options
        );
}
