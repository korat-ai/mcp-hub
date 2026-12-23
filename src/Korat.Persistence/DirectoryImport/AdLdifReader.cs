using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Korat.Persistence.DirectoryImport;

internal sealed record AdLdifEntry(Guid ObjectGuid, string DistinguishedName, bool? Active,
    string? Department, string? GroupName, ImmutableArray<string> Members);

/// <summary>
/// Reads a bounded AD user/group projection of RFC 2849 LDIF content. The caller owns snapshot
/// completeness, duplicate-object detection and membership resolution by exact distinguished name.
/// Only projected attributes and inline values are allowed. No LDAP or external value lookup occurs.
/// </summary>
internal static class AdLdifReader
{
    private const int MaxContentBytes = 64 * 1024 * 1024;
    private const int MaxUsers = 50_000;
    private const int MaxGroups = 10_000;
    private const int MaxMembers = 500_000;
    private const int MaxStringLength = 256;
    private const int MaxDnLength = 4_096;
    // A UTF-16 code unit can encode to at most three UTF-8 bytes, or four base64 characters.
    private const int MaxLogicalLineBytes = 4 * MaxDnLength + 64;
    private const int AccountDisable = 0x0002;
    private const int NormalAccount = 0x0200;
    private const int OtherAccountTypes = 0x0100 | 0x0800 | 0x1000 | 0x2000 | 0x20000 | 0x04000000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static IReadOnlyList<AdLdifEntry> Read(ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (content.Length > MaxContentBytes)
            throw Invalid("The AD LDIF export exceeds its byte limit.");

        var entries = new List<AdLdifEntry>();
        var users = 0;
        var groups = 0;
        var members = 0;
        var hasVersion = false;
        EntryBuilder? entry = null;
        var remaining = content.Span;
        Span<byte> buffer = stackalloc byte[MaxLogicalLineBytes];

        try
        {
            while (!remaining.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                var length = ReadLogicalLine(ref remaining, buffer, ct);
                var line = StrictUtf8.GetString(buffer[..length]).AsSpan();

                if (line.IsEmpty)
                {
                    FinishEntry();
                    continue;
                }
                if (line[0] == '#')
                    continue;

                var separator = line.IndexOf(':');
                if (separator <= 0 || !AsciiLetters(line[..separator]))
                    throw Invalid("An AD LDIF attribute name is invalid.");

                var attribute = line[..separator].ToString().ToLowerInvariant();
                var value = line[(separator + 1)..];
                var base64 = !value.IsEmpty && value[0] == ':';
                if (base64)
                    value = value[1..];
                else if (!value.IsEmpty && value[0] == '<')
                    throw Invalid("An AD LDIF external value is forbidden.");
                // RFC 2849 FILL consists of ASCII spaces.
                value = value.TrimStart(' ');

                if (attribute == "version")
                {
                    if (hasVersion || entry is not null || entries.Count != 0 || base64 ||
                        !value.SequenceEqual("1"))
                        throw Invalid("The AD LDIF version is invalid.");
                    hasVersion = true;
                    continue;
                }

                if (entry is null)
                {
                    if (attribute != "dn")
                        throw Invalid("An AD LDIF entry must begin with its distinguished name.");
                    entry = new EntryBuilder(ReadDn(value, base64));
                    continue;
                }

                switch (attribute)
                {
                    case "objectclass":
                        entry.AddClass(ReadText(value, base64, MaxStringLength));
                        break;
                    case "objectguid":
                        RequireAbsent(entry.ObjectGuid);
                        entry.ObjectGuid = ReadGuid(value, base64);
                        break;
                    case "useraccountcontrol":
                        RequireAbsent(entry.AccountControl);
                        entry.AccountControl = ReadAccountControl(ReadText(value, base64, MaxStringLength));
                        break;
                    case "department":
                        RequireAbsent(entry.Department);
                        entry.Department = ReadText(value, base64, MaxStringLength);
                        break;
                    case "cn":
                        RequireAbsent(entry.CommonName);
                        entry.CommonName = ReadText(value, base64, MaxStringLength);
                        break;
                    case "member":
                        if (++members > MaxMembers)
                            throw Invalid("The AD LDIF export exceeds its membership limit.");
                        entry.AddMember(ReadDn(value, base64));
                        break;
                    default:
                        throw Invalid("An AD LDIF entry contains an unsupported attribute.");
                }
            }

            FinishEntry();
        }
        catch (Exception exception) when (exception is DecoderFallbackException or FormatException)
        {
            // Encoding exceptions can contain bytes or other parts of the original export.
            throw Invalid("The AD LDIF export contains invalid value encoding.");
        }

        ct.ThrowIfCancellationRequested();
        if (entries.Count == 0 && !hasVersion)
            throw Invalid("The empty AD LDIF export has no explicit version.");
        return entries;

        void FinishEntry()
        {
            if (entry is null)
                return;

            var parsed = entry.Build();
            if (parsed.Active is not null ? ++users > MaxUsers : ++groups > MaxGroups)
                throw Invalid("The AD LDIF export exceeds its object limit.");
            entries.Add(parsed);
            entry = null;
        }
    }

