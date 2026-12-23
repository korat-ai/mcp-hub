using System.Text;
using Korat.Persistence.DirectoryImport;

namespace Korat.Persistence.Tests;

public sealed partial class ScimDirectoryImportTests
{
    private const string LdifGuid = "MyIRAFVEd2aImaq7zN3u/w==";
    private const string LdifUser = "dn: CN=Alice,DC=example,DC=invalid\nobjectClass: user\n" +
        "objectGUID:: " + LdifGuid + "\nuserAccountControl: 512\n";
    private const string LdifGroup = "dn: CN=Team,DC=example,DC=invalid\nobjectClass: group\n" +
        "objectGUID:: " + LdifGuid + "\ncn: Team\n";

    [Fact]
    public void LdifReaderPreservesExactDnsAndDecodesFoldedBase64AndAdGuid()
    {
        var dn = "CN=Мария,DC=example,DC=invalid";
        var encodedDn = Convert.ToBase64String(Encoding.UTF8.GetBytes(dn));
        var department = Convert.ToBase64String(Encoding.UTF8.GetBytes("Исследования"));
        // Encode the UTF-8 text as LDIF base64, and fold across a non-multiple of four boundary.
        var ldif = "VERSION: 1\r\n# Export\r\n # folded comment\r\n\r\n" +
            $"DN:: {encodedDn[..19]}\r\n {encodedDn[19..]}\r\n" +
            "objectClass: person\r\nOBJECTCLASS: OrganizationalPerson\r\nObjectClass: top\r\n" +
            "objectClass: User\r\n" +
            $"OBJECTGUID:: {LdifGuid[..13]}\r\n {LdifGuid[13..]}\r\n" +
            $"Department:: {department}\r\nuserAccountControl: 66050\r\ncn: optional\r\n\r\n" +
            $"dn: CN=Team,DC=example,DC=invalid\r\nobjectClass: top\r\nobjectClass: GROUP\r\n" +
            "objectGUID:: Z0UjAauJ782v6Sg3RldPQA==\r\ncn: Team\r\n" +
            $"member:: {encodedDn}\r\nmember: CN=alice,DC=example,DC=invalid\r\n";

        var records = ReadLdif(ldif);
        Assert.Collection(records,
            record =>
            {
                Assert.Equal(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), record.ObjectGuid);
                Assert.Equal(dn, record.DistinguishedName);
                Assert.False(record.Active);
                Assert.Equal("Исследования", record.Department);
                Assert.Null(record.GroupName);
                Assert.Empty(record.Members);
            },
            record =>
            {
                Assert.Equal("CN=Team,DC=example,DC=invalid", record.DistinguishedName);
                Assert.Null(record.Active);
                Assert.Null(record.Department);
                Assert.Equal("Team", record.GroupName);
                Assert.Equal(new[] { dn, "CN=alice,DC=example,DC=invalid" }, record.Members);
            });
    }

    [Fact]
    public void LdifReaderAllowsProjectedActiveUsersAndEmptyGroupsWithoutVersion()
    {
        var records = ReadLdif(LdifUser + "\n" + LdifGroup);
        Assert.Collection(records,
            user =>
            {
                Assert.True(user.Active);
                Assert.Null(user.Department);
                Assert.Null(user.GroupName);
                Assert.Empty(user.Members);
            },
            group => Assert.Empty(group.Members));
    }

    [Fact]
    public void LdifReaderRequiresExplicitVersionForEmptyExports()
    {
        Assert.Empty(ReadLdif("version: 1\n"));
        Assert.Empty(ReadLdif("# Export\nversion: 1\r\n\r\n"));
        AssertBadLdif("");
        AssertBadLdif("\n# Export\n");
    }

    [Theory]
    [InlineData("version: 2\n")]
    [InlineData("version: 01\n")]
    [InlineData("version:: MQ==\n")]
    [InlineData("version: 1\nversion: 1\n")]
    [InlineData("version: 1")]
    [InlineData("version: 1\r")]
    [InlineData("version: 1\r\r\n")]
    [InlineData("version: 1\n ")]
    [InlineData(" version: 1\n")]
    [InlineData("version: 1\n\n continued\n")]
    [InlineData("version: 1\n\tcontinued\n")]
    public void LdifReaderRejectsMalformedHeadersAndPhysicalLines(string ldif) => AssertBadLdif(ldif);

    [Theory]
    [InlineData("dn: CN=Other,DC=example,DC=invalid\n")]
    [InlineData("OBJECTguid:: MyIRAFVEd2aImaq7zN3u/w==\n")]
    [InlineData("USERACCOUNTCONTROL: 514\n")]
    [InlineData("objectClass: USER\n")]
    [InlineData("objectClass: computer\n")]
    [InlineData("objectClass: group\n")]
    [InlineData("objectClass: person\n")]
    [InlineData("department: First\nDEPARTMENT: Second\n")]
    [InlineData("cn: First\nCN: Second\n")]
    [InlineData("member: CN=Other,DC=example,DC=invalid\n")]
    [InlineData("version: 1\n")]
    [InlineData("employeeNumber: 1234\n")]
    [InlineData("member;range=0-1499: CN=Other,DC=example,DC=invalid\n")]
    [InlineData("department;lang-en: Research\n")]
    [InlineData("department:< file:///never-read\n")]
    [InlineData("department: <file:///never-read\n")]
    [InlineData("changetype: delete\n")]
    [InlineData("control: 1.2.3\n")]
    [InlineData("department : Research\n")]
    [InlineData("department:: eA= =\n")]
    [InlineData("department:: eB==\n")]
    [InlineData("department:: /w==\n")]
    [InlineData("department:: AA==\n")]
    [InlineData("department:: Cg==\n")]
    [InlineData("department:: 4oCo\n")]
    [InlineData("department: Исследования\n")]
    [InlineData("department: \n")]
    [InlineData("department:: ICA=\n")]
    public void LdifReaderRejectsUnsupportedOrAmbiguousUserAttributes(string attributes) =>
        AssertBadLdif(LdifUser + attributes);

    [Theory]
    [InlineData("objectGUID: 00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData("objectGUID:: AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("objectGUID:: MyIRAFVEd2aImaq7zN3u/w")]
    [InlineData("objectGUID:: MyIRAFVEd2aImaq7zN3u/w=A")]
    [InlineData("objectGUID:: MyIRAFVEd2aImaq7zN3u/1==")]
    [InlineData("objectGUID:: Zm9v")]
    [InlineData("objectGUID:: MyIRAFVEd2aImaq7zN3u/wM=")]
    public void LdifReaderRejectsInvalidObjectGuid(string replacement) =>
        AssertBadLdif(LdifUser.Replace($"objectGUID:: {LdifGuid}", replacement));

    [Theory]
    [InlineData("-512")]
    [InlineData("+512")]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("0x200")]
    [InlineData("512.0")]
    [InlineData("512 ")]
    [InlineData("2147484160")]
    [InlineData("4608")]
    [InlineData("768")]
    [InlineData("8704")]
    [InlineData("2560")]
    [InlineData("131584")]
    [InlineData("67109376")]
    public void LdifReaderRejectsInvalidOrNonNormalAccountFlags(string flags) =>
        AssertBadLdif(LdifUser.Replace("userAccountControl: 512", $"userAccountControl: {flags}"));

    [Theory]
    [InlineData("userAccountControl: 512\n")]
    [InlineData("department: Research\n")]
    [InlineData("objectClass: user\n")]
    [InlineData("cn: Other\n")]
    [InlineData("objectClass: person\n")]
    [InlineData("member;range=0-*: CN=Other,DC=example,DC=invalid\n")]
    [InlineData("member:: IA==\n")]
    public void LdifReaderRejectsInconsistentGroupAttributes(string attributes) =>
        AssertBadLdif(LdifGroup + attributes);

    [Fact]
    public void LdifReaderRequiresAllProjectedAttributesForEachType()
    {
        AssertBadLdif(LdifUser.Replace("objectClass: user\n", ""));
        AssertBadLdif(LdifUser.Replace($"objectGUID:: {LdifGuid}\n", ""));
        AssertBadLdif(LdifUser.Replace("userAccountControl: 512\n", ""));
        AssertBadLdif(LdifUser.Replace("dn: CN=Alice,DC=example,DC=invalid\n", ""));
        AssertBadLdif(LdifGroup.Replace("cn: Team\n", ""));
        AssertBadLdif(LdifUser + LdifGroup); // Separate entries require a blank line.
        AssertBadLdif(LdifUser.TrimEnd('\n')); // Each physical line requires LF.
        AssertBadLdif(LdifUser.Replace("dn: CN=Alice,DC=example,DC=invalid", "dn: "));
    }

    [Fact]
    public void LdifReaderRejectsInvalidUtf8EvenInCommentsAndDoesNotIncludeInputInErrors()
    {
        var malformed = Encoding.UTF8.GetBytes(LdifUser).Concat(new byte[] { (byte)'#', 0xC0, 0x80, 0x0A }).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => AdLdifReader.Read(malformed, default));
        Assert.Null(error.InnerException);
        var sensitive = "synthetic-input-marker";
        error = Assert.Throws<InvalidDataException>(() => ReadLdif(LdifUser + sensitive + "\n"));
        Assert.DoesNotContain(sensitive, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void LdifReaderEnforcesStringAndDnLimitsBeforeCreatingRecords()
    {
        var atLimit = new string('a', 256);
        Assert.Equal(atLimit, Assert.Single(ReadLdif(LdifUser + $"department: {atLimit}\n")).Department);
        AssertBadLdif(LdifUser + $"department: {atLimit}a\n");
        AssertBadLdif(LdifGroup.Replace("cn: Team", $"cn: {atLimit}a"));

        var dn = "CN=" + new string('a', 4088) + ",DC=a";
        Assert.Equal(dn, Assert.Single(ReadLdif(LdifUser.Replace("CN=Alice,DC=example,DC=invalid", dn))).DistinguishedName);
        AssertBadLdif(LdifUser.Replace("CN=Alice,DC=example,DC=invalid", dn + "a"));
        AssertBadLdif(LdifGroup + $"member: {dn}a\n");

        // Three UTF-8 bytes per UTF-16 code unit, the longest accepted unfolded text encoding.
        var encodedDn = Convert.ToBase64String(Encoding.UTF8.GetBytes("CN=" + new string('頁', 4088) + ",DC=a"));
        Assert.Single(ReadLdif(LdifUser.Replace("dn: CN=Alice,DC=example,DC=invalid", $"dn:: {encodedDn}")));
        AssertBadLdif(LdifGroup + "member: " + new string('a', 20_000) + "\n");
    }

    [Theory]
    [InlineData("Betty")]
    [InlineData("CN=Betty\\")]
    [InlineData(@"CN=\41nna,DC=test")]
    [InlineData(@"CN=Anna\, Smith,DC=test")]
    [InlineData(@"CN=Anna\2C Smith,DC=test")]
    [InlineData("CN=Anna+UID=3,DC=test")]
    [InlineData("CN=Anna,,DC=test")]
    [InlineData("CN=Anna ,DC=test")]
    [InlineData("CN=Anna  Smith,DC=test")]
    [InlineData("CN= Anna,DC=test")]
    [InlineData("CN=,DC=test")]
    [InlineData("CN=Anna,DC=-example")]
    [InlineData("CN=Anna,DC=example,OU=Test")]
    [InlineData("CN=Anna,OU=Test")]
    [InlineData("OU=Users,DC=test")]
    [InlineData("CN=Anna,DC=test,")]
    [InlineData("CN=Anna,DC=test\\")]
    [InlineData("CN=Jose\u0301,DC=test")]
    [InlineData("CN=Ａnna,DC=test")]
    public void LdifReaderRejectsUnsupportedDnsInObjectsAndLinks(string dn)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(dn));
        AssertBadLdif(LdifUser.Replace("dn: CN=Alice,DC=example,DC=invalid", $"dn:: {encoded}"));
        AssertBadLdif(LdifGroup + $"member:: {encoded}\n");
    }

    [Theory]
    [InlineData(50_000, LdifUser)]
    [InlineData(10_000, LdifGroup)]
    public void LdifReaderEnforcesProjectedObjectLimits(int limit, string record)
    {
        // Identity and duplicate-record checks occur in the adapter.
        var repeated = string.Concat(Enumerable.Repeat(record + "\n", limit));
        Assert.Equal(limit, ReadLdif(repeated).Count);
        AssertBadLdif(repeated + record);
    }

    [Fact]
    public void LdifReaderEnforcesMembershipEdgeLimitAcrossRecords()
    {
        const string edge = "member: CN=Alice,DC=example,DC=invalid\n";
        var members = string.Concat(Enumerable.Repeat(edge, 250_000));
        var content = LdifGroup + members + "\n" + LdifGroup + members;
        Assert.Equal(500_000, ReadLdif(content).Sum(record => record.Members.Length));
        AssertBadLdif(content + edge);
    }

    [Fact]
    public void LdifReaderObservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => AdLdifReader.Read(Encoding.UTF8.GetBytes(LdifUser), cancellation.Token));
    }

    private static IReadOnlyList<AdLdifEntry> ReadLdif(string ldif) => AdLdifReader.Read(Encoding.UTF8.GetBytes(ldif), default);

    private static void AssertBadLdif(string ldif) => Assert.Throws<InvalidDataException>(() => ReadLdif(ldif));
}
