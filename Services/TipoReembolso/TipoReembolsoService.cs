using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_tramites.Models.ViewModel;
using app_tramites.Services.Ai;
using app_tramites.Services.Zendesk;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Clasificador de tipo de reembolso: lee el sobre, su ticket y su OCR, corre el embudo (reglas → OCR → IA) y guarda la evaluación.
//   · El sobre sale de bdd_MessageBroker.dbo.Sobre (SOLO LECTURA, NOLOCK): monto, categorías que marcó el cliente,
//     diagnósticos, marcas, producto (InformacionCliente) y el número de ticket de Zendesk.
//   · El ticket se LEE (GET) para saber qué tipo le puso el agente; Nexus no escribe en Zendesk.
//   · Todo sobre pasa por sus documentos antes de decidir (Néstor, 6-dic-2026: no se confía solo en lo que llena el
//     cliente en el App). El texto es el del caso en Nexus (DataFile.Text) si el sobre está cargado; si no, el que leyó
//     el propio clasificador (TipoReembolsoDocumento): TODOS los adjuntos de su ticket en Zendesk, pasados por Document
//     Intelligence. La corrida lee solo los que faltan; Recalificar vuelve a leerlos todos.
//   · Lo evaluado no se vuelve a evaluar, salvo que alguien lo pida (Recalificar, Relanzar). Lo que falla queda en
//     TipoReembolsoError con su paso y sus intentos: la corrida lo reintenta hasta 3 veces y después espera a una persona.
//   · Lo que no deciden las reglas ni las fechas del OCR va a la IA (IaTipoReembolso), si se pidió.
//   · ¿Ya se evaluó? Hay una evaluación vigente con la misma huella (mismos datos de entrada, misma versión de
//     reglas y de motor): se devuelve esa y no se vuelve a evaluar. Si algo cambió, se guarda una versión nueva y la
//     anterior queda como historia.
// =============================================================================

public sealed class OpcionesEvaluacion
{
    /// <summary>Leer los documentos del sobre si todavía no se leyeron (adjuntos del ticket en Zendesk + Document Intelligence).</summary>
    public bool LeerOcr { get; init; }
    /// <summary>Si tampoco deciden las fechas del OCR, preguntarle a la IA.</summary>
    public bool UsarIa { get; init; }
    /// <summary>El lote ya trae el tipo del ticket (de la vista o del CSV): no se vuelve a pedir a Zendesk.</summary>
    public bool ZendeskConocido { get; init; }
    public string? CategoriaZendesk { get; init; }
    /// <summary>El ticket que trae la corrida (de la vista o del CSV), por si el broker todavía no lo tiene anotado.</summary>
    public long? Ticket { get; init; }
    /// <summary>Evaluar de nuevo aunque ya esté evaluado o espere a una persona (Recalificar, Relanzar).</summary>
    public bool Forzar { get; init; }
    /// <summary>Recalificar: volver a pasar TODOS los adjuntos del ticket por el OCR, también los ya leídos (Néstor, 7-dic-2026).</summary>
    public bool ReleerDocumentos { get; init; }
    /// <summary>Una persona decide clasificar aunque algún documento no se haya podido leer (bandeja «Con error»).</summary>
    public bool SinLosQueFallaron { get; init; }
    /// <summary>La corrida que evalúa el sobre (para la bitácora).</summary>
    public int? LoteId { get; init; }
    /// <summary>Cuándo se creó el ticket en Zendesk (lo trae la bandeja), en UTC.</summary>
    public DateTime? TicketCreado { get; init; }
}

/// <summary>La evaluación y lo que costó: para contar en la corrida qué hizo.</summary>
public sealed class ResultadoEvaluacion
{
    public TipoReembolsoEvaluacion? Evaluacion { get; set; }
    /// <summary>Ya estaba evaluado con los mismos datos: se devolvió la vigente.</summary>
    public bool SinCambio { get; set; }
    public int OcrLeidos { get; set; }
    public bool IaLlamada { get; set; }
    public int IaTokensEntrada { get; set; }
    public int IaTokensSalida { get; set; }
    /// <summary>Si algo falló: en qué paso (<see cref="PasosError"/>) y por qué. El sobre no cuenta como evaluado.</summary>
    public string? ErrorPaso { get; set; }
    public string? ErrorMensaje { get; set; }
    /// <summary>Falló las veces que se reintenta solo: no se tocó, espera a una persona.</summary>
    public bool EsperaPersona { get; set; }
}

public sealed class TipoReembolsoService
{
    private readonly ApplicationDbContext _db;
    private readonly OCRDbContext _ocr;
    private readonly IConfiguration _config;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TipoReembolsoService> _log;
    private readonly IServiceScopeFactory _scopes;
    private readonly AiCompletionServiceFactory _ia;
    private readonly EnviosZendeskTipo _envios;

    private const string ClaveConfig = "tipo-reembolso:config";
    private static readonly TimeSpan VidaConfig = TimeSpan.FromMinutes(5);
    public static readonly string[] Origenes = { "AL_ABRIR", "RECALIFICAR", "LOTE", "AUTOMATICO" };

    // Códigos de CategoriaReembolso del broker (mismo mapa que modelo2.CATM).
    private static readonly Dictionary<string, string> CategoriaBroker = new()
    {
        ["1"] = "CON_MED", ["2"] = "MED", ["3"] = "LAB_CLI", ["4"] = "TER", ["5"] = "PRO", ["6"] = "ATE_HOS", ["7"] = "LAB_IMA", ["11"] = "BEN_ADI",
    };
    private static readonly Regex RxDx = new(@"\b([A-Z]\d{2})\d?\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public TipoReembolsoService(ApplicationDbContext db, OCRDbContext ocr, IConfiguration config, ParametrosZendesk zendesk,
                                IHttpClientFactory http, IMemoryCache cache, ILogger<TipoReembolsoService> log,
                                IServiceScopeFactory scopes, AiCompletionServiceFactory ia, EnviosZendeskTipo envios)
    {
        _db = db; _ocr = ocr; _config = config; _zendesk = zendesk; _http = http; _cache = cache; _log = log; _scopes = scopes; _ia = ia;
        _envios = envios;
    }

    // ------------------------------------------------------------------ evaluar

    /// <summary>
    /// Qué hacer con un sobre (Néstor, 6-dic-2026: lo evaluado no se vuelve a evaluar, salvo que alguien lo pida):
    ///   · Recalificar o Relanzar (Forzar): siempre se evalúa de nuevo.
    ///   · Al abrir el sobre (sin leer documentos): se muestra la evaluación que haya.
    ///   · Con un error pendiente: se reintenta hasta <see cref="PasosError.MaxIntentos"/> veces; después espera a una persona.
    ///   · Con su evaluación terminada (pasó por sus documentos, etapa «O»): no se toca.
    ///   · Si no: se evalúa, o se completa una que se hizo sin documentos.
    /// </summary>
    public static QueHacerConElSobre QueHacer(OpcionesEvaluacion op, string? etapasVigente, int? intentosError)
    {
        if (op.Forzar) return QueHacerConElSobre.Evaluar;
        if (!op.LeerOcr) return etapasVigente != null ? QueHacerConElSobre.YaEvaluado : QueHacerConElSobre.Evaluar;
        if (intentosError is int n)
            return n >= PasosError.MaxIntentos ? QueHacerConElSobre.EsperaPersona : QueHacerConElSobre.Evaluar;
        return etapasVigente != null && etapasVigente.Contains('O') ? QueHacerConElSobre.YaEvaluado : QueHacerConElSobre.Evaluar;
    }

    /// <summary>
    /// Los adjuntos del ticket que hay que leer:
    ///   · Recalificar: todos, también los ya leídos (Néstor, 7-dic-2026).
    ///   · Relanzar: los que nunca se leyeron y todos los que fallaron, lleven los intentos que lleven.
    ///   · La corrida: los que nunca se leyeron y los que fallaron menos de <see cref="PasosError.MaxIntentos"/> veces. Uno
    ///     que se leyó bien no se vuelve a leer, aunque haya salido sin texto.
    /// </summary>
    public static List<BandejaZendesk.AdjuntoTicket> PorLeer(IReadOnlyList<BandejaZendesk.AdjuntoTicket> adjuntos,
                                                            IReadOnlyList<DocumentoGuardado> guardados, OpcionesEvaluacion op) =>
        op.ReleerDocumentos ? adjuntos.ToList()
        : adjuntos.Where(a => guardados.FirstOrDefault(g => g.AdjuntoId == a.Id) is not { } g
                              || (g.Error != null && (op.Forzar || g.Intentos < PasosError.MaxIntentos))).ToList();

