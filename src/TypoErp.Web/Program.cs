using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web;
using TypoErp.Web.Access;
using TypoErp.Web.Catalog;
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
builder.Services.AddAccess(services =>
    services.GetRequiredService<IOptions<DatabaseOptions>>().Value.App
);
builder.Services.AddOptions<CatalogLeaseOptions>().BindConfiguration("EditingLease");
if (setupMode)
{
    // This explicit mode never starts HTTP or applies migrations.
    using var setupApp = builder.Build();
    Environment.ExitCode = await AdministratorSetupConsole.RunAsync(setupApp.Services);
    return;
}

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, EmployeeAuthenticationStateProvider>();
builder.Services.AddAuthorization(options =>
{
    foreach (var permission in Enum.GetValues<EmployeePermission>())
        options.AddPolicy(
            permission.ToString(),
            policy =>
                policy
                    .RequireAuthenticatedUser()
                    .AddRequirements(new EmployeePermissionRequirement(permission))
        );
});
builder.Services.AddSingleton<IAuthorizationHandler, EmployeePermissionHandler>();
builder
    .Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "TypoErp.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/account/login";
        options.AccessDeniedPath = "/account/denied";
        options.SlidingExpiration = false;
        options.Events.OnValidatePrincipal = async context =>
        {
            if (
                !await SessionPrincipal.IsValidAsync(
                    context.Principal!,
                    context.HttpContext.RequestServices.GetRequiredService<IEmployeeAuthentication>(),
                    context.HttpContext.RequestAborted
                )
            )
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme
                );
            }
        };
    });
builder.Services.AddDataProtection().SetApplicationName("TypoErp");
builder
    .Services.AddOptions<KeyManagementOptions>()
    .Configure<IConfiguration, ILoggerFactory>(
        (options, configuration, loggerFactory) =>
            options.XmlRepository = new FileSystemXmlRepository(
                new DirectoryInfo(
                    configuration["DataProtection:KeysDirectory"]
                        ?? Path.Combine(
                            builder.Environment.ContentRootPath,
                            ".dev",
                            "data-protection"
                        )
                ),
                loggerFactory
            )
    );
builder.Services.AddMudServices();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<IStorage>(_ => new FakeStorage());
builder.Services.AddCatalogSynchronization(services =>
{
    var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
    return Path.Combine(storage.Root, storage.CatalogDirectory);
});

builder.Services.AddHostedService<CatalogVerificationRecoveryStartup>();
builder.Services.AddHostedService<CatalogNameRecoveryStartup>();
builder.Services.AddHostedService<CatalogIdentityRecoveryStartup>();
builder.Services.AddHostedService<CatalogEmptyTagRecoveryStartup>();
builder.Services.AddSingleton<CatalogVerificationWorker>();
builder.Services.AddSingleton<ICatalogInitialVerificationScheduler>(services =>
    services.GetRequiredService<CatalogVerificationWorker>()
);
builder.Services.AddHostedService(services =>
    services.GetRequiredService<CatalogVerificationWorker>()
);

var app = builder.Build();
app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapAccountEndpoints();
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
