using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;

namespace app_ocr_ai_models.Services;

// =============================================================================
// Cómo manda Nexus a otro sistema (Zendesk, Armonix): un solo estándar para todos los enlaces.
//   · La URL se arma AQUÍ (la raíz de Zendesk sale de sus parámetros; la de Armonix web, de Saludsa:BaseUrls:ArmonixWeb).
//   · El botón es EnlacesSistemas.Boton: el mismo aspecto, el ícono y el nombre del sistema (sirve dentro de los
//     ayudantes de Razor, donde no se puede llamar a un parcial).
//   · Abre en una pestaña por sistema (st-enlaces.js, data-ventana): el siguiente clic a Zendesk reusa la pestaña de Zendesk.
// =============================================================================

/// <summary>Un enlace a otro sistema, listo para pintar con <see cref="EnlacesSistemas.Boton"/>.</summary>
public sealed record EnlaceSistema(string Sistema, string Url, string Texto, string Titulo);

public static class EnlacesSistemas
{
    public const string Zendesk = "zendesk";
    public const string Armonix = "armonix";

    /// <summary>El ticket en la vista de agente de Zendesk.</summary>
    public static string ZendeskTicket(string raiz, long ticket) => $"{raiz.TrimEnd('/')}/agent/tickets/{ticket}";

    /// <summary>El visor de documentos de un sobre en Armonix web (consultas360), que pide la persona.</summary>
    public static string ArmonixSobre(string armonixWeb, string sobre, int persona) =>
        $"{armonixWeb.TrimEnd('/')}/#/liquidacion/visorArchivosRespaldo/2/{sobre}/{persona}";

    /// <summary>«Zendesk #9481448», con lo que es en el título («Abrir el ticket #9481448 (visación) en Zendesk»).</summary>
    public static EnlaceSistema TicketZendesk(string url, long ticket, string? que = null) =>
        new(Zendesk, url, $"Zendesk #{ticket}", $"Abrir el ticket #{ticket}{(string.IsNullOrWhiteSpace(que) ? "" : $" ({que})")} en Zendesk");

    public static EnlaceSistema SobreArmonix(string url, string sobre) =>
        new(Armonix, url, "Armonix", $"Ver los documentos del sobre {sobre} en Armonix");

    /// <summary>
    /// El botón estándar: «hp-acc-btn st-enlace», el ícono y el nombre del sistema, target=_blank y data-ventana (st-enlaces.js
    /// reúsa una pestaña por sistema; con Ctrl o Shift, o si el navegador bloquea la apertura, abre una nueva).
    /// </summary>
    public static IHtmlContent Boton(EnlaceSistema e)
    {
        var h = HtmlEncoder.Default;
        return new HtmlString($"<a class=\"hp-acc-btn st-enlace\" href=\"{h.Encode(e.Url)}\" target=\"_blank\" rel=\"noopener\" data-ventana=\"{h.Encode(e.Sistema)}\" " +
                              $"title=\"{h.Encode(e.Titulo)}\"><i class=\"fa {Icono(e.Sistema)}\" aria-hidden=\"true\"></i> {h.Encode(e.Texto)}</a>");
    }

    /// <summary>El ícono de cada sistema (Font Awesome 4), el mismo en toda la app.</summary>
    public static string Icono(string sistema) => sistema switch
    {
        Zendesk => "fa-ticket",
        Armonix => "fa-folder-open-o",
        _ => "fa-external-link"
    };
}
