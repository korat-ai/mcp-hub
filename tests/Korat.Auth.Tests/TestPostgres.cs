using Npgsql;
using Testcontainers.PostgreSql;

namespace Korat.Auth.Tests;

// Each invocation uses a new randomly named database. Do not run migrations on
// the supplied admin database, which may be shared with other test fixtures.
internal static class TestPostgres
{
    internal static async Task WithFreshDatabaseAsync(Func<string, Task> test)
    {
        PostgreSqlContainer? postgres = null;
        var adminConnectionString = Environment.GetEnvironmentVariable("KORAT_TEST_POSTGRES");
        var databaseName = $"korat_orleans_{Guid.NewGuid():N}";
        NpgsqlConnectionStringBuilder? adminBuilder = null;
        var created = false;
        try
        {
            if (string.IsNullOrWhiteSpace(adminConnectionString))
            {
                postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
                await postgres.StartAsync();
                adminConnectionString = postgres.GetConnectionString();
            }

            adminBuilder = new NpgsqlConnectionStringBuilder(adminConnectionString)
            {
                Pooling = false,
            };
            var testBuilder = new NpgsqlConnectionStringBuilder(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using (var connection = new NpgsqlConnection(adminBuilder.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE DATABASE {QuoteIdentifier(databaseName)}", connection);
                await command.ExecuteNonQueryAsync();
                created = true;
            }

            await test(testBuilder.ConnectionString);
        }
        finally
        {
            try
            {
                if (created && adminBuilder is not null)
                {
                    await using var connection = new NpgsqlConnection(adminBuilder.ConnectionString);
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand(
                        $"DROP DATABASE {QuoteIdentifier(databaseName)} WITH (FORCE)",
                        connection);
                    await command.ExecuteNonQueryAsync();
                }
            }
            finally
            {
                if (postgres is not null)
                    await postgres.DisposeAsync();
            }
        }
    }

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
