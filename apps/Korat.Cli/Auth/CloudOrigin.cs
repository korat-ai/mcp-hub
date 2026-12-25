namespace Korat.Cli.Auth;

/// <summary>
/// Один ли это хаб. Сравниваются схема, хост и порт — то, что решает, кому уйдёт пропуск;
/// путь и слеш на конце не важны.
/// </summary>
internal static class CloudOrigin
{
    public static bool TryParse(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    public static bool Same(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        left.Port == right.Port;

    public static bool Same(string? left, string? right) =>
        TryParse(left, out var leftUri) && TryParse(right, out var rightUri) && Same(leftUri, rightUri);
}
