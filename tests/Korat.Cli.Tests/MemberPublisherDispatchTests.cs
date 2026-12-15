using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Korat.Cli.Commands;
using Korat.Cli.Gateway;
using Korat.Cli.Mcp;
using Korat.Cli.Service;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Relay.V1;

namespace Korat.Cli.Tests;

public sealed partial class MemberPublisherDispatchTests
{
    private const string ServerId = "1284a839cf694f57ba0e2e96945c7bad";
    private const string ProfileId = "a0dc22e9024744e691ed406b570ff19a";
    private const string Command = "/synthetic/runbooks-fixture.exe";
    private const string Arguments = "--mode read-only";
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(3);
    private static readonly ByteString FirstRequest = ByteString.CopyFromUtf8(
        """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
    private static readonly ByteString SecondRequest = ByteString.CopyFromUtf8(
        """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
    private static readonly ByteString SyntheticReply = ByteString.CopyFromUtf8(
        """{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}""");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Diagnostics_are_drained_but_only_the_owner_path_displays_them(bool member)
    {
        using var input = new StreamReader(new MemoryStream("synthetic request\npartial"u8.ToArray()));
        using var output = new StringWriter();
        await McpServerProcess.DrainDiagnosticsAsync(input, output, member);
        Assert.Equal(-1, input.Read());
        Assert.Equal(member ? "" : $"[mcp] synthetic request{output.NewLine}[mcp] partial{output.NewLine}", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_command_dispatchers_wait_for_each_decision_and_relay_the_result(bool serviceMode)
    {
        await using var fixture = new Fixture();
        var first = Offer();
        var second = Following(first);

        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchOffer = first }).WaitAsync(TestDeadline);
        var firstCheck = await fixture.NextCheckAsync(first);
        Assert.Equal(ProfileId, firstCheck.ProfileId);
        Assert.Equal(McpServerDefinition.Digest("Stdio", Command, Arguments, null, null, null),
            firstCheck.DefinitionDigest);
        Assert.True(Guid.TryParseExact(firstCheck.Challenge, "N", out var challenge));
        Assert.NotEqual(Guid.Empty, challenge);
        fixture.AssertEffects(launches: 0, writes: 0);

        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(firstCheck, FirstRequest) });
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
        var process = Assert.Single(fixture.Processes);
        Assert.Equal(Command, process.Spec.LaunchCommand);
        Assert.Equal(Arguments, process.Spec.LaunchArguments);

