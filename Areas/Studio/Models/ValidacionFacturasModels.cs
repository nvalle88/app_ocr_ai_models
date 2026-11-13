using app_ocr_ai_models.Services.Auditoria;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>El cajón «Validar facturas» del caso: cada factura del sobre y lo que dice Armonix de ella.</summary>
/// <summary>El documento y la hoja del sobre donde está la factura (Pagina null: no se ubicó la hoja).</summary>
public sealed record DondeFactura(int DataFileId, string Documento, int? Pagina, string? Evidencia);

public sealed class ValidacionFacturasVm
{
    public Guid CaseCode { get; set; }
    public string? Sobre { get; set; }
    public IReadOnlyList<FacturaComprobada> Facturas { get; set; } = Array.Empty<FacturaComprobada>();
    public IReadOnlyList<app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.FacturaAgregada> Agregadas { get; set; }
        = Array.Empty<app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.FacturaAgregada>();
    /// <summary>Documentos que parecen factura y no dejaron ni clave ni número con RUC: el auditor los revisa a mano.</summary>
    public int SinDatos { get; set; }
    public FacturasEnOtrosReclamos.ResumenFacturas Resumen { get; set; } = new(0, 0, 0, 0, 0);
    /// <summary>Por qué no se pudo agregar la factura que escribió el auditor (o no se guardó).</summary>
    public string? Error { get; set; }
    /// <summary>Por qué no se pudo buscar en Armonix (el cajón lo dice y ofrece «Volver a buscar»).</summary>
    public string? Fallo { get; set; }
    /// <summary>El paciente del caso: la liquidación de un reclamo solo se abre si es suyo.</summary>
    public int? Persona { get; set; }
    public string? ArmonixWeb { get; set; }
    public string? LiqUrl { get; set; }
    public string? DocBase { get; set; }
    /// <summary>Dónde se leyó cada factura en el sobre.</summary>
    public Dictionary<FacturaComprobada, DondeFactura> Donde { get; } = new(ReferenceEqualityComparer.Instance);
    /// <summary>Lo que dice el repositorio de comprobantes de cada clave (null: no se pudo consultar).</summary>
    public Dictionary<string, FacturaEnRepositorio>? Repositorio { get; set; }
    public RepositorioComprobantes.Resumen? ResumenRepositorio { get; set; }
    /// <summary>El ticket de Zendesk de cada otro sobre (por «NA-…»).</summary>
    public Dictionary<string, (long Ticket, string Url)> Tickets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.FacturaAgregada? AgregadaDe(FacturaComprobada f) =>
        Agregadas.FirstOrDefault(a => a.Numero == f.Numero && a.Ruc == f.Ruc);
}
