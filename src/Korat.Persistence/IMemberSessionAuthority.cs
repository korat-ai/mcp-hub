using Korat.Domain.Entities;

namespace Korat.Persistence;

// The receiver owns the context and its transaction. A non-null result
// checks the original deadline again after each asynchronous boundary.
public interface IMemberSessionAuthority
{
    Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening, CancellationToken ct);

    // Older implementations can check instantaneous use only. They cannot
    // promise enough remaining time for a publisher challenge.
    Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session, CancellationToken ct) =>
        Task.FromResult<Func<bool>?>(null);
}
