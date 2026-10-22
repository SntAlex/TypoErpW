using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogSynchronization(
    ICatalogLeaseReservations reservations,
    ICatalogOperations operations,
    CatalogSynchronizationRunner runner,
    string catalogRoot,
    ICatalogInitialVerificationScheduler? verificationScheduler,
    ILogger<CatalogSynchronization> logger
) : ICatalogSynchronization
{
    public async Task<CatalogLeaseAcquisition> AcquireAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    )
    {
        var reservation = await reservations.ReserveAsync(session, cancellationToken);
        if (reservation.Code != CatalogLeaseResultCode.Reserved)
            return new(reservation);
        try
        {
            var result = await RunAsync(session, reservation.Token!, false, cancellationToken);
            return result switch
            {
                CatalogOperationResult.Completed => new(reservation, true),
                CatalogOperationResult.Denied => new(
                    reservation,
                    Error: "Нет доступа к автоматической сверке. Редактирование недоступно."
                ),
                _ => new(
                    reservation,
                    Error: "Аренда утрачена во время сверки. Получите её заново."
                ),
            };
        }
        catch (OperationCanceledException)
        {
            return new(
                reservation,
                Error: "Автоматическая сверка отменена. Редактирование недоступно. Освободите аренду и получите её заново."
            );
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Ошибка автоматической сверки при получении аренды каталога"
            );
            return new(
                reservation,
                Error: "Автоматическая сверка не завершена. Редактирование недоступно. Освободите аренду и получите её заново."
            );
        }
    }

    public Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) => RunAsync(session, token, true, cancellationToken);

    private async Task<CatalogOperationResult> RunAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        bool isManual,
        CancellationToken cancellationToken
    )
    {
        var result = await operations.SynchronizeAsync(
            session,
            token,
            async ct =>
            {
                await runner.RunAsync(catalogRoot, cancellationToken: ct);
            },
            cancellationToken,
            isManual: isManual
        );
        if (result == CatalogOperationResult.Completed)
            verificationScheduler?.TryStartInitial(session, token);
        return result;
    }
}

public static class CatalogSynchronizationServices
{
    // Storage, context factory and the shared operation coordinator are supplied by the host.
    public static IServiceCollection AddCatalogSynchronization(
        this IServiceCollection services,
        Func<IServiceProvider, string> catalogRoot
    )
    {
        services.AddSingleton<CatalogSynchronizationRunner>();
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<CatalogInitialVerificationRunner>();
        services.AddSingleton<ICatalogContentVerification, CatalogContentVerification>();
        services.AddSingleton<ICatalogVerificationProgress, CatalogVerificationProgressReader>();
        services.AddSingleton<ICatalogVerificationState, CatalogVerificationStateReader>();
        services.AddSingleton<ICatalogVerificationRecovery, CatalogVerificationRecovery>();
        services.AddSingleton<ICatalogNameRecovery>(provider => new CatalogNameJournal(
            provider.GetRequiredService<TypoErp.Application.Storage.IStorage>(),
            provider.GetRequiredService<IDbContextFactory<CatalogDbContext>>(),
            catalogRoot(provider)
        ));
        services.AddSingleton<ICatalogEmptyTagRecovery>(provider => new CatalogEmptyTagJournal(
            provider.GetRequiredService<TypoErp.Application.Storage.IStorage>(),
            provider.GetRequiredService<IDbContextFactory<CatalogDbContext>>(),
            catalogRoot(provider)
        ));
        services.AddSingleton<ICatalogIdentityRecovery>(provider => new CatalogIdentityJournal(
            provider.GetRequiredService<TypoErp.Application.Storage.IStorage>(),
            provider.GetRequiredService<IDbContextFactory<CatalogDbContext>>(),
            catalogRoot(provider)
        ));
        services.AddSingleton<ICatalogSynchronization>(provider => new CatalogSynchronization(
            provider.GetRequiredService<ICatalogLeaseReservations>(),
            provider.GetRequiredService<ICatalogOperations>(),
            provider.GetRequiredService<CatalogSynchronizationRunner>(),
            catalogRoot(provider),
            provider.GetService<ICatalogInitialVerificationScheduler>(),
            provider.GetRequiredService<ILogger<CatalogSynchronization>>()
        ));
        services.AddSingleton<ICatalogSynchronizationSettings>(
            provider => new CatalogSynchronizationSettingsService(
                provider.GetRequiredService<IEmployeeAccess>(),
                provider.GetRequiredService<ICatalogOperations>(),
                provider.GetRequiredService<IDbContextFactory<CatalogDbContext>>(),
                provider.GetRequiredService<CatalogSynchronizationRunner>(),
                catalogRoot(provider),
                provider.GetService<ICatalogInitialVerificationScheduler>()
            )
        );
        return services;
    }
}
