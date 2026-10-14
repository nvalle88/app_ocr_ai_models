using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Documents;

namespace app_ocr_ai_models.Areas.Studio.Models;

// ============================================================
// REQ-046 — ViewModels de la pantalla "Auditoría Casos".
// ============================================================

/// <summary>Pantalla del auditor: busca el sobre en Armonix y arranca la auditoría.</summary>
public sealed class AuditoriaCasosViewModel
{
    public string? Criterio { get; set; }
    public bool Buscado { get; set; }
    public string? Error { get; set; }

    /// <summary>Sobres encontrados en Armonix para el criterio.</summary>
    public IReadOnlyList<ArmonixSobreResueltoDto> Resultados { get; set; } = new List<ArmonixSobreResueltoDto>();

    /// <summary>Los mismos resultados, ya ENRIQUECIDOS: la ficha del paciente
    /// resuelta de la base y el caso existente (si lo hay) para no duplicar.</summary>
    public List<ResultadoSobreVM> ResultadosRicos { get; set; } = new();

    /// <summary>Casos de auditoría recientes, para retomar.</summary>
    public List<CasoAuditoriaReciente> Recientes { get; set; } = new();
}

/// <summary>Un sobre encontrado, con su ficha y su caso (si ya se auditó).</summary>
public sealed class ResultadoSobreVM
{
    /// <summary>Si el sobre ya tiene caso y es de OTRO auditor: quién. Entonces no se abre ni se duplica.</summary>
    public string? AuditadoPor { get; set; }

    public ArmonixSobreResueltoDto Sobre { get; set; } = null!;

    /// <summary>Ficha del paciente resuelta de la base (plan, deducible, carencia,
    /// preexistencias, anexo vinculado). Null si la resolución falló.</summary>
    public FichaAfiliado? Ficha { get; set; }

    /// <summary>Caso ya existente para este sobre: se ABRE, no se crea otro.</summary>
    public Guid? CaseCode { get; set; }
    /// <summary>Pase para pedir el historial del paciente de este resultado (HistorialBusqueda). Null sin paciente identificado.</summary>
    public string? HistorialToken { get; set; }
    public bool TieneDictamen { get; set; }
    /// <summary>El dictamen de este caso se está generando ahora en el servidor.</summary>
    public bool DictamenEnCurso { get; set; }
    /// <summary>El caso existe pero sin documentos: el botón vuelve a traerlos (no lo abre vacío).</summary>
    public bool SinDocumentos { get; set; }

    /// <summary>¿Completa a un sobre anterior? (solo broker, sin Zendesk: la búsqueda debe ser rápida).</summary>
    public app_ocr_ai_models.Services.Sobres.VinculoSobre? Vinculo { get; set; }
}

/// <summary>Modelo del parcial "_VinculoZendesk" (nunca nulo: un parcial con modelo null hereda el del padre).</summary>
public sealed class VinculoZendeskVM
{
    public Guid CaseCode { get; set; }
    public app_ocr_ai_models.Services.Sobres.VinculoSobre? Vinculo { get; set; }
    /// <summary>true = recién consultado a Zendesk; false = lo guardado (o no se pudo consultar).</summary>
    public bool Refrescado { get; set; }
    /// <summary>En la búsqueda el aviso "completa a…" ya lo pinta la tarjeta: aquí no se repite.</summary>
    public bool SinBanner { get; set; }
    /// <summary>true = los adjuntos se abren en el visor del caso; false = en otra pestaña.</summary>
    public bool EnVisor { get; set; }
}

