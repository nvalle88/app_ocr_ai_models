using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Prestadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// REQ-046y — Verificación de prestadores: cómo se lee lo que devuelve cada sitio (respuestas
// REALES capturadas el 6-oct-2026), qué alertas salen, y que lo consultado se guarde y no se
// vuelva a pedir hasta que venza; si la fuente falla, se muestra lo anterior con su fecha.
// =============================================================================
public class VerificacionPrestadorTests
{
    // Respuestas reales (recortadas) de los servicios públicos.
    private const string SriVozandes = """
        [{"numeroRuc":"1792758270001","razonSocial":"CORPORACION HVQ S A","estadoContribuyenteRuc":"ACTIVO","actividadEconomicaPrincipal":"ACTIVIDADES A CORTO Y A LARGO PLAZO DE LOS HOSPITALES ESPECIALIZADOS, ES DECIR, ACTIVIDADES MÉDICAS, DE DIAGNÓSTICO Y DE TRATAMIENTO.","tipoContribuyente":"SOCIEDAD","regimen":"GENERAL","obligadoLlevarContabilidad":"SI","informacionFechasContribuyente":{"fechaInicioActividades":"2017-05-18 00:00:00.0","fechaCese":"","fechaReinicioActividades":"","fechaActualizacion":"2026-10-01 16:50:05.0"},"representantesLegales":[{"identificacion":"0501378160","nombre":"PACHECO CERDA MARIELA JIMENA"}],"motivoCancelacionSuspension":null,"contribuyenteFantasma":"NO","transaccionesInexistente":"NO"}]
        """;
    private const string SriEstVozandes = """
        [{"nombreFantasiaComercial":"HOSPITAL VOZANDES QUITO HVQ S A","tipoEstablecimiento":"MAT","direccionCompleta":"PICHINCHA / QUITO / RUMIPAMBA / VILLALENGUA OE2-37 Y 10 DE AGOSTO","estado":"ABIERTO","numeroEstablecimiento":"001","matriz":"SI"},
         {"nombreFantasiaComercial":"CENTRO DE MEDICINA FAMILIAR VO","tipoEstablecimiento":"OFI","direccionCompleta":"PICHINCHA / QUITO / CALDERON","estado":"CERRADO","numeroEstablecimiento":"003","matriz":"NO"}]
        """;
    private const string ArcsaDifare = """
        [{"id":"38877","ruc_rise":"0990858322001","numero_establecimiento":"237","razon_social":"DISTRIBUIDORA FARMACEUTICA ECUATORIANA DIFARE S.A.","observacion":null},
         {"id":"38869","ruc_rise":"0990858322001","numero_establecimiento":"24","razon_social":"DISTRIBUIDORA FARMACEUTICA ECUATORIANA DIFARE S.A.","observacion":"Cambio de Representante legal GLPI - ID 64664"}]
        """;
    private const string ArcsaDetalle237 = """
        <table><tr><td>NÚMERO DE PERMISO DE FUNCIONAMIENTO</td><td>ARCSA-2015-14.5.1-0000887</td></tr>
        <tr><td>FECHA DE EMISIÓN DEL PERMISO</td><td>05-06-2015</td></tr><tr><td>RUC</td><td>0990858322001</td></tr>
        <tr><td>ESTABLECIMIENTO</td><td>237</td></tr><tr><td>FECHA DE VIGENCIA DEL PERMISO</td><td>05-06-2016</td></tr>
        <tr><td>TIPO DE ESTABLECIMIENTO</td><td>ESTABLECIMIENTOS FARMACÉUTICOS</td><td>CADUCADO</td><td>SI</td><td>CORREO ELECTRÓNICO</td><td>x@y.com</td></tr>
        <tr><td>DIRECCIÓN</td><td>SUBTENIENTE MICHELENA 535 SARGENTO GRAU</td></tr></table>
        """;
    private const string AcessTenorio = """
        <div>Nombres: <b>TENORIO NARVAEZ JUAN DORIAN</b></div>
        <table><tr><th colspan="9">TÍTULOS REGISTRADOS</th></tr>
        <tr><th>Título</th><th>Nivel</th><th>Institución de Educación Superior</th><th>Tipo</th><th>Fecha de Graduación</th><th>Reconocido Por</th><th>Número de Registro</th><th>Profesión/Especialidad</th><th>Fecha de Registro</th></tr>
        <tr><td>ESPECIALISTA EN OBSTETRICIA Y GINECOLOGIA</td><td>CUARTO NIVEL</td><td>UNIVERSIDAD DE CHILE</td><td>EXTRANJERO</td><td></td><td></td><td>7451R-12-4027</td><td>GINECOLOGIA Y OBSTETRICIA</td><td>2017-01-24</td></tr>
        <tr><td>MEDICO</td><td>TERCER NIVEL</td><td>UNIVERSIDAD DE CUENCA</td><td>NACIONAL</td><td>2006-08-10</td><td></td><td>1007-06-719683</td><td>MEDICO/A</td><td>2017-01-23</td></tr></table>
        """;

