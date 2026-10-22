using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseClientTests
{
    private static readonly AccessSession Session = new(
        Guid.NewGuid(),
        "stamp",
        DateTimeOffset.UtcNow.AddHours(1)
    );
    private static readonly CatalogLeaseToken Token = new(Session.EmployeeId, Guid.NewGuid(), 7);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private static CatalogLeaseClient Create(
        Reservations reservations,
        Func<Task>? changed = null,
        Func<Task<AccessSession?>>? session = null,
        TimeSpan? interval = null,
        ICatalogSynchronization? synchronization = null
    ) =>
        new(
            reservations,
            session ?? (() => Task.FromResult<AccessSession?>(Session)),
            interval ?? TimeSpan.FromMilliseconds(10),
            NullLogger<CatalogLeaseClient>.Instance,
            changed ?? (() => Task.CompletedTask),
            synchronization ?? new ReservationOnlySynchronization(reservations)
        );

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ConcurrentClicksReserveOnceAndDisposeReleasesOwnGeneration()
    {
        var entered = Signal();
        var finish = Signal();
        var service = new Reservations
        {
            Reserve = async ct =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(ct);
                return new(CatalogLeaseResultCode.Reserved, Token);
            },
        };
        var client = Create(service, interval: TimeSpan.FromHours(1));
        var first = client.ReserveAsync();
        await entered.Task.WaitAsync(Deadline);
        var second = client.ReserveAsync();
        finish.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Deadline);
        Assert.Equal(1, service.ReserveCount);
        Assert.Equal(Token, client.Token);
        await client.DisposeAsync();
        Assert.Equal(Token, Assert.Single(service.Released));
        await client.DisposeAsync();
        await client.ReserveAsync();
        Assert.Equal(1, service.ReserveCount);
    }

    [Fact]
    public async Task HeartbeatRechecksSessionAndRetainsExactToken()
    {
        var updated = Signal();
        var renewedSession = Session with { SecurityStamp = "new-stamp" };
        var reads = 0;
        var service = new Reservations();
        await using var client = Create(
            service,
            () =>
            {
                updated.TrySetResult();
                return Task.CompletedTask;
            },
            () =>
                Task.FromResult<AccessSession?>(
                    Interlocked.Increment(ref reads) == 1 ? Session : renewedSession
                )
        );
        await client.ReserveAsync();
        await updated.Task.WaitAsync(Deadline);
        await client.ReleaseAsync();
        Assert.NotEmpty(service.Renewed);
        Assert.All(
            service.Renewed,
            item =>
            {
                Assert.Equal(renewedSession, item.Session);
                Assert.Equal(Token, item.Token);
            }
        );
        Assert.Null(client.Token);
        Assert.Equal(CatalogLeaseResultCode.Released, service.LastReleaseCode);
        var count = service.Renewed.Count;
        await Task.Delay(50);
        Assert.Equal(count, service.Renewed.Count);
    }

    [Theory]
    [InlineData(CatalogLeaseResultCode.LeaseLost)]
    [InlineData(CatalogLeaseResultCode.Denied)]
    public async Task LostOrRevokedLeaseStopsHeartbeatAndAllowsNewExplicitAttempt(
        CatalogLeaseResultCode code
    )
    {
        var updated = Signal();
        var service = new Reservations
        {
            Renew = _ => Task.FromResult(new CatalogLeaseResult(code)),
        };
        await using var client = Create(
            service,
            () =>
            {
                updated.TrySetResult();
                return Task.CompletedTask;
            }
        );
        await client.ReserveAsync();
        await updated.Task.WaitAsync(Deadline);
        Assert.Equal(code == CatalogLeaseResultCode.LeaseLost ? null : Token, client.Token);
        Assert.Equal(new CatalogLeaseResult(code).Message, client.Message);
        await Task.Delay(50);
        Assert.Single(service.Renewed);
        await client.ReleaseAsync();
        await client.ReserveAsync();
        await client.ReleaseAsync();
        Assert.Equal(2, service.ReserveCount);
    }

    [Theory]
    [InlineData(CatalogLeaseResultCode.Busy)]
    [InlineData(CatalogLeaseResultCode.Denied)]
    public async Task FailedReservationDoesNotStartHeartbeat(CatalogLeaseResultCode code)
    {
        var service = new Reservations
        {
            Reserve = _ => Task.FromResult(new CatalogLeaseResult(code)),
        };
        await using var client = Create(service);
        await client.ReserveAsync();
        Assert.Null(client.Token);
        Assert.Equal(new CatalogLeaseResult(code).Message, client.Message);
        await Task.Delay(50);
        Assert.Empty(service.Renewed);
    }

    [Fact]
    public async Task RenewExceptionStopsHeartbeatButRetainsTokenForRelease()
    {
        var updated = Signal();
        var service = new Reservations { Renew = _ => throw new IOException("test") };
        await using var client = Create(
            service,
            () =>
            {
                updated.TrySetResult();
                return Task.CompletedTask;
            }
        );
        await client.ReserveAsync();
        await updated.Task.WaitAsync(Deadline);
        Assert.Equal(Token, client.Token);
        Assert.Contains("Не удалось подтвердить", client.Message);
        await Task.Delay(50);
        Assert.Single(service.Renewed);
        await client.ReleaseAsync();
        Assert.Equal(Token, Assert.Single(service.Released));
    }

    [Fact]
    public async Task ReleaseExceptionAllowsRetryWithoutRestartingHeartbeat()
    {
        var service = new Reservations { Release = _ => throw new IOException("test") };
        await using var client = Create(service, interval: TimeSpan.FromHours(1));
        await client.ReserveAsync();
        await client.ReleaseAsync();
        Assert.Equal(Token, client.Token);
        Assert.Contains("Не удалось подтвердить", client.Message);
        service.Release = _ =>
            Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Released));
        await client.ReleaseAsync();
        Assert.Null(client.Token);
        Assert.Equal(2, service.Released.Count);
    }

    [Fact]
    public async Task ReleaseWaitsForRunningHeartbeatAndDoesNotOverlapRequests()
    {
        var entered = Signal();
        var finish = Signal();
        var service = new Reservations
        {
            Renew = async ct =>
            {
                entered.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return new(CatalogLeaseResultCode.Renewed, Token);
            },
        };
        await using var client = Create(service);
        await client.ReserveAsync();
        await entered.Task.WaitAsync(Deadline);
        var release = client.ReleaseAsync();
        Assert.Empty(service.Released);
        finish.SetResult();
        await release.WaitAsync(Deadline);
        Assert.Equal(Token, Assert.Single(service.Released));
    }

    [Fact]
    public async Task DisposeCancelsInFlightRenewalBeforeReleasingAndDoesNotRenewAgain()
    {
        var entered = Signal();
        var cancelled = Signal();
        var service = new Reservations
        {
            Renew = async ct =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    cancelled.TrySetResult();
                }
                return new(CatalogLeaseResultCode.Renewed, Token);
            },
        };
        var client = Create(service);
        await client.ReserveAsync();
        await entered.Task.WaitAsync(Deadline);
        await client.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(Token, Assert.Single(service.Released));
        await Task.Delay(50);
        Assert.Single(service.Renewed);
    }

    [Fact]
    public async Task DisposeWaitsForUncertainReservationAndReleasesReturnedToken()
    {
        var entered = Signal();
        var service = new Reservations
        {
            Reserve = async ct =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) { }
                // Simulate a commit that happened before cancellation was observed.
                return new(CatalogLeaseResultCode.Reserved, Token);
            },
        };
        var client = Create(service);
        var reserve = client.ReserveAsync();
        await entered.Task.WaitAsync(Deadline);
        await client.DisposeAsync().AsTask().WaitAsync(Deadline);
        await reserve;
        Assert.Equal(Token, Assert.Single(service.Released));
    }

    [Fact]
    public async Task ReserveExceptionCanBeRetriedAndDisposeFailureIsContained()
    {
        var service = new Reservations { Reserve = _ => throw new IOException("test") };
        var client = Create(service, interval: TimeSpan.FromHours(1));
        await client.ReserveAsync();
        Assert.Contains("Не удалось подтвердить", client.Message);
        service.Reserve = _ =>
            Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Reserved, Token));
        await client.ReserveAsync();
        service.Release = _ => throw new IOException("test");
        await client.DisposeAsync();
        Assert.Equal(Token, Assert.Single(service.Released));
        Assert.Null(client.Token);
    }

    [Fact]
    public async Task FailedRenderNotificationStopsHeartbeatAndDoesNotPreventDisposal()
    {
        var notified = Signal();
        var service = new Reservations();
        var client = Create(
            service,
            () =>
            {
                notified.TrySetResult();
                throw new InvalidOperationException("renderer unavailable");
            }
        );
        await client.ReserveAsync();
        await notified.Task.WaitAsync(Deadline);
        await client.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(Token, Assert.Single(service.Released));
        Assert.Single(service.Renewed);
    }

    [Theory]
    [InlineData(CatalogLeaseResultCode.Released)]
    [InlineData(CatalogLeaseResultCode.Denied)]
    [InlineData(CatalogLeaseResultCode.LeaseLost)]
    public async Task ForcePassesDisplayedGenerationAndFreshSessionWithoutLosingUnrelatedToken(
        CatalogLeaseResultCode code
    )
    {
        var service = new Reservations
        {
            Force = _ => Task.FromResult(new CatalogLeaseResult(code)),
        };
        var current = Session;
        await using var client = Create(
            service,
            session: () => Task.FromResult<AccessSession?>(current),
            interval: TimeSpan.FromHours(1)
        );
        await client.ReserveAsync();
        current = Session with { SecurityStamp = "current" };
        await client.ForceReleaseAsync(Token.Generation - 1);
        Assert.Equal((current, Token.Generation - 1), Assert.Single(service.Forced));
        Assert.Equal(Token, client.Token);
    }

    [Fact]
    public async Task ForceWaitsForHeartbeatAndStopsRenewingReleasedOwnToken()
    {
        var entered = Signal();
        var finish = Signal();
        var service = new Reservations
        {
            Renew = async ct =>
            {
                entered.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return new(CatalogLeaseResultCode.Renewed, Token);
            },
        };
        var client = Create(service);
        await client.ReserveAsync();
        await entered.Task.WaitAsync(Deadline);
        var forced = client.ForceReleaseAsync(Token.Generation);
        Assert.Empty(service.Forced);
        finish.SetResult();
        await forced.WaitAsync(Deadline);
        Assert.Null(client.Token);
        var count = service.Renewed.Count;
        await Task.Delay(50);
        Assert.Equal(count, service.Renewed.Count);
        await client.DisposeAsync();
        Assert.Empty(service.Released);
    }

    [Fact]
    public async Task ForceFailureStopsHeartbeatButPreservesCleanupAndAllowsRetry()
    {
        var service = new Reservations { Force = _ => throw new IOException("uncertain result") };
        var client = Create(service, interval: TimeSpan.FromHours(1));
        await client.ReserveAsync();
        await client.ForceReleaseAsync(Token.Generation);
        Assert.Equal(Token, client.Token);
        Assert.Contains("Не удалось", client.Message);
        service.Force = _ =>
            Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Released));
        await client.ForceReleaseAsync(Token.Generation);
        Assert.Null(client.Token);
        await client.DisposeAsync();
        await client.ForceReleaseAsync(Token.Generation);
        Assert.Equal(2, service.Forced.Count);
    }

    [Theory]
    [InlineData(CatalogOperationResult.Completed, "Ручная сверка завершена.")]
    [InlineData(CatalogOperationResult.Denied, "Нет доступа")]
    [InlineData(CatalogOperationResult.LeaseLost, "Аренда утрачена")]
    [InlineData(CatalogOperationResult.SynchronizationRequired, "Сверка не завершена")]
    public async Task ManualSynchronizationUsesFreshSessionAndOwnToken(
        CatalogOperationResult result,
        string message
    )
    {
        var service = new Reservations();
        var current = Session;
        var synchronization = new ManualSynchronization
        {
            Run = (_, _, _) => Task.FromResult(result),
        };
        await using var client = Create(
            service,
            session: () => Task.FromResult<AccessSession?>(current),
            interval: TimeSpan.FromHours(1),
            synchronization: synchronization
        );
        await client.ReserveAsync();
        current = Session with { SecurityStamp = "current" };
        await client.SynchronizeAsync();
        Assert.Equal((current, Token), Assert.Single(synchronization.Calls));
        Assert.Contains(message, client.SynchronizationMessage);
        Assert.Equal(result == CatalogOperationResult.LeaseLost ? null : Token, client.Token);
    }

    [Fact]
    public async Task ManualSynchronizationWithoutTokenOrAfterDisposalDoesNotCallServer()
    {
        var synchronization = new ManualSynchronization();
        var client = Create(new Reservations(), synchronization: synchronization);
        await client.SynchronizeAsync();
        await client.DisposeAsync();
        await client.SynchronizeAsync();
        Assert.Empty(synchronization.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualFailureReplacesPreviousSuccessAndAllowsRetry(bool cancelled)
    {
        var synchronization = new ManualSynchronization();
        await using var client = Create(
            new Reservations(),
            interval: TimeSpan.FromHours(1),
            synchronization: synchronization
        );
        await client.ReserveAsync();
        await client.SynchronizeAsync();
        Assert.Contains("завершена", client.SynchronizationMessage);
        synchronization.Run = (_, _, _) =>
            throw (cancelled ? new OperationCanceledException() : new IOException("test"));
        await client.SynchronizeAsync();
        Assert.Contains(cancelled ? "отменена" : "не завершена", client.SynchronizationMessage);
        Assert.Equal(Token, client.Token);
        synchronization.Run = (_, _, _) => Task.FromResult(CatalogOperationResult.Completed);
        await client.SynchronizeAsync();
        Assert.Equal("Ручная сверка завершена.", client.SynchronizationMessage);
    }

    [Fact]
    public async Task ManualPendingReplacesSuccessAndDisposeWaitsForCleanupBeforeRelease()
    {
        var entered = Signal();
        var cancelled = Signal();
        var cleanup = Signal();
        var service = new Reservations();
        var synchronization = new ManualSynchronization();
        var client = Create(
            service,
            interval: TimeSpan.FromHours(1),
            synchronization: synchronization
        );
        await client.ReserveAsync();
        await client.SynchronizeAsync();
        synchronization.Run = async (_, _, ct) =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                cancelled.SetResult();
                await cleanup.Task;
            }
            return CatalogOperationResult.Completed;
        };
        var run = client.SynchronizeAsync();
        await entered.Task.WaitAsync(Deadline);
        Assert.Equal("Выполняется ручная сверка…", client.SynchronizationMessage);
        var dispose = client.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(Deadline);
        Assert.Empty(service.Released);
        Assert.False(dispose.IsCompleted);
        cleanup.SetResult();
        await Task.WhenAll(run, dispose).WaitAsync(Deadline);
        Assert.Equal(Token, Assert.Single(service.Released));
    }

    private sealed class ManualSynchronization : ICatalogSynchronization
    {
        public List<(AccessSession? Session, CatalogLeaseToken Token)> Calls { get; } = [];
        public Func<
            AccessSession?,
            CatalogLeaseToken,
            CancellationToken,
            Task<CatalogOperationResult>
        > Run { get; set; } = (_, _, _) => Task.FromResult(CatalogOperationResult.Completed);

        public Task<CatalogLeaseAcquisition> AcquireAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                new CatalogLeaseAcquisition(new(CatalogLeaseResultCode.Reserved, Token), true)
            );

        public Task<CatalogOperationResult> SynchronizeAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default
        )
        {
            Calls.Add((session, token));
            return Run(session, token, cancellationToken);
        }
    }

    private sealed class Reservations : ICatalogLeaseReservations
    {
        public Task<CatalogLeaseResult> GetStateAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.StateRead));

        public List<(AccessSession? Session, long Generation)> Forced { get; } = [];
        public Func<CancellationToken, Task<CatalogLeaseResult>> Force { get; set; } =
            _ => Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Released));

        public Task<CatalogLeaseResult> ForceReleaseAsync(
            AccessSession? session,
            long expectedGeneration,
            CancellationToken cancellationToken = default
        )
        {
            Forced.Add((session, expectedGeneration));
            return Force(cancellationToken);
        }

        public int ReserveCount;
        public List<(AccessSession? Session, CatalogLeaseToken Token)> Renewed { get; } = [];
        public List<CatalogLeaseToken> Released { get; } = [];
        public CatalogLeaseResultCode? LastReleaseCode;
        public Func<CancellationToken, Task<CatalogLeaseResult>> Reserve { get; set; } =
            _ => Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Reserved, Token));
        public Func<CancellationToken, Task<CatalogLeaseResult>> Renew { get; set; } =
            _ => Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Renewed, Token));
        public Func<CancellationToken, Task<CatalogLeaseResult>> Release { get; set; } =
            _ => Task.FromResult(new CatalogLeaseResult(CatalogLeaseResultCode.Released));

        public Task<CatalogLeaseResult> ReserveAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref ReserveCount);
            return Reserve(cancellationToken);
        }

        public Task<CatalogLeaseResult> RenewAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default
        )
        {
            Renewed.Add((session, token));
            return Renew(cancellationToken);
        }

        public async Task<CatalogLeaseResult> ReleaseAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default
        )
        {
            Released.Add(token);
            var result = await Release(cancellationToken);
            LastReleaseCode = result.Code;
            return result;
        }
    }
}
