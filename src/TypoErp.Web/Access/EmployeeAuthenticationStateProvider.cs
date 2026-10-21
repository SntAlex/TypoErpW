using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using TypoErp.Application.Access;

namespace TypoErp.Web.Access;

public class EmployeeAuthenticationStateProvider(
    ILoggerFactory loggerFactory,
    IServiceScopeFactory scopeFactory
) : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await SessionPrincipal.IsValidAsync(
            authenticationState.User,
            scope.ServiceProvider.GetRequiredService<IEmployeeAuthentication>(),
            cancellationToken
        );
    }
}
