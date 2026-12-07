using System.Threading.Channels;
using app_ocr_ai_models.Data;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Corre los lotes del clasificador en segundo plano, y la revisión AUTOMÁTICA de la bandeja.
//
//   · Un lote = una corrida sobre la bandeja: queda registrado (TipoReembolsoLote) con cuántos tickets leyó, cuántos
//     procesó, cuántos decidió cada etapa (reglas, fechas del OCR, IA), cuántos quedaron para revisión, cuántos
//     coinciden con Zendesk, errores, documentos leídos con OCR, llamadas y tokens de la IA. Ticket por ticket, en
//     TipoReembolsoLoteItem, qué evaluación le tocó o qué error dio.
//   · Una corrida sobre la bandeja se anota al instante y SIN leerla (el botón «Clasificar» y el despertador vuelven en
//     milisegundos): la vista de Zendesk —miles de tickets— la lee esta cola por detrás, al empezar la corrida. Si la
//     lectura falla, la corrida queda Fallida con el motivo.
//   · Automático: NO hay reloj aquí. Una Logic App de Azure (logic-app-nexus-despertador) llama cada pocos minutos a
//     POST /api/TipoReembolso/Despertar, y Nexus decide (DespertarAsync): si AUTO_ACTIVO = 0 no hace nada; si hay una
//     corrida en cola o corriendo, espera; si no pasaron AUTO_INTERVALO_MINUTOS desde la última automática, espera; si
//     toca, anota la corrida y responde. Lo ya evaluado no se vuelve a evaluar (no se lee el broker, ni Zendesk, ni el
//     OCR, ni la IA): cada corrida trabaja lo nuevo, lo que quedó sin pasar por sus documentos y lo que falló (hasta 3
//     veces; después espera a una persona).
//   · Relanzar (bandeja «Con error»): una corrida como cualquier otra, con sus mismos topes, que evalúa de nuevo los
//     sobres que una persona eligió aunque ya hayan agotado sus reintentos.
//   · Freno: si fallan 5 sobres seguidos en el mismo paso, la corrida se detiene sola y dice por qué (FrenoCorrida). Lo
//     que no alcanzó a tocar queda para la corrida siguiente.
//   · Topes por corrida: OCR_MAX_LOTE sobres leídos con OCR e IA_MAX_LOTE llamadas a la IA (0 = sin tope). Al llegar
//     al tope la corrida TERMINA: lo que falta no se toca y queda para la siguiente. Ningún sobre se evalúa sin pasar
//     por sus documentos por culpa del tope (Néstor, 7-dic-2026).
//   · Si la aplicación se reinicia a media corrida, la corrida sigue donde quedó (los tickets ya hechos no se repiten).
// =============================================================================

public sealed class ColaTipoReembolso : BackgroundService
{
    public const string UsuarioAutomatico = "automático";
    public const string FuenteRelanzar = "RELANZAR";
    private const int ALaVez = 4, Tanda = 20;

    private readonly Channel<int> _cola = Channel.CreateUnbounded<int>();
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ColaTipoReembolso> _log;

    public ColaTipoReembolso(IServiceScopeFactory scopes, ILogger<ColaTipoReembolso> log) { _scopes = scopes; _log = log; }

    public void Encolar(int loteId) => _cola.Writer.TryWrite(loteId);

    /// <summary>Fuentes cuya corrida se anota sin tickets: la vista de Zendesk se lee por detrás, al empezar.</summary>
    public static bool LeeLaBandeja(string fuente) => fuente is "VISTA" or "AUTOMATICO";

    /// <summary>Anota una corrida sobre la vista de Zendesk SIN leerla, y no la pone en cola (lo hace quien llama, después
    /// de confirmar la transacción). <paramref name="cuantos"/> = los primeros N tickets; null = toda la bandeja. Hasta
    /// que se lee la vista, <c>Total</c> guarda ese límite (0 = toda).</summary>
    public static async Task<int> AnotarAsync(ApplicationDbContext db, string fuente, string vista, int? cuantos, string usuario,
                                              bool leerOcr, bool usarIa, CancellationToken ct = default)
    {
        var lote = new TipoReembolsoLote
        {
            Fuente = fuente, Referencia = vista, Usuario = usuario, Creado = DateTime.UtcNow, Estado = EstadosLote.EnCola,
            Total = cuantos ?? 0, LeerOcr = leerOcr, UsarIa = usarIa,
        };
        db.Add(lote);
        await db.SaveChangesAsync(ct);
        return lote.Id;
    }

