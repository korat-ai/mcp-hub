using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Korat.Persistence.DirectoryImport;

internal sealed record ScimUser(string Id, bool Active, string? Department);
internal sealed record ScimGroup(string Id, string DisplayName, ImmutableArray<string> Members);

/// <summary>
/// Reads a bounded, projected SCIM 2.0 export from bytes already frozen and verified by the caller.
/// RFC 7643 sections 2, 3 and 4 and RFC 7644 section 3.4.2 define the resource and response shapes.
/// This import profile requires explicit pagination metadata even for a single page, an explicit
/// empty Resources array for an empty collection, and complete, explicitly typed flat membership.
/// It recognizes the core User and Group schemas and the enterprise User extension. Other attributes
/// are syntactically validated and ignored. IDs retain their exact case; schema URIs must be canonical.
/// Neither the userName nor the reference or display attributes of a member establish identity.
/// </summary>
internal static class ScimPageReader
{
    private const string ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse";
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string EnterpriseSchema = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";
    private const string EnterpriseAttribute = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:user";
    private const int MaxUsers = 50_000;
    private const int MaxGroups = 10_000;
    private const int MaxMembers = 500_000;
    private const int MaxStringLength = 256;
    private const int MaxObjectProperties = 256;
    private const int MaxDepth = 16;

    private delegate T ReadResource<T>(ref JsonCursor json, ref int remainingMembers);

    internal static ImmutableArray<ScimUser> ReadUsers(IReadOnlyList<ReadOnlyMemory<byte>> pages,
        CancellationToken ct) => ReadPages<ScimUser>(pages, MaxUsers, ReadUser, user => user.Id, ct);

    internal static ImmutableArray<ScimGroup> ReadGroups(IReadOnlyList<ReadOnlyMemory<byte>> pages,
        CancellationToken ct) => ReadPages<ScimGroup>(pages, MaxGroups, ReadGroup, group => group.Id, ct);

    private static ImmutableArray<T> ReadPages<T>(IReadOnlyList<ReadOnlyMemory<byte>> pages, int maxResources,
        ReadResource<T> readResource, Func<T, string> getId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pages.Count == 0)
            throw Invalid("The SCIM export contains no pages.");

        var resources = ImmutableArray.CreateBuilder<T>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int? expectedTotal = null;
        var remainingMembers = MaxMembers;

        try
        {
            foreach (var page in pages)
            {
                var json = new JsonCursor(page.Span, ct);
                json.Next();
                json.Require(JsonTokenType.StartObject);

                var properties = NewProperties();
                int? total = null;
                int? start = null;
                int? items = null;
                var previousCount = resources.Count;

                while (json.Next() != JsonTokenType.EndObject)
                {
                    switch (json.Property(properties))
                    {
                        case "schemas":
                            ReadSchemas(ref json, ListSchema);
                            break;
                        case "totalresults":
                            total = json.NonNegativeInteger(maxResources);
                            break;
                        case "startindex":
                            start = json.NonNegativeInteger(maxResources + 1);
                            break;
                        case "itemsperpage":
                            items = json.NonNegativeInteger(maxResources);
                            break;
                        case "resources":
                            json.Require(JsonTokenType.StartArray);
                            while (json.Next() != JsonTokenType.EndArray)
                            {
                                if (resources.Count >= maxResources)
                                    throw Invalid("The SCIM export exceeds its resource limit.");
                                var resource = readResource(ref json, ref remainingMembers);
                                if (!ids.Add(getId(resource)))
                                    throw Invalid("The SCIM export repeats a resource ID.");
                                resources.Add(resource);
                            }
                            break;
                        default:
                            IgnoreValue(ref json);
                            break;
                    }
                }

                if (json.MoveNext())
                    throw Invalid("A SCIM page contains extra JSON content.");

                var count = resources.Count - previousCount;
                if (!properties.Contains("schemas") || !properties.Contains("resources") || total is null ||
                    start != previousCount + 1 || items != count || resources.Count > total.Value ||
                    (expectedTotal is not null && expectedTotal != total) ||
                    (count == 0 && (total != 0 || pages.Count != 1)))
                    throw Invalid("The SCIM page metadata is incomplete or inconsistent.");

                expectedTotal = total;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // Parser exceptions can contain names, paths or values from the input.
            throw Invalid("The SCIM export contains invalid JSON.");
        }

        ct.ThrowIfCancellationRequested();
        if (resources.Count != expectedTotal)
            throw Invalid("The SCIM export is incomplete.");
        return resources.ToImmutable();
    }

