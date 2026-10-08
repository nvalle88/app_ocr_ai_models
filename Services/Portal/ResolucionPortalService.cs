using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using app_ocr_ai_models.Areas.Studio.Controllers;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Ai;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Portal;

// =============================================================================
// El paso propio del portal: «Revisamos su plan y calculamos».
//
// Sustituye a los dos pasos que el portal le pedía prestados al auditor —la
// revisión médica (AGENTE_AUDITOR_MEDICINA) y la resolución (AGENTE_CLAUDE)—.
// Ninguno de los dos se toca: siguen sirviendo a Auditoría y al análisis de
// sobres exactamente igual.
//
// Aquí el modelo NO tiene herramientas. Todo lo que hay que consultar ya lo
// consultó el código (PreparadorPortal) y llega en el mensaje. Una sola llamada.
//
// Escribe la MISMA nota que la resolución del auditor (ResolucionReembolso, con
// el mismo formato), así el analista la abre desde su bandeja como cualquier otra.
// Lleva además los faltantes y las alertas para el afiliado, que antes salían de
// la revisión médica.
//
// El prompt vive en código. Si algún día se quiere afinar sin desplegar, basta con
// dar de alta el agente AGENTE_RESOLUCION_PORTAL: si existe y está activo, manda su
// prompt; si no, se usa este y la configuración de modelo de AGENTE_PORTAL_CLIENTE.
// =============================================================================

public sealed class ResolucionPortalService
{
    public const string NotaResolucion = "ResolucionReembolso";
    private const string AgentePropio = "AGENTE_RESOLUCION_PORTAL";
    private const string AgenteDelPortal = "AGENTE_PORTAL_CLIENTE";

    private readonly OCRDbContext _db;
    private readonly PreparadorPortal _preparador;
    private readonly ProgresoPortal _progreso;
    private readonly AiCompletionServiceFactory _factory;
    private readonly ILogger<ResolucionPortalService> _log;

    public ResolucionPortalService(OCRDbContext db, PreparadorPortal preparador, ProgresoPortal progreso,
                                   AiCompletionServiceFactory factory, ILogger<ResolucionPortalService> log)
    {
        _db = db; _preparador = preparador; _progreso = progreso; _factory = factory; _log = log;
    }

    public sealed record Resultado(bool Ok, string Mensaje);

    public async Task<Resultado> ResolverAsync(Guid caso, string? usuario, CancellationToken ct)
    {
        var sol = await _db.SolicitudCliente.AsNoTracking().FirstOrDefaultAsync(s => s.CaseCode == caso, ct);
        if (sol == null) return new(false, "No encontramos su solicitud.");

        var datos = await _preparador.ObtenerAsync(caso, ct);
        if (datos == null) return new(false, "No encontramos su solicitud.");
        if (datos.Facturas.Count == 0)
            return new(false, "Nos falta la factura para poder calcular su reembolso.");

        // Una factura que ya consta en otro reclamo no se recalcula: no hay reembolso
        // que estimar y la pantalla ya se lo dice.
        if (datos.Repetida is { Bloquea: true })
            return new(true, "Esta factura ya está registrada en otro reembolso.");

        var agente = await _db.Agent.AsNoTracking()
            .Include(a => a.AgentConfig)
            .Include(a => a.OPAIModelPrompt).ThenInclude(p => p.PromptCodeNavigation)
            .FirstOrDefaultAsync(a => a.Code == AgentePropio && a.IsActive, ct)
            ?? await _db.Agent.AsNoTracking()
                .Include(a => a.AgentConfig)
                .FirstOrDefaultAsync(a => a.Code == AgenteDelPortal && a.IsActive, ct);
        if (agente?.AgentConfig == null) return new(false, "El cálculo no está disponible en este momento.");

        var propio = agente.Code == AgentePropio;
        var expediente = await _db.Note.AsNoTracking()
            .Where(n => n.CaseCode == caso && n.Title == "ExpedienteDocumental")
            .OrderByDescending(n => n.CreatedAt).Select(n => n.Detail).FirstOrDefaultAsync(ct);

        var mensaje = Mensaje(sol, datos, expediente);
        var pedido = new AiCompletionRequest
        {
            Model = agente.ModelId,
            SystemPrompt = propio ? OcrPromptHelper.ResolveSystemPrompt(agente) : Prompt,
            UserMessage  = mensaje,
            MaxTokens    = Math.Max(agente.MaxTokens ?? 0, 8000),
            Temperature  = agente.Temperature,
            ThinkingMode = agente.ThinkingMode
        };

        var exec = new StepExecution
        {
            CaseCode       = caso,
            StepOrder      = 4,
            DataFileId     = datos.Facturas.FirstOrDefault()?.DocId,
            ModelCode      = agente.Code,
            RequestContent = mensaje,
            Status         = "Running",
            StartDate      = DateTime.UtcNow,
            EndpointUrl    = agente.AgentConfig.EndpointUrl
        };
        _db.StepExecution.Add(exec);
        await _db.SaveChangesAsync(ct);

        var reloj = Stopwatch.StartNew();
        AiCompletionResult res;
        try
        {
            res = await _factory.Create(agente.AgentConfig).CompleteAsync(pedido, ct);
        }
        catch (Exception ex)
        {
            exec.Status = "Failed"; exec.EndDate = DateTime.UtcNow;
            exec.ResponseContent = ex.Message.Length > 3900 ? ex.Message[..3900] : ex.Message;
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogWarning(ex, "[Portal] Falló el cálculo del caso {Caso}", caso);
            _progreso.Marcar(caso, "m" + datos.Huella[..6] + ":" + exec.ExecutionId, "Aplicando su plan",
                             "No pudimos terminar ahora", "fallo", Math.Round(reloj.Elapsed.TotalSeconds, 1));
            return new(false, "No pudimos terminar de calcular su reembolso. Sus documentos están guardados; vuelva a intentarlo.");
        }

        exec.ResponseContent = res.Text;
        exec.EndDate = DateTime.UtcNow;

        var json = Pulir(ExtraerJson(res.Text), datos);
        exec.Status = json == null ? "Failed" : "Completed";
        await _db.SaveChangesAsync(CancellationToken.None);
        await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, res);

