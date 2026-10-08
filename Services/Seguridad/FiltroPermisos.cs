using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>
/// La puerta de cada pantalla: con el ingreso de Salud encendido, solo pasa quien tiene una de
/// las funcionalidades que la pantalla pide (<see cref="Funcionalidades.Requeridas"/>). El
/// Administrador pasa siempre. Apagado, no hace nada: todo sigue como antes.
///
/// Esconder el enlace del menú no basta: la dirección se puede escribir a mano.
/// </summary>
public sealed class FiltroPermisos : IAsyncAuthorizationFilter
{
    private readonly ILoginSaludsaService _login;

    public FiltroPermisos(ILoginSaludsaService login) => _login = login;

    public Task OnAuthorizationAsync(AuthorizationFilterContext ctx)
    {
        if (!_login.Habilitado) return Task.CompletedTask;
        if (ctx.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()) return Task.CompletedTask;

        var u = ctx.HttpContext.User;
        // Sin sesión decide el [Authorize] de cada controlador (manda al login).
        if (u.Identity?.IsAuthenticated != true) return Task.CompletedTask;
        if (PermisosNexus.EsAdministrador(u)) return Task.CompletedTask;

        var rv = ctx.RouteData.Values;
        var piden = Funcionalidades.Requeridas(rv["area"]?.ToString(), rv["controller"]?.ToString(), rv["action"]?.ToString());
        if (piden != null && (piden.Length == 0 || piden.Any(f => PermisosNexus.Tiene(u, f)))) return Task.CompletedTask;

        var req = ctx.HttpContext.Request;
        var esLlamada = req.Headers.XRequestedWith == "XMLHttpRequest"
                        || req.Headers.Accept.Any(a => a?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
                        || req.Headers.Accept.Any(a => a?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);
        ctx.Result = esLlamada
            ? new ObjectResult(new { ok = false, mensaje = "No tiene acceso a esta parte de Nexus." }) { StatusCode = StatusCodes.Status403Forbidden }
            : new RedirectToActionResult("AccessDenied", "Account", new { area = "" });
        return Task.CompletedTask;
    }
}

/// <summary>
/// Tope de intentos de ingreso. Cada intento fallido llega al directorio activo y cuenta para
/// el bloqueo de la cuenta de red: sin tope, cualquiera puede bloquearle la cuenta a otro.
/// 5 fallos por usuario (o 20 por dirección) en 15 minutos y hay que esperar.
/// </summary>
public sealed class IntentosIngreso
{
    public const int MaximoPorUsuario = 5;
    public const int MaximoPorIp = 20;
    public static readonly TimeSpan Ventana = TimeSpan.FromMinutes(15);

    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    private readonly object _candado = new();

    public IntentosIngreso(Microsoft.Extensions.Caching.Memory.IMemoryCache cache) => _cache = cache;

    private sealed class Contador { public int N; }

    private static string Llave(string tipo, string valor) => $"ingreso:{tipo}:{valor.ToLowerInvariant()}";

    private int Cuenta(string llave) =>
        Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(_cache, llave, out Contador? c) && c != null ? c.N : 0;

    public bool Bloqueado(string usuario, string? ip) =>
        Cuenta(Llave("u", usuario)) >= MaximoPorUsuario || (ip != null && Cuenta(Llave("ip", ip)) >= MaximoPorIp);

    public void Fallo(string usuario, string? ip)
    {
        lock (_candado)
        {
            Sumar(Llave("u", usuario));
            if (ip != null) Sumar(Llave("ip", ip));
        }
    }

    public void Exito(string usuario) => _cache.Remove(Llave("u", usuario));

    private void Sumar(string llave)
    {
        var c = Microsoft.Extensions.Caching.Memory.CacheExtensions.GetOrCreate(_cache, llave, e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ventana;
            return new Contador();
        })!;
        c.N++;
    }

    /// <summary>La dirección de quien entra: detrás de App Service viene en X-Forwarded-For.</summary>
    public static string? IpDe(HttpContext ctx)
    {
        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        var ip = fwd.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
                 ?? ctx.Connection.RemoteIpAddress?.ToString();
        if (string.IsNullOrWhiteSpace(ip)) return null;
        // App Service añade el puerto («1.2.3.4:5678»); IPv6 no lo trae así.
        var dosPuntos = ip.LastIndexOf(':');
        return dosPuntos > 0 && ip.IndexOf(':') == dosPuntos ? ip[..dosPuntos] : ip;
    }
}
