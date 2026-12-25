using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static async Task<object> DiscoveryInventoryAsync(KoratDbContext db, Guid organization,
        int employees, bool capture, bool occupied)
    {
        // Run the operator's statement, including its read-only transaction,
        // against the exact database whose sessions were used for listing.
        var expectedBytes = await AssertEmployeeBudgetAsync(db, organization);
        using var resource = typeof(OrganizationPublicationWebTests).Assembly
            .GetManifestResourceStream("Employee.observation-inventory.sql");
        Assert.NotNull(resource);
        using var script = new StreamReader(resource);
        var sql = (await script.ReadToEndAsync()).Replace(":'organization_id'", "@organization_id", StringComparison.Ordinal);
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("organization_id", organization);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            long Value(string name) => reader.GetInt64(reader.GetOrdinal(name));

            Assert.True(reader.GetBoolean(reader.GetOrdinal("organization_present")));
            Assert.Equal(0, Value("scope_mismatches"));
            var storage = new
            {
                payload_bytes = Value("current_bytes") + Value("previous_bytes"),
                receipts = Value("session_receipts"), receipt_bytes = Value("session_receipt_bytes"),
                heads = Value("read_heads"), head_bytes = Value("read_head_bytes"),
                streams = Value("stream_markers"), stream_bytes = Value("stream_marker_bytes"),
                gaps = Value("stream_gaps"), gap_bytes = Value("stream_gap_bytes")
            };
            Assert.Equal(employees, storage.receipts);
            Assert.Equal(capture ? employees : 0, storage.streams);
            Assert.Equal(capture && occupied ? 1 : 0, storage.heads);
            Assert.Equal(0, storage.gaps);
            Assert.Equal(capture ? employees : 0, Value("observation_rows"));
            Assert.Equal(expectedBytes, storage.payload_bytes);
            Assert.Equal(capture, storage.payload_bytes > 0);
            Assert.False(await reader.ReadAsync());
            Assert.False(await reader.NextResultAsync());
            return storage;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
