using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Korat.Cloud.Hosting;

/// <summary>
/// Managed PostgreSQL providers expose the connection as a URI,
/// <c>postgres://user:pass@host:5432/db?sslmode=require</c>. Npgsql expects key/value form.
/// </summary>
public static class DatabaseUrl
{
    /// <summary>The Npgsql connection string, or null when <paramref name="databaseUrl"/> is not such a URI.</summary>
    public static string? ToConnectionString(string? databaseUrl)
    {
        if (string.IsNullOrWhiteSpace(databaseUrl)
            || !Uri.TryCreate(databaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("postgres" or "postgresql"))
            return null;

        var userInfo = uri.UserInfo.Split(':', 2);
        // The builder quotes values: a password may contain ';', '=' or quotes.
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
            SslMode = SslMode.Require,
        };
        if (uri.Port > 0) builder.Port = uri.Port;

        // Encryption is required by default, as managed providers expect. The URI can ask for the
        // server certificate to be checked as well (verify-full), or for no encryption at all.
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (query.TryGetValue("sslmode", out var sslMode))
            builder.SslMode = sslMode.ToString() switch
            {
                "disable" => SslMode.Disable,
                "allow" => SslMode.Allow,
                "prefer" => SslMode.Prefer,
                "require" => SslMode.Require,
                "verify-ca" => SslMode.VerifyCA,
                "verify-full" => SslMode.VerifyFull,
                var other => throw new InvalidOperationException($"Unknown sslmode '{other}' in DATABASE_URL."),
            };
        if (query.TryGetValue("sslrootcert", out var rootCertificate))
            builder.RootCertificate = rootCertificate.ToString();
        return builder.ConnectionString;
    }
}