    // ── Lectura de las respuestas ──
    [Fact]
    public void Lee_el_contribuyente_del_SRI()
    {
        var c = LectorGobierno.SriContribuyente(SriVozandes)!;
        Assert.Equal("CORPORACION HVQ S A", c.RazonSocial);
        Assert.Equal("ACTIVO", c.Estado);
        Assert.Equal("2017-05-18", c.FechaInicio);
        Assert.Null(c.FechaCese);
        Assert.False(c.Fantasma);
        Assert.Single(c.RepresentantesLegales);
        Assert.Null(LectorGobierno.SriContribuyente("[]"));
        Assert.Null(LectorGobierno.SriContribuyente(""));
    }

    [Fact]
    public void Lee_los_establecimientos_del_SRI_y_el_de_la_factura()
    {
        var e = LectorGobierno.SriEstablecimientos(SriEstVozandes);
        Assert.Equal(2, e.Count);
        Assert.Equal("ABIERTO", e[0].Estado);
        Assert.True(e[0].Matriz);
        Assert.Equal("001", LectorGobierno.EstablecimientoDeFactura("001-040-000006396"));
        Assert.Null(LectorGobierno.EstablecimientoDeFactura("factura 123"));
        Assert.Equal(LectorGobierno.NormalizarEstablecimiento("237"), LectorGobierno.NormalizarEstablecimiento("0237"));
    }

    [Fact]
    public void Lee_la_lista_y_el_detalle_de_ARCSA()
    {
        var lista = LectorGobierno.ArcsaLista(ArcsaDifare);
        Assert.Equal(2, lista.Count);
        var p = lista[0];
        LectorGobierno.ArcsaDetalle(ArcsaDetalle237, p);
        Assert.Equal("ARCSA-2015-14.5.1-0000887", p.NumeroPermiso);
        Assert.Equal("2016-06-05", p.FechaVigencia);
        Assert.True(p.Caducado);
        Assert.Equal("ESTABLECIMIENTOS FARMACÉUTICOS", p.TipoEstablecimiento);
    }

    [Theory]
    [InlineData("HOSPITAL VOZANDES QUITO HVQ S A", "Hospital Vozandes Quito HVQ S A")]
    [InlineData("INSTITUTO DE ENDOSCOPIA EL PACIFICO (IEP)", "Instituto de Endoscopia El Pacifico (IEP)")]
    [InlineData("DISTRIBUIDORA FARMACEUTICA DIFARE S.A.", "Distribuidora Farmaceutica Difare S.A.")]
    [InlineData("Gastromuñoz S.A.S.", "Gastromuñoz S.A.S.")]
    public void El_nombre_va_en_mayusculas_iniciales_sin_tocar_siglas_ni_conectores(string entra, string sale) =>
        Assert.Equal(sale, ReglasPrestador.Nombre(entra));

    [Fact]
    public void Lee_los_titulos_de_ACESS_con_las_celdas_vacias_en_su_lugar()
    {
        var a = LectorGobierno.AcessTitulos(AcessTenorio)!;
        Assert.Equal("TENORIO NARVAEZ JUAN DORIAN", a.Nombres);
        Assert.Equal(2, a.Titulos.Count);
        Assert.Equal("GINECOLOGIA Y OBSTETRICIA", a.Titulos[0].Profesion);
        Assert.Null(a.Titulos[0].FechaGraduacion);        // la celda vacía no corre las demás
        Assert.Equal("7451R-12-4027", a.Titulos[0].NumeroRegistro);
        Assert.Equal("2006-08-10", a.Titulos[1].FechaGraduacion);
        Assert.Null(LectorGobierno.AcessTitulos("<html><body>Sin datos</body></html>"));
    }

