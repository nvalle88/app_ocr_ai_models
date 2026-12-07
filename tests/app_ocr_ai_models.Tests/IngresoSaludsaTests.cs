using System.Security.Claims;
using app_ocr_ai_models.Services.Seguridad;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
    [InlineData("Studio", "TipoReembolso", "Index", Funcionalidades.TipoReembolsoVer)]
    [InlineData("Studio", "TipoReembolso", "Revisar", Funcionalidades.TipoReembolsoRevisar)]
    [InlineData("Studio", "TipoReembolso", "Lanzar", Funcionalidades.TipoReembolsoCorridas)]
    [InlineData("Studio", "TipoReembolsoReglas", "ListaAgregar", Funcionalidades.TipoReembolsoReglas)]
    [InlineData("Studio", "TipoReembolsoReglas", "PromptGuardar", Funcionalidades.TipoReembolsoIa)]
    [InlineData("Studio", "TipoReembolsoEnvios", "Config", Funcionalidades.TipoReembolsoZendesk)]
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
        Assert.False(Puede("Studio", "TipoReembolso", "Index"));        // clasificar el tipo es de otro rol
        Assert.False(Puede("Studio", "TipoReembolsoEnvios", "Index"));  // escribir en Zendesk: solo el Administrador
    }

    [Theory]
    // rol, revisar, reglas, prompt, corridas, Zendesk
    [InlineData(Funcionalidades.RolClasificador,       true,  false, false, false, false)]
    [InlineData(Funcionalidades.RolSupervisorTipo,     true,  false, false, true,  false)]
    [InlineData(Funcionalidades.RolAnalistaTipo,       false, true,  true,  true,  false)]
    [InlineData(Funcionalidades.RolResponsableZendesk, false, false, false, false, true)]
    [InlineData(Funcionalidades.RolConsultaTipo,       false, false, false, false, false)]
    public void Cada_rol_del_tipo_de_reembolso_hace_solo_su_tarea(string rol, bool revisa, bool reglas, bool prompt, bool corridas, bool zendesk)
    {
        var fs = Funcionalidades.RolesIniciales[rol];
        bool Puede(string c, string a) => Funcionalidades.Requeridas("Studio", c, a) is { } f && f.Any(fs.Contains);
        Assert.True(Puede("TipoReembolso", "Index"));                 // todos ven la bandeja
        Assert.True(Puede("TipoReembolsoReglas", "Index"));           // y los tipos con su medición
        Assert.Equal(revisa,   Puede("TipoReembolso", "Revisar"));
        Assert.Equal(reglas,   Puede("TipoReembolsoReglas", "ListaAgregar"));
        Assert.Equal(prompt,   Puede("TipoReembolsoReglas", "PromptGuardar"));
        Assert.Equal(corridas, Puede("TipoReembolso", "Lanzar"));
        Assert.Equal(zendesk,  Puede("TipoReembolsoEnvios", "Config"));
        Assert.False(Puede("AuditoriaCasos", "Index"));               // no son roles de auditoría
    }

    [Fact]
    public void Inicio_es_solo_de_quien_audita_y_los_demas_entran_a_su_modulo()
    {
        ClaimsPrincipal Con(params string[] fs) => new(new ClaimsIdentity(
            fs.Select(f => new Claim(Funcionalidades.TipoClaim, f)), "t"));
        var clasificador = Con(Funcionalidades.RolesIniciales[Funcionalidades.RolClasificador]);
        Assert.False(PermisosNexus.VeInicio(clasificador));
        Assert.Equal("/Studio/TipoReembolso", PermisosNexus.PrimerModulo(clasificador));
        Assert.True(PermisosNexus.VeInicio(Con(Funcionalidades.RolesIniciales[AccesoCasos.RolAuditor])));
        Assert.Null(PermisosNexus.PrimerModulo(Con()));
        var admin = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, AccesoCasos.RolAdministrador) }, "t"));
        Assert.True(PermisosNexus.VeInicio(admin));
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

    private sealed class Login : ILoginSaludsaService
    {
        public bool Habilitado { get; init; }
        public Task<ValidacionSaludsa> ValidarAsync(string usuario, string password, CancellationToken ct) => throw new NotSupportedException();
    }

    private static ClaimsPrincipal Con(string rol) => new(new ClaimsIdentity(
        new[] { new Claim(ClaimTypes.Role, rol) }
            .Concat((rol == AccesoCasos.RolAdministrador ? Array.Empty<string>() : Funcionalidades.RolesIniciales[rol])
                .Select(f => new Claim(Funcionalidades.TipoClaim, f))), "t"));

    [Fact]
    public void El_rol_Consulta_carga_y_mira_los_casos_sin_la_IA()
    {
        var acceso = new AccesoCasos(new Login { Habilitado = true });
        Assert.False(acceso.UsaIa(Con(AccesoCasos.RolConsulta)));
        Assert.True(acceso.UsaIa(Con(AccesoCasos.RolAuditor)));
        Assert.True(acceso.UsaIa(Con(AccesoCasos.RolSupervisor)));
        Assert.True(acceso.UsaIa(Con(AccesoCasos.RolAdministrador)));
        // Entra a Auditoría de Casos como el auditor: buscar, cargar y abrir el caso.
        Assert.Contains(Funcionalidades.AuditoriaCasos, Funcionalidades.RolesIniciales[AccesoCasos.RolConsulta]);
        // Apagado el ingreso de Salud, todos usan la IA, como antes.
        Assert.True(new AccesoCasos(new Login { Habilitado = false }).UsaIa(Con(AccesoCasos.RolConsulta)));
    }

    [Fact]
    public async Task Al_llegar_Usar_la_IA_la_reciben_una_vez_los_roles_que_ya_auditaban()
    {
        var sp = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging()
            .AddDbContext<app_ocr_ai_models.Data.ApplicationDbContext>(o => o.UseInMemoryDatabase("semilla-" + Guid.NewGuid()))
            .AddIdentityCore<IdentityUser>().AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<app_ocr_ai_models.Data.ApplicationDbContext>().Services
            .BuildServiceProvider();
        using var scope = sp.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        // Como está hoy producción: los roles con sus funcionalidades de antes, y uno hecho a mano en la pantalla.
        async Task<IdentityRole> Rol(string nombre, params string[] fs)
        {
            var r = new IdentityRole(nombre);
            await roles.CreateAsync(r);
            foreach (var f in fs) await roles.AddClaimAsync(r, new Claim(Funcionalidades.TipoClaim, f));
            return r;
        }
        await Rol(AccesoCasos.RolAdministrador);
        await Rol(AccesoCasos.RolSupervisor, Funcionalidades.AuditoriaCasos, Funcionalidades.AuditoriaTodos, Funcionalidades.Calidad);
        await Rol(AccesoCasos.RolAuditor, Funcionalidades.AuditoriaCasos, Funcionalidades.BibliotecaVer);
        var mesa = await Rol("Mesa", Funcionalidades.AuditoriaCasos);
        await Rol("Biblioteca", Funcionalidades.BibliotecaAdmin);

        async Task<List<string>> De(string nombre) =>
            (await roles.GetClaimsAsync((await roles.FindByNameAsync(nombre))!))
                .Where(c => c.Type == Funcionalidades.TipoClaim).Select(c => c.Value).ToList();

        await SeguridadNexus.SembrarAsync(scope.ServiceProvider, NullLogger.Instance);
        Assert.Contains(Funcionalidades.UsarIa, await De(AccesoCasos.RolSupervisor));
        Assert.Contains(Funcionalidades.UsarIa, await De(AccesoCasos.RolAuditor));
        Assert.Contains(Funcionalidades.UsarIa, await De("Mesa"));
        Assert.DoesNotContain(Funcionalidades.UsarIa, await De("Biblioteca"));      // no audita: no la necesita
        var consulta = await De(AccesoCasos.RolConsulta);                             // el rol nuevo, sin la IA
        Assert.Contains(Funcionalidades.AuditoriaCasos, consulta);
        Assert.DoesNotContain(Funcionalidades.UsarIa, consulta);

        // El administrador le quita la IA a un rol: la siguiente vez que arranca la app no se la vuelve a poner.
        await roles.RemoveClaimAsync(mesa, new Claim(Funcionalidades.TipoClaim, Funcionalidades.UsarIa));
        await SeguridadNexus.SembrarAsync(scope.ServiceProvider, NullLogger.Instance);
        Assert.DoesNotContain(Funcionalidades.UsarIa, await De("Mesa"));
        Assert.Single(await De(AccesoCasos.RolAuditor), Funcionalidades.UsarIa);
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
