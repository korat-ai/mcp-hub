using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

// Only a disposable installation registers the gate and provisions its immutable slot map.
// The two-int namespace is distinct from bigint advisory keys.
internal sealed class MemberToolMaintenanceSession : IAsyncDisposable
{
    internal const int KeyNamespace = 1263358804;
    private readonly NpgsqlConnection _connection;
    private readonly int _backendPid;
    private readonly int _slot;
    private readonly Guid _installationId;
    private readonly Guid _activationId;

    private MemberToolMaintenanceSession(NpgsqlConnection connection, int slot, Guid installationId, Guid activationId)
    {
        _connection = connection;
        _backendPid = connection.ProcessID;
        _slot = slot;
        _installationId = installationId;
        _activationId = activationId;
    }

    internal static async Task<MemberToolMaintenanceSession> AcquireAsync(IDbContextFactory<KoratDbContext> factory,
        Guid installationId, Guid activationId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (db.Database.GetDbConnection() is not NpgsqlConnection template) throw Unavailable();
        var settings = new NpgsqlConnectionStringBuilder(template.ConnectionString)
        {
            Pooling = false, Multiplexing = false, Enlist = false,
            Timeout = 5, CommandTimeout = 5, CancellationTimeout = 500
        };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            db.Database.SetDbConnection(connection, contextOwnsConnection: false);
            await connection.OpenAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""
                SET search_path = pg_catalog, public, pg_temp;
                SET lock_timeout = '3s';
                SET statement_timeout = '4s';
                SET idle_in_transaction_session_timeout = '5s';
                SET idle_session_timeout = '5s';
                """, ct);
            var slot = await ResolveSlotAsync(db, installationId, activationId, ct);
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_catalog.pg_advisory_lock_shared({KeyNamespace}, {slot})", ct);
            return new(connection, slot, installationId, activationId);
        }
        catch
        {
            // Acquisition may have reached the server when the client was cancelled.
            // Closing this unpooled connection releases any such lock.
            await connection.DisposeAsync();
            throw;
        }
    }

    internal async Task<NpgsqlTransaction> BeginStepAsync(KoratDbContext db, CancellationToken ct)
    {
        if (_connection.State != ConnectionState.Open || _connection.ProcessID != _backendPid) throw Unavailable();
        db.Database.SetDbConnection(_connection, contextOwnsConnection: false);
        // Begin on the already-open connection. A closed connection fails here instead
        // of asking EF to open a replacement and acquire a different snapshot.
        return await _connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
    }

    internal async Task VerifyStepAsync(KoratDbContext db, CancellationToken ct)
    {
        if (await ResolveSlotAsync(db, _installationId, _activationId, ct) != _slot ||
            !await db.Database.SqlQuery<bool>($"""
                SELECT pg_catalog.pg_backend_pid() = {_backendPid} AND EXISTS (
                    SELECT 1 FROM pg_catalog.pg_locks
                    WHERE locktype = 'advisory' AND pid = {_backendPid} AND granted
                      AND database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
                      AND classid = {KeyNamespace}::oid AND objid = {_slot}::oid
                      AND objsubid = 2 AND mode = 'ShareLock') AS "Value"
                """).SingleAsync(ct))
            throw Unavailable();
    }

    // Maintenance uses a nonblocking transaction lock. PostgreSQL releases it
    // only when this very transaction commits or rolls back.
    internal static Task<bool> TryMaintainAsync(KoratDbContext db, int slot, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT pg_catalog.pg_try_advisory_xact_lock({KeyNamespace}, {slot}) AS "Value"
            """).SingleAsync(ct);

    private static async Task<int> ResolveSlotAsync(KoratDbContext db, Guid installationId,
        Guid activationId, CancellationToken ct)
    {
        var slot = await db.Database.SqlQuery<int>($"""
            SELECT k."Slot" AS "Value" FROM public."SyntheticEmployeeMaintenanceKeys" k
            WHERE k."ActivationId" = {activationId} AND k."InstallationId" = {installationId}
              AND k."InstallationId" = (SELECT m."InstallationId" FROM public."SyntheticEmployeeMaintenance" m)
            """).SingleOrDefaultAsync(ct);
        return slot > 0 ? slot : throw Unavailable();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_connection.State != ConnectionState.Open) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT pg_catalog.pg_advisory_unlock_shared($1, $2)";
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = KeyNamespace });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = _slot });
            if (await command.ExecuteScalarAsync(budget.Token) is not true) throw Unavailable();
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }

    private static InvalidOperationException Unavailable() =>
        new("Employee history maintenance coordination is unavailable for this installation.");
}
