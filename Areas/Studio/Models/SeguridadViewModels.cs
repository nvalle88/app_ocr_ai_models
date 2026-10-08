using app_ocr_ai_models.Services.Seguridad;

namespace app_ocr_ai_models.Areas.Studio.Models;

public sealed class SeguridadUsuariosVm
{
    public List<CuentaNexus> Cuentas { get; set; } = new();
    public string? Filtro { get; set; }
    public string? Mensaje { get; set; }
}

public sealed class SeguridadNuevoVm
{
    public List<RolNexus> Roles { get; set; } = new();
}

public sealed class SeguridadEditarVm
{
    public CuentaNexus Cuenta { get; set; } = default!;
    public List<RolNexus> Roles { get; set; } = new();
    /// <summary>Es la cuenta de quien está en la sesión: no se puede desactivar ni quitarse el Administrador.</summary>
    public bool EsYo { get; set; }
    public string? Mensaje { get; set; }
}

public sealed class SeguridadRolesVm
{
    public List<RolNexus> Roles { get; set; } = new();
    public string? Mensaje { get; set; }
}

public sealed class SeguridadRolVm
{
    public RolNexus Rol { get; set; } = default!;
    public string? Mensaje { get; set; }
}

public sealed class SeguridadBitacoraVm
{
    public List<BitacoraSeguridad> Filas { get; set; } = new();
    public string? Filtro { get; set; }

    /// <summary>La acción en palabras.</summary>
    public static string Accion(string a) => a switch
    {
        AccionSeguridad.Ingreso          => "Entró",
        AccionSeguridad.IngresoRechazado => "Ingreso rechazado",
        AccionSeguridad.IngresoEnEspera  => "Ingreso en espera (demasiados intentos)",
        AccionSeguridad.AltaUsuario      => "Alta de usuario",
        AccionSeguridad.CambioRoles      => "Cambio de roles",
        AccionSeguridad.Desactivar       => "Usuario desactivado",
        AccionSeguridad.Activar          => "Usuario activado",
        AccionSeguridad.CrearRol         => "Rol creado",
        AccionSeguridad.CambioPermisos   => "Cambio de funcionalidades del rol",
        AccionSeguridad.EliminarRol      => "Rol eliminado",
        AccionSeguridad.ReasignarCaso    => "Caso reasignado",
        _ => a
    };

    /// <summary>Las tres familias para colorear: entrar, rechazos y cambios.</summary>
    public static string Tono(string a) => a switch
    {
        AccionSeguridad.Ingreso => "is-ok",
        AccionSeguridad.IngresoRechazado or AccionSeguridad.IngresoEnEspera or AccionSeguridad.Desactivar
            or AccionSeguridad.EliminarRol => "is-err",
        _ => ""
    };
}
