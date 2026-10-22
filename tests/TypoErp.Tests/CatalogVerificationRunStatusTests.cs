using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Components.Pages;

namespace TypoErp.Tests;

public sealed class CatalogVerificationRunStatusTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private static readonly DateTimeOffset Started = new(
        2026,
        10,
        22,
        18,
        0,
        0,
        TimeSpan.FromHours(7)
    );

    private static CatalogVerificationState State(
        CatalogVerificationPhase phase = CatalogVerificationPhase.Running,
        bool full = false,
        CatalogVerificationRunProgress? progress = null,
        CatalogOperationResult? result = null
    ) =>
        new(
            RunId,
            full,
            phase,
            Started,
            phase == CatalogVerificationPhase.Running ? null : Started.AddMinutes(1),
            progress,
            result,
            "Internal error /secret/path"
        );

    [Theory]
    [InlineData(CatalogVerificationPhase.Running, "Итог прохода ещё не подтверждён")]
    [InlineData(CatalogVerificationPhase.Completed, "завершён успешно")]
    [InlineData(CatalogVerificationPhase.Failed, "завершился ошибкой")]
    [InlineData(CatalogVerificationPhase.Cancelled, "отменён")]
    [InlineData(CatalogVerificationPhase.Rejected, "не подтверждён")]
    public async Task RendersOutcomeWithoutInferringSuccessFromProcessedFiles(
        CatalogVerificationPhase phase,
        string expected
    )
    {
        var state = new StateReader { State = State(phase, progress: new(5, 5, 3)) };
        await RenderAsync(
            state,
            html =>
            {
                Assert.Contains(expected, html);
                Assert.Contains(RunId.ToString(), html);
                Assert.Contains("22.10.2026 11:00:00", html);
                Assert.Contains("Первичная проверка", html);
                Assert.Contains("Обработано файлов в этом проходе: 5 из 5.", html);
                Assert.Contains("Новых чтений с сохранением результата: 3.", html);
                Assert.Contains("Пропущено ранее подтверждённых: 2.", html);
                Assert.Contains("не текущее доверие индекса", html);
                Assert.DoesNotContain("Internal error", html);
                Assert.DoesNotContain("/secret/path", html);
                Assert.Equal(
                    phase != CatalogVerificationPhase.Running,
                    html.Contains("Окончание (UTC)")
                );
                Assert.Equal(
                    phase == CatalogVerificationPhase.Completed,
                    html.Contains("завершён успешно")
                );
                if (phase == CatalogVerificationPhase.Running)
                    Assert.Contains("При перезапуске прерванный проход", html);
            }
        );
    }

    [Theory]
    [InlineData(CatalogOperationResult.IdentityConflict, "неоднозначная идентичность товаров")]
    [InlineData(CatalogOperationResult.Denied, "доступ запрещён")]
    [InlineData(CatalogOperationResult.LeaseLost, "аренда потеряна")]
    [InlineData(CatalogOperationResult.SynchronizationRequired, "требуется структурная сверка")]
    public async Task RendersReasonForLateRejection(CatalogOperationResult result, string expected)
    {
        await RenderAsync(
            new() { State = State(CatalogVerificationPhase.Rejected, result: result) },
            html =>
            {
                Assert.Contains(expected, html);
                Assert.DoesNotContain("завершён успешно", html);
            }
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RendersModeBeforeFirstCheckpoint(bool full)
    {
        await RenderAsync(
            new() { State = State(full: full) },
            html =>
            {
                Assert.Contains(
                    full
                        ? "Полная проверка с новым чтением всех файлов"
                        : "Первичная проверка с продолжением по контрольным точкам",
                    html
                );
                Assert.Contains("Прогресс этого прохода ещё не сохранён", html);
                Assert.DoesNotContain("Обработано файлов", html);
            }
        );
    }

    [Fact]
    public async Task MissingStateDoesNotClaimOperationNeverStarted()
    {
        await RenderAsync(
            new(),
            html =>
            {
                Assert.Contains(
                    "Сведения о последнем проходе недоступны или проход ещё не запускался",
                    html
                );
                Assert.DoesNotContain("Проход (ID)", html);
                Assert.DoesNotContain("завершён успешно", html);
            }
        );
    }

    [Fact]
    public async Task EmptyIndexDoesNotImplySuccess()
    {
        await RenderAsync(
            new() { State = State(progress: new(0, 0, 0)) },
            html =>
            {
                Assert.Contains("Обработано файлов в этом проходе: 0 из 0.", html);
                Assert.DoesNotContain("завершён успешно", html);
            }
        );
    }

    private static async Task RenderAsync(StateReader state, Action<string> assert)
    {
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<CatalogVerificationRunStatus>();
            assert(WebUtility.HtmlDecode(root.ToHtmlString()));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollReplacesPreviousSuccessWhenAccessOrReadFails(bool throws)
    {
        var state = new StateReader
        {
            State = State(CatalogVerificationPhase.Completed, progress: new(5, 5, 5)),
        };
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        var root = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<CatalogVerificationRunStatus>()
        );
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            state.State = null;
            state.Throws = throws;
            state.Polled = polled;
        });
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("Сведения о последнем проходе недоступны", html);
            Assert.DoesNotContain(RunId.ToString(), html);
            Assert.DoesNotContain("завершён успешно", html);
        });
    }

    [Fact]
    public async Task PollUpdatesCountsAndStopsAfterDisposal()
    {
        var state = new StateReader { State = State(progress: new(5, 1, 1)) };
        await using var services = Services(state);
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var root = await renderer.Dispatcher.InvokeAsync(() =>
                renderer.RenderComponentAsync<CatalogVerificationRunStatus>()
            );
            var polled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                state.State = State(CatalogVerificationPhase.Completed, progress: new(5, 5, 5));
                state.Polled = polled;
            });
            await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await renderer.Dispatcher.InvokeAsync(() =>
                Assert.Contains("завершён успешно", WebUtility.HtmlDecode(root.ToHtmlString()))
            );
        }
        finally
        {
            await renderer.DisposeAsync();
        }
        var afterDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        state.Polled = afterDispose;
        // Wait one polling interval: disposal must have stopped and awaited the polling loop.
        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        Assert.False(afterDispose.Task.IsCompleted);
    }

    private static ServiceProvider Services(StateReader state) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<ICatalogVerificationState>(state)
            .AddSingleton<AuthenticationStateProvider, AnonymousState>()
            .BuildServiceProvider();

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class StateReader : ICatalogVerificationState
    {
        public CatalogVerificationState? State { get; set; }
        public bool Throws { get; set; }
        public TaskCompletionSource? Polled { get; set; }

        public Task<CatalogVerificationState?> GetLatestAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        )
        {
            Polled?.TrySetResult();
            if (Throws)
                throw new IOException("Test read failure");
            return Task.FromResult(State);
        }
    }
}
