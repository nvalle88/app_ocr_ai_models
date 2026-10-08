using System.Security.Claims;
using app_ocr_ai_models.Services.Seguridad;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El ingreso con usuario de red: qué respuesta del servidor de autorización deja
// entrar, quién ve qué pantalla, de quién es cada caso y el tope de intentos.
// =============================================================================
public class IngresoSaludsaTests
{
    private const string TokenDeYvalle =
        "{\"access_token\":\"abc\",\"token_type\":\"bearer\",\"user_data\":\"{\\\"Id\\\":7,\\\"NombreUsuario\\\":\\\"YValle\\\",\\\"NombreCompleto\\\":\\\"Nestor Valle\\\",\\\"Identificacion\\\":\\\"0900000000\\\"}\"}";

    [Fact]
    public void Con_token_de_la_misma_persona_entra_con_su_nombre()
    {
        var v = LoginSaludsaService.Interpretar("yvalle", 200, TokenDeYvalle);
        Assert.True(v.Valida);
        Assert.Equal("Nestor Valle", v.Persona!.NombreCompleto);
        Assert.Equal("yvalle", v.Persona.Usuario);
    }

    [Fact]
    public void Un_token_de_otra_cuenta_no_deja_entrar()
    {
        // Las cuentas técnicas reciben token sin comprobar la clave y con un usuario fijo en user_data.
        var tecnica = "{\"access_token\":\"abc\",\"user_data\":\"{\\\"Id\\\":\\\"f4c2\\\",\\\"NombreUsuario\\\":\\\"f4c2d7a1b3e9490ca7f5b1d023e4a179\\\"}\"}";
        Assert.False(LoginSaludsaService.Interpretar("usrtecnico", 200, tecnica).Valida);
        Assert.False(LoginSaludsaService.Interpretar("otro", 200, TokenDeYvalle).Valida);
        Assert.False(LoginSaludsaService.Interpretar("yvalle", 200, "{\"access_token\":\"abc\"}").Valida);
    }

    [Fact]
    public void Credenciales_malas_son_un_rechazo_con_motivo()
    {
        var v = LoginSaludsaService.Interpretar("yvalle", 400, "{\"error\":\"invalid_grant\",\"error_description\":\"No existe el usuario especificado\"}");
        Assert.False(v.Valida);
        Assert.Equal("No existe el usuario especificado", v.Motivo);
    }

