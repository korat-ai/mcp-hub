using System.Buffers.Binary;
using System.Text;

namespace Korat.Cloud.Mcp.Space;

// V1 stores the count, then a byte length, strict UTF-8 name and .NET Guid
// bytes for each rule. All integers are little endian. Only serviceWide is null.
internal sealed class MemberActionRules
{
    private const int GenerationSize = 16;
    private const int RuleOverhead = sizeof(int) + GenerationSize;
    private const int MaxBytes = sizeof(int) + MemberToolSnapshot.MaxTools * RuleOverhead +
        MemberToolSnapshot.MaxListingBytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly MemberActionScope _scope;
    private readonly List<MemberActionRule> _rules;

    private MemberActionRules(MemberActionScope scope, MemberActionMode mode, List<MemberActionRule> rules)
        => (_scope, Mode, _rules) = (scope, mode, rules);

    internal MemberActionMode Mode { get; }
    internal int Count => _rules.Count;
    public override string ToString() => nameof(MemberActionRules);

    internal static MemberActionRules? Create(MemberActionScope scope, MemberActionMode mode,
        IEnumerable<MemberActionRule>? rules)
    {
        if (rules is null) return null;
        var copy = new List<MemberActionRule>();

        // Enumerate caller input only once. Compile stops at the first invalid
        // or over-budget rule, even for a source with no known length.
        IEnumerable<MemberActionRule> Capture()
        {
            foreach (var rule in rules)
            {
                copy.Add(rule);
                yield return rule;
            }
        }

        if (MemberActionPolicy.Compile(scope, Guid.NewGuid(), mode, Capture()).Mode == MemberActionMode.Unavailable)
            return null;
        copy.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return new(scope, mode, copy);
    }

    internal bool Matches(MemberToolSnapshot snapshot) =>
        _rules.All(rule => snapshot.GenerationOf(rule.Name) == rule.Generation);

    internal MemberActionPolicy Compile(MemberActionScope scope, Guid revision) =>
        MemberActionPolicy.Compile(scope == _scope ? scope : null, revision, Mode, _rules);

    internal byte[]? Encode()
    {
        if (Mode == MemberActionMode.ServiceWide) return null;
        var size = sizeof(int) + Count * RuleOverhead + _rules.Sum(rule => StrictUtf8.GetByteCount(rule.Name));
        var bytes = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Count);
        var rest = bytes.AsSpan(sizeof(int));
        foreach (var rule in _rules)
        {
            var length = StrictUtf8.GetBytes(rule.Name, rest[sizeof(int)..]);
            BinaryPrimitives.WriteInt32LittleEndian(rest, length);
            rest = rest[(sizeof(int) + length)..];
            rule.Generation.TryWriteBytes(rest[..GenerationSize]);
            rest = rest[GenerationSize..];
        }
        return bytes;
    }

    internal static MemberActionRules? Decode(MemberActionScope scope, string mode, byte[]? bytes) =>
        Decode(scope, Guid.NewGuid(), mode, bytes)?.Choices;

    // Validation constructs the ordinal index. Keep it for the whole read.
    internal static (MemberActionRules Choices, MemberActionPolicy Policy)? Decode(
        MemberActionScope scope, Guid revision, string mode, byte[]? bytes)
    {
        (MemberActionRules, MemberActionPolicy)? Validate(MemberActionMode kind, List<MemberActionRule> entries)
        {
            var policy = MemberActionPolicy.Compile(scope, revision, kind, entries);
            return policy.Mode == MemberActionMode.Unavailable ? null : (new(scope, kind, entries), policy);
        }

        if (mode == "serviceWide")
            return bytes is null ? Validate(MemberActionMode.ServiceWide, []) : null;
        if (mode != "restricted" || bytes is not { Length: >= sizeof(int) and <= MaxBytes }) return null;

        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        var rest = bytes.AsSpan(sizeof(int));
        if (count is < 0 or > MemberToolSnapshot.MaxTools ||
            rest.Length < count * (RuleOverhead + 1) ||
            rest.Length > count * RuleOverhead + MemberToolSnapshot.MaxListingBytes) return null;

        var rules = new List<MemberActionRule>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (rest.Length < RuleOverhead) return null;
                var length = BinaryPrimitives.ReadInt32LittleEndian(rest);
                if (length <= 0 || length > rest.Length - RuleOverhead) return null;
                var name = StrictUtf8.GetString(rest.Slice(sizeof(int), length));
                if (i > 0 && string.CompareOrdinal(rules[^1].Name, name) >= 0) return null;
                rest = rest[(sizeof(int) + length)..];
                rules.Add(new(name, new Guid(rest[..GenerationSize])));
                rest = rest[GenerationSize..];
            }
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        return rest.IsEmpty ? Validate(MemberActionMode.Restricted, rules) : null;
    }
}
