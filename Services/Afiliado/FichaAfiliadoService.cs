using System.Text.Json.Serialization;
using app_ocr_ai_models.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Afiliado;

// ============================================================
// REQ-046k/l — La ficha del PACIENTE del reembolso, resuelta de la BASE.
//
// Un reembolso es de UNA persona (a veces un dependiente, no el titular). El
// ejecutivo tiene que saber, sin adivinar: para QUIÉN es, si su carencia está
// cumplida, si tiene preexistencias y con qué deducible se procesa. Eso se
// consulta, no se le pregunta a la IA (antes escalaba "no se resolvió el plan"
// y "falta fecha de inicio para descartar carencia").
//
// Cadena (medida con el sobre NA-2981656 / contrato 512185):
//   bdd_Salud_Consultas.dbo.Sobre (NumeroSobre) → IdSobre
//   bdd_Salud_Consultas.dbo.DatosSobreApp (IdSobre) → NumeroPersonaPaciente + NombrePaciente  ← el PACIENTE
//   Salud.dbo.Cl04Contratos (ContratoNumero) → CodigoPlan (N5-D-S), VersionPlan, PersonaNumero (titular), Region
//   Salud.dbo.Cl03Personas (PersonaNumero) → cédula + nombre
//   Salud.dbo.Pr02Planes (CodigoPlan) → NombrePlan + AnexoPlan (URL PDF) + días de carencia amb/hosp
//   Salud.dbo.Pr03Deducibles (CodigoPlan) → MontoDeducible
//   Salud.dbo.Cl05Beneficiarios (ContratoNumero,PersonaNumero) → FechaInclusion (→ carencia)
//   Salud.dbo.Cl07DiagnosticosNoCubiertos (ContratoNumero,PersonaNumero) → preexistencias (CIE-10)
//   Nexus.dbo.Anexo (por nombre comercial del plan) → anexo cargado
// ============================================================

public sealed class FichaAfiliadoService
{
    private readonly IConfiguration _config;
    private readonly OCRDbContext _db;
    private readonly ILogger<FichaAfiliadoService> _log;

    public FichaAfiliadoService(IConfiguration config, OCRDbContext db, ILogger<FichaAfiliadoService> log)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _db     = db     ?? throw new ArgumentNullException(nameof(db));
        _log    = log    ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Resuelve la ficha del PACIENTE del reembolso. Necesita el número de sobre
    /// (para identificar al paciente) y el de contrato (para el plan). Devuelve
    /// null si no hay contrato o falta la cadena SaludReclamos.
    /// </summary>
    public async Task<FichaAfiliado?> ResolverAsync(string? numeroSobre, string? numeroContrato,
        string? producto = null, string? region = null, int? pacienteNumero = null, CancellationToken ct = default)
    {
        // Lo que manda el llamador (contexto del caso / Armonix) es el RESPALDO: si el sobre
        // está en Consultas, la identidad del contrato sale de la fila del SOBRE (paso 1).
        int contrato = 0;
        if (!string.IsNullOrWhiteSpace(numeroContrato))
            int.TryParse(new string(numeroContrato.Where(char.IsDigit).ToArray()), out contrato);

        var connSalud = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(connSalud))
        {
            _log.LogWarning("[REQ-046k] ConnectionStrings:SaludReclamos no configurada; no se resuelve la ficha.");
            return null;
        }

        producto = string.IsNullOrWhiteSpace(producto) ? null : producto.Trim();
        region   = string.IsNullOrWhiteSpace(region)   ? null : region.Trim();

        var ficha = new FichaAfiliado();
        int diasCarenciaAmb = 0, diasCarenciaHosp = 0;
        decimal? codigoContrato = null;   // llave ÚNICA del contrato, si el sobre está en Consultas

