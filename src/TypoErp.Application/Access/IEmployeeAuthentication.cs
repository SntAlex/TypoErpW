namespace TypoErp.Application.Access;

public sealed record EmployeeSession(Guid EmployeeId, string Login, string SecurityStamp);

public interface IEmployeeAuthentication
{
    Task<EmployeeSession?> AuthenticateAsync(
        string login,
        string password,
        CancellationToken cancellationToken = default
    );

    Task<bool> IsSessionValidAsync(
        Guid employeeId,
        string securityStamp,
        CancellationToken cancellationToken = default
    );

    Task RecordSignOutAsync(Guid employeeId, CancellationToken cancellationToken = default);
}
