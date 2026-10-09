using System.Text.Json.Serialization;

namespace app_ocr_ai_models.Services.Prestadores;

// ============================================================
// Verificación de prestadores (REQ-046y): el RUC de cada factura del caso se cruza con el SRI,
// con nuestra base (Co03Convenio), con ARCSA (permiso de farmacias), con ACESS (títulos del
// profesional) y con la red del plan del afiliado. Lo consultado se GUARDA en Nexus con su fecha y
// se vuelve a pedir solo cuando vence: un prestador se consulta una vez y sirve para todos los
// sobres que lo traigan (la red, para todos los del mismo contrato).
// ============================================================

/// <summary>Una consulta guardada: por fuente y clave (RUC, RUC+establecimiento o cédula).</summary>
public sealed class VerificacionPrestador
{
    public int Id { get; set; }
    /// <summary>sri · sri_est · nuestra · arcsa · acess (<see cref="FuentesPrestador"/>).</summary>
    public string Fuente { get; set; } = "";
    public string Clave { get; set; } = "";
    /// <summary>Lo que respondió la fuente (JSON del DTO de esa fuente). Null si nunca respondió.</summary>
    public string? Json { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public DateTime ConsultadoEn { get; set; }
    public DateTime VenceEn { get; set; }
}

public static class FuentesPrestador
{
    public const string Sri = "sri";
    public const string SriEstablecimientos = "sri_est";
    public const string Nuestra = "nuestra";
    public const string Arcsa = "arcsa";
    public const string Acess = "acess";
    /// <summary>
    /// Si el prestador está en la red del plan del afiliado (o, en los planes tradicionales, si es de su nivel).
    /// Depende del caso: la clave lleva el plan y el contrato, no solo el RUC.
    /// </summary>
    public const string Red = "red";

    /// <summary>Cuánto dura cada consulta guardada: según qué tan seguido cambia el dato.</summary>
    public static TimeSpan Vigencia(string fuente) => fuente switch
    {
        Sri or SriEstablecimientos => TimeSpan.FromDays(7),
        Arcsa => TimeSpan.FromDays(30),
        Acess => TimeSpan.FromDays(90),
        Nuestra or Red => TimeSpan.FromDays(1),
        _ => TimeSpan.FromDays(1),
    };

    /// <summary>Tras una falla se reintenta pronto, no cuando venza la vigencia normal.</summary>
    public static readonly TimeSpan ReintentoTrasFalla = TimeSpan.FromMinutes(2);

    public static string Nombre(string fuente) => fuente switch
    {
        Sri => "SRI",
        SriEstablecimientos => "SRI (establecimientos)",
        Nuestra => "Nuestra base",
        Arcsa => "ARCSA",
        Acess => "ACESS",
        Red => "Red del plan",
        _ => fuente,
    };

    /// <summary>La red del plan solo se consulta cuando se conoce el plan del caso.</summary>
    public static readonly string[] Todas = { Sri, SriEstablecimientos, Nuestra, Arcsa, Acess, Red };

