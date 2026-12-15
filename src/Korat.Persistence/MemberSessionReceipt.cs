using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// One decision per reserved backend. An early close seals the ID even
// before an open reaches the receiver or a Sessions row exists.
public sealed class MemberSessionReceipt
{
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
