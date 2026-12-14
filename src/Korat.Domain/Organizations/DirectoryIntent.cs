using System.Security.Cryptography;
using System.Text.Json;

namespace Korat.Domain.Organizations;

internal static class DirectoryIntent
{
    // Keep raw connector payloads and subjects out of receipts and audit metadata.
    public static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, value.GetType())));
}
