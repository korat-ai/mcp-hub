using System.Net;

namespace Korat.Cloud.Web.Oauth;

internal static class OwnerConsentFields
{
    public static string ClientId(string clientId, Copy copy) => $$"""
        <dl id="registration-ref">
          <dt>{{copy.ClientIdLabel}}</dt>
          <dd><code><bdi>{{WebUtility.HtmlEncode(clientId)}}</bdi></code></dd>
        </dl>
        """;

    public static string FixedSpace(KoratAuthorizeEndpoints.SpaceChoice space, Copy copy) => $$"""
        <dl id="fixed-space">
          <dt>{{copy.SpaceLabel}}</dt>
          <dd><bdi class="consent-space-name">{{WebUtility.HtmlEncode(space.DisplayName)}}</bdi></dd>
          <dt>{{copy.SpaceIdLabel}}</dt>
          <dd>{{SpaceId(WebUtility.HtmlEncode(space.Id))}}</dd>
        </dl>
        """;

    public static string Picker(
        IReadOnlyList<KoratAuthorizeEndpoints.SpaceChoice> spaces, string legend, Copy copy, bool selectSingle)
    {
        var checkedAttribute = selectSingle && spaces.Count == 1 ? " checked" : "";
        return $$"""
            <fieldset id="korat-space" aria-describedby="consent-reconnect-hint">
              <legend>{{legend}}</legend>
              <div class="consent-space-options">
                {{string.Concat(spaces.Select(space => Option(space, copy.SpaceIdLabel, checkedAttribute)))}}
              </div>
            </fieldset>
            """;
    }

    private static string Option(KoratAuthorizeEndpoints.SpaceChoice space, string idLabel, string checkedAttribute)
    {
        var id = WebUtility.HtmlEncode(space.Id);
        return $$"""
            <label class="consent-space-option">
              <input type="radio" name="korat_space" value="{{id}}" required{{checkedAttribute}}>
              <span class="consent-space-details">
                <bdi class="consent-space-name">{{WebUtility.HtmlEncode(space.DisplayName)}}</bdi>
                <span>{{idLabel}} {{SpaceId(id)}}</span>
              </span>
            </label>
            """;
    }

    private static string SpaceId(string encodedId) => $"""<code class="consent-space-id"><bdi>{encodedId}</bdi></code>""";

    public static string ReconnectHint(Copy copy) =>
        $"""<p id="consent-reconnect-hint" class="consent-reconnect-hint">{copy.ReconnectHint}</p>""";

    public const string Styles = """
        .owner-context { display: grid; grid-template-columns: minmax(0, 1fr); gap: .55rem; padding: .75rem .85rem; }
        .owner-context .scope { font-family: monospace; }
        #fixed-space dt:not(:first-child) { margin-top: .45rem; }
        .owner-permissions { margin-block: .85rem; font-size: .925rem; }
        #korat-space { min-inline-size: 0; padding: 0; border: 0; margin: 0; }
        #korat-space legend { padding: 0; margin-bottom: .35rem; font-weight: 650; }
        .consent-space-options { display: grid; grid-template-columns: minmax(0, 1fr); gap: .45rem; }
        .consent-space-options:has(.consent-space-option:nth-child(4)) {
          max-block-size: 24rem; max-block-size: clamp(14rem, 44dvh, 24rem);
          overflow: auto; padding: 4px; scroll-padding-block: 4px;
        }
        .consent-space-option {
          display: grid; grid-template-columns: auto minmax(0, 1fr); align-items: start; gap: .65rem;
          padding: .55rem .7rem; border: 1px solid var(--line, #b5b5b5); border-radius: .5rem; cursor: pointer;
        }
        .consent-space-option:hover { background: var(--quiet, #f5f5f5); }
        .consent-space-option:has(input:checked) { border-color: var(--accent); background: #fbf0dc; }
        .consent-space-option:focus-within { outline: 2px solid var(--accent, #2559bd); outline-offset: 2px; }
        .consent-space-option input { margin: .25rem 0 0; accent-color: var(--accent); cursor: pointer; }
        .consent-space-details { display: grid; grid-template-columns: minmax(0, 1fr); font-size: .9rem; }
        .consent-space-name { font-weight: 650; }
        .consent-space-name, .consent-space-id { overflow-wrap: anywhere; }
        .consent-space-id { display: block; font-size: .8125rem; }
        .consent-reconnect-hint { margin-block: .65rem; font-size: .875rem; color: var(--muted); }
        @media (forced-colors: active) {
          .consent-space-option:has(input:checked) { border-color: Highlight; }
          .consent-space-option:focus-within { outline-color: Highlight; }
        }
        """;

    public sealed record Copy(string ClientIdLabel, string SpaceLabel, string SpaceIdLabel, string ReconnectHint)
    {
        public static Copy For(string language) => language switch
        {
            WebLanguage.Russian => new("Идентификатор клиента", "Пространство", "ID пространства",
                "При повторном подключении сверьте ID клиента и пространства в разделе «Доступы → Приложения»."),
            WebLanguage.Spanish => new("Identificador del cliente", "Espacio", "ID del espacio",
                "Al volver a conectar, comprueba los ID del cliente y del espacio en Acceso → Aplicaciones conectadas."),
            _ => new("Client ID", "Space", "Space ID",
                "When reconnecting, check the client and Space IDs under Access → Connected apps."),
        };
    }
}
