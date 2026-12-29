using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Web.Spaces;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain.Auth;
using Korat.Domain;
using Korat.Domain.Entities;

namespace Korat.Cloud.Mcp.Space;

// Trusted internal lookup and comparison data. Never carry credentials,
// token IDs, browser state or validated principals to Orleans.
[GenerateSerializer]
public sealed record MemberServicePin(
    [property: Id(0)] Guid ActivationId,
    [property: Id(1)] string AuthorizationId,
    [property: Id(2)] Guid AccountId,
    [property: Id(3)] string ApplicationId,
    [property: Id(4)] string ClientId,
    [property: Id(5)] string SpaceId,
    [property: Id(6)] string ServerId,
    [property: Id(7)] string GrantId,
    [property: Id(8)] Guid OwnerId,
    [property: Id(9)] string Stamp)
{
    public override string ToString() => nameof(MemberServicePin);
}

public sealed record MemberServiceTarget(McpServer Server, Grant Grant)
{
    public override string ToString() => nameof(MemberServiceTarget);
}

public interface IMemberServicePolicy
{
    Task<MemberServiceTarget?> ResolveAsync(MemberServicePin pin, ConsumerId consumer, SpaceId space,
        McpServerId server, CancellationToken ct);

    // Existing read-only policies cannot start new employee sessions.
    Task<bool> ReserveHandleAsync(MemberServicePin pin, ConsumerId consumer, string handle, CancellationToken ct)
        => Task.FromResult(false);

    Task<bool> ReserveBackendAsync(MemberServicePin pin, ConsumerId consumer, string handle, SessionId sessionId,
        NodeId publisher, string transport, string definitionDigest, CancellationToken ct)
        => Task.FromResult(false);
}

// The callback covers one buffered response. It never crosses a grain
// boundary or grants permission to send another reply. True means the callback
// observed exactly one matching row updated.
internal sealed record MemberResponseAdmission(Func<CancellationToken, Task<bool>> ConfirmAsync);

