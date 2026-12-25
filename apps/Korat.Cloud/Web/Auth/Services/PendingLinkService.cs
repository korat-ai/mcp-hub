using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Korat.Cloud.Web.Auth.Services;

public sealed class PendingLinkService(IDataProtectionProvider provider, TimeProvider time) : IPendingLinkService
{
    private readonly IDataProtector _protector = provider.CreateProtector("Korat.Auth.PendingLink.v1");
    private const string WorkPrefix = "work2.";
    private readonly IDataProtector _workProtector = provider.CreateProtector("Korat.Auth.PendingWorkLink.v2");

    public string Issue(PendingLink link)
    {
        // A pre-upgrade host must not treat a tab-bound prompt as a legacy link.
        var work = link.WorkAppAttempt.HasValue;
        var protector = work ? _workProtector : _protector;
        return (work ? WorkPrefix : "") + Convert.ToBase64String(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(link)))
               .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public PendingLink? TryRead(string protectedValue)
    {
        // DoS guard: TryRead is reachable on an unauthenticated SPA round-trip. Mirror the
        // OAuthStateProtector length cap (4096 chars) — bounds attacker amplification on
        // unbounded base64-decode + AES unwrap.
        if (string.IsNullOrEmpty(protectedValue) || protectedValue.Length > 4096) return null;

        try
        {
            var work = protectedValue.StartsWith(WorkPrefix, StringComparison.Ordinal);
            var protector = work ? _workProtector : _protector;
            var value = work ? protectedValue[WorkPrefix.Length..] : protectedValue;
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var bytes = Convert.FromBase64String(padded);
            var link = JsonSerializer.Deserialize<PendingLink>(protector.Unprotect(bytes));
            if (link is null || link.WorkAppAttempt.HasValue != work || link.ExpiresAt <= time.GetUtcNow()) return null;
            return link;
        }
        catch { return null; }
    }
}
