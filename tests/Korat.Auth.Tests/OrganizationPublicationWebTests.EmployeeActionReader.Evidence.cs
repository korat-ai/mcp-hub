using System.Data.Common;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeActionReaderRequiresExplicitCompatibilityAndCurrentAuthority() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var original = await ReadActionPolicyRecordAsync(card.Db, card);
            Assert.Equal("serviceWide", original.Mode);
            Assert.Null(original.Stamp);
            // An ordinary grant works even before the first catalog and without a review lifetime.
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>().ExecuteDeleteAsync());
            var probes = 0;
            var live = ReaderLive(card, "") with
            {
                ReadLocal = _ => { probes++; return null; },
                ReadWorker = _ => { probes++; return Task.FromResult<MemberToolWorkerStamp?>(null); }
            };
            var call = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.UseServiceRoute, call.Client);
            Assert.NotNull(call.Ticket);
            Assert.Equal(MemberActionClient.UseServiceRoute,
                (await ReaderRecheckAsync(card, live, PolicyReading, call.Ticket)).Client);
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, null));
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyPublishing, call.Ticket));
            var compatible = ReaderAdmission(card);
            foreach (var other in new[]
            {
                compatible with { ReceiverId = Guid.NewGuid() },
                compatible with { Handle = MintIntentHandle() },
                compatible with { ConnectionId = ConnectionId.New().Value },
                compatible with { Enrollment = MemberActionEnrollment.Unknown }
            })
            {
                AssertReaderWithheld(await ReaderListAsync(card, live, other));
                AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, other));
            }
            var catalog = await ReaderListAsync(card, live);
            Assert.Equal(MemberActionClient.UseServiceRoute, catalog.Client);
            Assert.Empty(catalog.Tools);
            var restricted = ReaderAdmission(card, MemberActionEnrollment.Restricted);
            AssertReaderWithheld(await ReaderListAsync(card, live, restricted));
            AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, restricted));
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, call.Ticket, restricted));
            AssertReaderWithheld(await ReaderSelectAsync(card, live with { IsActive = _ => false }, PolicyReading));
            await card.Withdraw();
            AssertReaderWithheld(await ReaderListAsync(card, live));
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, call.Ticket));
            Assert.Equal(0, probes);
        }, stream: false);

    [Fact]
    public Task EmployeeActionReaderBindsTheOriginalAdmissionWithoutAnOwnerSession() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var expected = ReaderAdmission(card, MemberActionEnrollment.Restricted);
            var pin = expected.Pin;
            var owner = new Korat.Domain.Auth.UserId(card.Owner.Id);
            var sessions = card.Db.AuthSessions.Where(s => s.UserId == owner && s.RevokedAt == null);
            Assert.True(await sessions.ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, card.Clock.Now)) > 0);
            Assert.False(await sessions.AnyAsync());
            var before = await EmployeeReaderAuditSequencesAsync(card.Db);
            var selected = await ReaderSelectAsync(card, live, PolicyReading, expected);
            Assert.Equal(MemberActionClient.Selected, selected.Client);
            Assert.NotNull(selected.Ticket);
            foreach (var mismatch in new[]
            {
                expected with { Enrollment = MemberActionEnrollment.Unknown },
                expected with { Handle = MintIntentHandle() },
                expected with { ReceiverId = Guid.NewGuid() },
                expected with { SessionId = SessionId.New().Value },
                expected with { ConnectionId = ConnectionId.New().Value },
                expected with { Consumer = ConsumerId.New() },
                expected with { Pin = pin with { ActivationId = Guid.NewGuid() } },
                expected with { Pin = pin with { GrantId = GrantId.New().Value } },
                expected with { Pin = pin with { AuthorizationId = Guid.NewGuid().ToString("N") } },
                expected with { Pin = pin with { ApplicationId = Guid.NewGuid().ToString("N") } },
                expected with { Pin = pin with { OwnerId = Guid.NewGuid() } },
                expected with { Pin = pin with { AccountId = Guid.NewGuid() } },
                expected with { Pin = pin with { ClientId = "different-client" } },
                expected with { Pin = pin with { SpaceId = SpaceId.New().Value } },
                expected with { Pin = pin with { ServerId = McpServerId.New().Value } },
                expected with { Pin = pin with { Stamp = new string('A', 64) } }
            })
            {
                AssertReaderWithheld(await ReaderListAsync(card, live, mismatch));
                AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, mismatch));
            }
            Assert.Equal(MemberActionClient.Selected,
                (await ReaderRecheckAsync(card, live, PolicyReading, selected.Ticket, expected)).Client);
            Assert.Equal(before, await EmployeeReaderAuditSequencesAsync(card.Db));
        }, initial: PolicyListing, reviewSeconds: 3600);

    [Fact]
    public Task EmployeeActionReaderEmptyRestrictedChoiceDoesNotFallBackToServiceWide() =>
        WithEmployeeListStatusAsync(async card =>
        {
            var review = await ReviewActionPolicyAsync(card, card.WriterServices);
            var live = ReaderLive(card, review.Basis.SnapshotDigest);
            var original = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.UseServiceRoute, original.Client);
            Assert.NotNull(original.Ticket);
            await SaveActionPolicyAsync(card, card.WriterServices,
                new(review.Basis, Guid.NewGuid(), MemberActionMode.Restricted, []));
            var list = await ReaderListAsync(card, live);
            Assert.Equal(MemberActionClient.Selected, list.Client);
            Assert.Empty(list.Tools);
            AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading));
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, original.Ticket));
            // A restored ordinary policy has the same effect on new requests,
            // but it must not revive a selection from an earlier revision.
            var restricted = await ReviewActionPolicyAsync(card, card.ReaderServices);
            await SaveActionPolicyAsync(card, card.WriterServices,
                new(restricted.Basis, Guid.NewGuid(), MemberActionMode.ServiceWide, []));
            var restored = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.UseServiceRoute, restored.Client);
            Assert.NotNull(restored.Ticket);
            AssertReaderWithheld(await ReaderRecheckAsync(card, live, PolicyReading, original.Ticket));
            AssertReaderWithheld(await ReaderListAsync(card, live, ReaderAdmission(card, MemberActionEnrollment.Restricted)));
            Assert.Equal(MemberActionClient.UseServiceRoute,
                (await ReaderRecheckAsync(card, live, PolicyReading, restored.Ticket)).Client);
        }, initial: PolicyListing, reviewSeconds: 3600);

    [Fact]
    public Task EmployeeActionReaderWithholdsDamagedMissingAndUnreadablePolicy()
    {
        var fault = new EmployeePolicyFault();
        return WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var host = card.WriterServices;
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(card, live, PolicyReading, host: host)).Client);
            foreach (var mode in new[] { "missing", "unsupported", "malformed", "failure" })
            {
                fault.Mode = mode;
                var before = fault.Hits;
                AssertReaderWithheld(await ReaderListAsync(card, live, host: host));
                AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, host: host));
                Assert.Equal(before + 2, fault.Hits);
            }
            fault.Mode = null;
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(card, live, PolicyReading, host: host)).Client);
        }, initial: PolicyListing, reviewSeconds: 3600, writerInterceptor: fault);
    }

    // Leave constraints and immutable history intact. Only the reader's copy
    // of a row (or the result set itself) changes, never the stored decision.
    private sealed class EmployeePolicyFault : DbCommandInterceptor, IMaterializationInterceptor
    {
        internal string? Mode { get; set; }
        internal int Hits { get; private set; }
        internal int EnrollmentReads { get; private set; }

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is MemberActionPolicyRecord copy && Mode == "wide-copy")
            {
                Hits++;
                copy.Mode = "serviceWide";
                copy.Rules = null;
            }
            if (entity is MemberActionPolicyRecord row && Mode is "unsupported" or "malformed")
            {
                Hits++;
                if (Mode == "unsupported") row.FormatVersion++;
                else row.Rules = [0xff, 0xff, 0xff, 0xff];
            }
            return entity;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            const string enrollment = "SELECT r.\"ActionEnrollment\" AS \"Value\"";
            if (Mode is "no-approval" or "unknown-approval" or "changed-approval" &&
                command.CommandText.Contains(enrollment, StringComparison.Ordinal))
            {
                EnrollmentReads++;
                if (Mode != "changed-approval" || EnrollmentReads % 2 == 0)
                {
                    Hits++;
                    command.CommandText = Mode == "no-approval"
                        ? command.CommandText.Replace("WHERE a.", "WHERE FALSE AND a.", StringComparison.Ordinal)
                        : command.CommandText.Replace(enrollment, Mode == "unknown-approval"
                            ? "SELECT 'unknown'::text AS \"Value\""
                            : "SELECT 'compatible'::text AS \"Value\"", StringComparison.Ordinal);
                }
            }
            const string policies = "FROM \"MemberActionPolicies\"";
            if (Mode is "missing" or "failure" && command.CommandText.Contains(policies, StringComparison.Ordinal))
            {
                Hits++;
                if (Mode == "failure") throw new InvalidOperationException("Synthetic storage interruption");
                command.CommandText = command.CommandText.Replace(policies,
                    "FROM (SELECT * FROM \"MemberActionPolicies\" WHERE FALSE)", StringComparison.Ordinal);
            }
            return new(result);
        }
    }

    [Fact]
    public Task EmployeeActionReaderRequiresFiniteObservationLifetime() =>
        WithEmployeeListStatusAsync(async card =>
        {
            // The second host has an organization override. The first has no default.
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, (await ReaderSelectAsync(card, live, PolicyReading)).Client);
            AssertReaderWithheld(await ReaderListAsync(card, live, host: card.WriterServices));
            AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, host: card.WriterServices));

            // A restored snapshot outside a completed capture has no trusted timestamp.
            var replacement = Guid.NewGuid();
            Assert.Equal(1, await card.Db.Set<MemberToolObservation>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SnapshotId, replacement)));
            var undated = await ReadToolObservationCompletionAsync(card.Db, card.Scope);
            Assert.Null(undated.SnapshotCapturedAt);
            Assert.Null(undated.LastCompletedAt);
            card.Reads.Key = card.Reads.Key with { SnapshotId = replacement };
            var restored = ReaderLive(card, await ReaderDigestAsync(card));
            AssertReaderWithheld(await ReaderListAsync(card, restored));
            AssertReaderWithheld(await ReaderSelectAsync(card, restored, PolicyReading));
        }, initial: PolicyListing, ownerReviewSeconds: 3600);

    [Theory]
    [InlineData("head")]
    [InlineData("gap")]
    [InlineData("pending")]
    [InlineData("disconnected")]
    [InlineData("finished")]
    [InlineData("expiry")]
    [InlineData("employee")]
    [InlineData("owner")]
    [InlineData("source")]
    public Task EmployeeActionReaderRechecksAfterTheLastWorkerRead(string change) =>
        WithEmployeeListStatusAsync(async card =>
        {
            var live = await RestrictEmployeeReaderAsync(card, card.ReaderServices, PolicyReading);
            var selected = await ReaderSelectAsync(card, live, PolicyReading);
            Assert.Equal(MemberActionClient.Selected, selected.Client);
            Assert.NotNull(selected.Ticket);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var paused = live with
            {
                ReadWorker = async token =>
                {
                    if (++reads == 2)
                    {
                        reached.TrySetResult();
                        await release.Task.WaitAsync(token);
                    }
                    return card.Reads.Stamp;
                }
            };
            var pending = ReaderRecheckAsync(card, paused, PolicyReading, selected.Ticket, ct: ct);
            try
            {
                Assert.Same(reached.Task, await Task.WhenAny(reached.Task, pending).WaitAsync(ct));
                var key = card.Reads.Key;
                var db = card.Db;
                switch (change)
                {
                    case "head":
                        db.Add(new MemberToolReadHead { ActivationId = key.Pin.ActivationId,
                            GrantId = key.Pin.GrantId, Revision = Guid.NewGuid() });
                        Assert.Equal(1, await db.SaveChangesAsync(ct));
                        break;
                    case "gap":
                        db.Add(new MemberToolStreamGap { SessionId = key.SessionId, StreamId = key.StreamId });
                        Assert.Equal(1, await db.SaveChangesAsync(ct));
                        break;
                    case "pending":
                        Assert.Equal(MemberToolStatus.Pending, (await card.Observer.BeginAsync(card.Scope, ct)).Status);
                        break;
                    case "disconnected":
                        Assert.Equal(1, await db.Set<MemberToolStream>().Where(x => x.SessionId == key.SessionId)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Connected, false), ct));
                        break;
                    case "finished":
                        Assert.Equal(1, await db.Set<MemberHttpExecution>().Where(x => x.SessionId == key.SessionId)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmedAt, card.Clock.Now), ct));
                        break;
                    case "expiry":
                        var row = await ReadToolObservationCompletionAsync(db, card.Scope);
                        card.Clock.Now = Assert.IsType<DateTimeOffset>(row.SnapshotCapturedAt).AddSeconds(60);
                        break;
                    case "employee":
                        await card.Withdraw().WaitAsync(ct);
                        break;
                    case "owner":
                        Assert.Equal(1, await db.SpaceMembers.Where(x => x.SpaceId == key.Pin.SpaceId &&
                            x.UserId == card.Owner.Id.ToString("N")).ExecuteDeleteAsync(ct));
                        break;
                    case "source":
                        var repository = card.WriterServices.GetRequiredService<IMetadataRepository>();
                        var server = Assert.IsType<McpServer>(await repository.GetMcpServerAsync(new(key.Pin.ServerId)));
                        server.RemoteUrl += "-synthetic-revision";
                        await repository.UpsertMcpServerAsync(server).WaitAsync(ct);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(change));
                }
                Assert.False(pending.IsCompleted);
            }
            finally { release.TrySetResult(); }
            AssertReaderWithheld(await pending.WaitAsync(ct));
            AssertReaderWithheld(await ReaderListAsync(card, live, ct: ct));
            AssertReaderWithheld(await ReaderSelectAsync(card, live, PolicyReading, ct: ct));
        }, initial: PolicyListing, reviewSeconds: 60);

    private static void AssertReaderWithheld(MemberActionCatalog catalog)
    {
        Assert.Equal(MemberActionClient.Unavailable, catalog.Client);
        Assert.Empty(catalog.Tools);
    }

    private static void AssertReaderWithheld(MemberActionCall call)
    {
        Assert.Equal(MemberActionClient.Unavailable, call.Client);
        Assert.Null(call.Ticket);
    }
}