    private static int ReadLogicalLine(ref ReadOnlySpan<byte> remaining, scoped Span<byte> buffer, CancellationToken ct)
    {
        var length = 0;
        var continued = false;
        do
        {
            ct.ThrowIfCancellationRequested();
            var end = remaining.IndexOf((byte)'\n');
            if (end < 0)
                throw Invalid("An AD LDIF physical line is unterminated.");
            var physical = remaining[..end];
            remaining = remaining[(end + 1)..];
            if (!physical.IsEmpty && physical[^1] == (byte)'\r')
                physical = physical[..^1];
            if (physical.Contains((byte)'\r'))
                throw Invalid("An AD LDIF physical line contains an invalid line ending.");

            if (continued)
            {
                if (length == 0 || physical.Length <= 1)
                    throw Invalid("An AD LDIF line continuation is invalid.");
                physical = physical[1..];
            }
            else if (!physical.IsEmpty && physical[0] == (byte)' ')
            {
                throw Invalid("An AD LDIF line continuation has no preceding line.");
            }

            if (physical.Length > buffer.Length - length)
                throw Invalid("An AD LDIF logical line exceeds its length limit.");
            physical.CopyTo(buffer[length..]);
            length += physical.Length;
            continued = !remaining.IsEmpty && remaining[0] == (byte)' ';
        } while (continued);

        return length;
    }

    private static bool AsciiLetters(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
            if (c is not (>= 'A' and <= 'Z') and not (>= 'a' and <= 'z'))
                return false;
        return true;
    }

    private static string ReadText(ReadOnlySpan<char> value, bool base64, int maximumLength)
    {
        string text;
        if (base64)
        {
            // Bound before allocating the decoded value. This is a bound on UTF-8, not on UTF-16.
            if (value.Length > 4 * maximumLength)
                throw Invalid("An AD LDIF attribute exceeds its string limit.");
            text = StrictUtf8.GetString(ReadBase64(value));
        }
        else
        {
            // Non-ASCII or leading ':' or '<' must use base64 per RFC 2849 SAFE-STRING.
            if (!value.IsEmpty && value[0] is ':' or '<')
                throw Invalid("An AD LDIF inline attribute value is invalid.");
            foreach (var c in value)
                if (c > 0x7f)
                    throw Invalid("An AD LDIF inline attribute value is invalid.");
            text = value.ToString();
        }

        if (text.Length > maximumLength || string.IsNullOrWhiteSpace(text) ||
            text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw Invalid("An AD LDIF attribute has an invalid string value.");
        return text;
    }

    // Restrict the export to one unescaped spelling per name. Matching arbitrary RFC 4514
    // strings for equality would require the directory's schema and matching rules.
    private static string ReadDn(ReadOnlySpan<char> value, bool base64)
    {
        var dn = ReadText(value, base64, MaxDnLength);
        if (!dn.IsNormalized(NormalizationForm.FormKC))
            throw Invalid("Unsupported AD name normalization.");
        var first = true;
        var inDomain = false;
        var text = dn.AsSpan();
        foreach (var range in text.Split(','))
        {
            var part = text[range];
            var domain = part.StartsWith("DC=", StringComparison.OrdinalIgnoreCase);
            var common = part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase);
            var unit = part.StartsWith("OU=", StringComparison.OrdinalIgnoreCase);
            if (part.Length < 4 || (first && !common) || (inDomain && !domain) ||
                !(common || unit || domain))
                throw Invalid("Unsupported AD name component.");

            var name = part[3..];
            if (name[0] == ' ' || name[^1] == ' ' || name.Contains("  ", StringComparison.Ordinal))
                throw Invalid("Invalid AD name spacing.");
            if (domain)
            {
                if (name[0] == '-' || name[^1] == '-' || name.Length > 63)
                    throw Invalid("Invalid AD domain label.");
                foreach (var c in name)
                    if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                        throw Invalid("Unsupported AD domain character.");
            }
            else
            {
                foreach (var rune in name.EnumerateRunes())
                    if (!Rune.IsLetterOrDigit(rune) && rune.Value is not (' ' or '-' or '_' or '.' or '\'' or '(' or ')' or '@'))
                        throw Invalid("Unsupported AD name character.");
            }
            first = false;
            inDomain = domain;
        }
        if (!inDomain) throw Invalid("Missing AD domain.");
        return dn;
    }

