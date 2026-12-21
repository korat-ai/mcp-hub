using System.Data;
using System.Text.Json;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Gateways.Admission;

internal sealed class PostgresWorkloadAuthority(IDbContextFactory<KoratDbContext> factory) : IWorkloadAuthority
{
    // Persist the complete pair so a valid grant cannot be recombined with another registration.
    private sealed record Approval(WorkloadRegistration Registration, WorkloadGrant Grant);
    private sealed record Entry(string Kind, string Id, long Generation, JsonElement Identity);

    public async Task<bool> IsCurrentAsync(WorkloadPartition partition, CancellationToken ct)
    {
        if (partition is not { PolicyRevision: > 0, Registration: { } registration, Grant: { } grant })
            return false;

        await using var db = await factory.CreateDbContextAsync(ct);
        var identity = await db.Database.SqlQuery<string>($"""
            SELECT e.identity::text AS "Value" FROM workload_authority.entries e
            JOIN workload_authority.policies p ON p.organization = e.organization AND p.revision = e.last_seen
            JOIN workload_authority.entries r ON r.organization = p.organization AND r.last_seen = p.revision
                AND r.kind = 'registration' AND r.id = {registration.Workload.ToString("D")}
                AND r.generation = {registration.CredentialGeneration} AND r.identity = e.identity->'Registration'
            WHERE e.organization = {registration.Organization.Value} AND e.kind = 'grant'
                AND e.id = {grant.Id.Value} AND e.generation = {grant.Generation}
                AND p.revision >= {partition.PolicyRevision}
            """).SingleOrDefaultAsync(ct);
        return identity is not null && JsonSerializer.Deserialize<Approval>(identity) == new Approval(registration, grant);
    }

    // Single trusted writer API. Bootstrap requires expectedRevision == 0. The head update
    // serializes competing full snapshots for this organization until all entries are checked.
    public async Task<bool> PublishAsync(WorkloadPolicy policy, long expectedRevision, CancellationToken ct = default)
    {
        if (policy is null || expectedRevision < 0 || policy.Revision <= expectedRevision || policy.Index() is not { } routes)
            return false;

        var entries = new List<Entry>(policy.Registrations.Length + routes.Count);
        foreach (var registration in policy.Registrations)
            if (!Add("registration", registration.Workload.ToString("D"), registration.CredentialGeneration, registration))
                return false;
        foreach (var route in routes.Values)
            if (!Add("grant", route.Grant.Id.Value, route.Grant.Generation, new Approval(route.Registration, route.Grant)))
                return false;

        var org = policy.Organization.Value;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var head = expectedRevision == 0
            ? await db.Database.ExecuteSqlAsync($"""
                INSERT INTO workload_authority.policies (organization, revision) VALUES ({org}, {policy.Revision})
                ON CONFLICT DO NOTHING
                """, ct)
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE workload_authority.policies SET revision = {policy.Revision}
                WHERE organization = {org} AND revision = {expectedRevision}
                """, ct);
        if (head != 1) return false;

        var updated = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workload_authority.entries AS old (organization, kind, id, generation, last_seen, identity)
            SELECT {org}, e."Kind", e."Id", e."Generation", {policy.Revision}, e."Identity"
            FROM jsonb_to_recordset({JsonSerializer.Serialize(entries)}::jsonb)
                AS e("Kind" text, "Id" text, "Generation" bigint, "Identity" jsonb)
            ON CONFLICT (organization, kind, id) DO UPDATE SET generation = excluded.generation,
                last_seen = excluded.last_seen, identity = excluded.identity
            WHERE excluded.generation > old.generation OR
                (old.last_seen = {expectedRevision} AND old.generation = excluded.generation AND old.identity = excluded.identity)
            """, ct);
        if (updated != entries.Count) return false;
        await tx.CommitAsync(ct);
        return true;

        bool Add<T>(string kind, string id, long generation, T value) where T : class
        {
            var identity = JsonSerializer.SerializeToElement(value);
            // JSON may replace malformed UTF-16. Never persist a different identity from the approved record.
            if (!Equals(identity.Deserialize<T>(), value)) return false;
            entries.Add(new(kind, id, generation, identity));
            return true;
        }
    }
}