    /// <summary>La pantalla pública donde el auditor comprueba por su cuenta lo mismo (acceso directo). Null si no hay.</summary>
    public static string? Url(string fuente) => fuente switch
    {
        Sri or SriEstablecimientos => "https://srienlinea.sri.gob.ec/sri-en-linea/SriRucWeb/ConsultaRuc/Consultas/consultaRuc",
        Arcsa => "https://permisosfuncionamiento.controlsanitario.gob.ec/consulta_permisosf/index.php",
        Acess => "https://saccs.acess.gob.ec/publico/talentohumano/consultareg/",
        _ => null,
    };
}

// ── Lo que devuelve cada fuente (se guarda tal cual en Json) ─────────────────

public sealed class SriContribuyente
{
    public string? NumeroRuc { get; set; }
    public string? RazonSocial { get; set; }
    public string? Estado { get; set; }
    public string? ActividadPrincipal { get; set; }
    public string? TipoContribuyente { get; set; }
    public string? FechaInicio { get; set; }
    public string? FechaCese { get; set; }
    public string? FechaReinicio { get; set; }
    public bool Fantasma { get; set; }
    public bool TransaccionesInexistentes { get; set; }
    public string? MotivoCancelacion { get; set; }
    public List<string> RepresentantesLegales { get; set; } = new();
}

public sealed class SriEstablecimiento
{
    public string? Numero { get; set; }
    public string? NombreComercial { get; set; }
    public string? Tipo { get; set; }
    public string? Direccion { get; set; }
    public string? Estado { get; set; }
    public bool Matriz { get; set; }
}

public sealed class ArcsaPermiso
{
    public string? Id { get; set; }
    public string? Establecimiento { get; set; }
    public string? RazonSocial { get; set; }
    public string? Observacion { get; set; }
    // Detalle (solo para los establecimientos de la factura; el resto queda sin detalle)
    public string? NumeroPermiso { get; set; }
    public string? FechaEmision { get; set; }
    public string? FechaVigencia { get; set; }
    public bool? Caducado { get; set; }
    public string? TipoEstablecimiento { get; set; }
    public string? Direccion { get; set; }
}

public sealed class ArcsaConsulta
{
    public int Total { get; set; }
    public List<ArcsaPermiso> Permisos { get; set; } = new();
}

public sealed class AcessTitulo
{
    public string? Titulo { get; set; }
    public string? Nivel { get; set; }
    public string? Institucion { get; set; }
    public string? Tipo { get; set; }
    public string? FechaGraduacion { get; set; }
    public string? NumeroRegistro { get; set; }
    public string? Profesion { get; set; }
    public string? FechaRegistro { get; set; }
}

public sealed class AcessProfesional
{
    public string? Cedula { get; set; }
    public string? Nombres { get; set; }
    public List<AcessTitulo> Titulos { get; set; } = new();
}

public sealed class ConvenioNuestro
{
    public int NumeroConvenio { get; set; }
    public string? NombrePrestador { get; set; }
    public string? NombreComercial { get; set; }
    public string? TipoPrestador { get; set; }
    public int? Estado { get; set; }
    public string? EstadoNombre { get; set; }
    public string? FechaInicio { get; set; }
    public string? FechaFin { get; set; }
    public string? FechaPermisoFin { get; set; }
    public string? Especialidades { get; set; }
    public string? TituloEspecialidad { get; set; }
}

public sealed class ConveniosNuestros
{
    public List<ConvenioNuestro> Convenios { get; set; } = new();
}

/// <summary>El plan del contrato del caso (de la ficha): con esto se sabe si un prestador está en su red.</summary>
public sealed record PlanDelCaso(string Producto, string CodigoPlan, int VersionPlan, string? NombrePlan,
                                 int? Nivel, string? CodigoContrato, string? NumeroContrato, string? Region)
{
    /// <summary>Cómo se nombra en un texto: el nombre comercial o, si no hay, el código y la versión.</summary>
    public string Nombre => !string.IsNullOrWhiteSpace(NombrePlan) ? NombrePlan.Trim() : $"{CodigoPlan} v{VersionPlan}";
}

/// <summary>
/// La red del plan para un RUC: lo que responde la consulta de la tool buscar_prestador_convenio con el plan,
/// la versión y el nivel del contrato. Un RUC puede tener varios convenios; el primero es el que más le conviene
/// al afiliado (la consulta los ordena: en su red, en convenio, «No Convenio»…).
/// </summary>
public sealed class RedDelPlan
{
    public string? Plan { get; set; }
    /// <summary>Nivel del contrato (Cl04Contratos.NivelReferencia): el que Armonix compara con el rango del prestador.</summary>
    public int? Nivel { get; set; }
    public string? Producto { get; set; }
    /// <summary>1 = el plan tiene red propia · 2 = red preferencial (corporativo) · 0 = decide el convenio y el nivel · null = no se supo.</summary>
    public int? Modelo { get; set; }
    /// <summary>El superplan del plan (Pr02Planes.CodigoSuperPlan): SKY50-NP, SKY50PLUS-WALLET…; es el que lleva a sus redes.</summary>
    public string? SuperPlan { get; set; }
    /// <summary>
    /// Las redes que usa el plan (Co21PlanRed → Co20GrupoRedes): un plan SKY usa SKY y STAR, uno PRO usa PRO, SKY y STAR.
    /// Es la misma jerarquía de Armonix (LiquidacionesConstants.JERARQUIA_REDES).
    /// </summary>
    public List<string> RedesDelPlan { get; set; } = new();
    public List<RedConvenio> Convenios { get; set; } = new();
}

public sealed class RedConvenio
{
    public int NumeroConvenio { get; set; }
    public string? Prestador { get; set; }
    public string? TipoPrestador { get; set; }
    /// <summary>EN CONVENIO · SIN CONVENIO · CONVENIO ANULADO · SIN CONVENIO (71).</summary>
    public string? Convenio { get; set; }
    /// <summary>EN SU RED · FUERA DE SU RED · EN SU RED PREFERENCIAL · FUERA DE SU RED PREFERENCIAL · DE SU NIVEL ·
    /// NIVEL SUPERIOR AL DE SU PLAN · null (el plan no tiene red propia y no se pudo mirar el nivel).</summary>
    public string? SuRed { get; set; }
    public int? NivelDesde { get; set; }
    public int? NivelHasta { get; set; }
    /// <summary>Las redes en que está este convenio hoy (Co19DetalleRed activa y vigente): STAR, SKY-HOSP, 65PLUS…</summary>
    public List<string> Redes { get; set; } = new();
}

// ── Lo que ve el auditor y el modelo ─────────────────────────────────────────

/// <summary>Un prestador que facturó en el caso, con lo que dijo cada fuente.</summary>
public sealed class PrestadorVerificado
{
    public string Ruc { get; set; } = "";
    /// <summary>Para mostrar: el de la factura o, si no trae (llegó solo por OCR), el de nuestra base, el SRI o ACESS.</summary>
    public string? Nombre { get; set; }
    /// <summary>
    /// El nombre TAL COMO VIENE en la factura (EmisorNombre), sin completar. Null cuando la factura llegó solo por OCR
    /// (lo normal en Auditoría de Casos). Lo que dice «la factura dice…» o «el de la factura» sale de aquí, nunca de
    /// <see cref="Nombre"/>, que puede venir de nuestra propia base.
    /// </summary>
    public string? NombreFactura { get; set; }
    /// <summary>HOSPITAL · CONSULTORIO · FARMACIA · LABORATORIO … (EmisorTipo de la clasificación).</summary>
    public string? Tipo { get; set; }
    public bool PersonaNatural { get; set; }
    public List<string> Facturas { get; set; } = new();
    /// <summary>Establecimientos de la factura (los 3 primeros dígitos del número): "001", "237"…</summary>
    public List<string> Establecimientos { get; set; } = new();
    public string? MedicoNombre { get; set; }
    public string? MedicoEspecialidad { get; set; }

