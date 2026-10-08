using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>Una cuenta de Nexus tal como la ve la administración.</summary>
public sealed record CuentaNexus(string Id, string Usuario, string? Nombre, string? Correo, IReadOnlyList<string> Roles,
                                 bool Activa, DateTime? UltimoIngreso);

/// <summary>Un rol con lo que puede hacer y cuántos lo tienen.</summary>
public sealed record RolNexus(string Id, string Nombre, IReadOnlyList<string> Funcionalidades, int Usuarios);

/// <summary>
/// Lo que la administración (y la reasignación de casos) necesita leer de Identity: cuentas,
/// roles y quién audita. Todo sobre AspNetUsers / AspNetRoles / AspNetUserRoles / AspNetRoleClaims.
/// </summary>
public sealed class SeguridadNexus
{
    public const string ClaimNombre = "nombre_completo";

    private readonly UserManager<IdentityUser> _usuarios;
    private readonly RoleManager<IdentityRole> _roles;

    public SeguridadNexus(UserManager<IdentityUser> usuarios, RoleManager<IdentityRole> roles)
    {
        _usuarios = usuarios; _roles = roles;
    }

    public static bool EstaActiva(IdentityUser u) =>
        !(u.LockoutEnabled && u.LockoutEnd != null && u.LockoutEnd > DateTimeOffset.UtcNow);

    public async Task<List<CuentaNexus>> CuentasAsync(IReadOnlyDictionary<string, DateTime>? ultimos = null)
    {
        var lista = new List<CuentaNexus>();
        foreach (var u in await _usuarios.Users.AsNoTracking().OrderBy(x => x.UserName).ToListAsync())
            lista.Add(await CuentaAsync(u, ultimos));
        return lista;
    }

    public async Task<CuentaNexus> CuentaAsync(IdentityUser u, IReadOnlyDictionary<string, DateTime>? ultimos = null)
    {
        var claims = await _usuarios.GetClaimsAsync(u);
        var roles = (await _usuarios.GetRolesAsync(u)).OrderBy(r => r).ToList();
        var usuario = AccesoCasos.UsuarioDe(u.UserName) ?? u.UserName ?? u.Id;
        DateTime? ultimo = ultimos != null && ultimos.TryGetValue(usuario, out var f) ? f : null;
        return new CuentaNexus(u.Id, usuario, claims.FirstOrDefault(c => c.Type == ClaimNombre)?.Value, u.Email, roles,
                               EstaActiva(u), ultimo);
    }

    public async Task<List<RolNexus>> RolesAsync()
    {
        var lista = new List<RolNexus>();
        foreach (var r in await _roles.Roles.AsNoTracking().OrderBy(x => x.Name).ToListAsync())
            lista.Add(await RolAsync(r));
        return lista;
    }

    public async Task<RolNexus> RolAsync(IdentityRole r)
    {
        var fs = r.Name == AccesoCasos.RolAdministrador
            ? Funcionalidades.Catalogo.Select(f => f.Codigo).ToList()
            : (await _roles.GetClaimsAsync(r)).Where(c => c.Type == Funcionalidades.TipoClaim).Select(c => c.Value).Distinct().ToList();
        var n = (await _usuarios.GetUsersInRoleAsync(r.Name!)).Count;
        return new RolNexus(r.Id, r.Name!, fs, n);
    }

    /// <summary>Deja en el rol exactamente estas funcionalidades.</summary>
    public async Task FijarFuncionalidadesAsync(IdentityRole r, IEnumerable<string> codigos)
    {
        var validos = Funcionalidades.Catalogo.Select(f => f.Codigo).ToHashSet();
        var quiero = codigos.Where(validos.Contains).ToHashSet();
        var tiene = (await _roles.GetClaimsAsync(r)).Where(c => c.Type == Funcionalidades.TipoClaim).ToList();
        foreach (var c in tiene.Where(c => !quiero.Contains(c.Value))) await _roles.RemoveClaimAsync(r, c);
        foreach (var f in quiero.Where(f => tiene.All(c => c.Value != f)))
            await _roles.AddClaimAsync(r, new Claim(Funcionalidades.TipoClaim, f));
    }

    /// <summary>Quién puede recibir un caso: cuentas activas con Auditoría de Casos (o Administrador).</summary>
    public async Task<List<(string Usuario, string Nombre)>> AuditoresAsync()
    {
        var rolesQueAuditan = new List<string> { AccesoCasos.RolAdministrador };
        foreach (var r in await _roles.Roles.AsNoTracking().ToListAsync())
            if (r.Name != AccesoCasos.RolAdministrador
                && (await _roles.GetClaimsAsync(r)).Any(c => c.Type == Funcionalidades.TipoClaim && c.Value == Funcionalidades.AuditoriaCasos))
                rolesQueAuditan.Add(r.Name!);

        var vistos = new Dictionary<string, string>();
        foreach (var rol in rolesQueAuditan)
            foreach (var u in await _usuarios.GetUsersInRoleAsync(rol))
            {
                var usuario = AccesoCasos.UsuarioDe(u.UserName);
                if (usuario == null || vistos.ContainsKey(usuario) || !EstaActiva(u)) continue;
                var nombre = (await _usuarios.GetClaimsAsync(u)).FirstOrDefault(c => c.Type == ClaimNombre)?.Value;
                vistos[usuario] = string.IsNullOrWhiteSpace(nombre) ? usuario : nombre!;
            }
        return vistos.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Value).ToList();
    }

    /// <summary>
    /// Al encender el ingreso de Salud: los roles Administrador, Supervisor y Auditor existen, y
    /// los dos últimos traen sus funcionalidades iniciales si todavía no tienen ninguna (lo que
    /// el administrador ya cambió no se toca).
    /// </summary>
    public static async Task SembrarAsync(IServiceProvider sp, ILogger log)
    {
        var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var nombre in new[] { AccesoCasos.RolAdministrador, AccesoCasos.RolSupervisor, AccesoCasos.RolAuditor })
            if (!await roles.RoleExistsAsync(nombre))
            {
                await roles.CreateAsync(new IdentityRole(nombre));
                log.LogInformation("[Seguridad] Rol {Rol} creado.", nombre);
            }

        foreach (var (nombre, fs) in Funcionalidades.RolesIniciales)
        {
            var r = await roles.FindByNameAsync(nombre);
            if (r == null || (await roles.GetClaimsAsync(r)).Any(c => c.Type == Funcionalidades.TipoClaim)) continue;
            foreach (var f in fs) await roles.AddClaimAsync(r, new Claim(Funcionalidades.TipoClaim, f));
            log.LogInformation("[Seguridad] Rol {Rol} con sus funcionalidades iniciales.", nombre);
        }
    }
}
