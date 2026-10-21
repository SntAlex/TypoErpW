namespace TypoErp.Application.Access;

public sealed record EmployeeDetails(
    Guid Id,
    string Login,
    bool IsEnabled,
    bool IsAdministrator,
    string Version,
    IReadOnlyList<EmployeePermission> Permissions
);

public sealed record EmployeeInput(
    string Login,
    bool IsEnabled,
    IReadOnlyList<EmployeePermission> Permissions,
    string? Password = null
);

public sealed record EmployeeManagementResult(
    bool Succeeded,
    IReadOnlyList<string> Errors,
    Guid? EmployeeId = null
);

public sealed record EmployeePage(
    bool Succeeded,
    IReadOnlyList<EmployeeDetails> Items,
    bool HasMore,
    IReadOnlyList<string> Errors
);

public interface IEmployeeManagement
{
    Task<EmployeePage> ListAsync(
        AccessSession? session,
        int page = 0,
        CancellationToken cancellationToken = default
    );
    Task<EmployeeManagementResult> CreateAsync(
        AccessSession? session,
        EmployeeInput input,
        CancellationToken cancellationToken = default
    );
    Task<EmployeeManagementResult> UpdateAsync(
        AccessSession? session,
        Guid employeeId,
        string version,
        EmployeeInput input,
        CancellationToken cancellationToken = default
    );
    Task<EmployeeManagementResult> DeleteAsync(
        AccessSession? session,
        Guid employeeId,
        string version,
        CancellationToken cancellationToken = default
    );
}