    public List<FuenteVerificada> Fuentes { get; set; } = new();
    public List<AlertaPrestador> Alertas { get; set; } = new();
    /// <summary>ok · warn · bad · sin (ninguna fuente respondió).</summary>
    public string Tono { get; set; } = "sin";
    public DateTime? ConsultadoEn { get; set; }

    /// <summary>
    /// Dónde está cada factura en los documentos del sobre: archivo, hoja y lo que se marca (el número). Es del
    /// caso, no del prestador: se arma al mostrarlo (<see cref="UbicarEnSoportes"/>) y no se guarda.
    /// </summary>
    public Dictionary<string, app_ocr_ai_models.Services.Documents.CitaDocumento> FacturasEn { get; set; } = new();
    /// <summary>La hoja donde se lee su RUC (la de una de sus facturas, si está ahí).</summary>
    public app_ocr_ai_models.Services.Documents.CitaDocumento? RucEn { get; set; }

    /// <summary>
    /// No facturó en este sobre: aparece en el membrete de otras hojas (laboratorio, receta, epicrisis…). Se verifica igual,
    /// por el RUC de su convenio (<see cref="DetectorAtendieron"/>).
    /// </summary>
    public bool SinFactura { get; set; }
    /// <summary>Dónde aparece, si <see cref="SinFactura"/>: cada hoja con qué es (Etiqueta) y el nombre a marcar.</summary>
    public List<app_ocr_ai_models.Services.Documents.CitaDocumento> Apariciones { get; set; } = new();

    /// <summary>A qué factura lleva una alerta: la de su establecimiento o, si habla de la factura, la primera ubicada.</summary>
    public app_ocr_ai_models.Services.Documents.CitaDocumento? DondeVer(AlertaPrestador a)
    {
        if (a.Establecimiento != null)
            return Facturas.Where(f => LectorGobierno.EstablecimientoDeFactura(f) == a.Establecimiento && FacturasEn.ContainsKey(f))
                           .Select(f => FacturasEn[f]).FirstOrDefault();
        return a.DeLaFactura ? Facturas.Where(FacturasEn.ContainsKey).Select(f => FacturasEn[f]).FirstOrDefault() : null;
    }
}

/// <summary>Lo que dijo una fuente de un prestador, ya resumido en una línea, y si está al día.</summary>
public sealed class FuenteVerificada
{
    public string Fuente { get; set; } = "";
    public string Nombre => FuentesPrestador.Nombre(Fuente);
    /// <summary>Acceso directo a la pantalla pública de la fuente, para que el auditor lo compruebe él mismo.</summary>
    public string? Url => FuentesPrestador.Url(Fuente);
    /// <summary>ok · warn · bad · sin (no respondió y no hay nada guardado) · muted (sin dato).</summary>
    public string Tono { get; set; } = "muted";
    public string Resumen { get; set; } = "";
    public DateTime? ConsultadoEn { get; set; }
    /// <summary>La fuente no respondió esta vez: lo que se muestra es de la última consulta buena.</summary>
    public bool Desactualizada { get; set; }
    public string? Error { get; set; }
}

public sealed class AlertaPrestador
{
    public string Fuente { get; set; } = "";
    /// <summary>warn · bad.</summary>
    public string Tono { get; set; } = "warn";
    public string Texto { get; set; } = "";
    /// <summary>El establecimiento de la factura del que habla («001»): la pantalla enlaza a ESA factura.</summary>
    public string? Establecimiento { get; set; }
    /// <summary>Compara con lo que dice la factura (nombre, especialidad): la pantalla enlaza a la factura.</summary>
    public bool DeLaFactura { get; set; }
}

/// <summary>Lo que trae cada factura del caso para verificar al que la emitió.</summary>
public sealed record FacturaDelCaso(string Ruc, string? EmisorNombre, string? EmisorTipo, string? NumeroFactura,
                                    string? MedicoNombre, string? MedicoEspecialidad);
