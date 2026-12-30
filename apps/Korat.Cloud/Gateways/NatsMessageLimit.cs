using Korat.Domain.Entities;
using NATS.Client.Core;

namespace Korat.Cloud.Gateways;

/// <summary>
/// A NATS server refuses a message over its <c>max_payload</c>, 1 MB by default. The relay needs
/// more, because a relayed message may have <see cref="PayloadLimitPolicy.DefaultPerMessageBytes"/>.
/// </summary>
public static class NatsMessageLimit
{
    /// <summary>The largest relayed payload and 64 KB for the fields around it.</summary>
    public const int NeededBytes = (int)PayloadLimitPolicy.DefaultPerMessageBytes + 64 * 1024;

    public static bool IsEnough(int serverBytes) => serverBytes >= NeededBytes;

    /// <summary>Warns each time the hub connects or reconnects to a server with a smaller limit.</summary>
    public static NatsConnection Watch(NatsConnection nats, ILogger logger)
    {
        nats.ConnectionOpened += (_, _) =>
        {
            if (nats.ServerInfo is { MaxPayload: var serverBytes } && !IsEnough(serverBytes))
                logger.LogWarning("The NATS server accepts messages up to {ServerBytes} bytes, but the relay needs " +
                    "{NeededBytes}. Larger messages between two hubs get lost. Raise max_payload of the NATS server.",
                    serverBytes, NeededBytes);
            return ValueTask.CompletedTask;
        };
        return nats;
    }
}
