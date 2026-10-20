using System.Globalization;
using Microsoft.Data.SqlClient;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// El recorrido de contratos del PACIENTE: todos los contratos en los que es o fue beneficiario (como titular o como
// dependiente de otra persona), en cualquier estado y producto, buscados por su CÉDULA: Armonix tiene a veces dos o más
// fichas de persona para la misma cédula, cada una con sus contratos (medido el 20-oct-2026: 3 de 39 pacientes de
// reembolso; uno con un corporativo y un Oncocare activos en otra ficha). Una cédula compartida por más de
// MaxFichasPorCedula fichas (las de relleno de la migración) se queda con la ficha del caso; lo mismo un paciente POR NACER
// o con un documento que no es cédula válida (la CI del titular + un dígito la comparten hermanos), y una ficha POR NACER no
// se junta nunca a la de otra persona, con su periodo en cada uno (inclusión → exclusión de ÉL,
// no la vida del contrato). Para el auditor: qué contratos lo cubrían el día de la atención (dos o más = posible doble
// reembolso), desde cuándo tiene cobertura de salud sin interrupción y por qué salió de cada contrato.
//
//   Salud.dbo.Cl05Beneficiarios (PersonaNumero) → sus contratos, con FechaInclusion / FechaExclusion / EstadoBeneficiario
//   Salud.dbo.Cl04Contratos (Region, CodigoProducto, ContratoNumero) → plan, versión, estado, fechas, motivo, empresa, titular
//   Pr02Planes (nombre del plan de la versión del contrato) · Cl13 estados · Cl10 motivos de anulación · Cl01Empresas ·
//   Cl12 parentescos · Pr01Productos · Cl03Personas (nombre del titular)
//
// Medido el 19-oct-2026 en 5.000 pacientes de reembolso de 30 días: el 62 % estuvo en dos o más contratos y el 10 % en
// seis o más (máximo 26, en 8 productos). Solo lee.
// =============================================================================

/// <summary>Una fila de Cl05 (la persona en un contrato) con lo que hace falta del contrato.</summary>
public sealed record ContratoDePersona(
    string Region, string Producto, string? ProductoNombre, int Numero, string? CodigoPlan, int? VersionPlan, string? NombrePlan,
    int Estado, string? EstadoNombre, DateTime? Inicio, DateTime? Fin, int? Motivo, string? MotivoNombre,
    int? EmpresaNumero, string? Empresa, int? ContratoAnterior, bool ArrastraHistoria,
    int Titular, string? TitularNombre, int Relacion, string? RelacionNombre, int EstadoBeneficiario, DateTime? Inclusion, DateTime? Exclusion,
    string? NombreComercial = null, int? DiasCarenciaAmb = null, int? DiasCarenciaHosp = null,
    int Deducibles = 0, decimal? DeducibleAmbos = null, decimal? DeducibleMin = null, decimal? DeducibleMax = null, int CarenciasPropias = 0,
    int Ficha = 0, string? FichaNombre = null);

/// <summary>Una fila del recorrido: un contrato de salud con los servicios que vinieron con él (el exequial, dental y travel
/// del mismo paquete de empresa), o un servicio suelto.</summary>
public sealed class FilaRecorrido
{
    public ContratoDePersona C { get; init; } = default!;
    public List<ContratoDePersona> Acompanan { get; } = new();
    /// <summary>salud | servicio (dental, exequial, travel…: no cubren la atención).</summary>
    public string Clase { get; init; } = "salud";
    public bool EsTitular { get; init; }
    public DateTime Desde { get; init; }
    /// <summary>Sigue en el contrato (contrato vigente y no lo excluyeron): la barra llega a hoy y sigue rayada hasta la renovación.</summary>
    public bool Abierto { get; init; }
    /// <summary>Hasta cuándo estuvo (null si sigue).</summary>
    public DateTime? Hasta { get; init; }
    /// <summary>Lo excluyeron, pero el contrato sigue activo con otros beneficiarios hasta <see cref="ContratoDePersona.Fin"/>.</summary>
    public bool SigueSinEl { get; init; }
    public bool CubriaReferencia { get; set; }
    public bool EsDelCaso { get; set; }
    /// <summary>El contrato es de otra ficha de persona de Armonix con la misma cédula que el paciente del caso.</summary>
    public bool OtraFicha { get; init; }
    /// <summary>Con cuántas fichas de persona (de su mismo documento) está el paciente en este contrato: más de una es un duplicado
    /// de Armonix, y el contrato se muestra una sola vez.</summary>
    public int FichasEnElContrato { get; set; } = 1;

