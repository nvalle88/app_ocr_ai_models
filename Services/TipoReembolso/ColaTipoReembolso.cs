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
//   · Automático: cada AUTO_INTERVALO_MINUTOS, si AUTO_ACTIVO = 1, lee la vista VISTA_BANDEJA y crea un lote. Lo ya
//     evaluado no se vuelve a evaluar (no se lee el broker, ni Zendesk, ni el OCR, ni la IA): cada corrida trabaja lo
//     nuevo, lo que quedó sin pasar por sus documentos y lo que falló (hasta 3 veces; después espera a una persona). Si
//     la lectura de Zendesk falla, la corrida queda registrada igual, como Fallida, con el motivo.
//   · Relanzar (bandeja «Con error»): una corrida como cualquier otra, con sus mismos topes, que evalúa de nuevo los
//     sobres que una persona eligió aunque ya hayan agotado sus reintentos.
//   · Freno: si fallan 5 sobres seguidos en el mismo paso, la corrida se detiene sola y dice por qué (FrenoCorrida). Lo
//     que no alcanzó a tocar queda para la corrida siguiente.
//   · Topes por corrida: OCR_MAX_LOTE sobres leídos con OCR e IA_MAX_LOTE llamadas a la IA. Pasado el tope, el resto
//     se evalúa solo con reglas y queda para la próxima.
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

    /// <summary>Guarda el lote con sus tickets y lo pone en cola.</summary>
    public async Task<int> CrearAsync(ApplicationDbContext db, string fuente, string? referencia, IReadOnlyList<TicketBandeja> tickets,
                                      string usuario, bool leerOcr, bool usarIa, CancellationToken ct = default)
    {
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
                Beneficiario = t.Beneficiario, ValorZendesk = t.Valor, CategoriaZendesk = t.CategoriaZendesk,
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

        var programador = Task.Run(() => ProgramadorAsync(stop), stop);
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
                    var msg = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message;
                    await db.Set<TipoReembolsoLote>().Where(l => l.Id == id).ExecuteUpdateAsync(u => u
                        .SetProperty(l => l.Estado, EstadosLote.Fallido).SetProperty(l => l.Terminado, DateTime.UtcNow)
                        .SetProperty(l => l.Nota, msg), stop);
                }
                catch (Exception ex2) when (ex2 is not OperationCanceledException) { _log.LogWarning(ex2, "[TipoReembolso] Tampoco se pudo marcar la corrida {Lote} como fallida.", id); }
            }
        }
        await programador;
    }

    // ------------------------------------------------------------------ revisión automática

    private async Task ProgramadorAsync(CancellationToken stop)
    {
        using var reloj = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await reloj.WaitForNextTickAsync(stop))
        {
            try { await TalVezAutomaticoAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "[TipoReembolso] La revisión automática no pudo arrancar."); }
        }
    }

    private async Task TalVezAutomaticoAsync(CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var p = await db.Set<TipoReembolsoParametro>().AsNoTracking()
                        .Where(x => x.Clave.StartsWith("AUTO_") || x.Clave == "VISTA_BANDEJA").ToDictionaryAsync(x => x.Clave, x => x.Valor, stop);
        if (p.GetValueOrDefault("AUTO_ACTIVO") != "1") return;
        var minutos = int.TryParse(p.GetValueOrDefault("AUTO_INTERVALO_MINUTOS"), out var m) && m >= 5 ? m : 60;
        if (await db.Set<TipoReembolsoLote>().AnyAsync(l => l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo, stop)) return;
        var ultima = await db.Set<TipoReembolsoLote>().Where(l => l.Fuente == "AUTOMATICO").MaxAsync(l => (DateTime?)l.Creado, stop);
        if (ultima is DateTime u && DateTime.UtcNow - u < TimeSpan.FromMinutes(minutos)) return;

        var vista = p.GetValueOrDefault("VISTA_BANDEJA") ?? BandejaZendesk.VistaPorDefecto;
        var leerOcr = p.GetValueOrDefault("AUTO_LEER_OCR") == "1";
        var usarIa = p.GetValueOrDefault("AUTO_USAR_IA") == "1";
        List<TicketBandeja> tickets;
        try { tickets = await scope.ServiceProvider.GetRequiredService<BandejaZendesk>().LeerVistaAsync(vista, stop); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // La corrida queda registrada aunque no haya podido leer la bandeja.
            db.Add(new TipoReembolsoLote
            {
                Fuente = "AUTOMATICO", Referencia = vista, Usuario = UsuarioAutomatico, Creado = DateTime.UtcNow, Terminado = DateTime.UtcNow,
                Estado = EstadosLote.Fallido, LeerOcr = leerOcr, UsarIa = usarIa,
                Nota = ("No se pudo leer la vista de Zendesk: " + ex.Message) is var n && n.Length > 400 ? n[..400] : n,
            });
            await db.SaveChangesAsync(stop);
            return;
        }
        var id = await CrearAsync(db, "AUTOMATICO", vista, tickets, UsuarioAutomatico, leerOcr, usarIa, stop);
        _log.LogInformation("[TipoReembolso] Revisión automática: corrida {Lote} con {N} tickets de la vista {Vista}.", id, tickets.Count, vista);
    }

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

        var p = await db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, stop);
        var maxOcr = int.TryParse(p.GetValueOrDefault("OCR_MAX_LOTE"), out var mo) ? mo : 200;
        var maxIa = int.TryParse(p.GetValueOrDefault("IA_MAX_LOTE"), out var mi) ? mi : 200;
        var origen = lote.Fuente switch { "AUTOMATICO" => "AUTOMATICO", FuenteRelanzar => FuenteRelanzar, _ => "LOTE" };
        var relanzar = lote.Fuente == FuenteRelanzar;
        var ocrSobres = 0;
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
                    using var s2 = _scopes.CreateScope();
                    var svc = s2.ServiceProvider.GetRequiredService<TipoReembolsoService>();
                    var r = await svc.EvaluarConDetalleAsync(it.NumeroSobre, null, origen, lote.Usuario, new OpcionesEvaluacion
                    {
                        LeerOcr = lote.LeerOcr && Volatile.Read(ref ocrSobres) < maxOcr,
                        UsarIa = lote.UsarIa && lote.IaLlamadas < maxIa,
                        Forzar = relanzar,
                        ZendeskConocido = true, CategoriaZendesk = it.CategoriaZendesk, Ticket = it.Ticket,
                    }, stop);
                    if (r.OcrLeidos > 0) Interlocked.Increment(ref ocrSobres);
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
