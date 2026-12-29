namespace Korat.Domain.Tests;

/// <summary>An approval covers exactly the command and the arguments that were declared.</summary>
public sealed class McpServerDefinitionTests
{
    [Fact]
    public void DifferentArgumentLists_AreWrittenDifferently()
    {
        // Every list of up to three arguments made of the characters that could confuse the text.
        string[] words = ["", " ", "\"", "a", "b", "a b", "a\"", "\"a", "\" \"", "a\" \"b", "\\", "\\\"", "\"\""];
        var one = words.Select(w => new[] { w });
        var two = words.SelectMany(a => words.Select(b => new[] { a, b }));
        var three = two.SelectMany(p => words.Select(c => new[] { p[0], p[1], c }));
        var lists = one.Concat(two).Concat(three).Append([]).ToList();

        Assert.Equal(lists.Count, lists.Select(McpServerDefinition.Arguments).Distinct().Count());
    }

    [Fact]
    public void ArgumentsWithoutSpacesOrQuotes_KeepTheTextTheyHad()
    {
        string[] args = ["-y", "@scope/server@1.2.3", "--root=/srv/data", @"C:\tools\x", "it's", "$HOME"];

        Assert.Equal(string.Join(' ', args), McpServerDefinition.Arguments(args));
        Assert.Equal("", McpServerDefinition.Arguments([]));
    }

    [Fact]
    public void AnArgumentWithASpace_IsShownInQuotes() =>
        Assert.Equal(@"--root ""C:\Program Files\x"" """" ""say """"hi""""""",
            McpServerDefinition.Arguments(["--root", @"C:\Program Files\x", "", "say \"hi\""]));

    [Fact]
    public void StoredDigests_StayValid() =>
        // Grants in the database hold this value for this definition.
        Assert.Equal("3b6e5b2bbf2a377d173e60ab7aa7c468", McpServerDefinition.Digest("Stdio", "npx", "-y server", null, null, null));

    [Fact]
    public void AnOldApprovalOfATextWithQuotes_DoesNotCountForTheNewText() =>
        // An older hub gave this digest to ["\"a", "b\""], which it wrote as the text "a b" in quotes.
        Assert.NotEqual("e74475f89aba66186ff4602ef8825c40",
            McpServerDefinition.Digest("Stdio", "npx", McpServerDefinition.Arguments(["a b"]), null, null, null));

    [Theory]
    [InlineData("e74475f89aba66186ff4602ef8825c40", true)] // the same text on an older hub
    [InlineData("3b6e5b2bbf2a377d173e60ab7aa7c468", false)] // another definition
    [InlineData("", false)] // before digests were kept, so nobody knows
    [InlineData(null, false)] // the current digest
    public void AnApprovalFromAnOlderHub_IsRecognised(string? approved, bool expected)
    {
        var server = Server("npx", McpServerDefinition.Arguments(["a b"]));

        Assert.Equal(expected, McpServerDefinition.IsSameOnOlderHub(approved ?? McpServerDefinition.Digest(server), server));
    }

