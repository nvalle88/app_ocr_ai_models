using Microsoft.AspNetCore.Mvc.Razor;

namespace app_ocr_ai_models.Services.Atencion;

/// <summary>Un cajón propio de Atención al cliente: su chip, su cabecera, la frase para el cliente y su cuerpo (_Cajon.cshtml).</summary>
public sealed class CajonVm
{
    public string Id { get; init; } = "";
    public string Icono { get; init; } = "fa-folder-o";
    public string Titulo { get; init; } = "";
    public string Subtitulo { get; init; } = "";
    /// <summary>El texto del chip de la ficha.</summary>
    public string Chip { get; init; } = "";
    /// <summary>muted | ok | warn | bad | info: el color del chip.</summary>
    public string Tono { get; init; } = "muted";
    public string Ayuda { get; init; } = "";
    /// <summary>El número de la pestaña de la izquierda (0: sin número).</summary>
    public int Total { get; init; }
    /// <summary>Hay algo que mirar: el número de la pestaña va en ámbar.</summary>
    public bool Aviso { get; init; }
    public bool Reconsultar { get; init; } = true;
    /// <summary>«Para decirle al cliente»; null si no va.</summary>
    public string? Decir { get; init; }
    /// <summary>Lo que puede explicar la llamada («Por qué puede estar llamando», en la ficha): lo abierto o reciente de este cajón.</summary>
    public List<AlertaVm> Alertas { get; init; } = new();
    public Func<object?, HelperResult> Cuerpo { get; init; } = _ => new HelperResult(_ => Task.CompletedTask);
}

/// <summary>
/// Un trámite abierto o reciente, para «Lo que está pasando»: tono (bad | warn | info), su ícono, de qué es (Tipo), la frase
/// (Titulo + Estado, que va en el color del tono), el detalle y de cuándo es. Pasos/Aqui: la línea de su proceso y dónde está.
/// </summary>
public sealed record AlertaVm(string Tono, string Icono, string Tipo, string Titulo, string Estado, string Detalle, DateTime? Cuando)
{
    public List<(string Paso, string? Cuando)>? Pasos { get; init; }
    public int Aqui { get; init; }
}