    // ── Reglas ──
    private static PrestadorVerificado Vozandes() => new()
    { Ruc = "1792758270001", Nombre = "CORPORACION HVQ S A", NombreFactura = "CORPORACION HVQ S A", Tipo = "HOSPITAL", Facturas = { "001-040-000006396" }, Establecimientos = { "001" } };

    [Fact]
    public void Un_hospital_activo_con_el_establecimiento_abierto_queda_en_verde()
    {
        var p = Vozandes();
        ReglasPrestador.Evaluar(p, LectorGobierno.SriContribuyente(SriVozandes), LectorGobierno.SriEstablecimientos(SriEstVozandes),
            new ConveniosNuestros { Convenios = { new() { NumeroConvenio = 5085576, Estado = 1, EstadoNombre = "Activo", TipoPrestador = "Clínica/Hospital", FechaPermisoFin = "2026-03-18" } } },
            new ArcsaConsulta(), null, new DateTime(2026, 10, 6));
        Assert.Equal("ok", p.Tono);
        Assert.Empty(p.Alertas);
        Assert.Contains("fecha de permiso anotada en el convenio: 18/03/2026", p.Fuentes.First(f => f.Fuente == FuentesPrestador.Nuestra).Resumen);   // vencido en nuestra base NO es alerta
        Assert.Equal("el establecimiento 001 de la factura está abierto: Hospital Vozandes Quito HVQ S A · 1 abierto de 2 en total", p.Fuentes.First(f => f.Fuente == FuentesPrestador.SriEstablecimientos).Resumen);
    }

    [Fact]
    public void El_establecimiento_cerrado_y_el_RUC_fantasma_son_alertas_rojas()
    {
        var p = Vozandes(); p.Establecimientos.Clear(); p.Establecimientos.Add("003");
        var sri = LectorGobierno.SriContribuyente(SriVozandes)!; sri.Fantasma = true;
        ReglasPrestador.Evaluar(p, sri, LectorGobierno.SriEstablecimientos(SriEstVozandes), null, null, null, new DateTime(2026, 10, 6));
        Assert.Equal("bad", p.Tono);
        Assert.Contains(p.Alertas, a => a.Tono == "bad" && a.Texto.Contains("003") && a.Texto.Contains("CERRADO"));
        Assert.Contains(p.Alertas, a => a.Texto.Contains("FANTASMA"));
    }

    [Fact]
    public void La_farmacia_con_el_permiso_ARCSA_caducado_es_alerta_roja()
    {
        var p = new PrestadorVerificado { Ruc = "0990858322001", Nombre = "DIFARE S.A.", NombreFactura = "DIFARE S.A.", Tipo = "FARMACIA", Establecimientos = { "237" } };
        var lista = LectorGobierno.ArcsaLista(ArcsaDifare); LectorGobierno.ArcsaDetalle(ArcsaDetalle237, lista[0]);
        ReglasPrestador.Evaluar(p, null, null, null, new ArcsaConsulta { Total = 1604, Permisos = lista }, null, new DateTime(2026, 10, 6));
        Assert.Equal("bad", p.Tono);
        Assert.Contains(p.Alertas, a => a.Fuente == FuentesPrestador.Arcsa && a.Texto.Contains("CADUCADO") && a.Texto.Contains("venció el 05/06/2016"));
        Assert.StartsWith("el permiso del establecimiento 237 de la factura está CADUCADO: venció el 05/06/2016 (establecimiento farmacéutico)", p.Fuentes.First(f => f.Fuente == FuentesPrestador.Arcsa).Resumen);
        Assert.Equal("Distribuidora Farmaceutica Ecuatoriana Difare S.A.", ReglasPrestador.Nombre("DISTRIBUIDORA FARMACEUTICA ECUATORIANA DIFARE S.A."));
        Assert.Equal("Pharmacys", ReglasPrestador.Nombre("Pharmacys"));
    }

