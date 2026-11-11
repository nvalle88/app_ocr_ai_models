using app_ocr_ai_models.Services.Auditoria;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>El cajón «Validar facturas» del caso: cada factura del sobre y lo que dice Armonix de ella.</summary>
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

    public app_ocr_ai_models.Areas.Studio.Controllers.AuditoriaCasosController.FacturaAgregada? AgregadaDe(FacturaComprobada f) =>
        Agregadas.FirstOrDefault(a => a.Numero == f.Numero && a.Ruc == f.Ruc);
}
