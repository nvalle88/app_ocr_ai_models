using System.Text.Json;
using app_ocr_ai_models.Data;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>
/// Una fila de la bitácora de seguridad: quién hizo qué, a quién y cuándo. Como la
/// AuditoriaSeguridad de Genia, más los ingresos (con o sin éxito), que es lo que se necesita
/// para entender un «no puedo entrar». Nunca lleva contraseñas.
/// Tabla dbo.BitacoraSeguridad (script Req046v_BitacoraSeguridad.sql).
/// </summary>
public sealed class BitacoraSeguridad
{
    public int Id { get; set; }
    public DateTime FechaHora { get; set; }
    /// <summary>Quién lo hizo (el que entra, en un ingreso).</summary>
    public string Usuario { get; set; } = string.Empty;
    public string Accion { get; set; } = string.Empty;
    public string Entidad { get; set; } = string.Empty;
    /// <summary>A qué: el usuario, el rol o el caso.</summary>
    public string? Clave { get; set; }
    public string? Detalle { get; set; }
    public string? DireccionIp { get; set; }
}

public static class AccionSeguridad
{
    public const string Ingreso          = "INGRESO";
    public const string IngresoRechazado = "INGRESO_RECHAZADO";
    public const string IngresoEnEspera  = "INGRESO_EN_ESPERA";
    public const string AltaUsuario      = "ALTA_USUARIO";
    public const string CambioRoles      = "CAMBIO_ROLES";
    public const string Desactivar       = "DESACTIVAR_USUARIO";
    public const string Activar          = "ACTIVAR_USUARIO";
    public const string CrearRol         = "CREAR_ROL";
    public const string CambioPermisos   = "CAMBIO_PERMISOS";
    public const string EliminarRol      = "ELIMINAR_ROL";
    public const string ReasignarCaso    = "REASIGNAR_CASO";
}

/// <summary>
/// Escribe y lee la bitácora. Si la tabla aún no existe (falta ejecutar el script), registrar
/// no tumba nada: queda en el log y la operación sigue.
/// </summary>
public sealed class BitacoraSeguridadService
{
    private readonly DbContextOptions<ApplicationDbContext> _opciones;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<BitacoraSeguridadService> _log;

    public BitacoraSeguridadService(DbContextOptions<ApplicationDbContext> opciones, IHttpContextAccessor http,
                                    ILogger<BitacoraSeguridadService> log)
    {
        _opciones = opciones; _http = http; _log = log;
    }

    private static string? Cortar(string? s, int n) => s == null ? null : s.Length <= n ? s : s[..n];

    /// <summary>Tildes y eñes tal cual en la base: la bitácora también se lee a mano.</summary>
    private static readonly JsonSerializerOptions Legible = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task RegistrarAsync(string accion, string entidad, string? clave, object? detalle = null, string? usuario = null)
    {
        try
        {
            var ctx = _http.HttpContext;
            // Contexto propio: si la escritura falla, no deja nada a medias en el de Identity.
            await using var db = new ApplicationDbContext(_opciones);
            db.BitacoraSeguridad.Add(new BitacoraSeguridad
            {
                FechaHora   = DateTime.UtcNow,
                Usuario     = Cortar(usuario ?? ctx?.User?.Identity?.Name ?? "anónimo", 256)!,
                Accion      = accion,
                Entidad     = entidad,
                Clave       = Cortar(clave, 256),
                Detalle     = detalle == null ? null : JsonSerializer.Serialize(detalle, Legible),
                DireccionIp = Cortar(ctx == null ? null : IntentosIngreso.IpDe(ctx), 64)
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Bitácora] No se pudo registrar {Accion} {Entidad} {Clave}.", accion, entidad, clave);
        }
    }

    public async Task<List<BitacoraSeguridad>> UltimosAsync(int cuantos, string? filtro, CancellationToken ct = default)
    {
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            var q = db.BitacoraSeguridad.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(filtro))
            {
                var f = filtro.Trim();
                q = q.Where(b => b.Usuario.Contains(f) || (b.Clave != null && b.Clave.Contains(f)) || b.Accion.Contains(f));
            }
            return await q.OrderByDescending(b => b.FechaHora).Take(cuantos).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Bitácora] No se pudo leer.");
            return new List<BitacoraSeguridad>();
        }
    }

    /// <summary>El último ingreso de cada usuario (normalizado), desde la bitácora.</summary>
    public async Task<Dictionary<string, DateTime>> UltimosIngresosAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = new ApplicationDbContext(_opciones);
            var filas = await db.BitacoraSeguridad.AsNoTracking()
                .Where(b => b.Accion == AccionSeguridad.Ingreso)
                .GroupBy(b => b.Usuario).Select(g => new { g.Key, Ultimo = g.Max(b => b.FechaHora) })
                .ToListAsync(ct);
            var res = new Dictionary<string, DateTime>();
            foreach (var f in filas)
            {
                var u = AccesoCasos.UsuarioDe(f.Key);
                if (u != null && (!res.TryGetValue(u, out var ya) || f.Ultimo > ya)) res[u] = f.Ultimo;
            }
            return res;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Bitácora] No se pudieron leer los últimos ingresos.");
            return new Dictionary<string, DateTime>();
        }
    }
}
