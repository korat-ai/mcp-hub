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
    [InlineData("", true)] // before digests were kept
    [InlineData("e74475f89aba66186ff4602ef8825c40", true)] // the same text on an older hub
    [InlineData("3b6e5b2bbf2a377d173e60ab7aa7c468", false)] // another definition
    [InlineData(null, false)] // the current digest
    public void AnApprovalFromAnOlderHub_IsRecognised(string? approved, bool expected)
    {
        var server = new Entities.McpServer
        {
            Transport = "Stdio", LaunchCommand = "npx", LaunchArguments = McpServerDefinition.Arguments(["a b"])
        };

        Assert.Equal(expected, McpServerDefinition.IsApprovalFromOlderHub(approved ?? McpServerDefinition.Digest(server), server));
    }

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
