using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Components.Pages;

namespace TypoErp.Tests;

public sealed class CatalogVerificationStatusTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 0)]
    [InlineData(5, 2)]
    [InlineData(5, 5)]
    public async Task RendersIndexedTrustWithoutClaimingFullReadSuccess(int total, int verified)
    {
        var state = new StateReader { State = new(total, verified) };
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<CatalogVerificationStatus>();
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains($"Подтверждено файлов SHA-256: {verified} из {total}.", html);
            Assert.Contains("не показывают ход или успех нового полного чтения", html);
            Assert.Equal(total == 0, html.Contains("нет файлов для проверки"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollReplacesPreviousSuccessWhenAccessOrReadFails(bool throws)
    {
        var state = new StateReader { State = new(5, 5) };
        await using var services = Services(state);
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        var root = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<CatalogVerificationStatus>()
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
            Assert.Contains("Прогресс проверки содержимого недоступен", html);
            Assert.DoesNotContain("Подтверждено файлов", html);
        });
    }

    [Fact]
    public async Task PollUpdatesCountsAndStopsAfterDisposal()
    {
        var state = new StateReader { State = new(5, 1) };
        await using var services = Services(state);
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var root = await renderer.Dispatcher.InvokeAsync(() =>
                renderer.RenderComponentAsync<CatalogVerificationStatus>()
            );
            var polled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                state.State = new(5, 3);
                state.Polled = polled;
            });
            await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await renderer.Dispatcher.InvokeAsync(() =>
                Assert.Contains("3 из 5", WebUtility.HtmlDecode(root.ToHtmlString()))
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
            .AddSingleton<ICatalogVerificationProgress>(state)
            .AddSingleton<AuthenticationStateProvider, AnonymousState>()
            .BuildServiceProvider();

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class StateReader : ICatalogVerificationProgress
    {
        public CatalogVerificationProgress? State { get; set; }
        public bool Throws { get; set; }
        public TaskCompletionSource? Polled { get; set; }

        public Task<CatalogVerificationProgress?> GetProgressAsync(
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
