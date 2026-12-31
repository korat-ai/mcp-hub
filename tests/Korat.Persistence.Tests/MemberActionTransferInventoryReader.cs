using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private sealed record TransferInventory(long Open, long Invoked, DateTimeOffset? OldestInvocation,
        long Returned, DateTimeOffset? OldestReturn, DateTimeOffset? OldestClaim);

    private static async Task<TransferInventory?> ReadTransferInventoryAsync(KoratDbContext db,
        Guid organizationId, Guid activationId)
    {
        using var resource = typeof(MemberActivationStorageTests).Assembly
            .GetManifestResourceStream("Employee.action-transfer-inventory.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.EndsWith("ROLLBACK;", sql.TrimEnd());
        foreach (var name in new[] { "organization_id", "activation_id" })
        {
            var token = $":'{name}'";
            Assert.Contains(token, sql);
            Assert.Equal(sql.IndexOf(token, StringComparison.Ordinal), sql.LastIndexOf(token, StringComparison.Ordinal));
            sql = sql.Replace(token, "@" + name, StringComparison.Ordinal);
        }
        var before = await CompletionDatabaseClockAsync(db);
        TransferInventory? result = null;
        DateTimeOffset? asOf = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organizationId);
            command.Parameters.AddWithValue("activation_id", activationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "open_claimed_transfers", "invoked_receivers", "oldest_receiver_invoked_at",
                "returned_receivers", "oldest_receiver_returned_at", "oldest_claimed_at" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            foreach (var i in new[] { 0, 3, 5, 6 }) Assert.Equal("timestamp with time zone", reader.GetDataTypeName(i));
            foreach (var i in new[] { 1, 2, 4 }) Assert.Equal("bigint", reader.GetDataTypeName(i));
            if (await reader.ReadAsync())
            {
                asOf = reader.GetFieldValue<DateTimeOffset>(0);
                DateTimeOffset? At(int column) =>
                    reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
                result = new TransferInventory(reader.GetInt64(1), reader.GetInt64(2), At(3),
                    reader.GetInt64(4), At(5), At(6));
                Assert.Equal(result.Open == 0, result.OldestClaim is null);
                Assert.True(result.Invoked + result.Returned <= result.Open);
                Assert.Equal(result.Invoked == 0, result.OldestInvocation is null);
                Assert.Equal(result.Returned == 0, result.OldestReturn is null);
                Assert.False(await reader.ReadAsync());
            }
            Assert.False(await reader.NextResultAsync());
        }
        finally { await db.Database.CloseConnectionAsync(); }
        if (asOf is { } at) Assert.InRange(at, before, await CompletionDatabaseClockAsync(db));
        return result;
    }
}
