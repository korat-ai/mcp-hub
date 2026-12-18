using System.Text;
using System.Text.Json;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence.Tests;

public sealed class ScimPageReaderTests
{
    private const string ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse";
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string EnterpriseSchema = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";

    [Fact]
    public void ReadsProjectedUsersAcrossPagesInOrderWithoutUsingIdentityHints()
    {
        var first = $$"""
            {"scheMAS":["{{ListSchema}}"],"reSOURCES":[{
                "{{EnterpriseSchema.ToUpperInvariant()}}":{"DEPARTMENT":"Research"},
                "SCHEMAS":["{{EnterpriseSchema}}","{{UserSchema}}"],
                "ACTIVE":false,"UserName":"first@example.invalid","i\u0044":"ID",
                "emails":[{"value":"other@example.invalid"}],
                "groups":[{"value":"untrusted","type":"Group"}],
                "meta":{"resourceType":"User"}
            }],"ITEMSPERPAGE":1,"STARTINDEX":1,"TOTALRESULTS":2}
            """;
        var users = ScimPageReader.ReadUsers([Bytes(first), Page(2, 2, User("id"))], default);

        Assert.Collection(users,
            u => Assert.Equal(new ScimUser("ID", false, "Research"), u),
            u => Assert.Equal(new ScimUser("id", true, null), u));
    }

    [Fact]
    public void GroupMembersAreExplicitAndCaseExact()
    {
        var groups = ScimPageReader.ReadGroups([
            Page(2, 1, Group("one", """{"VALUE":"A","TYPE":"user","$ref":"https://ignored.invalid/Groups/x"},{"value":"a","type":"User"}""")),
            Page(2, 2, Group("two", ""))], default);

        Assert.Collection(groups,
            group =>
            {
                Assert.Equal("one", group.Id);
                Assert.Equal("Team", group.DisplayName);
                Assert.Equal(new[] { "A", "a" }, group.Members);
            },
            group => Assert.Empty(group.Members));
    }

