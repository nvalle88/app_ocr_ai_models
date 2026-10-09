using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Prestadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Red del plan por RUC: con el plan, la versión y el nivel del contrato del caso, cada prestador que facturó
// sale EN SU RED, FUERA DE SU RED, DE SU NIVEL o NIVEL SUPERIOR. Las respuestas son las que devolvió la consulta
// de buscar_prestador_convenio el 8-oct-2026 para los casos de ese día (recortadas a los campos que se leen).
// =============================================================================
public class RedDelPlanTests
{
    private static readonly PlanDelCaso Sky = new("IND", "SKY50PLUS-500", 32, "Sky 50 Plus", 4, "95573.00", "521615", "SIERRA");
    private static readonly PlanDelCaso Practico = new("IND", "N3-D-S", 33, "Practico 3D Sierra", 3, null, "4048913", "SIERRA");

    private const string RedPropia = "1 encontrados. Se pidio un prestador concreto: salen todos sus estados. Su plan tiene red propia: manda SuRed.";
    private const string SinRedPropia = "2 encontrados. Se pidio un prestador concreto: salen todos sus estados. Su plan no tiene red propia: decide el convenio.";

    private static string Respuesta(params string[] filas) => $$"""{"rowCount":{{filas.Length}},"rows":[{{string.Join(",", filas)}}]}""";

    private static string Fila(int convenio, string prestador, string convenioEstado, string? suRed, int? desde, int? hasta, string? como = null, string tipo = "Clínica/Hospital") =>
        $$"""{"NumeroConvenio":{{convenio}},"Ruc":"0992714131001","Prestador":"{{prestador}}","TipoPrestador":"{{tipo}}","Convenio":"{{convenioEstado}}","SuRed":{{(suRed == null ? "null" : "\"" + suRed + "\"")}},"QueSignifica":"x","NivelDesde":{{(desde?.ToString() ?? "null")}},"NivelHasta":{{(hasta?.ToString() ?? "null")}},"ComoSeBusco":{{(como == null ? "null" : "\"" + como + "\"")}}}""";

    private static PrestadorVerificado Evaluado(RedDelPlan red)
    {
        var p = new PrestadorVerificado { Ruc = "0992714131001", Nombre = "SAVERCORP S.A." };
        ReglasPrestador.Evaluar(p, null, null, null, null, null, new DateTime(2026, 10, 8), red);
        return p;
    }

    [Fact]
    public void En_su_red_es_verde_y_sin_aviso()
    {
        var red = ReglasPrestador.LeerRed(Respuesta(Fila(61097, "MILYK S.A.", "EN CONVENIO", "EN SU RED", 3, 3, RedPropia)), Sky, 4, null);
        Assert.Equal(1, red.Modelo);
        Assert.Equal("Sky 50 Plus", red.Plan);
        var p = Evaluado(red);
        var f = Assert.Single(p.Fuentes);
        Assert.Equal("Red del plan", f.Nombre);
        Assert.Equal("ok", f.Tono);
        Assert.Equal("en la red del plan Sky 50 Plus («Milyk S.A.»): va con el porcentaje CON convenio", f.Resumen);
        Assert.Empty(p.Alertas);
        Assert.Equal("ok", p.Tono);
    }

    [Fact]
    public void Con_convenio_pero_fuera_de_la_red_del_plan_es_aviso()
    {
        // Savercorp en NA-2888327: dos convenios, los dos EN CONVENIO y FUERA DE SU RED del plan Sky.
        var red = ReglasPrestador.LeerRed(Respuesta(Fila(64158, "SAVERCORP S.A.", "EN CONVENIO", "FUERA DE SU RED", 5, 5, RedPropia, "Centro de Médicos"),
                                                    Fila(5101481, "SAVERCORP S.A.", "EN CONVENIO", "FUERA DE SU RED", 5, 5, tipo: "Clínica/Hospital")), Sky, 4, null);
        var p = Evaluado(red);
        Assert.Equal("«Savercorp S.A.» (centro de médicos): fuera de su red (no está en ninguna red) · «Savercorp S.A.» (clínica/hospital): fuera de su red (no está en ninguna red)", p.Fuentes[0].Resumen);
        var a = Assert.Single(p.Alertas);
        Assert.Equal("warn", a.Tono);
        Assert.Equal(FuentesPrestador.Red, a.Fuente);
        Assert.Contains("porcentaje SIN convenio", a.Texto);
        Assert.StartsWith("ninguno de sus convenios está en la red del plan Sky 50 Plus", a.Texto);
        Assert.Equal("warn", p.Tono);
    }

