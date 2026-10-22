using System.Threading.Channels;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

public sealed record CatalogVerificationCommandResult(
    CatalogVerificationPhase Phase,
    CatalogContentVerificationResult? Result = null
);

// Owns execution independently of the circuit. The existing Application entry point
// remains responsible for current permissions, lease, gate and persisted outcomes.
public sealed class CatalogVerificationWorker(
    ICatalogContentVerification verification,
    ILogger<CatalogVerificationWorker> logger
) : BackgroundService, ICatalogInitialVerificationScheduler
{
    private sealed record Request(
        bool IsFull,
        AccessSession? Session,
        CatalogLeaseToken Token,
        TaskCompletionSource<CatalogVerificationCommandResult> Completion
    );

    private readonly object _gate = new();
    private readonly Channel<Request> _requests = Channel.CreateBounded<Request>(1);
    private bool _accepting;
    private bool _busy;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            _accepting = !cancellationToken.IsCancellationRequested;
        return base.StartAsync(cancellationToken);
    }

    // Acceptance is not permission or success. No second request is queued while
    // the first is waiting/running, including while it waits for the catalog gate.
    public Task<CatalogVerificationCommandResult>? TryStartFull(
        AccessSession? session,
        CatalogLeaseToken token
    ) => TryStart(session, token, true);

    public bool TryStartInitial(AccessSession? session, CatalogLeaseToken token) =>
        TryStart(session, token, false) is not null;

    private Task<CatalogVerificationCommandResult>? TryStart(
        AccessSession? session,
        CatalogLeaseToken token,
        bool isFull
    )
    {
        lock (_gate)
        {
            if (!_accepting || _busy)
                return null;
            var completion = new TaskCompletionSource<CatalogVerificationCommandResult>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            if (!_requests.Writer.TryWrite(new(isFull, session, token, completion)))
                return null;
            _busy = true;
            return completion.Task;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync(stoppingToken))
            {
                CatalogVerificationCommandResult outcome;
                try
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    var result = request.IsFull
                        ? await verification.RunFullAsync(
                            request.Session,
                            request.Token,
                            stoppingToken
                        )
                        : new CatalogContentVerificationResult(
                            await verification.RunInitialAsync(
                                request.Session,
                                request.Token,
                                stoppingToken,
                                isAutomatic: true
                            )
                        );
                    outcome = new(
                        result.Code == CatalogOperationResult.Completed
                            ? CatalogVerificationPhase.Completed
                            : CatalogVerificationPhase.Rejected,
                        result
                    );
                }
                catch (OperationCanceledException)
                {
                    outcome = new(CatalogVerificationPhase.Cancelled);
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Ошибка фоновой проверки содержимого каталога");
                    outcome = new(CatalogVerificationPhase.Failed);
                }
                lock (_gate)
                {
                    _busy = false;
                    request.Completion.TrySetResult(outcome);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _accepting = false;
                _requests.Writer.TryComplete();
                while (_requests.Reader.TryRead(out var pending))
                    pending.Completion.TrySetResult(new(CatalogVerificationPhase.Cancelled));
                _busy = false;
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _accepting = false;
            _requests.Writer.TryComplete();
        }
        return base.StopAsync(cancellationToken);
    }
}
