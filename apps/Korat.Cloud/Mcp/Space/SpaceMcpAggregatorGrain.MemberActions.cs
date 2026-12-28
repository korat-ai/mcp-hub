using Korat.Cloud.Web.Spaces;
using Korat.GrainInterfaces;

namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    // A notification can still be in transit after the source advanced its generation.
    // Bind to this activation's existing session and check both sides of the worker wait.
    public async Task<MemberToolWorkerStamp?> ReadMemberActionWorkerAsync(MemberToolWitnessKey key,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || key is null ||
            _consumerIdentity.Value != key.ConsumerId) return null;
        var admission = new MemberActionAdmission(key.Pin, _consumerIdentity, key.Handle, key.ReceiverId,
            key.SessionId, key.ConnectionId, MemberActionEnrollment.Restricted);
        var live = BindMemberActionLive(admission);
        if (live.ReadLocal(key) is not { } installed) return null;
        var worker = await live.ReadWorker(cancellationToken);
        return !cancellationToken.IsCancellationRequested && worker == installed.Stamp &&
            live.ReadLocal(key) == installed ? worker : null;
    }

    // Internal to an authorized request on this activation. Bind only after
    // registration. An incomplete open must never turn into a valid binding
    // because its database read happened to finish after registration.
    internal MemberActionLive BindMemberActionLive(MemberActionAdmission expected)
    {
        if (expected is not { Pin: { } pin } ||
            expected.Enrollment is not (MemberActionEnrollment.Compatible or MemberActionEnrollment.Restricted) ||
            string.IsNullOrWhiteSpace(expected.Handle) || string.IsNullOrWhiteSpace(expected.SessionId) ||
            expected.ReceiverId == Guid.Empty || _binding is not { } binding ||
            _memberRegistration is not { TransferTarget: { } receiver } registration ||
            _delivery is not { } delivery ||
            !_backendsBySessionId.TryGetValue(expected.SessionId, out var backend) ||
            receiver.Handle != expected.Handle || receiver.ReceiverId != expected.ReceiverId ||
            SpaceMcpConsumerIdentity.SyntheticConnectionId(expected.Handle).Value != expected.ConnectionId ||
            binding.SpaceId != pin.SpaceId || binding.ConsumerId != expected.Consumer.Value ||
            backend.SessionId != expected.SessionId || backend.ServerId != pin.ServerId)
            return MemberActionLive.Unavailable;

        // The grain is reentrant. A matching address on a later turn cannot
        // substitute another reservation, delivery leg, backend or publication.
        var publication = _memberToolScope;
        var installed = _memberToolWitness;
        var installedKey = installed?.InstalledKey();
        var worker = backend.ReadWorkerStamp;
        if (!Active(expected)) return MemberActionLive.Unavailable;
        return new(Active, ReadLocal, ReadWorkerAsync);

        bool Active(MemberActionAdmission actual) =>
            actual == expected && _initialized && ReferenceEquals(_binding, binding) &&
            _spaceId.Value == pin.SpaceId && _owner.Value == pin.OwnerId && _consumerIdentity == expected.Consumer &&
            _syntheticConn.Value == expected.ConnectionId && ReferenceEquals(_memberRegistration, registration) &&
            ReferenceEquals(_delivery, delivery) && HasActiveMemberDelivery(pin) &&
            IsCurrentBackend(backend) && _backendsBySlug.TryGetValue(backend.Slug, out var current) &&
            ReferenceEquals(current, backend) && ReferenceEquals(FindLiveBackend(pin.ServerId), backend) &&
            _catalog.HasGrantedServer(pin.ServerId);

        // Ordinary service-wide grants need no witness. Only the restricted
        // branch asks for an installed observation or contacts the HTTP worker.
        bool Installed() =>
            installed is { SnapshotDigest.Length: 64 } && publication is not null && installedKey is not null &&
            ReferenceEquals(_memberToolScope, publication) && ReferenceEquals(_memberToolWitness, installed) &&
            expected.Matches(installedKey) && Active(expected) &&
            CurrentMemberToolWitness(installedKey) == installed.Stamp;

        MemberActionWitness? ReadLocal(MemberToolWitnessKey key)
        {
            if (key != installedKey || !Installed()) return null;
            return new(installed!.Stamp, installed.SnapshotDigest!);
        }

        async Task<MemberToolWorkerStamp?> ReadWorkerAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (worker is null || !Installed()) return null;
            var stamp = await worker(ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return Installed() && stamp == installed!.Stamp ? stamp : null;
        }
    }
}
