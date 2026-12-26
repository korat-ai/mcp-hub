using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;

namespace Korat.Auth.Tests.SpaceMcp;

public sealed class MemberActionRulesTests
{
    private static MemberActionScope Scope()
    {
        var pin = new MemberServicePin(Guid.NewGuid(), "authorization", Guid.NewGuid(), "app", "client",
            "space", "service", "grant", Guid.NewGuid(), new string('A', 64));
        var consumer = SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId, new UserId(pin.AccountId), new SpaceId(pin.SpaceId));
        return new(pin, consumer, OrganizationId.New(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    }

    private static MemberToolSnapshot Snapshot(string json, MemberToolSnapshot? previous = null) =>
        MemberToolSnapshot.Create(MemberToolDefinitions.Capture(JsonNode.Parse(json)!.AsArray()), previous);

    // Construct storage inputs independently, including states no valid owner edit can produce.
    private static byte[] Payload(params MemberActionRule[] rules)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(rules.Length);
        foreach (var rule in rules)
        {
            var name = Encoding.UTF8.GetBytes(rule.Name);
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write(rule.Generation.ToByteArray());
        }
        return output.ToArray();
    }

    [Fact]
    public void ServiceWideIsExplicitAndDistinctFromRestrictedWithNoSelections()
    {
        var scope = Scope();
        var snapshot = Snapshot("""[{"name":"read"}]""");
        var wide = MemberActionRules.Decode(scope, "serviceWide", null)!;
        var empty = MemberActionRules.Decode(scope, "restricted", [0, 0, 0, 0])!;
        Assert.Equal(MemberActionMode.ServiceWide, wide.Mode);
        Assert.Equal(MemberActionMode.Restricted, empty.Mode);
        Assert.Null(wide.Encode());
        Assert.Equal(new byte[4], empty.Encode());
        Assert.Equal(0, empty.Count);
        Assert.True(wide.Matches(snapshot));
        Assert.True(empty.Matches(snapshot));
        Assert.Null(MemberActionRules.Decode(scope, "restricted", null));
        Assert.Null(MemberActionRules.Decode(scope, "serviceWide", []));
        Assert.Null(MemberActionRules.Decode(scope, "serviceWide", empty.Encode()));
        foreach (var mode in new[] { "ServiceWide", "restricted ", "unavailable", "future", "", null! })
        {
            Assert.Null(MemberActionRules.Decode(scope, mode, null));
            Assert.Null(MemberActionRules.Decode(scope, mode, empty.Encode()));
        }
    }

