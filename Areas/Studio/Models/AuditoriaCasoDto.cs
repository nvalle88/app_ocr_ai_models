using System.Text.Json.Serialization;
using app_tramites.Models.ModelAi;

namespace app_ocr_ai_models.Areas.Studio.Models;

// ============================================================
// REQ-046 — Dictamen del agente AGENTE_AUDITOR_CASOS (6 secciones).
// Mapea el JSON de salida definido en su SystemPrompt.
// ============================================================

public sealed class AuditoriaCasoDto
{
    [JsonPropertyName("datosCaso")]          public DatosCasoDto? DatosCaso { get; set; }
    [JsonPropertyName("analisisClinico")]    public AnalisisClinicoDto? AnalisisClinico { get; set; }
    [JsonPropertyName("analisisContractual")] public AnalisisContractualDto? AnalisisContractual { get; set; }
    [JsonPropertyName("alertasFraude")]      public List<AlertaFraudeDto> AlertasFraude { get; set; } = new();
    [JsonPropertyName("recomendacion")]      public RecomendacionDto? Recomendacion { get; set; }
    [JsonPropertyName("bloqueRedactor")]     public BloqueRedactorDto? BloqueRedactor { get; set; }
}

public sealed class DatosCasoDto
{
    public string? ContratoPlan { get; set; }
    public string? FechaInicioCobertura { get; set; }
    public string? FechaAtencion { get; set; }
    public string? Diagnostico { get; set; }
    public string? Procedimiento { get; set; }
    public string? MontoSolicitado { get; set; }
    public List<string> DocumentosRevisados { get; set; } = new();
    public List<string> InformacionFaltante { get; set; } = new();
}

public sealed class AnalisisClinicoDto
{
    public string? Pertinencia { get; set; }
    public string? Justificacion { get; set; }
    public FuenteClinicaDto? Fuente { get; set; }
}
public sealed class FuenteClinicaDto
{
    public string? Guia { get; set; }
    public string? Organizacion { get; set; }
    public string? Anio { get; set; }
    public string? Resumen { get; set; }
}

public sealed class AnalisisContractualDto
{
    public CoberturaDto? Cobertura { get; set; }
    public PreexistenciasDto? Preexistencias { get; set; }
    public CarenciasDto? Carencias { get; set; }
    public ExclusionesDto? Exclusiones { get; set; }
}
public sealed class CoberturaDto
{
    public bool? Incluido { get; set; }
    public string? Porcentaje { get; set; }
    public string? Tope { get; set; }
    public string? Deducible { get; set; }
    public string? Copago { get; set; }
    public string? Notas { get; set; }
    /// <summary>Procedencia: página del PDF del anexo donde consta.</summary>
    public int? Pagina { get; set; }
    /// <summary>Procedencia: segmento verbatim del anexo (para resaltar en el visor).</summary>
    public string? TextoOrigen { get; set; }
}
public sealed class PreexistenciasDto
{
    public string? Hallazgo { get; set; }
    public string? TipoNexo { get; set; }
    public string? Evidencia { get; set; }
}
public sealed class CarenciasDto
{
    public bool? Aplica { get; set; }
    public string? Detalle { get; set; }
    public int? Pagina { get; set; }
    public string? TextoOrigen { get; set; }
}
public sealed class ExclusionesDto
{
    public bool? Aplica { get; set; }
    public string? TextoCitado { get; set; }
    public string? Clausula { get; set; }
    public int? Pagina { get; set; }
    public string? TextoOrigen { get; set; }
}

public sealed class AlertaFraudeDto
{
    public string? Hallazgo { get; set; }
    public string? Documento { get; set; }
    public string? PorQue { get; set; }
}

public sealed class RecomendacionDto
{
    public string? Resolucion { get; set; }
    public string? MotivoPrincipal { get; set; }
    public string? NivelConfianza { get; set; }
    public RiesgoLegalDto? RiesgoLegal { get; set; }
}
public sealed class RiesgoLegalDto
{
    public string? Nivel { get; set; }
    public string? Razon { get; set; }
}

public sealed class BloqueRedactorDto
{
    public string? TipoResolucion { get; set; }
    public string? MotivoPrincipal { get; set; }
    public List<string> ElementosClave { get; set; } = new();
    public List<string> Alertas { get; set; } = new();
}

// ── ViewModel de la pantalla de resultado ──────────────────────────────────
public sealed class AuditoriaCasoViewModel
{
    public Guid CaseCode { get; set; }

