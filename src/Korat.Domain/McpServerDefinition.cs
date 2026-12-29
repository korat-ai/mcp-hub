using System.Security.Cryptography;
using System.Text;
using Korat.Domain.Entities;

namespace Korat.Domain;

/// <summary>
/// Р26: the digest of what an owner actually approved.
///
/// <para>A permission (<see cref="Grant"/>) used to be keyed on <c>(ConsumerId, McpServerId)</c>
/// alone. That is not what the owner agreed to: they approved a named server that runs a specific
/// command (or points at a specific URL). Because
/// <c>SpaceGrain.PublishMcpServerAsync</c> is idempotent on <c>(SpaceId, DisplayName)</c> and
/// returns the SAME <c>McpServerId</c> when the same publisher node re-publishes, changing the
/// launch definition kept every existing permission attached to the new definition. Approval was
/// inherited rather than requested.</para>
///
/// <para>Binding the permission to this digest turns that into the SSH <c>known_hosts</c> /
/// Chrome-extension behaviour: when the thing behind the name changes, the permission stops
/// applying until the owner approves the change.</para>
///
/// <para><b>What the digest deliberately covers:</b> everything that determines what code answers
/// a relayed request — transport, the stdio command and its arguments, the remote URL for HTTP
/// servers, the auth mode, and the custom auth header name (SSRF-relevant, injected verbatim by
/// the proxy).</para>
///
/// <para><b>What it deliberately does not cover:</b> <c>DisplayName</c> (renaming is not a
/// capability change and re-prompting on it would train owners to click through),
/// <c>Status</c>/<c>IsAsserted</c>/<c>LastSeenAt</c> (lifecycle, not identity), and the stored
/// secret (rotating a credential for the same endpoint is not a change of what is being called).
/// </para>
///
/// <para><b>What it cannot cover at all</b> — see docs/security/threat-model.md, "Not protected"
/// §2: the digest pins the command, not the program. Whoever can write to the publisher machine
/// can replace the binary that command resolves to, and this digest still matches.</para>
/// </summary>
public static class McpServerDefinition
{
    /// <summary>Length of the hex digest kept on the entity. 32 hex chars = 128 bits.</summary>
    public const int DigestHexLength = 32;

    /// <summary>
    /// Writes a declared argument list as the one string that is stored, shown to the owner and
    /// covered by the digest. Different lists never give the same string, so an approval holds for
    /// exactly the arguments that were declared.
    ///
    /// <para>An argument that is empty or holds a space or a quote is put in quotes, with a quote
    /// inside it doubled. All others are written as they are: a list without such arguments keeps
    /// the text, and with it the approvals, that it had when arguments were joined with a space.
    /// </para>
    /// </summary>
    public static string Arguments(IEnumerable<string> args) => string.Join(' ', args.Select(arg =>
        arg.Length > 0 && !arg.Contains(' ') && !arg.Contains('"') ? arg : $"\"{arg.Replace("\"", "\"\"")}\""));

    /// <summary>
    /// Stable digest of <paramref name="server"/>'s definition. Field values are joined with the
    /// ASCII unit separator (U+001F), so that <c>("ab", "c")</c> and <c>("a", "bc")</c> cannot
    /// collide. Inside a value that character is escaped, because the publisher chooses the values.
    /// </summary>
    public static string Digest(McpServer server) => Digest(
        server.Transport,
        server.LaunchCommand,
        server.LaunchArguments,
        server.RemoteUrl,
        server.AuthMode,
        server.AuthHeaderName);

    /// <summary>
    /// Field-wise overload — used by call sites that hold the parts before an entity exists
    /// (e.g. the publish path deciding whether an incoming definition differs from the stored one).
    /// </summary>
    public static string Digest(
        string transport,
        string launchCommand,
        string launchArguments,
        string? remoteUrl,
        string? authMode,
        string? authHeaderName)
    {
        return Hash(
            Field(transport),
            Field(launchCommand),
            ArgumentsField(launchArguments),
            Field(remoteUrl),
            Field(authMode),
            Field(authHeaderName));
    }

    /// <summary>
    /// Compare with the owner's last approval for this server, across all consumers.
    /// Revocation ends access but does not erase what the owner last reviewed.
    /// An earlier match must not hide a return from a later approved command.
    /// </summary>
    public static bool WasReviewed(McpServer server, IEnumerable<Grant> grants)
    {
        var approvals = grants.Where(g => g.McpServerId == server.Id).ToList();
        if (approvals.Count == 0) return false;
        // At equal timestamps, an active grant identifies the version still
        // in use before a re-publication. If the most recent records still
        // disagree, show a comparison regardless of their enumeration order.
        static (DateTimeOffset At, bool Active) Order(Grant g) => (g.ApprovedAt, g.Status == GrantStatus.Active);
        var latest = approvals.Max(Order);
        var digest = Digest(server);
        return approvals.Where(g => Order(g) == latest).All(g =>
            g.ApprovedDefinitionDigest == digest || IsSameOnOlderHub(g.ApprovedDefinitionDigest, server));
    }

    /// <summary>
    /// True when an older hub gave <paramref name="approvedDigest"/> to exactly what
    /// <paramref name="server"/> reads today, and it no longer counts only because this version
    /// compares more strictly. An older hub did not escape the separator between the fields, so a
    /// value that holds it could have belonged to another definition and is never recognised.
    /// </summary>
    public static bool IsSameOnOlderHub(string approvedDigest, McpServer server)
    {
        string?[] fields =
        [
            server.Transport, server.LaunchCommand, server.LaunchArguments,
            server.RemoteUrl, server.AuthMode, server.AuthHeaderName
        ];
        return !fields.Any(f => f?.Contains('\u001f') == true)
            && approvedDigest == Hash(fields)
            && approvedDigest != Digest(server);
    }

    private static string Hash(params string?[] fields)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', fields)));
        return Convert.ToHexString(hash)[..DigestHexLength].ToLowerInvariant();
    }

    // Older hubs joined the arguments as they were, so a quote in their text was part of an argument
    // and now marks where one starts and ends. The mark keeps an approval of the old text from
    // counting for the new one. Field never writes U+001E with a 2.
    private static string ArgumentsField(string? value) =>
        value?.Contains('"') == true ? "\u001e2" + Field(value) : Field(value);

    // Values without these two characters are digested as they are, so stored digests stay valid.
    private static string Field(string? value) =>
        (value ?? string.Empty).Replace("\u001e", "\u001e0").Replace("\u001f", "\u001e1");
}
