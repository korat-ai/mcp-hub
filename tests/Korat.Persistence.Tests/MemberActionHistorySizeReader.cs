using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Persistence.Tests;

internal static class MemberActionHistorySizeReader
{
    // Count populated scalar fields in the fixtures independently of the SQL projection.
    internal static long FieldBytes(object row) => row.GetType().GetProperties().Sum(p => p.GetValue(row) switch
    {
        null => 0L,
        Guid => 16L,
        DateTimeOffset or long => 8L,
        bool => 1L,
        string text => Encoding.UTF8.GetByteCount(text),
        _ => throw new InvalidOperationException($"Missing field size for {p.Name}")
    });

    internal sealed record HistorySize(bool Present, long Starts = 0, long StartBytes = 0,
        long Outputs = 0, long OutputBytes = 0, long Transfers = 0, long TransferBytes = 0,
        long HttpWrites = 0, long HttpWriteBytes = 0, long OtherHttpWrites = 0, long OtherHttpWriteBytes = 0);

    internal static async Task<HistorySize?> ReadHistorySizeAsync(KoratDbContext db, Guid org)
    {
        using var resource = typeof(MemberActionHistorySizeReader).Assembly
            .GetManifestResourceStream("Employee.action-history-size.sql");
        Assert.NotNull(resource);
        using var source = new StreamReader(resource);
        var sql = await source.ReadToEndAsync();
        Assert.Contains("BEGIN READ ONLY;", sql);
        Assert.EndsWith("ROLLBACK;", sql.TrimEnd());
        const string input = ":'organization_id'";
        Assert.Contains(input, sql);
        var before = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        HistorySize? result = null;
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql.Replace(input, "@org", StringComparison.Ordinal),
                (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("org", org);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(new[] { "as_of", "organization_present", "starts", "start_bytes", "outputs",
                "output_bytes", "transfers", "transfer_bytes", "http_writes", "http_write_bytes",
                "other_http_writes", "other_http_write_bytes" },
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            if (await reader.ReadAsync())
            {
                Assert.True(reader.GetFieldValue<DateTimeOffset>(0) >= before);
                result = new(reader.GetBoolean(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9),
                    reader.GetInt64(10), reader.GetInt64(11));
                Assert.False(await reader.ReadAsync());
            }
            Assert.False(await reader.NextResultAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return result;
    }
}
