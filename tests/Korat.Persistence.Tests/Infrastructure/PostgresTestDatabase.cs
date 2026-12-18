using Npgsql;
using Testcontainers.PostgreSql;

namespace Korat.Persistence.Tests.Infrastructure;

/// <summary>
/// Owns one PostgreSQL database per test case. A configured socket must belong to a disposable
/// local cluster whose role matches the current user. The maintenance database is used only for
/// creating and dropping test databases.
/// </summary>
internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private const string SocketVariable = "KORAT_TEST_POSTGRES_SOCKET";
    private PostgreSqlContainer? _container;
    private NpgsqlConnection? _adminConnection;
    private string? _databaseName;
    private string? _dockerUnavailableReason;

    public async Task InitializeAsync(Func<string, Task> initialize)
    {
        try
        {
            if (await StartAsync() is { } connectionString)
                await initialize(connectionString);
        }
        catch
        {
            // xUnit does not run the test class's DisposeAsync when InitializeAsync fails.
            await DisposeAsync();
            throw;
        }
    }

    public async Task<string?> StartAsync()
    {
        var socket = Environment.GetEnvironmentVariable(SocketVariable);
        NpgsqlConnectionStringBuilder adminSettings;
        if (socket is not null)
        {
            // Npgsql interprets commas as host separators.
            if (!socket.StartsWith('/') || !Path.IsPathFullyQualified(socket) || socket.Contains(','))
                throw new InvalidOperationException($"{SocketVariable} must be an absolute Unix socket directory without commas.");

            adminSettings = new NpgsqlConnectionStringBuilder
            {
                Host = socket,
                Username = Environment.UserName
            };
        }
        else
        {
            try
            {
                _container = new PostgreSqlBuilder("postgres:16-alpine").Build();
                await _container.StartAsync();
            }
            catch (Exception ex)
            {
                _dockerUnavailableReason = $"Docker/Postgres container unavailable: {ex.GetType().Name}";
                return null;
            }

            adminSettings = new NpgsqlConnectionStringBuilder(_container.GetConnectionString());
        }

        adminSettings.Database = "postgres";
        adminSettings.Pooling = false;
        _adminConnection = new NpgsqlConnection(adminSettings.ConnectionString);
        try
        {
            await _adminConnection.OpenAsync();
        }
        catch (NpgsqlException ex) when (socket is not null)
        {
            var sqlState = ex.SqlState is { } state ? $", SQLSTATE {state}" : string.Empty;
            throw new InvalidOperationException(
                $"Could not connect to PostgreSQL using {SocketVariable} ({ex.GetType().Name}{sqlState}).");
        }

        var name = "persistence_test_" + Guid.NewGuid().ToString("N");
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", _adminConnection);
        await create.ExecuteNonQueryAsync();
        _databaseName = name;

        adminSettings.Database = name;
        return adminSettings.ConnectionString;
    }

    public void SkipIfDockerUnavailable() =>
        Skip.If(_dockerUnavailableReason is not null, _dockerUnavailableReason);

    public async ValueTask DisposeAsync()
    {
        await using var container = _container;
        await using var admin = _adminConnection;
        var databaseName = _databaseName;
        _container = null;
        _adminConnection = null;
        _databaseName = null;

        if (databaseName is not null)
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {databaseName} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
