using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Korat.Cloud.Web.Auth.Security;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Auth.Services;

public sealed class MagicLinkService(
    KoratDbContext db,
    IEmailSender emailSender,
    ILogger<MagicLinkService> logger,
    TimeProvider time) : IMagicLinkService
{
    // TTL must be >= GlobalPerEmailCooldown, otherwise a link can expire while the
    // per-email cooldown still blocks issuing a new one — a dead zone where the user
    // is locked out (link dead, no resend possible). Keeping them equal (1h) means a
    // freshly-issued link stays valid for the entire window before another can be sent.
    public static readonly TimeSpan TokenTtl = TimeSpan.FromHours(1);
    public static readonly TimeSpan GlobalPerEmailCooldown = TimeSpan.FromHours(1);

    public async Task IssueAsync(string email, string? ip, string? uaHash, Uri appBaseUri, CancellationToken ct,
        string? returnUrl = null)
    {
        var normalised = NormaliseEmail(email);
        var reserved = await ReserveAsync(normalised, ip, uaHash, returnUrl, ct);
        if (reserved is not { } issued) return;
        var (token, rawToken) = issued;

        var consumeUrl = new Uri(appBaseUri, $"/signin/magic-link/consume?token={rawToken}");
        try
        {
            await emailSender.SendMagicLinkAsync(normalised, consumeUrl, TokenTtl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RemoveFailedTokenAsync(token);
            throw;
        }
        catch (Exception ex)
        {
            await RemoveFailedTokenAsync(token);
            logger.LogError(ex,
                "MagicLink delivery failed; failed token removed for email-hash {Hash}",
                HashEmailForLog(normalised));
            return; // preserve the endpoint's anti-enumerating 204 response
        }
        logger.LogInformation("MagicLink issued for email-hash {Hash}", HashEmailForLog(normalised));
    }

    private async Task<(MagicLinkToken Token, string RawToken)?> ReserveAsync(
        string normalised, string? ip, string? uaHash, string? returnUrl, CancellationToken ct)
    {
        await using var tx = db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;
        if (tx is not null)
        {
            // There may be no row to lock for this mailbox. All Hub replicas take the same
            // transaction lock before reading. Read committed sees the previous holder's insert.
            var key = BinaryPrimitives.ReadInt64BigEndian(
                SHA256.HashData(Encoding.UTF8.GetBytes("Korat.MagicLink.Issue:" + normalised)));
            await db.Database.ExecuteSqlAsync($"SELECT pg_catalog.pg_advisory_xact_lock({key})", ct);
        }
        var now = time.GetUtcNow();

        // Global per-email rate limit (NOT per-IP — prevents distributed mail-bomb against single inbox).
        // A link that was already used does not count: only the mailbox owner can use one, and they
        // must be able to sign in on another device or again after signing out.
        var recentForEmail = await db.MagicLinkTokens
            .Where(t => t.Email == normalised && t.ConsumedAt == null
                && t.IssuedAt > now - GlobalPerEmailCooldown)
            .AnyAsync(ct);
        if (recentForEmail)
        {
            logger.LogInformation("MagicLink suppressed (rate limit) for email-hash {Hash}", HashEmailForLog(normalised));
            // The letter already sent keeps its page too. Anybody can ask for a link to this address,
            // so a later request must not change where that letter leads.
            return null;  // silently succeed — anti-enumeration: caller always sees 204
        }

        // F5: generate an opaque random token. Only the SHA-256 hash is persisted;
        // the raw token travels in the emailed URL and is never stored at rest.
        // Pattern mirrors CliTokenService / EmailChangeService.
        var rawToken = AuthTokens.GenerateRawBase64Url();
        var tokenHash = AuthTokens.Sha256Hex(rawToken);

        var token = new MagicLinkToken
        {
            Id = Guid.NewGuid(),
            TokenHash = tokenHash,
            Email = normalised,
            IssuedAt = now,
            ExpiresAt = now + TokenTtl,
            ConsumedAt = null,
            IssuedFromIp = ip,
            IssuedUaHash = uaHash,
            ConsumedFromIp = null,
            ConsumedUaHash = null,
            ReturnPath = IsSafeReturnUrl.ConsolePath(returnUrl),
        };
        db.MagicLinkTokens.Add(token);
        await db.SaveChangesAsync(ct);

        if (tx is not null) await tx.CommitAsync(ct);
        return (token, rawToken);
    }

    private async Task RemoveFailedTokenAsync(MagicLinkToken token)
    {
        // The request token may already be cancelled. Cleanup is deliberately limited to the
        // just-created row and uses an independent token so a failed delivery cannot leave the
        // one-hour per-email cooldown active.
        db.MagicLinkTokens.Remove(token);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task<MagicLinkConsumeResult?> TryConsumeAsync(string rawToken, string? ip, string? uaHash, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(rawToken)) return null;

        var tokenHash = AuthTokens.Sha256Hex(rawToken);
        var now = time.GetUtcNow();

        string email;
        string? issuedFromIp;
        string? issuedUaHash;
        string? returnPath;

        if (db.Database.IsInMemory())
        {
            // ─────────────────────────────────────────────────────────────────
            // InMemory race-safety disclaimer
            // EF Core InMemory does not support raw SQL and cannot serialise
            // concurrent UPDATE statements. This LINQ fallback exists for unit-
            // test ergonomics ONLY. Production uses the Postgres branch below,
            // which is validated by the integration test in Task 14.
            // The LINQ filter MUST mirror the SQL WHERE clause one-for-one.
            // ─────────────────────────────────────────────────────────────────
            var record = await db.MagicLinkTokens.FirstOrDefaultAsync(t =>
                t.TokenHash == tokenHash
                && t.ConsumedAt == null
                && t.ExpiresAt > now, ct);
            if (record is null) return null;
            var updated = record with { ConsumedAt = now, ConsumedFromIp = ip, ConsumedUaHash = uaHash };
            db.Entry(record).CurrentValues.SetValues(updated);
            await db.SaveChangesAsync(ct);
            email = record.Email;
            issuedFromIp = record.IssuedFromIp;
            issuedUaHash = record.IssuedUaHash;
            returnPath = record.ReturnPath;
        }
        else
        {
            var rows = await db.Database.SqlQuery<ConsumeRow>($@"
                UPDATE ""MagicLinkToken""
                   SET ""ConsumedAt""      = {now},
                       ""ConsumedFromIp""  = {ip},
                       ""ConsumedUaHash""  = {uaHash}
                 WHERE ""TokenHash""    = {tokenHash}
                   AND ""ConsumedAt""   IS NULL
                   AND ""ExpiresAt""    > {now}
                RETURNING ""Email"", ""IssuedFromIp"", ""IssuedUaHash"", ""ReturnPath""
            ").ToListAsync(ct);

            if (rows.Count == 0) return null;
            var row = rows[0];
            email = row.Email;
            issuedFromIp = row.IssuedFromIp;
            issuedUaHash = row.IssuedUaHash;
            returnPath = row.ReturnPath;
        }

        var divergence = (issuedFromIp is not null && issuedFromIp != ip)
                      || (issuedUaHash is not null && issuedUaHash != uaHash);
        if (divergence)
        {
            logger.LogWarning(
                "MagicLink consume IP/UA divergence: issued IP={IssuedIp} UA={IssuedUa}, consumed IP={ConsumedIp} UA={ConsumedUa}",
                issuedFromIp, issuedUaHash, ip, uaHash);
        }
        return new MagicLinkConsumeResult(email, divergence, returnPath);
    }

    public static string NormaliseEmail(string email) =>
        (email ?? throw new ArgumentNullException(nameof(email))).Trim().ToLowerInvariant();

    /// <summary>The <c>ExternalLogin.ProviderUserId</c> of the magic-link login for this address.</summary>
    public static string ProviderUserId(string normalisedEmail) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalisedEmail)));

    private static string HashEmailForLog(string normalisedEmail)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalisedEmail));
        return Convert.ToHexString(bytes.AsSpan(0, 8));  // log only first 64 bits — privacy-light
    }

    private sealed record ConsumeRow(string Email, string? IssuedFromIp, string? IssuedUaHash, string? ReturnPath);
}
