using System.Text.Json;
using Korat.Cloud.Gateways.Admission;
using Npgsql;

namespace Korat.Cloud.IntegrationTests.Admission;

// The shop has its own disposable database. Only the fixture admin provisions customer roles
// and changes orders. The source adapter uses a fixed PostgreSQL role selected at connection setup.
internal sealed class SyntheticMerchant : IAsyncDisposable
{
    private readonly CapacityDatabase _control;
    private readonly CapacityDatabase _shop;
    private readonly BuyerRole _roleA = new();
    private readonly BuyerRole _roleB = new();

    private bool _createdRoles;

    internal sealed class BuyerRole
    {
        public string Name { get; } = "buyer_" + Guid.NewGuid().ToString("N");
    }

    private SyntheticMerchant(CapacityDatabase control, CapacityDatabase shop) =>
        (_control, _shop) = (control, shop);

    public static async Task<SyntheticMerchant> CreateAsync(CapacityDatabase control, WorkloadRoute bot)
    {
        var shop = await CapacityDatabase.CreateAsync();
        var merchant = new SyntheticMerchant(control, shop);
        try
        {
            await shop.ExecuteAsync($"""
                BEGIN;
                CREATE ROLE {merchant._roleA.Name} NOLOGIN;
                CREATE ROLE {merchant._roleB.Name} NOLOGIN;
                COMMIT;
                """);
            merchant._createdRoles = true;
            await shop.ExecuteAsync($"""
                CREATE SCHEMA merchant;
                CREATE TABLE merchant.approvals (
                    login name PRIMARY KEY, route jsonb NOT NULL,
                    binding uuid NOT NULL DEFAULT gen_random_uuid(),
                    account uuid NOT NULL DEFAULT gen_random_uuid(),
                    connection_id uuid NOT NULL DEFAULT gen_random_uuid(),
                    expires_at timestamptz NOT NULL DEFAULT (now() + interval '15 minutes'));
                CREATE TABLE merchant.orders (
                    id uuid PRIMARY KEY, owner uuid NOT NULL, status smallint NOT NULL CHECK (status BETWEEN 1 AND 255));

                CREATE VIEW merchant.my_approval WITH (security_barrier = true) AS
                    SELECT route, binding, account, connection_id, expires_at FROM merchant.approvals
                    WHERE login = current_user AND expires_at > statement_timestamp();
                CREATE VIEW merchant.my_orders WITH (security_barrier = true) AS
                    SELECT o.id, o.status FROM merchant.orders o
                    JOIN merchant.my_approval a ON a.account = o.owner;
                GRANT USAGE ON SCHEMA merchant TO {merchant._roleA.Name}, {merchant._roleB.Name};
                GRANT SELECT ON merchant.my_approval, merchant.my_orders TO {merchant._roleA.Name}, {merchant._roleB.Name};
                INSERT INTO merchant.approvals(login, route)
                    SELECT login, jsonb_set(CAST(@bot AS jsonb), ARRAY['Caller', 'Customer'], to_jsonb(gen_random_uuid()))
                    FROM (VALUES (CAST(@a AS name)), (CAST(@b AS name))) AS buyers(login);
                """, ("a", merchant._roleA.Name), ("b", merchant._roleB.Name), ("bot", JsonSerializer.Serialize(bot)));
            return merchant;
        }
        catch
        {
            await merchant.DisposeAsync();
            throw;
        }
    }

    public Task<Source> ConnectAAsync() => ConnectAsync(_roleA);
    public Task<Source> ConnectBAsync() => ConnectAsync(_roleB);

    public Task PutOrderForAAsync(Guid order, short status) => PutOrderAsync(order, _roleA, status);
    public Task PutOrderForBAsync(Guid order, short status) => PutOrderAsync(order, _roleB, status);

    private Task PutOrderAsync(Guid order, BuyerRole owner, short status) =>
        _shop.ExecuteAsync("""
            INSERT INTO merchant.orders (id, owner, status)
            SELECT @order, account, @status FROM merchant.approvals WHERE login = @owner
            ON CONFLICT (id) DO UPDATE SET owner = EXCLUDED.owner, status = EXCLUDED.status
            """, ("order", order), ("owner", owner.Name), ("status", status));

    public Task ReassignAccountAtoBAsync() => _shop.ExecuteAsync("""
        UPDATE merchant.approvals SET account = (SELECT account FROM merchant.approvals WHERE login = @b)
        WHERE login = @a
        """, ("a", _roleA.Name), ("b", _roleB.Name));

    public Task RemoveApprovalBAsync() => _shop.ExecuteAsync(
        "DELETE FROM merchant.approvals WHERE login = @login", ("login", _roleB.Name));

