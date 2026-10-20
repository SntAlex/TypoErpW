using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web.Components;
using TypoErp.Web.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();

builder
    .Services.AddOptions<DatabaseOptions>()
    .BindConfiguration("ConnectionStrings")
    .Validate(
        options => DatabaseConfiguration.IsValid(options.App),
        "Задайте корректную конфигурацию ConnectionStrings:App."
    )
    .ValidateOnStart();

builder
    .Services.AddOptions<StorageOptions>()
    .BindConfiguration("Storage")
    .Validate(
        options => options.IsValid(),
        "Проверьте поставщика Fake и пути в настройках Storage."
    )
    .ValidateOnStart();
builder.Services.AddDbContextFactory<CatalogDbContext>(
    (services, options) =>
        options.UseNpgsql(services.GetRequiredService<IOptions<DatabaseOptions>>().Value.App)
);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<IStorage>(_ => new FakeStorage());

var app = builder.Build();
app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapHealthChecks("/health");
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation(
        "Приложение запущено. Среда: {Environment}; поставщик хранилища: {StorageProvider}",
        app.Environment.EnvironmentName,
        "Fake"
    )
);
app.Run();

public partial class Program;
