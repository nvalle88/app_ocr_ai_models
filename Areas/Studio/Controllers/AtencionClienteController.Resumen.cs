using System.Globalization;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// «Resumen para la llamada» (IA): lo pide el asesor con un botón, nunca se arma solo, porque cada resumen consume el modelo.
// Se le da al modelo lo MISMO que muestran los cajones (plan, pagos, reembolsos y atenciones, autorizaciones, quejas, citas),
// ya leído y guardado por sus servicios, y devuelve hasta cuatro temas que ENLAZAN los hechos entre sí (el reembolso con su
// autorización, su queja, su pago) y una sugerencia de qué decirle al cliente. Usa el agente de Auditoría de Casos (mismo
// modelo y endpoint), sin herramientas. El resumen se guarda 20 minutos en memoria por persona y contrato; no escribe en bases.
// =============================================================================

public sealed class ResumenLlamada
{
    public List<TemaResumen> Temas { get; set; } = new();
    public string Decirle { get; set; } = "";
    public string Falta { get; set; } = "";
    public DateTime Generado { get; set; } = DateTime.Now;
    /// <summary>Las partes que no se pudieron leer para armarlo (se dice en pantalla).</summary>
    public List<string> SinLeer { get; set; } = new();
}

public sealed class TemaResumen
{
    public string Tono { get; set; } = "info";
    public string Titulo { get; set; } = "";
    public string Texto { get; set; } = "";
    /// <summary>La acción del cajón donde se verifica: Reembolsos | Autorizaciones | QuejasLlamada | Citas | Pagos (otra cosa: sin enlace).</summary>
    public string Cajon { get; set; } = "";
}

public sealed partial class AtencionClienteController
{
    private const string AgenteDelResumen = "AGENTE_AUDITOR_CASOS";
    private static readonly JsonSerializerOptions JsonResumen = new() { PropertyNameCaseInsensitive = true };

    private const string PromptResumen = """
        Eres el copiloto del ASESOR de servicio al cliente de Saludsa (medicina prepagada, Ecuador). El asesor acaba de recibir
        la llamada de un cliente y tiene abierta su ficha. Te doy los datos del cliente tal como están en los sistemas.

        Tu trabajo: decirle al asesor, en segundos, qué está pasando con este cliente y por qué puede estar llamando.
        ENLAZA los hechos que tienen que ver entre sí (un reembolso con su autorización, su queja, su pago, la mora que lo
        retiene; una negativa con la preexistencia o el tope que la explica) en vez de listarlos sueltos.

        Devuelve SOLO un JSON, sin texto alrededor:
        {"temas":[{"tono":"bad|warn|info","titulo":"hasta 8 palabras","texto":"1 a 3 frases","cajon":"Reembolsos|Autorizaciones|QuejasLlamada|Citas|Pagos|Preexistencias|Plan"}],
         "decirle":"2 a 4 frases para decirle al cliente","falta":""}

        Reglas:
        - Solo lo que está en los datos. No inventes números, fechas, motivos ni plazos. Si algo no consta, no lo afirmes.
        - Máximo 4 temas, del más urgente al menos. Urgente = lo que sigue abierto o lo de los últimos 60 días.
          "bad" = algo negado, sin pago o bloqueado; "warn" = en trámite o pagado en parte; "info" = para tener presente.
        - Si no hay nada abierto ni reciente, un solo tema "info" que lo diga.
        - Montos como US$ 1.234,56 y fechas como dd/mm/aaaa, copiados de los datos. Los números de sobre, autorización y
          reclamo, exactos.
        - "cajon" es dónde el asesor verifica ese tema: las preexistencias y exclusiones van a "Preexistencias"; la carencia, el
          deducible y los topes, a "Plan".
        - "decirle": en usted, cálido y claro, sin códigos internos ni nombres de sistemas, y sin prometer plazos que no
          estén en los datos.
        - "falta": si una parte de los datos dice que no se pudo leer, dilo aquí en una frase; si no, cadena vacía.
        """;

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resumen(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        var acceso = Servicio<app_ocr_ai_models.Services.Seguridad.AccesoCasos>();
        if (acceso != null && !acceso.UsaIa(User)) return StatusCode(403, "Su rol consulta sin usar la IA.");
        var clave = $"atn:resumen:{x.Cliente.Persona}:{x.Contrato?.Numero}";
        if (!forzar && _cache.TryGetValue(clave, out ResumenLlamada? guardado) && guardado != null) return PartialView("_Resumen", guardado);

        using var cts = Limite(ct, 90);
        var sinLeer = new List<string>();
        string datos;
        try { datos = await DatosParaElResumenAsync(x, sinLeer, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503, "Las fuentes tardaron demasiado."); }

        var db = HttpContext.RequestServices.GetRequiredService<OCRDbContext>();
        var agente = await db.Agent.AsNoTracking().Include(a => a.AgentConfig).FirstOrDefaultAsync(a => a.Code == AgenteDelResumen && a.IsActive, cts.Token);
        if (agente?.AgentConfig == null) return StatusCode(503, "El agente de IA no está configurado en este ambiente.");
        string texto;
        int? tokEntrada = null, tokSalida = null;
        try
        {
            var servicio = HttpContext.RequestServices.GetRequiredService<AiCompletionServiceFactory>().Create(agente.AgentConfig);
            var r = await servicio.CompleteAsync(new AiCompletionRequest
            {
                Model = agente.ModelId, SystemPrompt = PromptResumen, UserMessage = datos, MaxTokens = 1500, Temperature = agente.Temperature,
            }, cts.Token);
            texto = r.Text;
            tokEntrada = r.PromptTokens; tokSalida = r.CompletionTokens;
            _log.LogInformation("[Atención] Resumen con IA de la persona {Persona}: {Entrada} tokens de entrada, {Salida} de salida.",
                                x.Cliente.Persona, r.PromptTokens, r.CompletionTokens);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] La IA no respondió el resumen de la persona {Persona}.", x.Cliente.Persona);
            return StatusCode(502, "La IA no respondió: vuelve a intentar en un momento.");
        }

