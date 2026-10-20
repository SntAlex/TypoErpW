using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web;
using TypoErp.Web.Components;
using TypoErp.Web.Configuration;

var setupMode = args.Contains("--create-admin", StringComparer.Ordinal);
if (setupMode && args.Length != 1)
{
    Console.Error.WriteLine(
        "Команда --create-admin не принимает дополнительные аргументы. Логин и пароль вводятся интерактивно."
    );
    Environment.ExitCode = 1;
    return;
}
var builder = WebApplication.CreateBuilder(setupMode ? [] : args);
builder.Logging.ClearProviders();
if (!setupMode)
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
builder.Services.AddAccess(builder.Configuration.GetConnectionString("App") ?? "");
if (setupMode)
{
    // This explicit mode never starts HTTP or applies migrations.
    using var setupApp = builder.Build();
    Environment.ExitCode = await AdministratorSetupConsole.RunAsync(setupApp.Services);
    return;
}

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
