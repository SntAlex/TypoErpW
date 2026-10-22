using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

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
        services
            .AddOptions<CatalogLeaseOptions>()
            .Validate(
                options => options.IsValid(),
                "Проверьте EditingLease: время аренды и интервал продления должны быть положительными; время аренды должно быть больше интервала."
            )
            .ValidateOnStart();
        services.AddSingleton<CatalogLeaseReservations>();
        services.AddSingleton<CatalogOperationCoordinator>();
        services.AddSingleton<ICatalogLeaseReservations>(provider =>
            provider.GetRequiredService<CatalogOperationCoordinator>()
        );
        services.AddSingleton<ICatalogOperations>(provider =>
            provider.GetRequiredService<CatalogOperationCoordinator>()
        );
        services.AddSingleton<ICatalogSynchronizationState>(provider =>
            provider.GetRequiredService<CatalogOperationCoordinator>()
        );
        return services;
    }
}
