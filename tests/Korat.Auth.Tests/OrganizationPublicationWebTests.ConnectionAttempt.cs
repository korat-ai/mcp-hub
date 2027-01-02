using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string AttemptProperty = "connectionAttemptRecorded";

    [Fact]
    public Task ConnectionAttemptRecordsOnlyTheExactConfirmedRequestForBothInboxReaders() =>
        WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            var fixture = await PreparePilotWebAsync(start, CancellationToken.None);
            void Configure(IConfiguration settings) => SetPilot(settings, fixture.Space.OrganizationId!.Value,
                fixture.Space.SpaceId, fixture.Server, fixture.Revision);
            await using var writer = await start(pilot: Configure);
            await using var reader = await start(pilot: Configure);
            using var owner = await SignInAsync(writer, "owner");
            using var employee = await SignInAsync(writer, "employee");
            using var peer = await SignInAsync(writer, "peer");
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var peerOnReader = peer with { Client = ConsentBrowser(reader, peer) };
            using var browser = ConsentBrowser(writer, employee);
            using var peerBrowser = ConsentBrowser(writer, peer);
            using var tokens = CreateRenewalClient(reader);
            var publication = fixture.Publication;
            var peerPublication = fixture.PeerPublication;

            async Task<JsonElement> CheckAsync(Account member, Guid id, string status, string? confirmation, bool recorded,
                Account? ownerView = null)
            {
                var sent = await ReadConnectionAttemptRowAsync(member, "sent", id);
                var received = await ReadConnectionAttemptRowAsync(ownerView ?? ownerOnReader, "received", id);
                foreach (var row in new[] { sent, received })
                {
                    Assert.Equal(status, row.GetProperty("status").GetString());
                    Assert.Equal(confirmation, row.GetProperty("confirmation").GetString());
                    if (recorded)
                    {
                        Assert.True(row.TryGetProperty(AttemptProperty, out var value), "Missing recorded attempt evidence.");
                        Assert.Equal(JsonValueKind.True, value.ValueKind);
                    }
                    else
                    {
                        Assert.False(row.TryGetProperty(AttemptProperty, out _));
                    }
                }
                Assert.False(sent.TryGetProperty("canRevokeApproval", out _));
                if (status == "approved")
                    Assert.Equal(JsonValueKind.True, received.GetProperty("canRevokeApproval").ValueKind);
                else
                    Assert.False(received.TryGetProperty("canRevokeApproval", out _));
                Assert.Equal(OtherRequestProperties(sent), OtherRequestProperties(received));
                return sent;
            }

            var initial = BeginRenewalAuthorization(AdmissionResource, offline: true);
            await SubmitServiceRequestAsync(browser, url: initial.Url);
            var pending = Assert.Single((await ReadRequestsAsync(owner)).Received);
            await CheckAsync(employeeOnReader, pending.Id, "pending", null, false);
            Assert.Equal(NoContent, await ActOnRequestAsync(owner, pending, "deny"));
            await CheckAsync(employeeOnReader, pending.Id, "denied", null, false);

            clock.Now += TimeSpan.FromSeconds(1);
            var approval = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            await CheckAsync(employeeOnReader, approval.Id, "approved", "returnToApp", false);
            var code = await ConfirmRenewalAsync(browser, approval);
            await CheckAsync(employeeOnReader, approval.Id, "approved", "confirmed", false);

            var otherApproval = await RequestRenewalApprovalAsync(peerBrowser, owner, peer, peerPublication, offline: true);
            var otherCode = await ConfirmRenewalAsync(peerBrowser, otherApproval);
            await CheckAsync(peerOnReader, otherApproval.Id, "approved", "confirmed", false);

            var redeemed = await ExchangeRenewalCodeAsync(tokens, code);
            AssertRenewalSuccess(redeemed, offline: true);
            var identity = await ValidateRenewalAccessAsync(reader, redeemed.Access!, employee.Id, approval.Resource, offline: true);
            var evidence = MemberAccessEvidence.Parse(identity, new Uri(ConsentOrigin), approval.Resource);
            Assert.NotNull(evidence);
            var policy = Assert.IsType<MemberServicePolicy>(reader.Services.GetRequiredService<IMemberServicePolicy>());
            var principal = await policy.AuthorizeAsync(evidence, default);
            Assert.NotNull(principal);
            var pin = Assert.IsType<MemberServicePin>(principal.Member);
            var consumer = principal.ConsumerIdentity;
            var before = await CheckAsync(employeeOnReader, approval.Id, "approved", "confirmed", false);

            await using var db = Database(writer);
            Assert.False(await db.Set<MemberHandleIntent>().AnyAsync());
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == approval.Id);
            Assert.Equal((pin.ActivationId, pin.GrantId, employee.Id), (activation.Id, activation.GrantId, activation.AccountId));
            // Disposable historical rows with just one mismatching field apiece.
            // A current grant or a matching activation ID alone must not make them evidence.
            var wrongStamp = (pin.Stamp[0] == 'A' ? "B" : "A") + pin.Stamp[1..];
            MemberHandleIntent Historical(Guid version, string identity, string stamp, DateTimeOffset time) => new()
            {
                Handle = MintIntentHandle(), ActivationId = activation.Id, GrantId = activation.GrantId,
                ActivationVersion = version, ConsumerId = identity, Stamp = stamp, CreatedAt = time
            };
            db.AddRange(
                Historical(activation.Version, consumer.Value, wrongStamp, clock.Now),
                Historical(Guid.NewGuid(), consumer.Value, pin.Stamp, clock.Now),
                Historical(activation.Version, "unrelated-consumer", pin.Stamp, clock.Now),
                Historical(activation.Version, consumer.Value, pin.Stamp, activation.IssuedAt.AddSeconds(-1)),
                Historical(activation.Version, consumer.Value, pin.Stamp, clock.Now.AddSeconds(1)));
            await db.SaveChangesAsync();
            Assert.Equal(5, await db.Set<MemberHandleIntent>().CountAsync());
            await CheckAsync(employeeOnReader, approval.Id, "approved", "confirmed", false);

            // The actual reservation commits through the existing policy. Nothing
            // has registered a receiver, opened a backend or delivered an app response.
            var handle = MintIntentHandle();
            Assert.True(await policy.ReserveHandleAsync(pin, consumer, handle, default));
            var intent = await db.Set<MemberHandleIntent>().AsNoTracking().SingleAsync(h => h.Handle == handle);
            Assert.Equal((activation.Id, activation.GrantId, activation.Version, consumer.Value, pin.Stamp),
                (intent.ActivationId, intent.GrantId, intent.ActivationVersion, intent.ConsumerId, intent.Stamp));
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync());
            Assert.False(await db.Sessions.AnyAsync());
            var after = await CheckAsync(employeeOnReader, approval.Id, "approved", "confirmed", true);
            // The only additional wire evidence is a Boolean. Existing request fields
            // (including withdrawal confirmation) must have exactly their original values.
            Assert.Equal(OtherRequestProperties(before), OtherRequestProperties(after));
            await CheckAsync(employeeOnReader, pending.Id, "denied", null, false);
            await CheckAsync(peerOnReader, otherApproval.Id, "approved", "confirmed", false);
            var peerInbox = await ReadRequestsAsync(peerOnReader);
            Assert.Empty(peerInbox.Received);
            Assert.DoesNotContain(peerInbox.Sent, r => r.Id == approval.Id);

            var peerTokens = await ExchangeRenewalCodeAsync(tokens, otherCode);
            AssertRenewalSuccess(peerTokens, offline: true);
            var peerIdentity = await ValidateRenewalAccessAsync(reader, peerTokens.Access!, peer.Id,
                otherApproval.Resource, offline: true);
            var peerEvidence = MemberAccessEvidence.Parse(peerIdentity, new Uri(ConsentOrigin), otherApproval.Resource);
            Assert.NotNull(peerEvidence);
            var peerPrincipal = await policy.AuthorizeAsync(peerEvidence, default);
            Assert.NotNull(peerPrincipal);
            var peerPin = Assert.IsType<MemberServicePin>(peerPrincipal.Member);
            Assert.NotEqual(pin.ActivationId, peerPin.ActivationId);
            Assert.NotEqual(consumer, peerPrincipal.ConsumerIdentity);
            var peerHandle = MintIntentHandle();
            Assert.True(await policy.ReserveHandleAsync(peerPin, peerPrincipal.ConsumerIdentity, peerHandle, default));
            await CheckAsync(employeeOnReader, approval.Id, "approved", "confirmed", true);
            await CheckAsync(peerOnReader, otherApproval.Id, "approved", "confirmed", true);

            Assert.Equal(NoContent, await ActOnRequestAsync(employee, approval, "withdraw"));
            var withdrawn = await CheckAsync(employeeOnReader, approval.Id, "withdrawn", null, false);
            Assert.Equal("pending", withdrawn.GetProperty("withdrawalCheck").GetString());
            var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == activation.Id);
            Assert.NotNull(retired.RevokedAt);
            Assert.NotEqual(intent.ActivationVersion, retired.Version);
            Assert.True(await db.Set<MemberHandleIntent>().AnyAsync(h => h.Handle == handle));

            clock.Now += TimeSpan.FromSeconds(1);
            var replacement = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            Assert.NotEqual(approval.Id, replacement.Id);
            await ConfirmRenewalAsync(browser, replacement);
            var fresh = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.RequestId == replacement.Id);
            Assert.NotEqual(activation.Id, fresh.Id);
            Assert.False(await db.Set<MemberHandleIntent>().AnyAsync(h => h.ActivationId == fresh.Id));
            await CheckAsync(employeeOnReader, replacement.Id, "approved", "confirmed", false);
            await CheckAsync(employeeOnReader, approval.Id, "withdrawn", null, false);
            await CheckAsync(peerOnReader, otherApproval.Id, "approved", "confirmed", true);

            // Expire the independent approval before a worker can change its stored status.
            // An old opening remains present and the grant is still active in storage.
            await DateIssuedAccessAsync(db);
            clock.Now = otherApproval.ExpiresAt;
            using var currentOwner = await SignInAsync(reader, "owner");
            using var currentPeer = await SignInAsync(reader, "peer");
            Assert.True(await db.Set<MemberHandleIntent>().AnyAsync(h => h.Handle == peerHandle));
            var expiredActivation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == peerPin.ActivationId);
            Assert.Null(expiredActivation.RevokedAt);
            await CheckAsync(currentPeer, otherApproval.Id, "expired", null, false, currentOwner);
            AssertNoClusterCalls(writer);
            AssertNoClusterCalls(reader);
        });

    private static async Task<JsonElement> ReadConnectionAttemptRowAsync(Account account, string box, Guid requestId)
    {
        using var response = await account.Client.GetAsync(Requests);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SourceUrl, text, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(text);
        Assert.Equal(account.Id, document.RootElement.GetProperty("accountId").GetGuid());
        var row = Assert.Single(document.RootElement.GetProperty(box).EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == requestId);
        return row.Clone();
    }

    private static KeyValuePair<string, string>[] OtherRequestProperties(JsonElement row) =>
        row.EnumerateObject().Where(p => p.Name is not (AttemptProperty or "canRevokeApproval")).OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Name, p.Value.GetRawText())).ToArray();
}
