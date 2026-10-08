#region Using

using app_ocr_ai_models.Utils;
using app_tramites.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

#endregion

namespace SmartAdmin.Web.Controllers
{
    [Authorize]
    public class UsuariosController : Controller
    {
        private readonly UserManager<IdentityUser> userManager;
        private readonly RoleManager<IdentityRole> roleManager;
        private readonly app_ocr_ai_models.Services.Seguridad.ILoginSaludsaService? login;
        private readonly app_ocr_ai_models.Services.Seguridad.IDirectorioSaludsa? directorio;

        public UsuariosController(UserManager<IdentityUser> userMgr, RoleManager<IdentityRole> roleMgr,
                                  app_ocr_ai_models.Services.Seguridad.ILoginSaludsaService? loginSaludsa = null,
                                  app_ocr_ai_models.Services.Seguridad.IDirectorioSaludsa? directorioSaludsa = null)
        {
            userManager = userMgr;
            roleManager = roleMgr;
            login = loginSaludsa;
            directorio = directorioSaludsa;
        }

        /// <summary>Con el ingreso de Salud encendido, las altas salen del directorio activo.</summary>
        private bool ConDirectorio => login?.Habilitado == true && directorio != null;

        /// <summary>
        /// Con el ingreso de Salud encendido, las cuentas se administran en Seguridad (altas desde
        /// el directorio, roles y bitácora): esta pantalla, la de cuentas con contraseña, ya no aplica.
        /// </summary>
        public override void OnActionExecuting(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context)
        {
            if (login?.Habilitado == true)
                context.Result = RedirectToAction("Usuarios", "Seguridad", new { area = "Studio" });
            base.OnActionExecuting(context);
        }

        /// <summary>La cuenta que ya tiene esa persona: por usuario de red o por su correo de Salud
        /// (las cuentas de antes se llaman por el correo). Así no se crea la misma persona dos veces.</summary>
        private async Task<IdentityUser?> CuentaDeAsync(app_ocr_ai_models.Services.Seguridad.PersonaDirectorio p) =>
            await userManager.FindByNameAsync(p.Usuario)
            ?? await userManager.FindByEmailAsync(p.Correo ?? $"{p.Usuario}@saludsa.com.ec")
            ?? await userManager.FindByEmailAsync($"{p.Usuario}@saludsa.com.ec");