    [Fact]
    public void Con_las_redes_de_Armonix_el_texto_muestra_la_evidencia()
    {
        // NA-2888327, plan Sky (redes SKY y STAR). Pico Loor está en SKY y STAR, y además en 65PLUS, OPTIMUS-RED-DD y POOL-STAR.
        var en = ReglasPrestador.LeerRed(Respuesta(Fila(69883, "PICO LOOR GABRIELA ESTEFANIA", "EN CONVENIO", "EN SU RED", 4, 7, RedPropia)), Sky, 4, null);
        en.RedesDelPlan = new() { "SKY", "STAR" };
        en.Convenios[0].Redes = new() { "65PLUS", "OPTIMUS-RED-DD", "POOL-STAR", "SKY", "STAR" };
        Assert.Equal("en su red: en Armonix «Pico Loor Gabriela Estefania» está en SKY y STAR (y en 3 redes más), redes del plan Sky 50 Plus: va con el porcentaje CON convenio",
                     Evaluado(en).Fuentes[0].Resumen);

        // Savercorp: el centro médico (64158) no está en ninguna red y la clínica (5101481) solo en PRO, que un plan Sky no usa.
        var fuera = ReglasPrestador.LeerRed(Respuesta(Fila(64158, "SAVERCORP S.A.", "EN CONVENIO", "FUERA DE SU RED", 5, 5, RedPropia, "Centro de Médicos"),
                                                      Fila(5101481, "SAVERCORP S.A.", "EN CONVENIO", "FUERA DE SU RED", 5, 5, tipo: "Clínica/Hospital")), Sky, 4, null);
        fuera.RedesDelPlan = new() { "SKY", "STAR" };
        fuera.Convenios[1].Redes = new() { "PRO" };
        Assert.Equal("«Savercorp S.A.» (centro de médicos): fuera de su red (no está en ninguna red) · «Savercorp S.A.» (clínica/hospital): fuera de su red (está en PRO); el plan Sky 50 Plus usa las redes SKY y STAR",
                     Evaluado(fuera).Fuentes[0].Resumen);

        // Registrado como «No Convenio»: el número va con su estado, no como si fuera un convenio.
        var nc = ReglasPrestador.LeerRed(Respuesta(Fila(67658, "GARCIA VELASQUEZ MARIA ELOISA", "SIN CONVENIO", "FUERA DE SU RED", 1, 7, RedPropia)), Sky, 4, null);
        nc.RedesDelPlan = new() { "SKY", "STAR" };
        Assert.Equal("fuera de su red: en Armonix «Garcia Velasquez Maria Eloisa» (sin convenio) no está en ninguna red; el plan Sky 50 Plus usa las redes SKY y STAR",
                     Evaluado(nc).Fuentes[0].Resumen);

        // Sin convenio con Salud, en un plan con red propia.
        var sin = ReglasPrestador.LeerRed(Respuesta(), Sky, 4, modeloSinFilas: 1);
        sin.RedesDelPlan = new() { "SKY", "STAR" };
        Assert.Equal("fuera de su red: no tiene convenio con Salud; el plan Sky 50 Plus usa las redes SKY y STAR", Evaluado(sin).Fuentes[0].Resumen);
    }

    // Arboleda (8-oct-2026): el RUC 1391914660001 tiene dos convenios activos con el mismo nombre de empresa.
    private static ConveniosNuestros Arboleda() => new() { Convenios = new()
    {
        new ConvenioNuestro { NumeroConvenio = 5097608, Estado = 1, TipoPrestador = "Clínica/Hospital", NombreComercial = "Hospital General Arboleda", NombrePrestador = "CENTRO MEDICO Y SERVICIOS HOSPITALARIOS ARBOLEDA" },
        new ConvenioNuestro { NumeroConvenio = 69929, Estado = 1, TipoPrestador = "Centro de Médicos", NombreComercial = "Centro de Especialidades Arboleda", NombrePrestador = "CENTRO MEDICO Y SERVICIOS HOSPITALARIOS ARBOLEDA" },
    } };
    private static readonly PlanDelCaso Esencial = new("IND", "ESEN-S", 33, "ESENCIAL 3D", 3, null, "1", "SIERRA");
    // La consulta de la red los devuelve primero el centro médico (sin nivel), luego la clínica.
    private static RedDelPlan RedArboleda() => ReglasPrestador.LeerRed(Respuesta(
        Fila(69929, "CENTRO MEDICO Y SERVICIOS HOSPITALARIOS ARBOLEDA", "EN CONVENIO", null, 3, 3, SinRedPropia, "Centro de Médicos"),
        Fila(5097608, "CENTRO MEDICO Y SERVICIOS HOSPITALARIOS ARBOLEDA", "EN CONVENIO", "DE SU NIVEL", 3, 3)), Esencial, 3, null);