    [Fact]
    public void La_especialidad_facturada_que_no_consta_en_ACESS_es_un_aviso()
    {
        var p = new PrestadorVerificado { Ruc = "0102030405001", Nombre = "TENORIO NARVAEZ JUAN DORIAN", NombreFactura = "TENORIO NARVAEZ JUAN DORIAN", PersonaNatural = true, MedicoEspecialidad = "Acupuntura" };
        ReglasPrestador.Evaluar(p, null, null, null, null, LectorGobierno.AcessTitulos(AcessTenorio), new DateTime(2026, 10, 6));
        Assert.Equal("warn", p.Tono);
        Assert.Contains(p.Alertas, a => a.Fuente == FuentesPrestador.Acess && a.Texto.Contains("Acupuntura"));

        var q = new PrestadorVerificado { Ruc = "0102030405001", Nombre = "TENORIO NARVAEZ JUAN DORIAN", NombreFactura = "TENORIO NARVAEZ JUAN DORIAN", PersonaNatural = true, MedicoEspecialidad = "Ginecología y Obstetricia" };
        ReglasPrestador.Evaluar(q, null, null, null, null, LectorGobierno.AcessTitulos(AcessTenorio), new DateTime(2026, 10, 6));
        Assert.Equal("ok", q.Tono);
    }

    [Fact]
    public void La_actividad_que_no_es_de_salud_y_el_nombre_distinto_son_avisos()
    {
        var p = Vozandes(); p.Nombre = p.NombreFactura = "FERRETERIA EL TORNILLO";
        var sri = LectorGobierno.SriContribuyente(SriVozandes)!; sri.ActividadPrincipal = "VENTA AL POR MENOR DE ARTÍCULOS DE FERRETERÍA";
        ReglasPrestador.Evaluar(p, sri, null, null, null, null, new DateTime(2026, 10, 6));
        Assert.Equal("warn", p.Tono);
        Assert.Equal(2, p.Alertas.Count);
        Assert.True(ReglasPrestador.EsActividadDeSalud("ACTIVIDADES DE MÉDICOS Y ODONTÓLOGOS"));
        Assert.Equal(1.0, ReglasPrestador.Parecido("Hospital Vozandes Quito", "HOSPITAL VOZANDES QUITO HVQ S A"));
    }

    [Fact]
    public void Del_texto_OCR_sale_el_RUC_por_la_clave_de_acceso_y_si_no_por_el_encabezado()
    {
        // Clave real de la factura 001-040-000006396 del Hospital Vozandes (caso 8E230106).
        var conClave = "FACTURA No. 001-040-000006396 CLAVE DE ACCESO 1309202601179275827000120010400000063967754249611 AUTORIZACIÓN";
        var f = ExtractorFacturasOcr.Extraer(new[] { ("doc1.pdf", (string?)conClave) });
        Assert.Single(f);
        Assert.Equal("1792758270001", f[0].Ruc);
        Assert.Equal("001-040-000006396", f[0].NumeroFactura);

        // Sin clave: el RUC del encabezado, como lo lee el OCR («R.U.C.», «RUC:»), y el número si hay uno solo.
        var sinClave = "OBLIGADO A LLEVAR CONTABILIDAD: SI R.U.C. 1793178138001 FACTURA No. 001-002-000001616 Emisor: X";
        var g = ExtractorFacturasOcr.Extraer(new[] { ("doc2.pdf", (string?)sinClave) });
        Assert.Single(g);
        Assert.Equal("1793178138001", g[0].Ruc);
        Assert.Equal("001-002-000001616", g[0].NumeroFactura);

        // La clave con espacios del OCR también se lee; un RUC de provincia inexistente no.
        var espaciada = "1309202601 1792758270001 2 001040 000006396 77542496 1 1";
        Assert.Equal("1792758270001", ExtractorFacturasOcr.Extraer(new[] { ("d", (string?)espaciada) }).Single().Ruc);
        Assert.False(ExtractorFacturasOcr.EsRucValido("9992758270001"));
        Assert.Empty(ExtractorFacturasOcr.Extraer(new[] { ("d", (string?)"RUC: 9992758270001") }));
    }

    [Fact]
    public void Sin_nombre_en_la_factura_no_se_dice_que_la_factura_dice_otra_cosa()
    {
        // Factura que llegó solo por OCR: el nombre a la vista lo puso nuestra base. Compararlo con el SRI y decir
        // «la factura dice…» era falso (8-oct-2026).
        var p = Vozandes(); p.Nombre = "FERRETERIA EL TORNILLO"; p.NombreFactura = null;
        ReglasPrestador.Evaluar(p, LectorGobierno.SriContribuyente(SriVozandes), null, null, null, null, new DateTime(2026, 10, 6));
        Assert.DoesNotContain(p.Alertas, a => a.Texto.StartsWith("la factura dice"));
    }

