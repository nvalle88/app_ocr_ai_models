using System.Security.Claims;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services.Seguridad;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// ============================================================
// Seguridad de Nexus — usuarios, roles y bitácora, sobre Identity.
//   Adaptado del módulo de seguridad de Genia (REQ-029): las personas no se crean a mano, se
//   buscan en el directorio activo y se registran sin contraseña (entran con la de red); un
//   rol es un conjunto de funcionalidades; cada cambio queda en la bitácora.
//   Solo con el ingreso de Salud encendido; la puerta es la funcionalidad SEGURIDAD
//   (FiltroPermisos).
// ============================================================

[Area("Studio")]
[Authorize]
public sealed class SeguridadController : Controller
{
    private readonly UserManager<IdentityUser> _usuarios;
    private readonly RoleManager<IdentityRole> _roles;
    private readonly SeguridadNexus _seguridad;
    private readonly IDirectorioSaludsa _directorio;
    private readonly ILoginSaludsaService _login;
    private readonly BitacoraSeguridadService _bitacora;

    public SeguridadController(UserManager<IdentityUser> usuarios, RoleManager<IdentityRole> roles, SeguridadNexus seguridad,
                               IDirectorioSaludsa directorio, ILoginSaludsaService login, BitacoraSeguridadService bitacora)
    {
        _usuarios = usuarios; _roles = roles; _seguridad = seguridad;
        _directorio = directorio; _login = login; _bitacora = bitacora;
    }

