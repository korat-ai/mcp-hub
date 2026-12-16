using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orleans;

namespace Korat.Cloud.Mcp.Space;

internal sealed class MemberSessionInvalidation(
    IDbContextFactory<KoratDbContext> databases,
    Func<string, ISpaceMcpConsumerSessionsGrain> consumers,
    Func<string, ISpaceMcpAggregatorGrain> aggregators,
    Func<SessionId, CancellationToken, Task> terminateBackend)
{
    internal MemberSessionInvalidation(IDbContextFactory<KoratDbContext> databases,
        IClusterClient cluster, SessionTerminator terminator)
        : this(databases, key => cluster.GetGrain<ISpaceMcpConsumerSessionsGrain>(key),
            key => cluster.GetGrain<ISpaceMcpAggregatorGrain>(key),
            (id, ct) => terminator.TerminateSessionAsync(id, SessionCloseReason.Revoked, ct)) { }

    internal TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(3);

    internal sealed class Page(bool backend)
    {
        public bool Backend { get; } = backend;
        public int Inspected { get; internal set; }
        public int AggregatorAttempts { get; internal set; }
        public int AggregatorMatches { get; internal set; }
        public int BackendAttempts { get; internal set; }
        public int StoredTerminal { get; internal set; }
        public int SealedReceipts { get; internal set; }
        public int PendingPublisherStops { get; internal set; }
        public int ConfirmedPublisherStops { get; internal set; }
        public int PendingHttpStops { get; internal set; }
        public int ConfirmedHttpStops { get; internal set; }
        public int HttpWithoutRegisteredWork { get; internal set; }
        public int PendingResponses { get; internal set; }
        public int ReturnedResponses { get; internal set; }
        public int HandlesWithoutResponses { get; internal set; }
        public int UnknownResponses { get; internal set; }
        public int PendingReceivers { get; internal set; }
        public int BlockedReceivers { get; internal set; }
        public int DrainedReceivers { get; internal set; }
        public int UnknownReceivers { get; internal set; }
        public int ClosedRegistrations { get; internal set; }
        public int UnknownRegistrations { get; internal set; }
        public int HandlesWithoutTransfers { get; internal set; }
        public int SettledTransfers { get; internal set; }
        public int PendingTransfers { get; internal set; }
        public int UnknownTransfers { get; internal set; }
        public MemberOpeningRecovery.OpeningHistory? Openings { get; internal set; }
        public int Unknown { get; internal set; }
    }

    internal async Task<Page> ProcessAsync(MemberInvalidationProgress item, int limit,
        CancellationToken deadline, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(deadline, ct);
        var page = new Page(item.RegistryDone || item.BackendNext && !item.BackendDone);
        item.BackendNext = !page.Backend;
        try
        {
            var target = await TargetAsync(item, budget.Token);
            if (target is null)
            {
                page.Unknown++;
                item.RegistryDone = item.BackendDone = true;
            }
            else if (page.Backend)
                await BackendsAsync(item, target, limit, page, budget.Token);
            else
                await RegistryAsync(item, target, limit, page, budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            page.Unknown++;
            // Yield this phase for the rest of the pass. Retain its cursor so
            // repeated timeouts cannot make the other phase wait forever.
            if (page.Backend) item.BackendDone = true;
            else item.RegistryDone = true;
        }
        ct.ThrowIfCancellationRequested();
        return page;
    }

    private sealed record Target(MemberActivation Activation, MemberServiceRequest Request, string Consumer)
    {
        internal bool Matches(SpaceMcpBinding binding) =>
            binding.ConsumerId == Consumer && binding.SpaceId == Request.SpaceId &&
            binding.Member is { } pin && pin.ActivationId == Activation.Id &&
            pin.AuthorizationId == Activation.AuthorizationId && pin.GrantId == Activation.GrantId &&
            pin.AccountId == Activation.AccountId && pin.ApplicationId == Request.ApplicationId &&
            pin.ClientId == Request.ClientId && pin.SpaceId == Request.SpaceId &&
            pin.ServerId == Request.ServerId && pin.OwnerId == Request.OwnerId;
    }

    private async Task<Target?> TargetAsync(MemberInvalidationProgress item, CancellationToken ct)
    {
        // The queue selects work, never authority. Read the immutable grant,
        // employee and organization association anew on every turn.
        await using var db = await databases.CreateDbContextAsync(ct);
        // Losing the accepted assignment stops this path before a replacement
        // retires the original grant. Corroborate it in the same SQL snapshot.
        var closed = db.ClosedRecipientActivations().Where(id => id == item.ActivationId);
        var saved = await (from a in db.Set<MemberActivation>().AsNoTracking()
                           join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                           join g in db.Grants on a.GrantId equals g.Id
                           where a.Id == item.ActivationId && a.InvalidationCompletedAt == null &&
                               r.OrganizationId == item.OrganizationId && a.AccountId == r.EmployeeId &&
                               g.MemberActivationId == a.Id &&
                               ((a.RevokedAt != null && g.Status == GrantStatus.Revoked && g.RevokedAt != null) ||
                                   closed.Contains(a.Id)) &&
                               g.SpaceId == r.SpaceId && g.McpServerId == r.ServerId
                           select new { Activation = a, Request = r, g.ConsumerId, g.ApprovedByUserId })
            .SingleOrDefaultAsync(ct);
        if (saved is null || saved.ApprovedByUserId != saved.Request.OwnerId.ToString("N") ||
            saved.ConsumerId != SpaceMcpConsumerIdentity.DeriveOAuth(saved.Request.ClientId,
                new UserId(saved.Activation.AccountId), new SpaceId(saved.Request.SpaceId)).Value)
            return null;
        return new(saved.Activation, saved.Request, saved.ConsumerId);
    }

    private async Task RegistryAsync(MemberInvalidationProgress item, Target target,
        int limit, Page page, CancellationToken ct)
    {
        var cursor = item.RegistryGeneration is { } generation
            ? new ConsumerSessionCursor(generation, item.RegistryAfter, item.RegistryThrough)
            : null;
        ConsumerSessionPage sessions;
        try
        {
            sessions = await consumers(target.Consumer).ReadPageAsync(cursor, limit).WaitAsync(OperationTimeout, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            page.Unknown++;
            item.RegistryDone = true; // retry this cursor after the pass
            return;
        }

        if (sessions.Generation != item.RegistryGeneration)
        {
            // An index activation can disappear independently of a backend.
            // Yield after this page on generation churn and keep its new cursor.
            if (cursor is not null) { item.RegistryDone = true; page.Unknown++; }
            item.RegistryAfter = 0;
        }
        item.RegistryGeneration = sessions.Generation;
        item.RegistryThrough = sessions.Through;
        foreach (var entry in sessions.Entries)
        {
            ct.ThrowIfCancellationRequested();
            page.Inspected++;
            try
            {
                var grain = aggregators(entry.SessionId);
                var binding = await grain.GetBindingAsync().WaitAsync(OperationTimeout, ct);
                if (binding is null) page.Unknown++;
                else if (target.Matches(binding))
                {
                    ct.ThrowIfCancellationRequested();
                    page.AggregatorAttempts++;
                    // The grain compares the full pin again in the same turn
                    // as teardown. This result says nothing about remote disposal.
                    if (await grain.TerminateMemberAsync(binding.Member!).WaitAsync(OperationTimeout, ct))
                        page.AggregatorMatches++;
                    else page.Unknown++;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { page.Unknown++; }
            finally { item.RegistryAfter = entry.Position; }
            ct.ThrowIfCancellationRequested();
        }
        if (sessions.HasMore) return;
        item.RegistryDone = true;
        item.RegistryGeneration = null;
        item.RegistryAfter = item.RegistryThrough = 0;
    }

    private async Task BackendsAsync(MemberInvalidationProgress item, Target target,
        int limit, Page page, CancellationToken ct)
    {
        // Session scans always have an upper bound before their first seek.
        // A position without that bound belongs to the subsequent reservation
        // scan. It must never be used as a Sessions key.
        if (item.BackendThrough is null && item.BackendAfter is not null)
        {
            await OpeningsAsync(item, target, limit, page, ct);
            return;
        }
        await using var db = await databases.CreateDbContextAsync(ct);
        // Older sessions may predate reservations. Seek by the original
        // grant alone so a conflicting address is visible and stays pending.
        IQueryable<SessionRecord> ForGrant(IQueryable<SessionRecord> rows) =>
            rows.AsNoTracking().Where(s => s.GrantId == target.Activation.GrantId);
        item.BackendThrough ??= await ForGrant(db.Sessions).OrderByDescending(s => s.Id)
            .Select(s => s.Id).FirstOrDefaultAsync(ct);
        if (item.BackendThrough is not { } through)
        {
            await FinishSessionsAsync(db, item, target, page, ct);
            return;
        }

        // Seek in the same PostgreSQL collation as ORDER BY and the index.
        var range = item.BackendAfter is { } after
            ? db.Sessions.FromSql($"""SELECT * FROM "Sessions" WHERE "Id" > {after} AND "Id" <= {through}""")
            : db.Sessions.FromSql($"""SELECT * FROM "Sessions" WHERE "Id" <= {through}""");
        var rows = await (from s in ForGrant(range).OrderBy(s => s.Id).Take(limit + 1)
                          join child in db.Set<MemberBackendIntent>() on s.Id equals child.SessionId into children
                          from b in children.DefaultIfEmpty()
                          join parent in db.Set<MemberHandleIntent>() on b.Handle equals parent.Handle into parents
                          from h in parents.DefaultIfEmpty()
                          join receipt in db.Set<MemberSessionReceipt>() on s.Id equals receipt.SessionId into receipts
                          from r in receipts.DefaultIfEmpty()
                          orderby s.Id
                          select new { Session = s, Backend = b, Handle = h, Sealed = (bool?)r.Sealed })
            .AsNoTracking().ToArrayAsync(ct);
        // Resolve historical publication data once per page, only for
        // reservations. A legacy session has no historical pin to verify.
        var original = rows.Take(limit).Any(e => e.Backend != null)
            ? await MemberOpeningRecovery.ReadTargetAsync(db, item.OrganizationId, item.ActivationId,
                target.Activation.GrantId, ct) : null;
        foreach (var entry in rows.Take(limit))
        {
            ct.ThrowIfCancellationRequested();
            page.Inspected++;
            var row = entry.Session;
            if (row.ConsumerId != target.Consumer || row.SpaceId != target.Request.SpaceId ||
                row.McpServerId != target.Request.ServerId ||
                entry.Backend is { } backend && (entry.Handle is not { } handle ||
                    original?.Verify(handle, backend) is null ||
                    !MemberOpeningRecovery.MatchesAdmission(row, backend, entry.Sealed)))
            {
                page.Unknown++;
                item.BackendAfter = row.Id;
            }
            else if (row.Status is SessionStatus.Closed or SessionStatus.Failed)
            {
                page.StoredTerminal++;
                item.BackendAfter = row.Id;
            }
            else
            {
                page.BackendAttempts++;
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                operation.CancelAfter(OperationTimeout);
                try { await terminateBackend(new SessionId(row.Id), operation.Token).WaitAsync(operation.Token); }
                catch (Exception) when (!ct.IsCancellationRequested) { page.Unknown++; }
                finally { item.BackendAfter = row.Id; }
            }
            ct.ThrowIfCancellationRequested();
        }
        if (rows.Length > limit) return;
        await FinishSessionsAsync(db, item, target, page, ct);
    }

    private static async Task FinishSessionsAsync(KoratDbContext db, MemberInvalidationProgress item,
        Target target, Page page, CancellationToken ct)
    {
        // Finish the seek before measuring the grant. A slow count must
        // leave a resumable opening scan, even on repeated page deadlines.
        item.BackendThrough = null;
        item.BackendAfter = "";
        page.Openings = MemberOpeningRecovery.OpeningHistory.Unknown;
        MemberOpeningRecovery.OpeningSummary summary;
        try
        {
            summary = await MemberOpeningRecovery.InspectOpeningsAsync(db, item.OrganizationId,
                item.ActivationId, target.Activation.GrantId, ct);
        }
        catch (Exception ex) when (ex.GetBaseException() is TimeoutException or
            PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
        {
            // A database deadline can precede the page budget. A caller
            // cancellation still abandons the checkpoint in ProcessAsync.
            page.Unknown++;
            return;
        }
        page.Openings = summary.History;
        item.BackendAfter = summary.HasHandles ? "" : null;
        item.BackendDone = !summary.HasHandles;
    }

    private async Task OpeningsAsync(MemberInvalidationProgress item, Target target,
        int limit, Page page, CancellationToken ct)
    {
        var recovered = await new MemberOpeningRecovery(databases).SealMissingAsync(
            item, target.Activation.GrantId, limit, ct);
        if (recovered is null)
        {
            page.Unknown++;
            item.BackendAfter = null;
            item.BackendDone = true;
            return;
        }

        page.Inspected = recovered.Items.Count + recovered.Skipped;
        page.SealedReceipts = recovered.Sealed;
        page.PendingPublisherStops = recovered.Items.Count(i => i.LocalStop == MemberOpeningRecovery.PublisherStop.Pending);
        page.ConfirmedPublisherStops = recovered.Items.Count(i => i.LocalStop == MemberOpeningRecovery.PublisherStop.Confirmed);
        page.PendingHttpStops = recovered.Items.Count(i => i.LocalHttpStop == MemberOpeningRecovery.HttpStop.Pending);
        page.ConfirmedHttpStops = recovered.Items.Count(i => i.LocalHttpStop == MemberOpeningRecovery.HttpStop.Confirmed);
        page.HttpWithoutRegisteredWork = recovered.Items.Count(i =>
            i.LocalHttpStop == MemberOpeningRecovery.HttpStop.NoRegisteredWork);
        // A terminal row and sealed receipt do not confirm transport shutdown.
        // Handles without a backend still have their own obligation below.
        page.Unknown += recovered.Skipped + recovered.Items.Count(i => i.PendingChild);
        // The transaction is over before any peer wait. One lost registry
        // entry can have many children, or none at all. Only the original
        // binding can accept the conditional close.
        foreach (var group in recovered.Items.GroupBy(i => i.Handle))
        {
            ct.ThrowIfCancellationRequested();
            // One handle can own many backends. Count each handle on this
            // page once, independently of the transport and aggregator.
            if (group.First().Registration == MemberOpeningRecovery.RegistrationHistory.Closed)
                page.ClosedRegistrations++;
            else page.UnknownRegistrations++;
            switch (group.First().Receiver)
            {
                case MemberOpeningRecovery.ReceiverHistory.Blocked: page.BlockedReceivers++; break;
                case MemberOpeningRecovery.ReceiverHistory.Drained: page.DrainedReceivers++; break;
                case MemberOpeningRecovery.ReceiverHistory.Started:
                case MemberOpeningRecovery.ReceiverHistory.Planned: page.PendingReceivers++; break;
                default: page.UnknownReceivers++; break;
            }
            switch (group.First().Transfers)
            {
                case MemberOpeningRecovery.TransferHistory.NoTransfers: page.HandlesWithoutTransfers++; break;
                case MemberOpeningRecovery.TransferHistory.AllSettled: page.SettledTransfers++; break;
                case MemberOpeningRecovery.TransferHistory.Pending: page.PendingTransfers++; break;
                default: page.UnknownTransfers++; break;
            }
            switch (group.First().ResponseWrites)
            {
                case MemberOpeningRecovery.ResponseHistory.AllReturned: page.ReturnedResponses++; break;
                case MemberOpeningRecovery.ResponseHistory.NoWrites: page.HandlesWithoutResponses++; break;
                case MemberOpeningRecovery.ResponseHistory.Pending: page.PendingResponses++; break;
                default: page.UnknownResponses++; page.Unknown++; break;
            }
            page.AggregatorAttempts++;
            try
            {
                if (await aggregators(group.Key).TerminateMemberAsync(group.First().Pin)
                    .WaitAsync(OperationTimeout, ct))
                    page.AggregatorMatches++;
                else page.Unknown++;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { page.Unknown++; }
            finally { item.BackendAfter = group.Last().Checkpoint; }
            ct.ThrowIfCancellationRequested();
        }
        item.BackendAfter = recovered.Checkpoint;
        item.BackendDone = item.BackendAfter is null;
    }
}