    /// <summary>Un contrato de empresa (corporativo, pool): su empresa es el empleador. En un Individual, Cl01 trae la sucursal
    /// de Saludsa («Salud Individual GYE»), que no se muestra.</summary>
    public bool EsDeEmpresa => C.Producto.ToUpperInvariant() is "COR" or "CPO" or "POO" && C.EmpresaNumero is > 1 && !string.IsNullOrWhiteSpace(C.Empresa);
    public string Titulo => EsDeEmpresa ? $"{Producto} · {RecorridoContratosService.Nombre(C.Empresa)}" : Producto;
    /// <summary>Como lo nombra el auditor: el plan si es individual u oncológico («Star15lite-70»); la empresa si es de
    /// empresa («Corporativo de Industrias del Pacífico»), porque el nombre de esos planes suele ser el del periodo
    /// («RENOVACION 1-12-2025 1-12-2026»). El número de contrato va aparte, como referencia.</summary>
    public string NombreDelPlan => EsDeEmpresa || ServicioDeEmpresa ? $"{Producto} de {RecorridoContratosService.Nombre(C.Empresa)}"
        : string.IsNullOrWhiteSpace(Plan) ? Producto : Plan;   // el nombre comercial puede ser igual al código (STAR15LITE-70): se respeta
    /// <summary>Un dental, exequial o travel de una empresa, suelto (sin su corporativo): sin nombre de plan, se nombra por la
    /// empresa. El de venta libre (producto IND) trae en Cl01 la sucursal de Saludsa, que no es un empleador.</summary>
    private bool ServicioDeEmpresa => Clase == "servicio" && !C.Producto.Equals("IND", StringComparison.OrdinalIgnoreCase)
                                      && C.EmpresaNumero is > 1 && !string.IsNullOrWhiteSpace(C.Empresa);
    /// <summary>«Plan individual», «Plan corporativo», «Plan oncológico»…</summary>
    public string TipoDePlan => C.Producto.ToUpperInvariant() switch
    {
        _ when Clase == "servicio" => "Servicio, no es de salud",
        "IND" => "Plan individual", "COR" => "Plan corporativo", "CPO" => "Pool oncológico corporativo", "POO" => "Plan pool",
        "ONC" => "Plan oncológico", "XPR" => "Plan Experience", "RTM" => "Respaldo Total masivo",
        _ => "Plan " + Producto.ToLowerInvariant()
    };
    /// <summary>El ícono del tipo de plan (Font Awesome 4).</summary>
    public string Icono => Clase == "servicio" ? "fa-plus-square-o" : C.Producto.ToUpperInvariant() switch
    {
        "IND" or "XPR" => "fa-user", "COR" or "CPO" or "POO" or "RTM" => "fa-building", "ONC" => "fa-heartbeat", _ => "fa-medkit"
    };
    /// <summary>El parentesco con el titular como lo dice Armonix (Cl12: «Hijo», «Cónyuge»).</summary>
    public string Relacion => RecorridoContratosService.Nombre(C.RelacionNombre) ?? RecorridoContratosService.Parentesco(C.Relacion, C.RelacionNombre);
    public string Producto => RecorridoContratosService.NombreProducto(C);
    public string Plan => RecorridoContratosService.Nombre(C.NombreComercial ?? C.NombrePlan) ?? C.CodigoPlan ?? "";
    /// <summary>El deducible como lo dice la ficha: uno solo, el de «Ambos», o el rango si cambia por cobertura.</summary>
    public string? Deducible => C.Deducibles == 0 ? null
        : C.Deducibles == 1 || C.DeducibleAmbos != null ? RecorridoContratosService.Dolares((C.DeducibleAmbos ?? C.DeducibleMax)!.Value)
        : $"{RecorridoContratosService.Dolares(C.DeducibleMin ?? 0)} a {RecorridoContratosService.Dolares(C.DeducibleMax ?? 0)}, según la cobertura";
    /// <summary>Cuándo se cumple cada carencia del plan para el paciente (su inclusión + los días del plan), como en la ficha.</summary>
    public DateTime? CarenciaAmbHasta => C.DiasCarenciaAmb is int d ? Desde.AddDays(d) : null;
    public DateTime? CarenciaHospHasta => C.DiasCarenciaHosp is int d ? Desde.AddDays(d) : null;
    /// <summary>«Titular» o «Cónyuge de Hugo Salguero».</summary>
    public string Papel => EsTitular ? "Titular"
        : $"{RecorridoContratosService.Parentesco(C.Relacion, C.RelacionNombre)} de {RecorridoContratosService.Nombre(C.TitularNombre) ?? "otra persona"}";
    /// <summary>Lo mismo, dentro de una frase: «titular» o «cónyuge de Hugo Salguero» (el nombre, con mayúscula).</summary>
    public string PapelEnFrase => EsTitular ? "titular"
        : $"{RecorridoContratosService.Parentesco(C.Relacion, C.RelacionNombre).ToLowerInvariant()} de {RecorridoContratosService.Nombre(C.TitularNombre) ?? "otra persona"}";
    /// <summary>El estado del PACIENTE en el contrato: Activo | Anulado | Salió del contrato | Vencido.</summary>
    public string EstadoPaciente => Abierto ? "Activo"
        : SigueSinEl || (C.Estado != 2 && C.EstadoBeneficiario != 1) ? "Salió del contrato"
        : C.Estado == 2 ? "Anulado"
        : "Vencido";
    /// <summary>Cómo terminó, en palabras: el motivo de anulación o la exclusión.</summary>
    public string? ComoTermino => Abierto ? null
        : SigueSinEl ? "Salió del contrato"
        : C.Estado == 2 && C.Motivo is > 0 ? "Anulado: " + RecorridoContratosService.Motivo(C.MotivoNombre)
        : C.Estado == 2 ? "Anulado"
        : C.EstadoBeneficiario != 1 ? "Salió del contrato"
        : "Venció";
}

public sealed class RecorridoContratos
{
    public List<FilaRecorrido> Filas { get; set; } = new();
    /// <summary>Contratos distintos (sin agrupar los paquetes de empresa).</summary>
    public int Contratos { get; set; }
    /// <summary>Cuántas fichas de persona tiene la cédula del paciente en Armonix (Cl03). Más de
    /// <see cref="RecorridoContratosService.MaxFichasPorCedula"/>: una cédula compartida (de relleno), y solo se usa la del caso.</summary>
    public int FichasDeLaCedula { get; set; } = 1;
    /// <summary>Cómo se buscaron los contratos: «cedula», «pasaporte» o «documento» (todas las fichas con ese documento, en su
    /// columna); solo la ficha del caso si es «por-nacer», «derivado» (cédula + un dígito, como un por nacer), «sin-documento»
    /// (vacío o de relleno) o «relleno» (el número lo comparten más de MaxFichasPorCedula fichas).</summary>
    public string Busqueda { get; set; } = "cedula";
    /// <summary>Las fichas de persona de las que salen los contratos (la del caso y las otras de su cédula).</summary>
    public int FichasUsadas => Filas.Select(f => f.C.Ficha).Where(x => x > 0).Distinct().Count();
    public DateTime? PrimeraInclusion { get; set; }
    /// <summary>La fecha contra la que se mira: la de la atención (si el dictamen la tiene) o hoy.</summary>
    public DateTime Referencia { get; set; }
    public bool ReferenciaEsAtencion { get; set; }
    public DateTime Hoy { get; set; }
    public List<FilaRecorrido> Cubrian => Filas.Where(f => f.CubriaReferencia).ToList();
    /// <summary>Desde cuándo tiene cobertura de salud sin interrupción hasta la fecha de referencia (null si ese día no la tenía).</summary>
    public DateTime? SinInterrupcionDesde { get; set; }
    /// <summary>El último hueco sin cobertura de salud antes de la referencia, si lo hubo.</summary>
    public (DateTime Desde, DateTime Hasta)? UltimoHueco { get; set; }
    public int ComoTitular => Filas.Count(f => f.Clase == "salud" && f.EsTitular);
    /// <summary>«2 activos · 1 anulado · 1 salió»: los contratos de salud por el estado del paciente en cada uno.</summary>
    public List<(string Estado, int Cuantos)> PorEstado => Filas.Where(f => f.Clase == "salud").GroupBy(f => f.EstadoPaciente)
        .OrderBy(g => g.Key switch { "Activo" => 0, "Anulado" => 1, "Salió del contrato" => 2, _ => 3 })
        .Select(g => (g.Key, g.Count())).ToList();
    public int ComoDependiente => Filas.Count(f => f.Clase == "salud" && !f.EsTitular);
}

