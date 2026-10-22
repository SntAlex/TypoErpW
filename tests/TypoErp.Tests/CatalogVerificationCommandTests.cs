using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Catalog;
using TypoErp.Web.Components.Pages;

namespace TypoErp.Tests;

public sealed class CatalogVerificationCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderingDoesNotStartWorkAndDisposalDoesNotCancelHost(bool hasToken)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new CatalogVerificationWorker(
            new Verification(entered, finish),
            NullLogger<CatalogVerificationWorker>.Instance
        );
        await worker.StartAsync(default);
        try
        {
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(worker)
                .AddSingleton<AuthenticationStateProvider, AnonymousState>()
                .BuildServiceProvider();
            var renderer = new HtmlRenderer(
                services,
                services.GetRequiredService<ILoggerFactory>()
            );
            Task<CatalogVerificationCommandResult>? completion = null;
            try
            {
                var token = new CatalogLeaseToken(Guid.NewGuid(), Guid.NewGuid(), 1);
                await renderer.Dispatcher.InvokeAsync(async () =>
                {
                    var root = await renderer.RenderComponentAsync<CatalogVerificationCommand>(
                        ParameterView.FromDictionary(
                            new Dictionary<string, object?> { ["Token"] = hasToken ? token : null }
                        )
                    );
                    var html = WebUtility.HtmlDecode(root.ToHtmlString());
                    Assert.Contains("Полностью проверить содержимое всех файлов", html);
                    Assert.Contains("Проверка заново читает все файлы в фоне", html);
                    Assert.Equal(!hasToken, html.Contains("disabled"));
                    Assert.False(entered.Task.IsCompleted);
                });
                completion = worker.TryStartFull(null, token);
                Assert.NotNull(completion);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await renderer.DisposeAsync();
            }
            Assert.False(completion!.IsCompleted);
            finish.SetResult();
            Assert.Equal(
                CatalogVerificationPhase.Completed,
                (await completion.WaitAsync(TimeSpan.FromSeconds(5))).Phase
            );
        }
        finally
        {
            finish.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class Verification(TaskCompletionSource entered, TaskCompletionSource finish)
        : ICatalogContentVerification
    {
        public async Task<CatalogContentVerificationResult> RunFullAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default,
            Action<CatalogVerificationRunProgress>? progress = null
        )
        {
            entered.SetResult();
            await finish.Task.WaitAsync(cancellationToken);
            return new(CatalogOperationResult.Completed, 2);
        }

        public Task<CatalogOperationResult> RunInitialAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CancellationToken cancellationToken = default,
            Action<CatalogVerificationRunProgress>? progress = null,
            bool isAutomatic = false
        ) => throw new InvalidOperationException();
    }
}
