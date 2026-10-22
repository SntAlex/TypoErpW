using Microsoft.EntityFrameworkCore;

namespace TypoErp.Infrastructure.Catalog;

public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options)
    : DbContext(options)
{
    public DbSet<CatalogProduct> Products => Set<CatalogProduct>();
    public DbSet<ProductCandidate> Candidates => Set<ProductCandidate>();
    public DbSet<SkuReservation> SkuReservations => Set<SkuReservation>();
    public DbSet<PrimaryTagRecord> PrimaryTags => Set<PrimaryTagRecord>();
    public DbSet<CategoryRecord> Categories => Set<CategoryRecord>();
    public DbSet<FormatRecord> Formats => Set<FormatRecord>();
    public DbSet<AdditionalTagRecord> AdditionalTags => Set<AdditionalTagRecord>();
    public DbSet<ProductTagRecord> ProductTags => Set<ProductTagRecord>();
    public DbSet<ProductFileRecord> ProductFiles => Set<ProductFileRecord>();
    public DbSet<CatalogVerificationRecord> VerificationRuns => Set<CatalogVerificationRecord>();
    public DbSet<CatalogIdentityCreationRecord> IdentityCreations =>
        Set<CatalogIdentityCreationRecord>();

    public DbSet<CatalogEmptyTagDeletionRecord> EmptyTagDeletions =>
        Set<CatalogEmptyTagDeletionRecord>();

    public DbSet<CatalogValidationSettingsRecord> ValidationSettings =>
        Set<CatalogValidationSettingsRecord>();

    public DbSet<CatalogNameChangeRecord> NameChanges => Set<CatalogNameChangeRecord>();

    public DbSet<CatalogSynchronizationRecord> SynchronizationRuns =>
        Set<CatalogSynchronizationRecord>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("catalog");
        var synchronizations = model.Entity<CatalogSynchronizationRecord>();
        synchronizations.HasKey(x => x.Id);
        synchronizations.HasIndex(x => x.ReconciledAt);
        synchronizations.Property(x => x.ValidationJson).HasColumnType("jsonb");
        var names = model.Entity<CatalogNameChangeRecord>();
        names.HasKey(x => x.Id);
        names.HasIndex(x => x.CompletedAt);
        var deletions = model.Entity<CatalogEmptyTagDeletionRecord>();
        deletions.HasKey(x => x.Id);
        deletions.HasIndex(x => x.CompletedAt);
        var identities = model.Entity<CatalogIdentityCreationRecord>();
        identities.HasKey(x => x.Id);
        identities.HasIndex(x => x.AppliedAt);
        var runs = model.Entity<CatalogVerificationRecord>();
        runs.HasKey(x => x.Id);
        runs.Property(x => x.Phase).HasConversion<string>();
        runs.Property(x => x.Result).HasConversion<string>();
        runs.HasIndex(x => new { x.StartedAt, x.Id });
        runs.ToTable(
            "VerificationRuns",
            t =>
                t.HasCheckConstraint(
                    "CK_VerificationRuns_Progress",
                    "\"CheckedFiles\" >= 0 AND \"ProcessedFiles\" >= \"CheckedFiles\" AND (\"TotalFiles\" IS NULL OR \"TotalFiles\" >= \"ProcessedFiles\")"
                )
        );
        var settings = model.Entity<CatalogValidationSettingsRecord>();
        settings.HasKey(x => x.Id);
        settings.Property(x => x.Id).ValueGeneratedNever();
        settings.Property(x => x.ValidationJson).HasColumnType("jsonb");
        settings.ToTable(
            "ValidationSettings",
            t => t.HasCheckConstraint("CK_ValidationSettings_Singleton", "\"Id\" = 1")
        );
        var products = model.Entity<CatalogProduct>();
        products.HasKey(x => x.Id);
        products.Property(x => x.SkuKey).UseCollation("C");
        products.Property(x => x.DiagnosticsJson).HasColumnType("jsonb");
        products.HasIndex(x => x.SkuKey); // Deliberately non-unique: invalid duplicates remain visible.
        products.HasIndex(x => new { x.PrimaryTagId, x.TrashedAt });
        products.HasIndex(x => x.CategoryId);
        products.HasIndex(x => x.FormatId);
        products
            .HasOne<CategoryRecord>()
            .WithMany()
            .HasForeignKey(x => x.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);
        products
            .HasOne<PrimaryTagRecord>()
            .WithMany()
            .HasForeignKey(x => x.PrimaryTagId)
            .OnDelete(DeleteBehavior.Restrict);
        products
            .HasOne<FormatRecord>()
            .WithMany()
            .HasForeignKey(x => x.FormatId)
            .OnDelete(DeleteBehavior.Restrict);

        var candidates = model.Entity<ProductCandidate>();
        candidates.HasKey(x => x.Id);
        candidates.Property(x => x.SkuKey).UseCollation("C");
        candidates.Property(x => x.DiagnosticsJson).HasColumnType("jsonb");
        candidates.HasIndex(x => x.ClaimedProductId); // No FK/uniqueness: even an unknown duplicated ID must be retained.
        candidates.HasIndex(x => x.SkuKey);

        var reservations = model.Entity<SkuReservation>();
        reservations.HasKey(x => x.SkuKey);
        reservations.Property(x => x.SkuKey).UseCollation("C");
        reservations.HasIndex(x => x.ProductId).IsUnique();
        reservations
            .HasOne<CatalogProduct>()
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Restrict);

        var primaryTags = model.Entity<PrimaryTagRecord>();
        primaryTags.HasKey(x => x.Id);
        primaryTags.Property(x => x.NameKey).UseCollation("C");
        primaryTags.HasIndex(x => x.NameKey); // Physical aliases may conflict during scanning.
        primaryTags.ToTable(
            "PrimaryTags",
            t => t.HasCheckConstraint("CK_PrimaryTags_Capacity", "\"Capacity\" > 0")
        );

        var categories = model.Entity<CategoryRecord>();
        categories.HasKey(x => x.Id);
        categories.Property(x => x.Key).UseCollation("C");
        categories.HasIndex(x => x.Key).IsUnique(); // Includes inactive categories.
        var formats = model.Entity<FormatRecord>();
        formats.HasKey(x => x.Id);
        formats.Property(x => x.Key).UseCollation("C");
        formats.HasIndex(x => new { x.CategoryId, x.Key }).IsUnique();
        formats
            .HasOne<CategoryRecord>()
            .WithMany()
            .HasForeignKey(x => x.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        model.Entity<AdditionalTagRecord>().HasKey(x => x.Id);
        var tags = model.Entity<ProductTagRecord>();
        tags.HasKey(x => new { x.ProductId, x.TagId });
        tags.HasIndex(x => x.TagId);
        tags.HasOne<CatalogProduct>()
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Cascade);
        tags.HasOne<AdditionalTagRecord>()
            .WithMany()
            .HasForeignKey(x => x.TagId)
            .OnDelete(DeleteBehavior.Cascade);

        var files = model.Entity<ProductFileRecord>();
        files.HasKey(x => x.Id);
        files.Property(x => x.NameKey).UseCollation("C");
        files.Property(x => x.Kind).HasConversion<string>();
        files.Property(x => x.HashTrust).HasConversion<string>();
        files.HasIndex(x => new { x.ProductId, x.NameKey }); // Normalization collisions are diagnostics.
        files
            .HasOne<CatalogProduct>()
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Cascade);
        files.ToTable(
            "ProductFiles",
            t =>
            {
                t.HasCheckConstraint("CK_ProductFiles_Size", "\"Size\" >= 0");
                t.HasCheckConstraint(
                    "CK_ProductFiles_Hash",
                    "\"Sha256\" IS NULL OR \"Sha256\" ~ '^[0-9a-f]{64}$'"
                );
                t.HasCheckConstraint(
                    "CK_ProductFiles_Trust",
                    "\"HashTrust\" IN ('Unknown', 'Unconfirmed', 'Verified') AND (\"HashTrust\" <> 'Verified' OR (\"Sha256\" IS NOT NULL AND \"ContentCheckedAt\" IS NOT NULL))"
                );
            }
        );
    }
}