    [Fact]
    public void El_RUC_de_persona_natural_se_reconoce_por_el_tercer_digito()
    {
        Assert.True(VerificacionPrestadorService.EsPersonaNatural("1707154012001"));
        Assert.False(VerificacionPrestadorService.EsPersonaNatural("1792758270001"));   // 9 = sociedad privada
        Assert.False(VerificacionPrestadorService.EsPersonaNatural("1760001550001"));   // 6 = pública
    }

    [Fact]
    public void El_texto_para_el_modelo_lleva_fuentes_fechas_y_alertas()
    {
        var p = Vozandes();
        ReglasPrestador.Evaluar(p, LectorGobierno.SriContribuyente(SriVozandes), null, null, null, null, new DateTime(2026, 10, 6));
        p.Fuentes[0].ConsultadoEn = new DateTime(2026, 10, 6);
        var t = ReglasPrestador.TextoParaModelo(new[] { p })!;
        Assert.Contains("RUC 1792758270001", t);
        Assert.Contains("SRI (consultado el 06/10/2026): RUC activo desde el 18/05/2017 · actividad: actividades a corto y a largo plazo de los hospitales especializados, es decir…", t);
        Assert.Null(ReglasPrestador.TextoParaModelo(new List<PrestadorVerificado>()));
    }

    // ── El guardado: se consulta una vez, se reusa, y al fallar queda lo anterior ──
    private sealed class GobiernoFalso : IConsultorGobierno
    {
        public int Llamadas; public bool Falla;
        public Task<SriContribuyente?> SriContribuyenteAsync(string ruc, CancellationToken ct)
        { Llamadas++; if (Falla) throw new HttpRequestException("sin red"); return Task.FromResult(LectorGobierno.SriContribuyente(SriVozandes)); }
        public Task<List<SriEstablecimiento>?> SriEstablecimientosAsync(string ruc, CancellationToken ct)
        { Llamadas++; if (Falla) throw new HttpRequestException("sin red"); return Task.FromResult<List<SriEstablecimiento>?>(LectorGobierno.SriEstablecimientos(SriEstVozandes)); }
        public Task<ArcsaConsulta> ArcsaPermisosAsync(string ruc, IReadOnlyCollection<string> est, CancellationToken ct)
        { Llamadas++; if (Falla) throw new HttpRequestException("sin red"); return Task.FromResult(new ArcsaConsulta()); }
        public Task<AcessProfesional?> AcessTitulosAsync(string cedula, CancellationToken ct)
        { Llamadas++; if (Falla) throw new HttpRequestException("sin red"); return Task.FromResult(LectorGobierno.AcessTitulos(AcessTenorio)); }
    }

