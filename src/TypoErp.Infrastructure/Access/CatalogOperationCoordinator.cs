using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Access;

internal sealed class CatalogOperationCoordinator(
    CatalogLeaseReservations reservations,
    IEmployeeAccess access,
    IServiceScopeFactory scopeFactory,
    IOptions<CatalogLeaseOptions> options
) : ICatalogLeaseReservations, ICatalogOperations, ICatalogSynchronizationState
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _activeLock = new();
    private readonly Dictionary<long, int> _forceRequests = new();
    private CatalogSynchronizationState _synchronizationState = new(
        CatalogSynchronizationPhase.Unknown
    );

    async Task<CatalogSynchronizationState?> ICatalogSynchronizationState.GetStateAsync(
        AccessSession? session,
        CancellationToken cancellationToken
    )
    {
        if (
            !await access.CheckAsync(
                session,
                EmployeePermission.View,
                cancellationToken: cancellationToken
            )
        )
            return null;
        return Volatile.Read(ref _synchronizationState);
    }

    private CatalogLeaseToken? _synchronized;
    private CatalogLeaseToken? _activeToken;
    private CancellationTokenSource? _activeStop;

    private async Task<CatalogLeaseResult> WithGateAsync(
        Func<Task<CatalogLeaseResult>> action,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var result = await action();
            if (result.Code is CatalogLeaseResultCode.Reserved or CatalogLeaseResultCode.Released)
                _synchronized = null;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<CatalogLeaseResult> GetStateAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    ) => reservations.GetStateAsync(session, cancellationToken);

    public async Task<CatalogLeaseResult> ReserveAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    )
    {
        if (!await _gate.WaitAsync(0, cancellationToken))
            return await reservations.BusyAsync(session, cancellationToken);
        try
        {
            var result = await reservations.ReserveAsync(session, cancellationToken);
            if (result.Code == CatalogLeaseResultCode.Reserved)
                _synchronized = null;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Browser heartbeat does not hold the operation gate. The operation also renews independently.
    public Task<CatalogLeaseResult> RenewAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) => reservations.RenewAsync(session, token, cancellationToken);

    public Task<CatalogLeaseResult> ReleaseAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) =>
        WithGateAsync(
            () => reservations.ReleaseAsync(session, token, cancellationToken),
            cancellationToken
        );

    public async Task<CatalogLeaseResult> ForceReleaseAsync(
        AccessSession? session,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    )
    {
        // A business permission is not an administrator flag. Recheck again in the DB command
        // after waiting; this preliminary check only authorizes requesting cancellation.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var authorized =
            session is not null
            && await db
                .Users.AsNoTracking()
                .AnyAsync(
                    x =>
                        x.Id == session.EmployeeId
                        && x.IsEnabled
                        && x.SecurityStamp == session.SecurityStamp
                        && x.IsAdministrator,
                    cancellationToken
                );
        var now = await db
            .Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
            .SingleAsync(cancellationToken);
        authorized = authorized && session!.ExpiresAt > now;
        try
        {
            if (authorized)
            {
                Task stopping;
                lock (_activeLock)
                {
                    _forceRequests.TryGetValue(expectedGeneration, out var count);
                    _forceRequests[expectedGeneration] = count + 1;
                    stopping =
                        _activeToken?.Generation == expectedGeneration
                            ? _activeStop!.CancelAsync()
                            : Task.CompletedTask;
                }
                await stopping;
            }
            return await WithGateAsync(
                () =>
                    reservations.ForceReleaseAsync(session, expectedGeneration, cancellationToken),
                cancellationToken
            );
        }
        finally
        {
            if (authorized)
                lock (_activeLock)
                {
                    if (_forceRequests[expectedGeneration] == 1)
                        _forceRequests.Remove(expectedGeneration);
                    else
                        _forceRequests[expectedGeneration]--;
                }
        }
    }

    public Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken = default,
        bool isManual = false
    ) =>
        RunAsync(
            session,
            token,
            isManual ? EmployeePermission.Synchronize : null,
            synchronize,
            cancellationToken,
            true
        );

    public Task<CatalogOperationResult> UpdateSettingsAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> saveAndSynchronize,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            session,
            token,
            EmployeePermission.Edit,
            saveAndSynchronize,
            cancellationToken,
            synchronization: true,
            requireSynchronized: true
        );

    public Task<CatalogOperationResult> VerifyAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> verify,
        CancellationToken cancellationToken = default,
        bool isAutomatic = false
    ) =>
        RunAsync(
            session,
            token,
            isAutomatic ? null : EmployeePermission.Synchronize,
            verify,
            cancellationToken
        );

    public Task<CatalogOperationResult> ExecuteAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        EmployeePermission permission,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default
    )
    {
        if (
            permission
            is not (
                EmployeePermission.Create
                or EmployeePermission.Edit
                or EmployeePermission.Delete
            )
        )
            throw new ArgumentOutOfRangeException(nameof(permission));
        return RunAsync(session, token, permission, operation, cancellationToken);
    }

    private async Task<CatalogOperationResult> RunAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        EmployeePermission? permission,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken,
        bool synchronization = false,
        bool requireSynchronized = false
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        var started = false;
        var succeeded = false;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (
                permission is not null
                && !await access.CheckAsync(
                    session,
                    permission.Value,
                    token.ReservationId,
                    cancellationToken
                )
            )
                return CatalogOperationResult.Denied;
            var lease = await reservations.RenewAsync(session, token, cancellationToken);
            if (lease.Code != CatalogLeaseResultCode.Renewed)
                return lease.Code == CatalogLeaseResultCode.Denied
                    ? CatalogOperationResult.Denied
                    : CatalogOperationResult.LeaseLost;
            if ((!synchronization || requireSynchronized) && _synchronized != token)
                return CatalogOperationResult.SynchronizationRequired;
            // A failed/cancelled synchronization must never preserve an earlier successful state.
            if (synchronization)
            {
                _synchronized = null;
                started = true;
                Volatile.Write(
                    ref _synchronizationState,
                    new(CatalogSynchronizationPhase.Running, _synchronizationState.LastSucceededAt)
                );
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var heartbeatStop = new CancellationTokenSource();
            lock (_activeLock)
            {
                _activeToken = token;
                _activeStop = stop;
                if (_forceRequests.ContainsKey(token.Generation))
                    stop.Cancel();
            }
            var heartbeat = HoldAsync(session, token, permission, stop, heartbeatStop.Token);
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                await operation(stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                lease = await reservations.RenewAsync(session, token, stop.Token);
                if (lease.Code != CatalogLeaseResultCode.Renewed)
                {
                    _synchronized = null;
                    return lease.Code == CatalogLeaseResultCode.Denied
                        ? CatalogOperationResult.Denied
                        : CatalogOperationResult.LeaseLost;
                }
                if (
                    permission is not null
                    && !await access.CheckAsync(
                        session,
                        permission.Value,
                        token.ReservationId,
                        stop.Token
                    )
                )
                {
                    _synchronized = null;
                    return CatalogOperationResult.Denied;
                }
                if (synchronization)
                {
                    _synchronized = token;
                    succeeded = true;
                }
                return CatalogOperationResult.Completed;
            }
            catch
            {
                _synchronized = null;
                throw;
            }
            finally
            {
                await heartbeatStop.CancelAsync();
                try
                {
                    await heartbeat;
                }
                catch
                {
                    _synchronized = null;
                    succeeded = false;
                    throw;
                }
                finally
                {
                    lock (_activeLock)
                    {
                        _activeToken = null;
                        _activeStop = null;
                    }
                }
            }
        }
        catch
        {
            succeeded = false;
            throw;
        }
        finally
        {
            if (started)
                Volatile.Write(
                    ref _synchronizationState,
                    new(
                        succeeded
                            ? CatalogSynchronizationPhase.Completed
                            : CatalogSynchronizationPhase.Failed,
                        succeeded ? DateTimeOffset.UtcNow : _synchronizationState.LastSucceededAt
                    )
                );
            _gate.Release();
        }
    }

    private async Task HoldAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        EmployeePermission? permission,
        CancellationTokenSource operationStop,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var timer = new PeriodicTimer(
                TimeSpan.FromSeconds(options.Value.HeartbeatIntervalSeconds)
            );
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var result = await reservations.RenewAsync(session, token, cancellationToken);
                if (
                    result.Code != CatalogLeaseResultCode.Renewed
                    || (
                        permission is not null
                        && !await access.CheckAsync(
                            session,
                            permission.Value,
                            token.ReservationId,
                            cancellationToken
                        )
                    )
                )
                {
                    await operationStop.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch
        {
            await operationStop.CancelAsync();
            throw;
        }
    }
}