    [Fact]
    public void ExplicitEmptyCollectionsAreValidButMissingOrExtraPagesAreNot()
    {
        Assert.Empty(ScimPageReader.ReadUsers([Page(0, 1)], default));
        Assert.Empty(ScimPageReader.ReadGroups([Page(0, 1)], default));
        AssertRejected(() => ScimPageReader.ReadUsers([], default));
        AssertRejected(() => ScimPageReader.ReadGroups([Page(0, 1), Page(0, 1)], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a")), Page(1, 2)], default));
    }

    [Theory]
    [InlineData("\"schemas\":[]")]
    [InlineData("\"schemas\":[\"urn:ietf:params:scim:api:messages:2.0:Error\"]")]
    [InlineData("\"totalResults\":-1")]
    [InlineData("\"totalResults\":2147483648")]
    [InlineData("\"totalResults\":0.0")]
    [InlineData("\"totalResults\":0e0")]
    [InlineData("\"totalResults\":\"0\"")]
    [InlineData("\"totalResults\":null")]
    [InlineData("\"startIndex\":0")]
    [InlineData("\"startIndex\":2")]
    [InlineData("\"itemsPerPage\":1")]
    [InlineData("\"Resources\":null")]
    [InlineData("\"Resources\":{}")]
    public void InvalidPageMetadataIsRejected(string replacement)
    {
        var page = Encoding.UTF8.GetString(Page(0, 1).Span);
        var name = replacement[..replacement.IndexOf(':')];
        var oldValue = name switch
        {
            "\"schemas\"" => $"\"schemas\":[\"{ListSchema}\"]",
            "\"startIndex\"" => "\"startIndex\":1",
            "\"Resources\"" => "\"Resources\":[]",
            _ => name + ":0"
        };
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes(page.Replace(oldValue, replacement))], default));
    }

    [Theory]
    [InlineData("schemas")]
    [InlineData("startIndex")]
    [InlineData("itemsPerPage")]
    [InlineData("totalResults")]
    [InlineData("Resources")]
    public void EveryPageAttributeIsRequired(string omitted)
    {
        var attributes = new Dictionary<string, object>
        {
            ["schemas"] = new[] { ListSchema }, ["startIndex"] = 1, ["itemsPerPage"] = 0,
            ["totalResults"] = 0, ["Resources"] = Array.Empty<object>()
        };
        Assert.True(attributes.Remove(omitted));
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes(JsonSerializer.Serialize(attributes))], default));
    }

    [Fact]
    public void RejectsMissingOverlappingReorderedGappedAndMixedPages()
    {
        var page1 = Page(3, 1, User("a"));
        var page2 = Page(3, 2, User("b"));
        var page3 = Page(3, 3, User("c"));
        Assert.Equal(3, ScimPageReader.ReadUsers([page1, page2, page3], default).Length);
        AssertRejected(() => ScimPageReader.ReadUsers([page1, page2], default));
        AssertRejected(() => ScimPageReader.ReadUsers([page1, page1, page3], default));
        AssertRejected(() => ScimPageReader.ReadUsers([page2, page1, page3], default));
        AssertRejected(() => ScimPageReader.ReadUsers([page1, page3], default));
        AssertRejected(() => ScimPageReader.ReadUsers([page1, Page(2, 2, User("b"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([page1, Page(3, 2), page2, page3], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a"), User("b"))], default));
    }

    [Fact]
    public void RejectsDuplicateIdsWithinAndAcrossPages()
    {
        AssertRejected(() => ScimPageReader.ReadUsers([Page(2, 1, User("a"), User("a"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(2, 1, User("a")), Page(2, 2, User("a"))], default));
        AssertRejected(() => ScimPageReader.ReadGroups([Page(2, 1, Group("g", "")), Page(2, 2, Group("g", ""))], default));
    }

    [Theory]
    [InlineData("\"id\":\"a\",\"userName\":\"employee\"")]
    [InlineData("\"active\":true,\"userName\":\"employee\"")]
    [InlineData("\"id\":\"a\",\"active\":true")]
    [InlineData("\"id\":\"a\",\"userName\":\"employee\",\"active\":\"true\"")]
    [InlineData("\"id\":\"a\",\"userName\":\"employee\",\"active\":null")]
    [InlineData("\"id\":\"\",\"userName\":\"employee\",\"active\":true")]
    [InlineData("\"id\":\"a\",\"userName\":\" \\t\",\"active\":true")]
    [InlineData("\"id\":\"a\",\"userName\":false,\"active\":true")]
    [InlineData("\"id\":\"a\",\"userName\":\"employee\",\"active\":true,\"department\":\"spoofed\"")]
    [InlineData("\"id\":\"a\",\"userName\":\"employee\",\"active\":true,\"meta\":{\"resourceType\":\"Group\"}")]
    public void UserRequiresDeclaredCoreSchemaAndCorrectRequiredAttributes(string attributes)
    {
        var resource = $$"""{"schemas":["{{UserSchema}}"],{{attributes}}}""";
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, resource)], default));
    }

    [Fact]
    public void UserAndGroupSchemasCannotBeMixedOrImplicit()
    {
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a").Replace(UserSchema, GroupSchema))], default));
        AssertRejected(() => ScimPageReader.ReadGroups([Page(1, 1, Group("a", "").Replace(GroupSchema, UserSchema))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, """{"id":"a","userName":"a","active":true}""")], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a").Replace(UserSchema, $"{UserSchema}\",\"{UserSchema}"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a").Replace(UserSchema, $"{UserSchema}\",\"{GroupSchema}"))], default));
    }

    [Fact]
    public void DepartmentMustBelongToDeclaredEnterpriseSchema()
    {
        string Enterprise(string value, bool declared = true) => $$"""
            {"schemas":["{{UserSchema}}"{{(declared ? $",\"{EnterpriseSchema}\"" : "")}}],
             "id":"a","userName":"a","active":true,"{{EnterpriseSchema}}":{{value}}}
            """;
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, Enterprise("""{"department":"A"}""", false))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, Enterprise("null"))], default));
        var missing = $$"""
            {"schemas":["{{UserSchema}}","{{EnterpriseSchema}}"],"id":"a","userName":"a","active":true}
            """;
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, missing)], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, Enterprise("""{"department":17}"""))], default));
        Assert.Null(Assert.Single(ScimPageReader.ReadUsers([Page(1, 1, Enterprise("{}"))], default)).Department);
        Assert.Null(Assert.Single(ScimPageReader.ReadUsers([Page(1, 1, Enterprise("""{"department":null}"""))], default)).Department);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"value\":\"a\"}")]
    [InlineData("{\"type\":\"User\"}")]
    [InlineData("{\"value\":\"a\",\"type\":\"Group\"}")]
    [InlineData("{\"value\":\"a\",\"type\":null}")]
    [InlineData("{\"value\":\"a\",\"type\":\"User\"},{\"value\":\"a\",\"type\":\"User\"}")]
    [InlineData("{\"value\":\"a\",\"VALUE\":\"b\",\"type\":\"User\"}")]
    [InlineData("\"a\"")]
    public void GroupMembersRequireDistinctExplicitUserReferences(string members)
    {
        AssertRejected(() => ScimPageReader.ReadGroups([Page(1, 1, Group("g", members))], default));
    }

    [Theory]
    [InlineData("\"id\":\"g\",\"displayName\":\"Team\"")]
    [InlineData("\"id\":\"g\",\"displayName\":\"Team\",\"members\":null")]
    [InlineData("\"id\":\"g\",\"displayName\":\"\",\"members\":[]")]
    [InlineData("\"id\":\"g\",\"members\":[]")]
    [InlineData("\"displayName\":\"Team\",\"members\":[]")]
    public void GroupsRequireCompleteAttributes(string attributes)
    {
        AssertRejected(() => ScimPageReader.ReadGroups([Page(1, 1, $$"""{"schemas":["{{GroupSchema}}"],{{attributes}}}""")], default));
    }

    [Fact]
    public void RejectsDuplicateAttributesIncludingEscapesCaseVariantsAndIgnoredObjects()
    {
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a", """, "a\u0043tive":false"""))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a", """, "unknown":[{"x":1,"X":2}]"""))], default));
        var page = Encoding.UTF8.GetString(Page(0, 1).Span).Replace("\"startIndex\":1", "\"startIndex\":1,\"STARTINDEX\":2");
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes(page)], default));
    }

    [Fact]
    public void SignificantStringsHaveBoundsAndDoNotExposeRawInputOnFailure()
    {
        var boundary = new string('a', 256);
        var user = Assert.Single(ScimPageReader.ReadUsers([Page(1, 1, User(boundary))], default));
        Assert.Equal(boundary, user.Id);
        var escapedBoundary = string.Concat(Enumerable.Repeat("\\u0061", 256));
        Assert.Equal(boundary, Assert.Single(ScimPageReader.ReadUsers([Page(1, 1, User(escapedBoundary))], default)).Id);
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User(boundary + "X"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("abc\\u0000def"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("abc\\u0085def"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("abc-bulkId-def"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("DO_NOT_PRINT\\uD800"))], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a", ",\"unknown\":\"DO_NOT_PRINT\\uD800\""))], default));
    }

    [Fact]
    public void RejectsMalformedJsonInvalidUtf8TrailingContentAndExcessiveDepth()
    {
        var bytes = Page(1, 1, User("DO_NOT_PRINT~")).ToArray();
        bytes[Array.IndexOf(bytes, (byte)'~')] = 0xff;
        AssertRejected(() => ScimPageReader.ReadUsers([bytes], default));
        var ignored = Page(1, 1, User("a", ",\"unknown\":\"DO_NOT_PRINT~\"")).ToArray();
        ignored[Array.IndexOf(ignored, (byte)'~')] = 0xff;
        AssertRejected(() => ScimPageReader.ReadUsers([ignored], default));
        var validPage = Encoding.UTF8.GetString(Page(0, 1).Span);
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes(validPage + "{}")], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes(validPage[..^1])], default));
        AssertRejected(() => ScimPageReader.ReadUsers([Bytes("/* non-JSON */" + validPage)], default));
        var deepValue = ",\"ignored\":" + new string('[', 20) + "0" + new string(']', 20);
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, User("a", deepValue))], default));
    }

    [Fact]
    public void ChecksDeclaredAndObservedResourceLimits()
    {
        AssertRejected(() => ScimPageReader.ReadUsers([Page(50_001, 1)], default));
        AssertRejected(() => ScimPageReader.ReadGroups([Page(10_001, 1)], default));
        var groups = Enumerable.Range(0, 10_001).Select(i => Group(i.ToString(), "")).ToArray();
        Assert.Equal(10_000, ScimPageReader.ReadGroups([Page(10_000, 1, groups[..^1])], default).Length);
        var tooMany = Encoding.UTF8.GetString(Page(10_000, 1, groups).Span)
            .Replace("\"itemsPerPage\":10001", "\"itemsPerPage\":10000");
        AssertRejected(() => ScimPageReader.ReadGroups([Bytes(tooMany)], default));
    }

    [Fact]
    public void UserLimitAppliesAcrossPagesAndAcceptsTheBoundary()
    {
        var users = Enumerable.Range(0, 50_001).Select(i => User(i.ToString())).ToArray();
        var first = Page(50_000, 1, users[..25_000]);
        var second = Page(50_000, 25_001, users[25_000..^1]);
        Assert.Equal(50_000, ScimPageReader.ReadUsers([first, second], default).Length);
        var tooMany = Encoding.UTF8.GetString(Page(50_000, 25_001, users[25_000..]).Span)
            .Replace("\"itemsPerPage\":25001", "\"itemsPerPage\":25000");
        AssertRejected(() => ScimPageReader.ReadUsers([first, Bytes(tooMany)], default));
    }

    [Fact]
    public void IgnoredObjectsCannotExceedThePropertyLimit()
    {
        var attributes = Enumerable.Range(0, 257).Select(i => $"\"x{i}\":0");
        var resource = User("a", ",\"ignored\":{" + string.Join(',', attributes) + "}");
        AssertRejected(() => ScimPageReader.ReadUsers([Page(1, 1, resource)], default));
    }

    [Fact]
    public void MemberLimitAppliesAcrossPagesAndAcceptsTheBoundary()
    {
        var members = string.Join(',', Enumerable.Range(0, 250_000).Select(i => $$"""{"value":"{{i}}","type":"User"}"""));
        var first = Page(2, 1, Group("a", members));
        var second = Page(2, 2, Group("b", members));
        var groups = ScimPageReader.ReadGroups([first, second], default);
        Assert.Equal(500_000, groups.Sum(group => group.Members.Length));
        var excess = Page(2, 2, Group("b", members + """,{"value":"one more","type":"User"}"""));
        AssertRejected(() => ScimPageReader.ReadGroups([first, excess], default));
    }

    [Fact]
    public void CancellationIsNotReportedAsInvalidData()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ScimPageReader.ReadUsers([Page(0, 1)], cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => ScimPageReader.ReadGroups([Page(0, 1)], cancellation.Token));
    }

    [Fact]
    public void CancellationBetweenPagesIsObserved()
    {
        using var cancellation = new CancellationTokenSource();
        var pages = new CancelOnSecondPage(Page(2, 1, User("a")), Page(2, 2, User("b")), cancellation);
        Assert.Throws<OperationCanceledException>(() => ScimPageReader.ReadUsers(pages, cancellation.Token));
    }

    private sealed class CancelOnSecondPage(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second,
        CancellationTokenSource cancellation) : IReadOnlyList<ReadOnlyMemory<byte>>
    {
        public int Count => 2;
        public ReadOnlyMemory<byte> this[int index] => index switch
        {
            0 => first,
            1 => second,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<ReadOnlyMemory<byte>> GetEnumerator()
        {
            yield return first;
            cancellation.Cancel();
            yield return second;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void AssertRejected(Action read)
    {
        var exception = Assert.Throws<InvalidDataException>(read);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("DO_NOT_PRINT", exception.ToString());
    }

    private static ReadOnlyMemory<byte> Page(int total, int start, params string[] resources) =>
        Bytes($$"""{"schemas":["{{ListSchema}}"],"totalResults":{{total}},"startIndex":{{start}},"itemsPerPage":{{resources.Length}},"Resources":[{{string.Join(',', resources)}}]}""");

    private static string User(string id, string extra = "") =>
        $$"""{"schemas":["{{UserSchema}}"],"id":"{{id}}","active":true,"userName":"{{id}}"{{extra}}}""";

    private static string Group(string id, string members) =>
        $$"""{"schemas":["{{GroupSchema}}"],"id":"{{id}}","displayName":"Team","members":[{{members}}]}""";

    private static ReadOnlyMemory<byte> Bytes(string json) => Encoding.UTF8.GetBytes(json);
}