        ResumenLlamada? resumen = null;
        var ini = texto.IndexOf('{');
        var fin = texto.LastIndexOf('}');
        if (ini >= 0 && fin > ini)
            try { resumen = JsonSerializer.Deserialize<ResumenLlamada>(texto[ini..(fin + 1)], JsonResumen); }
            catch (JsonException ex) { _log.LogWarning(ex, "[Atención] El resumen de la IA no vino como JSON."); }
        if (resumen == null || (resumen.Temas.Count == 0 && string.IsNullOrWhiteSpace(resumen.Decirle)))
            return StatusCode(502, "La IA respondió algo que no se pudo leer: vuelve a intentar.");
        resumen.Temas = resumen.Temas.Where(t => !string.IsNullOrWhiteSpace(t.Texto)).Take(4).ToList();
        resumen.Generado = DateTime.Now;
        resumen.SinLeer = sinLeer;
        _cache.Set(clave, resumen, TimeSpan.FromHours(12));
        // Queda en atencion.Resumen (con su atención abierta): no se pierde al reiniciar y se mide cuánto se usa.
        await HttpContext.RequestServices.GetRequiredService<AtencionesService>().GuardarResumenAsync(new ResumenGuardadoDb
        {
            Usuario = User.Identity?.Name ?? "", Persona = x.Cliente.Persona, Contrato = x.Contrato?.Numero, Modelo = agente.ModelId,
            TokensEntrada = tokEntrada, TokensSalida = tokSalida, Temas = JsonSerializer.Serialize(resumen.Temas), Decirle = resumen.Decirle,
            SinLeer = sinLeer.Count > 0 ? string.Join(", ", sinLeer) : null,
        }, ct);
        return PartialView("_Resumen", resumen);
    }

    /// <summary>El resumen ya armado para esta persona y contrato (sin llamar a la IA). 204 si no hay.</summary>
    [HttpGet]
    public async Task<IActionResult> ResumenGuardado(Guid caseCode)
    {
        var x = await ContextoAsync(caseCode, HttpContext.RequestAborted);
        if (x == null) return NotFound();
        if (_cache.TryGetValue($"atn:resumen:{x.Cliente.Persona}:{x.Contrato?.Numero}", out ResumenLlamada? r) && r != null)
            return PartialView("_Resumen", r);
        // Si el servidor se reinició, el último guardado en atencion.Resumen (12 horas).
        var g = await HttpContext.RequestServices.GetRequiredService<AtencionesService>().UltimoResumenAsync(x.Cliente.Persona, x.Contrato?.Numero, 12, HttpContext.RequestAborted);
        if (g == null) return NoContent();
        var desdeBase = new ResumenLlamada
        {
            Temas = string.IsNullOrWhiteSpace(g.Temas) ? new() : JsonSerializer.Deserialize<List<TemaResumen>>(g.Temas, JsonResumen) ?? new(),
            Decirle = g.Decirle ?? "", Generado = app_ocr_ai_models.Services.HoraEcuador.DeUtc(g.Fecha),
            SinLeer = string.IsNullOrWhiteSpace(g.SinLeer) ? new() : g.SinLeer.Split(", ").ToList(),
        };
        return PartialView("_Resumen", desdeBase);
    }

    /// <summary>Lo que muestran los cajones, en texto: es lo único que ve el modelo. Lo que no se pudo leer se anota en <paramref name="sinLeer"/>.</summary>
    private async Task<string> DatosParaElResumenAsync(Contexto x, List<string> sinLeer, CancellationToken ct)
    {
        var ec = CultureInfo.GetCultureInfo("es-EC");
        string U(decimal v) => "US$ " + v.ToString("#,0.00", ec);
        string F(DateTime? d) => d?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "sin fecha";
        string Corto(string? t, int n) { var s = (t ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim(); return s.Length <= n ? s : s[..n] + "…"; }
        var hoy = DateTime.Today;
        var c = x.Cliente;
        var sb = new StringBuilder();
        sb.AppendLine($"Hoy es {F(hoy)}.").AppendLine();

        // ── Quién es y su plan ──
        sb.AppendLine("## Cliente y contrato de la ficha");
        sb.AppendLine($"- {c.Nombre}{(c.Edad is int e ? $", {e} años" : "")}.");
        if (x.Fila is { } fila)
        {
            sb.AppendLine($"- Plan {fila.NombreDelPlan}, contrato {fila.C.Numero} ({fila.C.Producto}, {fila.C.Region}). {(x.Contrata ? "Lo contrata para otras personas: no es beneficiario." : $"Es {fila.Papel.ToLowerInvariant()}, incluido desde el {F(fila.Desde)}.")}"
                          + (fila.Abierto ? " Sigue en el contrato." : $" Salió del contrato el {F(fila.Hasta)}."));
            FichaAfiliado? f = null;
            try { f = await FichaAsync(c, fila, x.Contrata, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "[Atención] Resumen sin la ficha de Armonix."); }
            if (f == null) sinLeer.Add("la ficha del plan en Armonix");
            else
            {
                sb.AppendLine($"- Contrato {(f.ContratoVigente == false ? "NO vigente" : "vigente")}.");
                if (f.DiasCarenciaAmbulatorio is int ca) sb.AppendLine($"- Carencia ambulatoria de {ca} días: {(f.CarenciaAmbCumplida == true ? "cumplida" : $"hasta el {f.CarenciaAmbHasta}")}.");
                if (f.DiasCarenciaHospitalario is int ch) sb.AppendLine($"- Carencia hospitalaria de {ch} días: {(f.CarenciaHospCumplida == true ? "cumplida" : $"hasta el {f.CarenciaHospHasta}")}.");
                foreach (var g in f.Preexistencias.GroupBy(p => ReglasPreexistencias.TonoDe(p, hoy)))
                    sb.AppendLine($"- Preexistencias que {(g.Key == "bad" ? "NO se le cubren" : g.Key == "warn" ? "todavía no se le cubren" : "ya se le cubren")}: {string.Join("; ", g.Take(12).Select(p => $"{p.Nombre} ({p.Codigo})"))}.");
            }
            if (x.Contrato is { } k)
            {
                try
                {
                    var docs = new List<string>();
                    if (c.Documento is string d) { docs.Add(d); if (d.Length == 10 && d[0] == '0') docs.Add(d[1..]); if (d.Length == 9) docs.Add("0" + d); }
                    var plan = await HttpContext.RequestServices.GetRequiredService<FichaPlanService>()
                        .DeAsync(c.Fichas, docs, k.Region, k.Producto, k.Numero, f?.CodigoPlanInterno ?? fila.C.CodigoPlan, f?.VersionPlan ?? fila.C.VersionPlan, fila.C.Inicio, ct, false);
                    if (plan == null) sinLeer.Add("deducible y topes del plan");
                    else
                    {
                        var deducible = f?.DeducibleMonto ?? f?.Deducibles.FirstOrDefault(z => z.Monto > 0)?.Monto;
                        if (deducible is decimal dm && dm > 0) sb.AppendLine($"- Deducible del año: lleva {U(Math.Min(plan.DeducibleUsado.Values.Sum(), dm))} de {U(dm)}.");
                        foreach (var t in plan.Topes.Where(t => t.Usadas > 0 && t.Tope > 0))
                            sb.AppendLine($"- {t.Nombre}: {t.Usadas.ToString("#,0.##", ec)} de {t.Tope} este año{(t.PasoElTope ? " (PASÓ el tope)" : t.Quedan <= 0 ? " (llegó al tope)" : "")}.");
                        foreach (var o in plan.Observaciones.Take(3)) sb.AppendLine($"- Anotado en Armonix: {Corto(o, 240)}");
                        foreach (var esp in plan.Especial.Take(3)) sb.AppendLine($"- Cliente especial ({esp.Codigo}): {Corto(esp.Observaciones ?? esp.Motivo, 200)}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { sinLeer.Add("deducible y topes del plan"); _log.LogWarning(ex, "[Atención] Resumen sin el plan."); }
                try
                {
                    var pagos = (await Datos.MoraAsync(k.Numero, k.Region, k.Producto, PersonasDe(x), ct, false))?.FirstOrDefault();
                    if (pagos == null) sinLeer.Add("los pagos del contrato");
                    else sb.AppendLine($"- Pagos: {(pagos.S("Bloqueado") == "SI" ? "contrato BLOQUEADO por pagos; " : "")}{((pagos.I("CuotasEnMora") ?? 0) > 0 ? $"{pagos.I("CuotasEnMora")} cuotas en mora, {U(pagos.M("MontoEnMora") ?? 0)}" : "al día")}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { sinLeer.Add("los pagos del contrato"); _log.LogWarning(ex, "[Atención] Resumen sin pagos."); }
            }
        }
        else sb.AppendLine("- No tiene ni ha tenido un contrato de salud.");

        // ── Reembolsos y atenciones en la red ──
        sb.AppendLine().AppendLine("## Reembolsos (sobres) de los últimos 12 meses");
        var (re, _) = await ReembolsosDeAsync(x, false, ct);
        if (re == null) { sinLeer.Add("los reembolsos y atenciones"); sb.AppendLine("(no se pudieron leer)"); }
        else
        {
            if (re.Lista.Count == 0) sb.AppendLine("Ninguno.");
            foreach (var r in re.Lista.Take(10))
            {
                sb.AppendLine($"- Sobre {r.Sobre.NumeroSobre}, enviado el {F(r.Sobre.Enviado)}: {r.Estado}. {r.ParaElCliente}"
                              + (r.Ticket > 0 ? $" Ticket de Zendesk {r.Ticket}." : ""));
                foreach (var n in r.Negado.Take(3)) sb.AppendLine($"    · No cubierto: {n.Concepto}, {U(n.Valor)}. Motivo: {n.Motivo}");
            }
            sb.AppendLine().AppendLine("## Atenciones en la red (pagadas al prestador), las más recientes");
            var atenciones = re.Red.GroupBy(a => a.A.Reclamo).Select(g => g.ToList()).OrderByDescending(g => g.Max(a => a.A.Fecha)).Take(10).ToList();
            if (atenciones.Count == 0) sb.AppendLine("Ninguna.");
            foreach (var g in atenciones)
            {
                var con = g.FirstOrDefault(a => a.NumeroAutorizacion != null);
                sb.AppendLine($"- {F(g.Max(a => a.A.Fecha))}, {g[0].A.Prestador.Trim()}, reclamo {g[0].A.Reclamo}"
                              + (con != null ? $", autorización {con.NumeroAutorizacion} ({con.ClaseTexto})" : ", sin autorización")
                              + $": presentado {U(g.Sum(a => a.A.Presentado))}, Saludsa pagó {U(g.Sum(a => a.A.Pagado))}, no cubierto {U(g.Sum(a => a.A.NoCubierto))}. Estado: {string.Join(", ", g.Select(a => a.A.Estado).Distinct())}.");
            }
            if (re.Negado.Count > 0)
            {
                sb.AppendLine().AppendLine("## Lo que se le negó y por qué (últimos meses)");
                foreach (var n in re.Negado.Take(8)) sb.AppendLine($"- {F(n.Ultima)}: {n.Concepto}, {U(n.Valor)}{(n.Veces > 1 ? $" ({n.Veces} veces)" : "")}{(n.Sobre != null ? $", sobre {n.Sobre}" : "")}. Motivo: {n.Motivo}");
            }
        }

        // ── Autorizaciones y citas ──
        if (Servicio<AutorizacionesCitasService>() is { Activo: true } servicio)
        {
            sb.AppendLine().AppendLine("## Autorizaciones (las abiertas y las más recientes)");
            var au = await servicio.AutorizacionesAsync(c.Fichas, ct, false);
            if (au == null) { sinLeer.Add("las autorizaciones"); sb.AppendLine("(no se pudieron leer)"); }
            else
            {
                if (au.Lista.Count == 0) sb.AppendLine("Ninguna.");
                foreach (var a in au.Lista.OrderByDescending(a => a.Abierta).ThenByDescending(a => a.Fecha).Take(10))
                    sb.AppendLine($"- {a.Numero.Trim()} del {F(a.Fecha)} ({a.Clase}){(a.Prestador != null ? ", " + a.Prestador.Trim() : "")}: {a.Estado}{(a.Abierta ? " (ABIERTA)" : "")}."
                                  + (a.PorQue is string pq ? " Por qué: " + Corto(pq, 260) : ""));
            }
            sb.AppendLine().AppendLine("## Citas médicas");
            var ci = await servicio.CitasAsync(c.Fichas, ct, false);
            if (ci == null) { sinLeer.Add("las citas médicas"); sb.AppendLine("(no se pudieron leer)"); }
            else
            {
                if (ci.Proximas.Count == 0) sb.AppendLine("Ninguna próxima.");
                foreach (var z in ci.Proximas.Take(3)) sb.AppendLine($"- Próxima: {F(z.Fecha)} {z.Hora}, {z.Medico}{(z.Especialidad != null ? " (" + z.Especialidad + ")" : "")}{(z.Centro != null ? ", en " + z.Centro : "")}.");
                foreach (var z in ci.Anteriores.Take(3)) sb.AppendLine($"- Anterior: {F(z.Fecha)}, {z.Medico}{(z.Especialidad != null ? " (" + z.Especialidad + ")" : "")}: {(z.Cancelada ? "cancelada" : z.Atendida ? "atendida" : "sin registro de atención")}.");
            }
        }

        // ── Quejas ──
        sb.AppendLine().AppendLine("## Quejas en Zendesk (12 meses)");
        try
        {
            var q = await QuejasAsync(x, ct);
            if (q == null || !q.Buscada) { sinLeer.Add("las quejas"); sb.AppendLine("(no se pudieron leer)"); }
            else
            {
                if (q.Quejas.Count == 0) sb.AppendLine("Ninguna.");
                foreach (var z in q.Quejas.OrderByDescending(z => z.Abierta).ThenByDescending(z => z.Creada).Take(5))
                    sb.AppendLine($"- Ticket {z.Ticket} del {F(z.Creada)}: {(z.Abierta ? "EN GESTIÓN" : "atendida")}. {z.Motivo ?? z.Tipo ?? z.Asunto}. {(z.Texto != null ? "El cliente escribió: «" + Corto(z.Texto, 320) + "»" : "")}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { sinLeer.Add("las quejas"); sb.AppendLine("(no se pudieron leer)"); _log.LogWarning(ex, "[Atención] Resumen sin quejas."); }

        if (sinLeer.Count > 0) sb.AppendLine().AppendLine($"NO SE PUDO LEER: {string.Join(", ", sinLeer)}.");
        return sb.ToString();
    }
}