    /// <summary>Guarda el lote con sus tickets y lo pone en cola.</summary>
    public async Task<int> CrearAsync(ApplicationDbContext db, string fuente, string? referencia, IReadOnlyList<TicketBandeja> tickets,
                                      string usuario, bool leerOcr, bool usarIa, CancellationToken ct = default)
    {
        tickets = UnoPorTicket(tickets);
        var lote = new TipoReembolsoLote
        {
            Fuente = fuente, Referencia = referencia is { Length: > 200 } ? referencia[..200] : referencia, Usuario = usuario,
            Creado = DateTime.UtcNow, Estado = EstadosLote.EnCola, Total = tickets.Count, LeerOcr = leerOcr, UsarIa = usarIa,
        };
        db.Add(lote);
        await db.SaveChangesAsync(ct);
        foreach (var t in tickets)
            db.Add(new TipoReembolsoLoteItem
            {
                LoteId = lote.Id, Ticket = t.Ticket, NumeroSobre = t.NumeroSobre, EstadoTicket = t.Estado, Agente = t.Agente,
                Beneficiario = t.Beneficiario, ValorZendesk = t.Valor, CategoriaZendesk = t.CategoriaZendesk, TicketCreado = t.Creado,
            });
        await db.SaveChangesAsync(ct);
        Encolar(lote.Id);
        return lote.Id;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Lo que quedó a medias al reiniciar se retoma.
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var id in await db.Set<TipoReembolsoLote>().Where(l => l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo)
                                       .OrderBy(l => l.Id).Select(l => l.Id).ToListAsync(stop))
                Encolar(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[TipoReembolso] No se pudieron retomar las corridas pendientes (¿falta el script TipoReembolso01?).");
        }

