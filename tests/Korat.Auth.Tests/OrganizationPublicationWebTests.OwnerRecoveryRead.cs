using System.Net.Http.Headers;
using System.Text;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Grains;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegisteredEntryOwnerClosureDropsADelayedReadAndPreservesIndependentSessions(bool fixedUrl)
    {
        var routes = new RegisteredRunbookRoutes();
        return WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var (organization, source, old, other) = await ApproveRegisteredRunbooksAsync(
                writer, reader, client, owner, reviewer, employee, colleague, clock);
            var (ownerPath, ownerTokens, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                writer, reader, client, owner, fixedUrl);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = budget.Token;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var supplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var memberReads = 0;
            var memberId = SessionId.New();
            var memberReceiver = Receiver(old.Opening, memberId);

            async Task<ISpaceMcpAggregatorGrain> OpenEmployeeAsync(string handle)
            {
                var registration = await StartRunbookReceiverAsync(old.Opening, handle, ct);
                Assert.True(await old.Opening.BackendAsync(handle, memberId, ct));
                var request = ReceiverRequest(old.Opening, handle, memberId);
                await ReceiveAsync(memberReceiver, request);
                await AssertReceiverActiveAsync(old.Opening, memberReceiver, request);
                return await MemberCatalogTests.RunbookFixtureAsync(old.Principal, old.Opening.Policy, registration, memberId, async _ =>
                {
                    if (++memberReads == 2)
                    {
                        entered.SetResult();
                        await release.Task.WaitAsync(ct);
                        supplied.SetResult();
                    }
                    return RunbookResult;
                });
            }

            var memberHandle = await routes.OpenAsync(client, "/mcp", old.Tokens.Access!, old.Principal, OpenEmployeeAsync, ct);
            var (unopenedHandle, unopenedId) = await ReserveSessionOrderAsync(old.Opening, ct);
            var otherId = SessionId.New();
            var otherReceiver = Receiver(other.Opening, otherId);
            var otherHandle = await routes.OpenAsync(client, "/mcp", other.Tokens.Access!, other.Principal, async handle =>
            {
                var registration = await StartRunbookReceiverAsync(other.Opening, handle, ct);
                Assert.True(await other.Opening.BackendAsync(handle, otherId, ct));
                await ReceiveAsync(otherReceiver, ReceiverRequest(other.Opening, handle, otherId));
                return await MemberCatalogTests.RunbookFixtureAsync(other.Principal, other.Opening.Policy, registration, otherId,
                    _ => Task.FromResult(AlternateRunbookResult));
            }, ct);
            var ownerId = SessionId.New();
            var ownerReceiver = Receiver(old.Opening, ownerId, enabled: false);
            var ownerHandle = await routes.OpenAsync(client, ownerPath, ownerTokens.Access!, ownerPrincipal, async handle =>
            {
                var request = await LegacyReceiverRequestAsync(old.Opening, handle, ownerId, owner: true);
                await ReceiveAsync(ownerReceiver, request);
                var repository = new EfMetadataRepository(old.Opening.Databases);
                return await MemberCatalogTests.RunbookFixtureAsync(ownerPrincipal, source, repository, null,
                    _ => Task.FromResult(RunbookResult));
            }, ct);

            Task<(int Status, string Body)> EmployeeRead() => ReadRegisteredRunbookAsync(client, "/mcp", old.Tokens.Access!, memberHandle, ct);
            Task<(int Status, string Body)> IndependentRead() => ReadRegisteredRunbookAsync(client, "/mcp", other.Tokens.Access!, otherHandle, ct);
            Task<(int Status, string Body)> OwnerRead() => ReadRegisteredRunbookAsync(client, ownerPath, ownerTokens.Access!, ownerHandle, ct);
            AssertRunbook(await EmployeeRead());
            AssertRunbook(await IndependentRead(), alternate: true);
            AssertRunbook(await OwnerRead());

            var pending = EmployeeRead();
            try
            {
                await entered.Task.WaitAsync(ct);
                Assert.False(pending.IsCompleted);
                await old.Opening.Withdraw();
                var denied = await SendRegisteredRunbookAsync(client, "/mcp", old.Tokens.Access!, ReadRunbook, memberHandle, ct);
                Assert.Equal((404, 0, 0), denied.Summary);
                Assert.Equal(2, memberReads);
                await AssertRegisteredOwnerRecoveryPassAsync(old.Opening, organization, memberHandle, memberId,
                    memberReceiver, unopenedHandle, unopenedId, ct);
                Assert.False(pending.IsCompleted);
                Assert.False(supplied.Task.IsCompleted);
            }
            finally { release.TrySetResult(); }

            Assert.Equal((404, ""), await pending);
            await supplied.Task.WaitAsync(ct);
            var retry = await SendRegisteredRunbookAsync(client, "/mcp", old.Tokens.Access!, ReadRunbook, memberHandle, ct);
            Assert.Equal((401, 0, 0), retry.Summary);
            Assert.Equal(2, memberReads);
            AssertRunbook(await OwnerRead());
            AssertRunbook(await IndependentRead(), alternate: true);
            Assert.Equal(SessionStatus.Active, (await ownerReceiver.GetAsync()).Status);
            Assert.Equal(SessionStatus.Active, (await otherReceiver.GetAsync()).Status);
            Assert.True(await other.Principal.CanDeliverAsync(ct));
            await using var committed = Database(reader);
            Assert.Equal(new[] { old.Opening.Pin.ActivationId }, await committed.Set<MemberInvalidationProgress>()
                .AsNoTracking().Select(i => i.ActivationId).ToArrayAsync(ct));
        }, readerCluster: routes.Cluster);
    }

    private sealed record RegisteredRunbookApproval(RenewalResponse Tokens, SpaceMcpPrincipal Principal, ApprovedOpening Opening,
        Guid RequestId, Guid PublicationId);

    private static async Task<(Guid Organization, McpServer Source, RegisteredRunbookApproval Employee, RegisteredRunbookApproval Peer)>
        ApproveRegisteredRunbooksAsync(WebApplication writer, WebApplication reader, HttpClient client,
            Account owner, Account reviewer, Account employee, Account peer, ReviewClock clock, bool restrictedEmployee = false,
            bool datedAccess = false)
    {
        var space = await EnableAsync(owner);
        var review = await InviteAsync(owner, space, reviewer);
        var assignment = await InviteAsync(owner, space, employee);
        var peerAssignment = await InviteAsync(owner, space, peer);
        var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
        var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
        var peerPublication = await PublishForRenewalAsync(owner, reviewer, review, peerAssignment, source.Id.Value);
        var primary = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, employee, publication, clock,
            () => CloseRegisteredAssignmentAsync(owner, assignment), restrictedEmployee, datedAccess: datedAccess);
        var independent = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, peer, peerPublication, clock,
            () => CloseRegisteredAssignmentAsync(owner, peerAssignment), datedAccess: datedAccess);
        return (space.OrganizationId!.Value, source, primary, independent);
    }

    private static async Task<(string Path, RenewalResponse Tokens, SpaceMcpPrincipal Principal)> ApproveRegisteredRunbookOwnerAsync(
        WebApplication writer, WebApplication reader, HttpClient client, Account owner, bool fixedUrl)
    {
        var ownerSpace = fixedUrl ? owner.PrivateSpaceId : null;
        var path = ownerSpace is null ? "/mcp" : "/mcp/" + ownerSpace;
        var tokens = await ExchangeRenewalCodeAsync(client,
            await ConfirmRenewalOwnerAsync(writer, owner, ConsentOrigin + path, fixedUrl));
        AssertRenewalSuccess(tokens, offline: true);
        return (path, tokens, await AssertAdmissionOwnerAsync(reader, owner, tokens.Access!, ownerSpace));
    }

    private static async Task<RegisteredRunbookApproval> ApproveRegisteredRunbookAsync(
        WebApplication writer, WebApplication reader, HttpClient client, Account owner, Account member,
        Guid publicationId, ReviewClock clock, Func<Task> close, bool restricted = false, string clientId = ConsentClientId,
        bool datedAccess = false)
    {
        using var browser = ConsentBrowser(writer, member);
        var request = await RequestRenewalApprovalAsync(browser, owner, member, publicationId, offline: true, clientId: clientId,
            approve: restricted ? request => ApproveEnrolledActionRequestAsync(writer.Services, owner, request) : null);
        var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, request), clientId);
        AssertRenewalSuccess(tokens, offline: true);
        await using var db = Database(writer);
        if (datedAccess)
            await DateIssuedAccessAsync(db);
        var binding = await ValidateRenewalMemberAsync(reader, tokens.Access!, request, accessOffline: true);
        var principal = await AssertMemberEntryAsync(reader, tokens.Access!, binding, owner.Id);
        if (datedAccess && restricted)
            await DateIssuedActionChoiceAsync(db, Assert.IsType<MemberServicePin>(principal.Member));
        var opening = await RegisteredOwnerRecoveryOpeningAsync(reader, principal, clock, close);
        return new(tokens, principal, opening, request.Id, request.PublicationId);
    }

    private static async Task CloseRegisteredAssignmentAsync(Account owner, Guid assignment) =>
        Assert.Equal(NoContent, await PostAsync(owner.Client, $"{Sharing}/invitations/{assignment}/revoke",
            new Operation(owner.Id, Guid.NewGuid())));

    private static async Task<ApprovedOpening> RegisteredOwnerRecoveryOpeningAsync(WebApplication host,
        SpaceMcpPrincipal principal, ReviewClock clock, Func<Task> close)
    {
        var databases = host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
        var policy = host.Services.GetRequiredService<IMemberServicePolicy>();
        var pin = Assert.IsType<MemberServicePin>(principal.Member);
        var target = Assert.IsType<MemberServiceTarget>(await policy.ResolveAsync(pin, principal.ConsumerIdentity,
            principal.SpaceId, new(pin.ServerId), default));
        return new(policy, pin, principal.ConsumerIdentity, target, databases, close, clock)
        {
            ReaderScopes = host.Services.GetRequiredService<IServiceScopeFactory>(),
            WriterScopes = host.Services.GetRequiredService<IServiceScopeFactory>(),
            Authority = host.Services.GetRequiredService<IMemberSessionAuthority>(),
            ReceiverDatabases = databases,
            Reapprove = () => throw new InvalidOperationException("This fixture keeps the original approval.")
        };
    }

    private static async Task AssertRegisteredOwnerRecoveryPassAsync(ApprovedOpening opening, Guid organization,
        string handle, SessionId session, SessionGrain receiver, string unopenedHandle, SessionId unopened,
        CancellationToken ct)
    {
        var pin = opening.Pin;
        var recovery = new MemberOpeningRecovery(opening.Databases);
        Assert.Null(await recovery.ReadAsync(Guid.NewGuid(), pin.ActivationId, pin.GrantId, ct: ct));
        Assert.Null(await recovery.ReadAsync(organization, pin.ActivationId, GrantId.New().Value, ct: ct));
        var page = Assert.IsType<MemberOpeningRecovery.Page>(
            await recovery.ReadAsync(organization, pin.ActivationId, pin.GrantId, ct: ct));
        Assert.Equal(new[] { handle, unopenedHandle }.Order(), page.Items.Select(i => i.Handle).Order());
        Assert.All(page.Items, item => Assert.Equal(pin, item.Pin));

        var registry = RecoveryRegistry();
        await registry.RegisterAsync(handle);
        var handles = new List<string>();
        ISpaceMcpAggregatorGrain Lookup(string key) => InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
        {
            if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                return Task.FromResult<SpaceMcpBinding?>(new(opening.Consumer.Value, pin.SpaceId) { Member = pin });
            Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), method.Name);
            Assert.Equal(pin, Assert.IsType<MemberServicePin>(args![0]));
            handles.Add(key);
            return Task.FromResult(true);
        });
        var runner = new MemberInvalidationRunner(new(opening.Databases), new(opening.Databases, consumer =>
        {
            Assert.Equal(opening.Consumer.Value, consumer);
            return registry;
        }, Lookup, (id, _) =>
        {
            Assert.Equal(session, id);
            return receiver.CloseAsync(SessionCloseReason.Revoked);
        }), RecoveryPublications(opening.Databases, opening.Clock));

        var registryTurn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
        var sessionTurn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
        var openingTurn = Assert.IsType<MemberInvalidationRunner.Turn>(await runner.RunOnceAsync(ct));
        Assert.All(new[] { registryTurn, sessionTurn, openingTurn }, turn =>
        {
            Assert.Equal((organization, pin.ActivationId), (turn.OrganizationId, turn.ActivationId));
            Assert.True(turn.Saved);
        });
        Assert.Equal(1, registryTurn.Page.AggregatorMatches);
        Assert.Equal(0, registryTurn.Page.Unknown);
        Assert.Equal(1, sessionTurn.Page.BackendAttempts);
        Assert.Equal(0, sessionTurn.Page.Unknown);
        Assert.Equal(2, openingTurn.Page.SealedReceipts);
        Assert.True(openingTurn.Page.Unknown > 0);
        Assert.Equal(new[] { handle, handle, unopenedHandle }.Order(), handles.Order());

        await using var committed = await opening.Databases.CreateDbContextAsync(ct);
        var originalSession = await committed.Sessions.AsNoTracking().SingleAsync(s => s.Id == session.Value, ct);
        Assert.Equal(SessionStatus.Closed, originalSession.Status);
        Assert.False(await committed.Sessions.AnyAsync(s => s.Id == unopened.Value, ct));
        Assert.True((await committed.Set<MemberSessionReceipt>().AsNoTracking()
            .SingleAsync(r => r.SessionId == unopened.Value, ct)).Sealed);
        await AssertReceiverRejectedAsync(opening, Receiver(opening, unopened), ReceiverRequest(opening, unopenedHandle, unopened));
        Assert.Null((await committed.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == pin.ActivationId, ct))
            .InvalidationCompletedAt);
        Assert.True(await committed.Set<MemberInvalidationProgress>().AnyAsync(i => i.ActivationId == pin.ActivationId, ct));
    }

    private static async Task<(int Status, string Body)> ReadRegisteredRunbookAsync(HttpClient client,
        string path, string bearer, string handle, CancellationToken ct)
    {
        var response = await SendRegisteredRunbookAsync(client, path, bearer, ReadRunbook, handle, ct);
        return (response.Status, response.Body);
    }

    private sealed record RegisteredRunbookResponse(int Status, byte[] Content, string[] SessionHandles)
    {
        internal string Body => Encoding.UTF8.GetString(Content);
        internal (int Status, int BodyBytes, int SessionHeaders) Summary =>
            (Status, Content.Length, SessionHandles.Length);
        public override string ToString() => Summary.ToString();
    }

    private static async Task<RegisteredRunbookResponse> SendRegisteredRunbookAsync(HttpClient client, string path,
        string bearer, string body, string? handle, CancellationToken ct)
    {
        using var request = RegisteredRunbookRequest(path, bearer, body, handle);
        using var response = await client.SendAsync(request, ct);
        var handles = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.ToArray() : [];
        return new((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct), handles);
    }

    private const string InitializeRegisteredRunbooks =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}}}""";

    private static HttpRequestMessage RegisteredRunbookRequest(string path, string access, string body, string? handle = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (handle is not null) request.Headers.Add("Mcp-Session-Id", handle);
        return request;
    }

    private sealed class RegisteredRunbookRoutes
    {
        private readonly Dictionary<string, ISpaceMcpAggregatorGrain> _sessions = new();
        private Func<string, SpaceMcpSessionContext, MemberServicePin?, Task<string>>? _open;

        internal IClusterClient Cluster => InvalidationFake<IClusterClient>((method, args) =>
        {
            Assert.Equal(nameof(IClusterClient.GetGrain), method.Name);
            Assert.Equal(typeof(ISpaceMcpAggregatorGrain), Assert.Single(method.GetGenericArguments()));
            var handle = Assert.IsType<string>(args![0]);
            return _sessions.TryGetValue(handle, out var existing) ? existing : Initializer(handle);
        });

        private ISpaceMcpAggregatorGrain Initializer(string handle) =>
            InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) => method.Name switch
            {
                nameof(ISpaceMcpAggregatorGrain.InitializeMemberAsync) => _open!(handle,
                    Assert.IsType<SpaceMcpSessionContext>(args![0]), Assert.IsType<MemberServicePin>(args[1])),
                nameof(ISpaceMcpAggregatorGrain.InitializeAsync) => _open!(handle,
                    Assert.IsType<SpaceMcpSessionContext>(args![0]), null),
                nameof(ISpaceMcpAggregatorGrain.GetBindingAsync) => _sessions[handle].GetBindingAsync(),
                nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync) => _sessions[handle]
                    .TerminateMemberAsync(Assert.IsType<MemberServicePin>(args![0])),
                _ => throw new InvalidOperationException(method.Name)
            });

        internal async Task<string> OpenAsync(HttpClient client, string path, string bearer, SpaceMcpPrincipal principal,
            Func<string, Task<ISpaceMcpAggregatorGrain>> open, CancellationToken ct)
        {
            var response = await InitializeAsync(client, path, bearer, principal, open, ct);
            Assert.Equal(((int)OK, 1), (response.Status, response.SessionHandles.Length));
            return response.SessionHandles[0];
        }

        internal async Task<RegisteredRunbookResponse> InitializeAsync(HttpClient client, string path, string bearer,
            SpaceMcpPrincipal principal, Func<string, Task<ISpaceMcpAggregatorGrain>> open, CancellationToken ct)
        {
            _open = async (handle, context, pin) =>
            {
                Assert.Equal(principal.ConsumerIdentity, context.ConsumerIdentity);
                Assert.Equal(principal.SpaceId, context.SpaceId);
                Assert.Equal(principal.Owner, context.Owner);
                Assert.Equal(principal.Member, pin);
                _sessions.Add(handle, await open(handle));
                return """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"synthetic","version":"1"}}""";
            };
            try
            {
                return await SendRegisteredRunbookAsync(client, path, bearer, InitializeRegisteredRunbooks, null, ct);
            }
            finally { _open = null; }
        }
    }
}
