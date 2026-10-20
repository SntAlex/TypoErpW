using Npgsql;
using TypoErp.Infrastructure;

namespace TypoErp.Tests;

internal static class TestDatabase
{
    public static NpgsqlConnectionStringBuilder Validate(string? value)
    {
        if (!DatabaseConfiguration.IsValid(value))
            throw new InvalidOperationException(
                "Задайте ConnectionStrings__TestDatabase для тестовой PostgreSQL."
            );

        var settings = new NpgsqlConnectionStringBuilder(value);
        if (
            settings.Host != "db-test"
            || settings.Port != 5432
            || settings.Database != "typoerp_test"
            || settings.Username != "typoerp_test"
            || !string.IsNullOrEmpty(settings.Options)
        )
            throw new InvalidOperationException(
                "Тесты допускают только db-test:5432 / typoerp_test / typoerp_test без дополнительных параметров сессии."
            );

        return settings;
    }
}