        /// <summary>
        /// GET /Usuarios/BuscarEnDirectorio?usuario=nvalle — la persona en el directorio activo, para
        /// darla de alta con su nombre y su correo de Salud (no se escriben a mano).
        /// </summary>
        [HttpGet]
        public async Task<JsonResult> BuscarEnDirectorio(string usuario, CancellationToken ct)
        {
            if (!ConDirectorio) return Json(new { ok = false, mensaje = "El ingreso con usuario de Salud no está encendido." });
            try
            {
                var persona = await directorio!.BuscarAsync(usuario ?? string.Empty, ct);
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

        public async Task<IActionResult> Index()
        {
            var users = await userManager.Users.OrderBy(u => u.Email).ToListAsync();
            return View(users);
        }

        public async Task<IActionResult> Manage(string id)
        {
            try
            {
                ViewBag.accion = string.IsNullOrEmpty(id) ? "Create" : "Edit";
                ViewBag.ConDirectorio = ConDirectorio && string.IsNullOrEmpty(id);
                // El rol que ve los casos de todos en Auditoría (los demás ven los suyos). Solo hace
                // falta con el ingreso de Salud encendido: apagado, todos ven todo.
                if (login?.Habilitado == true
                    && !await roleManager.RoleExistsAsync(app_ocr_ai_models.Services.Seguridad.AccesoCasos.RolSupervisor))
                    await roleManager.CreateAsync(new IdentityRole(app_ocr_ai_models.Services.Seguridad.AccesoCasos.RolSupervisor));
                var rolesDisponibles = await roleManager.Roles.OrderBy(r => r.Name).ToListAsync();
                ViewBag.RolesDisponibles = rolesDisponibles;

                if (!string.IsNullOrEmpty(id))
                {
                    var user = await userManager.FindByIdAsync(id);
                    if (user == null)
                        return this.RedirectTo($"{Mensaje.Error}|{Mensaje.RecordNotFound}");

                    var rolesUsuario = await userManager.GetRolesAsync(user);
                    ViewBag.RolesUsuario = rolesUsuario;
                    return View(user);
                }

                ViewBag.RolesUsuario = new List<string>();
                return View(new IdentityUser());
            }
            catch (Exception)
            {
                return this.RedirectTo($"{Mensaje.Error}|{Mensaje.ErrorLoadData}");
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Manage(string id, string email, string password, bool emailConfirmed, string[] roles,
                                                string? usuarioRed = null)
        {
            try
            {
                var rolesDisponibles = await roleManager.Roles.OrderBy(r => r.Name).ToListAsync();
                ViewBag.RolesDisponibles = rolesDisponibles;

                // Alta desde el directorio: se vuelve a buscar aquí (lo que mandó el navegador no vale
                // por sí solo) y la cuenta queda SIN contraseña: entra con la de red, por LoginGenia.
                if (string.IsNullOrEmpty(id) && ConDirectorio)
                {
                    ViewBag.accion = "Create";
                    ViewBag.ConDirectorio = true;
                    ViewBag.RolesUsuario = roles?.ToList() ?? new List<string>();
                    var persona = await directorio!.BuscarAsync(usuarioRed ?? string.Empty, HttpContext.RequestAborted);
                    if (persona == null)
                    {
                        ModelState.AddModelError("", "Busque a la persona en el directorio de Salud antes de guardar.");
                        return View(new IdentityUser());
                    }
                    if (roles == null || roles.Length == 0)
                    {
                        ModelState.AddModelError("", "Elija al menos un rol: sin rol la persona no puede entrar.");
                        return View(new IdentityUser { UserName = persona.Usuario });
                    }
                    if (await CuentaDeAsync(persona) != null)
                    {
                        ModelState.AddModelError("", $"{persona.Usuario} ya está registrado en Nexus: edítelo desde la lista.");
                        return View(new IdentityUser { UserName = persona.Usuario });
                    }
                    var nuevo = new IdentityUser
                    {
                        UserName = persona.Usuario,
                        Email = persona.Correo ?? $"{persona.Usuario}@saludsa.com.ec",
                        EmailConfirmed = true
                    };
                    var creado = await userManager.CreateAsync(nuevo);
                    if (!creado.Succeeded)
                    {
                        foreach (var error in creado.Errors) ModelState.AddModelError("", error.Description);
                        return View(new IdentityUser { UserName = persona.Usuario });
                    }
                    await userManager.AddClaimAsync(nuevo, new System.Security.Claims.Claim("nombre_completo", persona.NombreCompleto));
                    await userManager.AddToRolesAsync(nuevo, roles);
                    return this.RedirectTo($"{Mensaje.MessaggeOK}|{persona.NombreCompleto} ya puede entrar con su usuario de red.");
                }

                if (string.IsNullOrEmpty(id))
                {
                    // Crear
                    ViewBag.accion = "Create";
                    if (string.IsNullOrEmpty(password))
                    {
                        ModelState.AddModelError("", "La contraseña es requerida para nuevos usuarios.");
                        ViewBag.RolesUsuario = new List<string>();
                        return View(new IdentityUser { Email = email, UserName = email });
                    }

                    var newUser = new IdentityUser
                    {
                        Email = email,
                        UserName = email,
                        EmailConfirmed = emailConfirmed
                    };

                    var result = await userManager.CreateAsync(newUser, password);
                    if (!result.Succeeded)
                    {
                        foreach (var error in result.Errors)
                            ModelState.AddModelError("", error.Description);
                        ViewBag.RolesUsuario = new List<string>();
                        return View(newUser);
                    }

                    if (roles != null && roles.Length > 0)
                        await userManager.AddToRolesAsync(newUser, roles);
                }
                else
                {
                    // Editar
                    ViewBag.accion = "Edit";
                    var user = await userManager.FindByIdAsync(id);
                    if (user == null)
                        return this.RedirectTo($"{Mensaje.Error}|{Mensaje.RecordNotFound}");

                    // Un usuario de red («nvalle») no se toca: es con lo que entra por el AD.
                    var esDeRed = !string.IsNullOrEmpty(user.UserName) && !user.UserName.Contains('@');
                    user.Email = email;
                    if (!esDeRed) user.UserName = email;
                    user.EmailConfirmed = emailConfirmed;
                    await userManager.UpdateAsync(user);

                    if (!string.IsNullOrEmpty(password))
                    {
                        var token = await userManager.GeneratePasswordResetTokenAsync(user);
                        await userManager.ResetPasswordAsync(user, token, password);
                    }

                    // Actualizar roles
                    var currentRoles = await userManager.GetRolesAsync(user);
                    await userManager.RemoveFromRolesAsync(user, currentRoles);
                    if (roles != null && roles.Length > 0)
                        await userManager.AddToRolesAsync(user, roles);
                }

                return this.RedirectTo($"{Mensaje.MessaggeOK}|{Mensaje.Satisfactory}");
            }
            catch (Exception)
            {
                return this.RedirectTo($"{Mensaje.Error}|{Mensaje.Excepcion}");
            }
        }

        [HttpGet]
        public async Task<JsonResult> Delete(string id)
        {
            try
            {
                var user = await userManager.FindByIdAsync(id);
                if (user == null)
                    return Json(new { Estado = Constantes.ErrorState, Mensaje = Mensaje.RecordNotFound });

                var result = await userManager.DeleteAsync(user);
                if (!result.Succeeded)
                    return Json(new { Estado = Constantes.ErrorState, Mensaje = string.Join(", ", result.Errors.Select(e => e.Description)) });

                TempData["Mensaje"] = $"{Mensaje.MessaggeOK}|{Mensaje.Satisfactory}";
                return Json(new { Estado = Constantes.OKState, Mensaje = Mensaje.Satisfactory });
            }
            catch (Exception ex)
            {
                return Json(new { Estado = Constantes.ErrorState, Mensaje = ex.Message });
            }
        }

        [HttpGet]
        public async Task<JsonResult> ToggleLock(string id)
        {
            try
            {
                var user = await userManager.FindByIdAsync(id);
                if (user == null)
                    return Json(new { Estado = Constantes.ErrorState, Mensaje = Mensaje.RecordNotFound });

                if (await userManager.IsLockedOutAsync(user))
                {
                    await userManager.SetLockoutEndDateAsync(user, null);
                    return Json(new { Estado = Constantes.OKState, Mensaje = "Usuario desbloqueado correctamente.", Locked = false });
                }
                else
                {
                    await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100));
                    return Json(new { Estado = Constantes.OKState, Mensaje = "Usuario bloqueado correctamente.", Locked = true });
                }
            }
            catch (Exception ex)
            {
                return Json(new { Estado = Constantes.ErrorState, Mensaje = ex.Message });
            }
        }
    }
}
