using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Infrastructure.Access;

namespace TypoErp.Tests;

public sealed class AccessDatabaseFixture : IAsyncLifetime
{
    public ServiceProvider CreateServices(
        SaveChangesInterceptor? interceptor = null,
        Action<CatalogLeaseOptions>? configureLease = null
    )
    {
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccess(settings.ConnectionString);
        if (configureLease is not null)
            services.Configure(configureLease);
        if (interceptor is not null)
            services.ConfigureDbContext<AccessDbContext>(options =>
                options.AddInterceptors(interceptor)
            );
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task InitializeAsync()
    {
        await using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT current_database() || '/' || current_user";
        Assert.Equal("typoerp_test/typoerp_test", await command.ExecuteScalarAsync());
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        await db.GetService<IMigrator>().MigrateAsync("0");
        command.CommandText = "SELECT to_regclass('access.\"AspNetUsers\"') IS NULL";
        Assert.Equal(true, await command.ExecuteScalarAsync());
        await db.Database.MigrateAsync();
        Assert.Equal(2, (await db.Database.GetAppliedMigrationsAsync()).Count());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Trait("Category", "Integration")]
[Collection("AccessDatabase")]
public sealed class AdministratorSetupTests(AccessDatabaseFixture fixture)
    : IClassFixture<AccessDatabaseFixture>
{
    private const string Password = "Test-only!Administrator42";

    private static async Task ResetAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Audit.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
    }

    private static async Task<AdministratorSetupResult> CreateAsync(
        IServiceProvider services,
        string login = "Администратор",
        string password = Password
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<IFirstAdministratorSetup>()
            .CreateAsync(login, password);
    }

    [Fact]
    public async Task AdministratorPasswordAndAuditSurviveANewScope()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        Assert.True((await CreateAsync(services)).Succeeded);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var user = await db.Users.SingleAsync();
        Assert.True(user.IsAdministrator);
        Assert.True(user.IsEnabled);
        Assert.Equal("АДМИНИСТРАТОР", user.NormalizedUserName);
        Assert.NotNull(user.SecurityStamp);
        Assert.NotEqual(Password, user.PasswordHash);
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        Assert.True(await manager.CheckPasswordAsync(user, Password));
        Assert.False(await manager.CheckPasswordAsync(user, "wrong"));
        var audit = await db.Audit.SingleAsync();
        Assert.Equal(user.Id, audit.EmployeeId);
        Assert.Equal(user.Id, audit.ObjectId);
        Assert.Equal("FirstAdministratorSetup", audit.Action);
        Assert.Equal("Created", audit.Result);
        Assert.InRange(
            audit.OccurredAt,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow
        );
        Assert.DoesNotContain(Password, System.Text.Json.JsonSerializer.Serialize(audit));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" admin")]
    [InlineData("admin ")]
    [InlineData("admin\n")]
    public async Task InvalidLoginLeavesNoEmployeeAndRecordsRejection(string login)
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var result = await CreateAsync(services, login);
        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
        await AssertRejectedAsync(services);
        Assert.True((await CreateAsync(services)).Succeeded);
    }

    [Fact]
    public async Task ExcessiveLoginIsRejectedBeforeIdentityStorage()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        Assert.False((await CreateAsync(services, new string('я', 257))).Succeeded);
        await AssertRejectedAsync(services);
    }

    [Theory]
    [InlineData('\u0958', 128)]
    [InlineData('a', 256)]
    public async Task LoginWithNormalizedKeyAtStorageLimitCanCreateAdministrator(
        char character,
        int count
    )
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var login = new string(character, count);
        Assert.True((await CreateAsync(services, login)).Succeeded);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var employee = await db.Users.SingleAsync();
        Assert.Equal(login, employee.UserName);
        Assert.Equal(256, employee.NormalizedUserName!.Length);
        Assert.Equal("Created", (await db.Audit.SingleAsync()).Result);
    }

    [Fact]
    public async Task ExpandingNormalizedLoginIsRejectedWithAuditAndAllowsRetry()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var login = new string('\u0958', 129);
        var result = await CreateAsync(services, login);
        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
        Assert.All(result.Errors, error => Assert.Matches("[а-яА-Я]", error));
        await AssertRejectedAsync(services);
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            var audit = await db.Audit.SingleAsync();
            Assert.Equal("FirstAdministratorSetup", audit.Action);
            var serialized = System.Text.Json.JsonSerializer.Serialize(audit);
            Assert.DoesNotContain(login, serialized);
            Assert.DoesNotContain(Password, serialized);
        }
        Assert.True((await CreateAsync(services)).Succeeded);
        await using var verification = services.CreateAsyncScope();
        var verifiedDb = verification.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Single(await verifiedDb.Users.ToListAsync());
        Assert.Equal(1, await verifiedDb.Audit.CountAsync(x => x.Result == "InvalidInput"));
        Assert.Equal(1, await verifiedDb.Audit.CountAsync(x => x.Result == "Created"));
    }

    [Theory]
    [InlineData(0xFFFE)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public async Task UnnormalizableLoginIsRejectedWithAuditAndAllowsRetry(int codeUnit)
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var login = "admin" + (char)codeUnit;
        var result = await CreateAsync(services, login);
        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
        Assert.All(result.Errors, error => Assert.Matches("[а-яА-Я]", error));
        await AssertRejectedAsync(services);
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            var audit = await db.Audit.SingleAsync();
            Assert.Equal("FirstAdministratorSetup", audit.Action);
            var serialized = System.Text.Json.JsonSerializer.Serialize(audit);
            Assert.DoesNotContain("admin", serialized);
            Assert.DoesNotContain(Password, serialized);
        }
        Assert.True((await CreateAsync(services)).Succeeded);
        await using var verification = services.CreateAsyncScope();
        var verifiedDb = verification.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Single(await verifiedDb.Users.ToListAsync());
        Assert.Equal(1, await verifiedDb.Audit.CountAsync(x => x.Result == "InvalidInput"));
        Assert.Equal(1, await verifiedDb.Audit.CountAsync(x => x.Result == "Created"));
    }

    [Theory]
    [InlineData(0xFFFF)]
    [InlineData(0xFFFD)]
    [InlineData(0x1F600)]
    public async Task SupportedUnicodeLoginCanCreateAdministrator(int codePoint)
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var login = "admin" + char.ConvertFromUtf32(codePoint);
        Assert.True((await CreateAsync(services, login)).Succeeded);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Equal(login, (await db.Users.SingleAsync()).UserName);
        Assert.Equal("Created", (await db.Audit.SingleAsync()).Result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("weakpassword")]
    [InlineData("Abcdef!")]
    [InlineData("ABCDEF1!")]
    [InlineData("abcdef1!")]
    [InlineData("Abcdef12")]
    public async Task IdentityPasswordValidationIsRussianAndDoesNotCreateEmployee(string password)
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var result = await CreateAsync(services, password: password);
        Assert.False(result.Succeeded);
        Assert.All(result.Errors, error => Assert.Matches("[а-яА-Я]", error));
        await AssertRejectedAsync(services);
    }

    private static async Task AssertRejectedAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Empty(await db.Users.ToListAsync());
        var audit = await db.Audit.SingleAsync();
        Assert.Equal("InvalidInput", audit.Result);
        Assert.Null(audit.EmployeeId);
        Assert.Null(audit.ObjectId);
    }

    [Fact]
    public async Task ConcurrentAndRepeatedSetupCannotCreateSecondAdministrator()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        var results = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(i => CreateAsync(services, "admin" + i))
        );
        Assert.Single(results, x => x.Succeeded);
        Assert.False((await CreateAsync(services, "other")).Succeeded);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(1, await db.Audit.CountAsync(x => x.Result == "Created"));
        Assert.Equal(6, await db.Audit.CountAsync(x => x.Result == "AlreadyInitialized"));
        // A historical successful bootstrap also prevents reinitialization after deletion.
        await db.Users.ExecuteDeleteAsync();
        Assert.False((await CreateAsync(services)).Succeeded);
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Equal(1, await db.Audit.CountAsync(x => x.Result == "Created"));
    }

    [Fact]
    public async Task ExistingNonAdministratorAlsoPreventsBootstrap()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        Assert.True(
            (await manager.CreateAsync(new Employee { UserName = "existing" }, Password)).Succeeded
        );
        Assert.False((await CreateAsync(services)).Succeeded);
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.False((await db.Users.SingleAsync()).IsAdministrator);
        Assert.Equal("AlreadyInitialized", (await db.Audit.SingleAsync()).Result);
    }

    [Fact]
    public async Task IdentityNormalizesAndRejectsDuplicateLogin()
    {
        await using var services = fixture.CreateServices();
        await ResetAsync(services);
        Assert.True((await CreateAsync(services)).Succeeded);
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        var duplicate = await manager.CreateAsync(
            new Employee { UserName = "администратор" },
            Password
        );
        Assert.False(duplicate.Succeeded);
        Assert.Contains(
            duplicate.Errors,
            x => x.Code == "DuplicateUserName" && x.Description == "Этот логин уже занят."
        );
    }

    [Fact]
    public async Task AuditFailureRollsBackAlreadySavedIdentityUser()
    {
        await using var services = fixture.CreateServices(new RejectAuditInterceptor());
        await ResetAsync(services);
        await Assert.ThrowsAsync<IOException>(() => CreateAsync(services));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.Audit.ToListAsync());
        await using var healthy = fixture.CreateServices();
        Assert.True((await CreateAsync(healthy)).Succeeded);
    }

    private sealed class RejectAuditInterceptor : SaveChangesInterceptor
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
                    .Any(x => x.State == EntityState.Added)
            )
                throw new IOException("Внедрённый сбой записи аудита.");
            return ValueTask.FromResult(result);
        }
    }
}
