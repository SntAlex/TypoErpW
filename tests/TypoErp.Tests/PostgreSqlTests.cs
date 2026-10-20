using Npgsql;

namespace TypoErp.Tests;

public sealed class PostgreSqlTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Host=db;Database=typoerp_dev;Username=typoerp;Password=unused")]
    [InlineData("Host=db;Database=typoerp_test;Username=typoerp_test;Password=unused")]
    [InlineData("Host=db-test;Database=typoerp_dev;Username=typoerp_test;Password=unused")]
    [InlineData("Host=db-test;Database=typoerp_test;Username=typoerp;Password=unused")]
    [InlineData(
        "Host=db-test;Port=55432;Database=typoerp_test;Username=typoerp_test;Password=unused"
    )]
    [InlineData(
        "Host=db-test;Database=typoerp_test;Username=typoerp_test;Password=unused;Options=-c role=typoerp"
    )]
    public void UnsafeDatabaseIsRejectedBeforeOpeningConnection(string? value)
    {
        Assert.Throws<InvalidOperationException>(() => TestDatabase.Validate(value));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConnectsToIsolatedPostgreSqlAndRollsBackWrites()
    {
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using (
            var identity = new NpgsqlCommand("SELECT current_database(), current_user", connection)
        )
        await using (var reader = await identity.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal("typoerp_test", reader.GetString(0));
            Assert.Equal("typoerp_test", reader.GetString(1));
        }

        await using var transaction = await connection.BeginTransactionAsync();
        await using (
            var command = new NpgsqlCommand(
                "CREATE TEMP TABLE bootstrap_probe (id integer PRIMARY KEY); INSERT INTO bootstrap_probe VALUES (1); SELECT count(*) FROM bootstrap_probe",
                connection,
                transaction
            )
        )
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        await transaction.RollbackAsync();
        await using var rolledBack = new NpgsqlCommand(
            "SELECT to_regclass('pg_temp.bootstrap_probe') IS NULL",
            connection
        );
        Assert.Equal(true, await rolledBack.ExecuteScalarAsync());
    }
}
