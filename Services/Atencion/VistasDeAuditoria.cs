using Microsoft.AspNetCore.Mvc.Razor;

namespace app_ocr_ai_models.Services.Atencion;

/// <summary>
/// Atención al cliente muestra las mismas fichas y cajones de Auditoría de Casos, con sus mismas vistas
/// (Views/AuditoriaCasos/_Quejas.cshtml, _DocumentosPrevios.cshtml…). Una vista parcial se busca por el controlador que la pide:
/// solo para AtencionCliente, y después de su carpeta y de Shared, se busca también en la de Auditoría. Nada cambia para
/// los demás controladores.
/// </summary>
public sealed class VistasDeAuditoria : IViewLocationExpander
{
    public void PopulateValues(ViewLocationExpanderContext context) { }   // el controlador ya es parte de la clave de la caché

    public IEnumerable<string> ExpandViewLocations(ViewLocationExpanderContext context, IEnumerable<string> viewLocations) =>
        string.Equals(context.ControllerName, "AtencionCliente", StringComparison.OrdinalIgnoreCase)
            ? viewLocations.Concat(new[] { "/Areas/Studio/Views/AuditoriaCasos/{0}.cshtml" })
            : viewLocations;
}
