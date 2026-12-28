using Korat.Domain.Entities;

namespace Korat.Domain.Persistence;

// A session has one creation and a terminal transition. Byte flushes and the encryption mark
// cannot create a missing session or replace a terminal state.
public interface ISessionStateStore
{
    Task<SessionAdmissionKind> CreateSessionAsync(RelaySession candidate, CancellationToken ct = default);
    Task<RelaySession?> ReadActiveMemberSessionAsync(RelaySession expected, CancellationToken ct = default);
    Task<RelaySession?> EndSessionAsync(SessionId id, RelaySession? expected,
        SessionCloseReason reason, CancellationToken ct = default);
    Task<bool> AddSessionBytesAsync(RelaySession expected, long sent, long received, CancellationToken ct = default);
    Task<bool> MarkSessionEncryptedAsync(RelaySession expected, CancellationToken ct = default);
}

public enum SessionAdmissionKind { Denied, Legacy, Member }
