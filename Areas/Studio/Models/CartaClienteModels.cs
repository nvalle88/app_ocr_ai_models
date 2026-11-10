using app_ocr_ai_models.Services.Auditoria;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>La tarjeta «Carta al cliente» del caso y lo que su panel muestra antes de redactar.</summary>
public sealed class CartaClienteVm
{
    /// <summary>La resolución que se comunica (canónica: «Negado», «Pago parcial») y de dónde sale.</summary>
    public string Resolucion { get; set; } = "";
    public string Fuente { get; set; } = "";
    /// <summary>La resolución que manda escala el caso: el auditor marca qué comunica la carta (<see cref="Comunica"/>: se
    /// pueden dar varias cosas juntas). Viene marcado lo de su última carta o, si no hay, lo más probable.</summary>
    public bool Escala { get; set; }
    public Comunica Comunica { get; set; }
    /// <summary>Lo marcado es lo que el auditor ya eligió en su última carta de este caso (no lo más probable).</summary>
    public bool ResolucionYaElegida { get; set; }
    /// <summary>El dictamen niega una parte: si no, negar algo necesita que el auditor diga qué y por qué en su nota.</summary>
    public bool DictamenNiega { get; set; }
    /// <summary>Lo que dice el Bloque para redactor en un caso escalado («Escalar / Pago parcial con negativa del Dutide»): se
    /// muestra junto al selector, no decide.</summary>
    public string? PropuestaRedactor { get; set; }
    public List<CartaVersion> Versiones { get; set; } = new();
    /// <summary>El dictamen en pantalla (ticks de su nota): una carta de otro dictamen se avisa.</summary>
    public long DictamenTicks { get; set; }
    public string? FirmaNombre { get; set; }
    public string FirmaArea { get; set; } = CartaCliente.AreaPorDefecto;
    public string Tipo { get; set; } = CartaCliente.Primera;

    // Lo que Nexus toma del caso (se revisa, no se escribe).
    public string? Titular { get; set; }
    public string? Paciente { get; set; }
    public string? Parentesco { get; set; }
    public bool PacienteEsTitular { get; set; }
    public string? Contrato { get; set; }
    public string? InicioContrato { get; set; }
    public string? InclusionPaciente { get; set; }
    public string? FechaAtencion { get; set; }
    public string? Diagnostico { get; set; }
    public string? Procedimiento { get; set; }
    public string? Motivo { get; set; }
    public List<string> ElementosClave { get; set; } = new();
    public List<app_ocr_ai_models.Services.Documents.CitaDocumento> Citados { get; set; } = new();
    public int Documentos { get; set; }
    public int Hojas { get; set; }
    /// <summary>El agente tiene vinculados los formatos de Auditoría Médica (prompts CARTA_FORMATOS…: los formatos de cartas,
    /// el manual de macros): si no, la pantalla lo avisa.</summary>
    public bool TieneFormatos { get; set; }
    /// <summary>Copia local sin AGENTE_CARTA_CLIENTE en la base: se usa la instrucción del código.</summary>
    public bool AgenteDePrueba { get; set; }

    public CartaVersion? Ultima => Versiones.OrderByDescending(v => v.Numero).FirstOrDefault();
}

/// <summary>Lo que manda el panel al pedir la carta.</summary>
public sealed class CartaClienteRequest
{
    public Guid CaseCode { get; set; }
    public string? Tipo { get; set; }
    /// <summary>Solo cuando el dictamen escala el caso: lo que el auditor marcó que comunica la carta (Comunica.Codigo, «P,N,D»).</summary>
    public string? Comunica { get; set; }
    public string? FirmaNombre { get; set; }
    public string? FirmaArea { get; set; }
    public string? Nota { get; set; }
    public List<RespuestaAuditor>? Respuestas { get; set; }
    /// <summary>La versión sobre la que se vuelve a redactar (Paso 6); null para una carta nueva.</summary>
    public int? Anterior { get; set; }
    /// <summary>El texto de esa versión, por si no quedó guardada en el caso (la base no dejó escribir).</summary>
    public string? CartaAnterior { get; set; }
}

/// <summary>«Volver a guardar»: la versión tal como la tiene la pantalla.</summary>
public sealed class CartaGuardarRequest
{
    public Guid CaseCode { get; set; }
    public CartaVersion? Version { get; set; }
}

public sealed class CartaCopiadaRequest
{
    public Guid CaseCode { get; set; }
    public int Version { get; set; }
}