    // Observe the actual SELECT waiting on this fixture's table. Keep the lock
    // until the gateway returns, so a completed cancellation cannot be a late hit.
    public async Task<WorkloadResult> HoldOrderReadAsync(Func<Task<WorkloadResult>> read, Func<Task> whenWaiting)
    {
        await using var control = new NpgsqlConnection(_shop.ConnectionString);
        await control.OpenAsync();
        await using var hold = await control.BeginTransactionAsync();
        await using var pause = new NpgsqlCommand("LOCK TABLE merchant.orders IN ACCESS EXCLUSIVE MODE", control, hold);
        await pause.ExecuteNonQueryAsync();
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT FROM pg_locks
                WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database())
                    AND relation = 'merchant.orders'::regclass AND mode = 'AccessShareLock' AND NOT granted)
            """, control, hold);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = read();
        try
        {
            while (await waiting.ExecuteScalarAsync(timeout.Token) is not true)
            {
                Assert.False(pending.IsCompleted, "The customer read never reached the orders table.");
                await Task.Delay(10, timeout.Token);
            }
            await whenWaiting();
            return await pending.WaitAsync(timeout.Token);
        }
        finally
        {
            await hold.RollbackAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private async Task<Source> ConnectAsync(BuyerRole role)
    {
        const string sql = """
            SELECT route::text, binding, account, connection_id, expires_at, current_user,
                   has_table_privilege(current_user, 'merchant.orders', 'SELECT')
                   OR has_table_privilege(current_user, 'merchant.approvals', 'SELECT')
                   OR has_table_privilege(current_user, 'merchant.my_orders', 'UPDATE')
                   OR has_table_privilege(current_user, 'merchant.my_approval', 'UPDATE')
                   OR current_setting('transaction_read_only') <> 'on'
                   OR (SELECT rolcanlogin OR rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user)
            FROM merchant.my_approval
            """;
        var identity = await ReadAsAsync(_shop.ConnectionString, role, sql, null, reader =>
        {
            Assert.False(reader.GetBoolean(6));
            return ReadIdentity(reader);
        }, CancellationToken.None);
        return new Source(_shop.ConnectionString, role, identity);
    }

    internal sealed class Source(string connectionString, BuyerRole role, WorkloadSourceIdentity identity) : IWorkloadReadSource, IDisposable
    {
        public WorkloadSourceIdentity Identity { get; } = identity;
        private readonly CancellationTokenSource _revocation = new();
        public CancellationToken Revoked => _revocation.Token;

        public void Dispose()
        {
            _revocation.Cancel();
            _revocation.Dispose();
        }
        public int Reads { get; private set; }
        public Guid? LastAccount { get; private set; }

        public async Task<WorkloadSourceReply> ReadAsync(Guid resourceId, int responseLimit, CancellationToken ct)
        {
            if (responseLimit < 1) return new(Identity, resourceId, ReadOnlyMemory<byte>.Empty, Stopped: true);
            // The actual account, approval and ownership-filtered order are read in a single snapshot.
            // A missing row on the order side has one outcome for both foreign and nonexistent IDs.
            const string sql = """
                SELECT a.route::text, a.binding, a.account, a.connection_id, a.expires_at, current_user,
                       COALESCE(o.status, 0), COALESCE(o.id, request.id)
                FROM (SELECT @order AS id) request
                LEFT JOIN merchant.my_approval a ON TRUE
                LEFT JOIN merchant.my_orders o ON o.id = request.id
                """;
            try
            {
                return await ReadAsAsync(connectionString, role, sql, resourceId, reader =>
                {
                    Reads++;
                    if (reader.IsDBNull(0))
                    {
                        LastAccount = null;
                        return new WorkloadSourceReply(null, reader.GetGuid(7), default, Stopped: true);
                    }
                    var actual = ReadIdentity(reader);
                    LastAccount = actual.UpstreamPrincipal;
                    return new WorkloadSourceReply(actual, reader.GetGuid(7), new byte[] { checked((byte)reader.GetInt32(6)) });
                }, ct);
            }
            catch (OperationCanceledException e) when (ct.IsCancellationRequested && e.CancellationToken == ct
                && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
            {
                // The server acknowledged cancellation of this single read.
                // Local cancellation or an interrupted connection alone cannot do so.
                return new(Identity, resourceId, default, Stopped: true);
            }
        }
    }

    private static WorkloadSourceIdentity ReadIdentity(NpgsqlDataReader reader) =>
        new(JsonSerializer.Deserialize<WorkloadRoute>(reader.GetString(0))!, reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetFieldValue<DateTimeOffset>(4));

    private static async Task<T> ReadAsAsync<T>(string connectionString, BuyerRole role, string sql, Guid? order,
        Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var restrict = new NpgsqlCommand($"SET TRANSACTION READ ONLY; SET LOCAL ROLE {role.Name}", connection, transaction);
        await restrict.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        if (order.HasValue) command.Parameters.AddWithValue("order", order.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(role.Name, reader.GetString(5));
        var result = read(reader);
        Assert.False(await reader.ReadAsync(ct));
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        // Dropping the database removes its grants before removing the two cluster-scoped roles.
        await _shop.DisposeAsync();
        if (_createdRoles)
            await _control.ExecuteAsync($"DROP ROLE {_roleA.Name}, {_roleB.Name}");
    }
}