    /// <summary>Quién audita el caso (con el ingreso de Salud encendido) y a quién se puede pasar.</summary>
    public string? Dueno { get; set; }
    public string? DuenoNombre { get; set; }
    public bool PuedeReasignar { get; set; }
    public List<(string Usuario, string Nombre)> Auditores { get; set; } = new();

    /// <summary>¿Quien mira puede pedirle algo a la IA? El rol Consulta no: no ve dictamen nuevo, copiloto ni carta.</summary>
    public bool UsaIa { get; set; } = true;

    /// <summary>La revisión humana del dictamen (REQ-046w): versiones, revisiones, citas marcadas.</summary>
    public app_ocr_ai_models.Services.Calidad.CalidadCaso? Calidad { get; set; }
    /// <summary>Quien está en la sesión (normalizado): para encontrar SU revisión.</summary>
    public string? Yo { get; set; }
    public bool PuedeRevisar { get; set; }
    /// <summary>Su revisión vale como visto bueno (puede ver y reasignar todos los casos).</summary>
    public bool EsSupervisor { get; set; }
    /// <summary>Abrir la pantalla ya en modo revisión (desde el historial: «Revisar»).</summary>
    public bool AbrirRevision { get; set; }
    /// <summary>Lo que no se pudo consultar al generar el dictamen vigente, en palabras del auditor.</summary>
    public List<string> FallasHerramientas { get; set; } = new();

    /// <summary>
    /// Dónde está de verdad cada cita contractual del dictamen («cobertura», «carencia», «exclusion»):
    /// el documento (anexo o contrato), la página y el segmento literal, ubicados en la biblioteca.
    /// Si una cita no está aquí, el botón usa lo que dijo el modelo.
    /// </summary>
    public Dictionary<string, app_ocr_ai_models.Services.Anexos.CitaResuelta> CitasContrato { get; set; } = new();
    /// <summary>La ficha es de antes de la v4 (sin el detalle de las preexistencias): la pantalla la pide
    /// rearmar en segundo plano (ActualizarFicha) y cambia el chip al llegar.</summary>
    public bool FichaPorActualizar { get; set; }
    public string? NumeroSobre { get; set; }
    public string? NombreTitular { get; set; }
    public string? Producto { get; set; }
    public string? NumeroContrato { get; set; }

    public List<DataFile> Documentos { get; set; } = new();

    public bool Generada { get; set; }
    public AuditoriaCasoDto? Dictamen { get; set; }
    public string? RawText { get; set; }
    public DateTime? GeneradoEn { get; set; }
    /// <summary>El dictamen de este caso se está generando ahora en el servidor (alguien lo pidió y sigue corriendo).</summary>
    public bool GenerandoAhora { get; set; }
    public string? GeneradoPor { get; set; }
    public string? Error { get; set; }

    /// <summary>Opciones de plan (para el selector del caso). NO se listan todas en pantalla.</summary>
    public List<AnexoOpcionVM> AnexosOpciones { get; set; } = new();

    /// <summary>El ÚNICO anexo del caso (elegido/emparejado) + su contrato base.</summary>
    public AnexoSeleccionadoVM? AnexoDelCaso { get; set; }

    /// <summary>Ficha del afiliado resuelta de la BASE (contrato, plan, deducible,
    /// preexistencias) que se presenta ANTES del dictamen.</summary>
    public app_ocr_ai_models.Services.Afiliado.FichaAfiliado? Ficha { get; set; }

    /// <summary>Vínculo con el sobre anterior + atención en Zendesk (Note 'VinculoSobre').</summary>
    public app_ocr_ai_models.Services.Sobres.VinculoSobre? Vinculo { get; set; }

    /// <summary>Documentos del sobre que cita el dictamen, por lugar: "fraude:{i}" (alerta i)
    /// y "clinico" (justificación clínica). Cada uno con su hoja y el trozo a resaltar.</summary>
    public Dictionary<string, List<app_ocr_ai_models.Services.Documents.CitaDocumento>> Citas { get; set; } = new();

    /// <summary>Tickets de Zendesk (de la atención del sobre) que respaldan cada alerta: "fraude:{i}".</summary>
    public Dictionary<string, List<app_ocr_ai_models.Services.Documents.CitaZendesk>> CitasZendesk { get; set; } = new();

    /// <summary>La lista de soportes del panel izquierdo: en el orden del sobre, con lo que trae cada hoja.</summary>
    public List<SoporteVm> Soportes { get; set; } = new();

    /// <summary>La carta al cliente: solo si la resolución que se comunica es Negar o Pago parcial.</summary>
    public CartaClienteVm? Carta { get; set; }
}

