using Korat.Cli.Commands;

namespace Korat.Cli.Mcp;

/// <summary>Immutable local launch snapshot. Member identities are never taken from the wire.</summary>
internal sealed record McpServerSpec(string DisplayName, string LaunchCommand, string LaunchArguments,
    string? MemberProfileId = null, string? MemberServerId = null, bool EncryptedOnly = false)
{
    internal static McpServerSpec FromLocal(LocalMcpServer server) =>
        new(server.DisplayName, server.LaunchCommand, server.LaunchArguments,
            server.MemberProfileId, server.MemberServerId, server.EncryptedOnly);

    internal static bool IsId(string? value) =>
        Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && value == id.ToString("N");

    internal bool IsProvisioned(IReadOnlyList<LocalMcpServer> servers)
    {
        // Employee sessions reach the runtime through the hub in plaintext.
        if (EncryptedOnly || !IsId(MemberProfileId) || !IsId(MemberServerId) || string.IsNullOrWhiteSpace(DisplayName) ||
            string.IsNullOrWhiteSpace(LaunchCommand) || LaunchCommand.Trim() != LaunchCommand ||
            LaunchArguments is null || !IsLiteral(LaunchCommand) || !IsLiteral(LaunchArguments) ||
            (OperatingSystem.IsWindows() && !LaunchCommand.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            return false;

        // Publish and sync tokenize, then the gateway joins with one space. Accept only
        // lossless forms, with no quoting, control separators or Windows cmd wrapper.
        if (string.Join(' ', McpAddCommand.TokenizeArgs(LaunchArguments)) != LaunchArguments)
            return false;

        var found = false;
        foreach (var server in servers)
        {
            if (!string.Equals(server.DisplayName, DisplayName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(server.MemberProfileId, MemberProfileId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(server.MemberServerId, MemberServerId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found || FromLocal(server) != this) return false;
            found = true;
        }
        return found;
    }

    private static bool IsLiteral(string value) => !value.Any(c =>
        c == '"' || char.IsControl(c) || char.IsSurrogate(c) || (c != ' ' && char.IsWhiteSpace(c)));
}
