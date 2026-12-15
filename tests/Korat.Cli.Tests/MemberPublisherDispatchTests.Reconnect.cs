using Korat.Cli.Commands;
using Korat.Cli.Gateway;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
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