/// <summary>El documento de una ficha de persona de Armonix (Cl03): cédula, pasaporte, PersonaTipoDocumento (true = cédula,
/// false = pasaporte) y los nombres (para reconocer un POR NACER).</summary>
public sealed record DocumentoPersona(string? Cedula, string? Pasaporte, bool? EsCedula, string? Nombres);

/// <summary>La ficha de uno de los contratos del recorrido para el paciente del caso, con lo que cambia frente al del caso.</summary>
public sealed record ContratoFichaVm(FichaAfiliado Ficha, FichaAfiliado? Caso, DateTime Dia, bool DiaEsAtencion, bool EsDelCaso, List<string> Diferencias);

public sealed class RecorridoContratosService
{
    // Productos que no cubren una atención médica: sus contratos van en «otros servicios» (o junto a su corporativo).
    private static readonly HashSet<string> Servicios = new(StringComparer.OrdinalIgnoreCase) { "DEN", "EXE", "TRA", "TRK", "DRS", "PCA", "TDC", "UNI", "PMF" };
    private static readonly HashSet<int> EstadosActivos = new() { 1, 16, 17 };   // Activo, Donación, Desgravamen (api-contrato)

    private readonly IConfiguration _config;
    private readonly ILogger<RecorridoContratosService> _log;

    public RecorridoContratosService(IConfiguration config, ILogger<RecorridoContratosService> log)
    {
        _config = config; _log = log;
    }

    /// <summary>El recorrido de la persona; null si no hay conexión a la base. <paramref name="completo"/> = false trae solo lo
    /// del chip y la pestaña (estados, fechas y nombre del plan): sin deducibles, carencias propias ni catálogos.</summary>
    public async Task<RecorridoContratos?> DeLaPersonaAsync(int persona, DateTime? atencion, (string Region, string Producto, int Numero)? delCaso, CancellationToken ct,
                                                            bool completo = true)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        var filas = new List<ContratoDePersona>();
        var fichasCedula = 1;
        string busqueda;
        await using (var cn = new SqlConnection(cs))
        {
            await cn.OpenAsync(ct);
            var (doc, doc2, columna, porQue) = DocumentoParaBuscar(await DocumentoAsync(cn, persona, ct));
            busqueda = porQue;
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 40;
            cmd.CommandText = Fichas(columna) + (completo ? Consulta : ConsultaResumen);
            cmd.Parameters.Add(new SqlParameter("@per", System.Data.SqlDbType.Int) { Value = persona });
            cmd.Parameters.Add(new SqlParameter("@doc", System.Data.SqlDbType.VarChar, 30) { Value = (object?)doc ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@doc2", System.Data.SqlDbType.VarChar, 30) { Value = (object?)doc2 ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@max", System.Data.SqlDbType.Int) { Value = MaxFichasPorCedula });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            // La consulta liviana no trae todas las columnas: la que falta se lee como vacía.
            var hay = Enumerable.Range(0, rd.FieldCount).Select(rd.GetName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (await rd.ReadAsync(ct))
            {
                object V(string c) => hay.Contains(c) ? rd[c] : DBNull.Value;
                string? S(string c) => V(c) is DBNull ? null : Convert.ToString(V(c))?.Trim();
                int? I(string c) => V(c) is DBNull ? null : Convert.ToInt32(V(c));
                DateTime? D(string c) => V(c) is DBNull ? null : Convert.ToDateTime(V(c));
                decimal? M(string c) => V(c) is DBNull ? null : Convert.ToDecimal(V(c));
                filas.Add(new ContratoDePersona(
                    Region(S("Region")), S("CodigoProducto") ?? "", S("NombreProducto"), I("ContratoNumero") ?? 0, S("CodigoPlan"), I("VersionPlan"), S("NombrePlan"),
                    I("CodigoEstadoContrato") ?? 0, S("NombreEstadoContrato"), D("FechaInicioContrato"), D("FechaFinContrato"), I("CodigoMotivoAnulacion"), S("NombreMotivo"),
                    I("EmpresaNumero"), S("RazonSocial"), I("ContratoAnterior"), V("ArrastraHistoria") is bool a && a,
                    I("Titular") ?? 0, S("TitularNombre"), I("CodigoRelacion") ?? 0, S("NombreRelacion"), I("EstadoBeneficiario") ?? 0, D("FechaInclusion"), D("FechaExclusion"),
                    S("NombreComercial"), I("DiasCarenciaAmbulatorio"), I("DiasCarenciaHospitalario"),
                    I("NDed") ?? 0, M("DedAmbos"), M("DedMin"), M("DedMax"), I("Propias") ?? 0, I("Ficha") ?? 0, S("FichaNombre")));
                fichasCedula = I("FichasCedula") ?? fichasCedula;
            }
        }
        var r = Armar(filas, persona, DateTime.Today, atencion, delCaso);
        r.FichasDeLaCedula = fichasCedula;
        r.Busqueda = busqueda is "cedula" or "pasaporte" or "documento" && fichasCedula > MaxFichasPorCedula ? "relleno" : busqueda;
        return r;
    }

    /// <summary>Más fichas de persona que esto con la misma cédula es una cédula compartida (las de relleno de la migración tienen
    /// decenas de personas distintas): ahí se usa solo la ficha del caso.</summary>
    public const int MaxFichasPorCedula = 5;

    // Antes de cada consulta: las fichas de persona con el mismo documento que el paciente (Armonix tiene a veces dos o más para
    // la misma persona, cada una con sus contratos). Como Armonix (Cl03PersonasDB.ObtenerNumerosPersonaClientePorCedula y
    // …PorPasaporte, OnCallService): una cédula se busca en PersonaCedula —con y sin el cero inicial— y un pasaporte en
    // PersonaPasaporte. @doc y @doc2 llegan ya revisados (DocumentoParaBuscar); NULL = solo la ficha del caso. Una ficha POR
    // NACER nunca se junta a otra: su documento es la CI del titular más un dígito (o la del titular, o un relleno).
    private static string Fichas(char columna) => FichasDeLaCedula.Replace("{DOCUMENTO}",
        columna == 'P' ? "PersonaPasaporte = @doc" : "PersonaCedula IN (@doc, @doc2)");