    private static byte[] ReadBase64(ReadOnlySpan<char> value)
    {
        var decoded = Convert.FromBase64String(value.ToString());
        // Convert permits whitespace and non-canonical padding bits. The LDIF value must be one
        // unambiguous base64 token after unfolding.
        if (!Convert.ToBase64String(decoded).AsSpan().SequenceEqual(value))
            throw Invalid("An AD LDIF attribute has non-canonical base64 encoding.");
        return decoded;
    }

    private static Guid ReadGuid(ReadOnlySpan<char> value, bool base64)
    {
        if (!base64 || value.Length != 24)
            throw Invalid("An AD LDIF entry has an invalid objectGUID.");
        var decoded = ReadBase64(value);
        if (decoded.Length != 16)
            throw Invalid("An AD LDIF entry has an invalid objectGUID.");
        // AD's binary objectGUID uses the mixed-endian GUID byte representation.
        var guid = new Guid(decoded, bigEndian: false);
        if (guid == Guid.Empty)
            throw Invalid("An AD LDIF entry has an invalid objectGUID.");
        return guid;
    }

    private static int ReadAccountControl(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ||
            (flags & NormalAccount) == 0 || (flags & OtherAccountTypes) != 0)
            throw Invalid("An AD LDIF user has an invalid userAccountControl.");
        return flags;
    }

    private static void RequireAbsent(object? value)
    {
        if (value is not null)
            throw Invalid("An AD LDIF entry repeats a single-valued attribute.");
    }

    [Flags]
    private enum ObjectClass
    {
        Top = 1,
        Person = 2,
        OrganizationalPerson = 4,
        User = 8,
        Group = 16,
        FullUser = Top | Person | OrganizationalPerson | User,
        FullGroup = Top | Group
    }

    private sealed class EntryBuilder(string distinguishedName)
    {
        private ObjectClass _classes;
        private ImmutableArray<string>.Builder? _members;

        internal Guid? ObjectGuid { get; set; }
        internal int? AccountControl { get; set; }
        internal string? Department { get; set; }
        internal string? CommonName { get; set; }

        internal void AddClass(string value)
        {
            if (!AsciiLetters(value))
                throw Invalid("An AD LDIF entry has an unsupported object class.");
            var objectClass = value.ToLowerInvariant() switch
            {
                "top" => ObjectClass.Top,
                "person" => ObjectClass.Person,
                "organizationalperson" => ObjectClass.OrganizationalPerson,
                "user" => ObjectClass.User,
                "group" => ObjectClass.Group,
                _ => throw Invalid("An AD LDIF entry has an unsupported object class.")
            };
            if ((_classes & objectClass) != 0)
                throw Invalid("An AD LDIF entry repeats an object class.");
            _classes |= objectClass;
        }

        internal void AddMember(string member) => (_members ??= ImmutableArray.CreateBuilder<string>()).Add(member);

        internal AdLdifEntry Build()
        {
            if (ObjectGuid is not { } guid)
                throw Invalid("An AD LDIF entry has no objectGUID.");
            if (_classes is ObjectClass.User or ObjectClass.FullUser && AccountControl is { } flags && _members is null)
                return new AdLdifEntry(guid, distinguishedName, (flags & AccountDisable) == 0, Department, null, []);
            if (_classes is ObjectClass.Group or ObjectClass.FullGroup && AccountControl is null &&
                Department is null && CommonName is not null)
                return new AdLdifEntry(guid, distinguishedName, null, null, CommonName, _members?.ToImmutable() ?? []);
            throw Invalid("An AD LDIF entry has incomplete or inconsistent attributes.");
        }
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
