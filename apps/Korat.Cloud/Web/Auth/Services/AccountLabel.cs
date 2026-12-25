using System.Globalization;
using System.Text;
using Korat.Persistence;

namespace Korat.Cloud.Web.Auth.Services;

internal static class AccountLabel
{
    internal static string? ForSharing(string? name, string identifier, string email)
    {
        // Check the original value so trimming cannot silently strip control characters.
        if (name is null || name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            return null;

        var label = EfOrganizationSharing.DisplayLabel(name, identifier);
        return label is not null && !string.Equals(label, email, StringComparison.OrdinalIgnoreCase)
            && !Uri.IsWellFormedUriString(label, UriKind.Absolute)
            && !label.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? label : null;
    }
}
