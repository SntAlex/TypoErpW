using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Components.Pages;

namespace TypoErp.Tests;

public sealed class CatalogSynchronizationStatusTests
{
    [Theory]
    [InlineData(CatalogSynchronizationPhase.Unknown, "сверка ещё не выполнялась")]
    [InlineData(
        CatalogSynchronizationPhase.Running,
        "Предыдущий результат не подтверждает актуальность"
    )]
    [InlineData(CatalogSynchronizationPhase.Completed, "завершён успешно")]
    [InlineData(CatalogSynchronizationPhase.Failed, "Требуется повторная сверка")]
    public async Task RendersPhaseAndHistoricalUtcTime(
        CatalogSynchronizationPhase phase,
        string message
    )
    {
        var state = new StateReader
        {
            State = new(phase, new DateTimeOffset(2026, 10, 22, 11, 30, 0, TimeSpan.FromHours(7))),
        };
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<CatalogSynchronizationStatus>();
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains(message, html);
            Assert.Contains("22.10.2026 04:30:00", html);
            Assert.Contains("не заменяет аренду", html);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollReplacesPreviousSuccessWhenAccessOrReadFails(bool throws)
    {
        var state = new StateReader
        {
            State = new(CatalogSynchronizationPhase.Completed, DateTimeOffset.UtcNow),
        };
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        var root = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<CatalogSynchronizationStatus>()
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
            Assert.Contains("Состояние сверки недоступно", html);
            Assert.DoesNotContain("завершён успешно", html);
            Assert.DoesNotContain("Последняя успешная сверка в текущем процессе", html);
        });
    }

    private static ServiceProvider Services(StateReader state) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<ICatalogSynchronizationState>(state)
            .AddSingleton<AuthenticationStateProvider, AnonymousState>()
            .BuildServiceProvider();

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class StateReader : ICatalogSynchronizationState
    {
        public CatalogSynchronizationState? State { get; set; }
        public bool Throws { get; set; }
        public TaskCompletionSource? Polled { get; set; }

        public Task<CatalogSynchronizationState?> GetStateAsync(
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
