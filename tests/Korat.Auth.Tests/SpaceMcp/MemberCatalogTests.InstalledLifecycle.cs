using Korat.Cloud.Mcp.Space;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed partial class MemberCatalogTests
{
    // Retire one captured object while a completed worker response is in
    // flight. Identifiers alone must not authorize that response.
    internal static void RetireInstalledBinding(SpaceMcpAggregatorGrain grain, SpaceBackendSession backend,
        string changed)
    {
        switch (changed)
        {
            case "receiver":
                var registration = Assert.IsType<MemberReceiverReservation>(DispatchRegistration(grain));
                DispatchRegistration(grain) = registration with { };
                Assert.NotSame(registration, DispatchRegistration(grain));
                Assert.Equal(registration, DispatchRegistration(grain));
                break;
            case "delivery":
                var previous = Delivery(grain)!;
                Assert.True(previous.IsActive);
                Delivery(grain) = new(() => Task.CompletedTask, () => true, Task.CompletedTask,
                    Task.CompletedTask, _ => true, _ => { });
                Assert.True(previous.IsActive);
                Assert.True(Delivery(grain)!.IsActive);
                break;
            case "closed":
                backend.OnClosed("synthetic close during worker response");
                Assert.False(backend.IsAlive);
                break;
            case "missing":
                // Legacy installations can have a worker stamp but no accepted digest.
                var witness = Assert.IsType<MemberToolWitness>(DispatchWitness(grain));
                DispatchWitness(grain) = witness with { SnapshotDigest = null };
                break;
            default: throw new ArgumentOutOfRangeException(nameof(changed));
        }
    }
}
