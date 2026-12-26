using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Http;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Gateways;

// Lives only on the receiving worker. The reservation ID is local to one
// dequeue. A duplicate dispatch cannot obtain, settle or reclaim its start.
internal sealed class MemberActionOffer(IServiceScopeFactory services, MemberActionDispatch dispatch,
    TaskCompletionSource? startDecision = null, CancellationToken workerCancellation = default)
{
    private readonly Guid _reservation = Guid.NewGuid();
    private int _attempted;
    private MemberStartPermit? _started;

    // Only the trusted selection can construct an offer. No public request
    // fields choose an approval or a revision. Keep the name in the original
    // server namespace, exactly as it appears in the backend request bytes.
    internal static MemberActionDispatch Freeze(MemberActionTicket ticket, byte[] bytes, DateTimeOffset expiresAt)
    {
        if (ticket is not { Admission: { } admission, Scope: { } scope, Key: { } key,
                Selection: { } selected, Witness: { Stamp: { } worker } witness } ||
            !scope.IsWellFormed() || scope.Pin != admission.Pin || scope.Consumer != admission.Consumer ||
            !admission.Matches(key) || key.StreamId != worker.StreamId ||
            worker.ActivationVersion != scope.ActivationVersion ||
            admission.Enrollment is not (MemberActionEnrollment.Compatible or MemberActionEnrollment.Restricted) ||
            selected.Scope != scope || selected.Name != ticket.Name || selected.PolicyRevision != ticket.Revision)
            throw new InvalidOperationException("No current action selection.");

        var evidence = new MemberToolDispatchStamp(scope.Pin.ServerId, admission.SessionId,
            admission.ConnectionId, scope.Consumer.Value, scope.Pin.ActivationId, scope.Pin.GrantId, ticket.Name, worker);
        if (!ReadRequestId(bytes, evidence, out var id)) throw new HttpMcpDispatchDeniedException();
        var frozen = new MemberActionDispatch(evidence, Guid.NewGuid(), id, expiresAt, Digest(bytes),
            AdmissionDigest(admission, scope), ticket.Revision, selected.Generation, key.ReceiverId,
            key.ObserverId, key.Revision, key.SnapshotId, witness.SnapshotDigest);
        return Matches(frozen, bytes, new(admission.ConnectionId), new(admission.SessionId))
            ? frozen : throw new HttpMcpDispatchDeniedException();
    }

    // Compare the complete identity rebuilt by the receiving host, without
    // putting owner, account, OpenIddict or application identifiers on the wire.
    internal static string AdmissionDigest(MemberActionAdmission admission, MemberActionScope scope)
    {
        var pin = scope.Pin;
        return Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId, pin.ClientId,
            pin.SpaceId, pin.ServerId, pin.GrantId, pin.OwnerId, pin.Stamp, Consumer = scope.Consumer.Value,
            Organization = scope.Organization.Value, scope.ActivationVersion, scope.PublicationId,
            scope.SourceRevision, scope.ExecutionBinding, admission.Handle, admission.ReceiverId,
            admission.SessionId, admission.ConnectionId, Enrollment = admission.Enrollment.ToString()
        }));
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    private static bool ReadRequestId(byte[] bytes, MemberToolDispatchStamp evidence, out long id)
    {
        id = 0;
        try
        {
            if (JsonNode.Parse(bytes) is not JsonObject root) return false;
            var call = new HttpMcpMessage(root);
            return HttpMcpProxyGrain.MemberToolWorkers.IsSelectedCall(call, evidence) &&
                call.Id is JsonValue value && value.TryGetValue(out id) && id > 0;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    internal static bool Matches(MemberActionDispatch? dispatch, byte[] bytes, ConnectionId connection, SessionId session)
    {
        var now = DateTimeOffset.UtcNow;
        return dispatch is { Evidence: { Worker: { } worker } evidence } && bytes is { Length: > 0 } &&
            evidence.ConnectionId == connection.Value && evidence.SessionId == session.Value &&
            !string.IsNullOrWhiteSpace(evidence.ConsumerId) && !string.IsNullOrWhiteSpace(evidence.ServerId) &&
            !string.IsNullOrWhiteSpace(evidence.GrantId) && !string.IsNullOrWhiteSpace(evidence.ToolName) &&
            evidence.ActivationId != Guid.Empty && worker.ExecutionId != Guid.Empty && worker.StreamId != Guid.Empty &&
            worker.ActivationVersion != Guid.Empty && worker.ChangeVersion != Guid.Empty &&
            dispatch.AttemptId != Guid.Empty && dispatch.ReceiverId != Guid.Empty && dispatch.ObserverId != Guid.Empty &&
            dispatch.SnapshotId != Guid.Empty && dispatch.ObservationRevision != Guid.Empty &&
            dispatch.PolicyRevision != Guid.Empty && dispatch.Generation != Guid.Empty &&
            dispatch.ExpiresAt > now && dispatch.ExpiresAt <= now.AddMinutes(5) &&
            IsDigest(dispatch.AdmissionDigest) && IsDigest(dispatch.SnapshotDigest) &&
            dispatch.FrameDigest == Digest(bytes) && ReadRequestId(bytes, evidence, out var id) && id == dispatch.RequestId;
    }

    internal async Task<HttpResponseMessage> StartAsync(HttpMcpToolWitness witness, Action demandPermission,
        Func<Task<HttpResponseMessage>> send, CancellationToken ct, Func<Task>? cancelSend = null)
    {
        if (Interlocked.Exchange(ref _attempted, 1) != 0) throw new HttpMcpToolChangedException();

        // Cancellation before the synchronously invoked sender is a proven
        // skip. Even a synchronous throw from the sender is ambiguous.
        var outcome = "skipped";
        Task<HttpResponseMessage>? response = null;
        MemberStartPermit? permit = null;
        try
        {
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            workerCancellation.ThrowIfCancellationRequested();
            permit = await store.ReserveActionStartAsync(dispatch, _reservation, ct);
            if (permit is null || !await store.ActionStartCurrentAsync(permit, false, ct))
                throw new HttpMcpToolChangedException();

            response = witness.Start(demandPermission, () =>
            {
                if (!permit.Current()) throw new HttpMcpToolChangedException();
                ct.ThrowIfCancellationRequested();
                workerCancellation.ThrowIfCancellationRequested();
                outcome = "uncertain";
                var pending = send();
                outcome = "started";
                return pending;
            });
        }
        catch (Exception error)
        {
            // Handles a lost commit acknowledgement without reissuing the
            // reservation. Only this dequeue knows its reservation ID.
            await SettleAsync(outcome);
            if (response is not null)
            {
                startDecision?.TrySetResult();
                await DiscardAsync(response, cancelSend);
            }
            ct.ThrowIfCancellationRequested();
            if (error is HttpMcpDispatchDeniedException) throw;
            throw new HttpMcpToolChangedException();
        }

        // Do not await the remote response while the permission writer is
        // waiting to learn whether this invocation actually started.
        var confirmed = await SettleAsync(outcome);
        startDecision?.TrySetResult();
        if (!confirmed)
        {
            await DiscardAsync(response, cancelSend);
            throw new HttpMcpToolChangedException();
        }
        _started = permit;
        return await response;
    }

    private async Task<bool> SettleAsync(string outcome)
    {
        // A lost acknowledgement may repeat this exact conditional write,
        // never the source call. Do not inherit a cancelled HTTP token.
        for (var i = 0; i < 2; i++)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await using var scope = services.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                return await store.FinishActionStartAsync(dispatch, _reservation, outcome, deadline.Token);
            }
            catch (Exception) { }
        }
        return false;
    }

    internal MemberActionRelease? BindReply(HttpMcpMessage response, HttpMcpToolWitness witness,
        CancellationToken cancellation)
    {
        var permit = Interlocked.Exchange(ref _started, null);
        if (permit is null || !permit.Current() || !witness.IsCurrent() || cancellation.IsCancellationRequested ||
            MemberActionReply.Bind(dispatch, response) is not { } reply) return null;
        return new(services, permit, witness, cancellation, reply);
    }

    internal async Task<bool> CanReturnAsync(CancellationToken ct)
    {
        if (_started is not { } permit || !permit.Current()) return false;
        try
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<OrganizationPublications>()
                .ActionStartCurrentAsync(permit, true, ct);
        }
        catch (Exception) { return false; }
    }

    private static async Task DiscardAsync(Task<HttpResponseMessage> response, Func<Task>? cancelSend)
    {
        // Retain the request, capacity lease and execution until even a
        // cancellation-insensitive sender has really returned.
        if (cancelSend is not null)
        {
            try { await cancelSend(); }
            catch (Exception) { }
        }
        try { (await response).Dispose(); }
        catch (Exception) { }
    }
}