    [Fact]
    public void Con_varios_convenios_se_muestran_todos_con_su_tipo()
    {
        // Arboleda: dos convenios con nombres distintos. No se elige uno: se dicen los dos, y en la red el resultado de cada uno.
        var p = new PrestadorVerificado { Ruc = "1391914660001", Nombre = "Hospital General Arboleda" };
        ReglasPrestador.Evaluar(p, null, null, Arboleda(), null, null, new DateTime(2026, 10, 8), RedArboleda());

        Assert.Equal("RUC 1391914660001 en convenio como «Hospital General Arboleda» (clínica/hospital), «Centro de Especialidades Arboleda» (centro de médicos)",
                     p.Fuentes.Single(f => f.Fuente == FuentesPrestador.Nuestra).Resumen);
        var red = p.Fuentes.Single(f => f.Fuente == FuentesPrestador.Red);
        Assert.Equal("«Centro de Especialidades Arboleda» (centro de médicos): en convenio · «Hospital General Arboleda» (clínica/hospital): de su nivel (nivel 3 a 3); el contrato es de nivel 3",
                     red.Resumen);
        Assert.Equal("ok", red.Tono);
        Assert.Empty(p.Alertas);
    }

    [Fact]
    public void Con_el_mismo_nombre_va_un_solo_nombre_con_los_dos_tipos()
    {
        Assert.Equal("«Hospital del Río» (clínica/hospital y centro de médicos)",
                     ReglasPrestador.ListaDeConvenios(new[] { ("Hospital del Río", (string?)"Clínica/Hospital"), ("Hospital del Río", "Centro de Médicos") }));
        Assert.Equal("«Hospital General Arboleda» (clínica/hospital), «Centro de Especialidades Arboleda» (centro de médicos)",
                     ReglasPrestador.ListaDeConvenios(new[] { ("Hospital General Arboleda", (string?)"Clínica/Hospital"), ("Centro de Especialidades Arboleda", "Centro de Médicos") }));
    }

    [Fact]
    public void Plan_tradicional_de_su_nivel_y_el_segundo_convenio_se_cuenta()
    {
        // Hospital del Río en NA-2986564 (Práctico 3D, contrato de nivel 3).
        var red = ReglasPrestador.LeerRed(Respuesta(Fila(61195, "HOSPITAL DEL RIO HOSPIRIO S A", "EN CONVENIO", "DE SU NIVEL", 3, 5, SinRedPropia),
                                                    Fila(5096199, "HOSPITAL DEL RIO HOSPIRIO S A", "EN CONVENIO", null, 3, 4, tipo: "Centro de Médicos")), Practico, 3, null);
        Assert.Equal(0, red.Modelo);
        var p = Evaluado(red);
        Assert.Equal("ok", p.Fuentes[0].Tono);
        Assert.Equal("«Hospital del Rio Hospirio S A» (clínica/hospital): de su nivel (nivel 3 a 5) · «Hospital del Rio Hospirio S A» (centro de médicos): en convenio; el contrato es de nivel 3",
                     p.Fuentes[0].Resumen);
        Assert.Empty(p.Alertas);
    }

    [Fact]
    public void Nivel_superior_al_del_contrato_es_aviso_con_la_diferencia()
    {
        var red = ReglasPrestador.LeerRed(Respuesta(Fila(7001, "CLINICA X", "EN CONVENIO", "NIVEL SUPERIOR AL DE SU PLAN", 5, 7, SinRedPropia)), Practico, 3, null);
        var p = Evaluado(red);
        Assert.Equal("warn", p.Fuentes[0].Tono);
        var a = Assert.Single(p.Alertas);
        Assert.Equal("el prestador es de nivel 5 a 7 y el contrato de nivel 3: el plan reconoce los valores de su nivel, y en una hospitalización el porcentaje baja por cada nivel de diferencia (2)", a.Texto);
    }

