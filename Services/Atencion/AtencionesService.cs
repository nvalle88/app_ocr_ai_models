using app_ocr_ai_models.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — las atenciones (tablas atencion.Atencion y atencion.AtencionTicket; script
// Data/Migrations/SQL/AtencionCliente01_Atenciones.sql).
//   · Una atención empieza cuando el asesor elige el ticket de Zendesk de la llamada (o «sin ticket») y queda ABIERTA: volver a
//     esa persona lleva a la misma atención. Cambiar de ticket no crea otra: queda en su historial. Cerrarla le pone fin.
//   · Una atención abierta más de 12 horas se da por vencida (el asesor no la cerró).
//   · Si las tablas no existen en este ambiente (el script lo corre el DBA), el servicio lo dice una vez en el log y responde
//     «sin atención»; la pantalla sigue funcionando.
// =============================================================================

public sealed class Atencion
{
    public long Id { get; set; }
    public string Usuario { get; set; } = "";
    public int Persona { get; set; }
    public string? Nombre { get; set; }
    public string? Documento { get; set; }
    public int? Contrato { get; set; }
    public long? Ticket { get; set; }
    public string Estado { get; set; } = "abierta";
    public DateTime Inicio { get; set; }
    public DateTime? Fin { get; set; }
    public List<AtencionTicket> Tickets { get; set; } = new();
    public bool Abierta => Estado == "abierta";
}

public sealed class AtencionTicket
{
    public long Id { get; set; }
    public long AtencionId { get; set; }
    public long? Ticket { get; set; }
    public DateTime Desde { get; set; }
    public DateTime? Hasta { get; set; }
}

/// <summary>Un resumen con IA guardado (atencion.Resumen).</summary>
public sealed class ResumenGuardadoDb
{
    public long Id { get; set; }
    public long? AtencionId { get; set; }
    public string Usuario { get; set; } = "";
    public int Persona { get; set; }
    public int? Contrato { get; set; }
    public string? Modelo { get; set; }
    public int? TokensEntrada { get; set; }
    public int? TokensSalida { get; set; }
    public string? Temas { get; set; }
    public string? Decirle { get; set; }
    public string? SinLeer { get; set; }
    public DateTime Fecha { get; set; }
}

/// <summary>Una pregunta del asesor al chat de la ficha (atencion.Pregunta).</summary>
public sealed class PreguntaAtencion
{
    public long Id { get; set; }
    public long? AtencionId { get; set; }
    public string Usuario { get; set; } = "";
    public int Persona { get; set; }
    public int? Contrato { get; set; }
    public string Texto { get; set; } = "";
    public string? Respuesta { get; set; }
    public string? Cajon { get; set; }
    public string? Modelo { get; set; }
    public int? TokensEntrada { get; set; }
    public int? TokensSalida { get; set; }
    public int? DuracionMs { get; set; }
    public DateTime Fecha { get; set; }
}

public sealed class AtencionesService
{
    public const int HorasAbierta = 12;
    private static bool _sinTablas;
    private readonly DbContextOptions<ApplicationDbContext> _opciones;
    private readonly ILogger<AtencionesService> _log;

    public AtencionesService(DbContextOptions<ApplicationDbContext> opciones, ILogger<AtencionesService> log)
    {
        _opciones = opciones; _log = log;
    }

    /// <summary>¿Las tablas están en este ambiente? (Si no, todo responde «sin atención».)</summary>
    public bool Activo => !_sinTablas;

    private async Task<T> ConBaseAsync<T>(Func<ApplicationDbContext, Task<T>> hacer, T siFalla, string que)
    {
        if (_sinTablas) return siFalla;
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            return await hacer(db);
        }
        catch (SqlException ex) when (ex.Number == 208)   // «Invalid object name»: el script no se corrió aquí
        {
            _sinTablas = true;
            _log.LogWarning("[Atención] Las tablas atencion.* no existen en esta base: las atenciones no se guardan (correr AtencionCliente01_Atenciones.sql).");
            return siFalla;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo {Que}.", que);
            return siFalla;
        }
    }

    /// <summary>La atención abierta de este asesor con esta persona (vence las que pasaron de 12 horas). Null si no tiene.</summary>
    public Task<Atencion?> AbiertaAsync(string? usuario, int persona, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(usuario) ? Task.FromResult<Atencion?>(null) : ConBaseAsync<Atencion?>(async db =>
        {
            var a = await db.Atencion.Include(x => x.Tickets)
                .Where(x => x.Usuario == usuario && x.Persona == persona && x.Estado == "abierta")
                .OrderByDescending(x => x.Inicio).FirstOrDefaultAsync(ct);
            if (a != null && a.Inicio < DateTime.UtcNow.AddHours(-HorasAbierta))
            {
                Terminar(a, "vencida");
                await db.SaveChangesAsync(ct);
                return null;
            }
            return a;
        }, null, "leer la atención abierta");

    /// <summary>
    /// Atender: si ya hay una atención abierta con la persona, cambia su ticket (y lo deja en el historial); si no, la inicia.
    /// <paramref name="ticket"/> null = sin ticket. Devuelve la atención.
    /// </summary>
    public Task<Atencion?> AtenderAsync(string? usuario, int persona, string? nombre, string? documento, int? contrato, long? ticket, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(usuario) ? Task.FromResult<Atencion?>(null) : ConBaseAsync<Atencion?>(async db =>
        {
            var ahora = DateTime.UtcNow;
            var a = await db.Atencion.Include(x => x.Tickets)
                .Where(x => x.Usuario == usuario && x.Persona == persona && x.Estado == "abierta")
                .OrderByDescending(x => x.Inicio).FirstOrDefaultAsync(ct);
            if (a != null && a.Inicio < ahora.AddHours(-HorasAbierta)) { Terminar(a, "vencida"); a = null; }
            if (a == null)
            {
                a = new Atencion { Usuario = usuario!, Persona = persona, Nombre = Cortar(nombre, 200), Documento = Cortar(documento, 20),
                                   Contrato = contrato, Ticket = ticket, Estado = "abierta", Inicio = ahora };
                a.Tickets.Add(new AtencionTicket { Ticket = ticket, Desde = ahora });
                db.Atencion.Add(a);
            }
            else if (a.Ticket != ticket)
            {
                foreach (var t in a.Tickets.Where(t => t.Hasta == null)) t.Hasta = ahora;
                a.Tickets.Add(new AtencionTicket { Ticket = ticket, Desde = ahora });
                a.Ticket = ticket;
            }
            await db.SaveChangesAsync(ct);
            return a;
        }, null, "guardar la atención");

    /// <summary>Cerrar la atención abierta de este asesor con la persona.</summary>
    public Task<bool> CerrarAsync(string? usuario, int persona, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(usuario) ? Task.FromResult(false) : ConBaseAsync(async db =>
        {
            var abiertas = await db.Atencion.Include(x => x.Tickets).Where(x => x.Usuario == usuario && x.Persona == persona && x.Estado == "abierta").ToListAsync(ct);
            foreach (var a in abiertas) Terminar(a, "cerrada");
            await db.SaveChangesAsync(ct);
            return abiertas.Count > 0;
        }, false, "cerrar la atención");

    /// <summary>Las atenciones del asesor de los últimos <paramref name="dias"/> días: primero las abiertas, luego por inicio.</summary>
    public Task<List<Atencion>> DelAsesorAsync(string? usuario, int dias, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(usuario) ? Task.FromResult(new List<Atencion>()) : ConBaseAsync(async db =>
        {
            var desde = DateTime.UtcNow.AddDays(-dias);
            var lista = await db.Atencion.AsNoTracking().Where(x => x.Usuario == usuario && x.Inicio >= desde)
                .OrderByDescending(x => x.Inicio).Take(40).ToListAsync(ct);
            foreach (var a in lista.Where(a => a.Abierta && a.Inicio < DateTime.UtcNow.AddHours(-HorasAbierta))) a.Estado = "vencida";
            return lista.OrderByDescending(a => a.Abierta).ThenByDescending(a => a.Inicio).ToList();
        }, new List<Atencion>(), "leer las atenciones del asesor");

    /// <summary>Una atención por su número, con su historial de tickets (las abiertas de más de 12 horas salen «vencida»).</summary>
    public Task<Atencion?> PorIdAsync(long id, CancellationToken ct) =>
        ConBaseAsync<Atencion?>(async db =>
        {
            var a = await db.Atencion.AsNoTracking().Include(x => x.Tickets).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a != null && a.Abierta && a.Inicio < DateTime.UtcNow.AddHours(-HorasAbierta)) a.Estado = "vencida";
            return a;
        }, null, "leer la atención");

    /// <summary>
    /// La lista de atenciones de la primera pantalla, paginada EN la base: desde una fecha, de un asesor o de todos, por estado
    /// y por texto (nombre, cédula o número de ticket). Las abiertas primero, luego por inicio. Devuelve la página y el total.
    /// </summary>
    public Task<(List<Atencion> Filas, int Total)> ListarAsync(string? usuario, DateTime desdeUtc, string? estado, string? texto, int pagina, int tam, CancellationToken ct) =>
        ConBaseAsync(async db =>
        {
            var vence = DateTime.UtcNow.AddHours(-HorasAbierta);
            var q = db.Atencion.AsNoTracking().Where(x => x.Inicio >= desdeUtc);
            if (!string.IsNullOrWhiteSpace(usuario)) q = q.Where(x => x.Usuario == usuario);
            if (estado == "abierta") q = q.Where(x => x.Estado == "abierta" && x.Inicio >= vence);
            else if (estado == "cerrada") q = q.Where(x => x.Estado != "abierta" || x.Inicio < vence);
            var t = (texto ?? "").Trim().TrimStart('#');
            if (t.Length > 0)
            {
                if (long.TryParse(t, out var n)) q = q.Where(x => x.Ticket == n || x.Documento == t || x.Contrato == (n <= int.MaxValue ? (int)n : -1));
                else q = q.Where(x => x.Nombre != null && x.Nombre.Contains(t));
            }
            var total = await q.CountAsync(ct);
            var filas = await q.OrderByDescending(x => x.Estado == "abierta" && x.Inicio >= vence).ThenByDescending(x => x.Inicio)
                .Skip(Math.Max(0, pagina - 1) * tam).Take(tam).ToListAsync(ct);
            foreach (var a in filas.Where(a => a.Abierta && a.Inicio < vence)) a.Estado = "vencida";
            return (filas, total);
        }, (new List<Atencion>(), 0), "listar las atenciones");

    /// <summary>Los OTROS asesores con una atención abierta sobre ese ticket (para avisar).</summary>
    public Task<List<(string Usuario, DateTime Desde)>> OtrosEnTicketAsync(long ticket, string? usuario, CancellationToken ct) =>
        ConBaseAsync(async db =>
        {
            var desde = DateTime.UtcNow.AddHours(-HorasAbierta);
            var filas = await db.Atencion.AsNoTracking()
                .Where(x => x.Ticket == ticket && x.Estado == "abierta" && x.Inicio >= desde && x.Usuario != (usuario ?? ""))
                .Select(x => new { x.Usuario, x.Inicio }).ToListAsync(ct);
            return filas.GroupBy(f => f.Usuario).Select(g => (g.Key, g.Max(f => f.Inicio))).ToList();
        }, new List<(string, DateTime)>(), "ver quién más atiende el ticket");

    /// <summary>Guarda el resumen con IA (con su atención abierta, si la hay).</summary>
    public Task<bool> GuardarResumenAsync(ResumenGuardadoDb r, CancellationToken ct) =>
        ConBaseAsync(async db =>
        {
            r.AtencionId ??= await db.Atencion.Where(x => x.Usuario == r.Usuario && x.Persona == r.Persona && x.Estado == "abierta")
                .OrderByDescending(x => x.Inicio).Select(x => (long?)x.Id).FirstOrDefaultAsync(ct);
            r.Fecha = DateTime.UtcNow;
            db.ResumenAtencion.Add(r);
            await db.SaveChangesAsync(ct);
            return true;
        }, false, "guardar el resumen con IA");

    /// <summary>El último resumen de esta persona y contrato de las últimas <paramref name="horas"/> horas (de cualquier asesor).</summary>
    public Task<ResumenGuardadoDb?> UltimoResumenAsync(int persona, int? contrato, int horas, CancellationToken ct) =>
        ConBaseAsync<ResumenGuardadoDb?>(async db =>
        {
            var desde = DateTime.UtcNow.AddHours(-horas);
            return await db.ResumenAtencion.AsNoTracking().Where(x => x.Persona == persona && x.Contrato == contrato && x.Fecha >= desde)
                .OrderByDescending(x => x.Fecha).FirstOrDefaultAsync(ct);
        }, null, "leer el último resumen con IA");

    /// <summary>Guarda una pregunta del chat (con la atención abierta del asesor, si la hay). Devuelve el id de la atención.</summary>
    public Task<long?> GuardarPreguntaAsync(PreguntaAtencion p, CancellationToken ct) =>
        ConBaseAsync<long?>(async db =>
        {
            p.AtencionId ??= await db.Atencion.Where(x => x.Usuario == p.Usuario && x.Persona == p.Persona && x.Estado == "abierta")
                .OrderByDescending(x => x.Inicio).Select(x => (long?)x.Id).FirstOrDefaultAsync(ct);
            p.Fecha = DateTime.UtcNow;
            db.PreguntaAtencion.Add(p);
            await db.SaveChangesAsync(ct);
            return p.AtencionId;
        }, null, "guardar la pregunta del chat");

    /// <summary>La conversación del chat en la atención abierta del asesor con la persona (o, sin atención, la de las últimas 12 horas).</summary>
    public Task<List<PreguntaAtencion>> ConversacionAsync(string? usuario, int persona, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(usuario) ? Task.FromResult(new List<PreguntaAtencion>()) : ConBaseAsync(async db =>
        {
            var desde = DateTime.UtcNow.AddHours(-HorasAbierta);
            var at = await db.Atencion.AsNoTracking().Where(x => x.Usuario == usuario && x.Persona == persona && x.Estado == "abierta" && x.Inicio >= desde)
                .OrderByDescending(x => x.Inicio).Select(x => (long?)x.Id).FirstOrDefaultAsync(ct);
            var q = db.PreguntaAtencion.AsNoTracking().Where(x => x.Usuario == usuario && x.Persona == persona);
            q = at is long id ? q.Where(x => x.AtencionId == id) : q.Where(x => x.Fecha >= desde);
            return await q.OrderBy(x => x.Fecha).Take(40).ToListAsync(ct);
        }, new List<PreguntaAtencion>(), "leer la conversación del chat");

    private static void Terminar(Atencion a, string estado)
    {
        var ahora = DateTime.UtcNow;
        a.Estado = estado;
        a.Fin = ahora;
        foreach (var t in a.Tickets.Where(t => t.Hasta == null)) t.Hasta = ahora;
    }

    private static string? Cortar(string? s, int n) => s == null ? null : s.Length <= n ? s : s[..n];
}
