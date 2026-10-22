using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class ConfigurationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Password=sentinel-secret")]
    [InlineData("Host=db;Database=typoerp_dev;Username=typoerp")]
    [InlineData("invalid=sentinel-secret")]
    public void IncompleteOrMalformedDatabaseSettingsAreRejected(string? value)
    {
        Assert.False(DatabaseConfiguration.IsValid(value));
    }

    [Fact]
    public async Task LoginAndHealthAreAvailableAndHomeRequiresAuthentication()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<IStorage>();
        Assert.IsType<FakeStorage>(storage);
        Assert.Same(storage, factory.Services.GetRequiredService<IStorage>());
        var home = await client.GetStringAsync("/");
        Assert.Contains("lang=\"ru\"", home);
        Assert.Contains("Вход в TypoErp", System.Net.WebUtility.HtmlDecode(home));
        Assert.Contains("name=\"__RequestVerificationToken\"", home);
        Assert.Contains("MudBlazor.min.js", home);
        Assert.Contains("blazor.web.js", home);
        Assert.DoesNotContain("\"type\":\"server\"", home);
        using var noRedirect = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var protectedHome = await noRedirect.GetAsync("/");
        Assert.Equal(System.Net.HttpStatusCode.Redirect, protectedHome.StatusCode);
        Assert.StartsWith(
            "http://localhost/account/login",
            protectedHome.Headers.Location!.ToString()
        );
        Assert.Equal("Healthy", await client.GetStringAsync("/health"));
        using var missing = await client.GetAsync("/missing");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains(
            "Страница не найдена",
            System.Net.WebUtility.HtmlDecode(await missing.Content.ReadAsStringAsync())
        );
    }

    [Fact]
    public async Task CatalogContextsAreIndependentAndInitiallyClosed()
    {
        await using var factory = CreateFactory();
        var contexts = factory.Services.GetRequiredService<IDbContextFactory<CatalogDbContext>>();
        await using var first = await contexts.CreateDbContextAsync();
        await using var second = await contexts.CreateDbContextAsync();
        Assert.NotSame(first, second);
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", first.Database.ProviderName);
        Assert.Equal(System.Data.ConnectionState.Closed, first.Database.GetDbConnection().State);
        first.Products.Add(new CatalogProduct());
        Assert.Empty(second.ChangeTracker.Entries());
    }

    [Fact]
    public async Task AccessContextsAreScopedAndDoNotConnectAtStartup()
    {
        await using var factory = CreateFactory();
        await using var firstScope = factory.Services.CreateAsyncScope();
        await using var secondScope = factory.Services.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var second = secondScope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.NotSame(first, second);
        Assert.Same(first, firstScope.ServiceProvider.GetRequiredService<AccessDbContext>());
        Assert.Equal(System.Data.ConnectionState.Closed, first.Database.GetDbConnection().State);
        Assert.Empty(first.ChangeTracker.Entries());
        first.Users.Add(new Employee { UserName = "test" });
        Assert.Empty(second.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData("ConnectionStrings:App", "invalid=sentinel-secret")]
    [InlineData("Storage:Provider", "Local")]
    [InlineData("Storage:Root", "relative")]
    [InlineData("Storage:CatalogDirectory", "../catalog")]
    [InlineData("Storage:ControlDirectory", "catalog")]
    [InlineData("EditingLease:LeaseTimeoutSeconds", "0")]
    [InlineData("EditingLease:HeartbeatIntervalSeconds", "0")]
    [InlineData("EditingLease:HeartbeatIntervalSeconds", "300")]
    public void InvalidConfigurationStopsStartupWithoutExposingValues(string key, string value)
    {
        using var factory = CreateFactory(key, value);
        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.DoesNotContain("sentinel-secret", error.ToString());
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string? key = null,
        string? value = null
    ) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            // These configuration tests deliberately use an unreachable database.
            // Real startup recovery is exercised separately against TestDatabase.
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ICatalogVerificationRecovery, ConfigurationRecovery>();
                services.AddSingleton<ICatalogIdentityRecovery, ConfigurationRecovery>();
                services.AddSingleton<ICatalogEmptyTagRecovery, ConfigurationRecovery>();
                services.AddSingleton<ICatalogNameRecovery, ConfigurationRecovery>();
            });
            builder.ConfigureAppConfiguration(
                (_, configuration) =>
                {
                    var values = new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:App"] =
                            "Host=unused;Database=unused;Username=unused;Password=unused",
                        ["Storage:Provider"] = "Fake",
                        ["Storage:Root"] = "/storage",
                        ["Storage:CatalogDirectory"] = "catalog",
                        ["Storage:ControlDirectory"] = ".typoerp",
                    };
                    if (key is not null)
                        values[key] = value;
                    configuration.AddInMemoryCollection(values);
                }
            );
        });

    private sealed class ConfigurationRecovery
        : ICatalogVerificationRecovery,
            ICatalogIdentityRecovery,
            ICatalogEmptyTagRecovery,
            ICatalogNameRecovery
    {
        public Task RenameAsync(
            TypoErp.Application.Storage.StorageEntry source,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task<int> RecoverAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }
}
