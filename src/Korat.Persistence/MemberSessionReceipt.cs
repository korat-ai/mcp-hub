using Korat.Domain;
using Korat.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One decision per reserved backend. An early close seals the ID even
// before an open reaches the receiver or a Sessions row exists.
public sealed class MemberSessionReceipt
{
    // The caller still checks the original member authority and pins this
    // receipt before committing. Reading a session alone never grants access.
    public static async Task<RelaySession?> ReadActiveSessionAsync(
        KoratDbContext db, string sessionId, CancellationToken ct)
    {
        var record = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s =>
            s.Id == sessionId && s.Status == SessionStatus.Active &&
            db.Set<MemberSessionReceipt>().Any(r => r.SessionId == s.Id && !r.Sealed), ct);
        return record is null ? null : EntityMapping.ToDomain(record);
    }

    public required string SessionId { get; init; }
    public bool Sealed { get; set; }
    // Null is incomplete history, never evidence that a worker did not run.
    public int? HttpExecutionCount { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MemberSessionReceipt>(b =>
        {
            b.ToTable("MemberSessionReceipts", t =>
                t.HasCheckConstraint("MemberHttpExecutionCount", """
                    "HttpExecutionCount" IS NULL OR "HttpExecutionCount" >= 0
                    """));
            b.HasKey(x => x.SessionId);
            b.Property(x => x.SessionId).HasMaxLength(32);
            b.HasOne<MemberBackendIntent>().WithOne()
                .HasForeignKey<MemberSessionReceipt>(x => x.SessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
