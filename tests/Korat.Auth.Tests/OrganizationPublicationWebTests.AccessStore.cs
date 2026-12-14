using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task AccessStoreSeparatesTwoLiveServicesAndWithdrawsOnlyOne() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                item => item.Listing.Id != consent.PublicationId);
            var one = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            var two = await ApproveForActivationAsync(db, service, owner, member, FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id, Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            }, clock);
            await CommitActivationAsync(first, member, one);
            await CommitActivationAsync(first, member, two);
            var (keyA, activationA, requestA) = await ReadLiveBindingKeyAsync(db, one);
            var (keyB, activationB, requestB) = await ReadLiveBindingKeyAsync(db, two);
            var a = await AddAccessMetadataAsync(db, keyA, clock);
            var b = await AddAccessMetadataAsync(db, keyB, clock);
            var before = await CaptureAccessStoreAsync(db);
            var resultA = Assert.IsType<LiveMemberBinding>(await ResolveAccessAsync(second, a));
            var resultB = Assert.IsType<LiveMemberBinding>(await ResolveAccessAsync(second, b));
            Assert.Equal(resultA.Approval.Client, resultB.Approval.Client);
            Assert.NotEqual(resultA.Key.ServerId, resultB.Key.ServerId);
            Assert.Equal((keyA, activationA.GrantId, requestA.PublicationId, requestA.AssignmentId),
                (resultA.Key, resultA.Approval.Grant.Value, resultA.PublicationId, resultA.Path.Id));
            Assert.Equal((keyB, activationB.GrantId, requestB.PublicationId, requestB.AssignmentId),
                (resultB.Key, resultB.Approval.Grant.Value, resultB.PublicationId, resultB.Path.Id));

            // Try all six mixed triples while both services are live.
            foreach (var (entry, otherEntry) in new[] { (a, b), (b, a) })
            {
                Assert.Null(await ResolveAccessAsync(second, entry with { TokenId = otherEntry.TokenId }));
                Assert.Null(await ResolveAccessAsync(second, entry with
                {
                    Key = entry.Key with { ActivationId = otherEntry.Key.ActivationId }
                }));
                Assert.Null(await ResolveAccessAsync(second, entry with
                {
                    Key = entry.Key with { AuthorizationId = otherEntry.Key.AuthorizationId }
                }));
            }
            Assert.Equal(before, await CaptureAccessStoreAsync(db));

            await service.DecideRequestAsync(member, one.RequestId, one.ApprovedVersion, "withdraw", default);
            var withdrawn = await CaptureAccessStoreAsync(db);
            Assert.Null(await ResolveAccessAsync(second, a));
            Assert.Equal(resultB, await ResolveAccessAsync(second, b));
            Assert.Equal(withdrawn, await CaptureAccessStoreAsync(db));
        }, secondService: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AccessStoreRequiresTheApprovedResourceClientSpaceAndScope(bool offline) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            consent = consent with { Request = consent.Request! with { OfflineAccess = offline } };
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            var expected = Assert.IsType<LiveMemberBinding>(await ResolveLiveBindingForTestAsync(second, key));
            Assert.Equal(expected, await ResolveAccessAsync(second, access));
            Assert.Equal(offline ? expected : null, await ResolveAccessAsync(second, access with { Offline = true }));
            Assert.Null(await ResolveAccessAsync(second, access, "https://different.example.test"));
            foreach (var changed in new[]
            {
                key with { AccountId = owner.Identity.User.Value },
                key with { ClientId = key.ApplicationId },
                key with { ClientId = "bad\uD800" },
                key with { SpaceId = Guid.NewGuid().ToString("N") }
            })
                Assert.Null(await ResolveAccessAsync(second, access with { Key = changed }));

            Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreApplication>()
                .Where(app => app.Id == key.ApplicationId)
                .ExecuteUpdateAsync(update => update.SetProperty(app => app.ConcurrencyToken, "replacement")));
            Assert.Null(await ResolveAccessAsync(second, access));
        });

    [Fact]
    public Task AccessStoreRejectsMissingOrMalformedReferenceDigestsUnderPostgres() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            var row = db.Set<OpenIddictEntityFrameworkCoreToken>().Where(t => t.Id == access.TokenId);
            Assert.NotNull(await ResolveAccessAsync(second, access));
            foreach (var malformed in new[]
            {
                "\f", "\u00a0", "\u2028", new string(' ', 44), new string('A', 42) + "B=",
                new string('A', 42) + "\u2028=", new string('A', 43), new string('A', 43) + "=\n",
                Convert.ToBase64String(new byte[31]), Convert.ToBase64String(new byte[33])
            })
            {
                Assert.Equal(1, await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.ReferenceId, malformed)));
                Assert.Null(await ResolveAccessAsync(second, access));
            }
            // Both punctuation characters in the standard alphabet are legal.
            var bytes = Enumerable.Repeat((byte)255, 32).ToArray();
            bytes[0] = 251;
            var valid = Convert.ToBase64String(bytes);
            Assert.Contains('+', valid);
            Assert.Contains('/', valid);
            Assert.Equal(1, await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.ReferenceId, valid)));
            Assert.NotNull(await ResolveAccessAsync(second, access));
        });

    [Theory]
    [InlineData("missing")]
    [InlineData("revoked")]
    [InlineData("redeemed")]
    [InlineData("wrong type")]
    [InlineData("unknown type")]
    [InlineData("wrong subject")]
    [InlineData("unbound authorization")]
    [InlineData("another application")]
    [InlineData("missing reference")]
    [InlineData("blank reference")]
    [InlineData("missing creation")]
    [InlineData("missing expiration")]
    [InlineData("creation moved")]
    [InlineData("expiration moved")]
    [InlineData("before activation")]
    [InlineData("future creation")]
    [InlineData("out of range expiration")]
    public Task AccessStoreRequiresExactCurrentReferenceEntry(string change) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            Assert.NotNull(await ResolveAccessAsync(second, access));
            var row = db.Set<OpenIddictEntityFrameworkCoreToken>().Where(t => t.Id == access.TokenId);
            var other = Guid.NewGuid().ToString();
            if (change == "another application")
            {
                db.Add(new OpenIddictEntityFrameworkCoreApplication { Id = other, ClientId = other, ClientType = "public" });
                await db.SaveChangesAsync();
            }
            if (change is "before activation" or "future creation")
                access = access with { Issued = access.Issued.AddSeconds(change == "before activation" ? -1 : 1) };
            var affected = change switch
            {
                "missing" => await row.ExecuteDeleteAsync(),
                "revoked" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, Statuses.Revoked)),
                "redeemed" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.RedemptionDate, clock.Now.UtcDateTime)),
                "wrong type" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Type, TokenTypeIdentifiers.RefreshToken)),
                "unknown type" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Type, "unknown")),
                "wrong subject" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Subject, key.AccountId.ToString("D"))),
                "unbound authorization" => await row.ExecuteUpdateAsync(s =>
                    s.SetProperty(t => EF.Property<string?>(t, "AuthorizationId"), (string?)null)),
                "another application" => await row.ExecuteUpdateAsync(s =>
                    s.SetProperty(t => EF.Property<string>(t, "ApplicationId"), other)),
                "missing reference" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.ReferenceId, (string?)null)),
                "blank reference" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.ReferenceId, "  ")),
                "missing creation" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.CreationDate, (DateTime?)null)),
                "missing expiration" => await row.ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpirationDate, (DateTime?)null)),
                "creation moved" => await row.ExecuteUpdateAsync(s =>
                    s.SetProperty(t => t.CreationDate, access.Issued.UtcDateTime.AddMicroseconds(1))),
                "out of range expiration" => await db.Database.ExecuteSqlAsync($"""
                    UPDATE "OpenIddictTokens" SET "ExpirationDate" = TIMESTAMPTZ '10001-01-01 00:00:00+00'
                    WHERE "Id" = {access.TokenId}
                    """),
                "expiration moved" => await row.ExecuteUpdateAsync(s =>
                    s.SetProperty(t => t.ExpirationDate, access.Expires.UtcDateTime.AddMicroseconds(1))),
                "before activation" or "future creation" => await row.ExecuteUpdateAsync(s =>
                    s.SetProperty(t => t.CreationDate, access.Issued.UtcDateTime)),
                _ => throw new ArgumentOutOfRangeException(nameof(change))
            };
            Assert.Equal(1, affected);
            var before = await CaptureAccessStoreAsync(db);
            Assert.Null(await ResolveAccessAsync(second, access));
            Assert.Equal(before, await CaptureAccessStoreAsync(db));
        });

    [Fact]
    public Task AccessStoreChecksTheTokenDeadlineEvenAfterTheReadOnlyCommit() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            clock.Now = access.Expires.AddSeconds(-6);
            var observer = new AdvanceLiveBindingClockOnCommit(clock);
            await using var host = await StartAsync(db.Database.GetConnectionString()!, clock, observer);
            Assert.NotNull(await ResolveAccessAsync(host.Services, access));
            observer.Armed = true;
            Assert.Null(await ResolveAccessAsync(host.Services, access));
            Assert.Equal(access.Expires, clock.Now);
            Assert.Null(await ResolveAccessAsync(second, access));
            Assert.NotNull(await ResolveLiveBindingForTestAsync(second, key));
        });

    [Fact]
    public Task AccessStoreCancelsWhileWaitingForTheTokenEntry() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var reader = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            await using var blocker = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "OpenIddictTokens" IN ACCESS EXCLUSIVE MODE""", timeout.Token);
            var resolve = ResolveAccessAsync(second, access, ct: reader.Token);
            await WaitForActivationLockAsync(db, 1, timeout.Token, resolve);
            reader.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await resolve);
        });

    [Fact]
    public Task AccessStoreReadsOnlyMetadataInOneSnapshot() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, _) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var (key, _, _) = await ReadLiveBindingKeyAsync(db, command);
            var access = await AddAccessMetadataAsync(db, key, clock);
            var observer = new AccessReadObserver();
            await using var host = await StartAsync(db.Database.GetConnectionString()!, clock, observer);
            observer.Armed = true;
            Assert.NotNull(await ResolveAccessAsync(host.Services, access));
            Assert.True(observer.Reads > 1);
            Assert.Single(observer.Transactions);
        });

    private sealed class AccessReadObserver : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public int Reads { get; private set; }
        public HashSet<DbTransaction> Transactions { get; } = [];

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Reads++;
                Assert.NotNull(command.Transaction);
                Assert.Equal(IsolationLevel.RepeatableRead, command.Transaction.IsolationLevel);
                Transactions.Add(command.Transaction);
                for (var i = 0; i < result.FieldCount; i++)
                    Assert.DoesNotContain(result.GetName(i), new[] { "Payload", "ReferenceId", "ClientSecret" });
            }
            return new(result);
        }
    }

    private sealed record AccessMetadata(MemberBindingKey Key, string TokenId, DateTimeOffset Issued,
        DateTimeOffset Expires, bool Offline = false)
    {
        public override string ToString() => nameof(AccessMetadata);
    }

    private static async Task<AccessMetadata> AddAccessMetadataAsync(KoratDbContext db, MemberBindingKey key,
        ReviewClock clock)
    {
        var issued = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var entry = new AccessMetadata(key, Guid.NewGuid().ToString(), issued, issued.AddMinutes(5));
        var row = new OpenIddictEntityFrameworkCoreToken
        {
            Id = entry.TokenId, Subject = key.AccountId.ToString("N"), Status = Statuses.Valid,
            Type = TokenTypeIdentifiers.AccessToken, CreationDate = issued.UtcDateTime,
            ExpirationDate = entry.Expires.UtcDateTime, ReferenceId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        };
        db.Add(row).Property<string>("AuthorizationId").CurrentValue = key.AuthorizationId;
        db.Entry(row).Property<string>("ApplicationId").CurrentValue = key.ApplicationId;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return entry;
    }

    private static async Task<LiveMemberBinding?> ResolveAccessAsync(IServiceProvider provider, AccessMetadata entry,
        string origin = ConsentOrigin, CancellationToken ct = default)
    {
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        var resource = origin + "/mcp";
        var principal = AccessPrincipal(entry.Key, entry.TokenId, resource, entry.Offline, entry.Issued, entry.Expires);
        return await service.ResolveMemberAccessAsync(principal, new Uri(origin), resource, ct);
    }

    private static async Task<string[]> CaptureAccessStoreAsync(KoratDbContext db) =>
        [.. await CaptureLiveBindingStoreAsync(db), .. await db.Database.SqlQueryRaw<string>("""
            SELECT "Id" || ':' || xmin::text AS "Value" FROM "OpenIddictTokens"
            """).OrderBy(value => value).ToArrayAsync()];
}