// Test composition only. Each operation owns its scope and snapshot.
// Never hold a transaction or a principal over a backend wait.
internal sealed partial class MemberServicePolicy(IServiceScopeFactory scopes, TimeProvider clock,
    MemberToolObserver? toolObserver = null) : IMemberReceiverPolicy
{
    internal MemberToolObserver? ToolObserver { get; } = toolObserver;

    internal async Task<SpaceMcpPrincipal?> AuthorizeAsync(MemberAccessEvidence evidence, CancellationToken ct)
    {
        var snapshot = await ReadAsync(null, evidence, ct);
        if (snapshot is null || Pin(snapshot) is not { } pin) return null;
        var client = snapshot.Binding.Approval.Client;
        var key = snapshot.Binding.Key;
        // These values belong to the most recent request check. A fresh directory
        // snapshot can move its expiry without changing this service's assignment.
        var checkedAt = snapshot.CheckedAt;
        var deadline = Limit(snapshot);
        if (!WithinDeadline()) return null;
        return new(new UserId(pin.OwnerId), client.Space, client.Consumer)
        {
            ApplicationId = pin.ClientId,
            Member = pin,
            CheckMember = CheckRequestAsync,
            AdmitResponse = AdmitResponseAsync,
            AdmitAction = (handle, result, token) => WithinDeadline()
                ? AdmitActionAsync(key, pin, client.Consumer, handle, evidence, checkedAt, result, token)
                : Task.FromResult<MemberActionHttpAdmission?>(null),
            WithinDeadline = WithinDeadline
        };

        DateTimeOffset Limit(MemberServiceSnapshot current) => new[] { evidence.ExpiresAt,
            current.Binding.ExpiresAt, current.Binding.Path.ExpiresAt, current.DirectoryUntil }.Min();

        bool WithinDeadline()
        {
            var now = clock.GetUtcNow();
            if (now < checkedAt || now >= deadline) return false;
            checkedAt = now;
            return true;
        }

        async Task<bool> CheckRequestAsync(CancellationToken token)
        {
            // A successful renewal cannot authorize this earlier request.
            var current = await ReadAsync(null, evidence, token);
            if (current is null || current.CheckedAt < checkedAt || Pin(current) != pin) return false;
            checkedAt = current.CheckedAt;
            deadline = Limit(current);
            return WithinDeadline();
        }

        async Task<MemberResponseAdmission?> AdmitResponseAsync(string handle, CancellationToken token)
        {
            if (token.IsCancellationRequested || !WithinDeadline() || !Coherent(pin, client.Consumer) ||
                handle is not { Length: 32 } || !handle.All(char.IsAsciiHexDigitUpper)) return null;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            MemberResponseAdmission receipt;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
                var admission = await publications.AdmitResponseAsync(key, pin, client.Consumer, handle,
                    evidence, checkedAt, budget.Token);
                if (admission is null) return null;
                (checkedAt, deadline, receipt) = admission.Value;
            }
            // Commit, disposal and returning to the HTTP layer can all take time.
            return !budget.IsCancellationRequested && WithinDeadline() ? receipt : null;
        }
    }

    public async Task<MemberServiceTarget?> ResolveAsync(MemberServicePin pin, ConsumerId consumer, SpaceId space,
        McpServerId server, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Coherent(pin, consumer) || pin.SpaceId != space.Value || pin.ServerId != server.Value)
            return null;
        var key = new MemberBindingKey(pin.ActivationId, pin.AuthorizationId, pin.AccountId, pin.ApplicationId,
            pin.ClientId, pin.SpaceId, pin.ServerId);
        var current = await ReadAsync(key, null, ct);
        return current != null && Pin(current) == pin ? current.Target : null;
    }

    private static bool Coherent(MemberServicePin pin, ConsumerId consumer) =>
        pin is not null && pin.ActivationId != Guid.Empty && pin.AccountId != Guid.Empty &&
        pin.OwnerId != Guid.Empty && pin.OwnerId != pin.AccountId &&
        !string.IsNullOrWhiteSpace(pin.AuthorizationId) && !string.IsNullOrWhiteSpace(pin.ApplicationId) &&
        !string.IsNullOrWhiteSpace(pin.ClientId) && !string.IsNullOrWhiteSpace(pin.SpaceId) &&
        !string.IsNullOrWhiteSpace(pin.ServerId) && !string.IsNullOrWhiteSpace(pin.GrantId) &&
        pin.Stamp is { Length: 64 } &&
        consumer == SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId, new UserId(pin.AccountId), new SpaceId(pin.SpaceId));

    public Task<bool> ReserveHandleAsync(MemberServicePin pin, ConsumerId consumer, string handle, CancellationToken ct) =>
        ReserveAsync(pin, consumer, handle, null, ct);

    public Task<bool> ReserveBackendAsync(MemberServicePin pin, ConsumerId consumer, string handle, SessionId sessionId,
        NodeId publisher, string transport, string definitionDigest, CancellationToken ct) =>
        ReserveAsync(pin, consumer, handle, new MemberBackendAttempt(sessionId, publisher, transport, definitionDigest), ct);

    private async Task<bool> ReserveAsync(MemberServicePin pin, ConsumerId consumer, string handle,
        MemberBackendAttempt? attempt, CancellationToken ct, Guid? receiverId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!Coherent(pin, consumer) || handle is not { Length: 32 } || !handle.All(char.IsAsciiHexDigitUpper))
            return false;

        await using var scope = scopes.CreateAsyncScope();
        var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        return await publications.ReserveOpeningAsync(pin, consumer, handle, attempt, ct, receiverId);
    }

    private async Task<MemberServiceSnapshot?> ReadAsync(MemberBindingKey? key, MemberAccessEvidence? evidence,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var publications = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        return await publications.ResolveServiceAsync(key, evidence, ct);
    }

    // This is an equality stamp, never a bearer credential. The database
    // supplies the entire candidate again. Include the concrete audience
    // because serializing its base type alone would erase the assignment.
    internal static MemberServicePin? Pin(MemberServiceSnapshot snapshot)
    {
        var binding = snapshot.Binding;
        var target = snapshot.Target;
        var key = binding.Key;
        var client = binding.Approval.Client;
        var grant = target.Grant;
        if (binding.Path.Audience is not AssignedAccount account ||
            account.Account != client.Session.User || account.MembershipGeneration != client.Session.Generation ||
            client.Session.User.Value != key.AccountId || client.Space.Value != key.SpaceId ||
            client.Application != key.ClientId || grant.ConsumerId != client.Consumer ||
            grant.Id != binding.Approval.Grant || grant.ApprovedByUserId.Value == Guid.Empty ||
            grant.ApprovedByUserId.Value == key.AccountId || target.Server.Id.Value != key.ServerId ||
            target.Server.SpaceId != client.Space || grant.McpServerId != target.Server.Id ||
            grant.SpaceId != client.Space || grant.Status != GrantStatus.Active || grant.RevokedAt is not null ||
            grant.ApprovedDefinitionDigest != binding.Approval.Publication.ApprovedDigest ||
            target.Server.Status != McpServerStatus.Published || !target.Server.IsAsserted ||
            McpServerDefinition.Digest(target.Server) != grant.ApprovedDefinitionDigest)
            return null;

        var stamp = Stamp(binding, account, grant.ApprovedAt, grant.ApprovedByUserId);
        return new(key.ActivationId, key.AuthorizationId, key.AccountId, key.ApplicationId, key.ClientId,
            key.SpaceId, key.ServerId, grant.Id.Value, grant.ApprovedByUserId.Value, stamp);
    }

    // Live admission and reconstruction after withdrawal must agree on the
    // serialized fields, including their order and the version at opening.
    internal static string Stamp(LiveMemberBinding binding, AssignedAccount account,
        DateTimeOffset approvedAt, UserId approvedByUserId) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, Binding = binding, Audience = account, ApprovedAt = approvedAt, ApprovedByUserId = approvedByUserId
        })));
}
