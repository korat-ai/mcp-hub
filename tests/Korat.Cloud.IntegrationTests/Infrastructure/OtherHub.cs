using Orleans.Runtime;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Adds one hub to the list that the test cluster gives of its hubs. A no-op until it is set. It is the
/// same for all tests, and those that do not set it can only find more sessions because of it.
/// </summary>
public static class OtherHub
{
    /// <summary>The hub, or a failure instead of the list.</summary>
    public static volatile Func<MembershipEntry>? Entry;

    public static MembershipEntry Running(TimeSpan since, SiloStatus status = SiloStatus.Active, TimeSpan silentFor = default) => new()
    {
        SiloAddress = SiloAddress.New(System.Net.IPAddress.Loopback, 1, 1),
        Status = status,
        StartTime = DateTime.UtcNow - since,
        IAmAliveTime = DateTime.UtcNow - silentFor
    };

    public sealed class Filter : IIncomingGrainCallFilter
    {
        public async Task Invoke(IIncomingGrainCallContext context)
        {
            await context.Invoke();
            if (context.Result is MembershipEntry[] hubs && Entry is { } other)
                context.Result = (MembershipEntry[])[.. hubs, other()];
        }
    }
}
