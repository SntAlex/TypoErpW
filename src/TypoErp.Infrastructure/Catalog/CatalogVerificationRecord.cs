using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

public sealed class CatalogVerificationRecord
{
    public Guid Id { get; set; }
    public bool IsFull { get; set; }
    public CatalogVerificationPhase Phase { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? TotalFiles { get; set; }
    public int ProcessedFiles { get; set; }
    public int CheckedFiles { get; set; }
    public CatalogOperationResult? Result { get; set; }
    public string? Error { get; set; }
}