/// <summary>Fila de la lista de casos de auditoría recientes.</summary>
/// <summary>El historial de casos auditados, paginado en el servidor: la página, la búsqueda, los filtros y sus conteos.</summary>
public sealed class HistorialCasosVM
{
    public List<CasoAuditoriaReciente> Casos { get; set; } = new();
    public string? Q { get; set; }
    /// <summary>Acceso rápido de fecha: hoy, 7d, 30d, mes (null si el rango es a mano o no hay).</summary>
    public string? Periodo { get; set; }
    public DateTime? FechaDesde { get; set; }
    public DateTime? FechaHasta { get; set; }
    public string? Resolucion { get; set; }
    public string? Auditor { get; set; }
    public bool RiesgoAlto { get; set; }
    public bool SinDocumentos { get; set; }
    public bool ConFalla { get; set; }
    public string? Rev { get; set; }
    /// <summary>Ve todos los casos (supervisor): solo entonces se filtra por auditor.</summary>
    public bool VeTodos { get; set; }
    public int Pagina { get; set; } = 1;
    public int Paginas { get; set; } = 1;
    public int PorPagina { get; set; } = 25;
    /// <summary>Casos que cumplen la búsqueda y todos los filtros (todas las páginas).</summary>
    public int Total { get; set; }
    public bool HayRevision { get; set; }
    // Cuántos quedarían al elegir cada opción (con los demás filtros puestos).
    public List<(string Clave, string Nombre, int N)> Resoluciones { get; set; } = new();
    public List<(string Usuario, int N)> Auditores { get; set; } = new();
    public int NumRiesgoAlto { get; set; }
    public int NumSinDocumentos { get; set; }
    public int NumConFalla { get; set; }
    public int Todos { get; set; }
    public int SinRevisar { get; set; }
    public int FaltaSupervisor { get; set; }
    public int ConDiscrepancia { get; set; }
    public int Revisados { get; set; }
    public int PrimeraFila => Total == 0 ? 0 : (Pagina - 1) * PorPagina + 1;
    public int UltimaFila => Math.Min(Total, Pagina * PorPagina);
    public bool HayFiltros => Q != null || FechaDesde != null || FechaHasta != null || Resolucion != null || Auditor != null
                              || RiesgoAlto || SinDocumentos || ConFalla || Rev != null;

    /// <summary>Los parámetros de la dirección con los filtros de ahora (para los enlaces de páginas y de revisión).</summary>
    public Dictionary<string, string?> Ruta(string? rev, int pagina)
    {
        var r = new Dictionary<string, string?>
        {
            ["q"] = Q, ["res"] = Resolucion, ["auditor"] = Auditor, ["rev"] = rev,
            ["riesgo"] = RiesgoAlto ? "alto" : null, ["sindocs"] = SinDocumentos ? "1" : null, ["falla"] = ConFalla ? "1" : null,
            ["pagina"] = pagina > 1 ? pagina.ToString() : null,
        };
        if (Periodo != null) r["periodo"] = Periodo;
        else { r["desde"] = FechaDesde?.ToString("yyyy-MM-dd"); r["hasta"] = FechaHasta?.ToString("yyyy-MM-dd"); }
        foreach (var k in r.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) r.Remove(k);
        return r;
    }
}

public sealed class CasoAuditoriaReciente
{
    /// <summary>Quién cargó el caso (usuario de la nota ContextoSobre).</summary>
    public string? CargadoPor { get; set; }

    public Guid CaseCode { get; set; }
    public string? NumeroSobre { get; set; }
    public string? NombreTitular { get; set; }
    /// <summary>El PACIENTE del reembolso (de la ficha resuelta) — puede ser un dependiente.</summary>
    public string? NombrePaciente { get; set; }
    public string? PacienteRelacion { get; set; }
    public string Estado { get; set; } = string.Empty;
    public bool TieneAuditoria { get; set; }
    /// <summary>El dictamen de este caso se está generando ahora en el servidor.</summary>
    public bool DictamenEnCurso { get; set; }
    /// <summary>En qué va la revisión humana del dictamen vigente (REQ-046w).</summary>
    public app_ocr_ai_models.Services.Calidad.ResumenRevision? Revision { get; set; }
    public DateTime StartDate { get; set; }
    public int Documentos { get; set; }

    /// <summary>La resolución del dictamen vigente y su riesgo legal (para la lista del historial).</summary>
    public string? Resolucion { get; set; }
    public string? Riesgo { get; set; }

    /// <summary>Quién se muestra en la lista: el paciente si se resolvió; si no, el titular.</summary>
    public string? Persona => string.IsNullOrWhiteSpace(NombrePaciente) ? NombreTitular : NombrePaciente;
}
