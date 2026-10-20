using Microsoft.AspNetCore.Identity;

namespace TypoErp.Infrastructure.Access;

public sealed class Employee : IdentityUser<Guid>
{
    public Employee() => Id = Guid.NewGuid();

    public bool IsAdministrator { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class AccessAuditRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? EmployeeId { get; set; }
    public string Action { get; set; } = "";
    public Guid? ObjectId { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public string Result { get; set; } = "";
}