        await foreach (var id in _cola.Reader.ReadAllAsync(stop))
        {
            try { await CorrerAsync(id, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[TipoReembolso] La corrida {Lote} falló.", id);
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var msg = Cortar(ex.GetBaseException().Message);
                    await db.Set<TipoReembolsoLote>().Where(l => l.Id == id).ExecuteUpdateAsync(u => u
                        .SetProperty(l => l.Estado, EstadosLote.Fallido).SetProperty(l => l.Terminado, DateTime.UtcNow)
                        .SetProperty(l => l.Nota, msg), stop);
                }
                catch (Exception ex2) when (ex2 is not OperationCanceledException) { _log.LogWarning(ex2, "[TipoReembolso] Tampoco se pudo marcar la corrida {Lote} como fallida.", id); }
            }
        }
    }

    // ------------------------------------------------------------------ revisión automática (la despierta Azure)

    /// <summary>Qué hizo Nexus con un llamado del despertador.</summary>
    public enum Despertar { Apagado, EnCurso, NoToca, Anotada }

    /// <summary>La decisión, sin base: apagado → nada; una corrida en cola o corriendo → espera; la última automática hace
    /// menos de <paramref name="minutos"/> → espera; si no, toca.</summary>
    public static Despertar Decidir(bool activo, bool hayEnCurso, DateTime? ultimaAutomatica, int minutos, DateTime ahora) =>
        !activo ? Despertar.Apagado
        : hayEnCurso ? Despertar.EnCurso
        : ultimaAutomatica is DateTime u && ahora - u < TimeSpan.FromMinutes(Math.Max(minutos, 5)) ? Despertar.NoToca
        : Despertar.Anotada;

    private static readonly SemaphoreSlim _unDespertar = new(1, 1);

    /// <summary>Lo que hace Nexus cuando lo despierta la Logic App: decide con AUTO_ACTIVO y, si toca, anota la corrida y
    /// vuelve. No lee la bandeja ni espera a la corrida: eso lo hace la cola por detrás. La revisión y la creación van
    /// juntas, con un candado en la base (sp_getapplock), para que dos llamados seguidos no anoten dos corridas.</summary>
    public async Task<(Despertar Que, int? Lote)> DespertarAsync(CancellationToken ct = default)
    {
        await _unDespertar.WaitAsync(ct);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            if (tx != null)
                await db.Database.ExecuteSqlRawAsync(
                    "EXEC sp_getapplock @Resource = 'TipoReembolsoCorrida', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000", ct);
            var p = await db.Set<TipoReembolsoParametro>().AsNoTracking()
                            .Where(x => x.Clave.StartsWith("AUTO_") || x.Clave == "VISTA_BANDEJA").ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
            var minutos = int.TryParse(p.GetValueOrDefault("AUTO_INTERVALO_MINUTOS"), out var m) ? m : 60;
            var hayEnCurso = await db.Set<TipoReembolsoLote>().AnyAsync(l => l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo, ct);
            var ultima = await db.Set<TipoReembolsoLote>().Where(l => l.Fuente == "AUTOMATICO").MaxAsync(l => (DateTime?)l.Creado, ct);
            var que = Decidir(p.GetValueOrDefault("AUTO_ACTIVO") == "1", hayEnCurso, ultima, minutos, DateTime.UtcNow);
            if (que != Despertar.Anotada) return (que, null);

            var id = await AnotarAsync(db, "AUTOMATICO", p.GetValueOrDefault("VISTA_BANDEJA") ?? BandejaZendesk.VistaPorDefecto, null,
                                       UsuarioAutomatico, p.GetValueOrDefault("AUTO_LEER_OCR") == "1", p.GetValueOrDefault("AUTO_USAR_IA") == "1", ct);
            if (tx != null) await tx.CommitAsync(ct);
            Encolar(id);
            _log.LogInformation("[TipoReembolso] Revisión automática: corrida {Lote} anotada.", id);
            return (que, id);
        }
        finally { _unDespertar.Release(); }
    }

    /// <summary>Lee la vista de Zendesk de una corrida anotada sin tickets y los guarda. false = la corrida terminó aquí
    /// (falló la lectura o la bandeja vino vacía).</summary>
    private async Task<bool> LeerBandejaAsync(IServiceScope scope, ApplicationDbContext db, TipoReembolsoLote lote, CancellationToken stop)
    {
        var limite = lote.Total > 0 ? lote.Total : (int?)null;
        var paso = new Bitacora { LoteId = lote.Id, Usuario = lote.Usuario }.Abrir(PasosBitacora.Bandeja, $"Vista {lote.Referencia} de Zendesk");
        List<TicketBandeja> tickets;
        try { tickets = await scope.ServiceProvider.GetRequiredService<BandejaZendesk>().LeerVistaAsync(lote.Referencia!, stop, limite); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lote.Estado = EstadosLote.Fallido; lote.Terminado = DateTime.UtcNow; lote.Total = 0;
            lote.Nota = Cortar("No se pudo leer la bandeja de Zendesk: " + ex.Message);
            await db.SaveChangesAsync(stop);
            Bitacora.Cerrar(paso, lote.Nota);
            await TipoReembolsoService.GuardarPasosAsync(_scopes, new[] { paso }, _log, stop);
            _log.LogWarning(ex, "[TipoReembolso] Corrida {Lote}: no se pudo leer la vista {Vista}.", lote.Id, lote.Referencia);
            return false;
        }
        var leidos = tickets.Count;
        tickets = UnoPorTicket(tickets);
        Bitacora.Cerrar(paso, ResultadoBandeja(tickets.Count, leidos - tickets.Count));
        await TipoReembolsoService.GuardarPasosAsync(_scopes, new[] { paso }, _log, stop);
        lote.Total = tickets.Count;
        if (limite != null) lote.Referencia = Cortar200($"{lote.Referencia} (primeros {tickets.Count})");
        if (tickets.Count == 0)
        {
            lote.Estado = EstadosLote.Terminado; lote.Terminado = DateTime.UtcNow; lote.Nota = "La bandeja no trae tickets.";
            await db.SaveChangesAsync(stop);
            return false;
        }
        foreach (var t in tickets)
            db.Add(new TipoReembolsoLoteItem
            {
                LoteId = lote.Id, Ticket = t.Ticket, NumeroSobre = t.NumeroSobre, EstadoTicket = t.Estado, Agente = t.Agente,
                Beneficiario = t.Beneficiario, ValorZendesk = t.Valor, CategoriaZendesk = t.CategoriaZendesk, TicketCreado = t.Creado,
            });
        await db.SaveChangesAsync(stop);   // la corrida y sus tickets juntos: si se reinicia antes, se vuelve a leer
        return true;
    }

    /// <summary>«3.916 tickets», «0 tickets», «200 tickets (1 llegó repetido y se tomó una vez)».</summary>
    public static string ResultadoBandeja(int tickets, int repetidos) =>
        tickets.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("es-EC")) + (tickets == 1 ? " ticket" : " tickets")
        + (repetidos <= 0 ? "" : repetidos == 1 ? " (1 llegó repetido y se tomó una vez)" : $" ({repetidos} llegaron repetidos y se tomaron una vez)");

    /// <summary>Cada ticket una sola vez en la corrida (la base no acepta repetidos): se queda el primero.</summary>
    public static List<TicketBandeja> UnoPorTicket(IEnumerable<TicketBandeja> tickets) => tickets.DistinctBy(t => t.Ticket).ToList();

    private static string Cortar200(string s) => s.Length > 200 ? s[..200] : s;

    /// <summary>¿Llegó la corrida a su tope? 0 o menos = sin tope.</summary>
    public static bool LlegoAlTope(int ocrSobres, int maxOcr, int iaLlamadas, int maxIa) =>
        (maxOcr > 0 && ocrSobres >= maxOcr) || (maxIa > 0 && iaLlamadas >= maxIa);

    // ------------------------------------------------------------------ una corrida

    private const string SinNumeroDeSobre = "El ticket no tiene número de sobre.";

    private sealed class Hecho
    {
        public long ItemId; public long? EvaluacionId; public string? Error;
        public ResultadoEvaluacion? R; public string? CategoriaZendesk;
        /// <summary>La corrida ya estaba frenada: no se tocó, queda para la siguiente.</summary>
        public bool Omitido;
    }

    private async Task CorrerAsync(int id, CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var lote = await db.Set<TipoReembolsoLote>().FirstOrDefaultAsync(l => l.Id == id, stop);
        if (lote is null || lote.Estado is EstadosLote.Terminado or EstadosLote.Fallido or EstadosLote.Detenido) return;
        lote.Estado = EstadosLote.Corriendo;
        await db.SaveChangesAsync(stop);
        // Corrida de la bandeja anotada sin tickets: la vista de Zendesk se lee aquí, por detrás.
        if (LeeLaBandeja(lote.Fuente) && !await db.Set<TipoReembolsoLoteItem>().AnyAsync(i => i.LoteId == id, stop)
            && !await LeerBandejaAsync(scope, db, lote, stop))
            return;

        var p = await db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, stop);
        var maxOcr = int.TryParse(p.GetValueOrDefault("OCR_MAX_LOTE"), out var mo) ? mo : 200;
        var maxIa = int.TryParse(p.GetValueOrDefault("IA_MAX_LOTE"), out var mi) ? mi : 200;
        var origen = lote.Fuente switch { "AUTOMATICO" => "AUTOMATICO", FuenteRelanzar => FuenteRelanzar, _ => "LOTE" };
        var relanzar = lote.Fuente == FuenteRelanzar;
        var ocrSobres = 0;
        var iaLlamadas = lote.IaLlamadas;
        var tope = false;
        var freno = new FrenoCorrida();

        while (true)
        {
            var tanda = await db.Set<TipoReembolsoLoteItem>().AsNoTracking()
                                .Where(i => i.LoteId == id && i.EvaluacionId == null && i.Error == null)
                                .OrderBy(i => i.Id).Take(Tanda).ToListAsync(stop);
            if (tanda.Count == 0) break;
            if (await db.Set<TipoReembolsoLote>().AsNoTracking().Where(l => l.Id == id).Select(l => l.Estado).FirstAsync(stop) == EstadosLote.Detenido)
                return;

            using var cupo = new SemaphoreSlim(ALaVez);
            var hechos = await Task.WhenAll(tanda.Select(async it =>
            {
                var h = new Hecho { ItemId = it.Id, CategoriaZendesk = it.CategoriaZendesk };
                if (string.IsNullOrEmpty(it.NumeroSobre)) { h.Error = SinNumeroDeSobre; return h; }
                await cupo.WaitAsync(stop);
                try
                {
                    if (freno.Detenida) { h.Omitido = true; return h; }
                    // Llegó al tope: este sobre no se toca (nada de evaluarlo sin sus documentos); queda para la siguiente.
                    if (LlegoAlTope(Volatile.Read(ref ocrSobres), maxOcr, Volatile.Read(ref iaLlamadas), maxIa)) { tope = true; h.Omitido = true; return h; }
                    using var s2 = _scopes.CreateScope();
                    var svc = s2.ServiceProvider.GetRequiredService<TipoReembolsoService>();
                    var r = await svc.EvaluarConDetalleAsync(it.NumeroSobre, null, origen, lote.Usuario, new OpcionesEvaluacion
                    {
                        LeerOcr = lote.LeerOcr,
                        UsarIa = lote.UsarIa,
                        Forzar = relanzar,
                        ZendeskConocido = true, CategoriaZendesk = it.CategoriaZendesk, Ticket = it.Ticket,
                        LoteId = id, TicketCreado = it.TicketCreado,
                    }, stop);
                    if (r.OcrLeidos > 0) Interlocked.Increment(ref ocrSobres);
                    if (r.IaLlamada) Interlocked.Increment(ref iaLlamadas);
                    h.R = r; h.EvaluacionId = r.Evaluacion?.Id;
                    if (r.ErrorPaso != null) h.Error = Cortar($"{PasosError.Nombre(r.ErrorPaso)}: {r.ErrorMensaje}");
                    else if (r.Evaluacion is null) h.Error = "El sobre no está en el broker.";
                    // Los que esperan a una persona no se tocaron: no cuentan para el freno.
                    if (!r.EsperaPersona) freno.Registrar(r.ErrorPaso, r.ErrorMensaje);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    h.Error = Cortar(ex.Message);
                    freno.Registrar("OTRO", ex.Message);
                    _log.LogWarning(ex, "[TipoReembolso] Corrida {Lote}: falló el sobre {Sobre}.", id, it.NumeroSobre);
                }
                finally { cupo.Release(); }
                return h;
            }));

            foreach (var h in hechos)
            {
                if (h.Omitido) continue;
                await db.Set<TipoReembolsoLoteItem>().Where(i => i.Id == h.ItemId).ExecuteUpdateAsync(u => u
                    .SetProperty(i => i.EvaluacionId, h.EvaluacionId).SetProperty(i => i.Error, h.Error), stop);
                lote.Procesados++;
                var ev = h.R?.Evaluacion;
                // Un sobre con error no cuenta como evaluado, aunque tenga una evaluación anterior o la de las reglas.
                if (h.Error == SinNumeroDeSobre) lote.SinSobre++;
                else if (h.Error != null || ev is null) lote.Errores++;
                else
                {
                    if (h.R!.SinCambio) lote.SinCambio++;
                    if (ev.Categoria is null) lote.ParaRevision++;
                    else if (ev.Paso.StartsWith("4")) lote.PorIa++;
                    else if (ev.Paso.StartsWith("3")) lote.PorOcr++;
                    else lote.PorReglas++;
                    if (h.CategoriaZendesk != null) { lote.ConTipoZendesk++; if (h.CategoriaZendesk == ev.Categoria) lote.Coinciden++; }
                }
                // Lo gastado se cuenta siempre, haya salido bien o no.
                if (h.R is { } r)
                {
                    lote.OcrDocumentos += r.OcrLeidos;
                    if (r.IaLlamada) { lote.IaLlamadas++; lote.IaTokensEntrada += r.IaTokensEntrada; lote.IaTokensSalida += r.IaTokensSalida; }
                }
                // Contadores al día ticket por ticket: el embudo no se queda en 0 mientras la fila ya muestra el tipo.
                await db.SaveChangesAsync(stop);
            }

            if (tope)
            {
                var faltan = lote.Total - lote.Procesados;
                var cual = string.Join(" o ", new[] { maxOcr > 0 ? $"{maxOcr} sobres leídos" : null, maxIa > 0 ? $"{maxIa} preguntas a la IA" : null }.Where(x => x != null));
                lote.Estado = EstadosLote.Terminado;
                lote.Terminado = DateTime.UtcNow;
                lote.Nota = Cortar($"Llegó al tope de la corrida ({cual}): los {faltan} tickets que faltan no se tocaron y quedan para la siguiente corrida.");
                await db.SaveChangesAsync(stop);
                _log.LogInformation("[TipoReembolso] Corrida {Lote} llegó al tope: quedan {N} tickets para la siguiente.", id, faltan);
                return;
            }
            if (freno.Motivo is string motivo)
            {
                lote.Estado = EstadosLote.Detenido;
                lote.Terminado = DateTime.UtcNow;
                lote.Nota = Cortar(motivo);
                await db.SaveChangesAsync(stop);
                _log.LogWarning("[TipoReembolso] Corrida {Lote} detenida: {Motivo}", id, motivo);
                return;
            }
        }

        lote.Estado = EstadosLote.Terminado;
        lote.Terminado = DateTime.UtcNow;
        await db.SaveChangesAsync(stop);
        _log.LogInformation("[TipoReembolso] Corrida {Lote} terminada: {P}/{T} tickets, {R} reglas, {O} OCR, {I} IA, {V} revisión, {E} errores.",
            id, lote.Procesados, lote.Total, lote.PorReglas, lote.PorOcr, lote.PorIa, lote.ParaRevision, lote.Errores);
    }

    private static string Cortar(string s) => s.Length > 400 ? s[..400] : s;
}