        try
        {
            // ── PASO 1: el SOBRE dice de qué contrato es y quién es el PACIENTE ──
            // La fila del sobre trae la llave completa (NumeroContrato + CodigoRegion +
            // CodigoProducto) y el CodigoContrato (único). OJO: ContratoNumero solo NO es
            // único: el mismo 4048913 es un COR/Costa de 2000 (plan AT0501063003) y un
            // IND/Sierra de 2022 (plan N3-D-C). Si el sobre está en Consultas, SU fila manda;
            // lo que mandó el llamador solo se usa cuando el sobre aún no está ahí.
            var connCons = _config.GetConnectionString("SaludConsultas");
            if (!string.IsNullOrWhiteSpace(numeroSobre) && !string.IsNullOrWhiteSpace(connCons))
            {
                try
                {
                    await using var cc = new SqlConnection(connCons);
                    await cc.OpenAsync(ct);
                    await using var cmd = new SqlCommand(
                        @"SELECT TOP 1 s.NumeroContrato, s.CodigoContrato, s.CodigoRegion, s.CodigoProducto,
                                 da.NumeroPersonaPaciente, da.NombrePaciente
                          FROM dbo.Sobre s
                          LEFT JOIN dbo.DatosSobreApp da ON da.IdSobre = s.IdSobre
                          WHERE s.NumeroSobre = @s", cc);
                    cmd.Parameters.AddWithValue("@s", numeroSobre.Trim());
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (await r.ReadAsync(ct))
                    {
                        if (r["NumeroContrato"] != DBNull.Value)
                        {
                            var delSobre = Convert.ToInt32(r["NumeroContrato"]);
                            if (contrato > 0 && delSobre != contrato)
                                _log.LogWarning("[REQ-046k] Sobre {Sobre}: contrato del sobre ({DelSobre}) ≠ recibido ({Recibido}); manda el sobre.", numeroSobre, delSobre, contrato);
                            contrato = delSobre;
                        }
                        if (r["CodigoContrato"] != DBNull.Value) codigoContrato = Convert.ToDecimal(r["CodigoContrato"]);
                        var prodSobre = r["CodigoProducto"] == DBNull.Value ? null : r["CodigoProducto"]?.ToString()?.Trim();
                        var regSobre  = r["CodigoRegion"]   == DBNull.Value ? null : r["CodigoRegion"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(prodSobre)) producto = prodSobre;
                        if (!string.IsNullOrWhiteSpace(regSobre))  region   = regSobre;
                        ficha.PacienteNumero = r["NumeroPersonaPaciente"] == DBNull.Value ? null : Convert.ToInt32(r["NumeroPersonaPaciente"]);
                        ficha.PacienteNombre = r["NombrePaciente"]?.ToString()?.Trim();
                    }
                }
                catch (Exception ex) { _log.LogWarning(ex, "[REQ-046k] No se pudo leer el sobre {Sobre} en Consultas.", numeroSobre); }
            }

            if (contrato <= 0 && codigoContrato == null)
            {
                _log.LogWarning("[REQ-046k] Sobre {Sobre}: sin número de contrato (ni del sobre ni del llamador); no se resuelve.", numeroSobre);
                return null;
            }
            ficha.NumeroContrato = contrato > 0 ? contrato.ToString() : null;

            await using var cn = new SqlConnection(connSalud);
            await cn.OpenAsync(ct);

            // ── PASO 2: contrato → plan interno, versión, titular, región ──
            // Llave: CodigoContrato (único) si lo tenemos; si no, la compuesta
            // ContratoNumero + producto + región. Sin desempate, el TOP 1 traía un
            // contrato distinto (otro plan, otro titular): el defecto reportado.
            // Sin CodigoContrato y sin producto+región la llave está incompleta: no se adivina.
            if (codigoContrato == null && (producto == null || region == null))
            {
                _log.LogWarning("[REQ-046k] Contrato {Contrato}: sin CodigoContrato ni producto+región; llave incompleta, no se resuelve.", contrato);
                return null;
            }
            var whereContrato = codigoContrato != null
                ? "c.CodigoContrato=@cc"
                : "c.ContratoNumero=@c AND c.CodigoProducto=@prod AND c.Region=@reg";
            // Estado por catálogo Cl13EstadoContrato (1 = Activo, 2 = Anulado…). Vigente hoy =
            // estado 1 y FechaFinContrato no vencida: un contrato anulado no cubre nada.
            await using (var cmd = new SqlCommand(
                $@"SELECT c.ContratoNumero, c.CodigoContrato, c.CodigoPlan, c.VersionPlan, c.PersonaNumero, c.Region, c.CodigoProducto,
                          c.CodigoEstadoContrato, e.NombreEstadoContrato, c.FechaInicioContrato, c.FechaFinContrato, c.NivelReferencia
                   FROM Salud.dbo.Cl04Contratos c
                   LEFT JOIN Salud.dbo.Cl13EstadoContrato e ON e.CodigoEstadoContrato = c.CodigoEstadoContrato
                   WHERE {whereContrato}", cn))
            {
                cmd.Parameters.AddWithValue("@c", contrato);
                cmd.Parameters.AddWithValue("@cc", (object?)codigoContrato ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@prod", (object?)producto ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@reg", (object?)region ?? DBNull.Value);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return null;
                contrato                   = Convert.ToInt32(r["ContratoNumero"]);   // por si solo llegó el CodigoContrato
                ficha.NumeroContrato       = contrato.ToString();
                ficha.CodigoContrato       = r["CodigoContrato"]?.ToString();
                ficha.CodigoPlanInterno    = r["CodigoPlan"]?.ToString();
                ficha.VersionPlan          = r["VersionPlan"] == DBNull.Value ? null : Convert.ToInt32(r["VersionPlan"]);
                ficha.PersonaNumero        = r["PersonaNumero"] == DBNull.Value ? null : Convert.ToInt32(r["PersonaNumero"]);
                ficha.Region               = r["Region"]?.ToString()?.Trim();
                ficha.Producto             = r["CodigoProducto"]?.ToString()?.Trim();
                ficha.NivelContrato        = r["NivelReferencia"] == DBNull.Value ? null : Convert.ToInt32(r["NivelReferencia"]);
                ficha.EstadoContrato       = r["CodigoEstadoContrato"]?.ToString()?.Trim();
                ficha.EstadoContratoNombre = r["NombreEstadoContrato"]?.ToString()?.Trim();
                DateTime? fin = r["FechaFinContrato"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaFinContrato"]).Date;
                ficha.FechaInicio          = r["FechaInicioContrato"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaInicioContrato"]).ToString("yyyy-MM-dd");
                ficha.FechaFin             = fin?.ToString("yyyy-MM-dd");
                ficha.ContratoVigente      = ficha.EstadoContrato == "1" && (fin == null || fin >= DateTime.Today);
            }

            // El paciente lo dice el SOBRE o lo elige el AUDITOR. NUNCA se asume el titular:
            // medido, 29.340 de 103.735 contratos IND activos (28 %) tienen un titular que no
            // es beneficiario — quien contrata no es necesariamente quien tiene cobertura.
            if (pacienteNumero is int elegido) { ficha.PacienteNumero = elegido; ficha.PacienteNombre = null; ficha.PacienteOrigen = "auditor"; }
            else if (ficha.PacienteNumero != null) ficha.PacienteOrigen = "sobre";

            // ── PASO 3: titular del contrato (contexto; NO es el paciente) ──
            if (ficha.PersonaNumero is int pn)
                (ficha.TitularNombre, ficha.TitularCedula) = await LeerPersonaAsync(cn, pn, ct);

            // ── PASO 4: plan → nombre comercial, URL de anexo, DÍAS DE CARENCIA ──
            // PK real de Pr02Planes: (Region, CodigoProducto, CodigoPlan, VersionPlan). La
            // VERSIÓN la trae el contrato: leer la última (ORDER BY VersionPlan DESC) servía
            // los términos de otra versión del plan, no la que el afiliado contrató.
            if (!string.IsNullOrWhiteSpace(ficha.CodigoPlanInterno) && ficha.VersionPlan == null)
                _log.LogWarning("[REQ-046k] Contrato {Contrato} sin VersionPlan: no se resuelve el plan.", contrato);
            // OJO (medido en SQLCORPROD): el catálogo NO está replicado por región. N5-D-C solo
            // existe bajo 'Sierra' en Pr02Planes aunque lo contraten en Costa (4531056). Con Region
            // en el WHERE, un contrato Costa quedaba sin plan, sin deducible y sin anexo. Se busca
            // por (Producto, Plan, Versión) PREFIRIENDO la fila de la región del contrato si existe.
            if (!string.IsNullOrWhiteSpace(ficha.CodigoPlanInterno) && ficha.VersionPlan is int vp)
            {
                await using var cmd = new SqlCommand(
                    @"SELECT TOP 1 Region, NombrePlan, NombreComercial, AnexoPlan,
                             DiasCarenciaAmbulatorio, DiasCarenciaHospitalario
                      FROM Salud.dbo.Pr02Planes
                      WHERE CodigoProducto=@prod AND CodigoPlan=@cp AND VersionPlan=@vp
                      ORDER BY CASE WHEN Region=@reg THEN 0 ELSE 1 END", cn);
                cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@cp",   ficha.CodigoPlanInterno);
                cmd.Parameters.AddWithValue("@vp",   vp);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    ficha.PlanRegionCatalogo = r["Region"]?.ToString()?.Trim();
                    ficha.NombrePlan      = r["NombrePlan"]?.ToString()?.Trim();
                    ficha.NombreComercial = r["NombreComercial"]?.ToString()?.Trim();
                    ficha.AnexoUrlOficial = r["AnexoPlan"]?.ToString()?.Trim();
                    diasCarenciaAmb  = r["DiasCarenciaAmbulatorio"]  == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaAmbulatorio"]);
                    diasCarenciaHosp = r["DiasCarenciaHospitalario"] == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaHospitalario"]);
                    // NULL en el plan = SIN DATO (no "0 días"): la pantalla dice "no determinada".
                    ficha.DiasCarenciaAmbulatorio  = r["DiasCarenciaAmbulatorio"]  == DBNull.Value ? null : diasCarenciaAmb;
                    ficha.DiasCarenciaHospitalario = r["DiasCarenciaHospitalario"] == DBNull.Value ? null : diasCarenciaHosp;
                }
            }

            // ── PASO 5: deducible(s) del plan ──
            // PK real de Pr03Deducibles: (Region, CodigoProducto, CodigoPlan, VersionPlan,
            // CodigoDeducible, TipoCobertura). Medido: 186.391 plan-versiones con un solo
            // deducible y 21.355 con dos o tres (p. ej. Ambulatorio 30 / Hospitalario 60).
            // Se leen TODOS los de la versión del contrato; un monto único solo se afirma
            // cuando hay uno solo o cuando uno aplica a 'Ambos'.
            if (!string.IsNullOrWhiteSpace(ficha.CodigoPlanInterno) && ficha.VersionPlan is int vpd)
            {
                // Misma regla que el plan: región del contrato si existe, si no la del catálogo;
                // se toman SOLO las filas de la región que quedó primera (no se mezclan regiones).
                await using var cmd = new SqlCommand(
                    @"SELECT Region, CodigoDeducible, TipoCobertura, MontoDeducible, NombreDeducible
                      FROM Salud.dbo.Pr03Deducibles
                      WHERE CodigoProducto=@prod AND CodigoPlan=@cp AND VersionPlan=@vp
                      ORDER BY CASE WHEN Region=@reg THEN 0 ELSE 1 END, Region, TipoCobertura, CodigoDeducible", cn);
                cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@cp",   ficha.CodigoPlanInterno);
                cmd.Parameters.AddWithValue("@vp",   vpd);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                string? regionDed = null;
                while (await r.ReadAsync(ct))
                {
                    var regFila = r["Region"]?.ToString()?.Trim();
                    regionDed ??= regFila;
                    if (!string.Equals(regFila, regionDed, StringComparison.OrdinalIgnoreCase)) break;
                    ficha.Deducibles.Add(new DeducibleFicha
                    {
                        Codigo = r["CodigoDeducible"]?.ToString()?.Trim(),
                        Tipo   = r["TipoCobertura"]?.ToString()?.Trim(),
                        Monto  = r["MontoDeducible"] == DBNull.Value ? null : Convert.ToDecimal(r["MontoDeducible"]),
                        Nombre = r["NombreDeducible"]?.ToString()?.Trim()
                    });
                }
                var unico = ficha.Deducibles.Count == 1 ? ficha.Deducibles[0]
                          : ficha.Deducibles.FirstOrDefault(d => string.Equals(d.Tipo, "Ambos", StringComparison.OrdinalIgnoreCase));
                ficha.DeducibleMonto = unico?.Monto;
                ficha.DeducibleNombre = unico != null
                    ? (string.Equals(unico.Tipo, "Ambos", StringComparison.OrdinalIgnoreCase) ? unico.Nombre : $"{unico.Nombre} ({unico.Tipo})")
                    : string.Join(" / ", ficha.Deducibles.Select(d => $"{d.Tipo} USD {d.Monto:0.00}"));
            }

            // ── PASO 6: BENEFICIARIOS del contrato — quiénes tienen cobertura y hasta cuándo ──
            // PK real de Cl05Beneficiarios: (Region, CodigoProducto, ContratoNumero, PersonaNumero).
            // Relación por catálogo Cl12RelacionDependientes (códigos hasta 39), no por mapa a mano.
            // Vigencia real = FechaInclusion ≤ hoy ≤ FechaExclusion (estado 2 = excluido).
            await using (var cmd = new SqlCommand(
                @"SELECT b.PersonaNumero, b.CodigoRelacion, r.NombreRelacion, b.Titular, b.EstadoBeneficiario,
                         b.FechaInclusion, b.FechaExclusion, p.PersonaCedula, p.PersonaNombres, p.PersonaApellidos
                  FROM Salud.dbo.Cl05Beneficiarios b
                  LEFT JOIN Salud.dbo.Cl12RelacionDependientes r ON r.CodigoRelacion = b.CodigoRelacion
                  LEFT JOIN Salud.dbo.Cl03Personas p ON p.PersonaNumero = b.PersonaNumero
                  WHERE b.Region=@reg AND b.CodigoProducto=@prod AND b.ContratoNumero=@c
                  ORDER BY b.Titular DESC, b.FechaInclusion, b.PersonaNumero", cn))
            {
                cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@c", contrato);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    DateTime? inc = r["FechaInclusion"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaInclusion"]).Date;
                    DateTime? exc = r["FechaExclusion"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaExclusion"]).Date;
                    ficha.Beneficiarios.Add(new BeneficiarioFicha
                    {
                        PersonaNumero  = Convert.ToInt32(r["PersonaNumero"]),
                        Cedula         = r["PersonaCedula"]?.ToString()?.Trim(),
                        Nombre         = string.Join(" ", new[] { r["PersonaNombres"]?.ToString(), r["PersonaApellidos"]?.ToString() }
                                             .Where(s => !string.IsNullOrWhiteSpace(s))).Trim(),
                        CodigoRelacion = r["CodigoRelacion"]?.ToString()?.Trim(),
                        Relacion       = Capitalizar(r["NombreRelacion"]?.ToString()),
                        EsTitular      = r["Titular"] != DBNull.Value && Convert.ToBoolean(r["Titular"]),
                        Estado         = r["EstadoBeneficiario"]?.ToString()?.Trim(),
                        FechaInclusion = inc?.ToString("yyyy-MM-dd"),
                        FechaExclusion = exc?.ToString("yyyy-MM-dd"),
                        VigenteHoy     = inc != null && inc <= DateTime.Today && (exc == null || exc >= DateTime.Today)
                    });
                }
            }

            // Sin paciente del sobre ni elección del auditor: con UN solo beneficiario no hay
            // ambigüedad; con varios queda POR IDENTIFICAR y el auditor elige. Nunca el titular.
            if (ficha.PacienteNumero == null && ficha.Beneficiarios.Count == 1)
            {
                ficha.PacienteNumero = ficha.Beneficiarios[0].PersonaNumero;
                ficha.PacienteOrigen = "unico";
            }

            // ── PASO 7: el PACIENTE tiene que ser beneficiario; su inclusión decide la carencia ──
            if (ficha.PacienteNumero is int pac)
            {
                var ben = ficha.Beneficiarios.FirstOrDefault(b => b.PersonaNumero == pac);
                ficha.PacienteEsBeneficiario = ben != null;
                if (ben != null)
                {
                    ficha.PacienteNombre   = string.IsNullOrWhiteSpace(ben.Nombre) ? ficha.PacienteNombre : ben.Nombre;
                    ficha.PacienteCedula   = ben.Cedula;
                    ficha.PacienteRelacion = ben.EsTitular ? "Titular" : (ben.Relacion ?? "Dependiente");
                    ficha.PacienteDesde    = ben.FechaInclusion;
                    ficha.PacienteHasta    = ben.FechaExclusion;
                    ficha.PacienteVigente  = ben.VigenteHoy;
                    if (ben.FechaInclusion != null)
                    {
                        var inc  = DateTime.ParseExact(ben.FechaInclusion, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                        var dias = (int)(DateTime.Today - inc.Date).TotalDays;
                        ficha.PacienteDiasEnPlan   = dias;
                        ficha.CarenciaAmbCumplida  = dias >= diasCarenciaAmb;
                        ficha.CarenciaHospCumplida = dias >= diasCarenciaHosp;
                        // La FECHA en que se cumple cada carencia: el auditor la compara con la de la
                        // atención (una carencia cumplida HOY pudo no estarlo el día que se atendió).
                        ficha.CarenciaAmbHasta  = inc.AddDays(diasCarenciaAmb).ToString("yyyy-MM-dd");
                        ficha.CarenciaHospHasta = inc.AddDays(diasCarenciaHosp).ToString("yyyy-MM-dd");
                    }

                    // Carencias PROPIAS del contrato (Salud.dbo.Cl23CarenciasContrato, PK Region+Producto+
                    // ContratoNumero+CodigoCarencia): por persona y por cobertura, reemplazan a las del plan
                    // en las dos direcciones (alargan: hosp 90 / preexistencias 365; o eliminan: 1 día).
                    // Medido 30-sep-2026: 24.870 de 111.351 contratos IND activos (22 %) las tienen.
                    await using (var cmd = new SqlCommand(
                        @"SELECT CodigoCobertura, DiasCarenciaAmb, DiasCarenciaHos, DiasCarenciaPree, FechaInicio
                          FROM Salud.dbo.Cl23CarenciasContrato WITH (NOLOCK)
                          WHERE Region=@reg AND CodigoProducto=@prod AND ContratoNumero=@c
                            AND Estadocar = 1 AND (PersonaNumero = @p OR ISNULL(PersonaNumero, 0) = 0)", cn))
                    {
                        cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@c", contrato);
                        cmd.Parameters.AddWithValue("@p", pac);
                        await using var r = await cmd.ExecuteReaderAsync(ct);
                        while (await r.ReadAsync(ct))
                            ficha.CarenciasContrato.Add(new CarenciaContrato
                            {
                                Cobertura = r["CodigoCobertura"]?.ToString()?.Trim(),
                                DiasAmb   = r["DiasCarenciaAmb"]  == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaAmb"]),
                                DiasHos   = r["DiasCarenciaHos"]  == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaHos"]),
                                DiasPree  = r["DiasCarenciaPree"] == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaPree"]),
                                Desde     = r["FechaInicio"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaInicio"]).ToString("yyyy-MM-dd")
                            });
                    }
                }
                else
                {
                    // Lo nombra el sobre o el auditor, pero NO es beneficiario de este contrato: alerta, no ficha.
                    if (string.IsNullOrWhiteSpace(ficha.PacienteNombre))
                        (ficha.PacienteNombre, ficha.PacienteCedula) = await LeerPersonaAsync(cn, pac, ct);
                    else
                        (_, ficha.PacienteCedula) = await LeerPersonaAsync(cn, pac, ct);
                    _log.LogWarning("[REQ-046k] Paciente {Persona} no es beneficiario del contrato {Contrato} ({Prod}/{Reg}).",
                        pac, contrato, ficha.Producto, ficha.Region);
                }

                // PK real de Cl07: (Region, CodigoProducto, ContratoNumero, PersonaNumero, CodigoDiagnostico, FechaInicio).
                // Vigentes = NO anuladas (EstadoDiagnostico 2), igual que Armonix (Cl07DiagnosticosNoCubiertosDB.cs:35 y la
                // liquidación, LiquidacionesService.cs:1809). La FechaFinDiagnostico NO es un vencimiento: Armonix la llena
                // con la fecha del día al guardar o editar la preexistencia (ExclusionSaludService.cs:759). Filtrar por ella
                // escondía el 66 % de las preexistencias (medido 15-oct-2026: 500.107 de 758.107; NA-2992838 sin su diabetes).
                // CodigoTipoEnf dice si se declaró, si fue un hallazgo, una discapacidad…; el nombre sale de Lr13.
                var filasCl07 = new List<ReglasPreexistencias.FilaCl07>();
                await using (var cmd = new SqlCommand(
                    @"SELECT c.CodigoDiagnostico, d.NombreEspanol, c.CodigoTipoEnf, c.FechaInicio, c.DiasCarenciaDiagnostico, c.EsCongenito,
                             c.Observaciones, c.PorcentajeDiscapacidad
                      FROM Salud.dbo.Cl07DiagnosticosNoCubiertos c
                      LEFT JOIN Salud.dbo.Lr13Diagnosticos d ON d.CodigoDiagnostico = c.CodigoDiagnostico
                      WHERE c.Region=@reg AND c.CodigoProducto=@prod AND c.ContratoNumero=@c AND c.PersonaNumero=@p
                        AND ISNULL(c.EstadoDiagnostico, 1) <> 2
                      ORDER BY c.FechaInicio, c.CodigoDiagnostico", cn))
                {
                    cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@c", contrato);
                    cmd.Parameters.AddWithValue("@p", pac);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        var codigo = r["CodigoDiagnostico"]?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(codigo)) continue;
                        filasCl07.Add(new ReglasPreexistencias.FilaCl07(codigo,
                            r["NombreEspanol"]?.ToString()?.Trim(),
                            r["CodigoTipoEnf"] == DBNull.Value ? 0 : Convert.ToInt32(r["CodigoTipoEnf"]),
                            r["FechaInicio"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaInicio"]).Date,
                            r["DiasCarenciaDiagnostico"] == DBNull.Value ? null : Convert.ToInt32(r["DiasCarenciaDiagnostico"]),
                            r["EsCongenito"] != DBNull.Value && Convert.ToBoolean(r["EsCongenito"]),
                            // La nota de la visación y el porcentaje de una discapacidad (4-dic-2026, para Atención al cliente).
                            r["Observaciones"]?.ToString()?.Trim() is { Length: > 0 } obs ? obs : null,
                            r["PorcentajeDiscapacidad"] == DBNull.Value ? null : Convert.ToInt64(r["PorcentajeDiscapacidad"]) is var pd && pd > 0 ? pd : null));
                    }
                }
                ficha.PacientePreexistencias = filasCl07.Select(x => x.Codigo).Distinct().ToList();

                // La carencia y el tope de las preexistencias salen de las coberturas del plan (Pr04: PRX01,
                // PRX02 y DIS01), como en Armonix (BuscarCobertura: plan, versión y tipo Ambos/ambulatorio).
                // Se prefiere la fila de la región del contrato, como con el plan.
                var coberturas = new Dictionary<string, ReglasPreexistencias.CoberturaPlan>(StringComparer.OrdinalIgnoreCase);
                if (filasCl07.Count > 0 && !string.IsNullOrWhiteSpace(ficha.CodigoPlanInterno) && ficha.VersionPlan is int vpc)
                {
                    await using var cmd = new SqlCommand(
                        @"SELECT CodigoCobertura, DiasCarenciaAmb, DiasCarenciaHosp, MontoCobertura
                          FROM Salud.dbo.Pr04Coberturas
                          WHERE CodigoProducto=@prod AND CodigoPlan=@cp AND VersionPlan=@vp
                            AND CodigoCobertura IN ('PRX01','PRX02','DIS01')
                          ORDER BY CASE WHEN Region=@reg THEN 0 ELSE 1 END", cn);
                    cmd.Parameters.AddWithValue("@reg",  (object?)ficha.Region   ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@prod", (object?)ficha.Producto ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@cp",   ficha.CodigoPlanInterno);
                    cmd.Parameters.AddWithValue("@vp",   vpc);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        var cod = r["CodigoCobertura"]?.ToString()?.Trim() ?? "";
                        if (coberturas.ContainsKey(cod)) continue;   // ya está la de la región preferida
                        coberturas[cod] = new ReglasPreexistencias.CoberturaPlan(cod,
                            r["DiasCarenciaAmb"]  == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaAmb"]),
                            r["DiasCarenciaHosp"] == DBNull.Value ? 0 : Convert.ToInt32(r["DiasCarenciaHosp"]),
                            r["MontoCobertura"]   == DBNull.Value ? null : Convert.ToDecimal(r["MontoCobertura"]));
                    }
                }
                DateTime? inclusionPac = DateTime.TryParseExact(ficha.PacienteDesde, "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var incP) ? incP : null;
                ficha.Preexistencias = filasCl07
                    .Select(x => ReglasPreexistencias.Armar(x, coberturas, ficha.CarenciasContrato, inclusionPac)).ToList();
                if (ficha.Preexistencias.Count > 0) await PonerLadosAsync(ficha, contrato, pac, ct);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[REQ-046k] Falló la resolución de la ficha para el contrato {Contrato}.", contrato);
            return ficha.CodigoPlanInterno != null ? ficha : null;
        }

        await EnlazarAnexoAsync(ficha, ct);
        return ficha;
    }

    /// <summary>
    /// El lado de cada preexistencia (derecha, izquierda, bilateral). Armonix no lo guarda en Cl07 sino en
    /// salud.dbo.Cl07DiagnosticosNoCubiertosAdicional, en salud34 (en SQLCORPROD la tabla está vacía y sin la columna). Se lee
    /// con la cadena de la app hacia salud34 (la del crédito de farmacia, base Saludsa) y el nombre de tres partes: el usuario
    /// de la app la lee (probado el 23-oct-2026). Si no responde, la ficha queda sin lado; nada más falla.
    /// </summary>
    private async Task PonerLadosAsync(FichaAfiliado ficha, int contrato, int persona, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludsaCreditoFarmacia");
        if (string.IsNullOrWhiteSpace(cs) || ficha.Preexistencias == null) return;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                @"SELECT LTRIM(RTRIM(CodigoDiagnostico)), LTRIM(RTRIM(Lateralidad))
                  FROM salud.dbo.Cl07DiagnosticosNoCubiertosAdicional WITH (NOLOCK)
                  WHERE Region = @reg AND CodigoProducto = @prod AND ContratoNumero = @c AND PersonaNumero = @p
                    AND LTRIM(RTRIM(ISNULL(Lateralidad, ''))) NOT IN ('', '-')", cn) { CommandTimeout = 15 };
            // VARCHAR, como las columnas: un NVARCHAR anula el índice (ver AddWithValue en los otros comandos).
            cmd.Parameters.Add(new SqlParameter("@reg", System.Data.SqlDbType.VarChar, 16) { Value = (object?)ficha.Region ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@prod", System.Data.SqlDbType.VarChar, 4) { Value = (object?)ficha.Producto ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@c", System.Data.SqlDbType.Int) { Value = contrato });
            cmd.Parameters.Add(new SqlParameter("@p", System.Data.SqlDbType.Int) { Value = persona });
            var lados = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    if (!r.IsDBNull(0) && ReglasPreexistencias.NormalizarLado(r.IsDBNull(1) ? null : r.GetString(1)) is string lado)
                        lados[r.GetString(0)] = lado;
            foreach (var p in ficha.Preexistencias)
                p.Lado = lados.TryGetValue(p.Codigo, out var l) ? l : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer la lateralidad de las preexistencias del contrato {Contrato}, persona {Persona}.", contrato, persona);
        }
    }

    private static async Task<(string? nombre, string? cedula)> LeerPersonaAsync(SqlConnection cn, int personaNumero, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 PersonaCedula, PersonaNombres, PersonaApellidos FROM Salud.dbo.Cl03Personas WHERE PersonaNumero=@p", cn);
        cmd.Parameters.AddWithValue("@p", personaNumero);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, null);
        var nombre = string.Join(" ", new[] { r["PersonaNombres"]?.ToString(), r["PersonaApellidos"]?.ToString() }
            .Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        return (nombre, r["PersonaCedula"]?.ToString()?.Trim());
    }

    /// <summary>"CÓNYUGE" → "Cónyuge" (el catálogo Cl12 viene en mayúsculas).</summary>
    private static string? Capitalizar(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        return char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
    }

    /// <summary>
    /// Enlaza con el anexo cargado en Nexus por el nombre comercial del plan. Llave
    /// fiable: el nombre del PDF oficial (AnexoPlan …/Elite_5D.pdf) y, en su defecto,
    /// el nombre del plan sin "Plan " ni el sufijo de región.
    /// </summary>
    private async Task EnlazarAnexoAsync(FichaAfiliado ficha, CancellationToken ct)
    {
        var candidatos = new List<string>();
        if (!string.IsNullOrWhiteSpace(ficha.AnexoUrlOficial))
        {
            var file = ficha.AnexoUrlOficial.Split('/').LastOrDefault() ?? "";
            file = System.IO.Path.GetFileNameWithoutExtension(file).Replace('_', ' ').Trim();
            if (file.Length > 0) candidatos.Add(file);
        }
        foreach (var nombre in new[] { ficha.NombreComercial, ficha.NombrePlan })
        {
            if (string.IsNullOrWhiteSpace(nombre)) continue;
            var n = nombre.Trim();
            if (n.StartsWith("Plan ", StringComparison.OrdinalIgnoreCase)) n = n[5..].Trim();
            foreach (var reg in new[] { " Sierra", " Costa", " Nacional", " Austro" })
                if (n.EndsWith(reg, StringComparison.OrdinalIgnoreCase)) n = n[..^reg.Length].Trim();
            candidatos.Add(n);
        }

        // Primero, el anexo OFICIAL de esa misma versión, importado desde Armonix: su clave
        // es el código interno + la versión («STAR15-70 v32»), así que no hay que adivinar.
        if (!string.IsNullOrWhiteSpace(ficha.CodigoPlanInterno) && ficha.VersionPlan is int ver)
        {
            var clave = app_ocr_ai_models.Services.Anexos.ImportadorAnexosArmonix.ClaveDe(ficha.CodigoPlanInterno, ver);
            var exacto = await _db.Anexo.AsNoTracking()
                .Where(a => a.IsActive && a.CodigoPlan == clave)
                .OrderByDescending(a => a.Id)
                .Select(a => new { a.Id, a.CodigoPlan }).FirstOrDefaultAsync(ct);
            if (exacto != null) { ficha.AnexoId = exacto.Id; ficha.AnexoCodigoPlan = exacto.CodigoPlan; return; }
        }

        // Si no, por nombre, como siempre, y solo entre los cargados a mano: un importado es
        // de UNA versión, y casarlo por nombre le daría a un caso el anexo de otra versión.
        var marca = app_ocr_ai_models.Services.Anexos.ImportadorAnexosArmonix.Marca + "|";
        var activos = await _db.Anexo.AsNoTracking()
            .Where(a => a.IsActive && (a.CreatedBy == null || !a.CreatedBy.StartsWith(marca)))
            .Select(a => new { a.Id, a.CodigoPlan, a.NombrePlan }).ToListAsync(ct);

        // Sin tildes: la base dice "PRACTICO 3D" y la biblioteca "Práctico 3D". Con el
        // acento dentro no casaban y el plan quedaba resuelto pero sin anexo vinculado.
        static string Norm(string? s)
        {
            var sinTilde = (s ?? "").Normalize(System.Text.NormalizationForm.FormD)
                .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark);
            return new string(new string(sinTilde.ToArray()).ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Replace("  ", " ").Trim();
        }

        foreach (var cand in candidatos.Select(Norm).Where(s => s.Length >= 3))
        {
            var m = activos.FirstOrDefault(a => Norm(a.CodigoPlan) == cand)
                 ?? activos.FirstOrDefault(a => Norm(a.NombrePlan) == cand)
                 ?? activos.FirstOrDefault(a => Norm(a.CodigoPlan).Contains(cand) || cand.Contains(Norm(a.CodigoPlan)));
            if (m != null) { ficha.AnexoId = m.Id; ficha.AnexoCodigoPlan = m.CodigoPlan; return; }
        }
    }
}

// ── Modelo de la ficha (centrada en el PACIENTE del reembolso) ────────────────

public sealed class FichaAfiliado
{
    /// <summary>Esquema de la ficha guardada; una versión menor se re-resuelve al abrir el caso.</summary>
    public int FichaVersion { get; set; } = 6;   // v6: el lado de cada preexistencia (salud34) · v5: preexistencias sin el filtro de fecha fin (v4 escondía las de fecha fin pasada) · v4: con tipo y carencia, sin anuladas · v3: amb/hosp + Cl23

    // Contrato
    public string? NumeroContrato { get; set; }
    public string? CodigoContrato { get; set; }
    public string? EstadoContrato { get; set; }          // código Cl13 (1 = Activo, 2 = Anulado…)
    public string? EstadoContratoNombre { get; set; }
    public string? Producto { get; set; }
    public string? Region { get; set; }
    /// <summary>
    /// Nivel del contrato (Cl04Contratos.NivelReferencia): el que Armonix compara con el rango del prestador en los planes
    /// tradicionales (EncontrarNivel). Null en las fichas de antes del 8-oct-2026: quien lo necesite lo lee del contrato.
    /// </summary>
    public int?    NivelContrato { get; set; }
    public string? FechaInicio { get; set; }
    public string? FechaFin { get; set; }
    /// <summary>Estado 1 y fin no vencido. Un contrato anulado/vencido no cubre nada.</summary>
    public bool?   ContratoVigente { get; set; }

    /// <summary>TODOS los beneficiarios del contrato (llave completa), con su vigencia.</summary>
    public List<BeneficiarioFicha> Beneficiarios { get; set; } = new();

    // Plan
    public string? CodigoPlanInterno { get; set; }
    /// <summary>Región bajo la que está el plan en el catálogo (puede diferir de la del contrato:
    /// N5-D-C solo existe bajo Sierra aunque se contrate en Costa).</summary>
    public string? PlanRegionCatalogo { get; set; }
    public string? NombrePlan { get; set; }
    public string? NombreComercial { get; set; }
    public int?    VersionPlan { get; set; }
    public string? AnexoUrlOficial { get; set; }

    // Titular del contrato (contexto)
    public string? TitularNombre { get; set; }
    public string? TitularCedula { get; set; }
    public int?    PersonaNumero { get; set; }

    // PACIENTE del reembolso (lo que importa). null = POR IDENTIFICAR (el auditor elige
    // entre los beneficiarios); nunca se asume el titular.
    public int?    PacienteNumero { get; set; }
    public string? PacienteNombre { get; set; }
    public string? PacienteCedula { get; set; }
    public string? PacienteRelacion { get; set; }
    /// <summary>"sobre" | "auditor" | "unico" (único beneficiario del contrato).</summary>
    public string? PacienteOrigen { get; set; }
    /// <summary>false = lo nombra el sobre/auditor pero NO está en Cl05 para este contrato.</summary>
    public bool?   PacienteEsBeneficiario { get; set; }
    public string? PacienteDesde { get; set; }          // fecha de inclusión al plan
    public string? PacienteHasta { get; set; }          // fecha de exclusión (si la hay)
    public bool?   PacienteVigente { get; set; }        // inclusión ≤ hoy ≤ exclusión
    public int?    PacienteDiasEnPlan { get; set; }
    public bool?   CarenciaAmbCumplida { get; set; }
    public bool?   CarenciaHospCumplida { get; set; }
    /// <summary>Días de carencia del PLAN (Pr02Planes, versión del contrato).</summary>
    public int?    DiasCarenciaAmbulatorio { get; set; }
    public int?    DiasCarenciaHospitalario { get; set; }
    /// <summary>Fecha en que se cumple cada carencia (inclusión + días), yyyy-MM-dd.</summary>
    public string? CarenciaAmbHasta { get; set; }
    public string? CarenciaHospHasta { get; set; }
    /// <summary>Carencias propias del contrato para este paciente (Cl23CarenciasContrato, activas).</summary>
    public List<CarenciaContrato> CarenciasContrato { get; set; } = new();
    /// <summary>Códigos CIE-10 de las preexistencias vigentes (se conserva para lo que solo necesita los códigos).</summary>
    public List<string> PacientePreexistencias { get; set; } = new();
    /// <summary>Cada preexistencia vigente con su tipo (declarada, hallazgo…) y desde cuándo se cubre.
    /// null = ficha de antes de la v4 (solo códigos).</summary>
    public List<PreexistenciaFicha>? Preexistencias { get; set; }

    // Deducible(s) de la versión del plan que contrató el afiliado. Un plan-versión puede
    // tener varios (Ambulatorio / Hospitalario / Ambos); el monto único solo se afirma
    // cuando hay uno o cuando uno aplica a 'Ambos'.
    public decimal? DeducibleMonto { get; set; }
    public string?  DeducibleNombre { get; set; }
    public List<DeducibleFicha> Deducibles { get; set; } = new();

    // Enlace con la biblioteca de anexos
    public int?    AnexoId { get; set; }
    public string? AnexoCodigoPlan { get; set; }
    /// <summary>true si el auditor eligió el plan a mano (no la resolución automática).</summary>
    public bool?   AnexoManual { get; set; }

    [JsonIgnore] public bool PlanResuelto => !string.IsNullOrWhiteSpace(CodigoPlanInterno);
    [JsonIgnore] public bool PacienteEsTitular => PacienteNumero != null &&
        (PacienteNumero == PersonaNumero || Beneficiarios.Any(b => b.PersonaNumero == PacienteNumero && b.EsTitular));
    [JsonIgnore] public bool PacientePorIdentificar => PacienteNumero == null;
}

/// <summary>Un beneficiario del contrato (fila de Cl05Beneficiarios + persona + relación).</summary>
public sealed class BeneficiarioFicha
{
    public int     PersonaNumero { get; set; }
    public string? Cedula { get; set; }
    public string? Nombre { get; set; }
    public string? CodigoRelacion { get; set; }
    public string? Relacion { get; set; }        // nombre del catálogo Cl12 (Titular, Cónyuge, Hijo…)
    public bool    EsTitular { get; set; }
    public string? Estado { get; set; }          // EstadoBeneficiario (1 = activo, 2 = excluido)
    public string? FechaInclusion { get; set; }
    public string? FechaExclusion { get; set; }
    public bool    VigenteHoy { get; set; }
}

/// <summary>Carencia propia del contrato (Cl23CarenciasContrato): por cobertura, reemplaza a la del plan.</summary>
public sealed class CarenciaContrato
{
    public string? Cobertura { get; set; }
    public int     DiasAmb { get; set; }
    public int     DiasHos { get; set; }
    public int     DiasPree { get; set; }
    public string? Desde { get; set; }
}

/// <summary>Un deducible de Pr03Deducibles (llave: CodigoDeducible + TipoCobertura dentro del plan-versión).</summary>
public sealed class DeducibleFicha
{
    public string?  Codigo { get; set; }
    public string?  Tipo   { get; set; }   // Ambulatorio | Hospitalario | Ambos
    public decimal? Monto  { get; set; }
    public string?  Nombre { get; set; }
}
