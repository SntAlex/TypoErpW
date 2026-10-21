using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Web.Catalog;

// One instance per page. This manages a reservation, never permission to write.
public sealed class CatalogLeaseClient(
    ICatalogLeaseReservations reservations,
    Func<Task<AccessSession?>> session,
    TimeSpan heartbeatInterval,
    ILogger<CatalogLeaseClient> logger,
    Func<Task> changed
) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task _heartbeat = Task.CompletedTask;
    private CancellationTokenSource? _heartbeatStop;
    private bool _disposed;

    public CatalogLeaseToken? Token { get; private set; }
    public CatalogLeaseState? State { get; private set; }
    public string? Message { get; private set; }

    public async Task RefreshAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            var result = await reservations.GetStateAsync(await session(), _lifetime.Token);
            State = result.State;
            Message = result.Message;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _heartbeatStop?.Cancel();
            State = null;
            ReportFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReserveAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed || Token is not null)
                return;
            var result = await reservations.ReserveAsync(await session(), _lifetime.Token);
            State = result.State;
            Message = result.Message;
            if (result.Code == CatalogLeaseResultCode.Reserved)
            {
                Token = result.Token;
                _heartbeatStop?.Dispose();
                _heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _heartbeat = HeartbeatAsync(_heartbeatStop.Token);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ReportFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReleaseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed || Token is null)
                return;
            _heartbeatStop?.Cancel();
            var result = await reservations.ReleaseAsync(await session(), Token, _lifetime.Token);
            State = result.State;
            Message = result.Message;
            Token = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            // Retain the token so the user can retry release after an uncertain result.
            ReportFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ForceReleaseAsync(long expectedGeneration)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            var result = await reservations.ForceReleaseAsync(
                await session(),
                expectedGeneration,
                _lifetime.Token
            );
            State = result.State ?? State;
            Message = result.Message;
            // A stale administrative command can discover a newer reservation owned here.
            if (
                result.Code == CatalogLeaseResultCode.Released
                && Token?.Generation == expectedGeneration
            )
            {
                _heartbeatStop?.Cancel();
                Token = null;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _heartbeatStop?.Cancel();
            ReportFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(heartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var keepRenewing = false;
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Token is null || _disposed)
                        return;
                    var result = await reservations.RenewAsync(
                        await session(),
                        Token,
                        cancellationToken
                    );
                    State = result.State ?? State;
                    Message = result.Message;
                    keepRenewing = result.Code == CatalogLeaseResultCode.Renewed;
                    // Revoked modifying rights still allow the owner to release.
                    // Only a confirmed lost generation discards the cleanup token.
                    if (result.Code == CatalogLeaseResultCode.LeaseLost)
                        Token = null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    ReportFailure(exception);
                }
                finally
                {
                    _gate.Release();
                }
                await changed();
                if (!keepRenewing)
                    return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            // A failed render notification must not fault disposal or keep renewing invisibly.
            ReportFailure(exception);
        }
    }

    private void ReportFailure(Exception exception)
    {
        logger.LogError(exception, "Ошибка операции резервирования аренды каталога");
        Message =
            "Не удалось подтвердить состояние аренды. Продление остановлено. "
            + "Попробуйте освободить аренду или дождитесь окончания её срока.";
    }

    public async ValueTask DisposeAsync()
    {
        // Cancel before waiting for the gate: an in-flight DB request must be able to stop.
        await _lifetime.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        finally
        {
            _gate.Release();
        }
        await _heartbeat;
        if (Token is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var result = await reservations.ReleaseAsync(await session(), Token, timeout.Token);
                if (result.Code != CatalogLeaseResultCode.Released)
                    logger.LogWarning(
                        "Аренда при закрытии страницы не освобождена: {Result}",
                        result.Code
                    );
            }
            catch (Exception exception)
            {
                ReportFailure(exception);
            }
            Token = null;
        }
        _heartbeatStop?.Dispose();
        // Keep the lifetime source available to already queued click handlers.
    }
}
