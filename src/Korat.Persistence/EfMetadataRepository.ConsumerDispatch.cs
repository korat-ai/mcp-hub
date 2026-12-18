namespace Korat.Persistence;

public sealed partial class EfMetadataRepository
{
    // The policy's share lock ends at commit. Check the original receiver
    // again in the same statement as the final grant and session check.
    // Only direct backend openings with neither record use the old path.
    private static IQueryable<MemberHandleIntent> DispatchableHandles(KoratDbContext db) =>
        from h in db.Set<MemberHandleIntent>()
        join r in db.Set<MemberReceiverStop>() on h.Handle equals r.Handle into receivers
        from receiver in receivers.DefaultIfEmpty()
        join i in db.Set<MemberConsumerRegistration>() on h.Handle equals i.Handle into registrations
        from registration in registrations.DefaultIfEmpty()
        where receiver == null && registration == null ||
            receiver != null && registration != null && !registration.Closed &&
            registration.ReceiverId == receiver.ReceiverId && registration.ConsumerId == h.ConsumerId
        select h;
}