    [Fact]
    public void Sin_convenio_en_un_plan_con_red_propia_es_aviso_y_en_uno_tradicional_no()
    {
        // Un RUC que no está en Co03Convenio no trae filas: si el plan tiene red propia lo dice la consulta aparte.
        var conRed = Evaluado(ReglasPrestador.LeerRed(Respuesta(), Sky, 4, modeloSinFilas: 1));
        Assert.Equal("no está en la red del plan Sky 50 Plus: no tiene convenio con Salud", conRed.Fuentes[0].Resumen);
        Assert.Equal("warn", conRed.Fuentes[0].Tono);
        Assert.Single(conRed.Alertas);

        var tradicional = Evaluado(ReglasPrestador.LeerRed(Respuesta(), Practico, 3, modeloSinFilas: 0));
        Assert.Equal("no tiene convenio con Salud: en el plan Practico 3D Sierra va con el porcentaje SIN convenio", tradicional.Fuentes[0].Resumen);
        Assert.Equal("muted", tradicional.Fuentes[0].Tono);
        Assert.Empty(tradicional.Alertas);
    }

    [Fact]
    public void Sin_convenio_en_un_plan_sin_red_propia_es_informativo()
    {
        var red = ReglasPrestador.LeerRed(Respuesta(Fila(67658, "GARCIA VELASQUEZ MARIA ELOISA", "SIN CONVENIO", null, 1, 7, SinRedPropia)), Practico, 3, null);
        var p = Evaluado(red);
        Assert.Equal("«Garcia Velasquez Maria Eloisa» (sin convenio); el plan Practico 3D Sierra no tiene red propia: va con el porcentaje SIN convenio", p.Fuentes[0].Resumen);
        Assert.Equal("muted", p.Fuentes[0].Tono);
        Assert.Empty(p.Alertas);
    }