    /// <summary>Evalúa con lo que ya hay (reglas + OCR del caso o el ya leído), sin leer OCR nuevo ni llamar a la IA.</summary>
    public async Task<TipoReembolsoEvaluacion?> EvaluarAsync(string numeroSobre, Guid? caseCode, string origen, string usuario,
                                                            bool forzar = false, CancellationToken ct = default)
        => (await EvaluarConDetalleAsync(numeroSobre, caseCode, origen, usuario, new OpcionesEvaluacion { Forzar = forzar }, ct)).Evaluacion;

    /// <summary>
    /// El embudo completo:
    ///   1. ¿Ya evaluado? Lo evaluado no se vuelve a evaluar, salvo Recalificar o Relanzar (ver <see cref="QueHacer"/>).
    ///   2. Documentos: todos los adjuntos de su ticket en Zendesk, leídos con Document Intelligence (ver <see cref="PorLeer"/>) y
    ///      guardado en TipoReembolsoDocumento (si el sobre está cargado como caso en Auditoría, el texto del caso). Si alguno
    ///      no se puede leer, el sobre queda con error y no se decide sin él.
    ///   3. Un análisis por tipo con lo que muestran los documentos (paso 3, ver <see cref="AnalisisPorTipo"/>): decide el único
    ///      tipo confirmado. Lo que llenó el cliente en el App no decide: se compara con los documentos y se guarda.
    ///   4. Si sigue sin decidir: la IA (paso 4), que decide solo si llega a la confianza mínima.
    /// Lo que falla queda en TipoReembolsoError (paso, mensaje, intentos), y el sobre no cuenta como evaluado.
    /// </summary>
    public async Task<ResultadoEvaluacion> EvaluarConDetalleAsync(string numeroSobre, Guid? caseCode, string origen, string usuario,
                                                                 OpcionesEvaluacion op, CancellationToken ct = default)
    {
        var res = new ResultadoEvaluacion();
        numeroSobre = (numeroSobre ?? "").Trim().ToUpperInvariant();
        if (numeroSobre.Length == 0) return res;
        if (!Origenes.Contains(origen)) throw new ArgumentException("Origen no válido.", nameof(origen));

        // 1 · ¿Ya evaluado? Se decide antes de tocar el broker, Zendesk, el OCR o la IA.
        var vigente = await VigenteAsync(numeroSobre, ct);
        var error = await _db.Set<TipoReembolsoError>().AsNoTracking().FirstOrDefaultAsync(e => e.NumeroSobre == numeroSobre, ct);
        switch (QueHacer(op, vigente?.Etapas, error?.Intentos))
        {
            case QueHacerConElSobre.YaEvaluado:
                res.Evaluacion = vigente; res.SinCambio = true;
                return res;
            case QueHacerConElSobre.EsperaPersona:
                res.Evaluacion = vigente; res.EsperaPersona = true; res.ErrorPaso = error!.Paso;
                res.ErrorMensaje = $"Falló {error.Intentos} veces; espera a que una persona lo relance. {error.Mensaje}";
                return res;
        }
        // Desde aquí cada paso queda en la bitácora con su hora de inicio y de fin. Se guarda al final, salga bien o no.
        var b = new Bitacora { NumeroSobre = numeroSobre, LoteId = op.LoteId, Usuario = usuario };
        try { return await EvaluarConBitacoraAsync(res, numeroSobre, caseCode, origen, usuario, op, vigente, b, ct); }
        finally { await GuardarPasosAsync(_scopes, b.Pasos, _log, ct, b.EvaluacionId); }
    }

