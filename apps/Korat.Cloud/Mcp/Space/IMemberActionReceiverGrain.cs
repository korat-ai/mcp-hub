using Korat.Cloud.Gateways;

namespace Korat.Cloud.Mcp.Space;

// A distinct server-owned grain call, never an ordinary OnDeliveryAsync frame.
public interface IMemberActionReceiverGrain : IGrainWithStringKey
{
    Task<bool> ReceiveActionAsync(MemberActionReceipt receipt);
}
