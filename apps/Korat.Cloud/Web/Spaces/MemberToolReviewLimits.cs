using System.Globalization;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

// Frozen at startup, like observer registration. A missing section preserves
// existing installations. A malformed explicit policy must never mean unlimited.
internal sealed class MemberToolReviewLimits
{
    internal const string Section = "Organizations:MemberToolReviewMaxAgeSeconds";
    private readonly Dictionary<Guid, TimeSpan> _overrides = new();
    private TimeSpan? _default;

    private MemberToolReviewLimits() { }

    internal TimeSpan? For(Guid organization) =>
        _overrides.TryGetValue(organization, out var limit) ? limit : _default;

    internal static MemberToolReviewLimits Read(IConfiguration settings)
    {
        var policy = new MemberToolReviewLimits();
        var section = settings.GetSection(Section);
        if (section.Value is not null) throw Invalid();
        foreach (var item in section.GetChildren())
        {
            if (item.GetChildren().Any() || !int.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out var seconds) || seconds <= 0)
                throw Invalid();
            var limit = TimeSpan.FromSeconds(seconds);
            if (item.Key.Equals("Default", StringComparison.OrdinalIgnoreCase))
                policy._default = limit;
            else if (!Guid.TryParseExact(item.Key, "D", out var id) ||
                     !item.Key.Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                     id == Guid.Empty || !policy._overrides.TryAdd(id, limit))
                throw Invalid();
        }
        return policy;

        static InvalidOperationException Invalid() =>
            new($"{Section} requires positive whole seconds under Default or an organization UUID.");
    }
}

internal sealed partial class OrganizationPublications
{
    private TimeSpan? ReviewLimit(Guid organizationId) => reviewLimits?.For(organizationId);

    // PostgreSQL timestamps the accepted version. Use the later clock so
    // a slow host cannot grant extra time, including after a database wait.
    private async Task<DateTimeOffset> ReviewNowAsync(KoratDbContext db, CancellationToken ct)
    {
        var database = await db.Database.SqlQueryRaw<DateTimeOffset>(
            """SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
        var application = clock.GetUtcNow();
        return application > database ? application : database;
    }

    internal static DateTimeOffset? ReviewDeadline(DateTimeOffset? capturedAt, TimeSpan limit, DateTimeOffset now)
    {
        // Npgsql may map either PostgreSQL infinity to a CLR boundary value.
        if (capturedAt is not { } start || start == DateTimeOffset.MinValue || start > now ||
            limit <= TimeSpan.Zero || limit >= DateTimeOffset.MaxValue - start) return null;
        var expires = start + limit;
        return now < expires ? expires : null;
    }
}