    private async Task<ResultadoEvaluacion> EvaluarConBitacoraAsync(ResultadoEvaluacion res, string numeroSobre, Guid? caseCode, string origen,
                                                                    string usuario, OpcionesEvaluacion op, TipoReembolsoEvaluacion? vigente,
                                                                    Bitacora b, CancellationToken ct)
    {
        // Solo las evaluaciones de verdad (corridas, Recalificar, Relanzar) anotan errores; abrir un sobre no.
        var anotar = op.LeerOcr;
        if (op.TicketCreado is DateTime creado)
            b.Anotar(PasosBitacora.Ticket, creado, creado, op.Ticket is long t0 ? $"Ticket {t0}" : null, "Se creó el ticket en Zendesk");

        var pSobre = b.Abrir(PasosBitacora.Sobre, "Message Broker");
        (DatosSobreTipo Datos, long? Ticket)? leido;
        try { leido = await LeerSobreAsync(numeroSobre, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "No se pudo leer el sobre {Sobre} del broker.", numeroSobre);
            Bitacora.Cerrar(pSobre, "No se pudo leer: " + ex.Message);
            return await FallaAsync(res, numeroSobre, vigente?.TicketZendesk, PasosError.Sobre,
                                    "No se pudo leer el sobre del broker: " + ex.Message, usuario, anotar, ct);
        }
        if (leido is null)
        {
            Bitacora.Cerrar(pSobre, "El sobre no está en el broker.");
            return await FallaAsync(res, numeroSobre, vigente?.TicketZendesk, PasosError.Sobre, "El sobre no está en el broker.", usuario, anotar, ct);
        }
        var (datos, ticket) = leido.Value;
        Bitacora.Cerrar(pSobre, ticket is long tkb ? $"Leído; ticket {tkb}" : "Leído; el broker todavía no tiene su ticket");
        ticket ??= op.Ticket;
        caseCode ??= vigente?.CaseCode;
        var (docs, delCaso) = await DocumentosDelSobreAsync(numeroSobre, caseCode, ct);
        datos.Documentos = docs;
        bool HayTexto() => datos.Documentos.Any(d => !string.IsNullOrWhiteSpace(d.Texto));

        // 2 · Documentos: todos los adjuntos del ticket (el caso de Auditoría ya trae su texto).
        string? faltan = null;
        if (delCaso)
        {
            var ahora = DateTime.UtcNow;
            b.Anotar(PasosBitacora.Documento, ahora, ahora, "Caso de Auditoría", $"{docs.Count} documento(s) con el texto ya leído del caso");
        }
        if (op.LeerOcr && !delCaso)
        {
            var lectura = await LeerDocumentosAsync(numeroSobre, ticket, usuario, op, b, ct);
            res.OcrLeidos = lectura.Leidos;
            if (lectura.Paso != null)
            {
                if (lectura.Paso != PasosError.Documento || !op.SinLosQueFallaron)
                    return await FallaAsync(res, numeroSobre, ticket, lectura.Paso, lectura.Mensaje!, usuario, anotar, ct);
                faltan = lectura.Mensaje;
            }
            datos.Documentos = (await DocumentosDelSobreAsync(numeroSobre, caseCode, ct)).Docs;
        }

        var cfg = await ConfiguracionAsync(ct);
        var huella = MotorTipoReembolso.Huella(datos, cfg.VersionReglas);

        // 3 · Lo que muestran los documentos, tipo por tipo. «O» = esta evaluación pasó por los adjuntos del ticket (los traiga o no).
        var etapas = "R" + (op.LeerOcr || delCaso ? "O" : "");
        var inicioTipos = DateTime.UtcNow;
        var motor = MotorTipoReembolso.Evaluar(datos, cfg);
        AnotarTipos(b, motor, cfg, inicioTipos, DateTime.UtcNow);
        var algunoConIa = cfg.Tipos.Values.Any(t => t.Ia);

        // 4 · IA
        string? iaModelo = null; int? iaPromptVersion = null;
        if (motor.Categoria is null && !(op.UsarIa && algunoConIa))
        {
            var ahora = DateTime.UtcNow;
            b.Anotar(PasosBitacora.Ia, ahora, ahora, null, !op.UsarIa ? "No se le preguntó: la IA está apagada en esta evaluación"
                                                                     : "No se le preguntó: ningún tipo decide con IA");
        }
        if (motor.Categoria is null && op.UsarIa && algunoConIa)
        {
            etapas += "I";
            if (!HayTexto())
            {
                motor.Explicacion += " No se le preguntó a la IA: no hay texto que leer.";
                var ahora = DateTime.UtcNow;
                b.Anotar(PasosBitacora.Ia, ahora, ahora, null, "No se le preguntó: no hay texto que leer");
            }
            else
            {
                var pIa = b.Abrir(PasosBitacora.Ia);
                var ll = await PreguntarIaAsync(datos, motor, cfg, ct);
                AnotarIa(pIa, ll, cfg);
                var (ev, modelo, tin, tout) = (ll.Ev, ll.Modelo, ll.TokIn, ll.TokOut);
                res.IaLlamada = modelo != null; res.IaTokensEntrada = tin; res.IaTokensSalida = tout; iaModelo = modelo;
                iaPromptVersion = ll.PromptVersion;
                motor.Evidencia.Ia = ev;
                if (ev.Error == null)
                {
                    var tipoIa = cfg.Tipo(ev.Categoria);
                    motor.Evidencia.Votos.Add(new VotoRegla(ReglaFija.Ia, ev.Categoria ?? IaTipoReembolso.Ninguna, ev.Confianza, ev.Decidio,
                        ev.Decidio ? null : tipoIa is null ? "no dice un tipo" : $"tiene {ev.Confianza:P0} y el mínimo del tipo es {tipoIa.ConfianzaMinima:P0}",
                        "4 IA", ev.Razon ?? ""));
                }
                if (ev.Decidio)
                {
                    motor.Categoria = ev.Categoria; motor.Paso = "4 IA"; motor.Confianza = ev.Confianza; motor.Regla = ReglaFija.Ia;
                    motor.Explicacion = $"{ev.Razon} (IA, confianza {ev.Confianza:P0}).";
                }
                else if (ev.Error != null) motor.Explicacion += $" La IA no respondió: {ev.Error}";
                if (ev.Error == null && ev.NoEntraron.Count > 0)
                    motor.Explicacion += $" A la IA no le entraron completos {ev.NoEntraron.Count} documento(s) por el tope de caracteres.";
                else if (ev.Decidio || ev.Error != null) { }
                else if (ev.Categoria is { } sug && sug != IaTipoReembolso.Ninguna)
                    motor.Explicacion += $" La IA sugiere {cfg.NombreCategoria.GetValueOrDefault(sug, sug)} con {ev.Confianza:P0} de confianza: no alcanza para decidir.";
                else motor.Explicacion += " La IA tampoco puede decidir con lo que hay.";
            }
        }

        if (faltan != null) motor.Explicacion += $" Se clasificó sin los documentos que no se pudieron leer: {faltan}.";
        MotorTipoReembolso.Sugerir(motor, cfg);
        var zd = op.ZendeskConocido ? op.CategoriaZendesk : ticket is long tk ? await CategoriaZendeskAsync(tk, ct) : null;
        var nueva = new TipoReembolsoEvaluacion
        {
            NumeroSobre = numeroSobre, CaseCode = caseCode, TicketZendesk = ticket,
            Numero = (await _db.Set<TipoReembolsoEvaluacion>().Where(e => e.NumeroSobre == numeroSobre).MaxAsync(e => (int?)e.Numero, ct) ?? 0) + 1,
            Vigente = true, Categoria = motor.Categoria, Paso = motor.Paso, Explicacion = Cortar(motor.Explicacion, 600),
            EvidenciaJson = MotorTipoReembolso.EvidenciaJson(motor.Evidencia), Huella = huella,
            VersionReglas = cfg.VersionReglas, VersionMotor = MotorTipoReembolso.VersionMotor, Origen = origen,
            CategoriaZendesk = zd, EvaluadoPor = usuario, FechaHora = DateTime.UtcNow,
            Etapas = etapas, DocumentosOcr = datos.Documentos.Count(d => !string.IsNullOrWhiteSpace(d.Texto)),
            IaModelo = Cortar(iaModelo, 80), IaConfianza = motor.Evidencia.Ia?.Confianza,
            IaTokensEntrada = res.IaLlamada ? res.IaTokensEntrada : null, IaTokensSalida = res.IaLlamada ? res.IaTokensSalida : null,
            IaPromptVersion = res.IaLlamada ? iaPromptVersion : null,
            Confianza = motor.Confianza, Regla = Cortar(motor.Regla, 60), Sugerencia = motor.Sugerencia,
        };
        if (motor.Evidencia.Comparacion is { } k)
        {
            nueva.AtencionApp = k.AtencionApp; nueva.AtencionDocumentos = k.AtencionDocumentos;
            nueva.ValorApp = k.ValorApp; nueva.ValorDocumentos = k.ValorDocumentos;
            nueva.DxApp = Cortar(k.DxApp.Count == 0 ? null : string.Join(",", k.DxApp), 200);
            nueva.DxDocumentos = Cortar(k.DxDocumentos.Count == 0 ? null : string.Join(",", k.DxDocumentos), 200);
            nueva.DxCoincide = k.DxCoincide;
        }
        var pDecision = b.Abrir(PasosBitacora.Decision, motor.Paso);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (vigente != null)
                await _db.Set<TipoReembolsoEvaluacion>().Where(e => e.NumeroSobre == numeroSobre && e.Vigente)
                         .ExecuteUpdateAsync(u => u.SetProperty(e => e.Vigente, false), ct);
            _db.Add(nueva);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            res.Evaluacion = nueva;
            b.EvaluacionId = nueva.Id;
            Bitacora.Cerrar(pDecision, nueva.Categoria is { } decidido ? cfg.NombreCategoria.GetValueOrDefault(decidido, decidido) : "Para revisión: lo decide una persona");
            // Lo que Nexus decide solo va a Zendesk solo si ZD_ESCRIBIR_NEXUS está prendido (y la escritura también).
            if (nueva.Categoria != null && nueva.Categoria == nueva.CategoriaZendesk)
            {
                var ahora = DateTime.UtcNow;
                b.Anotar(PasosBitacora.Zendesk, ahora, ahora, $"Ticket {nueva.TicketZendesk}", "Zendesk ya tiene ese tipo: no se manda nada");
            }
            else if (nueva.Categoria != null)
            {
                var pZd = b.Abrir(PasosBitacora.Zendesk, nueva.TicketZendesk is long tz ? $"Ticket {tz}" : "Sin ticket");
                var envio = await _envios.EncolarAsync(numeroSobre, nueva.TicketZendesk, nueva.Categoria, EnviosZendeskTipo.OrigenNexus, nueva.Id, null, usuario, ct);
                Bitacora.Cerrar(pZd, envio is null ? await PorQueNoVaAZendeskAsync(ct)
                    : envio.Estado == EstadoEnvio.Omitido ? "No se manda: " + envio.Motivo
                    : "Anotado para escribir en Zendesk; el envío y cada intento quedan en «Envíos a Zendesk»");
            }
            // Si la IA falló, queda anotado para preguntarle de nuevo; si todo terminó bien, se borra el error pendiente.
            if (motor.Evidencia.Ia?.Error is string iaError)
                await FallaAsync(res, numeroSobre, ticket, PasosError.Ia, "La IA no respondió: " + iaError, usuario, anotar, ct);
            else if (anotar) await BorrarErrorAsync(numeroSobre, ct);
        }
        catch (DbUpdateException ex)
        {
            // Dos procesos evaluaron el mismo sobre a la vez: gana el que guardó primero.
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            _log.LogInformation(ex, "Evaluación concurrente del sobre {Sobre}; se usa la que ya quedó vigente.", numeroSobre);
            res.Evaluacion = await VigenteAsync(numeroSobre, ct);
            Bitacora.Cerrar(pDecision, "Otro proceso evaluó el sobre al mismo tiempo: quedó su evaluación");
        }
        return res;
    }

    // ------------------------------------------------------------------ bitácora

    /// <summary>
    /// Un paso por tipo, con su resultado y lo principal que lo explica. Los seis tipos se analizan juntos en un solo
    /// cálculo (HH necesita a Hospital del día): por eso todos llevan la misma hora de inicio y de fin.
    /// </summary>
    public static void AnotarTipos(Bitacora b, ResultadoTipo motor, ConfiguracionTipoReembolso cfg, DateTime inicio, DateTime fin)
    {
        foreach (var a in motor.Evidencia.Analisis)
            b.Anotar(PasosBitacora.Tipo, inicio, fin,
                     cfg.NombreCategoria.GetValueOrDefault(a.Tipo, a.Tipo) + (cfg.Activo(a.Tipo) ? "" : " (apagado: no se elige)"), ResumenAnalisis(a));
        if (motor.Evidencia.Analisis.Count == 0) b.Anotar(PasosBitacora.Tipo, inicio, fin, "Todos los tipos", motor.Explicacion);
    }

    /// <summary>«Confirmado: Ingreso y alta el mismo día; …», «Probable: falta Una factura…», «Descartado: Hay una noche».</summary>
    public static string ResumenAnalisis(AnalisisTipo a)
    {
        var porque = a.Resultado switch
        {
            ResultadoAnalisis.Confirmado => string.Join("; ", a.Encontrado.Select(h => h.Que)),
            ResultadoAnalisis.Probable => a.NoEncontrado.Count > 0 ? "falta " + string.Join("; ", a.NoEncontrado) : string.Join("; ", a.Encontrado.Select(h => h.Que)),
            _ => a.EnContra.Count > 0 ? string.Join("; ", a.EnContra.Select(h => h.Que)) : a.NoEncontrado.Count > 0 ? "falta " + string.Join("; ", a.NoEncontrado) : "",
        };
        return ResultadoAnalisis.Nombre(a.Resultado) + (porque.Length > 0 ? ": " + porque : "");
    }

    /// <summary>Lo que se le mandó a la IA, lo que contestó completo, el modelo, el prompt y los tokens.</summary>
    public static void AnotarIa(TipoReembolsoPaso p, LlamadaIa ll, ConfiguracionTipoReembolso cfg)
    {
        var es = System.Globalization.CultureInfo.GetCultureInfo("es-EC");
        p.Detalle = Bitacora.Cortar(string.Join(", ", new[]
        {
            ll.Modelo, ll.PromptVersion is int v ? $"prompt v{v}" : null,
            ll.TokIn > 0 ? $"{ll.TokIn.ToString("N0", es)} tokens de entrada y {ll.TokOut.ToString("N0", es)} de salida" : null,
        }.Where(x => x != null)), 300);
        p.Enviado = string.IsNullOrEmpty(ll.Mensaje) ? null : ll.Sistema + "\n\n----- mensaje -----\n\n" + ll.Mensaje;
        p.Respuesta = ll.Respuesta;
        var ev = ll.Ev;
        string N(string? c) => c == null ? "ningún tipo" : c == IaTipoReembolso.Ninguna ? "ningún tipo" : cfg.NombreCategoria.GetValueOrDefault(c, c);
        Bitacora.Cerrar(p, ev.Error != null ? "No respondió: " + ev.Error
            : $"Dice {N(ev.Categoria)} con {ev.Confianza.ToString("P0", es)}: " + (ev.Decidio ? "decide" : "no alcanza para decidir"));
    }

    private async Task<string> PorQueNoVaAZendeskAsync(CancellationToken ct)
    {
        var c = await _envios.ConfigAsync(ct);
        return !c.Escribir ? "No se manda: la escritura en Zendesk está apagada"
             : !c.Nexus ? "No se manda: está apagado escribir en Zendesk lo que decide Nexus"
             : "No se manda: el tipo no tiene su valor de Zendesk configurado";
    }

    /// <summary>Guarda los pasos en su propio scope. Nunca lanza: si la bitácora falla, la evaluación sigue igual.</summary>
    public static async Task GuardarPasosAsync(IServiceScopeFactory scopes, IReadOnlyCollection<TipoReembolsoPaso> pasos, ILogger log,
                                               CancellationToken ct, long? evaluacionId = null)
    {
        if (pasos.Count == 0) return;
        try
        {
            foreach (var p in pasos) p.EvaluacionId ??= evaluacionId;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AddRange(pasos);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "No se pudo guardar la bitácora ({N} pasos) de {Sobre}.", pasos.Count, pasos.First().NumeroSobre ?? $"la corrida {pasos.First().LoteId}");
        }
    }

    /// <summary>
    /// Texto del sobre: el de su caso en Auditoría si está cargado; si no, lo que ya leyó el clasificador (incluida la
    /// constancia de «sin documentos», para no volver a buscar en M-Files en cada corrida).
    /// </summary>
    private async Task<List<(string Nombre, string Texto)>> DocumentosAsync(string numeroSobre, Guid? caseCode, CancellationToken ct) =>
        (await DocumentosDelSobreAsync(numeroSobre, caseCode, ct)).Docs;

    /// <summary>
    /// Como <see cref="DocumentosAsync"/>, diciendo si el texto es el del caso de Auditoría. Las filas viejas (leídas de
    /// M-Files, sin número de adjunto) se usan solo mientras el sobre no tenga ninguna leída de su ticket.
    /// </summary>
    private async Task<(List<(string Nombre, string Texto)> Docs, bool DelCaso)> DocumentosDelSobreAsync(string numeroSobre, Guid? caseCode,
                                                                                                         CancellationToken ct)
    {
        if (caseCode is Guid cc)
        {
            var delCaso = await _ocr.DataFile.AsNoTracking().Where(d => d.CaseCode == cc)
                                .Select(d => new { d.Id, d.OriginalName, d.Text }).ToListAsync(ct);
            if (delCaso.Count > 0) return (delCaso.Select(d => ($"{d.Id} · {d.OriginalName}", d.Text ?? "")).ToList(), true);
        }
        var filas = await _db.Set<TipoReembolsoDocumento>().AsNoTracking().Where(d => d.NumeroSobre == numeroSobre)
                             .Select(d => new { d.Nombre, d.Texto, d.AdjuntoId }).ToListAsync(ct);
        if (filas.Any(f => f.AdjuntoId != null)) filas = filas.Where(f => f.AdjuntoId != null).ToList();
        return (filas.Select(d => (d.Nombre, d.Texto ?? "")).ToList(), false);
    }

    /// <summary>
    /// Lee los documentos del sobre: TODOS los adjuntos de su ticket en Zendesk (de todos los comentarios) que todavía no
    /// se leyeron o que fallaron (ver <see cref="PorLeer"/>), 4 a la vez, con Document Intelligence (una factura XML se lee
    /// como dato), y guarda el texto en TipoReembolsoDocumento. Devuelve cuántos trajeron texto y, si algo falló, en qué
    /// paso y por qué: sin ticket o con Zendesk caído, «adjuntos»; si algún documento del ticket sigue sin poderse leer,
    /// «documento».
    /// </summary>
    private async Task<(int Leidos, string? Paso, string? Mensaje)> LeerDocumentosAsync(string numeroSobre, long? ticket, string usuario,
                                                                                        OpcionesEvaluacion op, Bitacora b, CancellationToken ct)
    {
        if (ticket is not long tk)
        {
            var ahora0 = DateTime.UtcNow;
            b.Anotar(PasosBitacora.Adjuntos, ahora0, ahora0, null, "El sobre todavía no tiene ticket en Zendesk");
            return (0, PasosError.Adjuntos, "El sobre todavía no tiene ticket en Zendesk.");
        }
        var pAdj = b.Abrir(PasosBitacora.Adjuntos, $"Ticket {tk}");
        List<BandejaZendesk.AdjuntoTicket> adjuntos;
        try
        {
            using var scope = _scopes.CreateScope();
            adjuntos = await scope.ServiceProvider.GetRequiredService<BandejaZendesk>().AdjuntosDelTicketAsync(tk, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "No se pudieron leer los adjuntos del ticket {Ticket} del sobre {Sobre}.", tk, numeroSobre);
            Bitacora.Cerrar(pAdj, "No se pudo traer la lista: " + ex.Message);
            return (0, PasosError.Adjuntos, $"No se pudo traer la lista de adjuntos del ticket {tk}: {ex.Message}");
        }
        var finAdj = DateTime.UtcNow;

        var guardados = await _db.Set<TipoReembolsoDocumento>().Where(d => d.NumeroSobre == numeroSobre).ToListAsync(ct);
        var porLeer = PorLeer(adjuntos, guardados.Where(g => g.AdjuntoId != null)
                                                 .Select(g => new DocumentoGuardado(g.AdjuntoId!.Value, g.Error, g.Intentos)).ToList(), op);
        Bitacora.Cerrar(pAdj, $"{adjuntos.Count} adjunto(s): {porLeer.Count} por leer, {adjuntos.Count - porLeer.Count} ya leído(s) antes", finAdj);

        // 4 a la vez; cada uno con su propio scope: el OCR lee su configuración del DbContext, que no admite dos a la vez.
        var es = System.Globalization.CultureInfo.GetCultureInfo("es-EC");
        using var cupo = new SemaphoreSlim(4);
        var leidos = await Task.WhenAll(porLeer.Select(async a =>
        {
            await cupo.WaitAsync(ct);
            var pDoc = b.Abrir(PasosBitacora.Documento, a.Nombre);
            try
            {
                using var scope = _scopes.CreateScope();
                var bytes = await scope.ServiceProvider.GetRequiredService<BandejaZendesk>().DescargarAdjuntoAsync(a, ct);
                var ocr = await scope.ServiceProvider.GetRequiredService<IOcrIngestService>().ProcessFileDetailedAsync(
                    new OcrFile { FileName = a.Nombre, Content = Convert.ToBase64String(bytes), Extension = a.Extension });
                var texto = ocr.Text ?? "";
                Bitacora.Cerrar(pDoc, string.IsNullOrWhiteSpace(texto) ? "Leído, sin texto" : $"Leído: {texto.Length.ToString("N0", es)} caracteres");
                return (Adjunto: a, Url: (string?)ocr.Url, Texto: texto, Error: (string?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "No se pudo leer el documento {Documento} del sobre {Sobre}.", a.Nombre, numeroSobre);
                Bitacora.Cerrar(pDoc, "No se pudo leer: " + ex.Message);
                return (Adjunto: a, Url: (string?)null, Texto: "", Error: (string?)ex.Message);
            }
            finally { cupo.Release(); }
        }));

        var ahora = DateTime.UtcNow;
        var nombres = new HashSet<string>(guardados.Select(g => g.Nombre), StringComparer.Ordinal);
        foreach (var l in leidos)
        {
            var fila = guardados.FirstOrDefault(g => g.AdjuntoId == l.Adjunto.Id);
            if (fila is null)
            {
                fila = new TipoReembolsoDocumento
                {
                    NumeroSobre = numeroSobre, AdjuntoId = l.Adjunto.Id, Nombre = NombreLibre(l.Adjunto.Nombre, nombres), Intentos = 0,
                };
                _db.Add(fila);
                guardados.Add(fila);
            }
            // Al recalificar, si un documento que ya se había leído bien falla ahora, se queda con lo leído antes: es el mismo
            // archivo, y no se deja al sobre con error por algo que ya se tenía.
            var leidoAntes = fila.Error == null && fila.Texto != null;
            if (l.Error != null && leidoAntes)
            {
                _log.LogWarning("No se pudo volver a leer «{Documento}» del sobre {Sobre}; se queda con lo leído antes. {Error}",
                                fila.Nombre, numeroSobre, l.Error);
                continue;
            }
            fila.Intentos = leidoAntes ? 1 : fila.Intentos + 1;
            fila.Url = Cortar(l.Url, 1000) ?? fila.Url;
            if (l.Error == null) fila.Texto = l.Texto;
            fila.Error = Cortar(l.Error, 400);
            fila.LeidoPor = usuario; fila.FechaHora = ahora;
        }
        if (leidos.Length > 0) await GuardarDocumentosAsync(numeroSobre, ct);

        // Los del ticket que siguen sin poderse leer (ahora o en intentos anteriores): sin ellos no se decide.
        var ids = adjuntos.Select(a => a.Id).ToHashSet();
        var fallan = guardados.Where(g => g.AdjuntoId is long id && ids.Contains(id) && g.Error != null).ToList();
        var conTexto = leidos.Count(l => l.Error == null && !string.IsNullOrWhiteSpace(l.Texto));
        return fallan.Count == 0 ? (conTexto, null, null)
            : (conTexto, PasosError.Documento, "No se pudo leer " + string.Join("; ", fallan.Select(f => $"«{f.Nombre}» ({f.Error})")));
    }

    /// <summary>Un nombre que no esté usado en el sobre: «foto.jpg», «foto (2).jpg»…</summary>
    private static string NombreLibre(string nombre, HashSet<string> usados)
    {
        nombre = Cortar(nombre, 280)!;
        var n = nombre;
        for (var k = 2; !usados.Add(n); k++) n = $"{Path.GetFileNameWithoutExtension(nombre)} ({k}){Path.GetExtension(nombre)}";
        return n;
    }

    /// <summary>Deja el resultado con el error y, si es una evaluación de verdad, lo anota (un intento más).</summary>
    private async Task<ResultadoEvaluacion> FallaAsync(ResultadoEvaluacion res, string numeroSobre, long? ticket, string paso, string mensaje,
                                                       string usuario, bool anotar, CancellationToken ct)
    {
        res.ErrorPaso = paso;
        res.ErrorMensaje = Cortar(mensaje, 400);
        res.Evaluacion ??= await VigenteAsync(numeroSobre, ct);   // la que haya, para mostrarla: no cuenta como terminada
        if (anotar) await RegistrarErrorAsync(numeroSobre, ticket, paso, res.ErrorMensaje!, usuario, ct);
        return res;
    }

    private async Task RegistrarErrorAsync(string numeroSobre, long? ticket, string paso, string mensaje, string usuario, CancellationToken ct)
    {
        var ahora = DateTime.UtcNow;
        try
        {
            var n = await _db.Set<TipoReembolsoError>().Where(e => e.NumeroSobre == numeroSobre).ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Paso, paso).SetProperty(e => e.Mensaje, mensaje).SetProperty(e => e.Intentos, e => e.Intentos + 1)
                .SetProperty(e => e.Ultimo, ahora).SetProperty(e => e.Usuario, usuario).SetProperty(e => e.Ticket, e => ticket ?? e.Ticket), ct);
            if (n == 0)
            {
                _db.Add(new TipoReembolsoError
                {
                    NumeroSobre = numeroSobre, Ticket = ticket, Paso = paso, Mensaje = mensaje, Intentos = 1, Primero = ahora, Ultimo = ahora,
                    Usuario = usuario,
                });
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            _log.LogInformation(ex, "Otro proceso anotó al mismo tiempo el error del sobre {Sobre}.", numeroSobre);
        }
        _log.LogWarning("Sobre {Sobre}: falló al {Paso}: {Mensaje}", numeroSobre, PasosError.Nombre(paso), mensaje);
    }

    private Task BorrarErrorAsync(string numeroSobre, CancellationToken ct) =>
        _db.Set<TipoReembolsoError>().Where(e => e.NumeroSobre == numeroSobre).ExecuteDeleteAsync(ct);

    private async Task GuardarDocumentosAsync(string numeroSobre, CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) { _db.ChangeTracker.Clear(); _log.LogInformation(ex, "Los documentos del sobre {Sobre} ya los guardó otro proceso.", numeroSobre); }
    }

    /// <summary>Lo que se le mandó a la IA y lo que contestó (para el simulador).</summary>
    public sealed record LlamadaIa(EvidenciaIa Ev, string? Modelo, int TokIn, int TokOut, string Sistema, string Mensaje, string? Respuesta, int? PromptVersion);

    /// <summary>
    /// Paso 4. Nunca lanza: un fallo queda en Ev.Error. Con <paramref name="prompt"/> y <paramref name="tipos"/> se prueba un
    /// borrador (simulador); sin ellos va el prompt del agente y los tipos que deciden con IA.
    /// </summary>
    private async Task<LlamadaIa> PreguntarIaAsync(DatosSobreTipo datos, ResultadoTipo motor, ConfiguracionTipoReembolso cfg, CancellationToken ct,
                                                   string? prompt = null, List<ConfiguracionTipoReembolso.TipoEmbudo>? tipos = null, bool llamar = true)
    {
        var permitidos = tipos ?? cfg.Tipos.Values.Where(t => t.Ia).ToList();
        string sistema = "", mensaje = ""; int? version = null; var noEntraron = new List<string>();
        try
        {
            var agente = await _ocr.Agent.AsNoTracking().Where(a => a.Code == IaTipoReembolso.AgenteCode && a.IsActive)
                                   .Select(a => new { a.ConfigCode, a.ModelId, a.MaxTokens, a.SystemPrompt }).FirstOrDefaultAsync(ct);
            var texto = prompt ?? agente?.SystemPrompt;
            sistema = IaTipoReembolso.Prompt(texto, permitidos);
            var armado = IaTipoReembolso.ArmarMensajeConAviso(datos, motor, cfg, cfg.IaMaxCaracteres, permitidos);
            mensaje = armado.Texto; noEntraron = armado.NoEntraron;
            version = await VersionDeTextoAsync(string.IsNullOrWhiteSpace(texto) ? IaTipoReembolso.PromptPorDefecto : texto!, ct);
            if (!llamar) return new LlamadaIa(new EvidenciaIa(), null, 0, 0, sistema, mensaje, null, version);
            var opai = await _ocr.OPAIConfiguration.AsNoTracking()
                                 .FirstOrDefaultAsync(c => c.IsActive && (agente == null ? c.Provider == "Anthropic" : c.Code == agente.ConfigCode), ct);
            if (opai == null) return new LlamadaIa(new EvidenciaIa { Error = "no hay configuración de IA activa" }, null, 0, 0, sistema, mensaje, null, version);
            // Sin fila propia se usa el modelo más barato del catálogo (Sonnet), no Opus: es una pregunta corta.
            var modelo = agente?.ModelId
                         ?? ModelosClaude.Catalogo(_config).FirstOrDefault(m => m.Id.Contains("sonnet", StringComparison.OrdinalIgnoreCase))?.Id;
            // Solo los tipos que deciden con IA, cada uno con cómo se le explica.
            var r = await _ia.Create(opai).CompleteAsync(new AiCompletionRequest
            {
                Model = modelo,
                SystemPrompt = sistema,
                UserMessage = mensaje,
                MaxTokens = Math.Clamp(agente?.MaxTokens ?? 800, 300, 2000),
                Temperature = 0,
            }, ct);
            var ev = IaTipoReembolso.Interpretar(r.Text, permitidos) ?? new EvidenciaIa { Error = "la respuesta no trae el JSON pedido" };
            ev.NoEntraron = noEntraron;
            if (ev.Error == null)
            {
                IaTipoReembolso.VerificarCitas(ev, datos);
                // HH solo con un diagnóstico o procedimiento de la lista ESCRITO EN LOS DOCUMENTOS (lo que puso el cliente
                // en el App no cuenta); si no, es hospital del día.
                if (ev.Categoria == MotorTipoReembolso.HH && !AnalisisPorTipo.HHEscrito(motor.Evidencia, cfg)) ev.Categoria = MotorTipoReembolso.HospitalDia;
                var tipo = permitidos.FirstOrDefault(t => t.Codigo == ev.Categoria);
                ev.Decidio = tipo != null && ev.Confianza >= tipo.ConfianzaMinima;
            }
            return new LlamadaIa(ev, r.Modelo ?? modelo ?? "?", r.PromptTokens, r.CompletionTokens, sistema, mensaje, r.Text, version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "La IA no pudo clasificar el sobre {Sobre}.", datos.NumeroSobre);
            return new LlamadaIa(new EvidenciaIa { Error = Cortar(ex.Message, 200) }, null, 0, 0, sistema, mensaje, null, version);
        }
    }

    // ------------------------------------------------------------------ prompt de la IA: versiones y simulador

    /// <summary>Número de la versión guardada cuyo texto es este (null si es un texto que no se guardó como versión).</summary>
    private async Task<int?> VersionDeTextoAsync(string texto, CancellationToken ct)
    {
        var t = Normal(texto);
        var vigente = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().Where(x => x.Vigente).Select(x => new { x.Version, x.Texto }).FirstOrDefaultAsync(ct);
        if (vigente != null && Normal(vigente.Texto) == t) return vigente.Version;
        var todas = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().OrderByDescending(x => x.Version).Select(x => new { x.Version, x.Texto }).Take(50).ToListAsync(ct);
        return todas.FirstOrDefault(x => Normal(x.Texto) == t)?.Version;
    }

    /// <summary>Saltos de línea y espacios al final no cuentan como cambio.</summary>
    public static string Normal(string? t) => string.Join("\n", (t ?? "").Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim();

    public sealed record EstadoPrompt(TipoReembolsoPrompt Vigente, List<TipoReembolsoPrompt> Versiones, string? DelAgente, DateTime? AgenteModificado,
                                      bool AgenteExiste)
    {
        /// <summary>El prompt del agente se cambió fuera del simulador (Mantenedores › Agentes).</summary>
        public bool CambiadoFuera => AgenteExiste && Normal(DelAgente ?? IaTipoReembolso.PromptPorDefecto) != Normal(Vigente.Texto);
    }

    /// <summary>Versiones del prompt. La primera vez crea la versión 1 con lo que tenga el agente (o el prompt de respaldo).</summary>
    public async Task<EstadoPrompt> PromptAsync(string usuario, CancellationToken ct = default)
    {
        var agente = await _ocr.Agent.AsNoTracking().Where(a => a.Code == IaTipoReembolso.AgenteCode)
                               .Select(a => new { a.SystemPrompt, a.ModifiedDate }).FirstOrDefaultAsync(ct);
        if (!await _db.Set<TipoReembolsoPrompt>().AnyAsync(ct))
        {
            _db.Add(new TipoReembolsoPrompt
            {
                Version = 1, Texto = string.IsNullOrWhiteSpace(agente?.SystemPrompt) ? IaTipoReembolso.PromptPorDefecto : agente!.SystemPrompt!,
                Nota = string.IsNullOrWhiteSpace(agente?.SystemPrompt) ? "El prompt de respaldo de Nexus (el agente no tenía prompt en esta base)."
                       : "El prompt que tenía el agente al empezar el control de versiones.", Vigente = true, Usuario = usuario, FechaHora = DateTime.UtcNow,
            });
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }   // otro la creó al mismo tiempo
        }
        var versiones = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().OrderByDescending(x => x.Version).ToListAsync(ct);
        var vigente = versiones.FirstOrDefault(x => x.Vigente) ?? versiones[0];
        return new EstadoPrompt(vigente, versiones, agente?.SystemPrompt, agente?.ModifiedDate, agente != null);
    }

    /// <summary>
    /// Guarda el texto como versión nueva y vigente, y lo copia al agente (es lo que usa la corrida). Exige {TIPOS}: la lista de
    /// tipos sale de la configuración de cada tipo, no del prompt.
    /// </summary>
    public async Task<TipoReembolsoPrompt> GuardarPromptAsync(string texto, string? nota, string usuario, CancellationToken ct = default)
    {
        texto = (texto ?? "").Replace("\r\n", "\n").Trim();
        if (texto.Length < 50) throw new ArgumentException("El prompt está casi vacío.");
        if (!texto.Contains("{TIPOS}", StringComparison.Ordinal))
            throw new ArgumentException("Falta {TIPOS}: ahí Nexus pone los tipos que deciden con IA, cada uno con su explicación.");
        var estado = await PromptAsync(usuario, ct);
        if (Normal(texto) == Normal(estado.Vigente.Texto) && !estado.CambiadoFuera)
            throw new ArgumentException($"No hay cambios frente a la versión {estado.Vigente.Version}.");
        var agente = await _ocr.Agent.FirstOrDefaultAsync(a => a.Code == IaTipoReembolso.AgenteCode, ct)
                     ?? throw new ArgumentException("No existe el agente «Tipo de reembolso» (AGENTE_TIPO_REEMBOLSO) en Mantenedores › Agentes de esta base: créalo primero, que es lo que usan las corridas.");
        var nueva = new TipoReembolsoPrompt
        {
            Version = estado.Versiones.Max(x => x.Version) + 1, Texto = texto, Nota = Cortar(string.IsNullOrWhiteSpace(nota) ? null : nota.Trim(), 400),
            Vigente = true, Usuario = usuario, FechaHora = DateTime.UtcNow,
        };
        await using (var tx = await _db.Database.BeginTransactionAsync(ct))
        {
            await _db.Set<TipoReembolsoPrompt>().Where(x => x.Vigente).ExecuteUpdateAsync(u => u.SetProperty(x => x.Vigente, false), ct);
            _db.Add(nueva);
            _db.Add(new TipoReembolsoCambio
            {
                Tabla = "TipoReembolsoPrompt", Clave = $"Prompt de la IA v{nueva.Version}",
                Antes = estado.CambiadoFuera ? $"v{estado.Vigente.Version} (el agente tenía un texto cambiado fuera del simulador)" : $"v{estado.Vigente.Version}",
                Despues = $"v{nueva.Version}" + (nueva.Nota != null ? $": {nueva.Nota}" : ""), Usuario = usuario, FechaHora = nueva.FechaHora,
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        agente.SystemPrompt = texto; agente.VersionNumber = nueva.Version; agente.ModifiedDate = DateTime.UtcNow;
        await _ocr.SaveChangesAsync(ct);
        return nueva;
    }

    public sealed class Simulacion
    {
        public string NumeroSobre { get; set; } = "";
        public bool Encontrado { get; set; }
        public DatosSobreTipo? Datos { get; set; }
        public ResultadoTipo? Motor { get; set; }
        public int DocumentosConTexto { get; set; }
        public List<ConfiguracionTipoReembolso.TipoEmbudo> Tipos { get; set; } = new();
        public LlamadaIa? Llamada { get; set; }
        public bool Llamo { get; set; }
    }

    /// <summary>
    /// Simulador: arma lo que se le mandaría a la IA con un borrador de prompt y unos tipos, y si se pide, pregunta.
    /// No guarda nada: ni evaluación, ni documentos (no lee OCR nuevo: usa lo ya leído), ni escribe en Zendesk.
    /// </summary>
    public async Task<Simulacion> SimularIaAsync(string numeroSobre, string prompt, IReadOnlyCollection<string> tipos, bool llamar, CancellationToken ct = default)
    {
        var sim = new Simulacion { NumeroSobre = (numeroSobre ?? "").Trim().ToUpperInvariant() };
        var leido = sim.NumeroSobre.Length == 0 ? null : await LeerSobreAsync(sim.NumeroSobre, ct);
        if (leido is null) return sim;
        sim.Encontrado = true;
        var (datos, _) = leido.Value;
        var vigente = await VigenteAsync(sim.NumeroSobre, ct);
        datos.Documentos = await DocumentosAsync(sim.NumeroSobre, vigente?.CaseCode, ct);
        var cfg = await ConfiguracionAsync(ct);
        sim.Datos = datos;
        sim.Motor = MotorTipoReembolso.Evaluar(datos, cfg);
        sim.DocumentosConTexto = datos.Documentos.Count(d => !string.IsNullOrWhiteSpace(d.Texto));
        // Los tipos elegidos, como si decidieran con IA (con su confianza mínima y su explicación).
        sim.Tipos = cfg.Tipos.Values.Where(t => tipos.Contains(t.Codigo)).Select(t => t with { Ia = true }).ToList();
        sim.Llamo = llamar && sim.DocumentosConTexto > 0 && sim.Tipos.Count > 0;
        sim.Llamada = await PreguntarIaAsync(datos, sim.Motor, cfg, ct, prompt, sim.Tipos, sim.Llamo);
        return sim;
    }

    public Task<TipoReembolsoEvaluacion?> VigenteAsync(string numeroSobre, CancellationToken ct = default) =>
        _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().FirstOrDefaultAsync(e => e.NumeroSobre == numeroSobre && e.Vigente, ct);

    /// <summary>Todas las evaluaciones del sobre (la vigente y las anteriores) con sus revisiones, de la más nueva a la más vieja.</summary>
    public async Task<(List<TipoReembolsoEvaluacion> Evaluaciones, List<TipoReembolsoRevision> Revisiones)> HistorialAsync(string numeroSobre, CancellationToken ct = default)
    {
        var e = await _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().Where(x => x.NumeroSobre == numeroSobre)
                         .OrderByDescending(x => x.Numero).ToListAsync(ct);
        var r = await _db.Set<TipoReembolsoRevision>().AsNoTracking().Where(x => x.NumeroSobre == numeroSobre)
                         .OrderByDescending(x => x.FechaHora).ToListAsync(ct);
        return (e, r);
    }

    // ------------------------------------------------------------------ revisión humana

    /// <summary>
    /// Una persona confirma o corrige la categoría. No cambia lo que dijo el motor: queda al lado, para medir al motor
    /// (y a Zendesk) contra lo que dijo la persona.
    /// </summary>
    public async Task<TipoReembolsoRevision> RevisarAsync(long evaluacionId, string categoria, string? motivo, string usuario, string? nombre,
                                                          CancellationToken ct = default)
    {
        var ev = await _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == evaluacionId, ct)
                 ?? throw new InvalidOperationException("La evaluación no existe.");
        var cfg = await ConfiguracionAsync(ct);
        if (!cfg.NombreCategoria.ContainsKey(categoria)) throw new ArgumentException("Categoría no válida.", nameof(categoria));
        // Lo que dijo Nexus: el tipo que decidió o, si lo dejó para revisión, su sugerencia. Aceptarlo es confirmar; cambiarlo
        // es corregir y pide el motivo.
        var dijo = ev.Categoria ?? ev.Sugerencia;
        if (categoria != dijo && string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Para corregir a Nexus hay que decir por qué.", nameof(motivo));
        var r = new TipoReembolsoRevision
        {
            EvaluacionId = ev.Id, NumeroSobre = ev.NumeroSobre, Categoria = categoria, CategoriaMotor = dijo,
            CategoriaZendesk = ev.CategoriaZendesk, Motivo = Cortar(motivo?.Trim(), 600), Usuario = usuario,
            Nombre = Cortar(nombre, 200), FechaHora = DateTime.UtcNow,
        };
        _db.Add(r);
        await _db.SaveChangesAsync(ct);
        // Zendesk: si la escritura está prendida y el tipo no es el que ya tiene el ticket, queda anotado para enviarse.
        if (categoria != ev.CategoriaZendesk)
            await _envios.EncolarAsync(ev.NumeroSobre, ev.TicketZendesk, categoria, EnviosZendeskTipo.OrigenRevision, ev.Id, r.Id, usuario, ct);
        return r;
    }

    // ------------------------------------------------------------------ configuración (lo que editan los mantenedores)

    public void InvalidarConfiguracion() => _cache.Remove(ClaveConfig);

    public async Task<ConfiguracionTipoReembolso> ConfiguracionAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(ClaveConfig, out ConfiguracionTipoReembolso? c) && c != null) return c;
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        var listas = await _db.Set<TipoReembolsoLista>().AsNoTracking().Where(x => x.Activa).ToListAsync(ct);
        var reglas = await _db.Set<TipoReembolsoRegla>().AsNoTracking().Where(x => x.Activa).ToListAsync(ct);
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Where(x => x.Activa).OrderBy(x => x.Orden).ToListAsync(ct);
        HashSet<string> Lista(string n) => listas.Where(x => x.Lista == n).Select(x => x.Valor.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        c = new ConfiguracionTipoReembolso
        {
            VersionReglas = Entero(p, "VERSION_REGLAS", 1),
            MontoAteHos = Decimal(p, "MONTO_ATE_HOS", 500m), MontoZona = Decimal(p, "MONTO_ZONA", 3000m),
            MontoAlto = Decimal(p, "MONTO_ALTO", 10000m), PrecisionMinima = Decimal(p, "PRECISION_MINIMA", 0.80m),
            FechasMaxDias = Entero(p, "FECHAS_MAX_DIAS", 30), DiasMismoEvento = Entero(p, "DIAS_MISMO_EVENTO", 7),
            ConfianzaMinima = Decimal(p, "IA_CONFIANZA_MINIMA", 0.75m), IaMaxCaracteres = Entero(p, "IA_MAX_CARACTERES", 30000),
            DxHH = Lista("DX_HH"), DxParto = Lista("DX_PARTO"), DxCancerPrefijos = Lista("DX_CANCER").ToList(),
            ProductosOnco = new HashSet<string>(Lista("PRODUCTO_ONCO"), StringComparer.OrdinalIgnoreCase),
            NombreCategoria = cats.ToDictionary(x => x.Codigo, x => x.Nombre, StringComparer.Ordinal),
        };
        foreach (var t in cats)
            c.Tipos[t.Codigo] = new ConfiguracionTipoReembolso.TipoEmbudo(t.Codigo, t.Nombre, t.DecideConDocumentos, t.DecideConIa,
                t.IaConfianzaMinima ?? c.ConfianzaMinima, t.PrecisionMinima ?? c.PrecisionMinima, t.DefinicionIa ?? t.Descripcion);
        // % de cada regla fija, puesto después de medirla (CONF_AMB_MONTO = 0.92). Sin parámetro = sin medir.
        foreach (var (k, v) in p)
            if (k.StartsWith(ReglaFija.Prefijo, StringComparison.Ordinal)
                && decimal.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var conf))
                c.ConfianzaRegla[k[ReglaFija.Prefijo.Length..]] = Math.Clamp(conf, 0m, 1m);
        c.Votos = listas.Where(x => x.Categoria != null && c.Tipos.ContainsKey(x.Categoria)
                                    && (x.Lista is "DX" or "PRODUCTO" || (x.Lista == "FRASE" && x.Decide)))
                        .Select(x => new ConfiguracionTipoReembolso.VotoLista(x.Id, x.Lista, x.Valor.Trim().ToUpperInvariant(),
                                     x.Etiqueta ?? x.Valor, x.Categoria!))
                        .Select(v => v.Lista == "FRASE" ? v with { Valor = v.Valor.ToLowerInvariant() } : v)
                        .ToList();
        foreach (var f in listas.Where(x => x.Lista == "FRASE"))
        {
            try
            {
                var rx = new Regex(f.Valor, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                c.Frases.Add((f.Etiqueta ?? f.Valor, rx));
                if (f.Categoria != null)
                {
                    if (!c.FrasesPorTipo.TryGetValue(f.Categoria, out var l)) c.FrasesPorTipo[f.Categoria] = l = new();
                    l.Add((f.Etiqueta ?? f.Valor, rx));
                }
            }
            catch (ArgumentException ex) { _log.LogWarning(ex, "Frase {Id} del clasificador con expresión no válida; se ignora.", f.Id); }
        }
        c.Reglas = reglas.Where(r => c.NombreCategoria.ContainsKey(r.Categoria))
                         .Select(r => new ConfiguracionTipoReembolso.ReglaSenal(r.Id, r.Senal,
                             r.Senal.Split(" & ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                             r.Categoria, r.PrecisionMinima, r.Precision))
                         .OrderByDescending(r => r.PrecisionMinima ?? 1m).ToList();
        _cache.Set(ClaveConfig, c, VidaConfig);
        return c;
    }

    private static int Entero(Dictionary<string, string> p, string k, int def) =>
        p.TryGetValue(k, out var v) && int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : def;

    private static decimal Decimal(Dictionary<string, string> p, string k, decimal def) =>
        p.TryGetValue(k, out var v) && decimal.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : def;

    // ------------------------------------------------------------------ lecturas externas (solo lectura)

    private async Task<(DatosSobreTipo Datos, long? Ticket)?> LeerSobreAsync(string numeroSobre, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs)) { _log.LogWarning("ConnectionStrings:SaludMessageBroker no configurada; no se puede clasificar el sobre."); return null; }
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            @"SET LOCK_TIMEOUT 5000;
              SELECT TOP 1 NumeroSobre, NULLIF(NumeroTicketZendesk, 0) Ticket, FechaCreacion, CAST(ValorPresentado AS decimal(18,2)) Valor,
                     CategoriaReembolso, GastoOncologico, MedicinaContinua, Maternidad, EsCoordinarBeneficios,
                     DiagnosticoCliente, ListaDiagnosticosIngresados, InformacionCliente
              FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroSobre = @s ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
        // varchar, no nvarchar: con nvarchar la columna varchar pierde el índice (ver memoria addwithvalue-nvarchar).
        cmd.Parameters.Add("@s", SqlDbType.VarChar, 20).Value = numeroSobre;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;

        string? Txt(string col) => r[col] == DBNull.Value ? null : Convert.ToString(r[col]);
        bool Si(string col) => r[col] != DBNull.Value && Convert.ToBoolean(r[col]);
        var d = new DatosSobreTipo
        {
            NumeroSobre = numeroSobre,
            FechaSobre = r["FechaCreacion"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaCreacion"]),
            Valor = r["Valor"] == DBNull.Value ? 0m : Convert.ToDecimal(r["Valor"]),
        };
        foreach (var c in (Txt("CategoriaReembolso") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (CategoriaBroker.TryGetValue(c, out var cod)) d.Categorias.Add(cod);
        if (Si("GastoOncologico")) d.Marcas.Add("onco");
        if (Si("Maternidad")) d.Marcas.Add("maternidad");
        if (Si("MedicinaContinua")) d.Marcas.Add("med_continua");
        if (Si("EsCoordinarBeneficios")) d.Marcas.Add("coord_benef");
        foreach (Match m in RxDx.Matches((Txt("DiagnosticoCliente") ?? "").ToUpperInvariant())) d.Diagnosticos.Add(m.Groups[1].Value);
        try
        {
            using var lista = JsonDocument.Parse(Txt("ListaDiagnosticosIngresados") ?? "[]");
            if (lista.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var q in lista.RootElement.EnumerateArray())
                    if (q.ValueKind == JsonValueKind.Object && q.TryGetProperty("Codigo", out var cod) && cod.GetString() is { Length: >= 3 } s)
                        d.Diagnosticos.Add(s.ToUpperInvariant()[..3]);
        }
        catch (JsonException) { }
        try
        {
            using var info = JsonDocument.Parse(Txt("InformacionCliente") ?? "{}");
            if (info.RootElement.ValueKind == JsonValueKind.Object && info.RootElement.TryGetProperty("Producto", out var pr) && pr.ValueKind == JsonValueKind.String)
                d.Producto = pr.GetString()?.Trim();
        }
        catch (JsonException) { }
        long? ticket = r["Ticket"] == DBNull.Value ? null : Convert.ToInt64(r["Ticket"]);
        return (d, ticket);
    }

    /// <summary>Lo que dice hoy el campo «Tipo de Reembolso» del ticket, como código de categoría. Null si está vacío o Zendesk no respondió.</summary>
    public async Task<string?> CategoriaZendeskAsync(long ticket, CancellationToken ct = default)
    {
        try
        {
            var campo =await _db.Set<TipoReembolsoParametro>().AsNoTracking().Where(x => x.Clave == "CODIGO_ZENDESK_TIPO").Select(x => x.Valor).FirstOrDefaultAsync(ct);
            if (!long.TryParse(campo, out var idCampo)) return null;
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(15);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var resp = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}.json", ct);
            if (!resp.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al leer el tipo del ticket {Ticket}.", (int)resp.StatusCode, ticket); return null; }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("ticket", out var t) || !t.TryGetProperty("custom_fields", out var cf) || cf.ValueKind != JsonValueKind.Array) return null;
            foreach (var f in cf.EnumerateArray())
                if (f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == idCampo
                    && f.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                    return await CodigoDeValorZendeskAsync(v.GetString(), ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el tipo de reembolso del ticket {Ticket}.", ticket);
            return null;
        }
    }

    private async Task<string?> CodigoDeValorZendeskAsync(string? valor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        return cats.FirstOrDefault(c => string.Equals(c.ValorZendesk, valor, StringComparison.OrdinalIgnoreCase))?.Codigo;
    }

    private static string? Cortar(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