    private static ScimUser ReadUser(ref JsonCursor json, ref int remainingMembers)
    {
        json.Require(JsonTokenType.StartObject);
        var properties = NewProperties();
        string? id = null;
        bool? active = null;
        string? department = null;
        var enterpriseDeclared = false;

        while (json.Next() != JsonTokenType.EndObject)
        {
            switch (json.Property(properties))
            {
                case "schemas":
                    enterpriseDeclared = ReadSchemas(ref json, UserSchema, EnterpriseSchema);
                    break;
                case "id":
                    id = ReadId(ref json);
                    break;
                case "username":
                    _ = json.String();
                    break;
                case "active":
                    active = json.Boolean();
                    break;
                case EnterpriseAttribute:
                    department = ReadDepartment(ref json);
                    break;
                case "department":
                    throw Invalid("A SCIM department must belong to the enterprise User extension.");
                case "meta":
                    ReadMeta(ref json, "User");
                    break;
                default:
                    IgnoreValue(ref json);
                    break;
            }
        }

        if (id is null || active is null || !properties.Contains("schemas") || !properties.Contains("userName") ||
            properties.Contains(EnterpriseAttribute) != enterpriseDeclared)
            throw Invalid("A SCIM User has incomplete or inconsistent required attributes.");

        return new ScimUser(id, active.Value, department);
    }

    private static string? ReadDepartment(ref JsonCursor json)
    {
        json.Require(JsonTokenType.StartObject);
        var properties = NewProperties();
        string? department = null;
        while (json.Next() != JsonTokenType.EndObject)
        {
            if (json.Property(properties) == "department")
            {
                // RFC 7643 section 2.5 allows null for an unassigned optional attribute.
                if (json.TokenType != JsonTokenType.Null)
                    department = json.String();
            }
            else
            {
                IgnoreValue(ref json);
            }
        }
        return department;
    }

    private static ScimGroup ReadGroup(ref JsonCursor json, ref int remainingMembers)
    {
        json.Require(JsonTokenType.StartObject);
        var properties = NewProperties();
        string? id = null;
        string? displayName = null;
        ImmutableArray<string> members = default;

        while (json.Next() != JsonTokenType.EndObject)
        {
            switch (json.Property(properties))
            {
                case "schemas":
                    ReadSchemas(ref json, GroupSchema);
                    break;
                case "id":
                    id = ReadId(ref json);
                    break;
                case "displayname":
                    displayName = json.String();
                    break;
                case "members":
                    members = ReadMembers(ref json, ref remainingMembers);
                    break;
                case "meta":
                    ReadMeta(ref json, "Group");
                    break;
                default:
                    IgnoreValue(ref json);
                    break;
            }
        }

        if (id is null || displayName is null || members.IsDefault || !properties.Contains("schemas"))
            throw Invalid("A SCIM Group has incomplete required attributes.");
        return new ScimGroup(id, displayName, members);
    }

    private static ImmutableArray<string> ReadMembers(ref JsonCursor json, ref int remainingMembers)
    {
        json.Require(JsonTokenType.StartArray);
        var members = ImmutableArray.CreateBuilder<string>();
        var memberIds = new HashSet<string>(StringComparer.Ordinal);
        while (json.Next() != JsonTokenType.EndArray)
        {
            if (remainingMembers == 0)
                throw Invalid("The SCIM export exceeds its group membership limit.");

            json.Require(JsonTokenType.StartObject);
            var properties = NewProperties();
            string? member = null;
            var typedUser = false;
            while (json.Next() != JsonTokenType.EndObject)
            {
                switch (json.Property(properties))
                {
                    case "value":
                        member = ReadId(ref json);
                        break;
                    case "type":
                        typedUser = string.Equals(json.String(), "User", StringComparison.OrdinalIgnoreCase);
                        break;
                    default:
                        IgnoreValue(ref json);
                        break;
                }
            }

            if (member is null || !typedUser)
                throw Invalid("A SCIM Group member must explicitly identify a User.");
            if (!memberIds.Add(member))
                throw Invalid("A SCIM Group repeats a member ID.");
            members.Add(member);
            remainingMembers--;
        }
        return members.ToImmutable();
    }