        process.Emit(SyntheticReply);
        var output = await fixture.NextMemberOutputAsync();
        Assert.Equal(first.OfferId, output.LeaseId);
        var response = output.Frame;
        Assert.Equal(first.SessionId, response.SessionId);
        Assert.Equal("server_to_client", response.Direction);
        Assert.Equal(SyntheticReply, response.Ciphertext);
        fixture.AssertNoReplies();

        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchOffer = second }).WaitAsync(TestDeadline);
        var secondCheck = await fixture.NextCheckAsync(second);
        Assert.NotEqual(firstCheck.Challenge, secondCheck.Challenge);
        fixture.AssertEffects(launches: 1, writes: 1);

        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(secondCheck, SecondRequest) });
        Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
        await fixture.DispatchAsync(serviceMode, new() { CloseSession = new() { SessionId = first.SessionId } });
        await process.Disposed.WaitAsync(TestDeadline);
        Assert.Equal(1, process.DisposeCount);

        await fixture.OfferAsync(second.Clone()).WaitAsync(TestDeadline);
        await fixture.DispatchAsync(serviceMode, new() { MemberDispatchDecision = Allow(secondCheck, SecondRequest) });
        fixture.AssertEffects(launches: 1, writes: 2);
        Assert.Equal(2, fixture.ChecksSent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withdrawal_blocks_first_or_subsequent_write_and_reapproval_requires_a_new_session(bool firstWriteAllowed)
    {
        await using var fixture = new Fixture();
        var denied = Offer();
        if (firstWriteAllowed)
        {
            await fixture.AllowAsync(denied);
            denied = Following(denied);
        }

        var pending = fixture.OfferAsync(denied);
        var check = await fixture.NextCheckAsync(denied);
        fixture.Decide(new() { Offer = check.Offer.Clone(), Challenge = check.Challenge, Allowed = false });
        await pending.WaitAsync(TestDeadline);

        var priorEffects = firstWriteAllowed ? 1 : 0;
        fixture.AssertEffects(launches: priorEffects, writes: priorEffects);

        // A normal, independently routed owner session remains available.
        await fixture.DeliverOrdinaryFrameAsync(NewId(), FirstRequest);
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
        fixture.AssertEffects(launches: priorEffects + 1, writes: priorEffects + 1);
        Assert.Equal(priorEffects + 1, fixture.ChecksSent);

        // A late allow for the original attempt cannot replace its authoritative denial.
        fixture.Decide(Allow(check, FirstRequest));
        await fixture.OfferAsync(Following(denied)).WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: priorEffects + 1, writes: priorEffects + 1);

        await fixture.AllowAsync(Offer());
        fixture.AssertEffects(launches: priorEffects + 2, writes: priorEffects + 2);
        Assert.Equal(priorEffects + 2, fixture.ChecksSent);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_repeated_offer_or_sequence_is_terminal(bool sameOfferId, bool alreadyWritten)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);

        if (alreadyWritten)
        {
            fixture.Decide(Allow(check, FirstRequest));
            await pending.WaitAsync(TestDeadline);
            Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
        }
        var repeated = offer.Clone();
        if (!sameOfferId)
            repeated.OfferId = NewId();
        await fixture.OfferAsync(repeated).WaitAsync(TestDeadline);
        fixture.Decide(Allow(check, FirstRequest));
        await pending.WaitAsync(TestDeadline);

        await fixture.OfferAsync(Following(offer)).WaitAsync(TestDeadline);
        Assert.Equal(1, fixture.ChecksSent);
        var expected = alreadyWritten ? 1 : 0;
        fixture.AssertEffects(launches: expected, writes: expected);
    }

    [Theory]
    [InlineData("offer")]
    [InlineData("session")]
    [InlineData("service")]
    [InlineData("sequence")]
    [InlineData("challenge")]
    public async Task An_altered_decision_never_writes(string changedField)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);
        var decision = Allow(check, SecondRequest);
        switch (changedField)
        {
            case "offer": decision.Offer.OfferId = NewId(); break;
            case "session": decision.Offer.SessionId = NewId(); break;
            case "service": decision.Offer.McpServerId = NewId(); break;
            case "sequence": decision.Offer.SequenceNumber++; break;
            case "challenge": decision.Challenge = NewId(); break;
        }

        fixture.Decide(decision);
        fixture.Decide(Allow(check, FirstRequest));
        await pending.WaitAsync(TestDeadline);

        fixture.AssertEffects(launches: 0, writes: 0);
        Assert.Equal(1, fixture.ChecksSent);
    }

    [Theory]
    [InlineData("timeout callback")]
    [InlineData("monotonic elapsed")]
    [InlineData("wall elapsed")]
    public async Task Decisions_cannot_authorize_after_the_challenge_deadline(string expiry)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);
        var timer = await fixture.Clock.NextTimerAsync();
        fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime + TimeSpan.FromTicks(1),
            monotonic: expiry != "wall elapsed", wall: expiry != "monotonic elapsed");
        if (expiry == "timeout callback")
        {
            timer.Fire();
            await pending.WaitAsync(TestDeadline);
        }

        // When the timer callback has not fired, the current clock must still reject the late reply.
        fixture.Decide(Allow(check, FirstRequest));
        await pending.WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: 0, writes: 0);
    }

    [Fact]
    public async Task A_second_offer_waits_for_the_previous_approved_write_to_finish()
    {
        await using var fixture = new Fixture();
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prematureChecks = 0;
        fixture.AfterLaunch = process => process.WriteCompletion = firstWrite.Task;
        fixture.BeforeCheck = check =>
        {
            if (check.Offer.SequenceNumber == 2 && !firstWrite.Task.IsCompletedSuccessfully)
                Interlocked.Increment(ref prematureChecks);
        };

        var first = Offer();
        var firstPending = fixture.OfferAsync(first);
        var firstCheck = await fixture.NextCheckAsync(first);
        fixture.Decide(Allow(firstCheck, FirstRequest));
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());

        var second = Following(first);
        var secondPending = fixture.OfferAsync(second);
        Assert.Equal(1, fixture.ChecksSent);
        firstWrite.SetResult();

        var secondCheck = await fixture.NextCheckAsync(second);
        fixture.Decide(Allow(secondCheck, SecondRequest));
        await Task.WhenAll(firstPending, secondPending).WaitAsync(TestDeadline);
        Assert.Equal(SecondRequest, await fixture.NextWriteAsync());
        Assert.Equal(0, Volatile.Read(ref prematureChecks));
        fixture.AssertEffects(launches: 1, writes: 2);
    }

    [Fact]
    public async Task Expiry_between_launch_and_stdin_prevents_the_write()
    {
        await using var fixture = new Fixture();
        fixture.AfterLaunch = _ => fixture.Clock.Elapse(MemberDispatchProtocol.Lifetime);
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);
        fixture.Decide(Allow(check, FirstRequest));
        await pending.WaitAsync(TestDeadline);

        fixture.AssertEffects(launches: 1, writes: 0);
        var process = Assert.Single(fixture.Processes);
        await process.Disposed.WaitAsync(TestDeadline);
        Assert.Equal(1, process.DisposeCount);
    }

    [Fact]
    public async Task An_ordinary_frame_cannot_reopen_a_pending_or_denied_member_session()
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);

        await fixture.DeliverOrdinaryFrameAsync(offer.SessionId, SecondRequest);
        fixture.AssertEffects(launches: 0, writes: 0);

        fixture.Decide(new() { Offer = check.Offer.Clone(), Challenge = check.Challenge, Allowed = false });
        await pending.WaitAsync(TestDeadline);
        await fixture.DeliverOrdinaryFrameAsync(offer.SessionId, SecondRequest);
        fixture.AssertEffects(launches: 0, writes: 0);

        await fixture.DeliverOrdinaryFrameAsync(NewId(), FirstRequest);
        Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
        fixture.AssertEffects(launches: 1, writes: 1);
        Assert.Equal(1, fixture.ChecksSent);
    }

    [Fact]
    public async Task A_disconnected_streams_decision_cannot_authorize_another_stream()
    {
        var offer = Offer();
        MemberDispatchCheck oldCheck;
        await using (var previous = new Fixture())
        {
            var oldPending = previous.OfferAsync(offer);
            oldCheck = await previous.NextCheckAsync(offer);
            previous.Disconnect();
            await oldPending.WaitAsync(TestDeadline);
            previous.AssertEffects(launches: 0, writes: 0);
        }

        await using var current = new Fixture();
        current.Decide(Allow(oldCheck, SecondRequest));
        var pending = current.OfferAsync(offer.Clone());
        var check = await current.NextCheckAsync(offer);
        Assert.NotEqual(oldCheck.Challenge, check.Challenge);

        current.Decide(Allow(oldCheck, SecondRequest));
        current.Decide(Allow(check, FirstRequest));
        await pending.WaitAsync(TestDeadline);
        current.AssertEffects(launches: 0, writes: 0);

        await current.AllowAsync(Offer());
        current.AssertEffects(launches: 1, writes: 1);
    }

    [Theory]
    [InlineData("configuration removed", false)]
    [InlineData("profile changed", false)]
    [InlineData("arguments changed", false)]
    [InlineData("routing removed", false)]
    [InlineData("configuration removed", true)]
    [InlineData("profile changed", true)]
    [InlineData("arguments changed", true)]
    [InlineData("routing removed", true)]
    public async Task A_pending_decision_cannot_launch_or_write_after_local_replacement(string change, bool alreadyRunning)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        if (alreadyRunning)
        {
            await fixture.AllowAsync(offer);
            offer = Following(offer);
        }

        var pending = fixture.OfferAsync(offer);
        var check = await fixture.NextCheckAsync(offer);
        switch (change)
        {
            case "configuration removed":
                fixture.Locals = [];
                break;
            case "profile changed":
                fixture.Locals = [Local(profileId: NewId())];
                break;
            case "arguments changed":
                fixture.Locals = [Local(arguments: "--mode different")];
                break;
            case "routing removed":
                fixture.Bridge.UpdateRoutingMap(new Dictionary<string, McpServerSpec>());
                break;
        }
        fixture.Decide(Allow(check, SecondRequest));
        await pending.WaitAsync(TestDeadline);

        var expected = alreadyRunning ? 1 : 0;
        fixture.AssertEffects(launches: expected, writes: expected);
    }

    [Theory]
    [InlineData("unprovisioned")]
    [InlineData("duplicate server mapping")]
    [InlineData("ambiguous quoting")]
    [InlineData("ambiguous whitespace")]
    public async Task An_unproved_or_ambiguous_local_launch_does_not_even_request_a_decision(string condition)
    {
        var arguments = condition switch
        {
            "ambiguous quoting" => "--mode \"read only\"",
            "ambiguous whitespace" => "--mode  read-only",
            _ => Arguments
        };
        await using var fixture = new Fixture(arguments);
        if (condition == "unprovisioned")
            fixture.Locals = [];
        if (condition == "duplicate server mapping")
        {
            var duplicate = Local();
            duplicate.DisplayName = "another-runbooks-fixture";
            fixture.Locals = [Local(), duplicate];
        }

        await fixture.OfferAsync(Offer()).WaitAsync(TestDeadline);

        fixture.AssertEffects(launches: 0, writes: 0);
        Assert.Equal(0, fixture.ChecksSent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_before_an_offer_or_before_its_reply_is_terminal(bool closeBeforeOffer)
    {
        await using var fixture = new Fixture();
        var offer = Offer();
        Task? pending = null;
        MemberDispatchCheck? check = null;
        if (!closeBeforeOffer)
        {
            pending = fixture.OfferAsync(offer);
            check = await fixture.NextCheckAsync(offer);
        }

        await fixture.DispatchAsync(serviceMode: true, new() { CloseSession = new() { SessionId = offer.SessionId } });
        if (check is not null)
            fixture.Decide(Allow(check, FirstRequest));
        if (pending is not null)
            await pending.WaitAsync(TestDeadline);

        await fixture.OfferAsync(offer.Clone()).WaitAsync(TestDeadline);
        await fixture.OfferAsync(Following(offer)).WaitAsync(TestDeadline);
        fixture.AssertEffects(launches: 0, writes: 0);
        Assert.Equal(closeBeforeOffer ? 0 : 1, fixture.ChecksSent);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("dispatcher cancellation")]
    [InlineData("send failure")]
    public async Task An_uncertain_gateway_state_cannot_start_a_child(string trigger)
    {
        await using var fixture = new Fixture();
        using var dispatcherLifetime = new CancellationTokenSource();
        var offer = Offer();
        if (trigger == "send failure")
            fixture.CheckFailure = new IOException("synthetic write failure");

        var pending = fixture.OfferAsync(offer, dispatcherLifetime.Token);
        var check = await fixture.NextCheckAsync(offer);
        if (trigger == "disconnect")
            fixture.Disconnect();
        if (trigger == "dispatcher cancellation")
            dispatcherLifetime.Cancel();

        await pending.WaitAsync(TestDeadline);
        fixture.Decide(Allow(check, FirstRequest));
        fixture.AssertEffects(launches: 0, writes: 0);
    }

    [Fact]
    public void Capability_requires_a_unique_canonical_local_profile_on_a_publisher()
    {
        Assert.Equal("member-dispatch-v2", MemberDispatchProtocol.Capability);
        var identity = new LocalIdentity { McpServers = [Local()] };
        Assert.True(NodeGatewayConnection.SupportsMemberDispatch(identity, "publisher"));
        Assert.False(NodeGatewayConnection.SupportsMemberDispatch(identity, "agent"));

        identity.McpServers = [Local(arguments: "--mode \"read only\"")];
        Assert.False(NodeGatewayConnection.SupportsMemberDispatch(identity, "publisher"));

        var duplicate = Local();
        duplicate.DisplayName = "same-id-other-name";
        identity.McpServers = [Local(), duplicate];
        Assert.False(NodeGatewayConnection.SupportsMemberDispatch(identity, "publisher"));

        identity.McpServers = [new() { DisplayName = "existing-owner-server", LaunchCommand = Command }];
        Assert.False(NodeGatewayConnection.SupportsMemberDispatch(identity, "publisher"));
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("different server")]
    [InlineData("different name")]
    public async Task Replay_of_a_buffered_offer_requires_a_matching_publish_acknowledgement(string match)
    {
        await using var fixture = new Fixture();
        var requestId = NewId();
        var local = Assert.Single(fixture.Locals);
        var host = new NodeServiceHost(null!, fixture.Bridge, NewId())
        {
            SendPublishOverride = (_, _) => Task.FromResult(requestId)
        };
        var incoming = Channel.CreateUnbounded<GatewayToNodeMessage>();
        var offer = Offer();
        if (match == "different server")
            offer.McpServerId = NewId();
        Assert.True(incoming.Writer.TryWrite(new() { MemberDispatchOffer = offer }));
        Assert.True(incoming.Writer.TryWrite(new()
        {
            PublishMcpServerAck = new()
            {
                RequestId = requestId,
                McpServerId = offer.McpServerId,
                DisplayName = match == "different name" ? "other-runbooks" : local.DisplayName
            }
        }));
        using var lifetime = new CancellationTokenSource(TestDeadline);
        var buffered = await host.PublishAllAsync(fixture.Locals, incoming.Reader, lifetime.Token);

        await fixture.DispatchAsync(serviceMode: true, Assert.Single(buffered)).WaitAsync(TestDeadline);
        if (match == "matching")
        {
            var check = await fixture.NextCheckAsync(offer);
            Assert.Equal(ProfileId, check.ProfileId);
            fixture.Decide(Allow(check, FirstRequest));
            Assert.Equal(FirstRequest, await fixture.NextWriteAsync());
            fixture.AssertEffects(launches: 1, writes: 1);
        }
        else
        {
            Assert.Equal(offer.SessionId, await fixture.NextClosedAsync());
            Assert.Equal(0, fixture.ChecksSent);
            fixture.AssertEffects(launches: 0, writes: 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolving_a_space_preserves_the_current_config_after_local_profile_change(bool provisionReplacement)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new LocalIdentityStore(Path.Combine(folder.FullName, "config.json"));
            store.Save(new() { NodeId = NewId(), SpaceId = "default", McpServers = [Local()] });
            var connected = store.LoadAuthoritative();
            var edited = store.LoadAuthoritative();
            var replacementId = NewId();
            edited.McpServers = provisionReplacement ? [Local(profileId: replacementId)] : [];
            store.Save(edited);

            var spaceId = NewId();
            store.PersistResolvedSpaceId(connected, spaceId);
            Assert.Equal(spaceId, connected.SpaceId);
            Assert.Equal(spaceId, store.LoadAuthoritative().SpaceId);
            var current = store.ReadPublisherServers(connected);
            if (provisionReplacement)
                Assert.Equal(replacementId, Assert.Single(current).MemberProfileId);
            else
                Assert.Empty(current);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Authoritative_profile_reads_reject_case_insensitive_duplicate_json_properties()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            var store = new LocalIdentityStore(path);
            var connected = new LocalIdentity { NodeId = NewId(), SpaceId = NewId(), McpServers = [Local()] };
            store.Save(connected);
            var config = File.ReadAllText(path);
            var duplicate = config.Replace("\"MemberProfileId\":", $"\"memberprofileid\": \"{NewId()}\", \"MemberProfileId\":",
                StringComparison.Ordinal);
            Assert.NotEqual(config, duplicate);
            File.WriteAllText(path, duplicate);

            Assert.Throws<JsonException>(() => store.ReadPublisherServers(connected));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static MemberDispatchOffer Offer() => new()
    {
        OfferId = NewId(),
        SessionId = NewId(),
        McpServerId = ServerId,
        SequenceNumber = 1
    };

    private static MemberDispatchOffer Following(MemberDispatchOffer offer) => new()
    {
        OfferId = NewId(),
        SessionId = offer.SessionId,
        McpServerId = offer.McpServerId,
        SequenceNumber = offer.SequenceNumber + 1
    };

    private static MemberDispatchDecision Allow(MemberDispatchCheck check, ByteString data,
        bool requestStopReceipt = false) => new()
    {
        Offer = check.Offer.Clone(),
        Challenge = check.Challenge,
        Allowed = true,
        RequestStopReceipt = requestStopReceipt,
        Payload = data
    };

    private static LocalMcpServer Local(string arguments = Arguments, string profileId = ProfileId) => new()
    {
        DisplayName = "runbooks-fixture",
        LaunchCommand = Command,
        LaunchArguments = arguments,
        MemberProfileId = profileId,
        MemberServerId = ServerId
    };
}