    /// <summary>Apagado el ingreso de Salud, las cuentas son las de siempre (con contraseña de Nexus).</summary>
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!_login.Habilitado)
            context.Result = RedirectToAction("Index", "Usuarios", new { area = "" });
        base.OnActionExecuting(context);
    }

    private string? Yo => AccesoCasos.Yo(User);

    private IActionResult Volver(string accion, object? ruta, string? mensaje = null, string? error = null)
    {
        if (mensaje != null) TempData["SegMensaje"] = mensaje;
        if (error != null) TempData["Error"] = error;
        return RedirectToAction(accion, ruta);
    }

    /// <summary>La misma persona puede tener cuenta con su usuario o con su correo de Salud (las de antes).</summary>
    private async Task<IdentityUser?> CuentaDeAsync(PersonaDirectorio p) =>
        await _usuarios.FindByNameAsync(p.Usuario)
        ?? (p.Correo != null ? await _usuarios.FindByEmailAsync(p.Correo) : null)
        ?? await _usuarios.FindByEmailAsync($"{p.Usuario}@saludsa.com.ec");

    // ── Usuarios ───────────────────────────────────────────────────────────

    // GET /Studio/Seguridad/Usuarios
    [HttpGet]
    public async Task<IActionResult> Usuarios(string? q)
    {
        var cuentas = await _seguridad.CuentasAsync(await _bitacora.UltimosIngresosAsync());
        if (!string.IsNullOrWhiteSpace(q))
        {
            var f = q.Trim();
            cuentas = cuentas.Where(c => c.Usuario.Contains(f, StringComparison.OrdinalIgnoreCase)
                                      || (c.Nombre ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                                      || (c.Correo ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return View(new SeguridadUsuariosVm { Cuentas = cuentas, Filtro = q, Mensaje = TempData["SegMensaje"] as string });
    }

    // GET /Studio/Seguridad/Nuevo
    [HttpGet]
    public async Task<IActionResult> Nuevo() =>
        View(new SeguridadNuevoVm { Roles = await _seguridad.RolesAsync() });

    // GET /Studio/Seguridad/BuscarEnDirectorio?usuario=nvalle — la persona en el directorio activo.
    [HttpGet]
    public async Task<JsonResult> BuscarEnDirectorio(string? usuario, CancellationToken ct)
    {
        try
        {
            var persona = await _directorio.BuscarAsync(usuario ?? string.Empty, ct);
            if (persona == null) return Json(new { ok = false, mensaje = "No hay nadie con ese usuario en el directorio de Salud." });
            var existente = await CuentaDeAsync(persona);
            return Json(new
            {
                ok = true,
                persona.Usuario, persona.NombreCompleto, persona.Correo, persona.Cargo, persona.Departamento,
                yaRegistrado = existente != null,
                idExistente = existente?.Id
            });
        }
        catch (InvalidOperationException ex)
        {
            return Json(new { ok = false, mensaje = ex.Message });
        }
    }

    // POST /Studio/Seguridad/Nuevo — registrar desde el directorio (sin contraseña).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuevo(string? usuarioRed, string[]? roles)
    {
        // Se vuelve a buscar aquí: lo que mandó el navegador no vale por sí solo.
        PersonaDirectorio? persona;
        try { persona = await _directorio.BuscarAsync(usuarioRed ?? string.Empty, HttpContext.RequestAborted); }
        catch (InvalidOperationException ex) { return Volver(nameof(Nuevo), null, error: ex.Message); }
        if (persona == null) return Volver(nameof(Nuevo), null, error: "Busque a la persona en el directorio de Salud antes de registrarla.");

        var elegidos = await RolesValidosAsync(roles);
        if (elegidos.Count == 0) return Volver(nameof(Nuevo), null, error: "Elija al menos un rol: sin rol la persona no puede entrar.");

        var existente = await CuentaDeAsync(persona);
        if (existente != null)
            return Volver(nameof(Editar), new { id = existente.Id }, error: $"{persona.NombreCompleto} ya está registrado: aquí puede cambiar sus roles.");

        var nueva = new IdentityUser
        {
            UserName = persona.Usuario,
            Email = persona.Correo ?? $"{persona.Usuario}@saludsa.com.ec",
            EmailConfirmed = true
        };
        var creado = await _usuarios.CreateAsync(nueva);
        if (!creado.Succeeded)
            return Volver(nameof(Nuevo), null, error: string.Join(" ", creado.Errors.Select(e => e.Description)));
        await _usuarios.AddClaimAsync(nueva, new Claim(SeguridadNexus.ClaimNombre, persona.NombreCompleto));
        await _usuarios.AddToRolesAsync(nueva, elegidos);
        await _bitacora.RegistrarAsync(AccionSeguridad.AltaUsuario, "Usuario", persona.Usuario,
                                       new { persona.NombreCompleto, persona.Correo, roles = elegidos });
        return Volver(nameof(Usuarios), null, mensaje: $"{persona.NombreCompleto} ya puede entrar con su usuario de red.");
    }

    // GET /Studio/Seguridad/Editar/{id}
    [HttpGet]
    public async Task<IActionResult> Editar(string id)
    {
        var u = await _usuarios.FindByIdAsync(id);
        if (u == null) return Volver(nameof(Usuarios), null, error: "Ese usuario ya no existe.");
        return View(new SeguridadEditarVm
        {
            Cuenta = await _seguridad.CuentaAsync(u, await _bitacora.UltimosIngresosAsync()),
            Roles = await _seguridad.RolesAsync(),
            EsYo = AccesoCasos.UsuarioDe(u.UserName) == Yo,
            Mensaje = TempData["SegMensaje"] as string
        });
    }

    // POST /Studio/Seguridad/Editar/{id} — los roles de la persona.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Editar(string id, string[]? roles)
    {
        var u = await _usuarios.FindByIdAsync(id);
        if (u == null) return Volver(nameof(Usuarios), null, error: "Ese usuario ya no existe.");
        var elegidos = await RolesValidosAsync(roles);
        if (elegidos.Count == 0) return Volver(nameof(Editar), new { id }, error: "Elija al menos un rol. Para que no entre, desactívelo.");

        var antes = (await _usuarios.GetRolesAsync(u)).ToList();
        // Nadie se quita a sí mismo el Administrador: se quedaría sin poder deshacerlo.
        if (AccesoCasos.UsuarioDe(u.UserName) == Yo && antes.Contains(AccesoCasos.RolAdministrador)
            && !elegidos.Contains(AccesoCasos.RolAdministrador))
            return Volver(nameof(Editar), new { id }, error: "No puede quitarse a usted mismo el rol Administrador.");

        var quitar = antes.Except(elegidos).ToList();
        var poner = elegidos.Except(antes).ToList();
        if (quitar.Count > 0) await _usuarios.RemoveFromRolesAsync(u, quitar);
        if (poner.Count > 0) await _usuarios.AddToRolesAsync(u, poner);
        if (quitar.Count + poner.Count == 0)
            return Volver(nameof(Editar), new { id }, mensaje: "No había cambios: los roles siguen igual.");

        await _usuarios.UpdateSecurityStampAsync(u);   // la sesión abierta se rehace con los roles nuevos
        await _bitacora.RegistrarAsync(AccionSeguridad.CambioRoles, "Usuario", AccesoCasos.UsuarioDe(u.UserName),
                                       new { antes, despues = elegidos });
        return Volver(nameof(Editar), new { id }, mensaje: "Roles guardados. Si la persona está dentro, los ve en menos de un minuto.");
    }

    // POST /Studio/Seguridad/Activar — desactivar o volver a activar una cuenta.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Activar(string id, bool activa)
    {
        var u = await _usuarios.FindByIdAsync(id);
        if (u == null) return Volver(nameof(Usuarios), null, error: "Ese usuario ya no existe.");
        if (!activa && AccesoCasos.UsuarioDe(u.UserName) == Yo)
            return Volver(nameof(Editar), new { id }, error: "No puede desactivar su propia cuenta.");

        // El bloqueo de Identity solo cuenta si está habilitado en la cuenta (las de antes no lo tienen).
        await _usuarios.SetLockoutEnabledAsync(u, true);
        await _usuarios.SetLockoutEndDateAsync(u, activa ? null : DateTimeOffset.MaxValue);
        await _usuarios.UpdateSecurityStampAsync(u);       // si estaba dentro, sale en menos de un minuto
        await _bitacora.RegistrarAsync(activa ? AccionSeguridad.Activar : AccionSeguridad.Desactivar, "Usuario",
                                       AccesoCasos.UsuarioDe(u.UserName));
        return Volver(nameof(Editar), new { id }, mensaje: activa ? "Cuenta activada." : "Cuenta desactivada: ya no puede entrar.");
    }

    private async Task<List<string>> RolesValidosAsync(string[]? roles)
    {
        var existentes = (await _seguridad.RolesAsync()).Select(r => r.Nombre).ToHashSet(StringComparer.Ordinal);
        return (roles ?? Array.Empty<string>()).Where(existentes.Contains).Distinct().ToList();
    }

    // ── Roles ──────────────────────────────────────────────────────────────

    // GET /Studio/Seguridad/Roles
    [HttpGet]
    public async Task<IActionResult> Roles() =>
        View(new SeguridadRolesVm { Roles = await _seguridad.RolesAsync(), Mensaje = TempData["SegMensaje"] as string });

    // POST /Studio/Seguridad/CrearRol
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CrearRol(string? nombre)
    {
        var n = (nombre ?? string.Empty).Trim();
        if (n.Length is < 3 or > 60) return Volver(nameof(Roles), null, error: "El nombre del rol debe tener entre 3 y 60 caracteres.");
        if (await _roles.RoleExistsAsync(n)) return Volver(nameof(Roles), null, error: $"Ya existe el rol «{n}».");
        var r = new IdentityRole(n);
        var creado = await _roles.CreateAsync(r);
        if (!creado.Succeeded) return Volver(nameof(Roles), null, error: string.Join(" ", creado.Errors.Select(e => e.Description)));
        await _bitacora.RegistrarAsync(AccionSeguridad.CrearRol, "Rol", n);
        return Volver(nameof(Rol), new { id = r.Id }, mensaje: $"Rol «{n}» creado: marque lo que puede hacer.");
    }

    // GET /Studio/Seguridad/Rol/{id} — la matriz rol × funcionalidad.
    [HttpGet]
    public async Task<IActionResult> Rol(string id)
    {
        var r = await _roles.FindByIdAsync(id);
        if (r == null) return Volver(nameof(Roles), null, error: "Ese rol ya no existe.");
        return View(new SeguridadRolVm { Rol = await _seguridad.RolAsync(r), Mensaje = TempData["SegMensaje"] as string });
    }

    // POST /Studio/Seguridad/Rol/{id} — guardar lo que el rol puede hacer.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Rol(string id, string[]? funcionalidades)
    {
        var r = await _roles.FindByIdAsync(id);
        if (r == null) return Volver(nameof(Roles), null, error: "Ese rol ya no existe.");
        if (r.Name == AccesoCasos.RolAdministrador)
            return Volver(nameof(Rol), new { id }, error: "El Administrador puede todo: no se edita.");

        var antes = (await _seguridad.RolAsync(r)).Funcionalidades.OrderBy(x => x).ToList();
        await _seguridad.FijarFuncionalidadesAsync(r, funcionalidades ?? Array.Empty<string>());
        var despues = (await _seguridad.RolAsync(r)).Funcionalidades.OrderBy(x => x).ToList();
        if (!antes.SequenceEqual(despues))
            await _bitacora.RegistrarAsync(AccionSeguridad.CambioPermisos, "Rol", r.Name, new { antes, despues });
        return Volver(nameof(Rol), new { id }, mensaje: "Guardado. Quien tenga este rol lo verá en menos de un minuto.");
    }

    // POST /Studio/Seguridad/EliminarRol — solo si nadie lo tiene.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EliminarRol(string id)
    {
        var r = await _roles.FindByIdAsync(id);
        if (r == null) return Volver(nameof(Roles), null, error: "Ese rol ya no existe.");
        if (r.Name is AccesoCasos.RolAdministrador or AccesoCasos.RolSupervisor or AccesoCasos.RolAuditor)
            return Volver(nameof(Rol), new { id }, error: "Ese rol es de los de base: no se elimina.");
        if ((await _usuarios.GetUsersInRoleAsync(r.Name!)).Count > 0)
            return Volver(nameof(Rol), new { id }, error: "Hay personas con este rol: cámbieles el rol antes de eliminarlo.");
        await _roles.DeleteAsync(r);
        await _bitacora.RegistrarAsync(AccionSeguridad.EliminarRol, "Rol", r.Name);
        return Volver(nameof(Roles), null, mensaje: $"Rol «{r.Name}» eliminado.");
    }

    // ── Bitácora ───────────────────────────────────────────────────────────

    // GET /Studio/Seguridad/Bitacora
    [HttpGet]
    public async Task<IActionResult> Bitacora(string? q) =>
        View(new SeguridadBitacoraVm { Filas = await _bitacora.UltimosAsync(300, q), Filtro = q });
}