    private const string FichasDeLaCedula = @"
SET NOCOUNT ON;
DECLARE @pers TABLE (PersonaNumero int PRIMARY KEY);
IF @doc IS NOT NULL
    INSERT INTO @pers SELECT DISTINCT PersonaNumero FROM Salud.dbo.Cl03Personas WITH (NOLOCK)
    WHERE {DOCUMENTO}
      AND (PersonaNumero = @per OR (ISNULL(PersonaNombres, '') NOT LIKE '%POR NACER%' AND ISNULL(PersonaPrimerNombre, '') NOT LIKE '%POR NACER%'));
-- La ficha del caso va siempre (aunque su documento esté guardado con otro formato); con más de @max, solo ella.
IF NOT EXISTS (SELECT 1 FROM @pers WHERE PersonaNumero = @per) INSERT INTO @pers VALUES (@per);
DECLARE @fichas int = (SELECT COUNT(*) FROM @pers);
IF @fichas > @max BEGIN DELETE FROM @pers; INSERT INTO @pers VALUES (@per); END;
";

    /// <summary>Las fichas de persona de la misma cédula que <paramref name="persona"/> (ella incluida); solo ella si la cédula
    /// es compartida. Para abrir el detalle de un contrato que viene de otra ficha: el navegador no elige a quién consultar.</summary>
    public async Task<HashSet<int>> FichasDeLaMismaCedulaAsync(int persona, CancellationToken ct)
    {
        var r = new HashSet<int> { persona };
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return r;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        var (doc, doc2, columna, _) = DocumentoParaBuscar(await DocumentoAsync(cn, persona, ct));
        if (doc == null) return r;
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = Fichas(columna) + "SELECT PersonaNumero FROM @pers;";
        cmd.Parameters.Add(new SqlParameter("@per", System.Data.SqlDbType.Int) { Value = persona });
        cmd.Parameters.Add(new SqlParameter("@doc", System.Data.SqlDbType.VarChar, 30) { Value = doc });
        cmd.Parameters.Add(new SqlParameter("@doc2", System.Data.SqlDbType.VarChar, 30) { Value = (object?)doc2 ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@max", System.Data.SqlDbType.Int) { Value = MaxFichasPorCedula });
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(rd.GetInt32(0));
        return r;
    }

    /// <summary>El documento de la ficha de persona (Cl03): cédula, pasaporte, el tipo (PersonaTipoDocumento: true = cédula,
    /// false = pasaporte) y los nombres (para el POR NACER).</summary>
    private static async Task<DocumentoPersona> DocumentoAsync(SqlConnection cn, int persona, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = @"SELECT TOP 1 PersonaCedula, PersonaPasaporte, PersonaTipoDocumento, ISNULL(PersonaPrimerNombre, '') + ' ' + ISNULL(PersonaNombres, '')
                            FROM Salud.dbo.Cl03Personas WITH (NOLOCK) WHERE PersonaNumero = @per";
        cmd.Parameters.Add(new SqlParameter("@per", System.Data.SqlDbType.Int) { Value = persona });
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return new DocumentoPersona(null, null, null, null);
        string? S(int i) => rd[i] is DBNull ? null : Convert.ToString(rd[i]);
        return new DocumentoPersona(S(0), S(1), rd[2] is DBNull ? null : Convert.ToBoolean(rd[2]), S(3));
    }

    /// <summary>
    /// El documento con el que se buscan las otras fichas del paciente, en qué columna (C = PersonaCedula, P = PersonaPasaporte)
    /// y su otra forma; o null y por qué no. El documento sale del TIPO de la ficha, como en Armonix (MapPersonaDocumentoSegunTipo):
    /// cédula si PersonaTipoDocumento es true o vacío, pasaporte si es false; si ese campo está vacío o es de relleno, el otro
    /// (como ReservasEscritorioMapper, que salta «0000000000»).
    /// · «cedula»: una cédula ecuatoriana válida, con y sin el cero inicial (una de 9 dígitos se completa si así valida);
    /// · «pasaporte»: el pasaporte tal cual (en mayúsculas);
    /// · «documento»: lo que está en la columna de la cédula pero no valida como cédula (se busca tal cual);
    /// · «por-nacer»: la ficha es de un beneficiario POR NACER (su documento es la CI del titular + 1, 2 o 3: no es solo suyo);
    /// · «derivado»: el documento es una cédula válida más un dígito (11), como se registra a los por nacer, aunque la ficha ya
    ///   tenga el nombre del niño;
    /// · «sin-documento»: vacío o de relleno (menos de 5 letras o números, o casi todos iguales: «0000000000», «S/N»).
    /// </summary>
    public static (string? Documento, string? OtraForma, char Columna, string PorQue) DocumentoParaBuscar(DocumentoPersona d)
    {
        if ((d.Nombres ?? "").Contains("POR NACER", StringComparison.OrdinalIgnoreCase)) return (null, null, 'C', "por-nacer");
        static string Limpio(string? x) => (x ?? "").Trim().ToUpperInvariant();
        static bool Util(string x) { var c = x.Where(char.IsLetterOrDigit).ToList(); return c.Count >= 5 && c.Distinct().Count() >= 3; }
        var cedula = Limpio(d.Cedula);
        var pasaporte = Limpio(d.Pasaporte);
        // El campo del tipo de la ficha; si está vacío o es de relleno, el otro.
        var columna = d.EsCedula == false ? 'P' : 'C';
        if (columna == 'C' && !Util(cedula) && Util(pasaporte)) columna = 'P';
        else if (columna == 'P' && !Util(pasaporte) && Util(cedula)) columna = 'C';
        var doc = columna == 'P' ? pasaporte : cedula;
        // La CI del titular + un dígito (11) es el documento de un POR NACER, esté en la columna que esté.
        if (doc.Length == 11 && doc.All(char.IsDigit) && CedulaValida(doc[..10])) return (null, null, columna, "derivado");
        if (!Util(doc)) return (null, null, columna, "sin-documento");
        if (columna == 'P') return (doc, null, 'P', "pasaporte");
        var conCero = doc.Length == 9 && doc.All(char.IsDigit) ? "0" + doc : doc;
        if (CedulaValida(conCero)) return (conCero, conCero[0] == '0' ? conCero[1..] : null, 'C', "cedula");
        return (doc, null, 'C', "documento");
    }

    /// <summary>Cédula ecuatoriana: 10 dígitos, provincia 01-24 o 30 y dígito verificador módulo 10. El tercer dígito NO se
    /// limita a menos de 6: las cédulas de serie nueva (176…, 096…) lo tienen en 6 y son reales (5 de 39 pacientes, 20-oct-2026).</summary>
    public static bool CedulaValida(string c)
    {
        if (c.Length != 10 || !c.All(char.IsDigit)) return false;
        var provincia = int.Parse(c[..2]);
        if (!(provincia is >= 1 and <= 24 or 30)) return false;
        var suma = 0;
        for (var i = 0; i < 9; i++)
        {
            var v = (c[i] - '0') * (i % 2 == 0 ? 2 : 1);
            suma += v > 9 ? v - 9 : v;
        }
        return (10 - suma % 10) % 10 == c[9] - '0';
    }

    // Una sola ida: los contratos de la persona con todo lo que se muestra. Los catálogos van por OUTER APPLY TOP 1 (algunos
    // no tienen el código como llave única) y el plan por la VERSIÓN DEL CONTRATO, prefiriendo su región.
    private const string Consulta = @"
SELECT b.Region, b.CodigoProducto, b.ContratoNumero, c.CodigoPlan, c.VersionPlan, pl.NombrePlan, pl.NombreComercial,
       pl.DiasCarenciaAmbulatorio, pl.DiasCarenciaHospitalario, dd.NDed, dd.DedAmbos, dd.DedMin, dd.DedMax, c23.Propias,
       c.CodigoEstadoContrato, es.NombreEstadoContrato, c.FechaInicioContrato, c.FechaFinContrato, c.CodigoMotivoAnulacion, mo.NombreMotivo,
       c.EmpresaNumero, em.RazonSocial, c.ContratoAnterior, c.ArrastraHistoria, c.PersonaNumero AS Titular,
       LTRIM(RTRIM(ISNULL(ti.PersonaNombres, '')) + ' ' + RTRIM(ISNULL(ti.PersonaApellidos, ''))) AS TitularNombre,
       b.CodigoRelacion, re.NombreRelacion, b.EstadoBeneficiario, b.FechaInclusion, b.FechaExclusion, pr.NombreProducto,
       b.PersonaNumero AS Ficha, LTRIM(RTRIM(ISNULL(fp.PersonaNombres, '')) + ' ' + RTRIM(ISNULL(fp.PersonaApellidos, ''))) AS FichaNombre, @fichas AS FichasCedula
FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
LEFT JOIN Salud.dbo.Cl03Personas fp WITH (NOLOCK) ON fp.PersonaNumero = b.PersonaNumero
JOIN Salud.dbo.Cl04Contratos c WITH (NOLOCK) ON c.Region = b.Region AND c.CodigoProducto = b.CodigoProducto AND c.ContratoNumero = b.ContratoNumero
OUTER APPLY (SELECT TOP 1 p.NombrePlan, p.NombreComercial, p.DiasCarenciaAmbulatorio, p.DiasCarenciaHospitalario FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
             WHERE p.CodigoProducto = c.CodigoProducto AND p.CodigoPlan = c.CodigoPlan AND p.VersionPlan = c.VersionPlan
             ORDER BY CASE WHEN p.Region = c.Region THEN 0 ELSE 1 END) pl
-- El deducible de la versión del contrato: las filas de UNA región (la del contrato si existe), como la ficha.
OUTER APPLY (SELECT TOP 1 x.Region FROM Salud.dbo.Pr03Deducibles x WITH (NOLOCK)
             WHERE x.CodigoProducto = c.CodigoProducto AND x.CodigoPlan = c.CodigoPlan AND x.VersionPlan = c.VersionPlan
             ORDER BY CASE WHEN x.Region = c.Region THEN 0 ELSE 1 END, x.Region) rd
OUTER APPLY (SELECT COUNT(*) AS NDed, MAX(CASE WHEN x.TipoCobertura = 'Ambos' THEN x.MontoDeducible END) AS DedAmbos,
                    MIN(x.MontoDeducible) AS DedMin, MAX(x.MontoDeducible) AS DedMax
             FROM Salud.dbo.Pr03Deducibles x WITH (NOLOCK)
             WHERE x.CodigoProducto = c.CodigoProducto AND x.CodigoPlan = c.CodigoPlan AND x.VersionPlan = c.VersionPlan AND x.Region = rd.Region) dd
-- Carencias propias del contrato para el paciente (Cl23, activas): reemplazan a las del plan; el detalle, al abrirlo.
OUTER APPLY (SELECT COUNT(*) AS Propias FROM Salud.dbo.Cl23CarenciasContrato x WITH (NOLOCK)
             WHERE x.Region = b.Region AND x.CodigoProducto = b.CodigoProducto AND x.ContratoNumero = b.ContratoNumero
               AND x.PersonaNumero = b.PersonaNumero AND x.Estadocar = 1) c23
OUTER APPLY (SELECT TOP 1 x.NombreEstadoContrato FROM Salud.dbo.Cl13EstadoContrato x WITH (NOLOCK) WHERE x.CodigoEstadoContrato = c.CodigoEstadoContrato) es
OUTER APPLY (SELECT TOP 1 x.NombreMotivoAnulacion AS NombreMotivo FROM Salud.dbo.Cl10CatalogoMotivosAnulacion x WITH (NOLOCK) WHERE x.CodigoMotivoAnulacion = c.CodigoMotivoAnulacion) mo
OUTER APPLY (SELECT TOP 1 x.RazonSocial FROM Salud.dbo.Cl01Empresas x WITH (NOLOCK) WHERE x.EmpresaNumero = c.EmpresaNumero) em
LEFT JOIN Salud.dbo.Cl03Personas ti WITH (NOLOCK) ON ti.PersonaNumero = c.PersonaNumero
OUTER APPLY (SELECT TOP 1 x.NombreRelacion FROM Salud.dbo.Cl12RelacionDependientes x WITH (NOLOCK) WHERE x.CodigoRelacion = b.CodigoRelacion) re
OUTER APPLY (SELECT TOP 1 x.NombreProducto FROM Salud.dbo.Pr01Productos x WITH (NOLOCK) WHERE x.CodigoProducto = b.CodigoProducto) pr
WHERE b.PersonaNumero IN (SELECT PersonaNumero FROM @pers)";

    // Lo del chip y la pestaña, al abrir el caso: estados y fechas de la persona en cada contrato, el nombre del plan (para
    // separar los servicios y nombrar lo que lo cubría ese día) y la empresa (para nombrar un corporativo). Lo demás, al abrir
    // el cajón.
    private const string ConsultaResumen = @"
SELECT b.Region, b.CodigoProducto, b.ContratoNumero, c.CodigoPlan, c.VersionPlan, pl.NombrePlan, pl.NombreComercial,
       c.CodigoEstadoContrato, c.FechaInicioContrato, c.FechaFinContrato, c.EmpresaNumero, em.RazonSocial, c.PersonaNumero AS Titular,
       b.CodigoRelacion, b.EstadoBeneficiario, b.FechaInclusion, b.FechaExclusion, b.PersonaNumero AS Ficha, @fichas AS FichasCedula
FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
JOIN Salud.dbo.Cl04Contratos c WITH (NOLOCK) ON c.Region = b.Region AND c.CodigoProducto = b.CodigoProducto AND c.ContratoNumero = b.ContratoNumero
OUTER APPLY (SELECT TOP 1 p.NombrePlan, p.NombreComercial FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
             WHERE p.CodigoProducto = c.CodigoProducto AND p.CodigoPlan = c.CodigoPlan AND p.VersionPlan = c.VersionPlan
             ORDER BY CASE WHEN p.Region = c.Region THEN 0 ELSE 1 END) pl
OUTER APPLY (SELECT TOP 1 x.RazonSocial FROM Salud.dbo.Cl01Empresas x WITH (NOLOCK) WHERE x.EmpresaNumero = c.EmpresaNumero) em
WHERE b.PersonaNumero IN (SELECT PersonaNumero FROM @pers)";

    // ── Las reglas (puras: se prueban sin base) ─────────────────────────────────────────────────────────────

    public static RecorridoContratos Armar(IReadOnlyList<ContratoDePersona> contratos, int persona, DateTime hoy, DateTime? atencion,
                                           (string Region, string Producto, int Numero)? delCaso = null)
    {
        var r = new RecorridoContratos
        {
            Hoy = hoy.Date, Referencia = (atencion ?? hoy).Date, ReferenciaEsAtencion = atencion != null,
            Contratos = contratos.Select(c => (c.Region.ToUpperInvariant(), c.Producto, c.Numero)).Distinct().Count(),
            PrimeraInclusion = contratos.Where(c => c.Inclusion != null).Select(c => c.Inclusion).Min()
        };
        // Un contrato, una fila: si la persona está en él con dos fichas (pasa en 4.067 contratos de Armonix), se toma la de la
        // ficha del caso; si no está, la activa; si no, la de la inclusión más reciente. Sin esto, el mismo contrato saldría dos
        // veces y el día de la atención contaría como doble cobertura.
        var filas = contratos.Where(c => c.Inclusion != null)
            .GroupBy(c => (c.Region.ToUpperInvariant(), c.Producto.ToUpperInvariant(), c.Numero))
            .Select(g =>
            {
                var c = g.OrderByDescending(x => x.Ficha == persona || x.Ficha == 0).ThenByDescending(x => x.EstadoBeneficiario == 1)
                         .ThenByDescending(x => x.Inclusion).First();
                var f = Fila(c, persona, hoy.Date);
                f.FichasEnElContrato = g.Select(x => x.Ficha).Where(x => x > 0).Distinct().Count();
                return f;
            }).ToList();

        // Los paquetes de empresa: el exequial, dental y travel que vienen con un corporativo (misma empresa, mismas fechas,
        // misma inclusión) van en la fila del corporativo. Lo demás que no es de salud queda como servicio suelto.
        var salud = filas.Where(f => f.Clase == "salud").ToList();
        foreach (var s in filas.Where(f => f.Clase == "servicio").ToList())
        {
            var dueno = salud.FirstOrDefault(f => f.C.EmpresaNumero is > 1 && f.C.EmpresaNumero == s.C.EmpresaNumero
                && string.Equals(f.C.Region, s.C.Region, StringComparison.OrdinalIgnoreCase)
                && f.C.Inicio == s.C.Inicio && f.C.Fin == s.C.Fin && f.C.Inclusion == s.C.Inclusion);
            if (dueno == null) continue;
            dueno.Acompanan.Add(s.C);
            filas.Remove(s);
        }
        foreach (var f in filas)
        {
            f.CubriaReferencia = f.Clase == "salud" && Cubre(f, r.Referencia);
            f.EsDelCaso = delCaso is { } k && f.C.Numero == k.Numero && string.Equals(f.C.Producto, k.Producto, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(f.C.Region, Region(k.Region), StringComparison.OrdinalIgnoreCase);
        }
        // Salud primero y en orden de inclusión: se lee como una escalera; los servicios sueltos, al final.
        r.Filas = filas.OrderBy(f => f.Clase == "salud" ? 0 : 1).ThenBy(f => f.Desde).ThenBy(f => f.C.Numero).ToList();
        (r.SinInterrupcionDesde, r.UltimoHueco) = Continuidad(r.Filas.Where(f => f.Clase == "salud"), r.Referencia);
        return r;
    }

    private static FilaRecorrido Fila(ContratoDePersona c, int persona, DateTime hoy)
    {
        var desde = c.Inclusion!.Value.Date;
        var finContrato = c.Fin?.Date;
        // Sigue en el contrato: el contrato está activo y no ha vencido, y él sigue incluido.
        var abierto = EstadosActivos.Contains(c.Estado) && c.EstadoBeneficiario == 1
                      && (finContrato == null || finContrato >= hoy) && (c.Exclusion == null || c.Exclusion.Value.Date >= hoy);
        DateTime? hasta = null;
        if (!abierto)
        {
            var excl = c.Exclusion?.Date;
            hasta = excl != null && finContrato != null ? (excl < finContrato ? excl : finContrato) : excl ?? finContrato ?? desde;
            if (hasta < desde) hasta = desde;
        }
        var sigueSinEl = !abierto && EstadosActivos.Contains(c.Estado) && finContrato != null && hasta != null && finContrato > hasta.Value.AddDays(30);
        return new FilaRecorrido
        {
            C = c, Clase = EsServicio(c) ? "servicio" : "salud", EsTitular = c.Titular == (c.Ficha > 0 ? c.Ficha : persona) || c.Relacion == 1,
            OtraFicha = c.Ficha > 0 && c.Ficha != persona,
            Desde = desde, Abierto = abierto, Hasta = hasta, SigueSinEl = sigueSinEl
        };
    }

    /// <summary>Ese día lo cubría: estaba incluido (desde su inclusión hasta antes de su salida; si sigue, hasta el fin del contrato).</summary>
    public static bool Cubre(FilaRecorrido f, DateTime dia) =>
        f.Desde <= dia && (f.Abierto ? (f.C.Fin == null || dia <= f.C.Fin.Value.Date) : dia < f.Hasta!.Value);

    /// <summary>Desde cuándo hay cobertura de salud sin interrupción hasta <paramref name="dia"/>, y el último hueco antes.
    /// Dos periodos que se tocan o se separan por un día cuentan como seguidos (renovaciones: termina el 1, empieza el 1).</summary>
    public static (DateTime? Desde, (DateTime, DateTime)? Hueco) Continuidad(IEnumerable<FilaRecorrido> salud, DateTime dia)
    {
        var tramos = salud.Where(f => f.Desde <= dia)
                          .Select(f => (Ini: f.Desde, Fin: f.Abierto ? (f.C.Fin?.Date ?? dia) : f.Hasta!.Value))
                          .OrderBy(t => t.Ini).ToList();
        if (tramos.Count == 0) return (null, null);
        var unidos = new List<(DateTime Ini, DateTime Fin)>();
        foreach (var t in tramos)
        {
            if (unidos.Count > 0 && t.Ini <= unidos[^1].Fin.AddDays(1))
                unidos[^1] = (unidos[^1].Ini, t.Fin > unidos[^1].Fin ? t.Fin : unidos[^1].Fin);
            else unidos.Add(t);
        }
        var i = unidos.FindLastIndex(u => u.Ini <= dia && dia <= u.Fin);
        if (i >= 0) return (unidos[i].Ini, i > 0 ? (unidos[i - 1].Fin, unidos[i].Ini) : null);
        // Ese día no tenía cobertura de salud: el hueco va desde que terminó la última hasta ese día.
        var previo = unidos.LastOrDefault(u => u.Fin < dia);
        return (null, previo == default ? null : (previo.Fin, dia));
    }

    public static bool EsServicio(ContratoDePersona c) =>
        Servicios.Contains(c.Producto)
        || (c.NombrePlan ?? "").Contains("DENTAL", StringComparison.OrdinalIgnoreCase)
        || (c.CodigoPlan ?? "").StartsWith("MASVLT", StringComparison.OrdinalIgnoreCase)
        || (c.CodigoPlan ?? "").StartsWith("PRGVLT", StringComparison.OrdinalIgnoreCase);

    // ── La ficha de otro contrato frente a la del caso ──

    /// <summary>La carencia del paciente en ese contrato el día que se mira: cumplida (y desde cuándo) o en curso (hasta cuándo).
    /// null si el contrato no tiene carencia para esa cobertura.</summary>
    public static (bool Cumplida, DateTime Fecha)? Carencia(string? hastaIso, DateTime dia) =>
        DateTime.TryParse(hastaIso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var h) ? (h.Date <= dia.Date, h.Date) : null;

    /// <summary>
    /// Lo que cambia para el paciente si se mira este contrato en vez del del caso: preexistencias que están en uno y no en el
    /// otro, carencias que el día de la atención estaban cumplidas en uno y no en el otro, otro deducible, otro plan. Es lo que
    /// sirve para decidir; lo igual no se repite.
    /// </summary>
    public static List<string> Diferencias(FichaAfiliado otro, FichaAfiliado? caso, DateTime dia)
    {
        var d = new List<string>();
        if (caso == null) return d;
        string Lista(IEnumerable<string> c) { var l = c.ToList(); return l.Count == 1 ? l[0] : string.Join(", ", l.Take(l.Count - 1)) + " y " + l[^1]; }
        // Las dos listas de la ficha: la corta (códigos) y la del detalle (una ficha completada en segundo plano solo trae esta).
        static HashSet<string> Codigos(FichaAfiliado f) => f.PacientePreexistencias.Concat((f.Preexistencias ?? new()).Select(p => p.Codigo))
                                                            .Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).ToHashSet();
        var aqui = Codigos(otro);
        var alla = Codigos(caso);
        var soloAqui = aqui.Except(alla).OrderBy(c => c).ToList();
        var soloAlla = alla.Except(aqui).OrderBy(c => c).ToList();
        if (soloAqui.Count > 0) d.Add($"Aquí tiene registrada{(soloAqui.Count == 1 ? "" : "s")} la{(soloAqui.Count == 1 ? "" : "s")} preexistencia{(soloAqui.Count == 1 ? "" : "s")} {Lista(soloAqui)}, que en el contrato del caso no está{(soloAqui.Count == 1 ? "" : "n")}.");
        if (soloAlla.Count > 0) d.Add($"En el contrato del caso tiene {Lista(soloAlla)} como preexistencia; aquí no.");

        foreach (var (nombre, a, b) in new[] { ("ambulatoria", otro.CarenciaAmbHasta, caso.CarenciaAmbHasta), ("hospitalaria", otro.CarenciaHospHasta, caso.CarenciaHospHasta) })
        {
            var ca = Carencia(a, dia); var cb = Carencia(b, dia);
            if (ca is { Cumplida: false } x && cb is not { Cumplida: false })
                d.Add($"Aquí la carencia {nombre} no estaba cumplida ese día (se cumple el {x.Fecha:dd/MM/yyyy}); en el del caso, sí.");
            else if (cb is { Cumplida: false } y && ca is not { Cumplida: false })
                d.Add($"Aquí la carencia {nombre} ya estaba cumplida ese día; en el del caso, no (se cumple el {y.Fecha:dd/MM/yyyy}).");
        }
        if (otro.DeducibleMonto != null && caso.DeducibleMonto != null && otro.DeducibleMonto != caso.DeducibleMonto)
            d.Add($"Deducible de {Dolares(otro.DeducibleMonto.Value)} aquí; {Dolares(caso.DeducibleMonto.Value)} en el del caso.");
        if (!string.Equals(otro.CodigoPlanInterno, caso.CodigoPlanInterno, StringComparison.OrdinalIgnoreCase))
            d.Add($"Otro plan: {Nombre(otro.NombreComercial ?? otro.NombrePlan) ?? otro.CodigoPlanInterno}, con sus propias coberturas y topes (su anexo).");
        return d;
    }

    /// <summary>Qué pasa con una preexistencia del paciente el día que se mira: no se liquida (hallazgo), no se cubre, en
    /// carencia hasta… o se cubre desde…; con el tono para pintarlo (mal, aviso, ok o ninguno).</summary>
    public static (string Texto, string Tono) CoberturaPreexistencia(PreexistenciaFicha p, DateTime dia, string cuando)
    {
        if (p.Tipo == 3) return ("no se liquida", "mal");
        if (p.NoSeCubre) return ("no se cubre", "mal");
        var desde = DateTime.TryParse(p.CubreHospDesde ?? p.CubreAmbDesde, out var dd) ? dd : (DateTime?)null;
        if (desde == null) return ("sin fecha de cobertura", "");
        return desde > dia ? ($"en carencia {cuando}: se cubre desde el {desde:dd/MM/yyyy}", "aviso") : ($"se cubre desde el {desde:dd/MM/yyyy}", "ok");
    }

    /// <summary>Cuánto estuvo: «9 años y 1 mes», «8 meses», «menos de un mes».</summary>
    public static string Duracion(DateTime desde, DateTime hasta)
    {
        var meses = (hasta.Year - desde.Year) * 12 + hasta.Month - desde.Month - (hasta.Day < desde.Day ? 1 : 0);
        var (a, m) = (Math.Max(meses, 0) / 12, Math.Max(meses, 0) % 12);
        var partes = new List<string>();
        if (a > 0) partes.Add($"{a} año{(a == 1 ? "" : "s")}");
        if (m > 0) partes.Add($"{m} mes{(m == 1 ? "" : "es")}");
        return partes.Count == 0 ? "menos de un mes" : string.Join(" y ", partes);
    }

    /// <summary>«US$ 10.000,00», como el resto de Nexus.</summary>
    public static string Dolares(decimal v) => "US$ " + v.ToString("N2", new CultureInfo("es-EC"));

    /// <summary>La primera fecha que aparezca en el texto: «28/08/2026», «2026-08-28», «Atención del 28-08-2026».</summary>
    public static DateTime? FechaDe(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(texto, @"(\d{4})-(\d{1,2})-(\d{1,2})|(\d{1,2})[/\-.](\d{1,2})[/\-.](\d{4})");
        if (!m.Success) return null;
        var (a, me, di) = m.Groups[1].Success ? (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value) : (m.Groups[6].Value, m.Groups[5].Value, m.Groups[4].Value);
        try { return new DateTime(int.Parse(a), int.Parse(me), int.Parse(di)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // ── Texto ──

    /// <summary>«CORPORATIVO» → «Corporativo»; «ONC.PREMIUM 2015» → «Onc. premium 2015»; las siglas cortas quedan.</summary>
    public static string? Nombre(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ");
        if (s.Any(char.IsLower)) return s;   // ya viene escrito a mano
        var ti = new CultureInfo("es-EC").TextInfo;
        // Las siglas cortas («LG», «ONC») y lo que lleva punto («S.A.», «8.000») quedan como vienen.
        var palabras = s.Split(' ').Select(p => p.Contains('.') || (p.Length <= 3 && p.All(ch => char.IsUpper(ch) || char.IsDigit(ch)) && !EsPalabraCorta(p))
                                                ? p : ti.ToTitleCase(p.ToLowerInvariant()));
        var t = string.Join(' ', palabras);
        // Conectores en minúscula, salvo al inicio.
        foreach (var con in new[] { "De", "Del", "La", "Las", "Los", "Y", "En", "Por", "Para", "Con", "Que", "A", "Al", "El" })
            t = System.Text.RegularExpressions.Regex.Replace(t, $@"(?<=\s){con}(?=\s)", con.ToLowerInvariant());
        return t;
    }

    private static bool EsPalabraCorta(string p) => p is "DE" or "DEL" or "LA" or "LAS" or "LOS" or "Y" or "EN" or "POR" or "CON" or "QUE" or "A" or "AL" or "EL" or "SU";

    /// <summary>El tipo de la preexistencia (Cl07.CodigoTipoEnf), como lo dice Armonix.</summary>
    public static string TipoPreexistencia(int tipo) => tipo switch
    {
        1 => "declarada", 2 => "no declarada", 3 => "hallazgo", 4 => "discapacidad", 5 => "por cambio de plan",
        7 => "discapacidad no declarada", _ => "sin tipo"
    };

    /// <summary>E780 → E78.0, como lo escribe el médico.</summary>
    public static string Cie(string c)
    {
        c = (c ?? "").Trim().ToUpperInvariant();   // Armonix guarda algunos en minúscula («j30»)
        return c.Length > 3 && !c.Contains('.') ? c[..3] + "." + c[3..] : c;
    }

    /// <summary>El parentesco con tilde: el catálogo Cl12 lo trae en mayúsculas y sin ella («CONYUGE»).</summary>
    public static string Parentesco(int codigo, string? nombre) => codigo switch
    {
        2 => "Cónyuge", 3 => "Hijo/a", 4 => "Padre o madre", 10 => "Hermano/a", 19 => "Nieto/a", 27 => "Abuelo/a", 39 => "Suegro/a",
        _ => Nombre(nombre) ?? "Dependiente"
    };

    public static string NombreProducto(ContratoDePersona c) => c.Producto.ToUpperInvariant() switch
    {
        "IND" when EsServicio(c) => "Dental",
        "IND" => "Individual", "COR" => "Corporativo", "CPO" => "Corporativo pool oncológico", "POO" => "Pool",
        "ONC" => "Oncocare", "XPR" => "Experience", "RTM" => "Respaldo Total masivo", "DEN" => "Dental",
        "EXE" => "Exequial", "TRA" => "Travel", "TRK" => "Tranki", "DRS" => "DrSalud Online",
        _ => Nombre(c.ProductoNombre) ?? c.Producto
    };

    /// <summary>El motivo de anulación como se dice: «DEJARON DE TRABAJAR EN LA EMPRESA ANUL.CLIENT» → «dejaron de trabajar en
    /// la empresa». Se quitan las colas del catálogo («ANUL.CLIENTE», «ANUL.CLIENT»).</summary>
    public static string Motivo(string? m)
    {
        if (string.IsNullOrWhiteSpace(m)) return "sin motivo registrado";
        var t = System.Text.RegularExpressions.Regex.Replace(m.Trim(), @"\s*ANUL\.?\s*CLIENT?E?\.?$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim().ToLowerInvariant();
        return t.Length == 0 ? "sin motivo registrado" : t;
    }

    /// <summary>«COSTA» / «Costa» → «Costa».</summary>
    public static string Region(string? r) =>
        string.IsNullOrWhiteSpace(r) ? "" : char.ToUpperInvariant(r.Trim()[0]) + r.Trim()[1..].ToLowerInvariant();
}