    [Theory]
    [InlineData(400, "{\"error\":\"invalid_clientId\",\"error_description\":\"Invalid client_id\"}")]
    [InlineData(500, "{}")]
    [InlineData(200, "<html>caido</html>")]
    [InlineData(503, "")]
    public void Si_el_servicio_falla_no_se_culpa_a_la_contrasena(int codigo, string cuerpo)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LoginSaludsaService.Interpretar("yvalle", codigo, cuerpo));
        Assert.Equal(LoginSaludsaService.NoDisponible, ex.Message);
    }

    [Theory]
    [InlineData("yvalle", "yvalle")]
    [InlineData("YValle", "yvalle")]
    [InlineData("SALUDSA\\yvalle", "yvalle")]
    [InlineData("yvalle@saludsa.com.ec", "yvalle")]
    [InlineData("  yvalle  ", "yvalle")]
    public void El_usuario_de_red_se_escribe_de_varias_formas(string escrito, string esperado)
    {
        Assert.Equal(esperado, LoginSaludsaService.Normalizar(escrito));
        Assert.Equal(esperado, AccesoCasos.UsuarioDe(escrito));
    }

    [Fact]
    public void El_dueno_del_caso_es_el_mismo_con_correo_o_con_usuario()
    {
        Assert.Equal("yvalle", AccesoCasos.Dueno("auditoria-casos|yvalle@saludsa.com.ec"));
        Assert.Equal("yvalle", AccesoCasos.Dueno("auditoria-casos|yvalle"));
        // Un correo de fuera de Salud no se recorta: no se confunde con un usuario de red.
        Assert.Equal("consultor@gmail.com", AccesoCasos.Dueno("auditoria-casos|consultor@gmail.com"));
        Assert.Null(AccesoCasos.Dueno(null));
    }

    [Theory]
    [InlineData("Studio", "AuditoriaCasos", "Caso", Funcionalidades.AuditoriaCasos)]
    [InlineData("Studio", "Anexos", "Documento", Funcionalidades.AuditoriaCasos)]
    [InlineData("Studio", "Anexos", "Index", Funcionalidades.BibliotecaVer)]
    [InlineData("Studio", "Seguridad", "Usuarios", Funcionalidades.Seguridad)]
    [InlineData("", "Nexus", "DownloadCaseDocument", Funcionalidades.AuditoriaCasos)]
    [InlineData("", "Nexus", "GetNotes", Funcionalidades.CasosHistorico)]
    [InlineData("", "Mantenedores", "Config", Funcionalidades.Configuracion)]
    public void Cada_pantalla_pide_su_funcionalidad(string area, string controlador, string accion, string debeIncluir)
    {
        Assert.Contains(debeIncluir, Funcionalidades.Requeridas(area, controlador, accion)!);
    }

    [Fact]
    public void Un_auditor_no_entra_a_lo_que_no_es_suyo()
    {
        var auditor = Funcionalidades.RolesIniciales[AccesoCasos.RolAuditor];
        bool Puede(string area, string c, string a) =>
            Funcionalidades.Requeridas(area, c, a) is { } f && (f.Length == 0 || f.Any(auditor.Contains));
        Assert.True(Puede("Studio", "AuditoriaCasos", "Index"));
        Assert.True(Puede("", "Home", "Index"));
        Assert.True(Puede("", "Nexus", "DownloadCaseDocument"));
        Assert.False(Puede("", "Nexus", "GetNotes"));           // notas de cualquier caso
        Assert.False(Puede("", "Nexus", "DeleteNote"));         // con esto se robaba un caso
        Assert.False(Puede("Studio", "Sobres", "Index"));
        Assert.False(Puede("Studio", "Anexos", "Cargar"));
        Assert.False(Puede("Studio", "Seguridad", "Usuarios"));
        Assert.False(Puede("", "Commerce", "Index"));           // la plantilla de demo: cerrada
    }

    [Fact]
    public void El_administrador_puede_todo_y_un_rol_solo_lo_suyo()
    {
        var admin = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, AccesoCasos.RolAdministrador) }, "t"));
        var auditor = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Role, AccesoCasos.RolAuditor),
            new Claim(Funcionalidades.TipoClaim, Funcionalidades.AuditoriaCasos)
        }, "t"));
        var anonimo = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.True(PermisosNexus.Tiene(admin, Funcionalidades.Seguridad));
        Assert.True(PermisosNexus.Tiene(auditor, Funcionalidades.AuditoriaCasos));
        Assert.False(PermisosNexus.Tiene(auditor, Funcionalidades.AuditoriaTodos));
        Assert.False(PermisosNexus.Tiene(anonimo, Funcionalidades.AuditoriaCasos));
    }

    [Fact]
    public void Cinco_fallos_ponen_en_espera_y_entrar_limpia()
    {
        var t = new IntentosIngreso(new MemoryCache(new MemoryCacheOptions()));
        for (var i = 0; i < IntentosIngreso.MaximoPorUsuario - 1; i++) t.Fallo("jperez", "10.0.0.1");
        Assert.False(t.Bloqueado("jperez", "10.0.0.1"));
        t.Fallo("jperez", "10.0.0.1");
        Assert.True(t.Bloqueado("jperez", "10.0.0.2"));    // por usuario, venga de donde venga
        Assert.False(t.Bloqueado("otro", "10.0.0.9"));
        t.Exito("jperez");
        Assert.False(t.Bloqueado("jperez", "10.0.0.2"));
    }

    [Fact]
    public void La_persona_del_directorio_se_lee_de_lo_que_responde_Armonix()
    {
        var p = DirectorioSaludsaService.LeerPersona("jperez",
            "{\"Nombres\":\"Juan Pérez\",\"Correo\":\"jperez@saludsa.com.ec\",\"Cargo\":\"Auditor médico\",\"Departamento\":\"Reembolsos\"}");
        Assert.NotNull(p);
        Assert.Equal("Juan Pérez", p!.NombreCompleto);
        Assert.Equal("jperez", p.Usuario);
        Assert.Null(DirectorioSaludsaService.LeerPersona("x", "null"));
        Assert.Null(DirectorioSaludsaService.LeerPersona("x", "\"Error interno\""));
    }
}
