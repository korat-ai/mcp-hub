using System.Globalization;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberActionPolicyTests
{
    private const string Definitions = """
        [{"name":"read","title":"Release guide","inputSchema":{"type":"object","properties":{"id":{"type":"string"}}},
          "annotations":{"readOnlyHint":true}},
         {"name":"publish","title":"Release guide","annotations":{"readOnlyHint":true}},
         {"name":"Read","title":"Release guide"}]
        """;

    private static MemberActionScope Scope()
    {
        var pin = new MemberServicePin(Guid.NewGuid(), "synthetic-authorization", Guid.NewGuid(),
            "synthetic-app", "synthetic-client", "synthetic-space", "synthetic-service",
            "synthetic-grant", Guid.NewGuid(), new string('A', 64));
        return new(pin, Consumer(pin), OrganizationId.New(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid());
    }

    private static ConsumerId Consumer(MemberServicePin pin) =>
        SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId, new UserId(pin.AccountId), new SpaceId(pin.SpaceId));

    private static MemberActionScope WithPin(MemberActionScope scope, MemberServicePin pin) =>
        scope with { Pin = pin, Consumer = Consumer(pin) };

    private static MemberToolSnapshot Snapshot(string json = Definitions, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);

    private static MemberActionObservation Observation(MemberActionScope scope, MemberToolSnapshot snapshot) =>
        new(scope, new(MemberToolStatus.Current, Guid.NewGuid(), Guid.NewGuid(), snapshot));

    private static MemberActionRule Rule(MemberToolSnapshot snapshot, string name) =>
        new(name, snapshot.GenerationOf(name)!.Value);

    private static void AssertDecision(MemberActionClient client, MemberActionReason reason, MemberActionDecision decision)
    {
        Assert.Equal(client, decision.Client);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(client == MemberActionClient.Selected, decision.Selection is not null);
    }

    [Fact]
    public void ExplicitServiceWideEmptyRestrictedAndUnavailablePoliciesAreDistinct()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var revision = Guid.NewGuid();
        var serviceWide = MemberActionPolicy.Compile(scope, revision, MemberActionMode.ServiceWide, []);
        var empty = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, []);
        var unavailable = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Unavailable, []);

        AssertDecision(MemberActionClient.UseServiceRoute, MemberActionReason.ServiceWide,
            MemberActionPolicy.Evaluate(scope, serviceWide, null, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, empty, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
            MemberActionPolicy.Evaluate(scope, unavailable, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
            MemberActionPolicy.Evaluate(scope, null, observation, "read"));
        foreach (var policy in new[] { serviceWide, empty, unavailable, null })
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ServiceUnavailable,
                MemberActionPolicy.Evaluate(null, policy, observation, "read"));
    }

    [Fact]
    public void DiscoveryAndDirectEvaluationUseOriginalOrdinalNameAndHideAbsentAndDeniedActions()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var revision = Guid.NewGuid();
        var policy = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, [Rule(snapshot, "read")]);

        var catalog = snapshot.Names.ToDictionary(name => name,
            name => MemberActionPolicy.Evaluate(scope, policy, observation, name), StringComparer.Ordinal);
        Assert.Equal(new[] { "read" }, catalog.Where(pair => pair.Value.Client == MemberActionClient.Selected)
            .Select(pair => pair.Key));
        foreach (var (name, decision) in catalog)
            Assert.Equal(decision, MemberActionPolicy.Evaluate(scope, policy, observation, name));
        Assert.Equal(new MemberActionSelection(scope, "read", revision, snapshot.GenerationOf("read")!.Value),
            catalog["read"].Selection);
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected, catalog["read"]);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected, catalog["Read"]);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected, catalog["publish"]);
        Assert.Equal(catalog["publish"].Client, MemberActionPolicy.Evaluate(scope, policy, observation, "absent").Client);
        Assert.Equal(catalog["publish"].Client, MemberActionPolicy.Evaluate(scope, policy, observation, "Release guide").Client);
    }

    [Fact]
    public void SeparateGrantsCanSelectDifferentActionsOnOneService()
    {
        var anna = Scope();
        var boris = WithPin(anna, anna.Pin with
        {
            AccountId = Guid.NewGuid(), ActivationId = Guid.NewGuid(), AuthorizationId = "boris-authorization",
            GrantId = "boris-grant"
        });
        var snapshot = Snapshot();
        var other = Snapshot();
        var annaObservation = Observation(anna, snapshot);
        var borisObservation = Observation(boris, other);
        var revision = Guid.NewGuid();
        var annaPolicy = MemberActionPolicy.Compile(anna, revision, MemberActionMode.Restricted,
            [Rule(snapshot, "read"), Rule(snapshot, "Read")]);
        var borisPolicy = MemberActionPolicy.Compile(boris, revision, MemberActionMode.Restricted,
            [Rule(other, "publish"), Rule(other, "read")]);

        var pending = MemberActionPolicy.Evaluate(anna, annaPolicy, annaObservation, "read");
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected, pending);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(anna, annaPolicy, annaObservation, "publish"));
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(boris, borisPolicy, borisObservation, "publish"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ScopeMismatch,
            MemberActionPolicy.Evaluate(boris, annaPolicy, annaObservation, "read"));

        var revisedAnna = MemberActionPolicy.Compile(anna, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(snapshot, "Read")]);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(anna, revisedAnna, annaObservation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyChanged,
            MemberActionPolicy.Recheck(pending.Selection!, anna, revisedAnna, annaObservation, "read"));
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(anna, revisedAnna, annaObservation, "Read"));
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(boris, borisPolicy, borisObservation, "read"));
    }

    [Theory]
    [InlineData("activation")]
    [InlineData("authorization")]
    [InlineData("account")]
    [InlineData("application")]
    [InlineData("client")]
    [InlineData("consumer")]
    [InlineData("space")]
    [InlineData("server")]
    [InlineData("grant")]
    [InlineData("owner")]
    [InlineData("stamp")]
    [InlineData("organization")]
    [InlineData("activation version")]
    [InlineData("publication")]
    [InlineData("source revision")]
    [InlineData("execution binding")]
    public void EveryScopeFieldMustMatchPolicyAndObservation(string field)
    {
        var scope = Scope();
        var different = field switch
        {
            "activation" => WithPin(scope, scope.Pin with { ActivationId = Guid.NewGuid() }),
            "authorization" => WithPin(scope, scope.Pin with { AuthorizationId = "other-authorization" }),
            "account" => WithPin(scope, scope.Pin with { AccountId = Guid.NewGuid() }),
            "application" => WithPin(scope, scope.Pin with { ApplicationId = "other-app" }),
            "client" => WithPin(scope, scope.Pin with { ClientId = "other-client" }),
            "consumer" => scope with { Consumer = ConsumerId.New() },
            "space" => WithPin(scope, scope.Pin with { SpaceId = "other-space" }),
            "server" => WithPin(scope, scope.Pin with { ServerId = "other-server" }),
            "grant" => WithPin(scope, scope.Pin with { GrantId = "other-grant" }),
            "owner" => WithPin(scope, scope.Pin with { OwnerId = Guid.NewGuid() }),
            "stamp" => WithPin(scope, scope.Pin with { Stamp = new string('B', 64) }),
            "organization" => scope with { Organization = OrganizationId.New() },
            "activation version" => scope with { ActivationVersion = Guid.NewGuid() },
            "publication" => scope with { PublicationId = Guid.NewGuid() },
            "source revision" => scope with { SourceRevision = Guid.NewGuid() },
            "execution binding" => scope with { ExecutionBinding = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(snapshot, "read")]);
        var wide = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.ServiceWide, []);

        // Use the exact generation in the mismatched scope to isolate the scope check.
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ScopeMismatch,
            MemberActionPolicy.Evaluate(different, policy, observation with { Scope = different }, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ObservationUnavailable,
            MemberActionPolicy.Evaluate(scope, policy, observation with { Scope = different }, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ScopeMismatch,
            MemberActionPolicy.Evaluate(different, wide, null, "read"));
    }

    [Fact]
    public void IncoherentServiceScopeCannotAuthorizeEvenServiceWideMode()
    {
        var scope = Scope();
        var invalid = new[]
        {
            scope with { Consumer = ConsumerId.New() },
            scope with { Organization = default },
            scope with { PublicationId = Guid.Empty },
            scope with { ActivationVersion = Guid.Empty },
            scope with { SourceRevision = Guid.Empty },
            scope with { ExecutionBinding = Guid.Empty },
            WithPin(scope, scope.Pin with { Stamp = "invalid-stamp" }),
            WithPin(scope, scope.Pin with { ActivationId = Guid.Empty }),
            WithPin(scope, scope.Pin with { OwnerId = scope.Pin.AccountId }),
            WithPin(scope, scope.Pin with { GrantId = " " })
        };
        foreach (var candidate in invalid)
        {
            var policy = MemberActionPolicy.Compile(candidate, Guid.NewGuid(), MemberActionMode.ServiceWide, []);
            Assert.Equal(MemberActionClient.Unavailable, MemberActionPolicy.Evaluate(candidate, policy, null, "read").Client);
        }
    }

    [Fact]
    public void MissingDuplicateMalformedAndInconsistentRulesFailWholePolicyClosed()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var revision = Guid.NewGuid();
        var valid = Rule(snapshot, "read");
        var sibling = Rule(snapshot, "Read");
        var variants = new MemberActionRule[]?[]
        {
            null, [valid, null!], [valid, valid], [valid, valid with { Generation = sibling.Generation }],
            [valid, sibling with { Generation = valid.Generation }],
            [valid, sibling with { Generation = Guid.Empty }], [valid, sibling with { Name = " " }],
            [valid, sibling with { Name = "" }], [valid, sibling with { Name = null! }]
        };
        foreach (var rules in variants)
        {
            var policy = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, rules);
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
                MemberActionPolicy.Evaluate(scope, policy, observation, "read"));
        }
        var inconsistent = new[]
        {
            MemberActionPolicy.Compile(scope, revision, MemberActionMode.ServiceWide, [valid]),
            MemberActionPolicy.Compile(scope, revision, MemberActionMode.ServiceWide, null),
            MemberActionPolicy.Compile(scope, Guid.Empty, MemberActionMode.ServiceWide, []),
            MemberActionPolicy.Compile(scope, revision, (MemberActionMode)42, [])
        };
        foreach (var policy in inconsistent)
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
                MemberActionPolicy.Evaluate(scope, policy, observation, "read"));

        // Case differences alone are valid distinct keys.
        var both = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, [valid, sibling]);
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(scope, both, observation, "read"));
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(scope, both, observation, "Read"));
    }

    [Fact]
    public void InvalidUnicodeInOneRuleInvalidatesItsSiblingsWithoutChangingValidNames()
    {
        const string name = "прочитать-guía-📖";
        var scope = Scope();
        var snapshot = Snapshot("""[{"name":"прочитать-guía-📖"}]""");
        var observation = Observation(scope, snapshot);
        var rule = Rule(snapshot, name);
        var valid = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [rule]);
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(scope, valid, observation, name));

        foreach (var broken in new[] { "\ud800", "a\udc00" })
        {
            var invalid = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted,
                [rule, new(broken, Guid.NewGuid())]);
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
                MemberActionPolicy.Evaluate(scope, invalid, observation, name));
        }
    }

    [Fact]
    public void RulesMustFitOneSharedUtf8NameBudget()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var rule = Rule(snapshot, "read");
        // Each non-ASCII name is within the budget. Together they exceed it
        // in UTF-8, even though the UTF-16 code unit count is below the limit.
        var first = new string('я', 2 * 1024 * 1024);
        var second = new string('ñ', 2 * 1024 * 1024);
        var invalid = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted,
            [rule, new(first, Guid.NewGuid()), new(second, Guid.NewGuid())]);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
            MemberActionPolicy.Evaluate(scope, invalid, observation, "read"));
    }

    [Fact]
    public void RestrictedDecisionRequiresCompleteCurrentObservationAndValidName()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var current = Observation(scope, snapshot);
        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(snapshot, "read")]);
        var incomplete = new MemberActionObservation?[]
        {
            null, current with { Reading = null! },
            current with { Reading = current.Reading with { Status = MemberToolStatus.Pending } },
            current with { Reading = current.Reading with { Status = MemberToolStatus.Unsupported } },
            current with { Reading = current.Reading with { Status = MemberToolStatus.Unavailable } },
            current with { Reading = current.Reading with { Status = (MemberToolStatus)42 } },
            current with { Reading = current.Reading with { Revision = Guid.Empty } },
            current with { Reading = current.Reading with { SnapshotId = Guid.Empty } },
            current with { Reading = current.Reading with { SnapshotId = null } },
            current with { Reading = current.Reading with { Snapshot = null } }
        };
        foreach (var observation in incomplete)
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ObservationUnavailable,
                MemberActionPolicy.Evaluate(scope, policy, observation, "read"));
        foreach (var name in new[] { null, "", " " })
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.InvalidName,
                MemberActionPolicy.Evaluate(scope, policy, current, name));
    }

    [Fact]
    public void ChangedRemovedRestoredAndDiscontinuousDefinitionsNeedFreshDecisions()
    {
        var scope = Scope();
        var baseline = Snapshot();
        var initial = Observation(scope, baseline);
        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(baseline, "read")]);
        var approved = MemberActionPolicy.Evaluate(scope, policy, initial, "read");
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected, approved);

        var updated = Snapshot(Definitions.Replace("string", "integer", StringComparison.Ordinal), baseline);
        var restored = Snapshot(Definitions, updated);
        var removed = Snapshot("""[{"name":"publish","title":"Release guide","annotations":{"readOnlyHint":true}},{"name":"Read","title":"Release guide"}]""", baseline);
        var returned = Snapshot(Definitions, removed);
        var lostContinuity = Snapshot();
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.DefinitionMissing,
            MemberActionPolicy.Evaluate(scope, policy, Observation(scope, removed), "read"));
        foreach (var other in new[] { updated, restored, returned, lostContinuity })
        {
            // Even reusing the prior overall snapshot ID cannot rescue a changed action generation.
            var observation = Observation(scope, other);
            observation = observation with { Reading = observation.Reading with { SnapshotId = initial.Reading.SnapshotId } };
            AssertDecision(MemberActionClient.Unavailable, MemberActionReason.GenerationChanged,
                MemberActionPolicy.Evaluate(scope, policy, observation, "read"));
        }
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.GenerationChanged,
            MemberActionPolicy.Recheck(approved.Selection!, scope, policy, Observation(scope, returned), "read"));

        var newPolicy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(returned, "read")]);
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(scope, newPolicy, Observation(scope, returned), "read"));
    }

    [Fact]
    public void UnrelatedEditDoesNotInvalidateUnchangedSelectedActionOrPendingSelection()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, [Rule(snapshot, "read")]);
        var original = MemberActionPolicy.Evaluate(scope, policy, Observation(scope, snapshot), "read");
        var editedNodes = JsonNode.Parse(Definitions)!.AsArray();
        editedNodes[1]!["title"] = "New publication wording";
        editedNodes.Add(new JsonObject { ["name"] = "new", ["title"] = "Release guide" });
        var refreshed = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(editedNodes), snapshot);
        var current = Observation(scope, refreshed);
        Assert.NotEqual(snapshot.GenerationOf("publish"), refreshed.GenerationOf("publish"));
        Assert.Equal(snapshot.GenerationOf("read"), refreshed.GenerationOf("read"));
        Assert.Equal(original, MemberActionPolicy.Evaluate(scope, policy, current, "read"));
        Assert.Equal(original, MemberActionPolicy.Recheck(original.Selection!, scope, policy, current, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, policy, current, "new"));
    }

    [Fact]
    public void PendingSelectionIsBoundToPolicyRevisionScopeGenerationAndActualName()
    {
        var scope = Scope();
        var snapshot = Snapshot();
        var observation = Observation(scope, snapshot);
        var revision = Guid.NewGuid();
        MemberActionRule[] rules = [Rule(snapshot, "read"), Rule(snapshot, "Read")];
        var first = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, rules);
        var pending = MemberActionPolicy.Evaluate(scope, first, observation, "read");
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected, pending);
        var selection = pending.Selection!;
        Assert.Equal(pending, MemberActionPolicy.Recheck(selection, scope, first, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.InvalidName,
            MemberActionPolicy.Recheck(selection, scope, first, observation, "Read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.GenerationChanged,
            MemberActionPolicy.Recheck(selection with { Generation = rules[1].Generation }, scope, first, observation, "read"));
        var newer = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, rules);
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
            MemberActionPolicy.Evaluate(scope, newer, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyChanged,
            MemberActionPolicy.Recheck(selection, scope, newer, observation, "read"));
        // A pending restricted selection cannot pass through to a broader mode,
        // even when the policy provider mistakenly reuses a revision.
        var wide = MemberActionPolicy.Compile(scope, revision, MemberActionMode.ServiceWide, []);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyChanged,
            MemberActionPolicy.Recheck(selection, scope, wide, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
            MemberActionPolicy.Recheck(null, scope, first, observation, "read"));
        var revoked = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, []);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, revoked, observation, "read"));
        Assert.Equal(MemberActionClient.Unavailable,
            MemberActionPolicy.Recheck(selection, scope, revoked, observation, "read").Client);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ServiceUnavailable,
            MemberActionPolicy.Recheck(selection, null, first, observation, "read"));
        Assert.Equal(MemberActionClient.Unavailable,
            MemberActionPolicy.Recheck(selection, scope, first, null, "read").Client);
        var different = scope with { ActivationVersion = Guid.NewGuid() };
        var differentPolicy = MemberActionPolicy.Compile(different, revision, MemberActionMode.Restricted, rules);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.ScopeMismatch,
            MemberActionPolicy.Recheck(selection, different, differentPolicy, observation with { Scope = different }, "read"));
    }

    [Fact]
    public void CompiledPolicyAndSnapshotIgnoreMutationsOfTheirInputCollections()
    {
        var scope = Scope();
        var nodes = JsonNode.Parse(Definitions)!.AsArray();
        var snapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(nodes), null);
        var rules = new List<MemberActionRule> { Rule(snapshot, "read") };
        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, rules);
        var observation = Observation(scope, snapshot);
        var before = MemberActionPolicy.Evaluate(scope, policy, observation, "read");
        rules[0] = Rule(snapshot, "publish");
        rules.Add(Rule(snapshot, "Read"));
        nodes[0]!["inputSchema"]!["type"] = "integer";
        nodes.RemoveAt(0);
        Assert.Equal(before, MemberActionPolicy.Evaluate(scope, policy, observation, "read"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, policy, observation, "publish"));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, policy, observation, "Read"));
    }

    [Fact]
    public void TenThousandRulesAreCompiledFromOneEnumerationAndAllActionsEvaluated()
    {
        const int count = 10_000;
        static string Name(int index) => "tool-" + index.ToString("D5", CultureInfo.InvariantCulture);
        var nodes = new JsonArray();
        for (var i = 0; i < count; i++) nodes.Add(new JsonObject { ["name"] = Name(i) });
        var scope = Scope();
        var snapshot = MemberToolSnapshot.Create(MemberToolDefinitions.Capture(nodes), null);
        var observation = Observation(scope, snapshot);
        var enumerations = 0;
        var read = 0;
        IEnumerable<MemberActionRule> Once()
        {
            Assert.Equal(1, ++enumerations);
            for (var i = 0; i < count; i++)
            {
                read++;
                yield return Rule(snapshot, Name(i));
            }
        }

        var policy = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, Once());
        Assert.Equal(1, enumerations);
        Assert.Equal(count, read);
        Assert.Equal(count, snapshot.Count);
        for (var i = 0; i < count; i++)
            AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected,
                MemberActionPolicy.Evaluate(scope, policy, observation, Name(i)));
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.NotSelected,
            MemberActionPolicy.Evaluate(scope, policy, observation, Name(count)));
        Assert.Equal(1, enumerations);
        Assert.Equal(count, read);

        // The first N valid entries cannot survive a truncated policy import.
        var tooMany = snapshot.Names.Select(name => Rule(snapshot, name))
            .Append(new MemberActionRule(Name(count), Guid.NewGuid()));
        var excess = MemberActionPolicy.Compile(scope, Guid.NewGuid(), MemberActionMode.Restricted, tooMany);
        AssertDecision(MemberActionClient.Unavailable, MemberActionReason.PolicyUnavailable,
            MemberActionPolicy.Evaluate(scope, excess, observation, Name(0)));
    }

    [Fact]
    public void DecisionsAndPendingSelectionsHaveBoundedDiagnosticsWithoutSourceOrCallerDetails()
    {
        const string name = "private-source-name-marker";
        var snapshot = Snapshot("""
            [{"name":"private-source-name-marker","title":"private-title-marker",
              "inputSchema":{"default":"private-argument-marker"},"outputSchema":{"default":"private-result-marker"}}]
            """);
        var scope = Scope();
        var observation = Observation(scope, snapshot);
        var rule = Rule(snapshot, name);
        var revision = Guid.NewGuid();
        var policy = MemberActionPolicy.Compile(scope, revision, MemberActionMode.Restricted, [rule]);
        var selected = MemberActionPolicy.Evaluate(scope, policy, observation, name);
        var denied = MemberActionPolicy.Evaluate(scope, policy, observation, new string('x', 8_192));
        AssertDecision(MemberActionClient.Selected, MemberActionReason.Selected, selected);
        Assert.Equal(MemberActionClient.Unavailable, denied.Client);
        var diagnostics = new object[] { scope, observation, rule, policy, selected, denied, selected.Selection! };
        foreach (var value in diagnostics)
        {
            var message = value.ToString()!;
            Assert.InRange(message.Length, 1, 256);
            foreach (var marker in new[] { name, "private-title-marker", "private-argument-marker", "private-result-marker",
                scope.Pin.AuthorizationId, scope.Pin.ApplicationId, scope.Pin.ClientId, scope.Pin.SpaceId,
                scope.Pin.ServerId, scope.Pin.GrantId, scope.Pin.AccountId.ToString(), scope.Pin.OwnerId.ToString(),
                scope.Consumer.Value, revision.ToString(), rule.Generation.ToString() })
                Assert.DoesNotContain(marker, message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
