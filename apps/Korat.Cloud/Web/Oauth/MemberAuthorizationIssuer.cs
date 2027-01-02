using System.Data;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Korat.Cloud.Web.Oauth;

// Opt-in composition only. The request scope owns both the OpenIddict EF store
// and the activation transaction. Never wrap this sign-in in a retry strategy.
internal sealed class MemberAuthorizationIssuer(
    OrganizationPublications publications, KoratDbContext db, IDbContextFactory<KoratDbContext> factory,
    IOpenIddictTokenManager tokens, ILogger<MemberAuthorizationIssuer> logger, MemberConfirmationCommands confirm)
{
    internal static OpenIddictServerHandlerDescriptor CommitDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessSignInContext>()
            .UseScopedHandler<Commit>()
            .SetOrder(OpenIddictServerHandlers.AttachSignInParameters.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();

    internal static OpenIddictServerHandlerDescriptor GuardDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyAuthorizationResponseContext>()
            .UseScopedHandler<RequireCommit>()
            .SetOrder(OpenIddictServerHandlers.Authentication.AttachIssuer.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();

    internal static void AddTo(OpenIddictServerBuilder options)
    {
        options.Services.AddMemberConfirmationCommands();
        options.Services.AddScoped<MemberAuthorizationIssuer>();
        options.AddEventHandler(CommitDescriptor);
        options.AddEventHandler(GuardDescriptor);
        MemberTokenExchange.AddTo(options);
    }

    private sealed class Pending(HttpContext http, MemberActivationCommand command,
        StagedMemberActivation stage, IDbContextTransaction transaction)
    {
        internal HttpContext Http { get; } = http;
        internal MemberActivationCommand Command { get; } = command;
        internal StagedMemberActivation Stage { get; } = stage;
        internal IDbContextTransaction Transaction { get; } = transaction;
        internal string? AttemptedTokenId { get; set; }
        internal string? CommittedCode { get; set; }
        internal bool ResponseChecked { get; set; }
        internal DateTime CodeCreatedUtc { get; set; }
        internal DateTime CodeExpiresUtc { get; set; }

        // The code may have a much shorter lifetime than the form or grant.
        // A database wait can cross any of these deadlines.
        internal bool IsCurrent(DateTimeOffset now) =>
            CodeCreatedUtc <= now.UtcDateTime && now.UtcDateTime < CodeExpiresUtc &&
            now < Command.Consent.ExpiresAt && now < Stage.Activation.ExpiresAt &&
            now < Stage.Activation.PathExpiresAt;
    }

    private Pending? pending;

    internal IResult Issue(SharingActor caller, MemberActivationCommand command) => new SignIn(this, caller, command);

    private sealed class SignIn(MemberAuthorizationIssuer issuer, SharingActor caller, MemberActivationCommand command)
        : IResult
    {
        public Task ExecuteAsync(HttpContext context) => issuer.ExecuteAsync(context, caller, command);
    }

    private async Task ExecuteAsync(HttpContext http, SharingActor caller, MemberActivationCommand command)
    {
        var ct = http.RequestAborted;
        string? operation = null;
        try
        {
            if (pending != null || http.RequestServices.GetRequiredService<MemberAuthorizationIssuer>() != this ||
                !HttpMethods.IsPost(http.Request.Method) || http.Request.QueryString.HasValue ||
                !Matches(http.GetOpenIddictServerRequest(), command.Consent, caller.Identity.User.Value) ||
                MemberConsentWorkflow.RequestDigest(await http.Request.ReadFormAsync(ct)) != command.Consent.RequestDigest ||
                db.ChangeTracker.HasChanges())
                throw new SharingRejected(SharingFailure.Conflict);

            // Never hold a database lock across a silo call. A concurrent withdrawal
            // or confirmation can still win, so pin the decision again in this scope.
            operation = "confirmation";
            var plan = await confirm(MemberConfirmation.From(caller, command), ct)
                ?? throw new SharingRejected(SharingFailure.Conflict);
            operation = "issuance";
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var stage = await publications.StageMemberActivationAsync(db, caller, command, plan, ct);
            await db.SaveChangesAsync(ct);
            pending = new(http, command, stage, tx);
            await http.SignInAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme, stage.Principal);
            if (!pending.ResponseChecked) throw new SharingRejected(SharingFailure.Conflict);
        }
        catch (Exception error)
        {
            // Dispose the transaction before looking for an ambiguous commit.
            // Never forward an exception, protocol error or prepared redirect.
            if (pending is { CommittedCode: not null })
                logger.LogWarning("Member authorization committed but callback delivery failed.");
            else if (pending is { AttemptedTokenId: not null } work)
                await ObserveOutcomeAsync(work);
            else if (operation is not null && error is not SharingRejected &&
                     !ct.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
                logger.LogWarning("Member authorization failed before commit during {Operation} ({FailureType}).",
                    operation, error.GetType().Name);
            db.ChangeTracker.Clear();
            if (http.Response.HasStarted)
            {
                http.Abort();
                return;
            }
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            if (!ct.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.ContentType = "text/html; charset=utf-8";
                await http.Response.WriteAsync(MemberConsentPage.CheckConnection(http), ct);
            }
        }
        finally
        {
            pending = null;
        }
    }

    private static bool Matches(OpenIddictRequest? request, MemberConsentCommand consent, Guid account) =>
        request is not null && MemberConsentWorkflow.CanActivate(request) && consent.Request is { } intent &&
        consent.Proof is { } proof && MemberConsentWorkflow.ProofFor(request, account, consent.ApplicationId) == proof &&
        request.ClientId == consent.ClientId && MemberRequestCallback.Digest(request.RedirectUri!) == intent.RedirectDigest &&
        request.GetResources().SequenceEqual([intent.Resource]) &&
        request.HasScope(KoratOAuthConstants.McpScope) && request.HasScope(Scopes.OfflineAccess) == intent.OfflineAccess &&
        request.GetScopes().Length == (intent.OfflineAccess ? 2 : 1);

    private sealed class Commit(MemberAuthorizationIssuer issuer) : IOpenIddictServerHandler<ProcessSignInContext>
    {
        public ValueTask HandleAsync(ProcessSignInContext context) =>
            issuer.pending is { } work ? issuer.CommitAsync(work, context) : ValueTask.CompletedTask;
    }

    private async ValueTask CommitAsync(Pending work, ProcessSignInContext context)
    {
        var http = work.Http;
        var ct = http.RequestAborted;
        if (context.Transaction.GetHttpRequest() != http.Request || db.Database.CurrentTransaction != work.Transaction ||
            work.AttemptedTokenId != null || !Matches(context.Request, work.Command.Consent, work.Stage.Activation.AccountId) ||
            !context.GenerateAuthorizationCode || context.Response.Error != null ||
            context.Response.Code is not { Length: > 0 } code || code != context.AuthorizationCode ||
            await tokens.FindByReferenceIdAsync(code, ct) is not OpenIddictEntityFrameworkCoreToken token ||
            token.Id is null || string.IsNullOrEmpty(token.ReferenceId) || string.IsNullOrEmpty(token.Payload) ||
            token.CreationDate is not { } created || token.ExpirationDate is not { } expires ||
            db.Entry(token).State != EntityState.Unchanged ||
            !await LinkedCode(db, work, token.Id).AnyAsync(t =>
                t.ReferenceId == token.ReferenceId && t.Payload == token.Payload &&
                t.CreationDate == created && t.ExpirationDate == expires, ct))
            throw new SharingRejected(SharingFailure.Conflict);

        work.CodeCreatedUtc = created;
        work.CodeExpiresUtc = expires;
        await work.Stage.ValidateAsync(ct);
        if (!work.IsCurrent(context.Options.TimeProvider!.GetUtcNow()) ||
            http.Response.HasStarted || http.Response.Headers.ContainsKey("Location"))
            throw new SharingRejected(SharingFailure.Conflict);
        ct.ThrowIfCancellationRequested();
        work.AttemptedTokenId = token.Id;
        await work.Transaction.CommitAsync(ct);
        work.CommittedCode = code;
        work.Stage.Mirror();
    }

    private static IQueryable<OpenIddictEntityFrameworkCoreToken> LinkedCode(KoratDbContext read, Pending work, string id)
    {
        var activation = work.Stage.Activation;
        var subject = activation.AccountId.ToString("N");
        return from t in read.Set<OpenIddictEntityFrameworkCoreToken>().AsNoTracking()
               join a in read.Set<MemberActivation>() on EF.Property<string>(t, "AuthorizationId") equals a.AuthorizationId
               where a.Id == activation.Id && a.RequestId == work.Command.RequestId &&
                     a.ApprovedVersion == work.Command.ApprovedVersion && a.AuthorizationId == activation.AuthorizationId &&
                     t.Id == id && t.Subject == subject && t.Status == Statuses.Valid &&
                     t.Type == TokenTypeIdentifiers.Private.AuthorizationCode && t.RedemptionDate == null &&
                     EF.Property<string>(t, "ApplicationId") == work.Command.Consent.ApplicationId
               select t;
    }

    // A fresh reader can establish visibility, never permission to retry. A
    // negative observation may be too early, so do not report it as rollback.
    private async Task ObserveOutcomeAsync(Pending work)
    {
        string outcome;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var read = await factory.CreateDbContextAsync(budget.Token);
            outcome = await LinkedCode(read, work, work.AttemptedTokenId!).AnyAsync(budget.Token)
                ? "visible" : "not observed";
        }
        catch (Exception) { outcome = "unknown"; }
        logger.LogWarning("Member authorization commit was not acknowledged. Independent read: {Outcome}.", outcome);
    }

    // Independent of the commit handler. Also blocks an OpenIddict rejection
    // that bypassed sign-in processing and would otherwise redirect an error.
    private sealed class RequireCommit(MemberAuthorizationIssuer issuer)
        : IOpenIddictServerHandler<ApplyAuthorizationResponseContext>
    {
        public ValueTask HandleAsync(ApplyAuthorizationResponseContext context)
        {
            if (issuer.pending is not { } work) return ValueTask.CompletedTask;
            if (context.Transaction.GetHttpRequest() != work.Http.Request || work.Http.RequestAborted.IsCancellationRequested ||
                work.CommittedCode is null || work.CommittedCode != context.Response.Code || context.Response.Error != null ||
                !work.IsCurrent(context.Options.TimeProvider!.GetUtcNow()) ||
                context.RedirectUri != work.Http.Request.Form["redirect_uri"] || context.ResponseMode != ResponseModes.Query ||
                context.Response.State != work.Http.Request.Form["state"] ||
                context.Response.GetParameters().Keys.Any(key => key is not ("code" or "state" or "iss")))
                throw new SharingRejected(SharingFailure.Conflict);
            work.ResponseChecked = true;
            return ValueTask.CompletedTask;
        }
    }
}
