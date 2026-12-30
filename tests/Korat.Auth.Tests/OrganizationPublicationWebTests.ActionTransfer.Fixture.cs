using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static Task WithActionTransferAsync(
        Func<InstalledConnection, QueuedReads, ActionTransferNetwork, Task> run,
        IInterceptor? sourceInterceptor = null, IInterceptor? receiverInterceptor = null,
        string replyTarget = "typed", TimeProvider? notificationClock = null) =>
        Broker.WithBrokerAsync(url => WithEmployeeListStatusAsync(
            seed => WithActionTransferConnectionAsync(url, seed, run, replyTarget, notificationClock: notificationClock),
            pause: sourceInterceptor, writerInterceptor: receiverInterceptor,
            reviewSeconds: 3600, restrictedEnrollment: true));

    private static async Task WithActionTransferConnectionAsync(string url, EmployeeListCard seed,
        Func<InstalledConnection, QueuedReads, ActionTransferNetwork, Task> run, string replyTarget = "typed",
        string? registeredHandle = null, TimeProvider? notificationClock = null)
    {
        Assert.NotSame(seed.ReaderServices, seed.WriterServices);
        var sourceDb = seed.ReaderServices.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        var receiverDb = seed.WriterServices.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        Assert.NotSame(sourceDb, receiverDb);
        var opts = NatsUrl.ToOpts(url, "restricted-source") with
        {
            RetryOnInitialConnect = false,
            MaxReconnectRetry = 0
        };
        await using var publisher = new NatsConnection(opts);
        await using var receiver = new NatsConnection(opts with { Name = "restricted-recipient" });
        await using var tap = new NatsConnection(opts with { Name = "restricted-observer" });
        var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
        await using var recipient = new SessionRoutingTable(
            new NatsRelayBackplane(receiver, NullLogger<NatsRelayBackplane>.Instance), null!, inspector,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(receiverDb),
            seed.WriterServices.GetRequiredService<IServiceScopeFactory>());
        await using var network = new ActionTransferNetwork(publisher, receiver, tap, recipient, sourceDb);
        await WithInstalledConnectionAsync(seed, async source =>
        {
            await source.AllowAsync();
            await run(source, source.Queue, network);
        }, queuedReads: true, replyTarget: replyTarget, network: network, registeredHandle: registeredHandle,
            notificationClock: notificationClock);
    }

    private sealed class ActionTransferNetwork(NatsConnection publisher, NatsConnection receiver, NatsConnection tap,
        SessionRoutingTable recipient, IDbContextFactory<KoratDbContext> sourceDb) : IAsyncDisposable
    {
        private INatsSub<byte[]>? _wire;
        private Guid _receiverId;

        internal NatsConnection SenderConnection => publisher;
        internal NatsConnection ReceiverConnection => receiver;
        internal NatsRelayBackplane Observer { get; } = new(tap, NullLogger<NatsRelayBackplane>.Instance);
        internal NatsRelayBackplane Publisher { get; } = new(publisher, NullLogger<NatsRelayBackplane>.Instance);
        internal MemberTransferStore SourceStore { get; } = new(sourceDb);
        internal SessionRoutingTable Sender { get; set; } = null!;
        internal SessionRoutingTable Recipient => recipient;

        // Independent sender state and observer subscription on the same connections.
        internal ActionTransferNetwork ForPeer() => new(publisher, receiver, tap, recipient, sourceDb);

        internal async Task ListenAsync(Guid receiverId, CancellationToken ct)
        {
            Assert.Null(_wire);
            _receiverId = receiverId;
            _wire = await tap.SubscribeCoreAsync<byte[]>(NatsSubjects.MemberReply(receiverId), cancellationToken: ct);
            await tap.PingAsync(ct);
            await receiver.PingAsync(ct);
        }

        internal async Task<MemberReplyPacket> ReadPacketAsync(CancellationToken ct)
        {
            var data = (await _wire!.Msgs.ReadAsync(ct)).Data;
            return Assert.IsType<MemberReplyPacket>(MemberReplyPacket.TryDecode(data, _receiverId));
        }

        internal async Task PublishPacketAsync(MemberReplyPacket packet, CancellationToken ct) =>
            await PublishBytesAsync(packet.Encode(), ct);

        internal async Task PublishBytesAsync(byte[] bytes, CancellationToken ct) =>
            await publisher.PublishAsync(NatsSubjects.MemberReply(_receiverId), bytes, cancellationToken: ct);

        internal void AssertNoPacket() => Assert.False(_wire!.Msgs.TryRead(out _));

        public async ValueTask DisposeAsync()
        {
            if (_wire is not null) await _wire.DisposeAsync();
        }
    }

    private static async Task<MemberTransferAttempt> WaitForActionTransferAsync(InstalledConnection source,
        Guid attempt, Func<MemberTransferAttempt, bool> observed)
    {
        var rows = source.Card.Db.Set<MemberTransferAttempt>().AsNoTracking();
        while (true)
        {
            var row = await rows.SingleOrDefaultAsync(r => r.ActionId == attempt, source.Token);
            if (row is not null && observed(row)) return row;
            source.Token.ThrowIfCancellationRequested();
        }
    }

    private static async Task<MemberActionOutput> WaitForTransferStageAsync(InstalledConnection source,
        Guid attempt, string stage, string state)
    {
        var rows = source.Card.Db.Set<MemberActionOutput>().AsNoTracking();
        while (true)
        {
            var row = await rows.SingleOrDefaultAsync(r => r.AttemptId == attempt && r.Stage == stage, source.Token);
            if (row?.State == state) return row;
            source.Token.ThrowIfCancellationRequested();
        }
    }

    private static async Task AssertTransferBindingAsync(InstalledConnection source, MemberReplyPacket packet,
        MemberTransferAttempt transfer, string publicationState, string? receiverState)
    {
        var action = packet.Reply.Dispatch;
        var ct = source.Token;
        var db = source.Card.Db;
        Assert.Equal(packet.TransferId, transfer.AttemptId);
        Assert.Equal(action.AttemptId, transfer.ActionId);
        Assert.Equal(action.ReceiverId, transfer.ReceiverId);
        Assert.Equal(action.Evidence.SessionId, transfer.SessionId);
        Assert.Equal(source.Receiver.TransferTarget!.Handle, transfer.Handle);
        Assert.Equal(packet.SourceReservationId, transfer.SourceReservationId);
        Assert.Equal(packet.PublicationId, transfer.PublicationId);
        Assert.Equal(packet.Reply.Digest(), transfer.ReplyDigest);
        var start = await db.Set<MemberActionStart>().AsNoTracking()
            .SingleAsync(r => r.AttemptId == action.AttemptId, ct);
        Assert.Equal(packet.SourceReservationId, start.ReservationId);
        var rows = await db.Set<MemberActionOutput>().AsNoTracking()
            .Where(r => r.AttemptId == action.AttemptId).ToListAsync(ct);
        Assert.Equal(receiverState is null ? 1 : 2, rows.Count);
        Assert.All(rows, row => Assert.Equal(packet.Reply.Digest(), row.Digest));
        var publication = Assert.Single(rows, row => row.Stage == "publication");
        Assert.Equal(packet.PublicationId, publication.ReservationId);
        Assert.Equal(publicationState, publication.State);
        if (receiverState is not null)
        {
            var receiver = Assert.Single(rows, row => row.Stage == "receiver");
            Assert.NotEqual(publication.ReservationId, receiver.ReservationId);
            Assert.Equal(receiverState, receiver.State);
            Assert.NotNull(transfer.ActionClaimId);
        }
    }
}
