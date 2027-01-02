using System.Data.Common;
using System.Net;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationSharingWebTests
{
    private const int JoinAttempts = 4;

    [Fact]
    public Task SharingInvitationActorRetriesAfterColleaguesExhaustItsAttempts() => WithFreshDatabaseAsync(async connection =>
    {
        var directory = new DirectoryContention(connection);
        await using var cluster = SpaceSharingCluster(connection, new SpaceSharingActivationProbe(), directory);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        using var late = await Login(app, "late");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var (recipient, invitation) = await InviteGuest(owner, manager, space, guest);
        var (lateRecipient, withdrawn) = await InviteGuest(owner, manager, space, late);
        await using var db = Factory(app).CreateDbContext();
        var binding = space.BindingId!.Value;
        var accept = new { recipient.AccountId, operationId = Guid.NewGuid() };

        // Another transaction commits to the directory during every attempt.
        directory.InterruptNext(JoinAttempts);
        Assert.Equal(ServiceUnavailable, await Send(guest, Invite(invitation) + "/accept", accept));
        Assert.Equal((JoinAttempts, JoinAttempts), (directory.Attempts, directory.Interrupted));
        await AssertInvitationState(db, invitation, binding, accepted: false, closed: false);
        await AssertNoInvitationChange(db, space, invitation, recipient.AccountId, accept.operationId, "accept");
        Assert.Equal(1, await MemberCount(db, space));

        // The browser sends the same operation again. It joins once and has one receipt.
        Assert.Equal(NoContent, await Send(guest, Invite(invitation) + "/accept", accept));
        Assert.Equal(NoContent, await Send(guest, Invite(invitation) + "/accept", accept));
        await AssertInvitationState(db, invitation, binding, accepted: true, closed: false);
        await AssertInvitationChange(db, space, invitation, recipient.AccountId, accept.operationId, "accept", false, true);
        Assert.Equal(2, await MemberCount(db, space));
        Assert.Equal(Conflict, await Send(guest, Invite(invitation) + "/decline", accept));
        Assert.Equal(Conflict, await Send(guest, Invite(invitation) + "/accept", Command(recipient.AccountId)));

        // A withdrawal between the two sends is a real conflict, even with the original ID.
        var second = new { lateRecipient.AccountId, operationId = Guid.NewGuid() };
        directory.InterruptNext(JoinAttempts);
        Assert.Equal(ServiceUnavailable, await Send(late, Invite(withdrawn) + "/accept", second));
        Assert.Equal(NoContent, await Send(owner, Invite(withdrawn) + "/revoke", Command(manager.AccountId)));
        Assert.Equal(Conflict, await Send(late, Invite(withdrawn) + "/accept", second));
        await AssertInvitationState(db, withdrawn, binding, accepted: false, closed: true);
        await AssertNoInvitationChange(db, space, withdrawn, lateRecipient.AccountId, second.operationId, "accept");
        Assert.Equal(2, await MemberCount(db, space));
    });

    [Theory]
    [InlineData("decline", PostgresErrorCodes.SerializationFailure)]
    [InlineData("accept", PostgresErrorCodes.UniqueViolation)]
    public Task SharingInvitationActorKeepsOtherExhaustedAnswersInConflict(string answer, string state) => WithFreshDatabaseAsync(async connection =>
    {
        var directory = new DirectoryContention(connection);
        await using var cluster = SpaceSharingCluster(connection, new SpaceSharingActivationProbe(), directory);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        using var guest = await Login(app, "guest");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var (recipient, invitation) = await InviteGuest(owner, manager, space, guest);
        var command = new { recipient.AccountId, operationId = Guid.NewGuid() };
        directory.InterruptNext(JoinAttempts, state);
        Assert.Equal(Conflict, await Send(guest, $"{Invite(invitation)}/{answer}", command));
        Assert.Equal((JoinAttempts, JoinAttempts), (directory.Attempts, directory.Interrupted));
        await using var db = Factory(app).CreateDbContext();
        await AssertInvitationState(db, invitation, space.BindingId!.Value, accepted: false, closed: false);
        await AssertNoInvitationChange(db, space, invitation, recipient.AccountId, command.operationId, answer);
    });

    [Fact]
    public Task SharingInvitationActorAdmitsColleaguesWhoAcceptTogether() => WithFreshDatabaseAsync(async connection =>
    {
        const int colleagues = 6;
        var directory = new DirectoryContention(connection);
        await using var cluster = SpaceSharingCluster(connection, new SpaceSharingActivationProbe(), directory);
        await cluster.DeployAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await using var app = await Host(connection, bindingCluster: cluster.Client);
        using var owner = await Login(app, "owner");
        var manager = await Overview(owner);
        var space = await Enable(owner, manager);
        var people = new List<(HttpClient Client, Guid Account, Guid Invitation, Guid Operation)>();
        try
        {
            for (var i = 0; i < colleagues; i++)
            {
                var client = await Login(app, $"colleague-{i}");
                var (recipient, invitation) = await InviteGuest(owner, manager, space, client);
                people.Add((client, recipient.AccountId, invitation, Guid.NewGuid()));
            }

            // All of them read the directory before any of them can change it.
            directory.GatherNext(colleagues);
            var sends = await Task.WhenAll(people.Select(JoinAsync));
            Assert.All(sends, count => Assert.InRange(count, 1, colleagues));
            Assert.InRange(directory.Attempts, 2 * colleagues - 1, int.MaxValue);

            await using var db = Factory(app).CreateDbContext();
            var store = new EfOrganizationSharing(Factory(app), TimeProvider.System);
            Assert.Equal(colleagues + 1, await MemberCount(db, space));
            foreach (var person in people)
            {
                await AssertInvitationState(db, person.Invitation, space.BindingId!.Value, accepted: true, closed: false);
                await AssertInvitationChange(db, space, person.Invitation, person.Account, person.Operation, "accept", false);
                var assignment = Assert.IsType<SpaceAssignment>(await store.ResolveAsync(await Actor(app, person.Client), space.SpaceId));
                Assert.Equal((space.BindingId!.Value, person.Invitation), (assignment.BindingId, assignment.AssignmentId));
                Assert.Equal(person.Account, assignment.Member.User.Value);
            }
        }
        finally
        {
            foreach (var person in people) person.Client.Dispose();
        }

        // Nobody can see a conflict here. An unconfirmed answer is sent again with the same ID.
        async Task<int> JoinAsync((HttpClient Client, Guid Account, Guid Invitation, Guid Operation) person)
        {
            for (var sent = 1; ; sent++)
            {
                var status = await Send(person.Client, Invite(person.Invitation) + "/accept",
                    new { accountId = person.Account, operationId = person.Operation });
                if (status == NoContent || sent == colleagues) { Assert.Equal(NoContent, status); return sent; }
                Assert.Equal(ServiceUnavailable, status);
            }
        }
    });

    private static async Task<(SharingOverview Recipient, Guid Invitation)> InviteGuest(HttpClient owner,
        SharingOverview manager, SharingSpace space, HttpClient guest)
    {
        var recipient = await Overview(guest);
        Assert.Equal(NoContent, await Send(owner, Spaces(space.SpaceId) + "/invite",
            Target(manager.AccountId, space, recipient.AccountId)));
        return (recipient, Assert.Single((await Overview(guest)).Received).Id);
    }

    private static Task<long> MemberCount(KoratDbContext db, SharingSpace space) =>
        db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM "OrganizationMembers" WHERE "OrganizationId" = {space.OrganizationId}
            """).SingleAsync();

    // Only the silo uses this. The directory lock follows the transaction's first read,
    // so a commit from another connection at that point always fails its serialization.
    private sealed class DirectoryContention(string connection) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string state = PostgresErrorCodes.SerializationFailure;
        private int interrupt, waiting, attempts, interrupted;
        public int Attempts => Volatile.Read(ref attempts);
        public int Interrupted => Volatile.Read(ref interrupted);

        public void InterruptNext(int count, string failure = PostgresErrorCodes.SerializationFailure)
        {
            (state, attempts, interrupted) = (failure, 0, 0);
            Assert.Equal(0, Interlocked.Exchange(ref interrupt, count));
        }

        public void GatherNext(int count)
        {
            attempts = 0;
            Assert.Equal(0, Interlocked.Exchange(ref waiting, count));
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // The Space lock comes first. Nobody holds a shared row while the others arrive.
            if (command.CommandText.Contains("FROM \"Spaces\"", StringComparison.Ordinal) && Volatile.Read(ref waiting) > 0)
            {
                if (Interlocked.Decrement(ref waiting) == 0) gathered.SetResult();
                await gathered.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            if (!command.CommandText.Contains("FROM \"Organizations\"", StringComparison.Ordinal)) return result;
            Interlocked.Increment(ref attempts);
            if (Volatile.Read(ref interrupt) == 0) return result;
            Interlocked.Decrement(ref interrupt);
            Interlocked.Increment(ref interrupted);
            if (state != PostgresErrorCodes.SerializationFailure)
                throw new PostgresException("Synthetic directory failure.", "ERROR", "ERROR", state);
            await using var other = new NpgsqlConnection(connection);
            await other.OpenAsync(cancellationToken);
            await using var change = new NpgsqlCommand("""UPDATE "Organizations" SET "DisplayName" = "DisplayName" """, other);
            Assert.Equal(1, await change.ExecuteNonQueryAsync(cancellationToken));
            return result;
        }
    }
}
