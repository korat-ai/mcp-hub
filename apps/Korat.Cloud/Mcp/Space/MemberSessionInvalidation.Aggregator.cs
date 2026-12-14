namespace Korat.Cloud.Mcp.Space;

public sealed partial class SpaceMcpAggregatorGrain
{
    public async Task<bool> TerminateMemberAsync(MemberServicePin expected)
    {
        // No await between comparison and TerminateAsync's synchronous tombstone.
        // A changed binding never follows the earlier lookup's teardown request.
        if (expected is null || _tornDown || _binding?.Member != expected ||
            _binding.SpaceId != expected.SpaceId ||
            _binding.ConsumerId != SpaceMcpConsumerIdentity.DeriveOAuth(expected.ClientId,
                new(expected.AccountId), new(expected.SpaceId)).Value)
            return false;
        await TerminateAsync();
        return true; // matched and attempted, NOT an acknowledgement of backend closure
    }
}
