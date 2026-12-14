using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using Korat.Cloud.Web.Oauth;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

// Read once after authentication, with the shape appropriate to each
// token type. Standard getters can collapse even identical duplicates.
internal sealed class ValidatedTokenFields
{
    private readonly Dictionary<string, string> fields = new(StringComparer.Ordinal);
    private readonly HashSet<string> scopes = new(StringComparer.Ordinal);

    private ValidatedTokenFields() { }

    internal static ValidatedTokenFields? Read(ClaimsPrincipal validated, Uri trustedIssuer)
    {
        if (validated?.Identities.ToArray() is not [{ IsAuthenticated: true, Actor: null }] ||
            trustedIssuer is not { IsAbsoluteUri: true, Scheme: "https" or "http", UserInfo: "",
                AbsolutePath: "/", Query: "", Fragment: "" })
            return null;

        var result = new ValidatedTokenFields();
        foreach (var claim in validated.Claims)
        {
            if (claim.Type == Claims.Private.Scope)
            {
                if (!result.scopes.Add(claim.Value)) return null;
            }
            else if (!result.fields.TryAdd(claim.Type, claim.Value)) return null;
        }
        return result.Take(Claims.Issuer) == trustedIssuer.AbsoluteUri ? result : null;
    }

    internal string? Take(string type) => fields.Remove(type, out var value) ? value : null;
    internal bool Empty => fields.Count == 0;

    internal bool ReadScopes(out bool offline)
    {
        offline = scopes.Remove(Scopes.OfflineAccess);
        return scopes.SetEquals([KoratOAuthConstants.McpScope]);
    }

    internal bool Dates(out DateTimeOffset issuedAt, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        return Timestamp(Take(Claims.Private.CreationDate), Take(Claims.IssuedAt), out issuedAt) &&
            Timestamp(Take(Claims.Private.ExpirationDate), Take(Claims.ExpiresAt), out expiresAt) &&
            issuedAt < expiresAt;
    }

    internal static bool MatchesScopes(string? value, bool offline)
    {
        const string mcp = KoratOAuthConstants.McpScope;
        return offline
            ? value == mcp + " " + Scopes.OfflineAccess || value == Scopes.OfflineAccess + " " + mcp
            : value == mcp;
    }

    internal static bool CanonicalId([NotNullWhen(true)] string? value, string format, out Guid id) =>
        Guid.TryParseExact(value, format, out id) && id != Guid.Empty && id.ToString(format) == value;

    private static bool Timestamp(string? restored, string? numeric, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(restored, "r", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
        date.ToString("r", CultureInfo.InvariantCulture) == restored &&
        date.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) == numeric;
}