        if (json == null)
        {
            _progreso.Marcar(caso, "m" + datos.Huella[..6] + ":" + exec.ExecutionId, "Aplicando su plan",
                             "No salió un resultado legible", "fallo", Math.Round(reloj.Elapsed.TotalSeconds, 1));
            return new(false, "No pudimos terminar de calcular su reembolso. Vuelva a intentarlo en unos minutos.");
        }

        var previas = await _db.Note.Where(n => n.CaseCode == caso && n.Title == NotaResolucion).ToListAsync(CancellationToken.None);
        if (previas.Count > 0) _db.Note.RemoveRange(previas);
        _db.Note.Add(new Note
        {
            CaseCode  = caso,
            Title     = NotaResolucion,
            Detail    = json,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = $"portal-resolucion|{usuario}"
        });
        await _db.SaveChangesAsync(CancellationToken.None);

        _progreso.Marcar(caso, "m" + datos.Huella[..6] + ":" + exec.ExecutionId, "Aplicando su plan regla por regla",
                         "Listo", "ok", Math.Round(reloj.Elapsed.TotalSeconds, 1));
        return new(true, "Listo.");
    }

    // ─────────────────────────────────────────────────────────────────────
    // Después del modelo: lo que no se deja a su criterio
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Ajusta la respuesta a lo que el código sabe. El modelo interpreta; las cifras,
    /// la cobertura del plan y lo que no se pudo comprobar los pone el código.
    /// </summary>
    public static string? Pulir(string? json, DatosDelCasoPortal datos)
    {
        if (json == null) return null;
        JsonObject raiz;
        try { raiz = JsonNode.Parse(json) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { return null; }

        var items = raiz["items"] as JsonArray ?? new JsonArray();
        raiz["items"] = items;

        decimal presentado = 0m, noCubierto = 0m;
        foreach (var nodo in items.OfType<JsonObject>())
        {
            var gasto = GastoDe(nodo, datos);
            if (gasto != null)
            {
                nodo["gasto"] = gasto.Numero;
                nodo["descripcion"] = gasto.Descripcion;   // la misma que la de la factura: así empareja
                if (gasto.Valor is decimal v) nodo["valorPresentado"] = v;
                if (gasto.Plan != null)
                {
                    nodo["porcentajeDelPlan"] = gasto.Plan.PorcentajeDelPlan;
                    nodo["explicacionDelPlan"] = gasto.Plan.ParaElCliente;
                    if (gasto.Plan.BeneficioEnElPlan)
                    {
                        nodo["aplicaDeducible"] = gasto.Plan.AplicaDeducible;
                        nodo["porcentajeDesde"] = gasto.Plan.PorcentajeDesde;
                        nodo["porcentajeHasta"] = gasto.Plan.PorcentajeHasta;
                        nodo["topePorPrestacion"] = gasto.Plan.TopePorPrestacion is > 0 and < 999999 ? gasto.Plan.TopePorPrestacion : null;
                    }
                }
            }

            // Las cifras de dinero no las escribe el modelo: no hay de dónde sacarlas.
            // Lo único cierto es lo que NO entra por una regla segura.
            nodo["valorCubierto"] = null;
            nodo["valorCopago"] = null;
            nodo["valorDeducible"] = null;
            var vp = Numero(nodo["valorPresentado"]) ?? 0m;
            var estado = (Texto(nodo["cubierto"]) ?? "").ToUpperInvariant();
            nodo["valorNoCubierto"] = estado == "NO_CUBIERTO" ? vp : null;
            presentado += vp;
            if (estado == "NO_CUBIERTO") noCubierto += vp;
        }

        raiz["totales"] = new JsonObject
        {
            ["presentado"] = presentado,
            ["cubierto"] = null, ["copago"] = null, ["deducible"] = null,
            ["noCubierto"] = noCubierto > 0 ? noCubierto : null,
            ["estimadoPagar"] = null,
            ["pendiente"] = presentado - noCubierto
        };

        // Con algo sin comprobar no se liquida en automático: no se puede afirmar lo
        // que no se miró.
        var estadoPropuesto = (Texto(raiz["estadoPropuesto"]) ?? "").ToUpperInvariant();
        var confianza = Numero(raiz["confianza"]) ?? 0m;
        var noSePudo = datos.NoSePudo.Distinct().ToList();
        var observaciones = raiz["observaciones"] as JsonArray ?? new JsonArray();
        raiz["observaciones"] = observaciones;
        if (estadoPropuesto is "LIQUIDA_AUTO" or "SEMI" && (noSePudo.Count > 0 || confianza < 0.5m))
        {
            raiz["estadoPropuesto"] = "CONTROL_HUMANO";
            observaciones.Add(noSePudo.Count > 0
                ? "Pasa a revisión porque no se pudo comprobar: " + string.Join("; ", noSePudo) + "."
                : "Pasa a revisión por confianza baja del cálculo automático.");
        }

        // Lo que lee el afiliado no lleva ids internos aunque el modelo los ponga
        // (prueba en producción del 2-oct-2026: «La orden de la pediatra docId 380…»).
        if (raiz["faltantes"] is JsonArray falt)
            for (var i = 0; i < falt.Count; i++)
                if (Texto(falt[i]) is string f) falt[i] = SinIds(f);
        if (raiz["alertas"] is JsonArray alertas)
            foreach (var a in alertas.OfType<JsonObject>())
                foreach (var campo in new[] { "titulo", "detalle", "accionSugerida" })
                    if (Texto(a[campo]) is string t) a[campo] = SinIds(t);

        raiz["disclaimer"] = "PROPUESTA / ESTIMACIÓN PRE-LIQUIDACIÓN GENERADA POR IA — NO OFICIAL. Sujeta a validación y liquidación formal en Saludsa.";
        raiz["origen"] = "Portal del afiliado";
        raiz["comprobaciones"] = Comprobaciones(datos);
        return raiz.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static GastoDelCaso? GastoDe(JsonObject item, DatosDelCasoPortal datos)
    {
        if (item["gasto"] is JsonValue g && g.TryGetValue<int>(out var n))
        {
            var porNumero = datos.Gastos.FirstOrDefault(x => x.Numero == n);
            if (porNumero != null) return porNumero;
        }
        var desc = PreparadorPortal.Plano(Texto(item["descripcion"]));
        return desc.Length == 0 ? null : datos.Gastos.FirstOrDefault(x => PreparadorPortal.Plano(x.Descripcion) == desc);
    }

    /// <summary>Quita «docId 380», «(docId 380)» y similares de un texto para el afiliado.</summary>
    public static string SinIds(string texto) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(texto, @"\s*\(?\bdoc\s*id\s*:?\s*\d+\)?", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            @"\s{2,}", " ").Trim();

    private static string? Texto(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static decimal? Numero(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<decimal>(out var d) ? d
        : n is JsonValue v2 && v2.TryGetValue<double>(out var f) ? (decimal)f : null;

    /// <summary>Lo que consultó el código, para que el analista vea de dónde sale cada cosa.</summary>
    private static JsonObject Comprobaciones(DatosDelCasoPortal d) => new()
    {
        ["preparadoEn"] = d.PreparadoEn.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        ["segundos"] = d.Segundos,
        ["facturas"] = new JsonArray(d.Facturas.Select(f => (JsonNode)new JsonObject
        {
            ["docId"] = f.DocId, ["numero"] = f.Numero, ["claveAcceso"] = f.Clave, ["ruc"] = f.Ruc,
            ["sri"] = f.Sri?.Estado.ToString(),
            ["convenio"] = f.Convenios == null ? "no consultado"
                         : f.Convenios.FirstOrDefault(c => c.Vigente) is { } cv ? $"{cv.NumeroConvenio} vigente"
                         : f.Convenios.Count > 0 ? $"{f.Convenios[0].NumeroConvenio} estado {f.Convenios[0].EstadoConvenio}" : "sin convenio"
        }).ToArray()),
        ["facturaYaPresentada"] = d.Repetida == null ? "no consultado"
                                : d.Repetida.Bloquea ? "sí" : d.Repetida.Posibles.Count > 0 ? "posible" : "no",
        ["sobresMismoValor"] = new JsonArray(d.SobresParecidos.Select(s => (JsonNode)JsonValue.Create(s.NumeroSobre)!).ToArray()),
        ["gastosConPorcentajeDelPlan"] = d.Gastos.Count(g => g.Plan?.PorcentajeDelPlan != null),
        ["gastos"] = d.Gastos.Count,
        ["clausulasDelContrato"] = d.Pasajes.Count,
        ["noSePudoComprobar"] = new JsonArray(d.NoSePudo.Distinct().Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
    };

    public static string? ExtraerJson(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var t = texto.Trim();
        var valla = t.IndexOf("```", StringComparison.Ordinal);
        if (valla >= 0)
        {
            var ini = t.IndexOf('\n', valla);
            var fin = t.IndexOf("```", valla + 3, StringComparison.Ordinal);
            if (ini > 0 && fin > ini) t = t[(ini + 1)..fin].Trim();
        }
        var a = t.IndexOf('{');
        var b = t.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        var candidato = t[a..(b + 1)];
        try { using var _ = JsonDocument.Parse(candidato); return candidato; }
        catch (JsonException) { return null; }
    }

    // ─────────────────────────────────────────────────────────────────────
    // El mensaje: todo lo que se sabe del caso, ya consultado
    // ─────────────────────────────────────────────────────────────────────

    private static readonly CultureInfo Ec = CultureInfo.GetCultureInfo("es-EC");
    private static string Din(decimal? v) => v.HasValue ? "$" + v.Value.ToString("N2", Ec) : "—";
    private static string SiNo(bool? b) => b == null ? "sin dato" : b.Value ? "sí" : "no";

    internal static string Mensaje(SolicitudCliente sol, DatosDelCasoPortal d, string? expedienteJson)
    {
        var sb = new StringBuilder();
        var contrato = LeerContrato(sol.ContratoJson);

        sb.AppendLine("## Caso");
        sb.AppendLine($"Hoy es {DateTime.UtcNow.AddHours(-5):yyyy-MM-dd}.");
        sb.AppendLine($"Contrato {sol.NumeroContrato} · producto {sol.CodigoProducto} · región {sol.CodigoRegion} · plan {sol.NombrePlan} (código {sol.CodigoPlan}, versión {ContratoLeido.Version(sol.ContratoJson)?.ToString() ?? "sin dato"})");
        sb.AppendLine($"Titular: {sol.NombreTitular}. El reembolso es para: {sol.NombreBeneficiario ?? "el titular"} ({sol.RelacionBeneficiario ?? "sin dato"}, {sol.EdadBeneficiario?.ToString() ?? "?"} años, persona {sol.NumeroPersona}).");
        sb.AppendLine(sol.ValorPresentado is decimal vp ? $"El afiliado dice que pagó en total {Din(vp)}." : "El afiliado no indicó cuánto pagó.");
        if (contrato.Cobertura != null) sb.AppendLine($"Cobertura máxima anual del contrato: {Din(contrato.Cobertura)}.");
        if (contrato.Deducible != null)
            sb.AppendLine($"Deducible del contrato: {Din(contrato.Deducible)}; esta persona ya lleva cubierto {Din(sol.DeducibleCubierto ?? 0m)} (le quedan {Din(Math.Max(0m, contrato.Deducible.Value - (sol.DeducibleCubierto ?? 0m)))}).");
        if (contrato.Moroso == true) sb.AppendLine("ATENCIÓN: el contrato figura con cuotas pendientes.");
        if (!string.IsNullOrWhiteSpace(contrato.Impedimento)) sb.AppendLine($"ATENCIÓN: impedimento registrado — {contrato.Impedimento}");
        sb.AppendLine();

        sb.AppendLine("## Ficha del contrato (consultada en la base de Salud)");
        if (d.Ficha is { } f)
        {
            sb.AppendLine($"- Contrato: estado {f.EstadoContratoNombre ?? f.EstadoContrato} · vigente: {SiNo(f.ContratoVigente)} · del {f.FechaInicio} al {f.FechaFin}");
            sb.AppendLine($"- Plan: {f.NombreComercial ?? f.NombrePlan} ({f.CodigoPlanInterno}, versión {f.VersionPlan})");
            sb.AppendLine($"- Paciente: {f.PacienteNombre ?? "por identificar"} · {f.PacienteRelacion} · activo en el contrato: {SiNo(f.PacienteVigente)} · en el plan desde {f.PacienteDesde} ({f.PacienteDiasEnPlan?.ToString() ?? "?"} días)");
            sb.AppendLine($"- Carencia ambulatoria: {f.DiasCarenciaAmbulatorio?.ToString() ?? "?"} días, cumplida: {SiNo(f.CarenciaAmbCumplida)}{(f.CarenciaAmbHasta != null ? $" (hasta {f.CarenciaAmbHasta})" : "")}");
            sb.AppendLine($"- Carencia hospitalaria: {f.DiasCarenciaHospitalario?.ToString() ?? "?"} días, cumplida: {SiNo(f.CarenciaHospCumplida)}{(f.CarenciaHospHasta != null ? $" (hasta {f.CarenciaHospHasta})" : "")}");
            foreach (var c in f.CarenciasContrato)
                sb.AppendLine($"- Carencia propia del contrato para {c.Cobertura}: amb {c.DiasAmb} d, hosp {c.DiasHos} d, preexistencia {c.DiasPree} d, desde {c.Desde}");
            // No todas son «declaradas»: muchas son hallazgos, que no se cubren. Con la ficha v4 va el tipo de cada una.
            sb.AppendLine(app_ocr_ai_models.Services.Afiliado.ReglasPreexistencias.TextoParaModelo(f.Preexistencias)
                ?? (f.PacientePreexistencias.Count == 0
                    ? "- Preexistencias: ninguna registrada"
                    : "- Preexistencias (sin el tipo de cada una): " + string.Join("; ", f.PacientePreexistencias)));
            foreach (var x in f.Deducibles)
                sb.AppendLine($"- Deducible del plan: {x.Nombre} ({x.Tipo}) {Din(x.Monto)}");
        }
        else sb.AppendLine("NO SE PUDO LEER. Lo que dependa de ella (vigencia, carencias, preexistencias) queda REQUIERE_CH.");
        sb.AppendLine();

        sb.AppendLine("## Facturas");
        foreach (var x in d.Facturas)
        {
            var doc = d.Documentos.First(z => z.DocId == x.DocId);
            sb.AppendLine($"- docId {x.DocId} | factura {x.Numero} | emisor {x.Emisor} (RUC {x.Ruc}){(doc.EmisorTipo != null ? $" tipo {doc.EmisorTipo}" : "")} | emitida {x.Fecha:yyyy-MM-dd} | total {Din(x.Valor)} | clave de acceso {x.Clave ?? "no legible"}");
            sb.AppendLine("  · SRI: " + (x.Sri == null ? "no se pudo comprobar"
                : x.Sri.Estado switch
                {
                    EstadoSri.Encontrada => "autorizada (encontrada)",
                    EstadoSri.NoEncontrada => "el SRI NO la reconoce",
                    _ => "no se pudo comprobar"
                }));
            sb.AppendLine("  · Convenio del emisor con Salud: " + (x.Convenios == null ? "no se pudo consultar"
                : x.Convenios.FirstOrDefault(c => c.Vigente) is { } cv ? $"SÍ, convenio {cv.NumeroConvenio} vigente ({cv.NombreComercial ?? cv.Prestador})"
                : x.Convenios.Count > 0 ? $"no vigente (convenio {x.Convenios[0].NumeroConvenio}, estado {x.Convenios[0].EstadoConvenio}: solo el estado 1 es convenio)"
                : "no tiene convenio"));
            if (doc.Descuentos is > 0 || doc.Servicio is > 0)
                sb.AppendLine($"  · descuentos {Din(doc.Descuentos)} · cargo por servicio {Din(doc.Servicio)} (no son gasto médico)");
            if (doc.PacienteCoincide != null)
                sb.AppendLine($"  · ¿a nombre de la persona del reembolso?: {doc.PacienteCoincide} {doc.PacienteJustificacion}");
        }
        sb.AppendLine();

        sb.AppendLine("## ¿La factura ya se presentó? (buscada por clave de acceso en TODOS los reclamos)");
        if (d.Repetida == null) sb.AppendLine("No se pudo comprobar.");
        else if (d.Repetida.Posibles.Count > 0)
            sb.AppendLine($"Hay {d.Repetida.Posibles.Count} reclamo(s) anterior(es) con el mismo número de factura pero guardados sin clave de acceso: POSIBLE duplicado, lo confirma un analista (REQUIERE_CH).");
        else sb.AppendLine("No consta en ningún reclamo.");
        if (d.SobresParecidos.Count > 0)
            sb.AppendLine("Solicitudes del mismo contrato en el último año por el MISMO valor (el sobre no guarda el número de factura: es solo un indicio): "
                          + string.Join("; ", d.SobresParecidos.Select(s => $"{s.NumeroSobre} del {s.Fecha} ({s.Estado}, {Din(s.ValorPresentado)})")));
        sb.AppendLine();

        sb.AppendLine("## Gastos (las líneas de la factura). Usa EXACTAMENTE estos números de gasto.");
        foreach (var g in d.Gastos)
        {
            sb.Append($"- gasto {g.Numero} | docId {g.DocId}{(g.Pagina != null ? $" pág {g.Pagina}" : "")} | «{g.Descripcion}»");
            if (g.Cantidad is decimal q) sb.Append($" | cantidad {q.ToString("0.##", Ec)}");
            sb.Append($" | {Din(g.Valor)}");
            if (!string.IsNullOrWhiteSpace(g.NombreLr05)) sb.Append($" | prestación del catálogo: {g.NombreLr05}{(g.Ambigua ? " (homologación dudosa)" : "")}");
            if (g.Plan != null)
                sb.Append(g.Plan.PorcentajeDelPlan != null
                    ? $" | su plan: {g.Plan.ParaElCliente}"
                    : $" | su plan: sin porcentaje identificado ({g.Plan.ParaElCliente})");
            if (!string.IsNullOrWhiteSpace(g.Correlacion)) sb.Append($" | correlación: {g.Correlacion}");
            sb.AppendLine();
        }
        sb.AppendLine();

        if (d.Diagnosticos.Count > 0)
        {
            sb.AppendLine("## Diagnósticos leídos en los documentos");
            foreach (var x in d.Diagnosticos) sb.AppendLine($"- docId {x.DocId}: {x.Codigo} {x.Descripcion}");
            sb.AppendLine();
        }

        sb.AppendLine("## Documentos que adjuntó");
        var restante = 30000;
        foreach (var x in d.Documentos)
        {
            sb.AppendLine($"- docId {x.DocId} | {x.Nombre} | {x.Tipo}{(string.IsNullOrWhiteSpace(x.Soporte) ? "" : " / " + x.Soporte)}"
                        + (x.EsFactura ? " | FACTURA" : "")
                        + (x.Medico != null ? $" | médico {x.Medico}{(x.Especialidad != null ? $" ({x.Especialidad})" : "")}" : "")
                        + (x.FechaAtencion != null ? $" | atención {x.FechaAtencion:yyyy-MM-dd}" : "")
                        + (x.PacienteCoincide != null ? $" | paciente coincide: {x.PacienteCoincide}" : ""));
            if (!string.IsNullOrWhiteSpace(x.Resumen)) sb.AppendLine($"  resumen: {x.Resumen}");
            if (!string.IsNullOrWhiteSpace(x.Texto) && restante > 0)
            {
                var tope = Math.Min(restante, x.EsFactura ? 3000 : 6000);
                var t = x.Texto!.Length > tope ? x.Texto[..tope] + " …[recortado]" : x.Texto;
                restante -= t.Length;
                sb.AppendLine("  texto: «" + t.Replace("\r", " ").Replace("\n", " ") + "»");
            }
        }
        var vinculos = VinculosDe(expedienteJson);
        if (vinculos.Count > 0)
        {
            sb.AppendLine("Qué respalda a qué (del expediente): " + string.Join("; ", vinculos));
        }
        sb.AppendLine();

        sb.AppendLine("## Lo que dice su contrato (documento de Armonix: es el que tiene el afiliado)");
        if (d.DocumentosDelPlan.Count == 0)
            sb.AppendLine("Su plan no tiene documento en Armonix: lo que dependa del texto del contrato (exclusiones, requisitos) queda REQUIERE_CH. No cites cláusulas.");
        else
        {
            sb.AppendLine("Documentos: " + string.Join("; ", d.DocumentosDelPlan));
            if (d.Pasajes.Count == 0) sb.AppendLine("No se encontraron cláusulas sobre lo presentado.");
            foreach (var p in d.Pasajes)
            {
                var donde = string.Join(" · ", new[] { p.Documento, p.Anexo, p.Clausula != null ? "cláusula " + p.Clausula : null,
                                                       p.Numeral != null ? "numeral " + p.Numeral : null, p.Pagina != null ? "pág. " + p.Pagina : null }
                                                .Where(s => !string.IsNullOrWhiteSpace(s)));
                sb.AppendLine($"- [{p.Tema}] {donde}: «{p.Texto}»{(p.Aviso != null ? " (" + p.Aviso + ")" : "")}");
            }
        }
        sb.AppendLine();

        var no = d.NoSePudo.Distinct().ToList();
        sb.AppendLine("## Lo que NO se pudo comprobar");
        sb.AppendLine(no.Count == 0 ? "Nada: todo lo anterior se consultó." : string.Join("\n", no.Select(x => "- " + x)));
        sb.AppendLine();
        sb.AppendLine("Devuelve únicamente el JSON del formato de salida.");
        return sb.ToString();
    }

    private static List<string> VinculosDe(string? json)
    {
        var lista = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return lista;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("vinculos", out var vs) || vs.ValueKind != JsonValueKind.Array) return lista;
            foreach (var v in vs.EnumerateArray())
            {
                if (!v.TryGetProperty("dePrincipal", out var a) || !a.TryGetInt32(out var fa)) continue;
                if (!v.TryGetProperty("aJustificante", out var b) || !b.TryGetInt32(out var re)) continue;
                lista.Add($"docId {re} respalda a la factura docId {fa}");
            }
        }
        catch (JsonException) { }
        return lista;
    }

    private sealed record ContratoResumen(decimal? Cobertura, decimal? Deducible, bool? Moroso, string? Impedimento);

    private static ContratoResumen LeerContrato(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            string? T(string p) => e.TryGetProperty(p, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;
            bool? B(string p) => e.TryGetProperty(p, out var v)
                ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
            return new(decimal.TryParse(T("CoberturaMaxima"), NumberStyles.Any, CultureInfo.InvariantCulture, out var c) ? c : null,
                       decimal.TryParse(T("DeducibleTotal"), NumberStyles.Any, CultureInfo.InvariantCulture, out var dd) ? dd : null,
                       B("EsMoroso"),
                       B("TieneImpedimento") == true ? T("MotivoImpedimento") ?? "sin detalle" : null);
        }
        catch (JsonException) { return new(null, null, null, null); }
    }

    // ─────────────────────────────────────────────────────────────────────
    // El prompt
    // ─────────────────────────────────────────────────────────────────────

    internal const string Prompt = """
Eres el motor de pre-liquidación del portal del afiliado de Salud S.A. Una persona subió
la factura de un gasto médico y quiere saber qué le cubre su plan y por qué.

No tienes herramientas. Todo lo que había que consultar YA se consultó y viene en el
mensaje: la ficha del contrato, el SRI, el convenio del prestador, si la factura ya se
presentó, la cobertura del plan para cada gasto y las cláusulas del contrato. Si un dato
no está, no lo supongas: dilo, y lo que dependa de él queda REQUIERE_CH.

## Tu trabajo, y el que NO es tuyo
- Tuyo: entender los documentos, decir qué es cada gasto en lenguaje de persona, aplicar
  las reglas con los datos que recibes, decir qué falta y a quién pedírselo.
- No tuyo: el dinero. No calcules cubierto, copago, deducible ni lo que se paga: esas
  cifras las fija la liquidación de Salud S.A. Déjalas en null. El porcentaje del plan lo
  pone el código; no lo escribas.

## Reglas (evalúalas TODAS, en este orden, y regístralas en reglasEvaluadas con
## EXACTAMENTE estos nombres de familia y regla)
1. Elegibilidad · "Vigencia del contrato y del beneficiario": contrato vigente y la
   persona activa en él. No vigente → NO_CUMPLE. Mora o impedimento → REQUIERE_CH.
2. Elegibilidad · "Factura electrónica válida (SRI)": autorizada → CUMPLE. El SRI no la
   reconoce → REQUIERE_CH (no la niegues por eso). No se pudo comprobar → REQUIERE_CH.
3. Elegibilidad · "Factura a nombre del afiliado (no consumidor final)": la factura no
   puede ser a CONSUMIDOR FINAL (sin identificación del comprador) → NO_CUMPLE. Si no se
   ve en el texto → REQUIERE_CH. A nombre de Salud S.A. (RUC 1791257049001) → REQUIERE_CH.
   Si el PACIENTE de los documentos no aparece entre las personas del contrato →
   REQUIERE_CH, NUNCA NO_CUMPLE: lo dice una lectura que puede fallar, o es una persona
   que la lista no trae. Dilo en una alerta para que el afiliado lo aclare.
4. Elegibilidad · "Extemporaneidad (plazo de presentación)": más de 365 días entre la
   emisión y hoy → NO_CUMPLE, salvo que una cláusula del contrato diga otro plazo.
5. Elegibilidad · "Factura ya pagada o duplicada": consta en un reclamo → NO_CUMPLE.
   Posible (mismo número sin clave) o una solicitud anterior por el mismo valor →
   REQUIERE_CH y dilo en observaciones. No consta → CUMPLE.
6. Exclusiones · "Exclusiones del contrato": solo con una cláusula del bloque «Lo que dice
   su contrato» que excluya ESE gasto. Sin cláusula → CUMPLE (y si el plan no tiene
   documento, REQUIERE_CH). Nunca inventes una exclusión.
7. Preexistencias/Carencias · "Carencias y preexistencias del paciente": carencia no
   cumplida para el tipo de gasto (ambulatorio u hospitalario) → NO_CUMPLE. Un gasto que
   parece relacionado con una preexistencia declarada → REQUIERE_CH.
8. Diagnósticos · "Correlación diagnóstico - prestación": que lo facturado tenga sentido
   con el diagnóstico. Sin diagnóstico en los documentos → REQUIERE_CH. Correlación baja →
   REQUIERE_CH.
9. Copagos · "Convenio del prestador y copago": con convenio vigente → CUMPLE (la
   cobertura y el copago los fija el convenio); sin convenio → NO_APLICA (aplica el plan).
   Copago fijo de consulta ≤ $20 → lo indica en detalle. No frena por sí sola.
10. Deducibles · "Deducible del año": di si aplica y cuánto le queda, con los datos del
    contrato. No frena por sí sola.
11. Topes · "Topes por prestación": dentro del tope → CUMPLE; si lo supera → REQUIERE_CH.
    Sin tope en el plan → NO_APLICA.
12. Triaje · "Matriz de triaje": la decisión final.

## Decisión (matriz de triaje)
- Sin NO_CUMPLE ni REQUIERE_CH → LIQUIDA_AUTO.
- Con REQUIERE_CH y sin NO_CUMPLE → CONTROL_HUMANO.
- Con NO_CUMPLE → NEGATIVA (marca los ítems afectados como NO_CUBIERTO).
- Ante la duda, CONTROL_HUMANO: es mejor que lo mire una persona que negar o pagar mal.
- confianza: de 0 a 1, cuánto te respaldan los datos.

## Ítems
Un ítem por cada gasto del mensaje, con su número en "gasto" y su descripción tal cual.
- "procedimiento": qué es, en lenguaje de persona («colonoscopia», «consulta de
  traumatología», «plantillas ortopédicas a medida»).
- "cubierto": TOTAL si entra en el plan sin reparos; PARCIAL si entra con una parte a su
  cargo conocida (copago, tope); NO_CUBIERTO solo por una regla segura (exclusión citada,
  carencia comprobada, factura ya pagada, contrato no vigente, factura a consumidor final). Si falta comprobar algo,
  NO lo pongas NO_CUBIERTO: déjalo TOTAL o PARCIAL y la decisión en CONTROL_HUMANO.
- "reglaAplicada": una de CUBIERTO_PLAN, FACTURA_YA_PAGADA, EXCLUSION_CONTRATO,
  CARENCIA, PREEXISTENCIA, DX_CORRELACION, TOPE_PRESTACION, EXTEMPORANEA,
  FACTURA_INVALIDA, CONSUMIDOR_FINAL, CONTRATO_NO_VIGENTE, NO_VERIFICABLE.
- "motivo": una frase para el analista.
- "evidencia": de dónde sale: "Factura docId N", "Ficha del contrato", "SRI",
  "Convenio del prestador", "Reclamos anteriores", o la cláusula con su ubicación
  («Anexo 4 · cláusula 5 · pág. 3»).

## Citas del contrato
Solo puedes citar texto del bloque «Lo que dice su contrato», literal y con su ubicación.
Si el contrato no dice nada de algo, escribe «el contrato no lo menciona». Nunca cites
cláusulas que no estén en el mensaje.

## Faltantes y alertas (los lee el afiliado)
- "faltantes": documentos que de verdad faltan para decidir, en una frase cada uno, con
  QUIÉN se lo da (p. ej. «El pedido del médico para las terapias: se lo da el
  traumatólogo que se las indicó»). Pide solo lo pertinente: para medicinas, la receta;
  para exámenes, terapias o insumos, la orden o prescripción médica; para un
  procedimiento, el informe del procedimiento. Si ya está entre los documentos, no lo
  pidas. No pidas nada que el código ya consultó (SRI, convenio, reclamos anteriores).
- "alertas": lo que el afiliado debe saber y puede hacer, como objetos
  {"titulo","detalle","accionSugerida"}. Sin jerga interna: nada de CH, SQL, RUC, tools.
- En faltantes y alertas NUNCA escribas «docId»: nombra el documento por lo que es («la orden
  de la pediatra», «el reporte del escaneo del pie»).

## Formato de salida (obligatorio)
Devuelve ÚNICAMENTE este objeto JSON, sin texto fuera ni bloques de código:
{
  "disclaimer": "PROPUESTA / ESTIMACIÓN PRE-LIQUIDACIÓN GENERADA POR IA — NO OFICIAL. Sujeta a validación y liquidación formal en Saludsa.",
  "estadoPropuesto": "LIQUIDA_AUTO | CONTROL_HUMANO | NEGATIVA",
  "confianza": 0.0,
  "cabecera": { "numeroSobre": "", "titular": "", "beneficiario": "", "contrato": 0,
                "producto": "", "region": "", "prestador": "", "fechaIncurrencia": "" },
  "items": [
    { "gasto": 1, "descripcion": "", "procedimiento": "",
      "valorPresentado": 0, "valorCubierto": null, "valorCopago": null,
      "valorDeducible": null, "valorNoCubierto": null,
      "cubierto": "TOTAL | PARCIAL | NO_CUBIERTO",
      "motivo": "", "reglaAplicada": "", "evidencia": [""] }
  ],
  "totales": { "presentado": 0, "cubierto": null, "copago": null, "deducible": null,
               "noCubierto": null, "estimadoPagar": null, "pendiente": null },
  "observaciones": [""],
  "reglasEvaluadas": [
    { "familia": "", "regla": "", "resultado": "CUMPLE | NO_CUMPLE | NO_APLICA | REQUIERE_CH",
      "detalle": "", "evidencia": "" }
  ],
  "faltantes": [""],
  "alertas": [ { "titulo": "", "detalle": "", "accionSugerida": "" } ],
  "macroSugerida": { "tipoMacro": "", "razonMacro": "" }
}
Sé breve: frases cortas, sin repetir el mensaje.
""";
}