    private static (VerificacionPrestadorService svc, GobiernoFalso gob, ApplicationDbContext cal) Servicio(DateTime ahora)
    {
        var cal = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase("prest-" + Guid.NewGuid()).Options);
        var ocr = new OCRDbContext(new DbContextOptionsBuilder<OCRDbContext>().UseInMemoryDatabase("prest-ocr-" + Guid.NewGuid()).Options);
        var gob = new GobiernoFalso();
        // Sin SaludReclamos: «nuestra base» falla como falla la VPN; las demás fuentes siguen.
        var cfg = new ConfigurationBuilder().Build();
        var reloj = ahora;
        var svc = new VerificacionPrestadorService(cal, ocr, gob, cfg, NullLogger<VerificacionPrestadorService>.Instance, () => reloj);
        return (svc, gob, cal);
    }

    private static readonly FacturaDelCaso FacturaVozandes = new("1792758270001", "CORPORACION HVQ S A", "HOSPITAL", "001-040-000006396", null, null);

    [Fact]
    public async Task Se_consulta_una_vez_y_despues_se_lee_de_lo_guardado()
    {
        var (svc, gob, cal) = Servicio(new DateTime(2026, 10, 6, 12, 0, 0));
        var r1 = await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);
        Assert.Single(r1);
        Assert.Equal("warn", r1[0].Tono);   // «nuestra base» no respondió: queda avisado
        Assert.Equal(3, gob.Llamadas);                         // SRI, establecimientos y ARCSA (no es persona natural: sin ACESS)
        Assert.Equal(4, await cal.VerificacionPrestador.CountAsync());   // + «nuestra base», que falló sin Json
        Assert.Contains(r1[0].Fuentes, f => f.Fuente == FuentesPrestador.Nuestra && f.Tono == "sin");
        Assert.Contains(r1[0].Alertas, a => a.Fuente == FuentesPrestador.Nuestra && a.Texto.StartsWith("no se pudo consultar"));

        var r2 = await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);
        Assert.Equal(3, gob.Llamadas);                         // nada se volvió a pedir al gobierno
        Assert.Equal("warn", r2[0].Tono);
    }

    [Fact]
    public async Task Al_vencer_se_vuelve_a_consultar_y_con_forzar_tambien()
    {
        var hoy = new DateTime(2026, 10, 6, 12, 0, 0);
        var (svc, gob, _) = Servicio(hoy);
        await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);
        Assert.Equal(3, gob.Llamadas);
        await svc.VerificarAsync(new[] { FacturaVozandes }, true, default);
        Assert.Equal(6, gob.Llamadas);
    }

    [Fact]
    public async Task Si_la_fuente_falla_se_muestra_lo_anterior_con_su_fecha()
    {
        var reloj = new DateTime(2026, 10, 1, 12, 0, 0);
        var cal = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase("prest-" + Guid.NewGuid()).Options);
        var ocr = new OCRDbContext(new DbContextOptionsBuilder<OCRDbContext>().UseInMemoryDatabase("prest-ocr-" + Guid.NewGuid()).Options);
        var gob = new GobiernoFalso();
        var svc = new VerificacionPrestadorService(cal, ocr, gob, new ConfigurationBuilder().Build(), NullLogger<VerificacionPrestadorService>.Instance, () => reloj);
        await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);

        reloj = reloj.AddDays(10);   // el SRI venció (7 días)
        gob.Falla = true;
        var r = await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);
        var sri = r[0].Fuentes.First(f => f.Fuente == FuentesPrestador.Sri);
        Assert.Equal("ok", sri.Tono);                                   // lo anterior sigue sirviendo
        Assert.True(sri.Desactualizada);
        Assert.Equal(new DateTime(2026, 10, 1, 12, 0, 0), sri.ConsultadoEn);
        Assert.NotEqual("sin", r[0].Tono);
        var fila = await cal.VerificacionPrestador.FirstAsync(v => v.Fuente == FuentesPrestador.Sri);
        Assert.NotNull(fila.Json);                                     // la falla no pisó lo bueno
        Assert.NotNull(fila.Error);
    }

    [Fact]
    public async Task La_tool_de_una_fuente_devuelve_solo_esa_fuente_con_su_url()
    {
        var (svc, gob, _) = Servicio(new DateTime(2026, 10, 6, 12, 0, 0));
        var json = await svc.VerificarFuenteJsonAsync(FuentesPrestador.Sri, "1792758270001", "001", false, default);
        Assert.Equal(2, gob.Llamadas);                                  // contribuyente + establecimientos, nada más
        Assert.Contains("\"fuente\":\"SRI\"", json);
        Assert.Contains("srienlinea.sri.gob.ec", json);
        Assert.DoesNotContain("ARCSA", json);
        Assert.Contains("\"resumen\":\"el establecimiento 001 de la factura está abierto: Hospital Vozandes Quito HVQ S A · 1 abierto de 2 en total", json);

        var acess = await svc.VerificarFuenteJsonAsync(FuentesPrestador.Acess, "0102030405", null, false, default);   // cédula → RUC de persona natural
        Assert.Contains("Tenorio Narvaez Juan Dorian", acess);
        Assert.Contains("\"error\"", await svc.VerificarFuenteJsonAsync(FuentesPrestador.Acess, "1792758270001", null, false, default));   // sociedad: sin títulos
        Assert.Contains("RucInvalido", await svc.VerificarFuenteJsonAsync(FuentesPrestador.Sri, "123", null, false, default));
    }

    [Fact]
    public async Task Si_nunca_respondio_queda_claro_que_no_se_pudo_validar()
    {
        var (svc, gob, _) = Servicio(new DateTime(2026, 10, 6, 12, 0, 0));
        gob.Falla = true;
        var r = await svc.VerificarAsync(new[] { FacturaVozandes }, false, default);
        Assert.Equal("sin", r[0].Tono);
        Assert.All(r[0].Fuentes, f => Assert.Equal("sin", f.Tono));
    }
}
