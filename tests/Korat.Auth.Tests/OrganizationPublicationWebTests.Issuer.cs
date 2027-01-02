using System.Data.Common;
using Korat.Cloud.Web.Oauth;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using static Korat.Auth.Tests.TestPostgres;
using static OpenIddict.Server.OpenIddictServerEvents;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("NoCommit")]
    [InlineData("PrepareFailed")]
    [InlineData("Reject")]
    [InlineData("Expired")]
    [InlineData("CodeExpiredBeforeCommit")]
    [InlineData("CodeExpiredBeforeResponse")]
    [InlineData("ChangedCodeDeadline")]
    [InlineData("Cancelled")]
    [InlineData("ChangedCode")]
    [InlineData("ChangedState")]
    [InlineData("ChangedChallenge")]
    [InlineData("ChangedRedirect")]
    [InlineData("Deferred")]
    [InlineData("Lost")]
    [InlineData("Unacknowledged")]
    [InlineData("ReadFailed")]
    public Task MemberIssuerWithholdsTheCallbackAndNeverReissuesAfterFailure(string fault) =>
        AssertMemberIssuanceFailureAsync(fault, restricted: false);

    [Theory]
    [InlineData("Deferred")]
    [InlineData("Unacknowledged")]
    [InlineData("ReadFailed")]
    public Task MemberEnrollmentFailedOrUncertainCommitNeverReissuesThePolicy(string fault) =>
        AssertMemberIssuanceFailureAsync(fault, restricted: true);

    private static Task AssertMemberIssuanceFailureAsync(string fault, bool restricted) =>
        WithFreshDatabaseAsync(async connection =>
        {
            var clock = new ReviewClock();
            var observer = new IssuerCommitObserver(fault);
            var log = new ConsentLog();
            var prepared = 0;
            var applied = 0;
            var changed = 0;
            string? code = null;
            var privateUntilCommit = false;
            var committed = fault is "Lost" or "Unacknowledged" or "ReadFailed" or "ChangedRedirect" or "CodeExpiredBeforeResponse";
            var deadlineTest = fault is "CodeExpiredBeforeCommit" or "CodeExpiredBeforeResponse";
            DateTimeOffset? codeDeadline = null;
            var guard = MemberAuthorizationIssuer.GuardDescriptor;
            Assert.True(guard.Order > OpenIddictServerHandlers.Authentication.AttachResponseState.Descriptor.Order);
            Assert.True(guard.Order < OpenIddict.Server.AspNetCore.OpenIddictServerAspNetCoreHandlers
                .Authentication.ProcessFormPostResponse.Descriptor.Order);
            var descriptor = MemberAuthorizationIssuer.CommitDescriptor;
            Assert.True(descriptor.Order > OpenIddictServerHandlers.GenerateAuthorizationCode.Descriptor.Order);
            Assert.True(descriptor.Order <
                OpenIddictServerHandlers.Authentication.ApplyAuthorizationResponse<ProcessSignInContext>.Descriptor.Order);

            await using var app = await StartConsentHostAsync(connection, clock: clock, issuance: true,
                observer: observer, configureServer: options =>
                {
                    if (fault == "NoCommit") options.RemoveEventHandler(descriptor);
                    if (deadlineTest) options.SetAuthorizationCodeLifetime(TimeSpan.FromSeconds(2));
                    options.AddEventHandler<ProcessSignInContext>(h => h.SetOrder(descriptor.Order - 1)
                        .UseInlineHandler(async context =>
                        {
                            var http = context.Transaction.GetHttpRequest()!.HttpContext;
                            var db = http.RequestServices.GetRequiredService<KoratDbContext>();
                            var factory = http.RequestServices.GetRequiredService<IDbContextFactory<KoratDbContext>>();
                            await using var read = await factory.CreateDbContextAsync();
                            privateUntilCommit = !http.Response.HasStarted && !http.Response.Headers.ContainsKey("Location") &&
                                db.Database.CurrentTransaction != null &&
                                await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync() == 1 &&
                                await db.Set<MemberActivation>().CountAsync() == 1 &&
                                !await read.Set<OpenIddictEntityFrameworkCoreToken>().AnyAsync() &&
                                !await read.Set<MemberActivation>().AnyAsync() &&
                                (!restricted || !await read.Set<MemberActionPolicyRecord>().AnyAsync() &&
                                    !await db.Set<MemberActionPolicyRecord>().AnyAsync());
                            if (deadlineTest)
                            {
                                var saved = await db.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking().SingleAsync();
                                codeDeadline = new DateTimeOffset(saved.ExpirationDate!.Value);
                                Assert.True(clock.Now < codeDeadline && codeDeadline < clock.Now.AddMinutes(1));
                                if (fault == "CodeExpiredBeforeCommit") clock.Now = codeDeadline.Value;
                            }
                            code = context.Response.Code;
                            prepared++;
                            switch (fault)
                            {
                                case "PrepareFailed": throw new IOException("Synthetic failure while preparing issuance.");
                                case "Reject": context.Reject(OpenIddictConstants.Errors.AccessDenied); break;
                                case "Expired": clock.Now += TimeSpan.FromMinutes(6); break;
                                case "Cancelled": http.RequestAborted = new CancellationToken(true); break;
                                case "ChangedState": context.Request.State = "synthetic-replacement"; break;
                                case "ChangedChallenge": context.Request.CodeChallenge = new string('A', 43); break;
                                case "ChangedCodeDeadline":
                                    changed = await db.Set<OpenIddictEntityFrameworkCoreToken>()
                                        .ExecuteUpdateAsync(set => set.SetProperty(t => t.ExpirationDate, t => t.CreationDate));
                                    break;
                                case "ChangedCode":
                                    // Bypass the EF tracker and OpenIddict cache deliberately.
                                    changed = await db.Set<OpenIddictEntityFrameworkCoreToken>()
                                        .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, OpenIddictConstants.Statuses.Revoked));
                                    break;
                            }
                        }));
                    if (fault == "CodeExpiredBeforeResponse")
                        options.AddEventHandler<ApplyAuthorizationResponseContext>(h => h.SetOrder(guard.Order - 1)
                            .UseInlineHandler(context =>
                            {
                                clock.Now = codeDeadline!.Value;
                                return ValueTask.CompletedTask;
                            }));
                    if (fault == "ChangedRedirect")
                        options.AddEventHandler<ApplyAuthorizationResponseContext>(h => h.SetOrder(guard.Order - 1)
                            .UseInlineHandler(context =>
                            {
                                context.RedirectUri = "https://other.example.test/changed";
                                return ValueTask.CompletedTask;
                            }));
                    options.AddEventHandler<ApplyAuthorizationResponseContext>(h => h.SetOrder(guard.Order + 1)
                        .UseInlineHandler(context =>
                        {
                            if (context.Response.Code != null)
                            {
                                applied++;
                                if (fault == "Lost") throw new IOException("Synthetic loss before redirect.");
                            }
                            return ValueTask.CompletedTask;
                        }));
                });
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            var approval = await ApproveConfirmationAsync(app, owner, employee, browser, restricted: restricted);
            var form = await ConfirmationFormAsync(browser, ConsentUrl());
            var fields = form.Submit("member_activate", null);
            await using var before = Database(app);
            var request = await before.Set<MemberServiceRequest>().AsNoTracking().SingleAsync();
            var head = await before.AuditChainHead.Select(h => h.LastSeq).SingleAsync();
            var sessions = await before.AuthSessions.CountAsync();
            var priorProofs = await before.Set<MemberConsentProof>().CountAsync();
            if (fault == "Deferred")
                await before.Database.ExecuteSqlRawAsync("""
                    CREATE FUNCTION fail_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                        RAISE EXCEPTION 'synthetic commit failure' USING ERRCODE = '23514';
                    END;
                    $$;
                    CREATE CONSTRAINT TRIGGER fail_at_commit AFTER INSERT ON "MemberActivations"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION fail_at_commit();
                    """);

            app.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
            using var response = await PostConsentAsync(browser, fields);
            Assert.Equal(Conflict, response.StatusCode);
            Assert.False(response.Headers.Contains("Location") || response.Headers.Contains("Set-Cookie"));
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync();
            if (fault == "Cancelled") Assert.Empty(body);
            else
            {
                Assert.Contains("href=\"/app/catalog\"", body);
                Assert.DoesNotContain("<form", body);
                Assert.DoesNotContain(SourceName, body);
            }
            Assert.True(privateUntilCommit);
            Assert.True(!string.IsNullOrWhiteSpace(code));
            var headers = response.Headers.ToString() + response.Content.Headers;
            foreach (var value in new[] { code!, fields["state"], fields["code_challenge"], fields["korat_activation"],
                         fields["korat_member_attempt"], fields["__RequestVerificationToken"] })
                Assert.False(headers.Contains(value, StringComparison.Ordinal) || body.Contains(value, StringComparison.Ordinal) ||
                    log.Includes(value), "A private authorization value reached the response or logs.");
            if (deadlineTest) Assert.Equal(codeDeadline, clock.Now);
            Assert.Equal(fault is "ChangedCode" or "ChangedCodeDeadline" ? 1 : 0, changed);
            Assert.Equal(fault == "Lost" ? 1 : 0, applied);
            Assert.Equal(fault == "Deferred" || committed ? 1 : 0, observer.Attempts);
            Assert.Equal(committed ? 1 : 0, observer.Commits);
            if (fault is "Unacknowledged" or "ReadFailed")
            {
                Assert.True(observer.SeparateReader);
                Assert.True(log.Includes(fault == "Unacknowledged" ? "Independent read: visible" : "Independent read: unknown"));
            }
            if (fault == "Deferred") Assert.True(log.Includes("Independent read: not observed"));
            if (fault == "PrepareFailed")
            {
                log.AssertOnlyIssuerWarning("issuance", nameof(IOException));
                Assert.False(log.Includes("Synthetic failure while preparing issuance."));
            }
            else if (fault is "Cancelled" or "Reject" or "Deferred" or "Lost" or "Unacknowledged" or "ReadFailed")
                Assert.False(log.Includes("Member authorization failed before commit"));
            if (fault is "Lost" or "ChangedRedirect" or "CodeExpiredBeforeResponse") Assert.True(log.Includes("callback delivery failed"));
            await using var after = Database(app);
            Assert.Equal(sessions, await after.AuthSessions.CountAsync());
            Assert.Equal(priorProofs + (committed ? 1 : 0), await after.Set<MemberConsentProof>().CountAsync());
            if (committed)
            {
                var policy = restricted ? await AssertEmptyEnrollmentAsync(after, request) : null;
                using var replay = await PostConsentAsync(browser, fields);
                Assert.Equal(Conflict, replay.StatusCode);
                Assert.False(replay.Headers.Contains("Location") || replay.Headers.Contains("Set-Cookie"));
                await AssertConfirmationCommittedAsync(app.Services, approval, code!);
                if (restricted)
                    Assert.Equivalent(policy, await AssertEmptyEnrollmentAsync(after, request), strict: true);
            }
            else
            {
                await AssertNoActivationAsync(after, request, head);
                if (restricted) Assert.False(await after.Set<MemberActionPolicyRecord>().AnyAsync());
                await using var scope = app.Services.CreateAsyncScope();
                var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
                Assert.True(await manager.FindByReferenceIdAsync(code!) is null, "A rolled-back code survived in the token cache.");
            }
            Assert.Equal(1, prepared);
        });

    // Simulate a driver losing the acknowledgement AFTER PostgreSQL committed,
    // then optionally make the first independent observation fail as well.
    private sealed class IssuerCommitObserver(string fault) : DbTransactionInterceptor, IDbCommandInterceptor
    {
        private DbContext? writer;
        private bool awaitingRead;
        internal int Attempts { get; private set; }
        internal int Commits { get; private set; }
        internal bool SeparateReader { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<MemberActivation>().Any())
            {
                Attempts++;
                writer = eventData.Context;
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (writer != null && eventData.Context == writer)
            {
                Commits++;
                if (fault is "Unacknowledged" or "ReadFailed")
                {
                    awaitingRead = true;
                    throw new IOException("Synthetic missing commit acknowledgement.");
                }
            }
            return Task.CompletedTask;
        }

        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (awaitingRead)
            {
                awaitingRead = false;
                SeparateReader = eventData.Context != writer && command.Transaction == null && cancellationToken.CanBeCanceled;
                if (fault == "ReadFailed") throw new IOException("Synthetic observation failure.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
