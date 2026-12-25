using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

internal sealed record CodexWorkProfileDto(string CliVersion, string ClientId, int CallbackPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RequestVersion = null);

// Keep these constraints in step with operations/employee/codex_profile.py.
// The exact callback belongs only to the internal startup snapshot.
internal sealed record CodexProfileTarget(string Endpoint, int Port, string Callback)
{
    internal const string Version = "0.144.5";

    internal static CodexProfileTarget? Read(string? version, string? origin, string clientId, string callback)
    {
        if (version != Version || origin is null ||
            !Regex.IsMatch(clientId, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")) return null;
        var endpoint = (origin.EndsWith('/') ? origin[..^1] : origin) + "/mcp";
        var match = Regex.Match(endpoint, @"\Ahttps://([a-z0-9.-]+)(?::([1-9][0-9]{0,4}))?/mcp\z");
        if (!match.Success || match.Groups[2].Success &&
            (int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) is 443 or > 65535)) return null;
        var host = match.Groups[1].Value;
        if (!(IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
              address.ToString() == host))
        {
            var labels = host.Split('.');
            if (host.Length > 253 || Regex.IsMatch(labels[^1], @"\A(?:[0-9]+|0x[0-9a-f]*)\z") ||
                labels.Any(label => label.StartsWith("xn--", StringComparison.Ordinal) ||
                    !Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z"))) return null;
        }

        var redirect = Regex.Match(callback, @"\Ahttp://127\.0\.0\.1:([1-9][0-9]{3,4})/callback/[A-Za-z0-9_-]{12}\z");
        if (!redirect.Success || !int.TryParse(redirect.Groups[1].Value, CultureInfo.InvariantCulture, out var port) ||
            port is < 1024 or > 65535) return null;
        var suffix = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(endpoint)), 0, 9)
            .Replace('+', '-').Replace('/', '_');
        var expected = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/callback/{suffix}";
        return callback == expected ? new(endpoint, port, callback) : null;
    }

    public override string ToString() => nameof(CodexProfileTarget);
}

internal sealed partial class OrganizationPublications
{
    private sealed record CodexProfileSelection(CodexWorkProfileDto Profile, DateTimeOffset ObservedAt,
        DateTimeOffset? ExpiresAt = null)
    {
        public bool IsCurrent(DateTimeOffset now) => now >= ObservedAt && (ExpiresAt is null || ExpiresAt > now);
    }

    private async Task<CodexProfileSelection?> SelectCodexProfileAsync(KoratDbContext db, SharingActor caller,
        PublicationAuthority authority, RecipientPublication selected, string endpoint, CancellationToken ct)
    {
        var service = selected.Review.Service;
        if (pilot?.CodexProfile is not { } target || endpoint != target.Endpoint ||
            service.Organization.Value != pilot.OrganizationId || service.Space.Value != pilot.SpaceId ||
            service.Server.Value != pilot.ServerId || selected.SourceRevision != pilot.SourceRevision) return null;

        // Read the public registration in the same repeatable-read snapshot as
        // the selection. Reuse the existing non-DCR filter and approval checks.
        var apps = await db.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking()
            .Where(a => a.ClientId == pilot.ClientId)
            .Select(a => new { a.Id, a.Permissions, HasSecret = a.ClientSecret != null }).Take(2).ToListAsync(ct);
        if (apps is not [var app] || string.IsNullOrWhiteSpace(app.Id) || app.HasSecret) return null;
        var registrations = await RegistrationsAsync(db, [app.Id], ct);
        if (!registrations.TryGetValue(app.Id, out var registration) || registration.ClientId != pilot.ClientId ||
            string.IsNullOrWhiteSpace(registration.ConcurrencyToken)) return null;
        try
        {
            var redirects = JsonSerializer.Deserialize<string[]>(registration.RedirectUris);
            if (redirects is null || redirects.Any(string.IsNullOrWhiteSpace) ||
                redirects.Count(redirect => redirect == target.Callback) != 1 ||
                !PermitsExchange(app.Permissions, offline: false) ||
                JsonSerializer.Deserialize<string[]>(app.Permissions!) is not { } permissions ||
                permissions.Any(p => string.IsNullOrWhiteSpace(p) || p.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal) &&
                    p != Permissions.Prefixes.Scope + KoratOAuthConstants.McpScope)) return null;
        }
        catch (JsonException) { return null; }

        var profile = new CodexWorkProfileDto(CodexProfileTarget.Version, pilot.ClientId, target.Port);
        var requests = db.Set<MemberServiceRequest>().AsNoTracking().Where(r =>
            r.PublicationId == selected.Listing.Id && r.EmployeeId == caller.Identity.User.Value);
        var observed = clock.GetUtcNow();
        var live = await requests.Where(r => r.RegistrationInvalidatedAt == null &&
                (r.Status == "pending" || r.Status == "approved") && r.ExpiresAt > observed)
            .Take(2).ToListAsync(ct);
        if (live.Count == 0)
            return await requests.AnyAsync(ct) ? null : new(profile, observed);
        if (live is not [var approval] || !pilot.Includes(approval) ||
            approval.EmployeeLoginId != caller.LoginId ||
            MatchRequest(approval, registration, new(endpoint, pilot.RedirectDigest, false), authority, selected, observed)
                is not { Approved: true } match) return null;

        // The original consent and proof must match this approval, and a
        // consumed approval never supplies another work configuration.
        if (await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == approval.Id, ct) ||
            !await db.Set<MemberConsentDecision>().AnyAsync(d => d.Revision == approval.ConsentRevision && d.Approved &&
                d.DecidedAt == approval.SubmittedAt && d.AccountId == approval.EmployeeId && d.LoginId == approval.EmployeeLoginId &&
                d.ApplicationId == approval.ApplicationId && d.ApplicationVersion == approval.ApplicationVersion &&
                d.OrganizationId == approval.OrganizationId && d.SpaceId == approval.SpaceId &&
                d.BindingId == approval.BindingId && d.AssignmentId == approval.AssignmentId &&
                d.MemberGeneration == approval.MemberGeneration && d.PublicationId == approval.PublicationId &&
                d.CandidateId == approval.CandidateId && db.Set<MemberConsentProof>().Any(p => p.AttemptId == d.AttemptId), ct))
            return null;
        var hints = await ConfirmationHintsAsync(db, [approval.Id], caller.Identity.User.Value, ct);
        return hints.GetValueOrDefault(approval.Id) == "returnToApp"
            ? new(profile with { RequestId = match.Id, RequestVersion = match.Version }, observed, match.ExpiresAt)
            : null;
    }
}
