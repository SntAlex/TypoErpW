namespace TypoErp.Application.Access;

public interface IFirstAdministratorSetup
{
    Task<AdministratorSetupResult> CreateAsync(
        string login,
        string password,
        CancellationToken cancellationToken = default
    );
}

public sealed record AdministratorSetupResult(bool Succeeded, IReadOnlyList<string> Errors);