/// <summary>Un soporte del sobre en la lista: nombre original, sus hojas y si lo cita el dictamen.</summary>
public sealed class SoporteVm
{
    public int Id { get; set; }
    /// <summary>El nombre tal como llegó del sobre.</summary>
    public string Nombre { get; set; } = string.Empty;
    /// <summary>Principio y final del nombre (NA-2977684-IND-…-23.jpg): lo que distingue un soporte de otro.</summary>
    public string NombreCorto { get; set; } = string.Empty;
    /// <summary>pdf, jpg, xml…</summary>
    public string Extension { get; set; } = string.Empty;
    public List<HojaSoporteVm> Hojas { get; set; } = new();
    /// <summary>Dónde lo cita el dictamen ("Alerta de fraude 1", "Análisis clínico"); vacío si no lo cita.</summary>
    public List<string> CitadoEn { get; set; } = new();

    /// <summary>Los tipos distintos que trae, en el orden de sus hojas.</summary>
    public List<app_ocr_ai_models.Services.Documents.CitasDocumentoService.TipoSoporte> Tipos =>
        Hojas.Select(h => h.Tipo).GroupBy(t => t.Clave).Select(g => g.First()).ToList();
}

/// <summary>Una hoja de un soporte: qué es y, si es factura, su número.</summary>
public sealed class HojaSoporteVm
{
    public int Numero { get; set; }
    public app_ocr_ai_models.Services.Documents.CitasDocumentoService.TipoSoporte Tipo { get; set; } =
        app_ocr_ai_models.Services.Documents.CitasDocumentoService.SinIdentificar;
    public string? NumeroFactura { get; set; }
}

/// <summary>Opción del selector de plan del caso.</summary>
public sealed class AnexoOpcionVM
{
    public int Id { get; set; }
    public string CodigoPlan { get; set; } = string.Empty;
    public string? NombrePlan { get; set; }
    public string? CodigoProducto { get; set; }
}

// ── "Pregúntale al caso": el copiloto del auditor ──────────────────────────

/// <summary>Pregunta del auditor sobre el caso (con la conversación previa).</summary>
public sealed class PreguntaCasoRequest
{
    public Guid CaseCode { get; set; }
    public string? Pregunta { get; set; }
    public List<TurnoChat>? Historial { get; set; }
    /// <summary>La conversación a la que pertenece la pregunta (una nueva por defecto; la anterior si se retomó).</summary>
    public string? Conversacion { get; set; }
}

public sealed class TurnoChat
{
    public string? Rol { get; set; }     // "auditor" | "asistente"
    public string? Texto { get; set; }
}

/// <summary>Respuesta del copiloto: texto + citas contractuales (fuente/página/segmento).</summary>
public sealed class RespuestaChatDto
{
    public string? Respuesta { get; set; }
    public List<CitaChatDto> Citas { get; set; } = new();
}

public sealed class CitaChatDto
{
    public string? Fuente { get; set; }       // "anexo" | "contrato" | "documento"
    public int? Pagina { get; set; }
    public string? TextoOrigen { get; set; }
    public string? Etiqueta { get; set; }
    /// <summary>Cita de un documento del sobre: cuál (lo ubica el servidor por la frase citada) y su nombre.</summary>
    public int? DataFileId { get; set; }
    public string? Archivo { get; set; }
}

/// <summary>Un turno del chat guardado en la nota 'ChatCaso' (para exportar).</summary>
public sealed class TurnoChatGuardado
{
    public string? Pregunta { get; set; }
    public string? Respuesta { get; set; }
    public List<CitaChatDto> Citas { get; set; } = new();
    public DateTime Fecha { get; set; }
    /// <summary>Quién preguntó (usuario y nombre). Los turnos de antes del 14-oct-2026 no lo tienen.</summary>
    public string? Usuario { get; set; }
    public string? Nombre { get; set; }
    /// <summary>La conversación a la que pertenece. Los turnos de antes no lo tienen: se agrupan por sesión.</summary>
    public string? Conversacion { get; set; }
}

/// <summary>Una pregunta ya hecha al caso, sin su respuesta (la lista «Lo que ya se preguntó»).</summary>
public sealed class PreguntaChatFila
{
    public int Turno { get; set; }
    public string? Pregunta { get; set; }
    public string? Fecha { get; set; }
    public string? Usuario { get; set; }
    public string? Nombre { get; set; }
    public string? Conversacion { get; set; }
}

