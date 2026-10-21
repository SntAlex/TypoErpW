using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;

namespace TypoErp.Infrastructure.Access;

public static class AccessServices
{
    // Resolve Identity and this context only in an operation's short-lived scope.
    public static IServiceCollection AddAccess(
        this IServiceCollection services,
        string connectionString
    ) => services.AddAccess(_ => connectionString);

    public static IServiceCollection AddAccess(
        this IServiceCollection services,
        Func<IServiceProvider, string> connectionString
    )
    {
        services.AddDbContext<AccessDbContext>(
            (provider, options) =>
                options.UseNpgsql(
                    connectionString(provider),
                    provider =>
                        provider.MigrationsHistoryTable("__AccessMigrationsHistory", "access")
                )
        );
        services
            .AddIdentityCore<Employee>(options => options.User.AllowedUserNameCharacters = null!)
            .AddErrorDescriber<RussianIdentityErrorDescriber>()
            .AddEntityFrameworkStores<AccessDbContext>();
        services.AddScoped<IFirstAdministratorSetup, FirstAdministratorSetup>();
        services.AddScoped<IEmployeeAuthentication, EmployeeAuthentication>();
        services.AddSingleton<IEmployeeAccess, EmployeeAccess>();
        services.AddSingleton<IEmployeeManagement, EmployeeManagement>();
        return services;
    }
}
