using System.Data;
using System.Security.Claims;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using Token = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreToken;

namespace Korat.Cloud.Web.Oauth;

// Registered only with the opt-in issuer. The library still validates the
// request (including replay), redeems the input and generates both tokens.
internal sealed partial class MemberTokenExchange(
    OrganizationPublications publications, KoratDbContext db, IServiceScopeFactory scopes,
    IDbContextFactory<KoratDbContext> factory, RefreshTokenReuseDetector refusals,
    ILogger<MemberTokenExchange> logger) : IAsyncDisposable
{
    internal static OpenIddictServerHandlerDescriptor CaptureDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleTokenRequestContext>().UseScopedHandler<Capture>()
            .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();
    internal static OpenIddictServerHandlerDescriptor BeginDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessSignInContext>().UseScopedHandler<Begin>()
            .SetOrder(OpenIddictServerHandlers.RedeemTokenEntry.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();
    internal static OpenIddictServerHandlerDescriptor CommitDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessSignInContext>().UseScopedHandler<Commit>()
            .SetOrder(OpenIddictServerHandlers.AttachSignInParameters.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();
    internal static OpenIddictServerHandlerDescriptor GuardDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyTokenResponseContext>().UseScopedHandler<Guard>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyTokenResponseContext>.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom).Build();
    internal static OpenIddictServerHandlerDescriptor WriteDescriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyTokenResponseContext>().UseScopedHandler<Write>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ProcessJsonResponse<ApplyTokenResponseContext>.Descriptor.Order - 1)
            .SetType(OpenIddictServerHandlerType.Custom).Build();

    private static readonly OpenIddictServerHandlerDescriptor[] Required =
        [CaptureDescriptor, BeginDescriptor, CommitDescriptor, GuardDescriptor, WriteDescriptor];

    internal static void AddTo(OpenIddictServerBuilder options)
    {
        options.Services.AddScoped<MemberTokenExchange>();
        options.Services.AddSingleton<IStartupFilter, Cleanup>();
        options.Services.AddOptions<OpenIddictServerOptions>().Validate(CompletePipeline,
            "The token exchange requires the full reference token and response pipeline.");
        options.UseReferenceAccessTokens().UseReferenceRefreshTokens().SetRefreshTokenReuseLeeway(TimeSpan.Zero);
        foreach (var descriptor in Required) options.AddEventHandler(descriptor);
        if (!options.Services.Any(d => d.ServiceType == typeof(RefreshTokenReuseDetector)))
            options.AddEventHandler(RefreshTokenReuseDetector.Descriptor);
    }

    // Missing Begin would allow auto-commit. Missing Write would allow an
    // unchecked response. No later custom event may precede the JSON writer.
    private static bool CompletePipeline(OpenIddictServerOptions options)
    {
        var writer = OpenIddictServerAspNetCoreHandlers.ProcessJsonResponse<ApplyTokenResponseContext>.Descriptor;
        return options.UseReferenceAccessTokens && options.UseReferenceRefreshTokens &&
            options.RefreshTokenReuseLeeway == TimeSpan.Zero &&
            Required.All(d => options.Handlers.Count(h => h == d) == 1) && options.Handlers.Contains(writer) &&
            !options.Handlers.Any(h => h.ContextType == typeof(ApplyTokenResponseContext) &&
                h.Order >= WriteDescriptor.Order && h.Order <= writer.Order && h != WriteDescriptor && h != writer);
    }

    // A handler exception can bypass both ProcessError and TestServer's
    // response-completion callbacks, including normal request-scope disposal.
    private sealed class Cleanup : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, run) =>
            {
                try { await run(http); }
                finally
                {
                    if (http.Features.Get<MemberTokenExchange>() is { } exchange) await exchange.DisposeAsync();
                }
            });
            next(app);
        };
    }

    private sealed class Pending(ExchangeInput input, OpenIddictServerTransaction transaction, HttpContext http,
        ClaimsPrincipal principal, TimeProvider clock)
    {
        internal ExchangeInput Input { get; } = input;
        internal OpenIddictServerTransaction Transaction { get; } = transaction;
        internal HttpContext Http { get; } = http;
        internal ClaimsPrincipal Principal { get; } = principal;
        internal Dictionary<string, OpenIddictParameter> Request { get; } = new(transaction.Request!.GetParameters());
        internal ExchangeAuthority? Authority { get; set; }
        internal IDbContextTransaction? DbTransaction { get; set; }
        internal List<Token> Added { get; } = [];
        internal Output[] Outputs { get; set; } = [];
        internal Dictionary<string, OpenIddictParameter>? Response { get; set; }
        internal bool Attempted { get; set; }
        internal bool Committed { get; set; }
        internal bool Checked { get; set; }
        private DateTimeOffset last = input.IssuedAt;

        internal DateTimeOffset Check(BaseContext context)
        {
            var now = clock.GetUtcNow();
            if (context.Transaction != Transaction || Transaction.GetHttpRequest() != Http.Request ||
                context.CancellationToken.IsCancellationRequested || Http.RequestAborted.IsCancellationRequested ||
                Http.Response.HasStarted || Http.Response.Headers.ContainsKey("Location") ||
                Http.Response.StatusCode != StatusCodes.Status200OK || !Matches(Request, Transaction.Request) ||
                now < last || now >= Input.ExpiresAt || Authority is not null && now >= Authority.NotAfter ||
                Outputs.Any(t => now.UtcDateTime < t.Created || now.UtcDateTime >= t.Expires))
                throw new InvalidOperationException();
            return last = now;
        }

        internal static bool Matches(Dictionary<string, OpenIddictParameter>? expected, OpenIddictMessage? message) =>
            expected != null && message != null && message.GetParameters().Count == expected.Count &&
            expected.All(p => message.GetParameters().TryGetValue(p.Key, out var value) && value == p.Value);
    }

    private Pending? pending;

    private sealed class Capture(MemberTokenExchange exchange) : IOpenIddictServerHandler<HandleTokenRequestContext>
    {
        public async ValueTask HandleAsync(HandleTokenRequestContext context)
        {
            try
            {
                if (exchange.pending == null && context.Principal is { } principal &&
                    context.Options.Issuer is { } issuer && context.Transaction.GetHttpRequest() is { } request &&
                    ExchangeInput.Parse(principal, issuer, context.Request) is { } input)
                {
                    request.HttpContext.Features.Set(exchange);
                    request.HttpContext.Response.OnStarting(async () =>
                    {
                        if (exchange.pending == null) return;
                        await exchange.DenyAsync(context.Transaction);
                        throw new InvalidOperationException("Premature token response.");
                    });
                    exchange.pending = new(input, context.Transaction, request.HttpContext, principal, context.Options.TimeProvider!);
                    return;
                }
            }
            catch (Exception) { }
            await exchange.DenyAsync(context.Transaction);
            context.Reject(Errors.InvalidGrant);
        }
    }

    // Both handlers also run for authorization responses, which have their
    // own transaction. Do not touch those responses or unrelated grants.
    private sealed class Begin(MemberTokenExchange exchange) : IOpenIddictServerHandler<ProcessSignInContext>
    {
        public ValueTask HandleAsync(ProcessSignInContext context) => exchange.SignInAsync(context, begin: true);
    }

    private sealed class Commit(MemberTokenExchange exchange) : IOpenIddictServerHandler<ProcessSignInContext>
    {
        public ValueTask HandleAsync(ProcessSignInContext context) => exchange.SignInAsync(context, begin: false);
    }

    private async ValueTask SignInAsync(ProcessSignInContext context, bool begin)
    {
        if (context.EndpointType != OpenIddictServerEndpointType.Token) return;
        try
        {
            if (pending is not { } work || context.Principal != work.Principal || context.Response.Error != null ||
                db.ChangeTracker.HasChanges() || db.Database.CurrentTransaction != work.DbTransaction)
                throw new InvalidOperationException();
            var ct = work.Http.RequestAborted;
            work.Check(context);
            if (begin)
            {
                if (work.DbTransaction != null || work.Authority != null) throw new InvalidOperationException();
                work.DbTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                work.Authority = await publications.ReadExchangeAuthorityAsync(db, work.Input,
                    false, true, work.Check(context), ct) ?? throw new InvalidOperationException();
                work.Check(context);
                db.ChangeTracker.Tracked += TrackAdded;
                return;
            }

            if (work.DbTransaction == null || work.Authority == null || work.Attempted) throw new InvalidOperationException();
            work.Outputs = StageOutputs(work, context);
            work.Response = new(context.Response.GetParameters());
            if (await publications.ReadExchangeAuthorityAsync(db, work.Input, true, false, work.Check(context), ct) != work.Authority ||
                !await OutputsMatchAsync(db, work, ct) || !Pending.Matches(work.Response, context.Response))
                throw new InvalidOperationException();
            work.Check(context);
            work.Attempted = true;
            await work.DbTransaction.CommitAsync(ct);
            work.Committed = true;
            await CloseAsync(work);
        }
        catch (Exception)
        {
            await DenyAsync(context.Transaction);
            context.Response = new();
            context.Reject(Errors.InvalidGrant);
        }
    }

    private void TrackAdded(object? sender, EntityTrackedEventArgs args)
    {
        if (args.Entry is { State: EntityState.Added, Entity: Token token }) pending!.Added.Add(token);
    }

    private sealed class Guard(MemberTokenExchange exchange) : IOpenIddictServerHandler<ApplyTokenResponseContext>
    {
        public ValueTask HandleAsync(ApplyTokenResponseContext context) => exchange.ApplyAsync(context, write: false);
    }

    private sealed class Write(MemberTokenExchange exchange) : IOpenIddictServerHandler<ApplyTokenResponseContext>
    {
        public ValueTask HandleAsync(ApplyTokenResponseContext context) => exchange.ApplyAsync(context, write: true);
    }

    private async ValueTask ApplyAsync(ApplyTokenResponseContext context, bool write)
    {
        // Ordinary validation errors must still be normalized by OpenIddict.
        if (pending == null && context.Response.Error != null &&
            context.Response.GetParameters().Keys.All(k => k is Parameters.Error or Parameters.ErrorDescription or Parameters.ErrorUri))
            return;
        try
        {
            if (pending is not { Committed: true, Authority: not null } work || work.Checked != write ||
                !Pending.Matches(work.Response, context.Response)) throw new InvalidOperationException();
            work.Check(context);
            if (!write)
            {
                work.Checked = true;
                return;
            }

            // Last independent snapshot, after HTTP status selection and any
            // earlier response handlers. No OpenIddict or EF cache reads.
            await CheckCommittedAsync(work, context);
            if (!Pending.Matches(work.Response, context.Response)) throw new InvalidOperationException();
            work.Check(context);
            pending = null;
            return;
        }
        catch (Exception)
        {
            context.Response = new() { Error = Errors.InvalidGrant };
            var http = context.Transaction.GetHttpRequest()!.HttpContext;
            await DenyAsync(context.Transaction);
            if (http.Response.HasStarted)
            {
                http.Abort();
                context.HandleRequest();
                return;
            }
            http.Response.Headers.Remove("Location");
            if (write) http.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
    }

    private async Task CheckCommittedAsync(Pending work, ApplyTokenResponseContext context)
    {
        var ct = work.Http.RequestAborted;
        await using var scope = scopes.CreateAsyncScope();
        var read = scope.ServiceProvider.GetRequiredService<KoratDbContext>();
        var policy = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
        await using var tx = await read.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await read.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        if (await policy.ReadExchangeAuthorityAsync(read, work.Input, true, false, work.Check(context), ct) != work.Authority ||
            !await OutputsMatchAsync(read, work, ct)) throw new InvalidOperationException();
        await tx.CommitAsync(ct);
    }

    private async Task CloseAsync(Pending work)
    {
        db.ChangeTracker.Tracked -= TrackAdded;
        if (work.DbTransaction is not { } tx) return;
        work.DbTransaction = null;
        try
        {
            await using (tx)
                if (!work.Attempted) await tx.RollbackAsync(CancellationToken.None);
        }
        finally { db.ChangeTracker.Clear(); }
    }

    private async ValueTask DenyAsync(OpenIddictServerTransaction transaction)
    {
        var work = pending;
        pending = null;
        if (work != null)
        {
            try { await CloseAsync(work); }
            catch (Exception) { logger.LogWarning("Token exchange transaction disposal failed. Outcome unknown."); }
            if (work.Attempted) await RetireAsync(work);
        }
        if (work?.Input.Refresh ?? transaction.Request?.IsRefreshTokenGrantType() == true)
            await refusals.RefusePolicyAsync(transaction, work?.Input.ClientId);
    }

    // A library rejection goes through ApplyTokenResponse. An exception or
    // cancellation may leave dispatch altogether. Never commit on disposal.
    public ValueTask DisposeAsync() => pending is { } work ? DenyAsync(work.Transaction) : ValueTask.CompletedTask;
}
