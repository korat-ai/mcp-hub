using Korat.Cloud.Gateways.Admission;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.IntegrationTests.Admission;

public sealed class CapacityPostgresFactAttribute : FactAttribute
{
    public CapacityPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CapacityDatabase.SocketVariable)))
            Skip = $"Requires a disposable PostgreSQL 16 server on {CapacityDatabase.SocketVariable}.";
    }
}

internal sealed class CapacityDatabase : IAsyncDisposable
{
    internal const string SocketVariable = "KORAT_TEST_POSTGRES_SOCKET";
    private readonly string _adminConnectionString;
    private readonly string _name;

    private CapacityDatabase(string adminConnectionString, string name)
    {
        _adminConnectionString = adminConnectionString;
        _name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = name }.ConnectionString;
        Factory = new ContextFactory(new DbContextOptionsBuilder<KoratDbContext>().UseNpgsql(ConnectionString).Options);
    }

    public string ConnectionString { get; }
    public IDbContextFactory<KoratDbContext> Factory { get; }

    public static async Task<CapacityDatabase> CreateAsync()
    {
        var socket = Environment.GetEnvironmentVariable(SocketVariable);
        Assert.True(socket is not null && Path.IsPathFullyQualified(socket) && !socket.Contains(','),
            $"{SocketVariable} must contain a local Unix-domain socket directory.");
        var adminConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = socket!, Database = "postgres", Username = Environment.UserName, Pooling = false
        }.ConnectionString;
        var database = new CapacityDatabase(adminConnectionString, "capacity_" + Guid.NewGuid().ToString("N"));
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var version = new NpgsqlCommand("SHOW server_version_num", admin);
        Assert.InRange(int.Parse((string)(await version.ExecuteScalarAsync())!), 160000, 169999);
        await using var create = new NpgsqlCommand($"CREATE DATABASE {database._name}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var schema = FindSchema();
            await database.ExecuteAsync(await File.ReadAllTextAsync(schema));
            await database.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(schema)!, "authority.sql")));
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public Task ProvisionAsync(CapacityPool pool, WorkloadBudget budget, int windowMs = 60000,
        int leaseMs = 30000, long version = 1) => ExecuteAsync("""
            INSERT INTO workload_capacity.pools (organization, traffic, version, window_ms, lease_ms,
                total_concurrent, total_requests, total_bytes, workload_concurrent, workload_requests, workload_bytes,
                customer_concurrent, customer_requests, customer_bytes)
            VALUES (@organization, @traffic, @version, @window, @lease,
                @tc, @tr, @tb, @wc, @wr, @wb, @cc, @cr, @cb)
            """, ("organization", pool.Organization), ("traffic", (int)pool.Traffic),
        ("version", version), ("window", windowMs), ("lease", leaseMs),
        ("tc", budget.Total.Concurrent), ("tr", budget.Total.Requests), ("tb", budget.Total.Bytes),
        ("wc", budget.PerWorkload.Concurrent), ("wr", budget.PerWorkload.Requests), ("wb", budget.PerWorkload.Bytes),
        ("cc", budget.PerCustomer.Concurrent), ("cr", budget.PerCustomer.Requests), ("cb", budget.PerCustomer.Bytes));

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(_adminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE {_name} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private static string FindSchema()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "operations", "workloads", "capacity.sql");
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException("Could not locate operations/workloads/capacity.sql from the test output directory.");
    }

    private sealed class ContextFactory(DbContextOptions<KoratDbContext> options) : IDbContextFactory<KoratDbContext>
    {
        public KoratDbContext CreateDbContext() => new(options);
    }
}
