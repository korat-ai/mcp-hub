using System.Data.Common;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record ApprovedOpening(IMemberServicePolicy Policy, MemberServicePin Pin, ConsumerId Consumer,
        MemberServiceTarget Target, IDbContextFactory<KoratDbContext> Databases, Func<Task> Withdraw, ReviewClock Clock)
    {
        internal required Func<Task<ApprovedOpening>> Reapprove { get; init; }
        internal required IMemberSessionAuthority Authority { get; init; }
        internal required IDbContextFactory<KoratDbContext> ReceiverDatabases { get; init; }
        internal required IServiceScopeFactory ReaderScopes { get; init; }
        internal required IServiceScopeFactory WriterScopes { get; init; }

        public Task<bool> HandleAsync(string handle, CancellationToken ct = default) =>
            Policy.ReserveHandleAsync(Pin, Consumer, handle, ct);

        public Task<bool> BackendAsync(string handle, SessionId id, CancellationToken ct = default) =>
            Policy.ReserveBackendAsync(Pin, Consumer, handle, id, Target.Server.PublisherNodeId,
                Target.Server.Transport, McpServerDefinition.Digest(Target.Server), ct);
    }

    // Use the initial schema for issuance as well as both hosts. A later rollback
    // cannot cross a migration that has already recorded this activation as history.
    private static Task WithApprovedOpeningAsync(Func<ApprovedOpening, Task> run, IInterceptor? observer = null,
        string? initialMigration = null, bool datedAccess = false) =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var member = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, member);
            using var client = CreateRenewalClient(reader);
            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            var approval = await ApproveConfirmationAsync(writer, owner, member, browser, initial.Url);
            // Both test hosts carry the fault injector. Keep the witness
            // independent so assertions observe only committed state.
            await using var read = Database(writer);
            await using var witness = BuildActivationProvider(read.Database.GetConnectionString()!, clock);
            var dbs = witness.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            var policy = reader.Services.GetRequiredService<IMemberServicePolicy>();
            async Task<ApprovedOpening> Activate(RequestRow request)
            {
                var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, request));
                AssertRenewalSuccess(tokens, offline: true);
                if (datedAccess)
                    await DateIssuedAccessAsync(read);
                var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, request, true);
                var entry = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
                var pin = Assert.IsType<MemberServicePin>(entry.Member);
                var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, entry.ConsumerIdentity,
                    entry.SpaceId, new(pin.ServerId), default));
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(member, request, "withdraw"));
                return new(policy, pin, entry.ConsumerIdentity, target, dbs, Withdraw, clock)
                {
                    Authority = reader.Services.GetRequiredService<IMemberSessionAuthority>(),
                    ReaderScopes = reader.Services.GetRequiredService<IServiceScopeFactory>(),
                    WriterScopes = writer.Services.GetRequiredService<IServiceScopeFactory>(),
                    ReceiverDatabases = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
                    Reapprove = async () => await Activate(await RequestRenewalApprovalAsync(browser, owner,
                        member, request.PublicationId, offline: true))
                };
            }
            await run(await Activate(approval));
        }, EnableServiceEntry, observer, initialMigration);

    private static string MintIntentHandle() => Convert.ToHexString(Guid.NewGuid().ToByteArray());

    [Fact]
    public Task ServiceOpeningRecordsBothBoundariesBeforeWithdrawalDuringOpen() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var handle = MintIntentHandle();
            var pin = fixture.Pin;
            var consumer = fixture.Consumer;
            var server = fixture.Target.Server;
            var calls = new List<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            SessionId? observed = null;
            async Task Register(string actual)
            {
                Assert.Equal(handle, actual);
                await using var db = await fixture.Databases.CreateDbContextAsync(ct);
                var saved = await db.Set<MemberHandleIntent>().SingleAsync(ct);
                var activation = await db.Set<MemberActivation>().SingleAsync(ct);
                Assert.Equal((handle, pin.ActivationId, pin.GrantId, pin.Stamp, consumer.Value, activation.Version),
                    (saved.Handle, saved.ActivationId, saved.GrantId, saved.Stamp, saved.ConsumerId, saved.ActivationVersion));
                Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(ct));
                calls.Add("registered");
            }
            async Task Open(RelaySession opened)
            {
                await using var db = await fixture.Databases.CreateDbContextAsync(ct);
                var saved = await db.Set<MemberBackendIntent>().SingleAsync(ct);
                var reviewed = await db.Set<MemberServiceRequest>().SingleAsync(ct);
                Assert.Equal((handle, opened.Id.Value, server.Transport, reviewed.ExecutionBinding, reviewed.DefinitionDigest),
                    (saved.Handle, saved.SessionId, saved.Transport, saved.ExecutionBinding, saved.DefinitionDigest));
                Assert.Equal(SpaceMcpConsumerIdentity.SyntheticConnectionId(handle), opened.AgentConnectionId);
                Assert.Equal(opened.PublisherNodeId.Value, saved.PublisherNodeId);
                Assert.Equal(pin.GrantId, opened.GrantId.Value);
                Assert.False(await db.Sessions.AnyAsync(s => s.Id == opened.Id.Value, ct));
                observed = opened.Id;
                calls.Add("opening");
                await fixture.Withdraw();
                calls.Add("withdrawn");
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SessionAdmissionCharacterizationTests.InitializeApprovedServiceAsync(fixture.Policy, pin,
                    consumer, server, handle, Register, Open, ct));
            // The aggregator can turn failed opens into an empty catalog.
            // Require evidence from both callbacks independently of the exception.
            Assert.Equal(["registered", "opening", "withdrawn"], calls);
            await using var check = await fixture.Databases.CreateDbContextAsync(ct);
            var retired = await check.Set<MemberActivation>().SingleAsync(ct);
            Assert.NotNull(retired.RevokedAt);
            Assert.Null(retired.InvalidationCompletedAt);
            var queued = await check.Set<MemberInvalidationProgress>().SingleAsync(ct);
            Assert.Equal(pin.ActivationId, queued.ActivationId);
            Assert.False(await check.Sessions.AnyAsync(ct));
            var stored = await check.Set<MemberHandleIntent>().SingleAsync(ct);
            Assert.NotEqual(retired.Version, stored.ActivationVersion);
            var opened = Assert.IsType<SessionId>(observed);
            Assert.Equal(opened.Value, (await check.Set<MemberBackendIntent>().SingleAsync(ct)).SessionId);
            var recovery = new MemberOpeningRecovery(fixture.Databases);
            var page = Assert.IsType<MemberOpeningRecovery.Page>(
                await recovery.ReadAsync(queued.OrganizationId, pin.ActivationId, pin.GrantId, ct: ct));
            Assert.Null(page.Next);
            var found = Assert.Single(page.Items);
            Assert.Equal((handle, pin, consumer, stored.ActivationVersion, opened.Value),
                (found.Handle, found.Pin, found.Consumer, found.ActivationVersion, found.Backend!.SessionId));
            Assert.False(await fixture.HandleAsync(MintIntentHandle(), ct));
            Assert.False(await fixture.BackendAsync(handle, SessionId.New(), ct));
        });

    [Fact]
    public Task ServiceOpeningReapprovalKeepsOriginalReservationsSeparate() =>
        WithApprovedOpeningAsync(async previous =>
        {
            var handle = MintIntentHandle();
            var backend = SessionId.New();
            Assert.True(await previous.HandleAsync(handle));
            Assert.False(await previous.HandleAsync(handle));
            Assert.True(await previous.BackendAsync(handle, backend));
            Assert.False(await previous.BackendAsync(handle, backend));
            await previous.Withdraw();

            var fresh = await previous.Reapprove();
            Assert.Equal(previous.Consumer, fresh.Consumer);
            Assert.Equal(previous.Pin.ServerId, fresh.Pin.ServerId);
            Assert.NotEqual(previous.Pin.ActivationId, fresh.Pin.ActivationId);
            Assert.False(await fresh.HandleAsync(handle));
            Assert.False(await fresh.BackendAsync(handle, SessionId.New()));
            Assert.False(await previous.BackendAsync(handle, SessionId.New()));
            var next = MintIntentHandle();
            Assert.True(await fresh.HandleAsync(next));
            Assert.False(await fresh.BackendAsync(next, backend));

            var calls = new List<SessionId>();
            var result = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(fresh.Policy,
                fresh.Pin, fresh.Consumer, fresh.Target.Server, next, session =>
                {
                    calls.Add(session.Id);
                    return Task.CompletedTask;
                });
            var actual = Assert.IsType<AdmissionResult.Opened>(result);
            Assert.Equal(actual.SessionId, Assert.Single(calls));
            await using var db = await previous.Databases.CreateDbContextAsync();
            var rows = await db.Set<MemberBackendIntent>().ToDictionaryAsync(s => s.Handle, s => s.SessionId);
            Assert.Equal(2, rows.Count);
            Assert.Equal(backend.Value, rows[handle]);
            Assert.Equal(actual.SessionId.Value, rows[next]);
            Assert.Equal(previous.Pin.ActivationId, (await db.Set<MemberInvalidationProgress>().SingleAsync()).ActivationId);
        });

    [Fact]
    public Task ServiceOpeningRejectsWrongConsumerParentOrDefinitionWithoutWrites() =>
        WithApprovedOpeningAsync(async fixture =>
        {
            var handle = MintIntentHandle();
            var pin = fixture.Pin;
            var policy = fixture.Policy;
            var consumer = fixture.Consumer;
            var server = fixture.Target.Server;
            var digest = McpServerDefinition.Digest(server);
            var stamp = pin.Stamp[0] == '0' ? "1" + pin.Stamp[1..] : "0" + pin.Stamp[1..];
            Assert.False(await policy.ReserveHandleAsync(pin with { Stamp = stamp }, consumer, handle, default));
            Assert.False(await policy.ReserveHandleAsync(pin, new("other"), handle, default));
            Assert.False(await fixture.HandleAsync("not-an-issued-handle"));
            Assert.False(await fixture.BackendAsync(handle, SessionId.New()));
            Assert.True(await fixture.HandleAsync(handle));
            Assert.False(await policy.ReserveBackendAsync(pin, consumer, handle, SessionId.New(),
                NodeId.New(), server.Transport, digest, default));
            Assert.False(await policy.ReserveBackendAsync(pin, consumer, handle, SessionId.New(),
                server.PublisherNodeId, "Stdio", digest, default));
            Assert.False(await policy.ReserveBackendAsync(pin, consumer, handle, SessionId.New(),
                server.PublisherNodeId, server.Transport, digest + "0", default));
            var existing = SessionId.New();
            await using var db = await fixture.Databases.CreateDbContextAsync();
            db.Sessions.Add(InvalidationSession(existing.Value, pin, consumer.Value));
            await db.SaveChangesAsync();
            Assert.False(await fixture.BackendAsync(handle, existing));
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync());
            Assert.Equal(handle, (await db.Set<MemberHandleIntent>().SingleAsync()).Handle);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceOpeningUnknownCommitKeepsEvidenceWithoutDispatch(bool backend)
    {
        var observer = new LostOpeningReply();
        return WithApprovedOpeningAsync(async fixture =>
        {
            var handle = MintIntentHandle();
            if (backend) Assert.True(await fixture.HandleAsync(handle));
            observer.Armed = true;
            var calls = 0;
            if (backend)
            {
                var result = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(fixture.Policy,
                    fixture.Pin, fixture.Consumer, fixture.Target.Server, handle, _ =>
                    {
                        calls++;
                        return Task.CompletedTask;
                    });
                Assert.IsType<AdmissionResult.Denied>(result);
            }
            else
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                Task Unexpected() { calls++; return Task.CompletedTask; }
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    SessionAdmissionCharacterizationTests.InitializeApprovedServiceAsync(fixture.Policy, fixture.Pin,
                        fixture.Consumer, fixture.Target.Server, handle, _ => Unexpected(), _ => Unexpected(), stop.Token));
            }

            Assert.Equal(1, observer.AcknowledgementsLost);
            Assert.Equal(0, calls);
            await using var db = await fixture.Databases.CreateDbContextAsync();
            Assert.Equal(handle, (await db.Set<MemberHandleIntent>().SingleAsync()).Handle);
            Assert.Equal(backend ? 1 : 0, await db.Set<MemberBackendIntent>().CountAsync());
            Assert.False(await db.Sessions.AnyAsync());
        }, observer);
    }

    [Fact]
    public Task ServiceOpeningWithdrawalDuringHandleAcknowledgementSkipsRegistration()
    {
        var observer = new WithdrawBeforeHandleReply();
        return WithApprovedOpeningAsync(async fixture =>
        {
            observer.Withdraw = fixture.Withdraw;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var handle = MintIntentHandle();
            var calls = new List<string>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SessionAdmissionCharacterizationTests.InitializeApprovedServiceAsync(fixture.Policy, fixture.Pin,
                    fixture.Consumer, fixture.Target.Server, handle,
                    _ => { calls.Add("registration"); return Task.CompletedTask; },
                    _ => { calls.Add("open"); return Task.CompletedTask; }, timeout.Token));

            Assert.True(observer.Withdrawn);
            await using var db = await fixture.Databases.CreateDbContextAsync();
            Assert.Equal(handle, (await db.Set<MemberHandleIntent>().SingleAsync()).Handle);
            Assert.Equal(fixture.Pin.ActivationId, (await db.Set<MemberInvalidationProgress>().SingleAsync()).ActivationId);
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync());
            Assert.Empty(calls);
        }, observer);
    }

    private sealed class WithdrawBeforeHandleReply : DbTransactionInterceptor
    {
        public Func<Task>? Withdraw { get; set; }
        public bool Withdrawn { get; private set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Withdraw is not { } withdraw || !eventData.Context!.ChangeTracker.Entries<MemberHandleIntent>().Any())
                return;
            Withdraw = null;
            await withdraw();
            Withdrawn = true;
        }
    }

    private sealed class LostOpeningReply : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public int AcknowledgementsLost { get; private set; }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            if (Armed && (tracker.Entries<MemberHandleIntent>().Any() || tracker.Entries<MemberBackendIntent>().Any()))
            {
                AcknowledgementsLost++;
                throw new IOException("Synthetic missing reservation confirmation.");
            }
            return Task.CompletedTask;
        }
    }
}
