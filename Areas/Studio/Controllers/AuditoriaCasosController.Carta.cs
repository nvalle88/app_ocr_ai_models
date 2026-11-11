using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Auditoria;
using app_ocr_ai_models.Services.Calidad;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Carta al cliente. Cuando la resolución que se comunica es Negar, o Pago parcial con una parte negada por el contrato, la
// tarjeta del caso ofrece redactar la carta: Nexus arma el bloque del caso y el agente AGENTE_CARTA_CLIENTE la redacta con
// la instrucción de Auditoría Médica (su SystemPrompt, editable en la pantalla de Agentes, más los prompts que tenga
// vinculados) y el contrato de Nexus (InstruccionCarta.Nexus). Cada versión queda en la nota «CartaCliente». Nexus no la
// envía: el auditor la copia a Zendesk. Sin el agente (o inactivo) no hay tarjeta.
// Si la base no deja guardar (la copia local lee producción con un usuario de solo lectura), la carta se muestra igual.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    private const string AgenteCartaCliente = "AGENTE_CARTA_CLIENTE";

    /// <summary>
    /// El agente de la carta, con su conexión y sus prompts vinculados. En la copia local (Development), si la base no lo
    /// tiene, se arma uno con la conexión y el modelo del agente auditor y la instrucción del código (DePrueba = true).
    /// </summary>
    private async Task<(Agent? Agente, bool DePrueba)> AgenteCartaAsync(CancellationToken ct)
    {
        var a = await _db.Agent.AsNoTracking()
            .Include(x => x.AgentConfig)
            .Include(x => x.OPAIModelPrompt).ThenInclude(p => p.PromptCodeNavigation)
            .FirstOrDefaultAsync(x => x.Code == AgenteCartaCliente && x.IsActive, ct);
        if (a?.AgentConfig != null) return (a, false);
        var env = HttpContext?.RequestServices.GetService(typeof(IWebHostEnvironment)) as IWebHostEnvironment;
        if (env == null || !Microsoft.Extensions.Hosting.HostEnvironmentEnvExtensions.IsDevelopment(env)) return (null, false);
        var aud = await _db.Agent.AsNoTracking().Include(x => x.AgentConfig)
            .FirstOrDefaultAsync(x => x.Code == AgenteAuditorCasos && x.IsActive, ct);
        if (aud?.AgentConfig == null) return (null, false);
        return (new Agent
        {
            Code = aud.Code, ConfigCode = aud.ConfigCode, Name = "Carta al cliente (copia local)", AgentConfig = aud.AgentConfig,
            ModelId = aud.ModelId, ThinkingMode = aud.ThinkingMode, Temperature = aud.Temperature, MaxTokens = 8000,
            SystemPrompt = InstruccionCarta.Auditoria, VersionNumber = 0, ModifiedDate = DateTime.UtcNow
        }, true);
    }

    /// <summary>Con qué se redactó: el agente y su versión, los prompts vinculados y la versión del contrato de Nexus.</summary>
    private static string VersionInstruccion(Agent a, bool dePrueba)
    {
        var vinculados = a.OPAIModelPrompt.OrderBy(p => p.Order).Select(p => p.PromptCode).ToList();
        return dePrueba
            ? $"instrucción del código (copia local) · {InstruccionCarta.VersionNexus}"
            : $"{a.Code} v{a.VersionNumber} ({a.ModifiedDate:yyyy-MM-dd HH:mm} UTC){(vinculados.Count > 0 ? " + " + string.Join(", ", vinculados) : "")} · {InstruccionCarta.VersionNexus}";
    }

    /// <summary>¿El dictamen niega una parte? Por el contrato (exclusión, carencia, cobertura no incluida, nexo con una
    /// preexistencia) o porque una parte no es pertinente.</summary>
    private static bool NiegaUnaParte(AuditoriaCasoDto d) =>
        CartaCliente.NiegaUnaParte(d.AnalisisContractual?.Exclusiones?.Aplica, d.AnalisisContractual?.Carencias?.Aplica,
                                   d.AnalisisContractual?.Cobertura?.Incluido, d.AnalisisContractual?.Preexistencias?.TipoNexo,
                                   d.AnalisisClinico?.Pertinencia);

    /// <summary>La tarjeta y el panel de la carta: en todo caso con dictamen (desde el 11-nov-2026). Null si no hay dictamen o si el
    /// agente no está.</summary>
    private async Task<CartaClienteVm?> ArmarCartaVmAsync(AuditoriaCasoViewModel vm, ProcessCase caso)
    {
        var d = vm.Dictamen;
        if (d == null) return null;
        var (veredicto, fuente) = CartaCliente.ResolucionEfectiva(d.Recomendacion?.Resolucion, vm.Calidad?.De(vm.Yo), vm.Calidad?.DeLaVigente);
        var niega = NiegaUnaParte(d);
        var escala = CartaCliente.Escala(veredicto);
        Agent? agente; bool dePrueba;
        try { (agente, dePrueba) = await AgenteCartaAsync(HttpContext.RequestAborted); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "No se pudo leer el agente de la carta."); return null; }
        if (agente == null) return null;

        var versiones = CartaCliente.Leer(caso.Notes.FirstOrDefault(n => n.Title == CartaCliente.Nota)?.Detail);
        var mia = versiones.Where(v => v.Usuario == vm.Yo).OrderByDescending(v => v.Numero).FirstOrDefault();
        var f = vm.Ficha;
        var c = new CartaClienteVm
        {
            Resolucion = veredicto!,
            Fuente = fuente,
            Versiones = versiones,
            DictamenTicks = vm.GeneradoEn?.Ticks ?? 0,
            FirmaNombre = mia?.FirmaNombre ?? CartaCliente.NombrePropio(MiNombre()),
            FirmaArea = mia?.FirmaArea ?? CartaCliente.AreaPorDefecto,
            Tipo = mia?.Tipo ?? CartaCliente.Primera,
            FechaAtencion = CartaCliente.Fecha(d.DatosCaso?.FechaAtencion),
            Diagnostico = d.DatosCaso?.Diagnostico,
            Procedimiento = d.DatosCaso?.Procedimiento,
            Motivo = d.BloqueRedactor?.MotivoPrincipal ?? d.Recomendacion?.MotivoPrincipal,
            ElementosClave = d.BloqueRedactor?.ElementosClave ?? new(),
            Citados = vm.Citas.TryGetValue("clinico", out var cl) ? cl : new(),
            Documentos = vm.Soportes.Count,
            Hojas = vm.Soportes.Sum(s => s.Hojas.Count),
            TieneFormatos = CartaCliente.TieneFormatos(agente.OPAIModelPrompt.Select(p => (p.PromptCode, p.PromptCodeNavigation?.IsActive == true))),
            AgenteDePrueba = dePrueba,
        };
        // Qué comunica la carta: las casillas se ven siempre. Vienen marcadas con lo de su última carta o, si no, con lo que dice
        // la resolución que manda (si escala, lo más frecuente: pedir documentos). El auditor las cambia si comunica otra cosa.
        var sugerida = CartaCliente.Sugerida(veredicto, niega);
        var ya = Comunica.Leer(mia?.Comunica ?? mia?.Resolucion);
        c.Escala = escala;
        c.DictamenNiega = CartaCliente.DictamenNiega(veredicto, niega);
        c.PropuestaRedactor = escala ? d.BloqueRedactor?.TipoResolucion : null;
        c.Comunica = ya is { LlevaCarta: true } ? ya.Value : sugerida;
        c.ResolucionYaElegida = ya is { LlevaCarta: true } && ya.Value != sugerida;
        if (escala) c.Resolucion = c.Comunica.Resolucion;
        if (f != null)
        {
            c.Titular = f.TitularNombre;
            c.Paciente = f.PacientePorIdentificar ? null : f.PacienteNombre;
            c.Parentesco = f.PacienteRelacion;
            c.PacienteEsTitular = EsElTitular(f);
            c.Contrato = $"{f.Producto} · {Plan(f)} · contrato {f.NumeroContrato}";
            c.InicioContrato = CartaCliente.Fecha(f.FechaInicio);
            c.InclusionPaciente = CartaCliente.Fecha(f.PacienteDesde);
        }
        return c;
    }

    private static bool EsElTitular(FichaAfiliado f) =>
        string.Equals(f.PacienteRelacion, "Titular", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(f.PacienteCedula) && f.PacienteCedula == f.TitularCedula);

    private static string Plan(FichaAfiliado f) =>
        $"{(string.IsNullOrWhiteSpace(f.NombreComercial) ? f.NombrePlan : f.NombreComercial)} ({f.CodigoPlanInterno} v{f.VersionPlan})";

    // POST /Studio/AuditoriaCasos/RedactarCarta — redacta una versión de la carta (o la vuelve a redactar sobre la anterior,
    // con las respuestas del auditor). Devuelve la versión y si quedó guardada en el caso.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RedactarCarta([FromBody] CartaClienteRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty) return Json(new { ok = false, error = "Falta el caso." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (!UsaIa) return SinIa();
        var firma = Recortar(req.FirmaNombre?.Trim(), 120);
        if (string.IsNullOrWhiteSpace(firma)) return Json(new { ok = false, error = "Escribe el nombre de quien firma la carta." });
        var area = string.IsNullOrWhiteSpace(req.FirmaArea) ? CartaCliente.AreaPorDefecto : Recortar(req.FirmaArea.Trim(), 120)!;
        var tipo = req.Tipo == CartaCliente.Revision ? CartaCliente.Revision : CartaCliente.Primera;
        var ct = HttpContext.RequestAborted;

        var caso = await _db.ProcessCase.Include(c => c.DataFile).Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode, ct);
        if (caso == null) return Json(new { ok = false, error = "Caso no encontrado." });
        var vm = BuildCasoVm(caso);
        var notaDictamen = NotaDictamen(caso);
        if (vm.Dictamen == null || notaDictamen == null)
            return Json(new { ok = false, error = "El caso no tiene dictamen: la carta se redacta a partir de él." });

        var yo = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User);
        CalidadCaso? cal = null;
        if (_calidad != null)
        {
            try { cal = await _calidad.DelCasoAsync(caso.CaseCode, notaDictamen.Detail, notaDictamen.CreatedAt, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarning(ex, "No se pudo leer la revisión del dictamen para la carta de {CaseCode}.", caso.CaseCode); }
        }
        var (queManda, deDonde) = CartaCliente.ResolucionEfectiva(vm.Dictamen.Recomendacion?.Resolucion, cal?.De(yo), cal?.DeLaVigente);
        // Si escala el caso, la resolución la elige el auditor (y se comprueba aquí, no en el navegador).
        var (veredicto, fuente, noHay, decision) = CartaCliente.ResolucionParaRedactar(queManda, deDonde, NiegaUnaParte(vm.Dictamen), req.Comunica, req.Nota);
        if (noHay != null) return Json(new { ok = false, error = noHay });
        var escalaba = CartaCliente.Escala(queManda);

        var (agent, dePrueba) = await AgenteCartaAsync(ct);
        if (agent?.AgentConfig == null) return Json(new { ok = false, error = "La carta al cliente no está configurada en Nexus (agente AGENTE_CARTA_CLIENTE)." });

        var versiones = CartaCliente.Leer(caso.Notes.FirstOrDefault(n => n.Title == CartaCliente.Nota)?.Detail);
        var anterior = (req.Anterior is int na ? versiones.FirstOrDefault(v => v.Numero == na) : null)
                       ?? (string.IsNullOrWhiteSpace(req.CartaAnterior) ? null
                           : new CartaVersion { Numero = req.Anterior ?? versiones.Count + 1, Carta = Recortar(req.CartaAnterior.Trim(), 8000)! });
        var respuestas = (req.Respuestas ?? new())
            .Where(r => !string.IsNullOrWhiteSpace(r.Pregunta) && !string.IsNullOrWhiteSpace(r.Respuesta))
            .Take(12)
            .Select(r => new RespuestaAuditor { Pregunta = Recortar(r.Pregunta!.Trim(), 400), Respuesta = Recortar(r.Respuesta!.Trim(), 600) })
            .ToList();
        var nota = Recortar(req.Nota?.Trim(), 2000);

        // El bloque del caso. Las consultas van de a una: comparten el contexto de la base.
        var d = vm.Dictamen;
        var ficha = LeerFicha(caso);
        var hojas = await HojasParaCopilotoAsync(caso, ct);
        var buscar = string.Join(" ", new[] { d.BloqueRedactor?.MotivoPrincipal, d.Recomendacion?.MotivoPrincipal, d.DatosCaso?.Diagnostico,
                                              d.AnalisisContractual?.Preexistencias?.Hallazgo, d.AnalisisContractual?.Preexistencias?.Evidencia, nota }
                                            .Concat(d.BloqueRedactor?.ElementosClave ?? new()).Where(t => !string.IsNullOrWhiteSpace(t)));
        var entrada = new EntradaCarta(
            vm.NumeroSobre, veredicto!, fuente, tipo, firma!, area, nota, respuestas, anterior,
            TextoFichaParaCarta(ficha) + "\n" + await TextoDeclaracionAsync(caso, ct),
            Recortar(notaDictamen.Detail, 12_000),
            TextoRevisionParaCarta(cal),
            await TextoContratosParaCartaAsync(caso, ficha, ct),
            await TextoAntecedentesParaCartaAsync(caso, ficha, d, ct),
            ContextoVinculoParaModelo(LeerVinculo(caso)),
            await TextoPrestadoresAsync(caso.CaseCode, ct),
            await TextoLiquidacionesAsync(caso, ct),
            await TextoHistorialAsync(caso, ct),
            DocumentosParaCopiloto.Armar(hojas, buscar),
            escalaba, decision);

        var aiRequest = new AiCompletionRequest
        {
            Model = agent.ModelId,
            // La instrucción del agente (y lo que tenga vinculado) y, siempre al final, lo que Nexus le entrega y el JSON que se lee.
            SystemPrompt = OcrPromptHelper.ResolveSystemPrompt(agent) + "\n\n" + InstruccionCarta.Nexus,
            UserMessage = CartaCliente.ArmarMensaje(entrada),
            MaxTokens = agent.MaxTokens ?? 8000,   // la carta y sus listas rondan 3.000; con pensamiento, la mitad es para pensar
            Temperature = agent.Temperature,
            ThinkingMode = agent.ThinkingMode
        };

        var exec = await AbrirEjecucionCartaAsync(caso, agent, anterior, ct);
        AiCompletionResult res;
        try { res = await _factory.Create(agent.AgentConfig).CompleteAsync(aiRequest, ct); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo redactar la carta de {CaseCode}.", caso.CaseCode);
            await MarcarEjecucionFallidaAsync(exec, ex is OperationCanceledException && ct.IsCancellationRequested
                ? "Cancelado: el auditor cerró la pantalla." : ex.Message);
            return Json(new
            {
                ok = false,
                error = EsFallaDelServicioIa(ex)
                    ? "El servicio de IA de Azure no está respondiendo en este momento; no es un problema del caso. Reintenta en unos minutos."
                    : "No se pudo redactar la carta en este momento. Intenta de nuevo."
            });
        }
        if (exec != null)
        {
            try
            {
                exec.ResponseContent = Recortar(res.Text, 8000);
                exec.Status = "Completed";
                exec.EndDate = DateTime.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, res);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "No se pudo cerrar la ejecución {Id} de la carta.", exec.ExecutionId); SoltarCambios(); }
        }

        var leida = CartaCliente.Parsear(res.Text);
        var version = new CartaVersion
        {
            Fecha = DateTime.UtcNow,
            Usuario = yo,
            Nombre = CartaCliente.NombrePropio(MiNombre()),
            Tipo = tipo,
            Resolucion = veredicto,
            FuenteResolucion = fuente,
            Comunica = Comunica.Leer(req.Comunica)?.Codigo,
            FirmaNombre = firma,
            FirmaArea = area,
            Nota = nota,
            Respuestas = respuestas,
            Correcciones = leida.Correcciones,
            Preguntas = leida.Preguntas,
            Avisos = leida.Avisos,
            Reglas = CartaCliente.RevisarReglas(leida.Carta),
            Carta = leida.Carta,
            SinFormato = leida.SinFormato,
            EjecucionId = exec?.ExecutionId,
            DictamenTicks = notaDictamen.CreatedAt.Ticks,
            Instruccion = VersionInstruccion(agent, dePrueba),
        };
        try { version.Citas = CartaCliente.VerificarCitas(leida.Carta, await _citas.PaginasDelCasoAsync(caso, CancellationToken.None)); }
        catch (Exception ex) { _logger.LogWarning(ex, "No se pudieron buscar las citas de la carta de {CaseCode}.", caso.CaseCode); }

        var guardada = await GuardarVersionAsync(caso, versiones, version);
        return Json(new { ok = true, guardada, version, total = versiones.Count + (guardada ? 0 : 1) });
    }

    // POST /Studio/AuditoriaCasos/GuardarCarta — «Volver a guardar»: la versión que no quedó en el caso porque la base falló al
    // redactarla. Quién la guarda y lo que Nexus revisó de la carta (reglas y citas) se vuelven a poner aquí, no se toman del
    // navegador.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GuardarCarta([FromBody] CartaGuardarRequest req)
    {
        var v = req?.Version;
        if (req == null || req.CaseCode == Guid.Empty || v == null || string.IsNullOrWhiteSpace(v.Carta))
            return Json(new { ok = false, error = "No hay carta que guardar." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var caso = await _db.ProcessCase.Include(c => c.DataFile).Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode);
        if (caso == null) return Json(new { ok = false, error = "Caso no encontrado." });

        var versiones = CartaCliente.Leer(caso.Notes.FirstOrDefault(n => n.Title == CartaCliente.Nota)?.Detail);
        // Dos clics, o una respuesta que llegó tarde: si ya está, no se duplica.
        var ya = versiones.FirstOrDefault(x => x.Fecha == v.Fecha && x.Carta == v.Carta);
        if (ya != null) return Json(new { ok = true, version = ya, total = versiones.Count });

        v.Usuario = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User);
        v.Nombre = CartaCliente.NombrePropio(MiNombre());
        v.Copiada = null;
        v.Carta = Recortar(v.Carta.Trim(), 20_000)!;
        if (v.Fecha == default || v.Fecha > DateTime.UtcNow) v.Fecha = DateTime.UtcNow;
        v.Reglas = CartaCliente.RevisarReglas(v.Carta);
        try { v.Citas = CartaCliente.VerificarCitas(v.Carta, await _citas.PaginasDelCasoAsync(caso, CancellationToken.None)); }
        catch (Exception ex) { _logger.LogWarning(ex, "No se pudieron buscar las citas de la carta de {CaseCode}.", caso.CaseCode); }

        return await GuardarVersionAsync(caso, versiones, v)
            ? Json(new { ok = true, version = v, total = versiones.Count })
            : Json(new { ok = false, error = "Tampoco se pudo guardar ahora. Cópiala para no perderla y vuelve a intentarlo en un momento." });
    }

    /// <summary>Agrega la versión a la nota «CartaCliente» del caso. False si la base no dejó guardar (la versión sale de la lista).</summary>
    private async Task<bool> GuardarVersionAsync(ProcessCase caso, List<CartaVersion> versiones, CartaVersion version)
    {
        try
        {
            var payload = CartaCliente.Agregar(versiones, version);
            var n = caso.Notes.FirstOrDefault(x => x.Title == CartaCliente.Nota);
            if (n != null) n.Detail = payload;
            else _db.Note.Add(new Note
            {
                CaseCode = caso.CaseCode,
                Title = CartaCliente.Nota,
                Detail = payload,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = $"carta-al-cliente|{User?.Identity?.Name}"
            });
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo guardar la carta de {CaseCode}.", caso.CaseCode);
            SoltarCambios();
            versiones.Remove(version);   // no quedó en el caso: la pantalla la muestra con «Volver a guardar»
            return false;
        }
    }

    // POST /Studio/AuditoriaCasos/CartaCopiada — el auditor copió esa versión (para saber cuál se usó).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CartaCopiada([FromBody] CartaCopiadaRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty) return Json(new { ok = false });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var nota = await _db.Note.FirstOrDefaultAsync(n => n.CaseCode == req.CaseCode && n.Title == CartaCliente.Nota);
        if (nota == null) return Json(new { ok = false });
        var versiones = CartaCliente.Leer(nota.Detail);
        var cuando = DateTime.UtcNow;
        if (!CartaCliente.MarcarCopiada(versiones, req.Version, cuando)) return Json(new { ok = false });
        try
        {
            nota.Detail = JsonSerializer.Serialize(versiones);
            await _db.SaveChangesAsync();
            return Json(new { ok = true, copiada = cuando });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo marcar la carta {Version} de {CaseCode} como copiada.", req.Version, req.CaseCode);
            SoltarCambios();
            return Json(new { ok = false });
        }
    }

    /// <summary>La ejecución del modelo para la carta (cuenta en el consumo del caso). Null si la base no deja escribir.</summary>
    private async Task<StepExecution?> AbrirEjecucionCartaAsync(ProcessCase caso, Agent agent, CartaVersion? anterior, CancellationToken ct)
    {
        var exec = new StepExecution
        {
            CaseCode = caso.CaseCode,
            StepOrder = 0,
            DataFileId = caso.DataFile.FirstOrDefault()?.Id,
            ModelCode = agent.Code,
            RequestContent = $"{CartaCliente.MarcaEjecucion} {(anterior == null ? "nueva" : $"sobre la versión {anterior.Numero}")}",
            Status = "Running",
            StartDate = DateTime.UtcNow,
            EndpointUrl = agent.AgentConfig?.EndpointUrl
        };
        try
        {
            _db.StepExecution.Add(exec);
            await _db.SaveChangesAsync(ct);
            return exec;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No se pudo registrar la ejecución de la carta de {CaseCode}.", caso.CaseCode);
            SoltarCambios();
            return null;
        }
    }

    /// <summary>Lo que no se pudo guardar sale del contexto: si no, el próximo SaveChanges lo vuelve a intentar y también falla.</summary>
    private void SoltarCambios()
    {
        foreach (var e in _db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
            e.State = EntityState.Detached;
    }

    /// <summary>Los datos del afiliado para la carta: quién es el titular, el paciente y las fechas que cuentan.</summary>
    private static string TextoFichaParaCarta(FichaAfiliado? f)
    {
        if (f == null) return "- No hay ficha del afiliado resuelta de Armonix: pide los datos que falten.";
        var sb = new StringBuilder();
        sb.AppendLine($"- Titular del contrato (a quien va dirigida la carta): {f.TitularNombre ?? "[XX]"}");
        if (f.PacientePorIdentificar) sb.AppendLine("- Paciente: el sobre no lo identifica y el auditor no lo eligió. Pregunta quién es.");
        else
        {
            var titular = EsElTitular(f);
            sb.AppendLine($"- Paciente: {f.PacienteNombre}{(titular ? " (es el titular)" : $" ({f.PacienteRelacion ?? "dependiente"} del titular)")}");
            if (f.PacienteEsBeneficiario == false) sb.AppendLine("- ALERTA: el paciente NO es beneficiario de este contrato en Armonix.");
        }
        sb.AppendLine($"- {f.Producto} · {f.Region} · plan {Plan(f)} · contrato N.° {f.NumeroContrato} · {(f.ContratoVigente == true ? "vigente" : "no vigente")}");
        sb.AppendLine($"- Inicio del contrato: {CartaCliente.Fecha(f.FechaInicio) ?? "sin dato"} · inclusión del paciente en el contrato: {CartaCliente.Fecha(f.PacienteDesde) ?? "sin dato"}"
                      + (string.IsNullOrWhiteSpace(f.PacienteHasta) ? "" : $" · excluido desde {CartaCliente.Fecha(f.PacienteHasta)}"));
        sb.Append(TextoCarencias(f));
        sb.AppendLine(ReglasPreexistencias.TextoParaModelo(f.Preexistencias)
                      ?? (f.PacientePreexistencias.Count > 0 ? $"- Preexistencias del paciente: {string.Join(", ", f.PacientePreexistencias)}"
                                                             : "- El paciente no tiene preexistencias registradas en Armonix."));
        return sb.ToString();
    }

    /// <summary>Las revisiones del dictamen vigente: el veredicto de cada persona y lo que corrigió, sección por sección.</summary>
    private static string? TextoRevisionParaCarta(CalidadCaso? cal)
    {
        var revs = cal?.DeLaVigente.ToList();
        if (revs == null || revs.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var r in revs.OrderByDescending(r => r.Modificado ?? r.FechaHora))
        {
            sb.AppendLine($"- {r.Nombre ?? r.Usuario}{(r.EsSupervisor ? " (supervisor)" : "")}: veredicto {r.Veredicto}{(r.Discrepa ? ", distinto del dictamen" : ", igual al dictamen")}."
                          + (string.IsNullOrWhiteSpace(r.Comentario) ? "" : $" Comentario: {r.Comentario.Trim()}"));
            foreach (var s in r.Secciones.Where(s => !s.Acuerdo || !string.IsNullOrWhiteSpace(s.Correccion)))
            {
                var motivos = CatalogoRevision.Codigos(s.Motivos).Select(CatalogoRevision.NombreMotivo).ToList();
                sb.AppendLine($"  · {s.Seccion}: {(s.Acuerdo ? "de acuerdo" : "en desacuerdo")}"
                              + (motivos.Count > 0 ? $" ({string.Join(", ", motivos)})" : "")
                              + (string.IsNullOrWhiteSpace(s.Correccion) ? "" : $" — lo correcto: {s.Correccion.Trim()}"));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Lo que el paciente ya reclamó con el diagnóstico del sobre antes de entrar al contrato del caso: todas las fichas de su
    /// documento y todos sus contratos, sin el límite de 12 meses del historial. Es la evidencia de la regla 23 (contrato anterior
    /// sin continuidad). El diagnóstico sale de los documentos, de lo que declaró el afiliado y del dictamen. Null si no hay.
    /// </summary>
    private async Task<string?> TextoAntecedentesParaCartaAsync(ProcessCase caso, FichaAfiliado? ficha, AuditoriaCasoDto d, CancellationToken ct)
    {
        if (_historial == null || ficha?.PacienteNumero is not int persona) return null;
        var antes = RecorridoContratosService.FechaDe(ficha.PacienteDesde) ?? RecorridoContratosService.FechaDe(ficha.FechaInicio);
        if (antes == null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var numeroSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
            var cie = app_ocr_ai_models.Services.Sobres.HistorialPacienteService.Cie10DeTextos(caso.DataFile.Select(f => f.Text)
                          .Append("diagnóstico " + d.DatosCaso?.Diagnostico))
                .Union(await _vinculo.DiagnosticosDeclaradosAsync(numeroSobre, cts.Token)).Distinct().ToList();
            if (cie.Count == 0) return null;
            var fichas = _recorrido == null ? new HashSet<int> { persona } : await _recorrido.FichasDeLaMismaCedulaAsync(persona, cts.Token);
            var lista = await _historial.AntecedentesAsync(fichas, cie, antes.Value, cts.Token);
            int.TryParse(new string((ficha.NumeroContrato ?? "").Where(char.IsDigit).ToArray()), out var contrato);
            return app_ocr_ai_models.Services.Sobres.HistorialPacienteService.TextoAntecedentes(lista, cie, antes.Value, contrato);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se leyeron los antecedentes del paciente para la carta de {CaseCode}.", caso.CaseCode);
            return null;
        }
    }

    /// <summary>Los contratos de salud del paciente (para el contrato anterior y la continuidad). Null si no se pudieron leer.</summary>
    private async Task<string?> TextoContratosParaCartaAsync(ProcessCase caso, FichaAfiliado? ficha, CancellationToken ct)
    {
        if (_recorrido == null || ficha?.PacienteNumero is not int persona) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            int.TryParse(new string((ficha.NumeroContrato ?? "").Where(char.IsDigit).ToArray()), out var numero);
            var r = await _recorrido.DeLaPersonaAsync(persona, FechaAtencionDelCaso(caso), (ficha.Region ?? "", ficha.Producto ?? "", numero), cts.Token, completo: false);
            return CartaCliente.TextoContratos(r);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se leyeron los contratos del paciente para la carta de {CaseCode}.", caso.CaseCode);
            return null;
        }
    }
}
