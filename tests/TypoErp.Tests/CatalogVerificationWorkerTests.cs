using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed class CatalogVerificationWorkerTests
{
    private static readonly AccessSession Session = new(
        Guid.NewGuid(),
        "stamp",
        DateTimeOffset.UtcNow.AddHours(1)
    );
    private static readonly CatalogLeaseToken Token = new(Session.EmployeeId, Guid.NewGuid(), 7);

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CatalogVerificationWorker Worker(Verification verification) =>
        new(verification, NullLogger<CatalogVerificationWorker>.Instance);

    private static CatalogVerificationCommandClient Client(
        CatalogVerificationWorker worker,
        Func<Task<AccessSession?>>? session = null
    ) =>
        new(
            worker,
            session ?? (() => Task.FromResult<AccessSession?>(Session)),
            NullLogger<CatalogVerificationCommandClient>.Instance
        );

    [Fact]
    public async Task SubmissionReturnsBeforeIoAndRejectsDuplicatesAcrossClients()
    {
        var entered = Signal();
        var finish = Signal();
        var verification = new Verification(
            async (session, token, ct) =>
            {
                Assert.Equal(Session, session);
                Assert.Equal(Token, token);
                Assert.True(ct.CanBeCanceled);
                entered.SetResult();
                await finish.Task;
                return new(CatalogOperationResult.Completed, 4);
            }
        );
        using var worker = Worker(verification);
        Assert.Null(worker.TryStartFull(Session, Token));
        await worker.StartAsync(default);
        try
        {
            var first = Client(worker);
            await first.StartAsync(Token).WaitAsync(TimeSpan.FromSeconds(5));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(first.IsPending);
            Assert.Contains("Итог ещё не подтверждён", first.Message);
            await first.StartAsync(Token);
            var second = Client(worker);
            await second.StartAsync(Token);
            Assert.False(second.IsPending);
            Assert.Contains("другая проверка уже принята", second.Message);
            Assert.Equal(1, verification.Calls);
            finish.SetResult();
        }
        finally
        {
            finish.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("success", "завершена. Заново прочитано файлов: 4.")]
    [InlineData("denied", "Нет доступа")]
    [InlineData("lease", "Аренда утрачена")]
    [InlineData("unready", "выполните успешную структурную сверку")]
    [InlineData("conflict", "неоднозначная идентичность товаров")]
    [InlineData("failed", "не завершена из-за ошибки")]
    [InlineData("cancelled", "отменена. Успех не подтверждён")]
    public async Task SafeOutcomeAndRetryAfterEveryTerminalState(string scenario, string expected)
    {
        var verification = new Verification(
            (_, _, _) =>
                scenario switch
                {
                    "success" => Task.FromResult(
                        new CatalogContentVerificationResult(CatalogOperationResult.Completed, 4)
                    ),
                    "denied" => Task.FromResult(
                        new CatalogContentVerificationResult(CatalogOperationResult.Denied)
                    ),
                    "lease" => Task.FromResult(
                        new CatalogContentVerificationResult(CatalogOperationResult.LeaseLost)
                    ),
                    "conflict" => Task.FromResult(
                        new CatalogContentVerificationResult(
                            CatalogOperationResult.IdentityConflict
                        )
                    ),
                    "unready" => Task.FromResult(
                        new CatalogContentVerificationResult(
                            CatalogOperationResult.SynchronizationRequired
                        )
                    ),
                    "cancelled" => throw new OperationCanceledException("/secret/path"),
                    _ => throw new IOException("/secret/path"),
                }
        );
        using var worker = Worker(verification);
        await worker.StartAsync(default);
        try
        {
            var client = Client(worker);
            await client.StartAsync(Token);
            // A second direct request is only accepted after execution of the first has finished.
            await WaitUntilAsync(() => !client.IsPending);
            Assert.Contains(expected, client.Message);
            Assert.DoesNotContain("/secret/path", client.Message);
            if (scenario != "success")
                Assert.DoesNotContain("завершена. Заново", client.Message);
            await client.StartAsync(Token);
            await WaitUntilAsync(() => !client.IsPending);
            Assert.Equal(2, verification.Calls);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task ShutdownCancelsAndWaitsForIoCleanupAndRejectsNewWork()
    {
        var entered = Signal();
        var cancelled = Signal();
        var cleanup = Signal();
        var verification = new Verification(
            async (_, _, ct) =>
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
                return new(CatalogOperationResult.Completed, 1);
            }
        );
        using var worker = Worker(verification);
        await worker.StartAsync(default);
        var completion = worker.TryStartFull(Session, Token)!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = worker.StopAsync(default);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(stop.IsCompleted);
            Assert.False(completion.IsCompleted);
            Assert.Null(worker.TryStartFull(Session, Token));
        }
        finally
        {
            cleanup.TrySetResult();
            await stop;
        }
        Assert.Equal(CatalogVerificationPhase.Cancelled, (await completion).Phase);
        Assert.Null(worker.TryStartFull(Session, Token));
    }

    [Fact]
    public async Task ConcurrentSubmittersAcceptExactlyOneRequest()
    {
        var finish = Signal();
        using var worker = Worker(
            new Verification(
                async (_, _, _) =>
                {
                    await finish.Task;
                    return new(CatalogOperationResult.Completed, 0);
                }
            )
        );
        await worker.StartAsync(default);
        try
        {
            var submissions = await Task.WhenAll(
                Enumerable
                    .Range(0, 30)
                    .Select(_ => Task.Run(() => new[] { worker.TryStartFull(Session, Token) }))
            );
            var accepted = Assert.Single(
                submissions.SelectMany(value => value),
                value => value is not null
            );
            Assert.NotNull(accepted);
        }
        finally
        {
            finish.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task MissingTokenAndSessionReadFailureDoNotStartWork()
    {
        var reads = 0;
        var verification = new Verification((_, _, _) => throw new InvalidOperationException());
        using var worker = Worker(verification);
        await worker.StartAsync(default);
        try
        {
            var client = Client(
                worker,
                () =>
                {
                    reads++;
                    throw new IOException("/secret/path");
                }
            );
            await client.StartAsync(null);
            Assert.Equal(0, reads);
            Assert.Contains("получите аренду", client.Message);
            await client.StartAsync(Token);
            Assert.Equal(1, reads);
            Assert.Contains("Не удалось передать команду", client.Message);
            Assert.DoesNotContain("/secret/path", client.Message);
            Assert.False(client.IsPending);
            Assert.Equal(0, verification.Calls);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task EachSubmissionReadsCurrentSession()
    {
        AccessSession? current = Session;
        var observed = new List<AccessSession?>();
        using var worker = Worker(
            new Verification(
                (session, _, _) =>
                {
                    observed.Add(session);
                    return Task.FromResult(
                        new CatalogContentVerificationResult(CatalogOperationResult.Denied)
                    );
                }
            )
        );
        await worker.StartAsync(default);
        try
        {
            var client = Client(worker, () => Task.FromResult<AccessSession?>(current));
            await client.StartAsync(Token);
            await WaitUntilAsync(() => !client.IsPending);
            current = null;
            await client.StartAsync(Token);
            await WaitUntilAsync(() => !client.IsPending);
            Assert.Equal(new AccessSession?[] { Session, null }, observed);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task ClosingBeforeSubmissionSuppressesWorkButAcceptedWorkBelongsToHost()
    {
        var sessionRead = new TaskCompletionSource<AccessSession?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var finish = Signal();
        var verification = new Verification(
            async (_, _, ct) =>
            {
                await finish.Task.WaitAsync(ct);
                return new(CatalogOperationResult.Completed, 1);
            }
        );
        using var worker = Worker(verification);
        await worker.StartAsync(default);
        try
        {
            using var stop = new CancellationTokenSource();
            var client = Client(worker, () => sessionRead.Task);
            var submitting = client.StartAsync(Token, stop.Token);
            stop.Cancel();
            sessionRead.SetResult(Session);
            await submitting;
            Assert.False(client.IsPending);
            Assert.Equal(0, verification.Calls);
            Assert.Null(client.Message);
            using var observer = new CancellationTokenSource();
            await client.StartAsync(Token, observer.Token);
            observer.Cancel();
            Assert.True(client.IsPending);
            finish.SetResult();
            await WaitUntilAsync(() => !client.IsPending);
            Assert.Contains("завершена. Заново прочитано файлов: 1.", client.Message);
        }
        finally
        {
            finish.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("denied")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task InitialRunSharesCapacityAndHostSurvivesItsOutcome(string scenario)
    {
        var entered = Signal();
        var finish = Signal();
        var initialCalls = 0;
        var verification = new Verification(
            (_, _, _) =>
                Task.FromResult(
                    new CatalogContentVerificationResult(CatalogOperationResult.Completed, 2)
                )
        )
        {
            Initial = async (session, token, ct) =>
            {
                Assert.Equal(Session, session);
                Assert.Equal(Token, token);
                Assert.True(ct.CanBeCanceled);
                Interlocked.Increment(ref initialCalls);
                entered.TrySetResult();
                await finish.Task;
                return scenario switch
                {
                    "success" => CatalogOperationResult.Completed,
                    "denied" => CatalogOperationResult.Denied,
                    "cancelled" => throw new OperationCanceledException(),
                    _ => throw new IOException("Ошибка чтения"),
                };
            },
        };
        using var worker = Worker(verification);
        Assert.False(worker.TryStartInitial(Session, Token));
        await worker.StartAsync(default);
        try
        {
            Assert.True(worker.TryStartInitial(Session, Token));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(worker.TryStartInitial(Session, Token));
            Assert.Null(worker.TryStartFull(Session, Token));
            finish.SetResult();
            Task<CatalogVerificationCommandResult>? full = null;
            await WaitUntilAsync(() => (full = worker.TryStartFull(Session, Token)) is not null);
            Assert.Equal(CatalogVerificationPhase.Completed, (await full!).Phase);
            Assert.Equal(1, initialCalls);
            Assert.Equal(1, verification.Calls);
        }
        finally
        {
            finish.TrySetResult();
            await worker.StopAsync(default);
        }
        Assert.False(worker.TryStartInitial(Session, Token));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class Verification(
        Func<
            AccessSession?,
            CatalogLeaseToken,
            CancellationToken,
            Task<CatalogContentVerificationResult>
        > run
    ) : ICatalogContentVerification
    {
        public int Calls;
        public Func<
            AccessSession?,
            CatalogLeaseToken,
            CancellationToken,
            Task<CatalogOperationResult>
        >? Initial;

        public Task<CatalogContentVerificationResult> RunFullAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default,
            Action<CatalogVerificationRunProgress>? progress = null
        )
        {
            Interlocked.Increment(ref Calls);
            return run(session, token, cancellationToken);
        }

        public Task<CatalogOperationResult> RunInitialAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default,
            Action<CatalogVerificationRunProgress>? progress = null,
            bool isAutomatic = false
        )
        {
            Assert.True(isAutomatic);
            return Initial?.Invoke(session, token, cancellationToken)
                ?? throw new InvalidOperationException("Initial run was not requested.");
        }
    }
}