    [Fact]
    public void CanonicalBytesPreserveOrdinalNamesAndDotNetGuidLayoutWithoutSharingBuffers()
    {
        var scope = Scope();
        var a = new MemberActionRule("a", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        var accent = new MemberActionRule("é", Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"));
        var expected = Convert.FromHexString("02000000" +
            "010000006133221100554477668899aabbccddeeff" +
            "02000000c3a967452301ab89efcd0123456789abcdef");
        var source = new[] { accent, a };
        var selected = MemberActionRules.Create(scope, MemberActionMode.Restricted, source)!;
        source[0] = a;
        Assert.Equal(2, selected.Count);
        Assert.Equal(expected, selected.Encode());
        var input = selected.Encode()!;
        var decoded = MemberActionRules.Decode(scope, "restricted", input)!;
        Array.Clear(input);
        Array.Clear(decoded.Encode()!);
        Assert.Equal(expected, selected.Encode());
        Assert.Equal(expected, decoded.Encode());
        Assert.Equal(nameof(MemberActionRules), decoded.ToString());

        // An astral code point sorts before U+E000 in UTF-16 ordinal order.
        // Case, zero bytes, spaces and canonically equivalent spellings all survive.
        var ordered = new[] { " a", "A", "a", "a\0", "e\u0301", "é", "\U00010000", "\uE000" }
            .Select(name => new MemberActionRule(name, Guid.NewGuid())).ToArray();
        var bytes = Payload(ordered);
        Assert.Equal(bytes, MemberActionRules.Create(scope, MemberActionMode.Restricted, ordered.Reverse())!.Encode());
        Assert.Equal(bytes, MemberActionRules.Decode(scope, "restricted", bytes)!.Encode());
    }

    [Fact]
    public void OnlyTheOriginalScopeAndEveryExactSelectedGenerationMatch()
    {
        var scope = Scope();
        var snapshot = Snapshot("""[{"name":"read"},{"name":"publish"},{"name":"other"}]""");
        var saved = MemberActionRules.Create(scope, MemberActionMode.Restricted,
            [new("read", snapshot.GenerationOf("read")!.Value), new("publish", snapshot.GenerationOf("publish")!.Value)])!;
        var rules = MemberActionRules.Decode(scope, "restricted", saved.Encode())!;
        Assert.True(rules.Matches(snapshot));
        Assert.True(rules.Matches(Snapshot("""[{"name":"read"},{"name":"publish"}]""", snapshot)));
        Assert.False(rules.Matches(Snapshot("""[{"name":"read"}]""", snapshot)));
        Assert.False(rules.Matches(Snapshot("""[{"name":"Read"},{"name":"publish"}]""", snapshot)));
        Assert.False(rules.Matches(Snapshot("""[{"name":"read"},{"name":"publish","title":"New"}]""", snapshot)));
        var revision = Guid.NewGuid();
        var policy = rules.Compile(scope, revision);
        var current = new MemberActionObservation(scope, new(MemberToolStatus.Current, Guid.NewGuid(), Guid.NewGuid(), snapshot));
        Assert.Equal(revision, MemberActionPolicy.Evaluate(scope, policy, current, "read").Selection!.PolicyRevision);
        Assert.Equal(MemberActionClient.Unavailable, MemberActionPolicy.Evaluate(scope, policy, current, "other").Client);
        Assert.Equal(MemberActionMode.Unavailable, rules.Compile(scope, Guid.Empty).Mode);
        Assert.Equal(MemberActionMode.Unavailable, rules.Compile(scope with { Organization = OrganizationId.New() }, revision).Mode);
    }

    [Fact]
    public void InvalidEditsAndIncoherentScopesNeverBecomePolicies()
    {
        var scope = Scope();
        var invalid = scope with { ExecutionBinding = Guid.Empty };
        var a = new MemberActionRule("a", Guid.NewGuid());
        Assert.Null(MemberActionRules.Create(invalid, MemberActionMode.Restricted, [a]));
        Assert.Null(MemberActionRules.Decode(invalid, "serviceWide", null));
        Assert.Null(MemberActionRules.Decode(invalid, "restricted", Payload(a)));
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.Unavailable, []));
        Assert.Null(MemberActionRules.Create(scope, (MemberActionMode)42, []));
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.ServiceWide, [a]));
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.ServiceWide, null));
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.Restricted, null));
        foreach (var bad in new MemberActionRule[] { null!, new(null!, Guid.NewGuid()), new("\uD800", Guid.NewGuid()),
                     new(" ", Guid.NewGuid()), new("a", Guid.NewGuid()), new("b", a.Generation), new("b", Guid.Empty) })
            Assert.Null(MemberActionRules.Create(scope, MemberActionMode.Restricted, [a, bad]));
    }

    [Fact]
    public void RejectNoncanonicalDuplicateTruncatedAndCorruptStorageAsAWhole()
    {
        var scope = Scope();
        void Reject(byte[] bytes) => Assert.Null(MemberActionRules.Decode(scope, "restricted", bytes));
        var a = new MemberActionRule("a", Guid.NewGuid());
        var b = new MemberActionRule("b", Guid.NewGuid());
        var good = Payload(a, b);
        for (var i = 0; i < good.Length; i++) Reject(good[..i]);
        // A changed generation can still be well formed. No accepted input
        // may silently normalize to a different representation on rewrite.
        for (var i = 0; i < good.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var changed = good.ToArray();
                changed[i] ^= (byte)(1 << bit);
                if (MemberActionRules.Decode(scope, "restricted", changed) is { } parsed)
                    Assert.Equal(changed, parsed.Encode());
            }
        }
        Reject([.. good, 0]);
        Reject(Payload(b, a));
        Reject(Payload(a, b with { Name = "a" }));
        Reject(Payload(a, b with { Generation = a.Generation }));
        Reject(Payload(a, b with { Generation = Guid.Empty }));
        Reject(Payload(new MemberActionRule(" ", a.Generation)));
        foreach (var value in new[] { "00000000", "FFFFFFFF", "00000080", "FFFFFF7F", "11270000" })
        {
            var number = Convert.FromHexString(value);
            Reject([.. number, .. good[4..]]);
            Reject([.. good[..4], .. number, .. good[8..]]);
        }
        foreach (var hex in new[] { "FF", "C080", "E282", "EDA080", "F4908080" })
        {
            var bad = Convert.FromHexString(hex);
            Reject([1, 0, 0, 0, (byte)bad.Length, 0, 0, 0, .. bad, .. a.Generation.ToByteArray()]);
        }
    }

    [Fact]
    public void BothLimitsAreInclusiveAndAnUnboundedSourceStopsAtTheFirstExcessRule()
    {
        var scope = Scope();
        var entries = Enumerable.Range(0, MemberToolSnapshot.MaxTools)
            .Select(n => new MemberActionRule(n.ToString("D5", CultureInfo.InvariantCulture), Guid.NewGuid())).ToArray();
        var last = new string('z', MemberToolSnapshot.MaxListingBytes - (entries.Length - 1) * 5);
        entries[^1] = entries[^1] with { Name = last };
        var encoded = MemberActionRules.Create(scope, MemberActionMode.Restricted, entries)!.Encode()!;
        Assert.Equal(8_588_612, encoded.Length);
        Assert.Equal(10_000, MemberActionRules.Decode(scope, "restricted", encoded)!.Count);
        entries[^1] = entries[^1] with { Name = last[..^1] + "é" };
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.Restricted, entries));
        Assert.Null(MemberActionRules.Decode(scope, "restricted", Payload(entries)));
        var longName = new MemberActionRule(new string('a', MemberToolSnapshot.MaxListingBytes + 1), Guid.NewGuid());
        Assert.Null(MemberActionRules.Decode(scope, "restricted", Payload(longName)));

        IEnumerable<MemberActionRule> TooMany()
        {
            for (var i = 0; i <= MemberToolSnapshot.MaxTools; i++)
                yield return new(i.ToString(CultureInfo.InvariantCulture), Guid.NewGuid());
            throw new InvalidOperationException("Reader overran the rule limit.");
        }
        Assert.Null(MemberActionRules.Create(scope, MemberActionMode.Restricted, TooMany()));
    }
}
