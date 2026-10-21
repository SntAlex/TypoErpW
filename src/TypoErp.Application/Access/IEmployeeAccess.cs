namespace TypoErp.Application.Access;

public enum EmployeePermission
{
    View,
    Create,
    Edit,
    Delete,
    Synchronize,
    ManageEmployees,
}

public sealed record AccessSession(Guid EmployeeId, string SecurityStamp, DateTimeOffset ExpiresAt);

public interface IEmployeeAccess
{
    // Call on the server for each operation; a previous result is not a cached grant.
    Task<bool> CheckAsync(
        AccessSession? session,
        EmployeePermission permission,
        Guid? objectId = null,
        CancellationToken cancellationToken = default
    );
}
