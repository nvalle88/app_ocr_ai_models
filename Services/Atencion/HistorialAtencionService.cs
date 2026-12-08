using System.Text.Json;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Seguridad;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — lo que cada asesor buscó y a quién consultó.
//
// Queda en la bitácora de seguridad de Nexus (dbo.BitacoraSeguridad), que ya guarda
// quién hizo qué y desde dónde: no hace falta una tabla nueva. Sirve para dos cosas:
//   · al asesor, volver a un cliente que atendió hace un rato sin buscarlo otra vez;
//   · a Seguridad, saber quién miró la información de qué cliente.
// =============================================================================

public sealed record ClienteReciente(DateTime Cuando, int Persona, string Nombre, string? Documento);
public sealed record BusquedaReciente(DateTime Cuando, string Texto, string Como, int Encontrados);

public sealed class HistorialAtencion
{
    public List<ClienteReciente> Clientes { get; } = new();
    public List<BusquedaReciente> Busquedas { get; } = new();
    public bool Vacio => Clientes.Count == 0 && Busquedas.Count == 0;
}

public sealed class HistorialAtencionService
{
    public const string AccionBusqueda = "BUSQUEDA_CLIENTE";
    public const string AccionConsulta = "CONSULTA_CLIENTE";
    public const string Entidad = "AtencionCliente";

    private readonly BitacoraSeguridadService _bitacora;
    private readonly DbContextOptions<ApplicationDbContext> _opciones;
    private readonly ILogger<HistorialAtencionService> _log;

    public HistorialAtencionService(BitacoraSeguridadService bitacora, DbContextOptions<ApplicationDbContext> opciones, ILogger<HistorialAtencionService> log)
    {
        _bitacora = bitacora; _opciones = opciones; _log = log;
    }

    public Task BusquedaAsync(ResultadoBusqueda r) =>
        _bitacora.RegistrarAsync(AccionBusqueda, Entidad, r.Como.Texto, new { como = r.Como.Como, encontrados = r.Total });

    public const string AccionTicket = "ATENCION_TICKET";
    public const string AccionFin = "ATENCION_FIN";

    /// <summary>
    /// La atención abierta de este asesor con esta persona: el último ticket que eligió atender (0 = «sin ticket») en las
    /// últimas <paramref name="horas"/> horas, si no la cerró después. Null si no tiene una atención abierta con ella.
    /// </summary>
    public async Task<long?> AtencionAbiertaAsync(string? usuario, int persona, int horas, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(usuario)) return null;
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            var desde = DateTime.UtcNow.AddHours(-horas);
            var marca = $"\"persona\":{persona}}}";
            var ultima = await db.BitacoraSeguridad.AsNoTracking()
                .Where(b => b.Usuario == usuario && b.Entidad == Entidad && (b.Accion == AccionTicket || b.Accion == AccionFin)
                            && b.FechaHora >= desde && b.Detalle != null && b.Detalle.Contains(marca))
                .OrderByDescending(b => b.FechaHora).Select(b => new { b.Accion, b.Clave }).FirstOrDefaultAsync(ct);
            if (ultima == null || ultima.Accion == AccionFin) return null;
            return long.TryParse(ultima.Clave, out var t) ? t : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo ver la atención abierta de {Usuario} con la persona {Persona}.", usuario, persona);
            return null;
        }
    }

    /// <summary>El asesor cerró la atención (con el ticket que tenía, 0 = sin ticket).</summary>
    public Task FinAsync(long ticket, int persona) =>
        _bitacora.RegistrarAsync(AccionFin, Entidad, ticket.ToString(System.Globalization.CultureInfo.InvariantCulture), new { persona });

    /// <summary>El asesor abrió la ficha desde el ticket de una llamada (queda en la bitácora de seguridad).</summary>
    public Task TicketAsync(long ticket, int persona) =>
        _bitacora.RegistrarAsync(AccionTicket, Entidad, ticket.ToString(System.Globalization.CultureInfo.InvariantCulture), new { persona });

    /// <summary>Los otros usuarios que abrieron ese ticket en Nexus en las últimas <paramref name="horas"/> horas, con la última vez.</summary>
    public async Task<List<(string Usuario, DateTime Cuando)>> OtrosEnTicketAsync(long ticket, string? usuario, int horas, CancellationToken ct)
    {
        var res = new List<(string, DateTime)>();
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            var clave = ticket.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var desde = DateTime.UtcNow.AddHours(-horas);
            var filas = await db.BitacoraSeguridad.AsNoTracking()
                .Where(b => b.Accion == AccionTicket && b.Entidad == Entidad && b.Clave == clave && b.FechaHora >= desde && b.Usuario != (usuario ?? ""))
                .GroupBy(b => b.Usuario).Select(g => new { g.Key, Ultima = g.Max(b => b.FechaHora) }).ToListAsync(ct);
            res.AddRange(filas.OrderByDescending(f => f.Ultima).Select(f => (f.Key, f.Ultima)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo ver quién más abrió el ticket {Ticket}.", ticket);
        }
        return res;
    }

    public Task ConsultaAsync(ClienteHallado c) =>
        _bitacora.RegistrarAsync(AccionConsulta, Entidad, c.Persona.ToString(), new { nombre = c.Nombre, documento = c.Documento });

    /// <summary>Lo último que buscó y consultó este usuario (lo más nuevo primero, sin repetir).</summary>
    public async Task<HistorialAtencion> RecientesAsync(string? usuario, CancellationToken ct)
    {
        var h = new HistorialAtencion();
        if (string.IsNullOrWhiteSpace(usuario)) return h;
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            var filas = await db.BitacoraSeguridad.AsNoTracking()
                .Where(b => b.Usuario == usuario && b.Entidad == Entidad && (b.Accion == AccionBusqueda || b.Accion == AccionConsulta))
                .OrderByDescending(b => b.FechaHora).Take(80).ToListAsync(ct);
            foreach (var f in filas)
            {
                JsonElement d = default;
                try { if (!string.IsNullOrWhiteSpace(f.Detalle)) d = JsonSerializer.Deserialize<JsonElement>(f.Detalle); } catch (JsonException) { }
                string? Campo(string n) => d.ValueKind == JsonValueKind.Object && d.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (f.Accion == AccionConsulta && int.TryParse(f.Clave, out var persona))
                {
                    if (h.Clientes.Count < 8 && h.Clientes.All(c => c.Persona != persona))
                        h.Clientes.Add(new ClienteReciente(f.FechaHora, persona, Campo("nombre") ?? $"Persona {persona}", Campo("documento")));
                }
                else if (f.Accion == AccionBusqueda && !string.IsNullOrWhiteSpace(f.Clave))
                {
                    var n = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("encontrados", out var e) && e.TryGetInt32(out var x) ? x : 0;
                    if (h.Busquedas.Count < 8 && h.Busquedas.All(b => !string.Equals(b.Texto, f.Clave, StringComparison.OrdinalIgnoreCase)))
                        h.Busquedas.Add(new BusquedaReciente(f.FechaHora, f.Clave!, Campo("como") ?? "", n));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo leer el historial de {Usuario}.", usuario);
        }
        return h;
    }
}
