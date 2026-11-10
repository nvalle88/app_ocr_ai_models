using app_ocr_ai_models.Services.Afiliado;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Crédito de farmacia frente al sobre: cómo se arman las compras desde las tablas del crédito y las cuatro maneras de encontrar
// que el reembolso paga algo que el crédito ya pagó o ya negó. Datos inventados (RUC 1790000000001, claves calculadas).
// =============================================================================
public class CreditoFarmaciaTests
{
    // Clave de acceso válida (módulo 11): 25/09/2026, factura, RUC 1790000000001, serie 010-100, secuencial 001681507.
    private const string ClaveCredito = "2509202601179000000000120101000016815071234567818";
    // Otra factura de la misma farmacia, un día después (secuencial 001681600).
    private const string ClaveMismaFarmacia = "2609202601179000000000120101000016816001234567818";

    private static Dictionary<string, object?> F(params (string, object?)[] c) => c.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);

    private static CompraCredito Despacho(string clave, DateTime fecha, string? claveAcceso, string? factura, params MedicinaCredito[] meds) =>
        new() { Clave = clave, Fecha = fecha, Farmacia = "Farmacia X", Estado = CompraCredito.EstadoDespachada, ClaveAcceso = claveAcceso, Factura = factura, Medicinas = meds.ToList() };

    private static string HojaFactura(string cuerpo, string? clave = null) =>
        $"FACTURA No. 001-002-000123456 {cuerpo} {(clave != null ? "CLAVE DE ACCESO " + clave : "")}";

    [Fact]
    public void El_digito_verificador_del_SRI_se_comprueba()
    {
        Assert.True(CreditoFarmaciaService.DigitoVerificadorOk(ClaveCredito));
        Assert.False(CreditoFarmaciaService.DigitoVerificadorOk(ClaveCredito[..48] + "9"));
    }

    [Fact]
    public void Las_claves_partidas_por_el_OCR_se_leen_con_su_fecha_RUC_y_numero()
    {
        var partida = string.Join(" ", Enumerable.Range(0, 7).Select(i => ClaveCredito.Substring(i * 7, 7)));
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("AMOXICILINA 500MG", partida) });
        var f = Assert.Single(d.Facturas);
        Assert.Equal(new DateTime(2026, 9, 25), f.Fecha);
        Assert.Equal("1790000000001", f.Ruc);
        Assert.Equal("010-100-001681507", f.Numero);
        Assert.Contains(" AMOXICILINA ", d.TextoFacturas);
    }

    [Fact]
    public void La_receta_no_cuenta_como_factura_para_el_mismo_medicamento()
    {
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { "RECETA MEDICA Amoxicilina 500 mg cada 8 horas" });
        Assert.Equal(" ", d.TextoFacturas);
    }

    [Fact]
    public void La_misma_factura_por_clave_de_acceso_es_alerta_roja()
    {
        var c = Despacho("s1", new DateTime(2026, 9, 25), ClaveCredito, "010-100-001681507", new MedicinaCredito("RESPIREX", "LORATADINA, BETAMETASONA", 1, null, true));
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("RESPIREX", ClaveCredito) });
        var r = CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now);
        var a = Assert.Single(r.Alertas);   // la misma factura no se repite como «misma farmacia» ni «mismo medicamento»
        Assert.Equal("Misma factura", a.Manera);
        Assert.Equal("bad", a.Tono);
        Assert.True(r.MismaFactura);
    }

    [Theory]
    [InlineData("Factura 010-100-001681507")]
    [InlineData("No. 010 100 1681507")]
    [InlineData("010-100-000001681507")]
    public void La_misma_factura_por_numero_aunque_no_haya_clave(string texto)
    {
        Assert.True(CreditoFarmaciaService.NumeroEnTexto("010-100-001681507", texto));
    }

    [Fact]
    public void El_numero_no_se_confunde_con_otro_secuencial()
    {
        Assert.False(CreditoFarmaciaService.NumeroEnTexto("010-100-001681507", "010-100-0016815070"));
        Assert.False(CreditoFarmaciaService.NumeroEnTexto("010-100-001681507", "010-100-001681508"));
    }

    [Fact]
    public void Otra_factura_de_la_misma_farmacia_a_un_dia_es_alerta_ambar()
    {
        var c = Despacho("s1", new DateTime(2026, 9, 25), ClaveCredito, "010-100-001681507", new MedicinaCredito("RESPIREX", null, 1, null, true));
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("IBUPROFENO", ClaveMismaFarmacia) });
        var r = CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now);
        var a = Assert.Single(r.Alertas);
        Assert.Equal("Misma farmacia", a.Manera);
        Assert.Equal("warn", a.Tono);
        Assert.Contains("010-100-001681600", a.Texto);
    }

    [Fact]
    public void El_mismo_medicamento_despachado_por_principio_activo_dentro_de_la_ventana()
    {
        var c = Despacho("s1", new DateTime(2026, 9, 20), null, null, new MedicinaCredito("Muflox Sob-Grax600mgx10", "ACETILCISTEINA", 1, 9.5m, true));
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("ACETILCISTEINA 600 MG SOBRES x 10", ClaveMismaFarmacia) });
        var r = CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now);
        var a = Assert.Single(r.Alertas);
        Assert.Equal("Mismo medicamento despachado", a.Manera);
        Assert.Contains("6 días antes de la factura del sobre", a.Texto);
        Assert.Contains("s1#0", r.Coinciden);
    }

    [Fact]
    public void Varias_medicinas_del_mismo_credito_son_un_solo_aviso_con_lo_que_pago_Saludsa()
    {
        var c = Despacho("s7", new DateTime(2026, 9, 25), null, null,
            new MedicinaCredito("COMBIVENT SOL-INH", "BROMURO IPRATROPIO, SALBUTAMOL", 5, 4.95m, true) { Saludsa = 3.46m },
            new MedicinaCredito("PREDNISONA TAB 20MG", "PREDNISONA", 6, 2.83m, true) { Saludsa = 1.98m });
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("COMBIVENT SOLUCION · PREDNISONA 20 MG", ClaveMismaFarmacia) });
        var a = Assert.Single(CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now).Alertas);
        Assert.StartsWith("COMBIVENT SOL-INH y PREDNISONA TAB 20MG: el crédito se los despachó", a.Texto);
        Assert.Contains("Saludsa pagó US$ 5,44", a.Texto);
    }

    [Fact]
    public void Fuera_de_la_ventana_el_mismo_medicamento_no_alerta()
    {
        var c = Despacho("s1", new DateTime(2026, 5, 1), null, null, new MedicinaCredito("Muflox", "ACETILCISTEINA", 1, 9.5m, true));
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("ACETILCISTEINA 600 MG", ClaveMismaFarmacia) });
        Assert.Empty(CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now).Alertas);
    }

    [Fact]
    public void El_mismo_medicamento_negado_trae_el_motivo_y_avisa_si_es_de_cobertura()
    {
        var c = new CompraCredito
        {
            Clave = "r9", Fecha = new DateTime(2026, 9, 24), Farmacia = "Farmacia X", Estado = CompraCredito.EstadoNegada,
            Medicinas = { new MedicinaCredito("Ozempic 1mg", "SEMAGLUTIDA", null, 180m, false, CreditoFarmaciaService.NombreMotivo("POSIBLE_PREEXISTENCIA"), null, CreditoFarmaciaService.EsDeCobertura("POSIBLE_PREEXISTENCIA")) },
        };
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("OZEMPIC 1 MG PLUMA", ClaveMismaFarmacia) });
        var a = Assert.Single(CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now).Alertas);
        Assert.Equal("Mismo medicamento negado", a.Manera);
        Assert.Contains("Posible preexistencia", a.Texto);
        Assert.Contains("motivo de cobertura", a.Texto);
    }

    [Fact]
    public void Una_medicina_sin_nombre_no_coincide_con_ninguna_factura()
    {
        // Pasó en producción: la negativa de Fybeca sin producto casaba por el «NOMBRE» de la factura.
        var c = new CompraCredito
        {
            Clave = "r5", Fecha = new DateTime(2026, 9, 24), Farmacia = "Fybeca", Estado = CompraCredito.EstadoNegada,
            Medicinas = { new MedicinaCredito(CreditoFarmaciaService.SinNombre, null, null, 1.2m, false, "No está en el vademécum del crédito") },
        };
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("NOMBRE DEL CLIENTE MEDICINA SIN RECETA", ClaveMismaFarmacia) });
        var r = CreditoFarmaciaService.Cruzar(new[] { c }, 0, d, new DateTime(2026, 10, 1), DateTime.Now);
        Assert.Empty(r.Alertas);
        Assert.Empty(r.Coinciden);
    }

    [Fact]
    public void La_negativa_de_una_medicina_ya_despachada_no_es_otro_aviso()
    {
        // Difare despachó y a los 4 minutos la farmacia reintentó: el crédito lo negó por «ya se le había despachado».
        var desp = Despacho("s1", new DateTime(2026, 9, 24, 20, 1, 0), null, null, new MedicinaCredito("COMBIVENT SOL-INH", "BROMURO IPRATROPIO, SALBUTAMOL", 1, 22m, true));
        var neg = new CompraCredito
        {
            Clave = "r2", Fecha = new DateTime(2026, 9, 24, 20, 5, 0), Farmacia = "Farmacia X", Estado = CompraCredito.EstadoNegada,
            Medicinas = { new MedicinaCredito("COMBIVENT SOL-INH", "BROMURO IPRATROPIO, SALBUTAMOL", null, 22m, false, "Ya se le había despachado hace poco") },
        };
        var d = CreditoFarmaciaService.LeerDocumentos(new[] { HojaFactura("COMBIVENT SOLUCION INHALAR", ClaveMismaFarmacia) });
        var r = CreditoFarmaciaService.Cruzar(new[] { neg, desp }, 0, d, new DateTime(2026, 10, 1), DateTime.Now);
        var a = Assert.Single(r.Alertas);
        Assert.Equal("Mismo medicamento despachado", a.Manera);
        Assert.Contains("r2", r.Coinciden);   // la negada sigue marcada en la lista: no se oculta
    }

    [Fact]
    public void Las_palabras_genericas_no_hacen_coincidir()
    {
        var m = new MedicinaCredito("CONVENIO CLIENTE SALUDSA", "ACIDO CLORHIDRATO", null, null, false, "Negada");
        Assert.Empty(CreditoFarmaciaService.Palabras(m));
    }

    [Fact]
    public void Los_motivos_se_muestran_con_nombre_de_negocio()
    {
        Assert.Equal("No superaba el deducible", CreditoFarmaciaService.NombreMotivo("NO_SUPERA_DEDUCIBLE "));
        Assert.Equal("Regla nueva", CreditoFarmaciaService.NombreMotivo("REGLA_NUEVA"));
        Assert.False(CreditoFarmaciaService.EsDeCobertura("NO_SUPERA_DEDUCIBLE"));
        Assert.True(CreditoFarmaciaService.EsDeCobertura("CARENCIA_POR_PREEXISTENCIA"));
    }

    [Fact]
    public void Armar_toma_el_nombre_de_Veris_del_catalogo_y_no_duplica_la_negada()
    {
        var sol = new[] { F(("Id", 10), ("FechaCreacion", new DateTime(2026, 9, 25)), ("NumeroConvenio", 11715), ("IdIngreso", 5), ("EstadoIngreso", "Registrado"),
                            ("NumeroFactura", "010-100-001681507"), ("ClaveAcceso", ClaveCredito), ("Farmacia", "Veris")),
                          F(("Id", 11), ("FechaCreacion", new DateTime(2026, 9, 26)), ("NumeroConvenio", 11715), ("IdIngreso", null)) };
        var meds = new[] { F(("IdSolicitud", 10), ("DescripcionProducto", "Prestación 28479"), ("Aprobado", true), ("NombreCatalogo", "Respirex Tabx5/0.25mgx30"), ("PrincipioCatalogo", "LORATADINA;BETAMETASONA")),
                           F(("IdSolicitud", 10), ("DescripcionProducto", "Prestación 5240"), ("Aprobado", false), ("Mensaje", "no tiene relación")) };
        var rec = new[] { F(("Id", 77), ("FechaCreacion", new DateTime(2026, 9, 25)), ("NumeroConvenio", 11715), ("IdSolicitud", 10), ("ReglaAplicada", "MOTIVOS_DIFERENTES")) };
        var medsRec = new[] { F(("IdSolicitud", 77), ("DescripcionProducto", "Prestación 5240"), ("ReglaAplicada", "CORRELACION_DIAGNOSTICO"), ("Mensaje", "no tiene relación")) };
        var (compras, sinDespachar) = CreditoFarmaciaService.Armar(sol, meds, rec, medsRec);
        Assert.Equal(1, sinDespachar);
        var c = Assert.Single(compras);
        Assert.True(c.Despachada);
        Assert.Equal(2, c.Medicinas.Count);
        Assert.Equal("Respirex Tabx5/0.25mgx30", c.Medicinas[0].Producto);
        Assert.Equal("LORATADINA, BETAMETASONA", c.Medicinas[0].PrincipioActivo);
        Assert.Equal("El diagnóstico no justifica el medicamento", c.Medicinas[1].Motivo);
    }

    [Fact]
    public void Negativa_por_diagnostico_sin_producto_toma_el_principio_activo_y_limpia_el_mensaje()
    {
        // Así llega de producción (Fybeca, CORRELACION_DIAGNOSTICO): sin DescripcionProducto y el mensaje arranca con «. ».
        var rec = new[] { F(("Id", 9), ("FechaCreacion", new DateTime(2026, 11, 1)), ("NumeroConvenio", 52876), ("IdSolicitud", 0), ("ReglaAplicada", "CORRELACION_DIAGNOSTICO")) };
        var medsRec = new[]
        {
            F(("IdSolicitud", 9), ("DescripcionProducto", null), ("PrincipioActivo", "KETOROLACO"), ("ReglaAplicada", "CORRELACION_DIAGNOSTICO"),
              ("Mensaje", ". no tiene relación para [E669]. El cliente puede presentar reembolso.")),
            F(("IdSolicitud", 9), ("DescripcionProducto", "Prestación 5240"), ("PrincipioActivo", "N/A"), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM"),
              ("Mensaje", "No crédito. Fuera de vademécum Prestación 5240")),
            // Difare: el principio activo es el mismo nombre del producto.
            F(("IdSolicitud", 9), ("DescripcionProducto", "ENDIAL DIGES COM-RECx1/200/100MGx20"), ("PrincipioActivo", "ENDIAL DIGES COM-RECx1/200/100MGx20"),
              ("ReglaAplicada", "CORRELACION_DIAGNOSTICO")),
        };
        var (compras, _) = CreditoFarmaciaService.Armar(Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>(), rec, medsRec);
        var meds = Assert.Single(compras).Medicinas;
        Assert.Equal("KETOROLACO", meds[0].Producto);
        Assert.Null(meds[0].PrincipioActivo);
        Assert.Equal("No tiene relación para [E669]. El cliente puede presentar reembolso.", meds[0].Mensaje);
        Assert.Equal("Prestación 5240", meds[1].Producto);
        Assert.Null(meds[1].PrincipioActivo);
        Assert.Null(meds[2].PrincipioActivo);
    }

    [Fact]
    public void El_valor_de_la_linea_es_el_de_la_formula_de_cada_cadena()
    {
        // Comprobado en producción (docs/cerebro/_credito-farmacia.md, agosto 2026, Difare, GESLUTIN x15): PvpFraccionSalud
        // 1,0773 × 15 = 16,1595 = TotalFactura; × 60 % = 9,6957 de Saludsa; el resto, 6,4638, es el ValorCopago de la factura.
        var (b, s) = CreditoFarmaciaService.ValoresLinea(CreditoFarmaciaService.Difare, 15, 60, 0, 0, 0, 1.1m, 1.0773m);
        Assert.Equal(16.1595m, b);
        Assert.Equal(9.6957m, s);
        // Veris: Valor YA es la parte de Saludsa (multiplicarlo por la cobertura la duplica); la línea es Valor + ValorPaciente.
        Assert.Equal((23.10m, 18.48m), CreditoFarmaciaService.ValoresLinea(CreditoFarmaciaService.Veris, 1, 80, 18.48m, 4.62m, 23.1m, 0, 0));
        // Farmaenlace: Valor es unitario y sin IVA.
        Assert.Equal((5.136m, 3.5952m), CreditoFarmaciaService.ValoresLinea(CreditoFarmaciaService.Farmaenlace, 30, 70, 0.1712m, 0, 0, 0, 0));
        // Fybeca: PvpProducto es el total de la línea.
        Assert.Equal((13.25m, 9.275m), CreditoFarmaciaService.ValoresLinea(CreditoFarmaciaService.Fybeca, 2, 70, 0, 0, 13.25m, 6.625m, 0));
    }

    [Fact]
    public void Lo_que_cubre_Saludsa_es_lo_cuadrado_y_si_no_hay_cuadre_la_regla_de_la_cadena()
    {
        // Con cuadre: lo registrado manda.
        Assert.Equal((30.00m, 6.34m, true), CreditoFarmaciaService.Montos(CreditoFarmaciaService.SanaSana, 30m, 36.34m, 6.34m, 0, 0));
        // Sin cuadre, SANA SANA: total − copago.
        Assert.Equal((6.91m, 6.34m, false), CreditoFarmaciaService.Montos(CreditoFarmaciaService.SanaSana, null, 13.25m, 6.34m, 1.73m, 0));
        // Farmaenlace: su ValorCopago es un PORCENTAJE (30 = el paciente pone el 30 %).
        Assert.Equal((70.00m, 30.00m, false), CreditoFarmaciaService.Montos(CreditoFarmaciaService.Farmaenlace, null, 100m, 30m, 0, 0));
        // Veris: Saludsa = la suma de Valor; el paciente = la suma de ValorPaciente.
        Assert.Equal((18.48m, 9.39m, false), CreditoFarmaciaService.Montos(CreditoFarmaciaService.Veris, null, 9.39m, 9.39m, 18.48m, 9.39m));
    }

    [Fact]
    public void Armar_lee_el_credito_del_JSON_con_su_numero_diagnosticos_y_quien_pago()
    {
        const string json = """
        {"CodigoCobertura":"4465889",
         "Medicamentos":[
           {"CodigoProducto":"3838","DescripcionProducto":"FLUIMUCIL TAB 600MG EFER","Cantidad":5,"CantidadEntregada":5,"Valor":0.0,"ValorPaciente":4.77,"CoberturaSalud":0.0,"PvpProducto":0.954,"Credito":false},
           {"CodigoProducto":"28479","DescripcionProducto":"Prestación 28479","Cantidad":1,"CantidadEntregada":1,"Valor":18.48,"ValorPaciente":4.62,"CoberturaSalud":80.0,"PvpProducto":23.1,"Credito":true}],
         "Diagnosticos":[{"CodigoDiagnostico":"J01","DescripcionDiagnostico":"SINUSITIS AGUDA"}],
         "Factura":{"Receta":"14830749","SerieFactura":"047-100-000033047","NombreSucursal":"QUICENTRO","TotalFactura":9.39,"ValorCopago":9.39},
         "Credito":{"CodigoProducto":"IND","CodigoPlan":"N3-D-S","NombreDoctor":"PEREZ JUAN","EspecialidadDoctor":"MEDICINA GENERAL","TratamientoContinuo":"N"}}
        """;
        var sol = new[] { F(("Id", 4465889), ("FechaCreacion", new DateTime(2026, 11, 5)), ("NumeroConvenio", 11715), ("NumeroContrato", 4022374), ("Producto", "IND"),
                            ("CodigoPlan", "N3-D-S"), ("IdIngreso", 1859767), ("EstadoIngreso", "Registrado"), ("Json", json), ("Farmacia", "Veris"),
                            ("ValorTotalRegistrado", null), ("EstadoConciliacion", null)) };
        var meds = new[] { F(("IdSolicitud", 4465889), ("CodigoProducto", "28479"), ("DescripcionProducto", "Prestación 28479"), ("Aprobado", true),
                             ("NombreCatalogo", "Respirex Tabx5/0.25mgx30"), ("PrincipioCatalogo", "LORATADINA;BETAMETASONA"), ("DiagnosticosAprobados", "J01, J30")) };
        var ded = new[] { F(("IdSolicitud", 4465889), ("Abono", 2.5m)) };
        var (compras, _) = CreditoFarmaciaService.Armar(sol, meds, Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>(), deducibles: ded);
        var c = Assert.Single(compras);
        Assert.Equal(1859767, c.IdCredito);
        Assert.Equal(4465889, c.IdCobertura);
        Assert.Equal("047-100-000033047", c.Factura);
        Assert.True(c.FacturaNeta);                                        // Veris factura al paciente solo lo que él paga
        Assert.Equal("IND · N3-D-S", c.Plan);
        Assert.Equal("Medicina general", c.Especialidad);
        Assert.Equal("14830749", c.Receta);
        Assert.Equal("Sinusitis aguda", Assert.Single(c.Diagnosticos).Nombre);
        Assert.Equal(18.48m, c.Cubierto);                                  // sin cuadre: la suma de Valor
        Assert.False(c.CubiertoConciliado);
        Assert.Equal(9.39m, c.Copago);                                     // la suma de ValorPaciente
        Assert.Equal(4.77m, c.FueraDelCredito);
        Assert.Equal(2.5m, c.AbonoDeducible);
        Assert.Equal("Sin conciliar: la farmacia aún no lo cobra", c.Conciliacion);
        var fluimucil = c.Medicinas.Single(m => m.Producto.StartsWith("FLUIMUCIL"));
        Assert.False(fluimucil.EnCredito);
        Assert.Equal(0m, fluimucil.Saludsa);
        Assert.Equal(4.77m, fluimucil.Paciente);
        var respirex = c.Medicinas.Single(m => m.EnCredito);
        Assert.Equal("Respirex Tabx5/0.25mgx30", respirex.Producto);      // «Prestación 28479» → el catálogo del crédito
        Assert.Equal(new[] { "J01", "J30" }, respirex.Diagnosticos);       // los diagnósticos de ESTA medicina
        Assert.Equal((23.10m, 18.48m, 4.62m), (respirex.Valor!.Value, respirex.Saludsa!.Value, respirex.Paciente!.Value));
    }

    [Fact]
    public void Aprobada_y_no_despachada_sin_negativa_es_una_anulacion_no_una_negativa()
    {
        var sol = new[] { F(("Id", 5), ("FechaCreacion", new DateTime(2026, 9, 1)), ("NumeroConvenio", 52876), ("IdIngreso", 9), ("EstadoIngreso", "Registrado")) };
        var meds = new[] { F(("IdSolicitud", 5), ("DescripcionProducto", "LIPITOR 20MG"), ("Aprobado", false)) };
        var (compras, _) = CreditoFarmaciaService.Armar(sol, meds, Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>());
        var c = Assert.Single(compras);
        Assert.True(Assert.Single(c.Medicinas).Anulada);
        Assert.False(c.TieneNegadas);
    }

    [Theory]
    [InlineData("01", "Conciliado con la farmacia", false)]
    [InlineData("20", "Conciliado e ingresado en Armonix", false)]
    [InlineData("03", "En la conciliación la farmacia cobró otro valor", true)]
    [InlineData(null, "Sin conciliar: la farmacia aún no lo cobra", false)]
    public void La_conciliacion_con_la_farmacia_se_dice_en_lenguaje_de_negocio(string? estado, string texto, bool mal)
    {
        Assert.Equal((texto, mal), CreditoFarmaciaService.NombreConciliacion(estado, anulada: false));
    }

    [Fact]
    public void Armar_junta_los_reintentos_iguales_del_mismo_dia()
    {
        var rec = new[]
        {
            F(("Id", 1), ("FechaCreacion", new DateTime(2026, 10, 2, 10, 0, 0)), ("NumeroConvenio", 52876), ("IdSolicitud", 0), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM")),
            F(("Id", 2), ("FechaCreacion", new DateTime(2026, 10, 2, 10, 3, 0)), ("NumeroConvenio", 52876), ("IdSolicitud", 0), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM")),
            F(("Id", 3), ("FechaCreacion", new DateTime(2026, 10, 9)), ("NumeroConvenio", 52876), ("IdSolicitud", 0), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM")),
        };
        var medsRec = rec.Select(r => F(("IdSolicitud", r["Id"]), ("DescripcionProducto", "LIPITOR 20MG"), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM"))).ToArray();
        var (compras, _) = CreditoFarmaciaService.Armar(Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>(), rec, medsRec);
        Assert.Equal(2, compras.Count);
        Assert.Equal(2, compras.Single(c => c.Fecha.Day == 2).Intentos);
        Assert.All(compras, c => Assert.Equal(CompraCredito.EstadoNegada, c.Estado));
    }

    [Fact]
    public void La_medicina_que_llega_solo_con_su_codigo_toma_el_nombre_del_vademecum_o_del_catalogo_de_su_familia()
    {
        // Así llega de Fybeca: solo el código, sin nombre ni código Saludsa (negativa 1892047, 17-oct-2026, código 100266536).
        var rec = new[] { F(("Id", 1892047), ("FechaCreacion", new DateTime(2026, 10, 17, 13, 31, 0)), ("NumeroConvenio", 51493), ("IdSolicitud", 0),
                            ("RechazoGeneral", true), ("ReglaAplicada", "MOTIVOS_DIFERENTES"), ("NombrePaciente", "PEREZ MARIA JOSE"), ("NumeroDocumento", "0999999999")) };
        Dictionary<string, object?> Neg(string cod, string regla) => F(("IdSolicitud", 1892047), ("CodigoProducto", cod), ("DescripcionProducto", null), ("PrincipioActivo", null),
                                              ("ReglaAplicada", regla), ("Valor", 1.2m), ("Mensaje", "Sin mensaje Adicional"));
        var medsRec = new[]
        {
            Neg("100266536", "MEDICAMENTO_NO_VADEMECUM"),  // en ninguna parte
            Neg("100274668", "CORRELACION_DIAGNOSTICO"),   // en el vademécum de Fybeca
            Neg("100111111", "CORRELACION_DIAGNOSTICO"),   // solo en el catálogo de SANA SANA (misma familia, mismos códigos)
            Neg("555", "MEDICAMENTO_NO_VADEMECUM"),        // el mismo número existe en Veris, pero allá es OTRO producto
        };
        var catalogo = new[]
        {
            F(("NumeroConvenio", 51493), ("Codigo", "100274668"), ("CodigoSaludsa", "301208"), ("Activo", true), ("Descripcion", "COMBIVENT SOL-INH"),
              ("PrincipioActivo", "IPRATROPIO;SALBUTAMOL"), ("DelVademecum", true)),
            F(("NumeroConvenio", 5101976), ("Codigo", "100111111"), ("CodigoSaludsa", null), ("Activo", true), ("Descripcion", "PREDNISONA TAB 20MG"),
              ("PrincipioActivo", null), ("DelVademecum", false)),
            F(("NumeroConvenio", 11715), ("Codigo", "555"), ("CodigoSaludsa", "300001"), ("Activo", true), ("Descripcion", "OTRO PRODUCTO DE VERIS"),
              ("PrincipioActivo", null), ("DelVademecum", true)),
        };
        var (compras, _) = CreditoFarmaciaService.Armar(Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>(), rec, medsRec, catalogo: catalogo);
        var c = Assert.Single(compras);
        Assert.Equal(("Perez Maria Jose", "0999999999"), (c.Paciente, c.DocumentoPaciente));
        var m = c.Medicinas;
        Assert.Equal(4, m.Count);                                          // dos sin nombre son dos, no una
        Assert.True(m[0].SinNombre);
        Assert.Equal(("100266536", (string?)null), (m[0].CodigoFarmacia, m[0].CodigoSaludsa));
        Assert.Null(m[0].Mensaje);                                         // «Sin mensaje Adicional» no dice nada
        Assert.Equal(("COMBIVENT SOL-INH", "IPRATROPIO, SALBUTAMOL", "301208"), (m[1].Producto, m[1].PrincipioActivo, m[1].CodigoSaludsa));
        // Las dos identidades, por separado: Fybeca no tiene descripción propia de ese código; Saludsa sí.
        Assert.Equal(((string?)null, "COMBIVENT SOL-INH"), (m[1].DescripcionFarmacia, m[1].DescripcionSaludsa));
        Assert.Equal("PREDNISONA TAB 20MG", m[2].Producto);
        Assert.Equal(("PREDNISONA TAB 20MG", (string?)null), (m[2].DescripcionFarmacia, m[2].DescripcionSaludsa));
        Assert.Equal(((string?)null, (string?)null), (m[0].DescripcionFarmacia, m[0].DescripcionSaludsa));
        // Lo que se muestra: UN nombre (Saludsa; si no, la farmacia); sin descripción en ninguna parte, null.
        Assert.Equal(("COMBIVENT SOL-INH", "PREDNISONA TAB 20MG", (string?)null), (m[1].Nombre, m[2].Nombre, m[0].Nombre));
        Assert.Null(m[2].CodigoSaludsa);                                   // no está en el vademécum de Fybeca: sin código Saludsa
        Assert.True(m[3].SinNombre);                                       // el nombre de Veris no se presta a Fybeca
        Assert.Null(m[3].CodigoSaludsa);
    }

    [Fact]
    public void El_despacho_trae_los_codigos_el_paciente_y_el_cliente_que_registro_la_farmacia()
    {
        const string json = """
        {"Medicamentos":[{"CodigoProducto":"28479","DescripcionProducto":"Prestación 28479","Cantidad":1,"CantidadEntregada":1,"Valor":18.48,"ValorPaciente":4.62,"CoberturaSalud":80.0,"PvpProducto":23.1,"Credito":true}],
         "Factura":{"SerieFactura":"047-100-000033047","IdCliente":"0999999999","NombreCliente":"PEREZ MARIA JOSE","TotalFactura":4.62,"ValorCopago":4.62},
         "Credito":{}}
        """;
        var sol = new[] { F(("Id", 7), ("FechaCreacion", new DateTime(2026, 11, 5)), ("NumeroConvenio", 11715), ("IdIngreso", 70), ("EstadoIngreso", "Registrado"),
                            ("Json", json), ("NombrePaciente", "PEREZ MARIA JOSE"), ("NumeroDocumento", "0999999999")) };
        var meds = new[] { F(("IdSolicitud", 7), ("CodigoProducto", "28479"), ("CodigoProductoSalud", 301500), ("DescripcionProducto", "Prestación 28479"),
                             ("Aprobado", true), ("NombreCatalogo", "Respirex Tabx5/0.25mgx30")) };
        var (compras, _) = CreditoFarmaciaService.Armar(sol, meds, Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>());
        var c = Assert.Single(compras);
        Assert.Equal(("Perez Maria Jose", "0999999999"), (c.Paciente, c.DocumentoPaciente));
        Assert.Equal(("Perez Maria Jose", "0999999999"), (c.ClienteFarmacia, c.DocumentoClienteFarmacia));
        var r = Assert.Single(c.Medicinas);
        Assert.Equal(("Respirex Tabx5/0.25mgx30", "28479", "301500"), (r.Producto, r.CodigoFarmacia, r.CodigoSaludsa));
        Assert.Null(r.DescripcionFarmacia);                                // «Prestación 28479» no es una descripción
        Assert.Equal("Respirex Tabx5/0.25mgx30", r.DescripcionSaludsa);
    }

    [Theory]
    [InlineData("DORIXINA GEL 5%x50GR", "DORIXINA GEL 5%X50GR", true)]           // Difare y Saludsa: el mismo texto
    [InlineData("TIOCOLFEN TAB-RECx400/4MGx10", "TIOCOLFEN TAB-RECx400/4MGx10", true)]
    [InlineData("HIDROFEROL CAP-BLANDx0.266MGx5", "HIDROFEROL CAP X0.266MGX 5", false)]
    public void Mismo_nombre_no_mira_mayusculas_espacios_ni_signos(string a, string b, bool igual) =>
        Assert.Equal(igual, CreditoFarmaciaService.MismoNombre(a, b));

    [Fact]
    public void Como_la_llama_la_farmacia_solo_se_muestra_si_es_distinto_del_nombre_de_Saludsa()
    {
        var igual = new MedicinaCredito("x", null, null, null, true) { DescripcionFarmacia = "DORIXINA GEL 5%x50GR", DescripcionSaludsa = "DORIXINA GEL 5%X50GR" };
        Assert.Equal("DORIXINA GEL 5%X50GR", igual.Nombre);
        Assert.Null(igual.NombreEnFarmacia);
        var distinto = new MedicinaCredito("x", null, null, null, true)
        { DescripcionFarmacia = "XIGDUO XR TABS 10/1000MG C/30 SUELTA", DescripcionSaludsa = "XIGDUO XR COM-LIB-PROx10/1000MGx30" };
        Assert.Equal("XIGDUO XR COM-LIB-PROx10/1000MGx30", distinto.Nombre);
        Assert.Equal("XIGDUO XR TABS 10/1000MG C/30 SUELTA", distinto.NombreEnFarmacia);
        // «Prestación 5240» no es un nombre.
        Assert.Null(new MedicinaCredito("Prestación 5240", null, null, null, false).Nombre);
    }

    [Fact]
    public void Un_rechazo_parcial_sin_venta_sale_entero_con_lo_aprobado_y_lo_negado_como_en_el_portal()
    {
        // La cobertura 900 aprobó PREDNISONA y negó COMBIVENT (negativa 77, parcial); la farmacia nunca la vendió (sin CFIngreso).
        var sol = new[] { F(("Id", 900), ("FechaCreacion", new DateTime(2026, 10, 3)), ("NumeroConvenio", 52876), ("IdIngreso", null)) };
        var meds = new[]
        {
            F(("IdSolicitud", 900), ("CodigoProducto", "111"), ("DescripcionProducto", "PREDNISONA TAB 20MG"), ("Aprobado", true), ("Cobertura", 80m), ("Valor", 3.5m)),
            F(("IdSolicitud", 900), ("CodigoProducto", "222"), ("DescripcionProducto", "COMBIVENT SOL-INH"), ("Aprobado", false)),
        };
        var rec = new[] { F(("Id", 77), ("FechaCreacion", new DateTime(2026, 10, 3)), ("NumeroConvenio", 52876), ("IdSolicitud", 900), ("RechazoGeneral", false)) };
        var medsRec = new[] { F(("IdSolicitud", 77), ("CodigoProducto", "222"), ("DescripcionProducto", "COMBIVENT SOL-INH"), ("ReglaAplicada", "CORRELACION_DIAGNOSTICO")) };
        // Y una cobertura aprobada del todo que tampoco se vendió: esa no se lista (caducó sin usarse).
        var sol2 = sol.Append(F(("Id", 901), ("FechaCreacion", new DateTime(2026, 10, 4)), ("NumeroConvenio", 52876), ("IdIngreso", null))).ToArray();
        var (compras, sinDespachar) = CreditoFarmaciaService.Armar(sol2, meds, rec, medsRec);
        var c = Assert.Single(compras);                                    // la negativa 77 no sale aparte: va dentro de su cobertura
        Assert.Equal(1, sinDespachar);
        Assert.Equal((CompraCredito.EstadoSinVenta, CompraCredito.RechazoParcial, 900, 77), (c.Estado, c.Aprobacion, c.IdCobertura!.Value, c.IdNegativa!.Value));
        Assert.Null(c.IdCredito);
        var aprobada = c.Medicinas.Single(x => x.AprobadaSinVenta);
        Assert.Equal(("PREDNISONA TAB 20MG", 80m), (aprobada.Producto, aprobada.Cobertura!.Value));
        Assert.False(aprobada.Negada);
        Assert.Equal("COMBIVENT SOL-INH", c.Medicinas.Single(x => x.Negada).Producto);
        // Lo aprobado sin venta no se pagó: no cuenta como despachado ni como negado.
        Assert.False(c.Despachada);
        Assert.Equal(1, new CreditoFarmaciaCaso { Compras = compras }.Negativas);
    }

    [Fact]
    public void La_aprobacion_dice_lo_mismo_que_el_portal_del_credito()
    {
        var total = new CompraCredito { Estado = CompraCredito.EstadoDespachada, Medicinas = { new MedicinaCredito("A", null, 1, 1m, true) } };
        Assert.Equal(CompraCredito.AprobacionTotal, total.Aprobacion);
        var parcial = new CompraCredito { Estado = CompraCredito.EstadoDespachada,
            Medicinas = { new MedicinaCredito("A", null, 1, 1m, true), new MedicinaCredito("B", null, null, null, false, "No supera el deducible") } };
        Assert.Equal(CompraCredito.RechazoParcial, parcial.Aprobacion);
        Assert.Equal(CompraCredito.RechazoTotal, new CompraCredito { Estado = CompraCredito.EstadoNegada, NegativaTotal = true }.Aprobacion);
    }

    [Fact]
    public void La_aprobada_que_no_se_vendio_se_lista_salvo_que_la_farmacia_la_vendiera_despues_con_otra()
    {
        // 10:00 y 10:02: la farmacia pide dos veces la misma cobertura y no la usa; 10:10 la vende con otra (crédito 555).
        var json = """{"Medicamentos":[{"CodigoProducto":"3165","DescripcionProducto":"BILAXTEN COMP 20MG CA*20","Cantidad":1,"Valor":5,"ValorPaciente":2,"CoberturaSalud":60,"Credito":true}]}""";
        var sol = new[]
        {
            F(("Id", 1), ("FechaCreacion", new DateTime(2026, 11, 3, 10, 0, 0)), ("NumeroConvenio", 11715), ("IdIngreso", null)),
            F(("Id", 2), ("FechaCreacion", new DateTime(2026, 11, 3, 10, 2, 0)), ("NumeroConvenio", 11715), ("IdIngreso", null)),
            F(("Id", 3), ("FechaCreacion", new DateTime(2026, 11, 3, 10, 10, 0)), ("NumeroConvenio", 11715), ("IdIngreso", 555), ("EstadoIngreso", "Registrado"), ("Json", json)),
        };
        var meds = new[] { 1, 2, 3 }.Select(i => F(("IdSolicitud", i), ("CodigoProducto", "3165"), ("DescripcionProducto", "BILAXTEN COMP 20MG CA*20"),
                                                     ("Aprobado", true), ("Cobertura", 60m))).ToArray();
        var (compras, sinDespachar) = CreditoFarmaciaService.Armar(sol, meds, Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>());
        Assert.Equal(0, sinDespachar);
        // Las dos coberturas que la farmacia no usó no son tarjetas: van dentro de la venta a la que llevaron.
        var venta = Assert.Single(compras);
        Assert.True(venta.Despachada);
        Assert.Equal(2, venta.IntentosPrevios);                            // dos intentos iguales…
        Assert.Equal(new[] { 1 }, venta.CoberturasPrevias);               // …de la cobertura 1
        Assert.Equal(0, new CreditoFarmaciaCaso { Compras = compras }.Negativas);   // aprobada sin venta no es un rechazo

        // Sin la venta, la aprobada no usada SÍ es una tarjeta: «No se vendió».
        var (solas, _) = CreditoFarmaciaService.Armar(sol.Take(2).ToArray(), meds, Array.Empty<Dictionary<string, object?>>(), Array.Empty<Dictionary<string, object?>>());
        var sv = Assert.Single(solas);
        Assert.Equal((CompraCredito.EstadoSinVenta, CompraCredito.AprobacionTotal, 2, false), (sv.Estado, sv.Aprobacion, sv.Intentos, sv.ConVenta));
        Assert.True(Assert.Single(sv.Medicinas).AprobadaSinVenta);
        Assert.Null(sv.VendidaEnClave);
    }

    [Fact]
    public void Veris_pide_como_Prestacion_pero_en_la_venta_manda_el_nombre_y_ese_nombre_sirve_para_su_negativa()
    {
        // Producción, 6-nov-2026: Veris niega «Prestación 3211» (no está en el vademécum) y en la venta, fuera del crédito, lo llama
        // «BOROSAN SOB CA*10» (104 ventas). El código 5222 no aparece en ninguna venta del paciente: se muestra lo que Veris envió.
        var json = """{"Medicamentos":[{"CodigoProducto":"3211","DescripcionProducto":"BOROSAN SOB CA*10","Cantidad":1,"Valor":0,"ValorPaciente":4.1,"Credito":false}]}""";
        var sol = new[] { F(("Id", 8), ("FechaCreacion", new DateTime(2026, 11, 4, 14, 30, 0)), ("NumeroConvenio", 11715), ("IdIngreso", 88), ("EstadoIngreso", "Registrado"), ("Json", json)) };
        var rec = new[] { F(("Id", 70), ("FechaCreacion", new DateTime(2026, 11, 4, 14, 21, 0)), ("NumeroConvenio", 11715), ("IdSolicitud", 0), ("RechazoGeneral", true)) };
        var medsRec = new[]
        {
            F(("IdSolicitud", 70), ("CodigoProducto", "3211"), ("DescripcionProducto", "Prestación 3211"), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM")),
            F(("IdSolicitud", 70), ("CodigoProducto", "5222"), ("DescripcionProducto", "Prestación 5222"), ("ReglaAplicada", "MEDICAMENTO_NO_VADEMECUM")),
        };
        var (compras, _) = CreditoFarmaciaService.Armar(sol, Array.Empty<Dictionary<string, object?>>(), rec, medsRec);
        var neg = compras.Single(c => c.Estado == CompraCredito.EstadoNegada).Medicinas;
        Assert.Equal(("BOROSAN SOB CA*10", "Prestación 3211"), (neg[0].DescripcionFarmacia, neg[0].DescripcionEnviada));
        Assert.Equal(((string?)null, "Prestación 5222"), (neg[1].DescripcionFarmacia, neg[1].DescripcionEnviada));
    }

    [Fact]
    public void El_modelo_recibe_los_avisos_y_solo_el_detalle_de_la_ventana_del_sobre()
    {
        var venta = new CompraCredito
        {
            Clave = "s1", Fecha = new DateTime(2026, 10, 21, 18, 37, 0), Farmacia = "Difare", Ciudad = "Portoviejo", Estado = CompraCredito.EstadoDespachada,
            IdCredito = 1777507, Factura = "164-021-000373826", Cubierto = 35.76m, Copago = 8.94m,
            Pago = new PagoFarmacia(2134085318, 0, new DateTime(2026, 10, 29), 35.76m, 2136690938, 135813, new DateTime(2026, 10, 30), null, null),
            Diagnosticos = { new DiagnosticoCredito("E78", null) },
            Medicinas = { new MedicinaCredito("XIGDUO XR", null, 30, 44.70m, true) { Saludsa = 35.76m, DescripcionSaludsa = "XIGDUO XR COM-LIB-PROx10/1000MGx30" } },
        };
        var negada = new CompraCredito
        {
            Clave = "r2", Fecha = new DateTime(2026, 10, 17), Farmacia = "Fybeca", Estado = CompraCredito.EstadoNegada, IdNegativa = 1892047, NegativaTotal = true,
            Medicinas = { new MedicinaCredito("PREDNISONA", null, null, null, false, "Posible preexistencia", null, DeCobertura: true) },
        };
        var vieja = new CompraCredito { Clave = "s3", Fecha = new DateTime(2026, 1, 5), Farmacia = "Veris", Estado = CompraCredito.EstadoDespachada, IdCredito = 1, Cubierto = 10m };
        var caso = new CreditoFarmaciaCaso
        {
            Buscado = true, Compras = { venta, negada, vieja }, VentanaDesde = new DateTime(2026, 8, 1), VentanaHasta = new DateTime(2026, 11, 15),
            Alertas = { new AlertaCredito("Misma factura", "bad", "La factura 164-021-000373826 del sobre es la del crédito N° 1777507.", "s1") },
        };
        var texto = CreditoFarmaciaService.TextoParaModelo(caso)!;
        Assert.Contains("ALERTA (Misma factura): La factura 164-021-000373826", texto);
        Assert.Contains("2 ventas con crédito (Saludsa pagó US$ 45,76)", texto);
        Assert.Contains("venta con el crédito N° 1777507", texto);
        Assert.Contains("pagado a la farmacia en el reclamo 2134085318-0", texto);
        Assert.Contains("XIGDUO XR COM-LIB-PROx10/1000MGx30 (despachada x30, Saludsa US$ 35,76)", texto);
        Assert.Contains("PREDNISONA (negada: Posible preexistencia (de cobertura))", texto);
        Assert.Contains("2 solicitudes", texto);                         // la de enero queda fuera de la ventana del sobre
        Assert.DoesNotContain("05/01/2026", texto);
        Assert.Contains("no se paga otra vez por reembolso", texto);

        // Sin crédito: una línea, no un bloque vacío.
        var nada = CreditoFarmaciaService.TextoParaModelo(new CreditoFarmaciaCaso { Buscado = true })!;
        Assert.Contains("No usó el crédito de farmacia en 12 meses", nada);
        Assert.Null(CreditoFarmaciaService.TextoParaModelo(null));
    }
}
