using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Domain.Tests.Organizations;

public sealed class OrganizationDirectoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Issuer = "https://sso.example.test";
    private readonly DirectorySource _source = new(OrganizationId.New(), Guid.NewGuid());
    private readonly LinkedIdentity _admin = new(UserId.New(), Issuer, "admin");
    private readonly LinkedIdentity _person = new(UserId.New(), Issuer, "person");
    private readonly Guid _parent = Guid.NewGuid(), _child = Guid.NewGuid(), _group = Guid.NewGuid();

    private OrganizationDirectory New(DirectorySource source) =>
        OrganizationDirectory.Create(new(source, Issuer, TimeSpan.FromMinutes(10)), _admin);

    private DirectoryPerson Person => new("id1", _person, _child, [_group], true);
    private ReconcileDirectory Snapshot(long revision, DirectorySource? source = null)
    {
        var directory = source ?? _source;
        var org = directory.Organization;
        return new(directory, revision, Now, [new(org, _parent, null), new(org, _child, _parent)],
            [new(org, _group, "engineers")], [new(directory, revision, 1, 1, [Person])]);
    }

    private ReconcileDirectory People(long revision, params DirectoryPerson[] people) =>
        Snapshot(revision) with { Pages = [new(_source, revision, 1, 1, [.. people])] };

    [Fact]
    public void ContinuousMembershipKeepsTheCurrentAdministrationEpochAcrossDirectoryRefreshes()
    {
        var directory = New(_source).Apply(Snapshot(1), Now);
        var actor = directory.SignIn(_admin, Now)!;
        var employee = directory.SignIn(_person, Now)!;
        var appoint = new SetAdministrator(actor, employee.User, employee.Generation, true);
        var promoted = directory.Apply(appoint, Now);
        var epoch = promoted.Resolve(employee, Now)!.AdministrationEpoch;
        Assert.True(epoch > 0);
        var refreshed = promoted.Apply(Snapshot(2), Now);
        Assert.True(refreshed.Resolve(employee, Now)!.Administrator);
        Assert.Equal(epoch, refreshed.Resolve(employee, Now)!.AdministrationEpoch);
        var demoted = refreshed.Apply(appoint with { Enabled = false }, Now);
        var reappointed = demoted.Apply(appoint, Now).Apply(Snapshot(3), Now);
        Assert.True(reappointed.Resolve(employee, Now)!.AdministrationEpoch > epoch);
    }

    [Fact]
    public void CurrentUntilMatchesTheExclusiveFreshnessBoundaryOfResolve()
    {
        var directory = New(_source).Apply(Snapshot(1), Now);
        var member = directory.SignIn(_person, Now)!;
        var local = directory.SignIn(_admin, Now)!;
        var expiry = Now.AddMinutes(10);
        Assert.Equal(DateTimeOffset.MaxValue, directory.CurrentUntil(local, expiry));
        Assert.Equal(expiry, directory.CurrentUntil(member, Now));
        Assert.Equal(expiry, directory.CurrentUntil(member, expiry.AddTicks(-1)));
        Assert.NotNull(directory.Resolve(member, expiry.AddTicks(-1)));
        Assert.Null(directory.Resolve(member, expiry));
        Assert.Null(directory.CurrentUntil(member, expiry));
        Assert.Null(directory.CurrentUntil(member, Now.AddTicks(-1)));
        Assert.Null(directory.CurrentUntil(member with { Generation = member.Generation + 1 }, Now));
        Assert.Null(directory.Apply(new SuspendDirectoryObject(_source, 2, "id1"), Now).CurrentUntil(member, Now));

        var longLived = OrganizationDirectory.Create(new(_source, Issuer, TimeSpan.MaxValue), _admin)
            .Apply(Snapshot(1), Now);
        Assert.Equal(DateTimeOffset.MaxValue, longLived.CurrentUntil(longLived.SignIn(_person, Now)!, Now));
    }

    [Fact]
    public void SamePersonAndGroupInTwoOrganizations_SuspensionAndStaleReactivationAreScoped()
    {
        var other = new DirectorySource(OrganizationId.New(), Guid.NewGuid());
        var a = New(_source).Apply(Snapshot(1), Now);
        var b = New(other).Apply(Snapshot(1, other), Now);
        var session = a.SignIn(_person, Now)!;
        var otherSession = b.SignIn(_person, Now)!;
        Assert.Null(a.Resolve(otherSession, Now));
        Assert.Null(a.SignIn(_person with { Issuer = Issuer + "/" }, Now));
        Assert.Null(a.SignIn(_person with { Subject = "admin" }, Now));
        Assert.False(a.Resolve(session, Now)!.Administrator);
        Assert.Throws<ArgumentException>(() => a.Apply(Snapshot(2, other), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(new SuspendDirectoryObject(other, 3, "id1"), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(new SuspendDirectoryObject(
            _source with { Connector = other.Connector }, 3, "id1"), Now));
        var deny = new SuspendDirectoryObject(_source, 3, "id1");
        var suspended = a.Apply(deny, Now);
        Assert.Same(suspended, suspended.Apply(deny, Now));
        Assert.Null(suspended.Resolve(session, Now));
        Assert.Null(suspended.Apply(Snapshot(2), Now).SignIn(_person, Now));
        Assert.Null(suspended.Apply(Snapshot(3), Now).SignIn(_person, Now));
        Assert.NotNull(b.Resolve(otherSession, Now));
        var rejoined = suspended.Apply(Snapshot(4), Now);
        Assert.Null(rejoined.Resolve(session, Now));
        Assert.NotEqual(session.Generation, rejoined.SignIn(_person, Now)!.Generation);
        Assert.Same(rejoined, rejoined.Apply(deny, Now));
    }

    [Fact]
    public void LateSuspensionBreaksContinuityOnceWithoutUndoingNewerActivation()
    {
        var original = New(_source).Apply(Snapshot(1), Now);
        var session = original.SignIn(_person, Now)!;
        var admin = original.SignIn(_admin, Now)!;
        original = original.Apply(new SetAdministrator(admin, session.User, session.Generation, true), Now);
        var initial = original.Resolve(session, Now)!;
        var deny = new SuspendDirectoryObject(_source, 2, "id1");
        var continuous = original.Apply(Snapshot(3), Now);
        Assert.True(continuous.Resolve(session, Now)!.Administrator);

        foreach (var rejoined in new[] { original.Apply(deny, Now).Apply(Snapshot(3), Now), continuous.Apply(deny, Now) })
        {
            Assert.Null(rejoined.Resolve(session, Now));
            var fresh = rejoined.SignIn(_person, Now)!;
            var member = rejoined.Resolve(fresh, Now)!;
            Assert.False(member.Administrator);
            Assert.NotEqual(initial.DepartmentGeneration, member.DepartmentGeneration);
            Assert.NotEqual(initial.GroupGenerations[_group], member.GroupGenerations[_group]);
            Assert.Equal(initial.Department, member.Department);
            var promoted = rejoined.Apply(new SetAdministrator(admin, fresh.User, fresh.Generation, true), Now)
                .Apply(Snapshot(4), Now);
            Assert.Same(promoted, promoted.Apply(deny, Now));
            Assert.True(promoted.Resolve(fresh, Now)!.Administrator);
        }
        var firstSeenLater = New(_source).Apply(Snapshot(3), Now);
        Assert.Same(firstSeenLater, firstSeenLater.Apply(deny, Now));
    }

    [Fact]
    public void EachAuthoritativeReadNeedsANewWatermarkEvenWhenDataIsUnchanged()
    {
        var original = New(_source).Apply(Snapshot(1), Now);
        var later = Now.AddMinutes(10);
        Assert.Same(original, original.Apply(Snapshot(1), later));
        Assert.Null(original.SignIn(_person, later));
        Assert.Throws<ArgumentException>(() => original.Apply(Snapshot(1) with { ObservedAt = later }, later));
        var refreshed = original.Apply(Snapshot(2) with { ObservedAt = later }, later);
        Assert.NotNull(refreshed.SignIn(_person, later));
    }

    [Fact]
    public void OutOfOrderSuspensions_AlsoProtectPreviouslyUnknownObject()
    {
        var second = Person with { ObjectId = "id2", Identity = new(UserId.New(), Issuer, "other") };
        var directory = New(_source).Apply(Snapshot(1), Now)
            .Apply(new SuspendDirectoryObject(_source, 7, "id2"), Now)
            .Apply(new SuspendDirectoryObject(_source, 5, "id1"), Now);
        var stale = directory.Apply(People(4, Person, second), Now);
        Assert.Null(stale.SignIn(_person, Now));
        Assert.Null(stale.SignIn(second.Identity, Now));
        var fresh = stale.Apply(People(6, Person, second), Now);
        Assert.NotNull(fresh.SignIn(_person, Now));
        Assert.Null(fresh.SignIn(second.Identity, Now));
    }

    [Fact]
    public void FailedPagingDoesNotRemoveOrRefresh_CompleteAbsenceTombstones_RejoinRequiresFreshRoles()
    {
        var directory = New(_source).Apply(Snapshot(1), Now);
        var member = directory.SignIn(_person, Now)!;
        var admin = directory.SignIn(_admin, Now)!;
        directory = directory.Apply(new SetAdministrator(admin, _person.User, member.Generation, true), Now);
        var first = new DirectoryPage(_source, 2, 1, 2, []);
        var incomplete = Snapshot(2) with { Pages = [first] };
        Assert.Throws<ArgumentException>(() => directory.Apply(incomplete, Now));
        Assert.Throws<ArgumentException>(() => directory.Apply(incomplete with { Pages = [first, first] }, Now));
        Assert.Throws<ArgumentException>(() => directory.Apply(incomplete with
            { Pages = [first, first with { Number = 2, Revision = 3 }] }, Now));
        Assert.NotNull(directory.Resolve(member, Now));
        var expiry = Now.AddMinutes(10);
        Assert.Same(directory, directory.Apply(Snapshot(1), expiry));
        Assert.Null(directory.Resolve(member, expiry));
        Assert.NotNull(directory.Resolve(admin, expiry));
        Assert.Throws<ArgumentException>(() => directory.Apply(Snapshot(2), expiry));
        var removed = directory.Apply(incomplete with { Pages = [first, first with { Number = 2 }] }, Now);
        Assert.Null(removed.Resolve(member, Now));
        Assert.Equal(MembershipStatus.Removed, removed.Members[_person.User].Status);
        var rejoined = removed.Apply(Snapshot(3), Now);
        Assert.Null(rejoined.Resolve(member, Now));
        Assert.False(rejoined.Members[_person.User].Administrator);
        Assert.Throws<ArgumentException>(() => rejoined.Apply(new SetAdministrator(admin, _person.User, member.Generation, true), Now));
    }

    [Fact]
    public void CyclesMissingParentsAndForeignDefinitionsAreRejectedBeforeAnyChange()
    {
        var org = _source.Organization;
        var a = New(_source).Apply(Snapshot(1), Now);
        var next = Snapshot(2);
        Assert.Throws<ArgumentException>(() => a.Apply(next with
            { Departments = [new(org, _parent, _child), new(org, _child, _parent)] }, Now));
        Assert.Throws<ArgumentException>(() => a.Apply(next with { Departments = [new(org, _child, _child)] }, Now));
        Assert.Throws<ArgumentException>(() => a.Apply(next with { Departments = [new(org, _child, _parent)] }, Now));
        Assert.Throws<ArgumentException>(() => a.Apply(next with
            { Departments = [new(OrganizationId.New(), _child, null)] }, Now));
        Assert.Throws<ArgumentException>(() => a.Apply(next with
            { Groups = [new(OrganizationId.New(), _group, "engineers")] }, Now));
        Assert.Throws<ArgumentException>(() => a.Apply(next with { Groups = [] }, Now));
        Assert.Same(a, a.Apply(Snapshot(1), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(People(1), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(People(2, Person, Person), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(People(2, Person with { Identity = _admin }), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(People(2, Person with
            { Identity = _person with { User = UserId.New() }, ObjectId = "different" }), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(People(2, Person with { ObjectId = "different" }), Now));
    }

    [Fact]
    public void IndependentGroupAndDepartmentGenerationsChangeOnlyOnPathChanges()
    {
        var a = New(_source).Apply(Snapshot(1), Now);
        var session = a.SignIn(_person, Now)!;
        var original = a.Resolve(session, Now)!;
        var b = a.Apply(People(2, Person with { Department = _parent }), Now);
        Assert.Equal(original.GroupGenerations[_group], b.Resolve(session, Now)!.GroupGenerations[_group]);
        Assert.NotEqual(original.DepartmentGeneration, b.Resolve(session, Now)!.DepartmentGeneration);
        var c = b.Apply(People(3, Person with { Groups = [] }), Now);
        var d = c.Apply(Snapshot(4), Now);
        var current = d.Resolve(session, Now)!;
        Assert.NotEqual(original.GroupGenerations[_group], current.GroupGenerations[_group]);
        Assert.NotEqual(original.DepartmentGeneration, current.DepartmentGeneration);
        var moved = d.Apply(Snapshot(5) with { Departments = [new(_source.Organization, _child, null)] }, Now);
        Assert.NotEqual(current.DepartmentGeneration, moved.Resolve(session, Now)!.DepartmentGeneration);
        Assert.Same(moved, moved.Apply(Snapshot(3), Now));
    }

    [Fact]
    public void LocalAdministrationTransfersAtomicallyAndCannotConvertManagedAccounts()
    {
        var a = New(_source).Apply(Snapshot(1), Now);
        var admin = a.SignIn(_admin, Now)!;
        var person = a.SignIn(_person, Now)!;
        var delegated = a.Apply(new SetAdministrator(admin, person.User, person.Generation, true), Now);
        Assert.Throws<ArgumentException>(() => delegated.Apply(
            new SetAdministrator(admin, admin.User, admin.Generation, false), Now));
        Assert.Throws<ArgumentException>(() => delegated.Apply(new TransferLocalAdministration(admin, _person), Now));
        var replacement = new LinkedIdentity(UserId.New(), Issuer, "replacement");
        Assert.Throws<ArgumentException>(() => delegated.Apply(new TransferLocalAdministration(person, replacement), Now));
        var transferred = delegated.Apply(new TransferLocalAdministration(admin, replacement), Now);
        Assert.Null(transferred.Resolve(admin, Now));
        Assert.False(transferred.Members[admin.User].Administrator);
        var suspended = transferred.Apply(new SuspendDirectoryObject(_source, 2, "id1"), Now);
        Assert.Null(suspended.Resolve(person, Now));
        var afterExpiry = Now.AddDays(1);
        Assert.True(suspended.Resolve(suspended.SignIn(replacement, afterExpiry)!, afterExpiry)!.Administrator);
    }

    [Fact]
    public void LocalBlockWinsUntilReleased_MemberCannotAdminister_LastAdminCannotResign()
    {
        var a = New(_source).Apply(Snapshot(1), Now);
        var session = a.SignIn(_person, Now)!;
        var admin = a.SignIn(_admin, Now)!;
        Assert.Throws<ArgumentException>(() => a.Apply(new SetAdministrator(session, session.User, session.Generation, true), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(new SetAdministrator(admin, admin.User, admin.Generation, false), Now));
        Assert.Throws<ArgumentException>(() => a.Apply(new SetLocalSuspension(admin, admin.User, admin.Generation, true), Now));
        var blocked = a.Apply(new SetLocalSuspension(admin, session.User, session.Generation, true), Now)
            .Apply(Snapshot(2), Now).Apply(People(3), Now).Apply(Snapshot(4), Now);
        Assert.Null(blocked.SignIn(_person, Now));
        var released = blocked.Apply(new SetLocalSuspension(admin, session.User,
            blocked.Members[_person.User].Generation, false), Now);
        Assert.NotNull(released.SignIn(_person, Now));
        Assert.Null(released.Resolve(session, Now));
    }
}