/// <summary>Un turno completo (pregunta, respuesta y citas) de una conversación que se retoma.</summary>
public sealed class TurnoChatFila
{
    public int Turno { get; set; }
    public string? Pregunta { get; set; }
    public string? Respuesta { get; set; }
    public string? Citas { get; set; }
    public string? Fecha { get; set; }
    public string? Usuario { get; set; }
    public string? Nombre { get; set; }
}

/// <summary>El selector de «qué estuvo mal» (parcial _MotivosMulti).</summary>
public sealed class MotivosMultiVM
{
    public IReadOnlyList<app_ocr_ai_models.Services.Calidad.Opcion> Opciones { get; set; } = Array.Empty<app_ocr_ai_models.Services.Calidad.Opcion>();
    /// <summary>Nombre de los campos (motivo_seccion); vacío si los lee el JavaScript de la página.</summary>
    public string? Nombre { get; set; }
    /// <summary>El formulario al que pertenecen (atributo form), si está en otra parte de la página.</summary>
    public string? Form { get; set; }
    public ICollection<string> Marcados { get; set; } = new List<string>();
    public string Placeholder { get; set; } = "¿Qué estuvo mal? Escribe o elige";
    public string Etiqueta { get; set; } = "Qué estuvo mal";
    public string? Clase { get; set; }
}

/// <summary>La página de revisiones de un caso: las de cada versión del dictamen y las de cada respuesta del copiloto.</summary>
public sealed class RevisionesCasoVM
{
    public Guid CaseCode { get; set; }
    public string? NumeroSobre { get; set; }
    public string? Paciente { get; set; }
    public string? Yo { get; set; }
    public bool EsSupervisor { get; set; }
    public app_ocr_ai_models.Services.Calidad.CalidadCaso Calidad { get; set; } = new();
    public List<TurnoChatGuardado> Turnos { get; set; } = new();
    /// <summary>Puede fijar una revisión como caso de control (funcionalidad CALIDAD).</summary>
    public bool PuedeControl { get; set; }
    /// <summary>Las revisiones que ya son caso de control (activo).</summary>
    public HashSet<int> EnControl { get; set; } = new();
}

/// <summary>VM del documento imprimible (PDF): resolución y/o chat de un caso.</summary>
public sealed class ExportarCasoVM
{
    public string? NumeroSobre { get; set; }
    public string? Producto { get; set; }
    public string? NumeroContrato { get; set; }
    public string? GeneradoPor { get; set; }
    public DateTime? GeneradoEn { get; set; }

    /// <summary>Qué incluir: "completo" | "resolucion" | "chat".</summary>
    public string Que { get; set; } = "completo";
    public bool IncluyeResolucion => Que is "completo" or "resolucion";
    public bool IncluyeChat => Que is "completo" or "chat";

    public app_ocr_ai_models.Services.Afiliado.FichaAfiliado? Ficha { get; set; }
    public AuditoriaCasoDto? Dictamen { get; set; }
    public string? RawText { get; set; }
    public List<TurnoChatGuardado> Chat { get; set; } = new();

    /// <summary>Quién revisó la versión que se exporta; sin revisiones, el PDF dice que es un borrador de la IA.</summary>
    public List<app_ocr_ai_models.Services.Calidad.RevisionDictamen> Revisiones { get; set; } = new();
    public app_ocr_ai_models.Services.Calidad.ResumenRevision? Resumen { get; set; }
    public int? Version { get; set; }
}

/// <summary>Anexo (uno) del caso, con su contrato base, para el visor.</summary>
public sealed class AnexoSeleccionadoVM
{
    public int Id { get; set; }
    public string CodigoPlan { get; set; } = string.Empty;
    public string? NombrePlan { get; set; }
    public int Coberturas { get; set; }
    public int? ContratoId { get; set; }
    public string? ContratoTipo { get; set; }
    public bool TieneContratoPdf { get; set; }

    /// <summary>
    /// La exclusión que cita el dictamen está en el PDF del ANEXO (las «exclusiones
    /// específicas para este producto»), no en el contrato base: su referencia abre el anexo.
    /// </summary>
    public bool ExclusionEnAnexo { get; set; }

    /// <summary>¿Alguno de los textos guardados contiene la cita (o la cita a él)?</summary>
    public static bool CitaEstaEn(IEnumerable<string?> textos, params string?[] citas)
    {
        static string N(string? s) => new string((s ?? string.Empty).Normalize(System.Text.NormalizationForm.FormD)
            .Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var buscadas = citas.Select(N).Where(c => c.Length >= 20).ToList();
        if (buscadas.Count == 0) return false;
        return textos.Select(N).Where(t => t.Length >= 20)
                     .Any(t => buscadas.Any(c => t.Contains(c) || c.Contains(t)));
    }
}
