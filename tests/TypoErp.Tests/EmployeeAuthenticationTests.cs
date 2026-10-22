using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Infrastructure.Access;
using TypoErp.Web.Access;

namespace TypoErp.Tests;

[CollectionDefinition("AccessDatabase", DisableParallelization = true)]
public sealed class AccessDatabaseCollection;

[Trait("Category", "Integration")]
[Collection("AccessDatabase")]
public sealed class EmployeeAuthenticationTests(AccessDatabaseFixture fixture)
    : IClassFixture<AccessDatabaseFixture>,
        IClassFixture<CatalogDatabaseFixture>
{
    private const string Password = "Test-only!Session42";

    private WebApplicationFactory<Program> CreateFactory(
        string? keysDirectory = null,
        SaveChangesInterceptor? interceptor = null
    )
    {
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration(
                (_, configuration) =>
                    configuration.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["ConnectionStrings:App"] = settings.ConnectionString,
                            ["Storage:Provider"] = "Fake",
                            ["Storage:Root"] = "/storage",
                            ["Storage:CatalogDirectory"] = "catalog",
                            ["Storage:ControlDirectory"] = ".typoerp",
                            ["DataProtection:KeysDirectory"] =
                                keysDirectory
                                ?? Path.Combine(
                                    "/workspace/.dev/data-protection/tests",
                                    Guid.NewGuid().ToString()
                                ),
                        }
                    )
            );
            if (interceptor is not null)
                builder.ConfigureServices(services =>
                    services.ConfigureDbContext<AccessDbContext>(options =>
                        options.AddInterceptors(interceptor)
                    )
                );
        });
    }

    private async Task<Guid> ResetAndSeedAsync()
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Audit.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
        Assert.True(
            (
                await scope
                    .ServiceProvider.GetRequiredService<IFirstAdministratorSetup>()
                    .CreateAsync("Администратор", Password)
            ).Succeeded
        );
        return (await db.Users.SingleAsync()).Id;
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(
            new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") }
        );

    private static async Task<string> TokenAsync(HttpClient client, string path)
    {
        var html = await client.GetStringAsync(path);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(token.Success);
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static Task<HttpResponseMessage> SignInAsync(
        HttpClient client,
        string token,
        string login = "администратор",
        string password = Password,
        string path = "/account/sign-in"
    ) =>
        client.PostAsync(
            path,
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["login"] = login,
                    ["password"] = password,
                    ["__RequestVerificationToken"] = token,
                }
            )
        );

    [Theory]
    [InlineData("http://localhost")]
    [InlineData("https://localhost")]
    public async Task HttpSignInAndSignOutSetCookieAndRecordAudit(string baseAddress)
    {
        var employeeId = await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        client.BaseAddress = new Uri(baseAddress);
        var token = await TokenAsync(client, "/account/login");
        using var signIn = await SignInAsync(
            client,
            token,
            path: "/account/sign-in?returnUrl=https://example.org"
        );
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal("/", signIn.Headers.Location!.ToString());
        var cookie = Assert.Single(
            signIn.Headers.GetValues("Set-Cookie"),
            x => x.StartsWith("TypoErp.Session=")
        );
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        if (baseAddress.StartsWith("https:", StringComparison.Ordinal))
            Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        else
            Assert.DoesNotContain("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Password, cookie);
        Assert.DoesNotContain("Администратор", cookie);
        var home = await client.GetStringAsync("/");
        Assert.Contains("Каталог товаров", WebUtility.HtmlDecode(home));
        Assert.Contains("mud-typography", home);
        Assert.Contains("\"type\":\"server\"", home);
        using var signOut = await client.PostAsync(
            "/account/logout",
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = await TokenAsync(client, "/"),
                }
            )
        );
        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        Assert.Equal("/account/login", signOut.Headers.Location!.ToString());
        Assert.Contains(
            signOut.Headers.GetValues("Set-Cookie"),
            x => x.StartsWith("TypoErp.Session=;")
        );
        using var anonymousHome = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, anonymousHome.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var audit = await db
            .Audit.Where(x => x.Action == "SignIn" || x.Action == "SignOut")
            .ToListAsync();
        Assert.Equal(2, audit.Count);
        Assert.All(
            audit,
            record =>
            {
                Assert.Equal(employeeId, record.EmployeeId);
                Assert.Equal(employeeId, record.ObjectId);
                Assert.Equal("Succeeded", record.Result);
                Assert.InRange(
                    record.OccurredAt,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow
                );
            }
        );
        var serialized = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain(Password, serialized);
        Assert.DoesNotContain("Администратор", serialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedEmployeeCanSignOutWithoutBusinessPermissions(bool revokeAfterSignIn)
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        Guid employeeId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
            var employee = new Employee { UserName = "БезПрав" };
            Assert.True((await manager.CreateAsync(employee, Password)).Succeeded);
            employeeId = employee.Id;
            if (revokeAfterSignIn)
            {
                Assert.True(
                    (
                        await manager.AddClaimsAsync(
                            employee,
                            [
                                new("typoerp:permission", "View"),
                                new("typoerp:permission", "ManageEmployees"),
                            ]
                        )
                    ).Succeeded
                );
            }
        }
        using var client = CreateClient(factory);
        using var signIn = await SignInAsync(
            client,
            await TokenAsync(client, "/account/login"),
            "БезПрав"
        );
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        if (revokeAfterSignIn)
        {
            foreach (var path in new[] { "/", "/employees" })
            {
                using var allowed = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            }
            await using var scope = factory.Services.CreateAsyncScope();
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
            var employee = (await manager.FindByIdAsync(employeeId.ToString()))!;
            Assert.True(
                (
                    await manager.RemoveClaimsAsync(
                        employee,
                        await manager.GetClaimsAsync(employee)
                    )
                ).Succeeded
            );
        }
        foreach (var path in new[] { "/", "/employees" })
        {
            using var denied = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.StartsWith(
                "https://localhost/account/denied",
                denied.Headers.Location!.ToString()
            );
        }
        var html = await client.GetStringAsync("/account/denied");
        var form = Regex.Match(
            html,
            "<form[^>]*action=\"/account/logout\"[^>]*>.*?</form>",
            RegexOptions.Singleline
        );
        Assert.True(form.Success, "На странице отказа отсутствует форма выхода.");
        Assert.Contains("method=\"post\"", form.Value);
        Assert.Contains("Выйти", WebUtility.HtmlDecode(form.Value));
        var token = Regex.Match(
            form.Value,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\""
        );
        Assert.True(token.Success);
        Assert.DoesNotContain("\"type\":\"server\"", html);

        using var getLogout = await client.GetAsync("/account/logout");
        Assert.Equal(HttpStatusCode.NotFound, getLogout.StatusCode);
        foreach (var invalidToken in new[] { "", "forged" })
        {
            using var rejected = await client.PostAsync(
                "/account/logout",
                new FormUrlEncodedContent(
                    new Dictionary<string, string> { ["__RequestVerificationToken"] = invalidToken }
                )
            );
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.False(rejected.Headers.TryGetValues("Set-Cookie", out _));
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.False(
                await scope
                    .ServiceProvider.GetRequiredService<AccessDbContext>()
                    .Audit.AnyAsync(x => x.Action == "SignOut")
            );
        }
        using var stillAuthenticated = await client.GetAsync("/");
        Assert.StartsWith(
            "https://localhost/account/denied",
            stillAuthenticated.Headers.Location!.ToString()
        );
        using var signOut = await client.PostAsync(
            "/account/logout",
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
                }
            )
        );
        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        Assert.Equal("/account/login", signOut.Headers.Location!.ToString());
        Assert.Contains(
            signOut.Headers.GetValues("Set-Cookie"),
            x => x.StartsWith("TypoErp.Session=;")
        );
        foreach (var path in new[] { "/", "/employees" })
        {
            using var anonymous = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
            Assert.StartsWith(
                "https://localhost/account/login",
                anonymous.Headers.Location!.ToString()
            );
        }
        await using var verification = factory.Services.CreateAsyncScope();
        var audit = await verification
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Audit.SingleAsync(x => x.Action == "SignOut");
        Assert.Equal(employeeId, audit.EmployeeId);
        Assert.Equal(employeeId, audit.ObjectId);
        Assert.Equal("Succeeded", audit.Result);
    }

    [Theory]
    [InlineData("unknown", Password, false)]
    [InlineData("Администратор", "wrong", false)]
    [InlineData("Администратор", Password, true)]
    [InlineData("admin\uFFFE", Password, false)]
    public async Task RejectedSignInHasGenericRussianMessageAndAudit(
        string login,
        string password,
        bool disabled
    )
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        if (disabled)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Users.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.IsEnabled, false));
        }
        using var client = CreateClient(factory);
        using var response = await SignInAsync(
            client,
            await TokenAsync(client, "/account/login"),
            login,
            password
        );
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account/login?error=invalid", response.Headers.Location!.ToString());
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(response.Headers.Location));
        Assert.Contains("Не удалось войти. Проверьте логин и пароль.", page);
        Assert.DoesNotContain("value=\"" + login, page);
        Assert.DoesNotContain(password, page);
        await using var verification = factory.Services.CreateAsyncScope();
        var audit = await verification
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Audit.SingleAsync(x => x.Action == "SignIn");
        Assert.Equal("Rejected", audit.Result);
        Assert.DoesNotContain(password, JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(login, JsonSerializer.Serialize(audit));
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public async Task InvalidUnicodeApplicationInputIsAuditedWithoutException(int codeUnit)
    {
        await ResetAndSeedAsync();
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var authentication = scope.ServiceProvider.GetRequiredService<IEmployeeAuthentication>();
        Assert.Null(await authentication.AuthenticateAsync("admin" + (char)codeUnit, Password));
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var audit = await db.Audit.SingleAsync(x => x.Action == "SignIn");
        Assert.Equal("Rejected", audit.Result);
        Assert.Null(audit.EmployeeId);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public async Task ExpandingNormalizedLoginRespectsStorageBoundary(int count, bool accepted)
    {
        await ResetAndSeedAsync();
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var login = new string('\u0958', count);
        if (accepted)
        {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
            Assert.True(
                (await manager.CreateAsync(new Employee { UserName = login }, Password)).Succeeded
            );
        }
        var result = await scope
            .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
            .AuthenticateAsync(login, Password);
        Assert.Equal(accepted, result is not null);
        var audit = await db.Audit.SingleAsync(x => x.Action == "SignIn");
        Assert.Equal(accepted ? "Succeeded" : "Rejected", audit.Result);
    }

    [Fact]
    public async Task CsrfAndGetRequestsCannotChangeAuthentication()
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var missing = await SignInAsync(client, "");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        var token = await TokenAsync(client, "/account/login");
        using var invalid = await SignInAsync(client, "forged");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var otherClient = CreateClient(factory);
        using var mismatched = await SignInAsync(otherClient, token);
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        using var signIn = await SignInAsync(client, token);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        using var signOutGet = await client.GetAsync("/account/logout");
        Assert.Equal(HttpStatusCode.NotFound, signOutGet.StatusCode);
        using var signOutPost = await client.PostAsync(
            "/account/logout",
            new FormUrlEncodedContent([])
        );
        Assert.Equal(HttpStatusCode.BadRequest, signOutPost.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        using var register = await otherClient.GetAsync("/account/register");
        Assert.Equal(HttpStatusCode.NotFound, register.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Single(await db.Audit.Where(x => x.Action == "SignIn").ToListAsync());
        Assert.False(await db.Audit.AnyAsync(x => x.Action == "SignOut"));
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("stamp")]
    public async Task ChangedEmployeeRevokesExistingCookieAndCircuitState(string change)
    {
        var employeeId = await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var response = await SignInAsync(client, await TokenAsync(client, "/account/login"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        ClaimsPrincipal principal;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            var employee = await db.Users.SingleAsync();
            principal = SessionPrincipal.Create(
                new(employeeId, employee.UserName!, employee.SecurityStamp!),
                DateTimeOffset.UtcNow.AddHours(1)
            );
        }
        using var provider = new TestAuthenticationStateProvider(
            factory.Services.GetRequiredService<ILoggerFactory>(),
            factory.Services.GetRequiredService<IServiceScopeFactory>()
        );
        var state = new AuthenticationState(principal);
        Assert.True(await provider.ValidateAsync(state));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (change == "disable")
                await db.Users.ExecuteUpdateAsync(setters =>
                    setters.SetProperty(x => x.IsEnabled, false)
                );
            else if (change == "delete")
                await db.Users.ExecuteDeleteAsync();
            else
            {
                var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
                Assert.True(
                    (await manager.UpdateSecurityStampAsync(await db.Users.SingleAsync())).Succeeded
                );
            }
        }
        Assert.False(await provider.ValidateAsync(state));
        using var home = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Contains(
            home.Headers.GetValues("Set-Cookie"),
            x => x.StartsWith("TypoErp.Session=;")
        );
    }

    [Fact]
    public async Task ExpiredAndMalformedPrincipalsAreRejectedByCircuitValidation()
    {
        var employeeId = await ResetAndSeedAsync();
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var employee = await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Users.SingleAsync();
        var authentication = scope.ServiceProvider.GetRequiredService<IEmployeeAuthentication>();
        var expired = SessionPrincipal.Create(
            new(employeeId, employee.UserName!, employee.SecurityStamp!),
            DateTimeOffset.UtcNow.AddSeconds(-1)
        );
        Assert.False(await SessionPrincipal.IsValidAsync(expired, authentication));
        Assert.False(
            await SessionPrincipal.IsValidAsync(new(new ClaimsIdentity()), authentication)
        );
        Assert.False(
            await SessionPrincipal.IsValidAsync(
                new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "bad-id")], "Cookies")),
                authentication
            )
        );
    }

    [Theory]
    [InlineData(Password)]
    [InlineData("wrong")]
    public async Task AuditFailureDoesNotIssueCookie(string password)
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory(interceptor: new RejectSignInAuditInterceptor());
        using var client = CreateClient(factory);
        using var response = await SignInAsync(
            client,
            await TokenAsync(client, "/account/login"),
            password: password
        );
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(
            response.Headers.TryGetValues("Set-Cookie", out var cookies)
                && cookies.Any(x => x.StartsWith("TypoErp.Session="))
        );
        using var home = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Audit.AnyAsync(x => x.Action == "SignIn")
        );
    }

    [Fact]
    public async Task PersistedKeysAllowCookieInNewApplicationInstance()
    {
        await ResetAndSeedAsync();
        var keys = Path.Combine("/workspace/.dev/data-protection/tests", Guid.NewGuid().ToString());
        string cookie;
        await using (var first = CreateFactory(keys))
        {
            using var client = CreateClient(first);
            using var response = await SignInAsync(
                client,
                await TokenAsync(client, "/account/login")
            );
            cookie = Assert
                .Single(
                    response.Headers.GetValues("Set-Cookie"),
                    x => x.StartsWith("TypoErp.Session=")
                )
                .Split(';')[0];
            Assert.NotEmpty(Directory.GetFiles(keys, "key-*.xml"));
        }
        await using var second = CreateFactory(keys);
        using var restartedClient = CreateClient(second);
        restartedClient.DefaultRequestHeaders.Add("Cookie", cookie);
        using var home = await restartedClient.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Contains(
            "Администратор",
            WebUtility.HtmlDecode(await home.Content.ReadAsStringAsync())
        );
    }

    [Fact]
    public async Task HttpHomeChecksCurrentViewPermissionWithoutNewSignIn()
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var signIn = await SignInAsync(client, await TokenAsync(client, "/account/login"));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        using var denied = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.StartsWith("https://localhost/account/denied", denied.Headers.Location!.ToString());
        var message = WebUtility.HtmlDecode(await client.GetStringAsync(denied.Headers.Location));
        Assert.Contains("Доступ запрещён", message);
        Assert.DoesNotContain("Каталог пока не подключён", message);
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        var employee = await db.Users.SingleAsync();
        Assert.True(
            (await manager.AddClaimAsync(employee, new("typoerp:permission", "View"))).Succeeded
        );
        using var allowed = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains(
            "Каталог пока не подключён",
            WebUtility.HtmlDecode(await allowed.Content.ReadAsStringAsync())
        );
        Assert.True(
            (await manager.RemoveClaimAsync(employee, new("typoerp:permission", "View"))).Succeeded
        );
        using var revoked = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        Assert.True(
            await db.Audit.AnyAsync(x => x.Action == "Access.View" && x.Result == "Denied")
        );
        Assert.True(
            await db.Audit.AnyAsync(x => x.Action == "Access.View" && x.Result == "Allowed")
        );
    }

    [Fact]
    public async Task EmployeePageRequiresCurrentManagementRightAndRendersRussianList()
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var anonymous = await client.GetAsync("/employees");
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.StartsWith(
            "https://localhost/account/login",
            anonymous.Headers.Location!.ToString()
        );
        using var signIn = await SignInAsync(client, await TokenAsync(client, "/account/login"));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/employees"));
        Assert.Contains("Создать сотрудника", html);
        Assert.Contains("Администратор — все права", html);
        Assert.Contains("Страница 1", html);
        Assert.DoesNotContain(Password, html);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        using var denied = await client.GetAsync("/employees");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.StartsWith("https://localhost/account/denied", denied.Headers.Location!.ToString());
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        var employee = await db.Users.SingleAsync();
        Assert.True(
            (
                await manager.AddClaimAsync(employee, new("typoerp:permission", "ManageEmployees"))
            ).Succeeded
        );
        using var allowed = await client.GetAsync("/employees");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(
            (
                await manager.RemoveClaimAsync(
                    employee,
                    new("typoerp:permission", "ManageEmployees")
                )
            ).Succeeded
        );
        using var revoked = await client.GetAsync("/employees");
        Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        Assert.True(
            await db.Audit.AnyAsync(x => x.Action == "Employees.List" && x.Result == "Succeeded")
        );
    }

    [Fact]
    public async Task PoliciesIgnorePermissionAndAdministratorClaimsInExistingPrincipal()
    {
        var id = await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var employee = await db.Users.SingleAsync();
        var principal = SessionPrincipal.Create(
            new(id, employee.UserName!, employee.SecurityStamp!),
            DateTimeOffset.UtcNow.AddHours(1)
        );
        var identity = (ClaimsIdentity)principal.Identity!;
        identity.AddClaim(new(ClaimTypes.Role, "Administrator"));
        foreach (var permission in Enum.GetValues<EmployeePermission>())
            identity.AddClaim(new("typoerp:permission", permission.ToString()));
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        foreach (var permission in Enum.GetValues<EmployeePermission>())
            Assert.False(
                (
                    await authorization.AuthorizeAsync(principal, null, permission.ToString())
                ).Succeeded
            );
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        // Clear tracked state: the grant must not restore the old administrator flag.
        db.ChangeTracker.Clear();
        employee = await db.Users.SingleAsync();
        Assert.True(
            (await manager.AddClaimAsync(employee, new("typoerp:permission", "View"))).Succeeded
        );
        Assert.True((await authorization.AuthorizeAsync(principal, null, "View")).Succeeded);
        Assert.False(
            (await authorization.AuthorizeAsync(principal, null, "ManageEmployees")).Succeeded
        );
    }

    [Fact]
    public async Task LeasePageRequiresSignInButNotViewAndSsrDoesNotReserve()
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var anonymous = await client.GetAsync("/catalog/lease");
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains("/account/login", anonymous.Headers.Location!.ToString());
        using var signIn = await SignInAsync(client, await TokenAsync(client, "/account/login"));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        var before = await db.Audit.CountAsync(x => x.Action.StartsWith("CatalogLease."));
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/catalog/lease"));
        Assert.Contains("Зарезервировать аренду", html);
        Assert.Contains("Освободить аренду", html);
        Assert.Contains("автоматически выполняется сверка каталога", html);
        Assert.Contains("href=\"/catalog/lease\"", html);
        Assert.Equal(
            before,
            await db.Audit.CountAsync(x =>
                x.Action.StartsWith("CatalogLease.") && x.Action != "CatalogLease.Read"
            )
        );
        Assert.Contains("Обновить состояние аренды", html);
        Assert.DoesNotContain("Принудительно освободить резервирование", html);
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        using var disabled = await client.GetAsync("/catalog/lease");
        Assert.Equal(HttpStatusCode.Redirect, disabled.StatusCode);
        Assert.Contains("/account/login", disabled.Headers.Location!.ToString());
    }

    [Fact]
    public async Task LeasePageShowsEnabledForceWhileAnotherEmployeesOperationIsRunning()
    {
        await ResetAndSeedAsync();
        await using var factory = CreateFactory();
        using var client = CreateClient(factory);
        using var signIn = await SignInAsync(client, await TokenAsync(client, "/account/login"));
        await using var scope = factory.Services.CreateAsyncScope();
        var auth = scope.ServiceProvider.GetRequiredService<IEmployeeAuthentication>();
        var login = (await auth.AuthenticateAsync("Администратор", Password))!;
        var admin = new AccessSession(
            login.EmployeeId,
            login.SecurityStamp,
            DateTimeOffset.UtcNow.AddHours(1)
        );
        var management = scope.ServiceProvider.GetRequiredService<IEmployeeManagement>();
        Assert.True(
            (
                await management.CreateAsync(
                    admin,
                    new("Писатель", true, [EmployeePermission.Edit], Password)
                )
            ).Succeeded
        );
        var employeeLogin = (await auth.AuthenticateAsync("Писатель", Password))!;
        var employee = new AccessSession(
            employeeLogin.EmployeeId,
            employeeLogin.SecurityStamp,
            admin.ExpiresAt
        );
        var leases = factory.Services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = factory.Services.GetRequiredService<ICatalogOperations>();
        // Other tests may leave a reservation in this shared test database.
        var previous = await leases.GetStateAsync(admin);
        if (previous.State is { EmployeeId: not null } held)
            Assert.Equal(
                CatalogLeaseResultCode.Released,
                (await leases.ForceReleaseAsync(admin, held.Generation)).Code
            );
        var token = (await leases.ReserveAsync(employee)).Token;
        Assert.NotNull(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = operations.SynchronizeAsync(
            employee,
            token,
            async _ =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var html = WebUtility.HtmlDecode(
                await client.GetStringAsync("/catalog/lease").WaitAsync(TimeSpan.FromSeconds(3))
            );
            Assert.False(running.IsCompleted);
            Assert.Contains(employee.EmployeeId.ToString(), html);
            Assert.Contains("Обновить состояние аренды", html);
            var controls = Regex.Match(html, @"<fieldset[^>]*>([\s\S]*?)</fieldset>");
            Assert.True(controls.Success);
            Assert.DoesNotContain("disabled", controls.Value.Split('>')[0]);
            var forceControl = Regex.Match(
                controls.Value,
                @"<button type=""button""[^>]*>Принудительно освободить резервирование"
            );
            Assert.True(forceControl.Success);
            Assert.DoesNotContain("disabled", forceControl.Value);
            var row = await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .CatalogLeaseReservations.AsNoTracking()
                .SingleAsync();
            Assert.Equal(token.ReservationId, row.ReservationId);
        }
        finally
        {
            finish.TrySetResult();
            await running;
            await leases.ReleaseAsync(employee, token);
        }
    }

    private sealed class TestAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory
    ) : EmployeeAuthenticationStateProvider(loggerFactory, scopeFactory)
    {
        public Task<bool> ValidateAsync(AuthenticationState state) =>
            ValidateAuthenticationStateAsync(state, CancellationToken.None);
    }

    private sealed class RejectSignInAuditInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData
                    .Context!.ChangeTracker.Entries<AccessAuditRecord>()
                    .Any(x => x.State == EntityState.Added && x.Entity.Action == "SignIn")
            )
                throw new IOException("Внедрённый сбой аудита входа.");
            return ValueTask.FromResult(result);
        }
    }
}
