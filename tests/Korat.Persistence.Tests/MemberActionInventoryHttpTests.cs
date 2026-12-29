using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionInventoryBindsConfirmationToOriginalOpening() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var route = await ActionTransfer.CreateAsync(db, 'A');
            var pair = new HttpOutput(route, Guid.NewGuid());
            var activation = await db.Set<MemberActivation>().SingleAsync();
            await SetInventoryLifetimeAsync(db, activation);
            var second = HandleIntent(activation, 'B');
            await using (var opening = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "MemberResponseCoverages" ("Handle", "AttemptCount") VALUES ({second.Handle}, 0)
                    """);
                db.Add(second);
                await db.SaveChangesAsync();
                await opening.CommitAsync();
            }
            var other = pair with { Route = route with { Handle = second.Handle } };
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("local")));
            await route.ProgressAsync(db, "local", "invoked");
            await route.ProgressAsync(db, "local", "returned");
            await pair.ReserveAsync(db);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(other.Write));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(other.Confirm));
            // Same opening and timestamp, but the confirmation belongs to a different write.
            var unrelated = pair with { WriteId = Guid.NewGuid() };
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(unrelated.Write));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(unrelated.Confirm));
            var counts = new ActionInventory(route.Start.GrantId, Starts: 1, StartedStarts: 1,
                Outputs: 2, ReturnedOutputs: 1, PendingOutputs: 1, OpenHttp: 1,
                OldestOpenOutputAt: Now, HttpUnconfirmed: 1, OldestUnconfirmedHttpAt: Now,
                EditHeld: true, RemovalHeld: true, OpenStages: [new("http", "pending", 1, Now)]);
            await CheckAsync();
            await route.ProgressAsync(db, "http", "invoked");
            counts = counts with
            {
                PendingOutputs = 0, InvokedOutputs = 1, EditHeld = false, OpenStages = [new("http", "invoked", 1, Now)]
            };
            await CheckAsync();
            await route.ProgressAsync(db, "http", "returned");
            counts = counts with
            {
                InvokedOutputs = 0, OpenHttp = 0, OldestOpenOutputAt = null, HttpReturnedUnconfirmed = 1,
                ReturnedOutputs = 2, RemovalHeld = false, OpenStages = []
            };
            await CheckAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(pair.Confirm));
            counts = counts with
            {
                HttpConfirmed = 1, HttpReturnedUnconfirmed = 0, HttpUnconfirmed = 0, OldestUnconfirmedHttpAt = null
            };
            await CheckAsync();

            Task CheckAsync() => AssertActionInventoryAsync(db, route.Start.OrganizationId, activation.Id, counts);
        });

    [SkippableFact]
    public Task MemberActionInventoryKeepsUnconfirmedSkipSeparateFromUncertainOutput() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            foreach (var skip in new[] { true, false })
            {
                var route = await ActionTransfer.CreateAsync(db, skip ? 'A' : 'B');
                var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == route.Start.ActivationId);
                await SetInventoryLifetimeAsync(db, activation);
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(route.Output("local")));
                await route.ProgressAsync(db, "local", "invoked");
                await route.ProgressAsync(db, "local", "returned");
                await new HttpOutput(route, Guid.NewGuid()).ReserveAsync(db);
                await route.ProgressAsync(db, "http", skip ? "skipped" : "uncertain");
                var expected = new ActionInventory(route.Start.GrantId, Starts: 1, StartedStarts: 1,
                    Outputs: 2, ReturnedOutputs: 1, HttpUnconfirmed: 1, OldestUnconfirmedHttpAt: Now);
                await AssertActionInventoryAsync(db, route.Start.OrganizationId, activation.Id, skip
                    ? expected with { HttpSkipped = 1, SkippedOutputs = 1 }
                    : expected with { UncertainOutputs = 1, OpenHttp = 1, OldestOpenOutputAt = Now,
                        RemovalHeld = true, OpenStages = [new("http", "uncertain", 1, Now)] });
            }
        });
}
