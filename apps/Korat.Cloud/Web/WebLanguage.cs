namespace Korat.Cloud.Web;

internal static class WebLanguage
{
    public const string PreferenceCookie = "__Host-korat-language";
    public const string English = "en";
    public const string Russian = "ru";
    public const string Spanish = "es";

    public static string Resolve(HttpRequest? request)
    {
        if (request is null)
            return English;

        if (request.IsHttps
            && request.Cookies.TryGetValue(PreferenceCookie, out var preference)
            && preference is English or Russian or Spanish)
            return preference;

        // Keep the first supported range at each quality. An unweighted range has quality 1.
        var bestLanguage = English;
        var bestQuality = 0.0;
        foreach (var range in request.GetTypedHeaders().AcceptLanguage)
        {
            var quality = range.Quality ?? 1.0;
            if (quality <= bestQuality || quality > 1.0)
                continue;

            var subtags = range.Value.ToString().Split('-');
            var language = subtags[0].ToLowerInvariant();
            if (language is not (English or Russian or Spanish)
                || subtags.Skip(1).Any(tag => tag.Length is < 1 or > 8 || !tag.All(char.IsAsciiLetterOrDigit)))
                continue;

            bestLanguage = language;
            bestQuality = quality;
        }

        return bestLanguage;
    }
}
