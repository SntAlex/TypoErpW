using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Catalog;
using TypoErp.Web.Components.Pages;

namespace TypoErp.Tests;

public sealed class CatalogSettingsFormTests
{
    [Fact]
    public void EditorPreservesListsFlagsAndLimitsAndAllowsEmptyList()
    {
        var original = new CatalogSynchronizationSettings(
            new()
            {
                NameLimits = new()
                {
                    MaxComponentCharacters = 100,
                    MaxComponentUtf8Bytes = 200,
                    MaxPathCharacters = 500,
                    MaxPathUtf8Bytes = 1000,
                },
                ImageExtensions = ["png", "webp"],
                VideoExtensions = [],
                IgnoredFileNames = ["file with spaces.txt", "Thumbs.db"],
                IgnoreAppleDouble = false,
            },
            true
        );
        var model = CatalogSettingsModel.FromSettings(original);
        model.ImageExtensions = " png\r\n\n webp \n";
        var actual = model.ToSettings();
        Assert.Equal(original.Validation.NameLimits, actual.Validation.NameLimits);
        Assert.Equal(original.Validation.ImageExtensions, actual.Validation.ImageExtensions);
        Assert.Equal(original.Validation.VideoExtensions, actual.Validation.VideoExtensions);
        Assert.Equal(original.Validation.IgnoredFileNames, actual.Validation.IgnoredFileNames);
        Assert.False(actual.Validation.IgnoreAppleDouble);
        Assert.True(actual.AutoNormalizeNames);
    }

    [Fact]
    public void EditorRejectsNonpositiveLimitsWithRussianMessages()
    {
        var model = CatalogSettingsModel.FromSettings(new(new(), false));
        model.MaxComponentCharacters = 0;
        model.MaxComponentUtf8Bytes = -1;
        model.MaxPathCharacters = 0;
        model.MaxPathUtf8Bytes = 0;
        var errors = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(model, new(model), errors, true));
        Assert.Equal(4, errors.Count);
        Assert.All(
            errors,
            error => Assert.Contains("должен быть положительным", error.ErrorMessage)
        );
    }

    [Theory]
    [InlineData("loaded")]
    [InlineData("denied")]
    [InlineData("failed")]
    public async Task FormShowsPersistedSettingsOrSafeReadFailure(string scenario)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NavigationManager, TestNavigation>()
            .AddSingleton<AuthenticationStateProvider, AnonymousState>()
            .AddSingleton<ICatalogSynchronizationSettings>(new SettingsReader(scenario))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(
            services,
            services.GetRequiredService<ILoggerFactory>()
        );
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<CatalogSettingsForm>(
                ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["CanSave"] = false }
                )
            );
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            if (scenario == "loaded")
            {
                Assert.Contains("Сохранить настройки и выполнить сверку", html);
                Assert.Contains("Расширения изображений", html);
                Assert.Contains("png", html);
                Assert.Contains("disabled", html);
            }
            else
            {
                Assert.Contains(
                    scenario == "denied" ? "Нет доступа" : "Не удалось загрузить",
                    html
                );
                Assert.DoesNotContain("Сохранить настройки и выполнить сверку", html);
            }
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() =>
            Initialize("http://localhost/", "http://localhost/catalog/lease");

        protected override void NavigateToCore(string uri, bool forceLoad) =>
            throw new NotSupportedException();
    }

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class SettingsReader(string scenario) : ICatalogSynchronizationSettings
    {
        public Task<CatalogSynchronizationSettings?> ReadAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        ) =>
            scenario == "failed"
                ? throw new IOException("Test failure")
                : Task.FromResult<CatalogSynchronizationSettings?>(
                    scenario == "denied" ? null : new(new(), true)
                );

        public Task<CatalogOperationResult> SaveAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CatalogSynchronizationSettings settings,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