    [Fact]
    public void Una_respuesta_con_error_no_se_toma_por_buena()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ReglasPrestador.LeerRed("""{"error":"SqlException","message":"timeout"}""", Sky, 4, null));
    }

    [Fact]
    public void El_texto_para_el_modelo_dice_que_la_red_ya_esta_resuelta_y_que_no_es_fraude()
    {
        var p = Evaluado(ReglasPrestador.LeerRed(Respuesta(Fila(64158, "SAVERCORP S.A.", "EN CONVENIO", "FUERA DE SU RED", 5, 5, RedPropia)), Sky, 4, null));
        var t = ReglasPrestador.TextoParaModelo(new[] { p })!;
        Assert.Contains("verificados contra el SRI, nuestra base, ARCSA, ACESS y la red del plan", t);
        Assert.Contains("· Red del plan: fuera de la red del plan Sky 50 Plus («Savercorp S.A.»)", t);
        Assert.Contains("· AVISO (Red del plan): fuera de la red del plan Sky 50 Plus", t);
        Assert.Contains("no es fraude", t);

        // Sin la red (caso sin plan resuelto), el texto queda como estaba.
        var sinRed = new PrestadorVerificado { Ruc = "1792758270001", Nombre = "X" };
        Assert.Contains("verificados contra el SRI, nuestra base, ARCSA y ACESS)", ReglasPrestador.TextoParaModelo(new[] { sinRed })!);
        Assert.DoesNotContain("Red del plan", ReglasPrestador.TextoParaModelo(new[] { sinRed })!);
    }

    [Fact]
    public void La_clave_lleva_el_contrato_y_cabe_en_la_columna()
    {
        var k1 = VerificacionPrestadorService.ClaveRed("0992714131001", Sky);
        var k2 = VerificacionPrestadorService.ClaveRed("0992714131001", Sky with { CodigoContrato = "1.00" });
        Assert.True(k1.Length <= 40);
        Assert.StartsWith("0992714131001|", k1);
        Assert.NotEqual(k1, k2);
        Assert.Equal(k1, VerificacionPrestadorService.ClaveRed("0992714131001", Sky));
    }

    // ── En el servicio ──
    private sealed class GobiernoVacio : IConsultorGobierno
    {
        public Task<SriContribuyente?> SriContribuyenteAsync(string ruc, CancellationToken ct) => Task.FromResult<SriContribuyente?>(new SriContribuyente { Estado = "ACTIVO", ActividadPrincipal = "ACTIVIDADES DE HOSPITALES" });
        public Task<List<SriEstablecimiento>?> SriEstablecimientosAsync(string ruc, CancellationToken ct) => Task.FromResult<List<SriEstablecimiento>?>(new());
        public Task<ArcsaConsulta> ArcsaPermisosAsync(string ruc, IReadOnlyCollection<string> est, CancellationToken ct) => Task.FromResult(new ArcsaConsulta());
        public Task<AcessProfesional?> AcessTitulosAsync(string cedula, CancellationToken ct) => Task.FromResult<AcessProfesional?>(null);
    }

    private static (VerificacionPrestadorService svc, ApplicationDbContext cal, OCRDbContext ocr) Servicio()
    {
        var cal = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase("red-" + Guid.NewGuid()).Options);
        var ocr = new OCRDbContext(new DbContextOptionsBuilder<OCRDbContext>().UseInMemoryDatabase("red-ocr-" + Guid.NewGuid()).Options);
        var svc = new VerificacionPrestadorService(cal, ocr, new GobiernoVacio(), new ConfigurationBuilder().Build(),
                                                   NullLogger<VerificacionPrestadorService>.Instance, () => new DateTime(2026, 10, 8, 12, 0, 0));
        return (svc, cal, ocr);
    }

    private static readonly FacturaDelCaso Factura = new("0992714131001", "SAVERCORP S.A.", "HOSPITAL", "001-001-000000001", null, null);

    [Fact]
    public async Task Sin_plan_no_se_consulta_la_red()
    {
        var (svc, cal, _) = Servicio();
        var r = await svc.VerificarAsync(new[] { Factura }, false, default);
        Assert.DoesNotContain(r[0].Fuentes, f => f.Fuente == FuentesPrestador.Red);
        Assert.False(await cal.VerificacionPrestador.AnyAsync(v => v.Fuente == FuentesPrestador.Red));
    }

    [Fact]
    public async Task Si_la_red_no_se_puede_consultar_queda_sin_validar_y_lo_demas_sigue()
    {
        // Sin la tool en el catálogo (ni SaludReclamos): la red falla sola, avisada, y se reintenta pronto.
        var (svc, cal, _) = Servicio();
        var r = await svc.VerificarAsync(new[] { Factura }, false, default, plan: Sky);
        var red = r[0].Fuentes.Single(f => f.Fuente == FuentesPrestador.Red);
        Assert.Equal("sin", red.Tono);
        Assert.Contains(r[0].Alertas, a => a.Fuente == FuentesPrestador.Red && a.Texto.StartsWith("no se pudo consultar Red del plan"));
        Assert.Equal("ok", r[0].Fuentes.Single(f => f.Fuente == FuentesPrestador.Sri).Tono);
        var fila = await cal.VerificacionPrestador.SingleAsync(v => v.Fuente == FuentesPrestador.Red);
        Assert.Null(fila.Json);
        Assert.Equal(VerificacionPrestadorService.ClaveRed(Factura.Ruc, Sky), fila.Clave);
        Assert.Equal(new DateTime(2026, 10, 8, 12, 2, 0), fila.VenceEn);
    }

    [Fact]
    public async Task El_plan_sale_de_la_ficha_del_caso_con_el_nivel_del_contrato()
    {
        var (svc, _, ocr) = Servicio();
        var caso = Guid.NewGuid();
        ocr.Note.Add(new app_tramites.Models.ModelAi.Note
        {
            CaseCode = caso, Title = "FichaAfiliado", CreatedAt = DateTime.UtcNow, CreatedBy = "t",
            Detail = """{"NumeroContrato":"521615","CodigoContrato":"95573.00","Producto":"IND","Region":"SIERRA","NivelContrato":4,"CodigoPlanInterno":"SKY50PLUS-500","VersionPlan":32,"NombrePlan":"SKY50PLUS-500","NombreComercial":"Sky 50 Plus"}"""
        });
        await ocr.SaveChangesAsync();
        Assert.Equal(Sky, await svc.PlanDelCasoAsync(caso, default));

        // Ficha sin plan resuelto: no hay red que mirar.
        var otro = Guid.NewGuid();
        ocr.Note.Add(new app_tramites.Models.ModelAi.Note { CaseCode = otro, Title = "FichaAfiliado", CreatedAt = DateTime.UtcNow, CreatedBy = "t", Detail = """{"NumeroContrato":"1"}""" });
        await ocr.SaveChangesAsync();
        Assert.Null(await svc.PlanDelCasoAsync(otro, default));
    }
}
