using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string RestoreCaseMarker = "checking.restore";

    private sealed record WithdrawalRestoreSnapshot(VersionedWithdrawalStart Withdrawal, string DecisionHash,
        string? RecoveryEvidenceHash)
    {
        public override string ToString() => nameof(WithdrawalRestoreSnapshot);
    }

    [Fact]
    public async Task PrepareWithdrawalRestore()
    {
        RequireProcessFixture();
        foreach (var sample in RecoveryCases)
        {
            // The supervisor can fail outside the lifetime of a child. Keep only the fixed
            // case name until all checks for that case have passed.
            Signal(RestoreCaseMarker, sample.Name);
            var (ready, before) = await CheckProcessExitAsync<RecoveryReady, WithdrawalRestoreSnapshot>(
                sample.ReadyFile, ["recovery-exit", sample.Name],
                (item, db, factory, ct) => ReadRestoreWithdrawalAsync(item, sample, db, factory, resumed: false, ct));
            // CheckProcessExitAsync has confirmed abrupt worker loss and an unchanged fresh read.
            if (ready.Lease is { } lease)
            {
                // Prove the claim was still live at process loss, before any archive delay.
                var live = await ReadExitSnapshotAsync(ready, (_, db, _, ct) => db.Database.SqlQuery<bool>(
                    $"""SELECT clock_timestamp() < {lease.Due} AS "Value" """).SingleAsync(ct));
                Assert.True(live, "The source worker must exit before its claim expires.");
            }
            Signal($"restore-snapshot.{sample.Name}", RestoreFingerprint(before));
            File.Delete(Handshake(RestoreCaseMarker));
        }
    }

    [Fact]
    public async Task ResumeRestoredWithdrawal()
    {
        RequireProcessFixture();
        foreach (var sample in RecoveryCases)
        {
            Signal(RestoreCaseMarker, sample.Name);
            var ready = JsonSerializer.Deserialize<RecoveryReady>(await AwaitSignalAsync(sample.ReadyFile))!;
            var fingerprint = await AwaitSignalAsync($"restore-snapshot.{sample.Name}");
            Assert.True(fingerprint.Length == 64 && fingerprint.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'));
            var before = await ReadExitSnapshotAsync(ready,
                (item, db, factory, ct) => ReadRestoreWithdrawalAsync(item, sample, db, factory, resumed: false, ct));
            Assert.True(fingerprint == RestoreFingerprint(before), "Restored withdrawal differs from the source snapshot.");

            await ResumeRecoveryAsync(ready, sample, restored: true);
            var after = await ReadExitSnapshotAsync(ready,
                (item, db, factory, ct) => ReadRestoreWithdrawalAsync(item, sample, db, factory, resumed: true, ct,
                    before.Withdrawal.AuditCount));
            var expected = before with
            {
                Withdrawal = before.Withdrawal with { PendingSnapshotHash = null },
                RecoveryEvidenceHash = null
            };
            Assert.True(expected == after, "Recovery changed the original withdrawal history.");
            SignalRecoveryResult(sample);
            File.Delete(Handshake(RestoreCaseMarker));
        }
    }

    private static string RestoreFingerprint<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static async Task<WithdrawalRestoreSnapshot> ReadRestoreWithdrawalAsync(RecoveryReady ready,
        RecoveryCase sample, KoratDbContext db, IDbContextFactory<KoratDbContext> factory, bool resumed,
        CancellationToken ct, int? originalAuditCount = null)
    {
        var withdrawal = await ReadVersionedWithdrawalAsync(ready, sample, db, factory, candidate: true,
            resumed, ct, originalAuditCount);
        var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
        var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == activation.RequestId, ct);
        var grant = await db.Grants.AsNoTracking().SingleAsync(g => g.MemberActivationId == activation.Id, ct);
        Assert.True(request.DecidedBy == request.OwnerId && request.DecidedAt.HasValue && request.ReviewedVersion.HasValue);
        Assert.True(request.Status == "withdrawn" && request.WithdrawnAt == withdrawal.Start.Revoked);
        Assert.True(request.EmployeeId == activation.AccountId && request.OrganizationId == withdrawal.Start.History.Organization);
        // The request status alone cannot identify the initiator. Both paths store "withdrawn".
        var reason = sample.ByOwner ? "owner_revoked" : "withdrawn";
        var initiator = sample.ByOwner ? request.OwnerId : request.EmployeeId;
        Assert.NotEqual(request.EmployeeId, request.OwnerId);
        Assert.True(activation.RevocationReason == reason && grant.Id == activation.GrantId);
        Assert.True(grant.Status == GrantStatus.Revoked && grant.RevokedAt == request.WithdrawnAt);
        Assert.True(grant.ApprovedByUserId == request.OwnerId.ToString("N") && grant.RevokedByUserId == initiator.ToString("N"));

        var requestAudits = await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.MemberServiceRequest &&
            e.TargetId == request.Id.ToString("N")).OrderBy(e => e.Seq).ToArrayAsync(ct);
        var actions = new[] { "submit", "approve", sample.ByOwner ? "revoke" : "withdraw" };
        Assert.Equal(actions.Length, requestAudits.Length);
        for (var i = 0; i < actions.Length; i++)
        {
            var audit = requestAudits[i];
            using var details = JsonDocument.Parse(audit.DetailsJson!);
            var actor = actions[i] is "approve" or "revoke" ? request.OwnerId : request.EmployeeId;
            Assert.True(audit.ActorType == AuditActorTypes.User && audit.ActorId == actor.ToString("N") &&
                audit.SpaceId == request.SpaceId && audit.Outcome == AuditOutcomes.Success);
            Assert.True(details.RootElement.GetProperty("action").GetString() == actions[i]);
        }
        var revoked = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct);
        Assert.True(revoked.TargetType == "member_activation" && revoked.TargetId == activation.Id.ToString("N") &&
            revoked.ActorType == AuditActorTypes.User && revoked.ActorId == initiator.ToString("N") &&
            revoked.SpaceId == request.SpaceId && revoked.Outcome == AuditOutcomes.Success);
        using var revocation = JsonDocument.Parse(revoked.DetailsJson!);
        Assert.True(revocation.RootElement.GetProperty("reason").GetString() == reason &&
            revocation.RootElement.GetProperty("requestId").GetGuid() == request.Id &&
            revocation.RootElement.GetProperty("publicationId").GetGuid() == request.PublicationId);

        var receivers = await db.Set<MemberReceiverStop>().AsNoTracking().OrderBy(r => r.Handle).ToArrayAsync(ct);
        Assert.NotEmpty(receivers);
        Assert.All(receivers, receiver => Assert.NotNull(receiver.DrainedAt));
        string? recoveryEvidence = null;
        if (!resumed)
        {
            // Anchor the original recovery inventory. Expectations derived only from the
            // restored inventory could miss lost handles or HTTP execution receipts.
            var handles = await db.Set<MemberHandleIntent>().AsNoTracking().ToArrayAsync(ct);
            var executions = await db.Set<MemberHttpExecution>().AsNoTracking().ToArrayAsync(ct);
            Assert.True(handles.Select(h => h.Handle).ToHashSet().SetEquals(receivers.Select(r => r.Handle)));
            Assert.NotEmpty(executions);
            recoveryEvidence = RestoreFingerprint(new
            {
                Handles = handles.OrderBy(h => h.Handle, StringComparer.Ordinal).ToArray(),
                Executions = executions.OrderBy(e => e.SessionId, StringComparer.Ordinal).ThenBy(e => e.ExecutionId).ToArray()
            });
        }

        return new(withdrawal, RestoreFingerprint(new { request, grant, receivers }), recoveryEvidence);
    }
}
