namespace TypoErp.Application.Catalog.Synchronization;

// Checkpoints for one invocation, not aggregate index trust or final success.
// TotalFiles is the active index size at the start, while the catalog gate is held.
public sealed record CatalogVerificationRunProgress(
    int TotalFiles,
    int ProcessedFiles,
    int CheckedFiles
)
{
    public int SkippedFiles => ProcessedFiles - CheckedFiles;
}
