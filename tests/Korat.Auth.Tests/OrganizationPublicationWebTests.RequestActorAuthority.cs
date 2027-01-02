using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task RequestActorChecksVersionAndOwnerOnEveryDecision() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, publication) =>
        {
            using var otherOwner = await SignInAsync(app, "other-owner");
            var otherSpace = await EnableAsync(otherOwner, "South");
            var pending = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(publication, pending.PublicationId);
            await using var db = Database(app);
            var original = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.NotNull(otherSpace.OrganizationId);
            Assert.NotEqual(original.OrganizationId, otherSpace.OrganizationId.Value);

            Assert.Equal(Conflict, await ActOnRequestAsync(owner, pending with { Version = Guid.NewGuid() }, "approve"));
            var activation = Assert.Single(probe.Calls(pending.Id));
            Assert.Equal(NotFound, await ActOnRequestAsync(otherOwner, pending, "approve"));
            Assert.Equal(NotFound, await ActOnRequestAsync(employee, pending, "approve"));
            await AssertRequestActorPendingAsync(db, pending);

            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "approve"));
            Assert.Equal(4, probe.Calls(pending.Id).Length);
            Assert.All(probe.Calls(pending.Id), call => Assert.Equal(activation, call));
            var approved = Assert.Single((await ReadRequestsAsync(employee)).Sent);
            Assert.Equal(pending.Id, approved.Id);
            Assert.Equal("approved", approved.Status);
            Assert.NotEqual(pending.Version, approved.Version);
            var stored = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal(owner.Id, stored.DecidedBy);
            Assert.Equal(approved.Version, stored.Version);
            await AssertRequestActorAuditAsync(db, pending.Id, "submit", "approve");
            await NoCredentialsAsync(db);
        });

    [Fact]
    public Task RequestActorChecksCurrentSourceAfterActivation() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var pending = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, pending with { Version = Guid.NewGuid() }, "approve"));
            var activation = Assert.Single(probe.Calls(pending.Id));
            await using var db = Database(app);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var repository = new EfMetadataRepository(app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            var server = await repository.GetMcpServerAsync(new McpServerId(request.ServerId));
            Assert.NotNull(server);
            server.RemoteUrl = SourceUrl + "-edited";
            await repository.UpsertMcpServerAsync(server);
            Assert.Equal(SourceUrl + "-edited", (await repository.GetMcpServerAsync(server.Id))!.RemoteUrl);

            Assert.Equal(NotFound, await ActOnRequestAsync(owner, pending, "approve"));
            Assert.Equal(new[] { activation, activation }, probe.Calls(pending.Id));
            await AssertRequestActorPendingAsync(db, pending);
        });

    [Fact]
    public Task RequestActorChecksCurrentRecipientMembershipAfterActivation() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var pending = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, pending with { Version = Guid.NewGuid() }, "approve"));
            var activation = Assert.Single(probe.Calls(pending.Id));
            await using var db = Database(app);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            Assert.Equal(employee.Id, request.EmployeeId);
            Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{request.AssignmentId}/revoke",
                new Operation(owner.Id, Guid.NewGuid())));

            Assert.Equal(NotFound, await ActOnRequestAsync(owner, pending, "approve"));
            Assert.Equal(new[] { activation, activation }, probe.Calls(pending.Id));
            await AssertRequestActorPendingAsync(db, pending);
        });

    [Fact]
    public Task RequestActorChecksBrowserSessionAfterHttpAuthentication() =>
        WithRequestActorAsync(async (app, _, probe, owner, employee, _) =>
        {
            var pending = await NewActorRequestAsync(app, owner, employee);
            Assert.Equal(Conflict, await ActOnRequestAsync(owner, pending with { Version = Guid.NewGuid() }, "approve"));
            var activation = Assert.Single(probe.Calls(pending.Id));
            var gate = probe.GateNext(pending.Id);
            var missing = pending with { Id = Guid.NewGuid() };
            var missingGate = probe.GateNext(missing.Id);
            var command = ActOnRequestAsync(owner, pending, "approve");
            var missingCommand = ActOnRequestAsync(owner, missing, "approve");
            await using var db = Database(app);
            try
            {
                // The HTTP endpoint has already authenticated the browser. End its
                // session before the real grain executes this decision.
                await Task.WhenAll(gate.Entered, missingGate.Entered).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(1, await db.AuthSessions.Where(s => s.UserId == new UserId(owner.Id) && s.RevokedAt == null)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, DateTimeOffset.UtcNow)));
            }
            finally
            {
                gate.Release();
                missingGate.Release();
            }
            var results = await Task.WhenAll(command, missingCommand).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(Forbidden, results[0]);
            Assert.Equal(Forbidden, results[1]);
            Assert.Equal(new[] { activation, activation }, probe.Calls(pending.Id));
            await AssertRequestActorPendingAsync(db, pending);
        });

    private static async Task AssertRequestActorPendingAsync(KoratDbContext db, RequestRow pending)
    {
        var stored = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == pending.Id);
        Assert.Equal("pending", stored.Status);
        Assert.Equal(pending.Version, stored.Version);
        Assert.Null(stored.DecidedBy);
        Assert.Null(stored.DecidedAt);
        Assert.Null(stored.ReviewedVersion);
        Assert.Null(stored.WithdrawnAt);
        await AssertRequestActorAuditAsync(db, pending.Id, "submit");
        Assert.False(await db.Set<MemberActivation>().AnyAsync());
        await NoCredentialsAsync(db);
    }
}
