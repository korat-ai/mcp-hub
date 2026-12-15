using System.Text.Json.Nodes;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string RunbooksWithCursor =
        """{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"cursor":"synthetic-cursor"}}""";

    [Theory]
    [InlineData("initialize")]
    [InlineData("result")]
    [InlineData("error")]
    public Task RegisteredEmployeeResponseDropsWhenAssignmentClosesDuringFinalBindingLookup(string output)
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (_, source, member, peer) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            var (ownerPath, ownerTokens, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                writer, reader, client, owner, fixedUrl: true);

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var peerHandle = await routes.OpenAsync(client, "/mcp", peer.Tokens.Access!, peer.Principal, async handle =>
            {
                Assert.True(await peer.Opening.HandleAsync(handle, ct));
                return await MemberCatalogTests.RunbookFixtureAsync(peer.Principal, peer.Opening.Policy,
                    _ => Task.FromResult(AlternateRunbookResult));
            }, ct);
            var ownerId = SessionId.New();
            var ownerReceiver = Receiver(member.Opening, ownerId, enabled: false);
            var ownerHandle = await routes.OpenAsync(client, ownerPath, ownerTokens.Access!, ownerPrincipal, async handle =>
            {
                var request = await LegacyReceiverRequestAsync(member.Opening, handle, ownerId, owner: true);
                await ReceiveAsync(ownerReceiver, request);
                return await MemberCatalogTests.RunbookFixtureAsync(ownerPrincipal, source,
                    new EfMetadataRepository(member.Opening.Databases), null, _ => Task.FromResult(RunbookResult));
            }, ct);

            Task<(int Status, string Body)> ReadPeer() =>
                ReadRegisteredRunbookAsync(client, "/mcp", peer.Tokens.Access!, peerHandle, ct);
            Task<(int Status, string Body)> ReadOwner() =>
                ReadRegisteredRunbookAsync(client, ownerPath, ownerTokens.Access!, ownerHandle, ct);
            AssertRunbook(await ReadPeer(), alternate: true);
            AssertRunbook(await ReadOwner());

            var bindingCaptured = new TaskCompletionSource<SpaceMcpBinding?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminated = new List<(string Handle, MemberServicePin Pin)>();
            var opening = output == "initialize";
            var replyPrepared = false;
            var holdResponse = opening;
            string? openedHandle = null;
            ISpaceMcpAggregatorGrain? openedSession = null;

            async Task<ISpaceMcpAggregatorGrain> OpenEmployeeAsync(string handle)
            {
                Assert.True(await member.Opening.HandleAsync(handle, ct));
                var actual = await MemberCatalogTests.RunbookFixtureAsync(member.Principal, member.Opening.Policy,
                    _ => Task.FromResult(RunbookResult));
                openedHandle = handle;
                var closed = false;

                async Task<SpaceMcpBinding?> LookupAsync()
                {
                    var snapshot = closed ? null : await actual.GetBindingAsync();
                    // Pause only after the response is ready, with the binding that the lookup
                    // has already read. The independent writer can commit while it is in flight.
                    if (replyPrepared && bindingCaptured.TrySetResult(snapshot))
                        await release.Task.WaitAsync(ct);
                    return snapshot;
                }

                void ObserveReply(string? reply)
                {
                    if (!holdResponse) return;
                    if (output == "error")
                    {
                        var error = JsonNode.Parse(Assert.IsType<string>(reply))!;
                        Assert.Equal(3, error["id"]!.GetValue<int>());
                        Assert.Equal(-32602, error["error"]!["code"]!.GetValue<int>());
                    }
                    else
                    {
                        AssertRunbook((200, Assert.IsType<string>(reply)));
                    }
                    replyPrepared = true;
                }

                async Task<string?> DispatchAsync(string body)
                {
                    var reply = await actual.DispatchAsync(body);
                    ObserveReply(reply);
                    return reply;
                }

                async Task<SpaceMcpToolCallResult> DispatchToolCallAsync(string body)
                {
                    var reply = await actual.DispatchToolCallAsync(body);
                    ObserveReply(reply.Response);
                    return reply;
                }

                async Task<bool> TerminateAsync(MemberServicePin expected)
                {
                    terminated.Add((handle, expected));
                    if (closed || (await actual.GetBindingAsync())?.Member != expected) return false;
                    closed = true;
                    return true;
                }

                openedSession = InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) => method.Name switch
                {
                    nameof(ISpaceMcpAggregatorGrain.GetBindingAsync) => LookupAsync(),
                    nameof(ISpaceMcpAggregatorGrain.DispatchAsync) => DispatchAsync(Assert.IsType<string>(args![0])),
                    nameof(ISpaceMcpAggregatorGrain.DispatchToolCallAsync) => DispatchToolCallAsync(Assert.IsType<string>(args![0])),
                    nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync) => TerminateAsync(Assert.IsType<MemberServicePin>(args![0])),
                    _ => throw new InvalidOperationException(method.Name)
                });
                // The initializer will return its synthetic result once this callback completes.
                replyPrepared = opening;
                return openedSession;
            }

            Task<RegisteredRunbookResponse> pending;
            if (opening)
            {
                pending = routes.InitializeAsync(client, "/mcp", member.Tokens.Access!, member.Principal, OpenEmployeeAsync, ct);
            }
            else
            {
                var handle = await routes.OpenAsync(client, "/mcp", member.Tokens.Access!, member.Principal, OpenEmployeeAsync, ct);
                AssertRunbook(await ReadRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!, handle, ct));
                holdResponse = true;
                pending = SendRegisteredRunbookAsync(client, "/mcp", member.Tokens.Access!,
                    output == "error" ? RunbooksWithCursor : ReadRunbook, handle, ct);
            }

            RegisteredRunbookResponse response;
            try
            {
                var reached = await Task.WhenAny(bindingCaptured.Task, pending).WaitAsync(ct);
                Assert.True(ReferenceEquals(bindingCaptured.Task, reached));
                Assert.True(member.Opening.Pin == (await bindingCaptured.Task)?.Member);
                Assert.False(pending.IsCompleted);
                Assert.True(await member.Principal.CanDeliverAsync(ct));
                await member.Opening.Withdraw().WaitAsync(ct);
                Assert.False(await member.Principal.CanDeliverAsync(ct));
                Assert.False(pending.IsCompleted);
            }
            finally
            {
                release.TrySetResult();
                response = await pending;
            }

            Assert.Equal((404, 0, 0), response.Summary);
            Assert.Equal(opening ? 1 : 0, terminated.Count);
            if (opening)
            {
                Assert.True(terminated[0] == (openedHandle, member.Opening.Pin));
                Assert.True(await openedSession!.GetBindingAsync() is null);
            }
            AssertRunbook(await ReadPeer(), alternate: true);
            AssertRunbook(await ReadOwner());
        }, readerCluster: routes.Cluster);
    }
}