    private static bool ReadSchemas(ref JsonCursor json, string required, string? optional = null)
    {
        json.Require(JsonTokenType.StartArray);
        var hasRequired = false;
        var hasOptional = false;
        while (json.Next() != JsonTokenType.EndArray)
        {
            var schema = json.String();
            if (schema == required && !hasRequired)
                hasRequired = true;
            else if (schema == optional && !hasOptional)
                hasOptional = true;
            else
                throw Invalid("A SCIM resource declares an unsupported or duplicate schema.");
        }
        if (!hasRequired)
            throw Invalid("A SCIM resource lacks the required schema.");
        return hasOptional;
    }

    private static void ReadMeta(ref JsonCursor json, string resourceType)
    {
        json.Require(JsonTokenType.StartObject);
        var properties = NewProperties();
        while (json.Next() != JsonTokenType.EndObject)
        {
            if (json.Property(properties) == "resourcetype")
            {
                if (json.String() != resourceType)
                    throw Invalid("A SCIM resource declares an inconsistent resource type.");
            }
            else
            {
                IgnoreValue(ref json);
            }
        }
    }

    private static string ReadId(ref JsonCursor json)
    {
        var id = json.String();
        if (id.Contains("bulkId", StringComparison.OrdinalIgnoreCase))
            throw Invalid("A SCIM resource identifier contains a reserved keyword.");
        return id;
    }

    private static HashSet<string> NewProperties() => new(StringComparer.OrdinalIgnoreCase);

    // Even ignored objects cannot contain duplicate attributes or malformed JSON strings. The
    // caller bounds the page bytes, and only the current token and object names are decoded here.
    private static void IgnoreValue(ref JsonCursor json)
    {
        switch (json.TokenType)
        {
            case JsonTokenType.StartObject:
                var properties = NewProperties();
                while (json.Next() != JsonTokenType.EndObject)
                {
                    json.Property(properties);
                    IgnoreValue(ref json);
                }
                break;
            case JsonTokenType.StartArray:
                while (json.Next() != JsonTokenType.EndArray)
                    IgnoreValue(ref json);
                break;
            case JsonTokenType.String:
                json.ValidateIgnoredString();
                break;
        }
    }

    private static InvalidDataException Invalid(string reason) => new(reason);

    private ref struct JsonCursor
    {
        private Utf8JsonReader _reader;
        private readonly CancellationToken _ct;

        internal JsonCursor(ReadOnlySpan<byte> bytes, CancellationToken ct)
        {
            _reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxDepth });
            _ct = ct;
        }

        internal JsonTokenType TokenType => _reader.TokenType;

        internal bool MoveNext()
        {
            _ct.ThrowIfCancellationRequested();
            return _reader.Read();
        }

        internal JsonTokenType Next() => MoveNext() ? TokenType : throw Invalid("A SCIM page ends prematurely.");

        internal void Require(JsonTokenType type)
        {
            if (TokenType != type)
                throw Invalid("A SCIM attribute has an unexpected JSON type.");
        }

        internal string Property(HashSet<string> properties)
        {
            Require(JsonTokenType.PropertyName);
            var name = BoundedString();
            if (name.Any(c => !char.IsAscii(c) || char.IsWhiteSpace(c)))
                throw Invalid("A SCIM object has an invalid attribute name.");
            if (properties.Count >= MaxObjectProperties)
                throw Invalid("A SCIM object exceeds its attribute limit.");
            if (!properties.Add(name))
                throw Invalid("A SCIM object repeats an attribute.");
            Next();
            return name.ToLowerInvariant();
        }

        internal string String()
        {
            Require(JsonTokenType.String);
            return BoundedString();
        }

        private string BoundedString()
        {
            // A UTF-16 code unit can be represented by at most six JSON bytes (\uXXXX).
            // Bound before allocating while still accepting escaped representations at the limit.
            if (_reader.ValueSpan.Length > MaxStringLength * 6)
                throw Invalid("A SCIM attribute exceeds its string limit.");
            var value = _reader.GetString()!;
            if (value.Length > MaxStringLength || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
                throw Invalid("A SCIM attribute has an invalid string value.");
            return value;
        }

        internal void ValidateIgnoredString() => _ = _reader.GetString();

        internal int NonNegativeInteger(int max)
        {
            Require(JsonTokenType.Number);
            if (!_reader.TryGetInt32(out var value) || value < 0 || value > max)
                throw Invalid("A SCIM page metadata value is outside its allowed range.");
            return value;
        }

        internal bool Boolean() => TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            _ => throw Invalid("A SCIM boolean attribute has an invalid JSON value.")
        };
    }
}
