using app_tramites.Models.ViewModel;

namespace app_ocr_ai_models.Services.Anexos;

// ============================================================
// REQ-046 — Ingesta de anexos: subir → OCR → Claude estructura → guardar en BD.
// Las tools del agente auditor leen luego de esas tablas (no de M-Files).
// ============================================================

/// <summary>Servicio que convierte el PDF de un contrato/anexo en filas estructuradas
/// (contrato, anexo, coberturas, carencias, exclusiones, cláusulas) usando OCR + Claude.</summary>
public interface IAnexoIngestService
{
    /// <summary>
    /// Sube el archivo, ejecuta OCR, pide a Claude la estructura y la persiste en la
    /// biblioteca de anexos. Deja traza en <c>AnexoIngesta</c>.
    /// </summary>
    /// <param name="file">Archivo (base64 + extensión) del contrato o anexo.</param>
    /// <param name="tipoContratoHint">Tipo sugerido por el operador (Individual, Oncologico…), usado si el OCR no lo trae.</param>
    /// <param name="codigoPlanHint">Código de plan sugerido (opcional), usado si el OCR no lo trae.</param>
    /// <param name="usuario">Usuario que carga (para la traza).</param>
    /// <param name="ct">Token de cancelación.</param>
    Task<AnexoIngestaResult> CargarYEstructurarAsync(
        OcrFile file,
        string? tipoContratoHint,
        string? codigoPlanHint,
        string? usuario,
        CancellationToken ct = default);

    /// <summary>
    /// Igual que <see cref="CargarYEstructurarAsync"/> pero SOLO INSERTA: nunca reutiliza
    /// ni modifica un contrato o un anexo que ya esté en la biblioteca. La identidad la pone
    /// quien llama (<paramref name="destino"/>), no el modelo. Lo usa la importación desde
    /// Armonix, donde lo cargado a mano no se toca.
    /// </summary>
    Task<AnexoIngestaResult> ImportarNuevoAsync(
        OcrFile file,
        ImportacionAnexo destino,
        string? usuario,
        CancellationToken ct = default);
}

/// <summary>Qué se está importando y con qué identidad se guarda.</summary>
/// <param name="EsContratoBase">El contrato base (cláusulas y exclusiones) o el anexo de un plan.</param>
/// <param name="Clave">Para un anexo, el CodigoPlan con el que se guarda («STAR15-70 v32»).</param>
/// <param name="Origen">De dónde viene el archivo, para la traza y para no importarlo dos veces.</param>
public sealed record ImportacionAnexo(
    bool EsContratoBase,
    string Clave,
    string? NombrePlan,
    string? CodigoProducto,
    string? Version,
    int? ContratoId,
    string? TipoContrato,
    string Origen);

/// <summary>Resultado de una ingesta: qué se guardó y advertencias.</summary>
public sealed class AnexoIngestaResult
{
    public int IngestaId { get; set; }
    public int? ContratoId { get; set; }
    public List<int> AnexoIds { get; set; } = new();
    public int Coberturas { get; set; }
    public int Carencias { get; set; }
    public int Exclusiones { get; set; }
    public int Clausulas { get; set; }
    public string Estado { get; set; } = "RECIBIDO";
    public string? Json { get; set; }
    public List<string> Advertencias { get; set; } = new();
}
