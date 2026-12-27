using System.Globalization;

namespace Korat.Cli.Connector;

/// <summary>
/// Why the connector cannot reach the server, in words for the person who runs it.
/// <see cref="Final"/> is set when trying again cannot help, or must not happen on its own.
/// </summary>
internal class ConnectorException(string message, bool final = false) : Exception(message)
{
    public bool Final { get; } = final;

    /// <summary>
    /// Text that came from the hub, for a message on this terminal. The hub is not trusted, so
    /// characters that could rewrite what the terminal shows are left out.
    /// </summary>
    public static string Quote(string text)
    {
        var printable = string.Concat(text.Where(c =>
            char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format)));
        return printable.Length <= 200 ? printable : printable[..200] + "…";
    }
}

/// <summary>The app has no sign-in at the hub that still works. A person has to sign it in again.</summary>
internal sealed class SignInEndedException(string message) : ConnectorException(message, final: true);
