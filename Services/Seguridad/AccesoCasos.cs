using System.Linq.Expressions;
using System.Security.Claims;
using app_ocr_ai_models.Data;
using app_tramites.Models.ModelAi;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Seguridad;

/// <summary>
/// Quién ve qué caso de Auditoría.
///
/// Con el ingreso por usuario de Salud encendido, cada auditor ve sus casos; quien tiene
/// «Ver y reasignar todos los casos» (el Supervisor) y el Administrador ven los de todos.
/// Apagado, todos ven todo, que es como funcionaba antes.
///
/// El dueño de un caso es el último a quien se le reasignó (nota DuenoCaso) y, si nunca se
/// reasignó, quien lo cargó: la nota ContextoSobre se escribe con CreatedBy =
/// "auditoria-casos|{usuario}". No hace falta una columna nueva.
///
/// El usuario se compara normalizado: «yvalle@saludsa.com.ec» (las cuentas de antes) y
/// «yvalle» (las del directorio) son la misma persona.
/// </summary>
public sealed class AccesoCasos
{
    public const string RolAdministrador = "Administrador";
    public const string RolSupervisor = "Supervisor";
    public const string RolAuditor = "Auditor";
    public const string RolConsulta = "Consulta";

    /// <summary>Nota que fija el dueño al reasignar: Detail = usuario normalizado.</summary>
    public const string NotaDueno = "DuenoCaso";
    private const string NotaContexto = "ContextoSobre";
    private const string DominioSalud = "@saludsa.com.ec";

    private readonly ILoginSaludsaService _login;

    public AccesoCasos(ILoginSaludsaService login) => _login = login;

    /// <summary>¿Se reparte por dueño? Solo con el ingreso de Salud encendido.</summary>
    public bool PorDueno => _login.Habilitado;

    public bool VeTodos(ClaimsPrincipal? u) =>
        !PorDueno || PermisosNexus.Tiene(u, Funcionalidades.AuditoriaTodos);

    /// <summary>¿Puede pedirle algo a la IA en el caso (dictamen, copiloto, carta, buscar con IA)? Apagado, todos, como antes.</summary>
    public bool UsaIa(ClaimsPrincipal? u) =>
        !PorDueno || PermisosNexus.Tiene(u, Funcionalidades.UsarIa);

    /// <summary>«SALUDSA\yvalle», «yvalle@saludsa.com.ec» y «YValle» → «yvalle». Otros correos quedan tal cual.</summary>
    public static string? UsuarioDe(string? s)
    {
        var u = (s ?? string.Empty).Trim();
        var barra = u.LastIndexOf('\\');
        if (barra >= 0) u = u[(barra + 1)..];
        if (u.EndsWith(DominioSalud, StringComparison.OrdinalIgnoreCase)) u = u[..^DominioSalud.Length];
        u = u.ToLowerInvariant();
        return u.Length == 0 ? null : u;
    }

    /// <summary>El usuario guardado en un CreatedBy del tipo "origen|usuario".</summary>
    public static string? Dueno(string? createdBy)
    {
        if (string.IsNullOrWhiteSpace(createdBy)) return null;
        var i = createdBy.LastIndexOf('|');
        return UsuarioDe(i >= 0 ? createdBy[(i + 1)..] : createdBy);
    }

    /// <summary>El usuario de quien está en la sesión, normalizado.</summary>
    public static string? Yo(ClaimsPrincipal? u) => UsuarioDe(u?.Identity?.Name);

    public bool EsSuyo(ClaimsPrincipal? u, string? dueno) =>
        VeTodos(u) || (dueno != null && string.Equals(UsuarioDe(dueno), Yo(u), StringComparison.Ordinal));

    /// <summary>El dueño de un caso: el último reasignado o, si no, quien lo cargó.</summary>
    public static async Task<string?> DuenoAsync(OCRDbContext db, Guid caseCode, CancellationToken ct = default)
    {
        var reasignado = await db.Note.AsNoTracking()
            .Where(n => n.CaseCode == caseCode && n.Title == NotaDueno)
            .OrderByDescending(n => n.CreatedAt).Select(n => n.Detail).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(reasignado)) return UsuarioDe(reasignado);
        var creado = await db.Note.AsNoTracking()
            .Where(n => n.CaseCode == caseCode && n.Title == NotaContexto)
            .OrderBy(n => n.CreatedAt).Select(n => n.CreatedBy).FirstOrDefaultAsync(ct);
        return Dueno(creado);
    }

    /// <summary>
    /// Los casos de un usuario, para filtrar en la base (se traduce a SQL): si el caso se
    /// reasignó, manda la última reasignación; si no, quien lo cargó.
    /// </summary>
    public static Expression<Func<ProcessCase, bool>> DeUsuario(string usuario)
    {
        var u = UsuarioDe(usuario) ?? "\u0000";
        var marca = "|" + u;
        var marcaCorreo = "|" + u + DominioSalud;
        return c => c.Notes.Any(n => n.Title == NotaDueno)
            ? c.Notes.Where(n => n.Title == NotaDueno).OrderByDescending(n => n.CreatedAt).Select(n => n.Detail).FirstOrDefault() == u
            : c.Notes.Any(n => n.Title == NotaContexto && n.CreatedBy != null
                               && (n.CreatedBy.EndsWith(marca) || n.CreatedBy.EndsWith(marcaCorreo)));
    }
}