    [Fact]
    public void AnOldApproval_IsNotRecognisedWhenItCouldBelongToAnotherDefinition()
    {
        // An older hub gave both the same digest: the separator moved from one field to the next.
        var approved = Server("npx\u001fa", "b");
        var other = Server("npx", "a\u001fb");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            "Stdio\u001fnpx\u001fa\u001fb\u001f\u001f\u001f"u8))[..McpServerDefinition.DigestHexLength].ToLowerInvariant();

        Assert.False(McpServerDefinition.IsSameOnOlderHub(digest, approved));
        Assert.False(McpServerDefinition.IsSameOnOlderHub(digest, other));
    }

    [Fact]
    public void AnOldApproval_CountsAsReviewedOnlyWhileItIsTheLastOne()
    {
        var server = Server("npx", McpServerDefinition.Arguments(["a b"]));
        var old = Approval("e74475f89aba66186ff4602ef8825c40", day: 1);

        Assert.False(McpServerDefinition.WasReviewed(server, []));
        Assert.True(McpServerDefinition.WasReviewed(server, [old]));
        Assert.True(McpServerDefinition.WasReviewed(server, [Approval("other", day: 0), old]));
        Assert.False(McpServerDefinition.WasReviewed(server, [old, Approval("other", day: 2)]));
        var current = Approval(McpServerDefinition.Digest(server), day: 2);
        Assert.True(McpServerDefinition.WasReviewed(server, [current, old]));
        // A matching approval, including one from the current Hub, stops being
        // the comparison baseline once the owner approves another version.
        Assert.False(McpServerDefinition.WasReviewed(server, [current, old, Approval("other", day: 3)]));

        Entities.Grant Approval(string digest, int day) => new()
        {
            McpServerId = server.Id, ApprovedDefinitionDigest = digest, ApprovedAt = DateTimeOffset.UnixEpoch.AddDays(day)
        };
    }

    [Fact]
    public void ReviewUsesTheLatestApprovalForThisServer_RegardlessOfEnumerationOrder()
    {
        var server = Server("npx", "first");
        var first = new Entities.Grant
        {
            McpServerId = server.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(server),
            ApprovedAt = DateTimeOffset.UnixEpoch, Status = GrantStatus.Revoked
        };
        var second = new Entities.Grant
        {
            McpServerId = server.Id, ApprovedDefinitionDigest = "another",
            ApprovedAt = first.ApprovedAt.AddDays(1), Status = GrantStatus.Revoked
        };
        var unrelated = new Entities.Grant
        {
            McpServerId = new McpServerId("another-server"), ApprovedDefinitionDigest = first.ApprovedDefinitionDigest,
            ApprovedAt = second.ApprovedAt.AddDays(1)
        };

        Assert.True(McpServerDefinition.WasReviewed(server, [first]));
        Assert.False(McpServerDefinition.WasReviewed(server, [first, second, unrelated]));
        Assert.False(McpServerDefinition.WasReviewed(server, [unrelated, second, first]));
    }

    [Fact]
    public void ConflictingLatestApprovalsWithTheSameTime_StillRequireComparison()
    {
        var server = Server("npx", "first");
        var matching = new Entities.Grant
        {
            McpServerId = server.Id, ApprovedDefinitionDigest = McpServerDefinition.Digest(server),
            ApprovedAt = DateTimeOffset.UnixEpoch
        };
        var different = matching.Copy();
        different.ApprovedDefinitionDigest = "another";

        Assert.True(McpServerDefinition.WasReviewed(server, [matching, matching.Copy()]));
        Assert.False(McpServerDefinition.WasReviewed(server, [matching, different]));
        Assert.False(McpServerDefinition.WasReviewed(server, [different, matching]));

        different.Status = GrantStatus.Revoked;
        Assert.True(McpServerDefinition.WasReviewed(server, [different, matching]));
        Assert.True(McpServerDefinition.WasReviewed(server, [matching, different]));
        matching.Status = GrantStatus.Revoked;
        Assert.False(McpServerDefinition.WasReviewed(server, [matching, different]));
    }

    private static Entities.McpServer Server(string command, string arguments) => new()
    {
        Id = new McpServerId("server"), Transport = "Stdio", LaunchCommand = command, LaunchArguments = arguments
    };

    [Fact]
    public void AFieldCannotReachIntoTheNextOne()
    {
        string[] digests =
        [
            McpServerDefinition.Digest("Stdio", "a", "b\u001fc", null, null, null),
            McpServerDefinition.Digest("Stdio", "a\u001fb", "c", null, null, null),
            McpServerDefinition.Digest("Stdio", "a", "b\u001e1c", null, null, null),
            McpServerDefinition.Digest("Stdio", "a", "b", "c", null, null),
            McpServerDefinition.Digest("Stdio", "a", "\"b\"", null, null, null),
            McpServerDefinition.Digest("Stdio", "a", "\u001e2\"b\"", null, null, null),
        ];

        Assert.Equal(digests.Length, digests.Distinct().Count());
    }
}
