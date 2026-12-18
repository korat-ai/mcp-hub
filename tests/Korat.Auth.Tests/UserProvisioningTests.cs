using Korat.Cloud.Web.Auth.Services;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public class UserProvisioningTests
{
    private static (UserProvisioningService svc, KoratDbContext db) Build()
    {
        var opts = new DbContextOptionsBuilder<KoratDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new KoratDbContext(opts);
        var svc = new UserProvisioningService(db, TimeProvider.System, NullLogger<UserProvisioningService>.Instance);
        return (svc, db);
    }

    [Fact]
    public async Task CreateUserWithDefaultSpaceAsync_CreatesUserSpaceAndOwnerMember()
    {
        // InMemory race-safety disclaimer: EF Core InMemory does not support raw SQL and
        // cannot serialise concurrent writes. This test exercises the happy-path atomicity
        // shape only. Production uses the Postgres branch.
        var (svc, db) = Build();

        var (user, space) = await svc.CreateUserWithDefaultSpaceAsync("u@x.io", "U", default);

        Assert.Equal(user.Id.Value.ToString("N"), space.OwnerUserId);
        Assert.True(space.IsDefault);
        Assert.True(await db.SpaceMembers.AnyAsync(m =>
            m.SpaceId == space.Id && m.UserId == user.Id.Value.ToString("N")));
    }

    [Fact]
    public async Task CreateUserWithDefaultSpaceAsync_SetsExpectedFields()
    {
        var (svc, db) = Build();

        var (user, space) = await svc.CreateUserWithDefaultSpaceAsync("alice@example.com", "Alice", default);

        Assert.Equal("alice@example.com", user.PrimaryEmail);
        Assert.Equal("Alice", user.DisplayName);
        Assert.Equal("Alice", space.DisplayName);
        Assert.True(space.IsDefault);
        Assert.Equal(user.Id.Value.ToString("N"), space.OwnerUserId);
    }

    [Theory]
    [InlineData("  Боб O’Райли  ", "Боб O’Райли")]
    [InlineData("Ana O'Connor", "Ana O'Connor")]
    [InlineData("李 明", "李 明")]
    [InlineData("Мария · فريق", "Мария · فريق")]
    [InlineData("default", "default")]
    [InlineData("Leo's space", "Leo's space")]
    public async Task NewSpaceUsesTheOriginalNameWithoutAddingWords(string supplied, string expected)
    {
        var (svc, db) = Build();
        var (user, space) = await svc.CreateUserWithDefaultSpaceAsync("person@example.test", supplied, default);
        Assert.Equal(supplied, user.DisplayName);
        Assert.Equal(expected, space.DisplayName);
        Assert.Equal(expected, (await db.Spaces.AsNoTracking().SingleAsync()).DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("person@example.test")]
    [InlineData(" ANOTHER@example.test ")]
    [InlineData("https://example.test")]
    [InlineData("www.example.test")]
    [InlineData("urn:test:123")]
    [InlineData("abc\n")]
    [InlineData("abc\u202Edef")]
    [InlineData("abc\U000E0001def")]
    [InlineData("58a5f50b-4172-4842-919e-328672d32df8")]
    public async Task UnusableNameGetsAnIndependentTitleWithoutChangingTheProfile(string? supplied)
    {
        var (svc, db) = Build();
        var (user, space) = await svc.CreateUserWithDefaultSpaceAsync("person@example.test", supplied, default);
        Assert.Equal(supplied, user.DisplayName);
        Assert.Matches("^Korat · [0-9a-f]{8}$", space.DisplayName);
        Assert.Equal(space.DisplayName, (await db.Spaces.AsNoTracking().SingleAsync()).DisplayName);
    }

    [Fact]
    public async Task CreateUserWithDefaultSpaceAsync_TwoUsers_GetDistinctSpaces()
    {
        var (svc, _) = Build();

        var (userA, spaceA) = await svc.CreateUserWithDefaultSpaceAsync("a@x.io", "A", default);
        var (userB, spaceB) = await svc.CreateUserWithDefaultSpaceAsync("b@x.io", "B", default);

        Assert.NotEqual(userA.Id, userB.Id);
        Assert.NotEqual(spaceA.Id, spaceB.Id);
        Assert.NotEqual(spaceA.OwnerUserId, spaceB.OwnerUserId);
    }
}
