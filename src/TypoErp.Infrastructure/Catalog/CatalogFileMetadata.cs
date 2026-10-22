namespace TypoErp.Infrastructure.Catalog;

internal static class CatalogFileMetadata
{
    // Npgsql encodes timestamps as whole microseconds relative to PostgreSQL's epoch.
    // Truncation is toward zero, including dates before 2000.
    private static readonly long PostgreSqlEpochTicks = new DateTime(2000, 1, 1).Ticks;

    public static bool SameModifiedAt(DateTimeOffset? indexed, DateTimeOffset observed) =>
        indexed is not null
        && (indexed.Value.UtcTicks - PostgreSqlEpochTicks) / 10
            == (observed.UtcTicks - PostgreSqlEpochTicks) / 10;
}
