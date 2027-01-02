using System.Globalization;
using System.Security.Claims;
using Korat.Cloud.Web.Auth;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed class OrganizationWorkProfileTests
{
    private const string Subject = "directory-record-z82";
    private const string Email = Subject + "@example.test";
    private const string OtherEmail = "other@example.test";

    private static async Task<WebApplication> StartAsync(bool matchesConfiguredEmail = false)
    {
        var builder = OrganizationSsoHost.CreateBuilder();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContextFactory<KoratDbContext>(options => options.UseInMemoryDatabase(database));
        var configuredEmail = matchesConfiguredEmail ? Email : OtherEmail;
        builder.Configuration["Bootstrap:AdminEmail"] = configuredEmail;
        var app = builder.Build();
        OrganizationSsoHost.Map(app);
        await app.StartAsync();
        Assert.Equal(configuredEmail, app.Services.GetRequiredService<IConfiguration>()["Bootstrap:AdminEmail"]);
        await using var db = await Factory(app).CreateDbContextAsync();
        Assert.True(db.Database.IsInMemory());
        Assert.False(await db.Users.AnyAsync());
        return app;
    }

    private static IDbContextFactory<KoratDbContext> Factory(WebApplication app) =>
        app.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();

    private static async Task<(User User, SpaceRecord Space)> ReadProfileAsync(WebApplication app)
    {
        await using var db = await Factory(app).CreateDbContextAsync();
        var user = await db.Users.SingleAsync();
        var space = await db.Spaces.SingleAsync();
        var login = await db.ExternalLogins.SingleAsync();
        Assert.Equal(user.Id, login.UserId);
        Assert.Equal(LoginProvider.KoratSso, login.Provider);
        Assert.True(login.EmailVerified);
        Assert.Equal(user.PrimaryEmail, login.EmailAtLink);
        Assert.False(user.IsAdmin);
        Assert.Equal(UserStatus.Active, user.Status);
        var ownerKey = user.Id.Value.ToString("N");
        Assert.Equal(ownerKey, space.OwnerUserId);
        Assert.True(space.IsDefault);
        var owner = await db.SpaceMembers.SingleAsync();
        Assert.Equal(space.Id, owner.SpaceId);
        Assert.Equal(ownerKey, owner.UserId);
        Assert.Equal(SpaceMemberRole.Owner, owner.Role);
        return (user, space);
    }

    private static void AssertNamedProfile(User user, SpaceRecord space, string expected)
    {
        Assert.Equal(expected, user.DisplayName);
        Assert.Equal(expected, space.DisplayName);
        Assert.DoesNotContain(Email, space.DisplayName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Subject, space.DisplayName, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardIdTokenNameSeedsProfileAndPersonalSpace(bool matchesConfiguredEmail)
    {
        await using var app = await StartAsync(matchesConfiguredEmail);
        const string name = "Анна Морено";
        // Standard OIDC 'name' is a raw ID-token claim, regardless of whether the handler maps 'unique_name'.
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null, new Claim("name", $"  {name}  "));
        Assert.Contains(CanonicalSigninHandler.SessionCookieName + "=", client.DefaultRequestHeaders.GetValues("Cookie").Single());

        var (user, space) = await ReadProfileAsync(app);
        Assert.Equal(Email, user.PrimaryEmail);
        Assert.Equal(matchesConfiguredEmail,
            user.PrimaryEmail == app.Services.GetRequiredService<IConfiguration>()["Bootstrap:AdminEmail"]);
        AssertNamedProfile(user, space, name);
        Assert.DoesNotContain($"  {name}", space.DisplayName);
    }

    [Theory]
    [InlineData("Standard Name")]
    [InlineData(Email)]
    public async Task SafeMappedNameTakesPrecedenceOverStandardName(string standardName)
    {
        await using var app = await StartAsync();
        const string mappedName = "Mapped Name";
        // 'unique_name' is mapped to ClaimTypes.Name by the real OIDC token handler.
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null,
            new Claim("name", standardName), new Claim("unique_name", mappedName));

        var (user, space) = await ReadProfileAsync(app);
        AssertNamedProfile(user, space, mappedName);
        Assert.DoesNotContain(standardName, space.DisplayName);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData(Email)]
    [InlineData("https://example.test/profile")]
    [InlineData("  DIRECTORY-RECORD-Z82  ")]
    public async Task UnsafeMappedNameFallsBackToUsableStandardName(string mappedName)
    {
        await using var app = await StartAsync();
        const string standardName = "Directory Name";
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null,
            new Claim("name", standardName), new Claim("unique_name", mappedName));

        var (user, space) = await ReadProfileAsync(app);
        AssertNamedProfile(user, space, standardName);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("unique_name")]
    public async Task ConflictingClaimsDoNotSeedAnAmbiguousName(string claimType)
    {
        await using var app = await StartAsync();
        const string first = "First Name";
        const string second = "Second Name";
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null,
            new Claim(claimType, first), new Claim(claimType, second));

        var (user, space) = await ReadProfileAsync(app);
        Assert.Null(user.DisplayName);
        AssertSafeGeneratedSpaceTitle(space.DisplayName, Subject);
        Assert.DoesNotContain(first, space.DisplayName);
        Assert.DoesNotContain(second, space.DisplayName);
    }

    [Fact]
    public async Task ConflictingMappedNamesFallBackToUnambiguousStandardName()
    {
        await using var app = await StartAsync();
        const string standardName = "Directory Name";
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null,
            new Claim("name", standardName), new Claim("unique_name", "First Name"), new Claim("unique_name", "Second Name"));

        var (user, space) = await ReadProfileAsync(app);
        AssertNamedProfile(user, space, standardName);
    }

    [Fact]
    public async Task ReturningOidcSigninPreservesChosenDisplayName()
    {
        await using var app = await StartAsync(matchesConfiguredEmail: true);
        using var first = await OrganizationSsoHost.SignInAsync(app, Subject, null, new Claim("unique_name", "Initial Name"));
        var (initialUser, initialSpace) = await ReadProfileAsync(app);
        Assert.Equal(Email, initialUser.PrimaryEmail);
        AssertNamedProfile(initialUser, initialSpace, "Initial Name");

        // Persist a chosen name using the same repository write used by the profile's user grain.
        const string chosenName = "Chosen Name";
        var repository = new EfMetadataRepository(Factory(app));
        await repository.UpdateUserDisplayNameAsync(initialUser.Id, chosenName);

        using var returning = await OrganizationSsoHost.SignInAsync(app, Subject, null, new Claim("name", "New Directory Name"));
        Assert.Contains(CanonicalSigninHandler.SessionCookieName + "=", returning.DefaultRequestHeaders.GetValues("Cookie").Single());
        var (user, space) = await ReadProfileAsync(app);
        Assert.Equal(initialUser.Id, user.Id);
        Assert.Equal(app.Services.GetRequiredService<IConfiguration>()["Bootstrap:AdminEmail"], user.PrimaryEmail);
        Assert.Equal(chosenName, user.DisplayName);
        Assert.Equal((initialSpace.Id, initialSpace.DisplayName), (space.Id, space.DisplayName));
    }

    public static TheoryData<string?, string, bool> UnsafeNames()
    {
        var cases = new TheoryData<string?, string, bool>();
        foreach (var name in new[]
                 {
                     null, "", "   ", Email, "another@example.test", Subject.ToUpperInvariant(),
                     "https://example.test/profile", "www.example.test", "urn:example:record",
                     "line\nbreak", "null\0character", "hidden\u202Enote", "line\u2028break", "para\u2029graph",
                     "aad65481-20df-4b78-a845-b7c05d18eade", "aad6548120df4b78a845b7c05d18eade",
                     "hidden\U000E0001note"
                 })
        {
            cases.Add(name, "name", false);
            if (name is not null)
                cases.Add(name, "unique_name", false);
        }
        cases.Add(null, "name", true);
        cases.Add(Email, "name", true);
        return cases;
    }

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public Task UnsafeOrMissingIdTokenNameDoesNotBecomePersonalSpaceTitle(string? candidate, string claimType, bool matchesConfiguredEmail)
        => AssertGeneratedTitleAsync(candidate, claimType, matchesConfiguredEmail);

    // xUnit truncates long string arguments. Keep the actual boundary visible in every test report.
    [Theory]
    [InlineData(81, "name")]
    [InlineData(81, "unique_name")]
    [InlineData(DisplayNameRules.MaxProfileDisplayNameLength + 1, "name")]
    [InlineData(DisplayNameRules.MaxProfileDisplayNameLength + 1, "unique_name")]
    [InlineData(DisplayNameRules.MaxLength + 1, "name")]
    [InlineData(DisplayNameRules.MaxLength + 1, "unique_name")]
    public Task LongDirectoryNameDoesNotBecomePersonalSpaceTitle(int length, string claimType)
        => AssertGeneratedTitleAsync(new string('X', length), claimType, matchesConfiguredEmail: false);

    private static async Task AssertGeneratedTitleAsync(string? candidate, string claimType, bool matchesConfiguredEmail)
    {
        await using var app = await StartAsync(matchesConfiguredEmail);
        Claim[] claims = candidate is null ? [] : [new Claim(claimType, candidate)];
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null, claims);

        var (user, space) = await ReadProfileAsync(app);
        Assert.Equal(Email, user.PrimaryEmail);
        Assert.Equal(matchesConfiguredEmail,
            user.PrimaryEmail == app.Services.GetRequiredService<IConfiguration>()["Bootstrap:AdminEmail"]);
        Assert.Null(user.DisplayName);
        var title = space.DisplayName;
        AssertSafeGeneratedSpaceTitle(title, Subject);
        if (!string.IsNullOrWhiteSpace(candidate))
            Assert.DoesNotContain(candidate.Trim(), title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FullLengthDirectoryNameIsPreserved()
    {
        await using var app = await StartAsync();
        var name = new string('И', 80);
        using var client = await OrganizationSsoHost.SignInAsync(app, Subject, null, new Claim("name", name));
        var (user, space) = await ReadProfileAsync(app);
        AssertNamedProfile(user, space, name);
    }

    [Theory]
    [InlineData("Member")]
    [InlineData("directory-record-z82")]
    public async Task MissingNameUsesTitleIndependentOfProviderSubject(string subject)
    {
        await using var app = await StartAsync();
        using var client = await OrganizationSsoHost.SignInAsync(app, subject);
        var (_, space) = await ReadProfileAsync(app);
        AssertSafeGeneratedSpaceTitle(space.DisplayName, subject);
    }

    private static void AssertSafeGeneratedSpaceTitle(string title, string subject)
    {
        Assert.Matches("^Korat · [0-9a-f]{8}$", title);
        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.InRange(title.Length, 1, DisplayNameRules.MaxLength);
        Assert.DoesNotContain("@", title);
        Assert.DoesNotContain(subject, title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("://", title);
        Assert.DoesNotContain(title, c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }
}
