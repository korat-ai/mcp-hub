using Korat.Cli.Commands;
using Korat.Cli.Gateway;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    [Fact]
    public async Task A_renewal_decision_across_reconnect_does_not_authorize_the_new_stream()
    {
        var offer = Offer();
        MemberLeaseCheck oldRenewal;
        await using (var previous = new Fixture())
        {
            await previous.AllowAsync(offer);
            var oldProcess = Assert.Single(previous.Processes);
            previous.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
            previous.Clock.FireDueTimers();
            oldRenewal = await previous.NextLeaseCheckAsync();
            previous.Disconnect();
            await oldProcess.Disposed.WaitAsync(TestDeadline);
        }

        await using var current = new Fixture();
        await current.AllowAsync(offer.Clone());
        var currentProcess = Assert.Single(current.Processes);
        current.Clock.Elapse(MemberDispatchProtocol.RenewAfter);
        current.Clock.FireDueTimers();
        var currentRenewal = await current.NextLeaseCheckAsync();
        Assert.Equal(oldRenewal.LeaseId, currentRenewal.LeaseId);
        Assert.Equal(oldRenewal.SequenceNumber, currentRenewal.SequenceNumber);
        Assert.NotEqual(oldRenewal.Challenge, currentRenewal.Challenge);
        await current.DispatchAsync(serviceMode: true, new() { MemberLeaseDecision = LeaseDecision(oldRenewal) });
        await currentProcess.Disposed.WaitAsync(TestDeadline);
        await current.DispatchAsync(serviceMode: true, new() { MemberLeaseDecision = LeaseDecision(currentRenewal) });
        await current.OfferAsync(Following(offer)).WaitAsync(TestDeadline);
        current.AssertEffects(launches: 1, writes: 1);
        current.AssertNoReplies();
    }

    [Fact]
    public void Service_reconnect_refreshes_opt_in_without_replacing_the_owner_identity()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            var store = new LocalIdentityStore(path);
            var owner = new LocalMcpServer { DisplayName = "owner", LaunchCommand = Command };
            var config = new LocalIdentity { NodeId = NewId(), SpaceId = NewId(), McpServers = [owner] };
            store.Save(config);
            var startup = store.LoadAuthoritative();

            bool Advertised()
            {
                ServiceCommand.RefreshPublisherProfiles(store, startup);
                return NodeGatewayConnection.SupportsMemberDispatch(startup, "publisher");
            }

            Assert.False(Advertised());
            config.McpServers.Add(Local());
            store.Save(config);
            Assert.True(Advertised());

            config.McpServers = [owner];
            store.Save(config);
            Assert.False(Advertised());
            Assert.Equal(owner.DisplayName, Assert.Single(startup.McpServers).DisplayName);

            config.McpServers.Add(Local());
            store.Save(config);
            Assert.True(Advertised());
            File.WriteAllText(path, "");
            Assert.False(Advertised());
            Assert.Equal("", File.ReadAllText(path));

            // Editing the file cannot redirect a reconnect or lend it another node's proof.
            var originalNode = startup.NodeId;
            var originalEndpoint = startup.CloudGrpcUrl;
            config.NodeId = NewId();
            config.CloudGrpcUrl = "https://different.invalid";
            store.Save(config);
            Assert.False(Advertised());
            Assert.Equal(originalNode, startup.NodeId);
            Assert.Equal(originalEndpoint, startup.CloudGrpcUrl);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
