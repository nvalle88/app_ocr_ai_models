using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El tipo se decide con lo que muestran los documentos, no con lo que llenó el cliente en el App (Néstor, 6-dic-2026).
// Primero se lee cada documento (qué es; de la factura: fecha, total, RUC y si cobra internación o quirófano; los
// diagnósticos escritos). Después, un análisis por tipo, cada uno con lo encontrado, lo que falta y lo que va en contra:
// Confirmado, Probable o Descartado. Un solo confirmado gana; HH gana sobre Hospital del día; si puede ser Mixto, o
// no hay ninguno confirmado, o hay dos, no decide el motor: va a la IA y, si tampoco, a revisión.
// =============================================================================
public class TipoReembolsoAnalisisPorTipoTests
{
    private static readonly string[] Codigos = { "AMBULATORIO", "HOSPITALARIO", "HOSPITAL_DIA", "HH", "MIXTO", "ONCO" };

    private static ConfiguracionTipoReembolso Cfg(string? apagado = null)
    {
        var c = new ConfiguracionTipoReembolso
        {
            DxHH = new() { "H25", "H26", "J34" }, DxParto = new() { "O82", "Z37" }, DxCancerPrefijos = new() { "C", "D0" },
            ProductosOnco = new(StringComparer.OrdinalIgnoreCase) { "ONC" },
            NombreCategoria = new() { ["AMBULATORIO"] = "Ambulatorio", ["HOSPITALARIO"] = "Hospitalario", ["HOSPITAL_DIA"] = "Hospital del día", ["HH"] = "HH", ["MIXTO"] = "Mixto", ["ONCO"] = "Onco" },
            DiasMismoEvento = 7,
        };
        foreach (var k in Codigos.Where(k => k != apagado))
            c.Tipos[k] = new ConfiguracionTipoReembolso.TipoEmbudo(k, c.NombreCategoria[k], false, k != "ONCO", 0.75m, 0.8m, null);
        c.FrasesPorTipo["HH"] = new() { ("facoemulsificación", new Regex("facoemulsif|catarata")) };
        c.FrasesPorTipo["HOSPITALARIO"] = new() { ("epicrisis", new Regex("epicrisis")) };
        return c;
    }

    private static DatosSobreTipo Sobre(params string[] textos) => SobreApp(200, new[] { "CON_MED" }, null, null, textos);

    private static DatosSobreTipo SobreApp(decimal valor, string[]? cats, string[]? dx, string? producto, params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 12, 5), Valor = valor,
        Categorias = new(cats ?? Array.Empty<string>()), Diagnosticos = new(dx ?? Array.Empty<string>()), Producto = producto,
        Documentos = textos.Select((t, i) => ($"doc{i + 1}.pdf", t)).ToList(),
    };

    private static AnalisisTipo Analisis(ResultadoTipo r, string tipo) => Assert.Single(r.Evidencia.Analisis, a => a.Tipo == tipo);

    // ------------------------------------------------------------------ documentos de ejemplo (como los deja el OCR)

    private const string FacturaInternacion =
        "HOSPITAL METROPOLITANO\nR.U.C.: 1790011674001\nFACTURA No. 001-002-000123456\n" +
        "CLAVE DE ACCESO 0511202601179001167400120010020001234561234567813\nFecha Emisión: 05/11/2026\n" +
        "DESCRIPCION CANT P.UNIT TOTAL\nHABITACION INDIVIDUAL 2 150.00 300.00\nMEDICINAS 1 420.50 420.50\n" +
        "SUBTOTAL 720.50\nIVA 0% 0.00\nVALOR TOTAL 720.50";

    private const string EpicrisisNoche =
        "EPICRISIS\nPaciente: XXXX\nFecha de ingreso: 03/11/2026\nFecha de alta: 05/11/2026\n" +
        "Diagnóstico: K80.2 Colelitiasis\nDías de hospitalización: 2";

    private const string FacturaQuirofano =
        "CLINICA DEL VALLE\nRUC 1791234567001\nFACTURA 001-001-000000077\nCLAVE DE ACCESO 0411202601\n" +
        "Fecha de emisión: 04/11/2026\nDERECHO DE SALA DE OPERACIONES 1 250.00 250.00\nANESTESIA 1 180,00 180,00\nVALOR TOTAL 430,00";

    private const string ProtocoloMismoDiaHernia =
        "PROTOCOLO OPERATORIO\nFecha de ingreso: 04/11/2026\nFecha de alta: 04/11/2026\nDiagnóstico: K40.9 Hernia inguinal\nHernioplastia";

    private const string ProtocoloMismoDiaCatarata =
        "PROTOCOLO OPERATORIO\nFecha de ingreso: 04/11/2026\nFecha de alta: 04/11/2026\nDiagnóstico: H25.1 Catarata senil\n" +
        "Procedimiento: facoemulsificación con lente intraocular";

    private const string RecetaSola =
        "RECETA MEDICA\nDr. XXXX\nFecha: 02/12/2026\nDiagnóstico: J06.9 Infección aguda de las vías respiratorias superiores\n" +
        "Rp. Paracetamol 500 mg, 1 tableta cada 8 horas por 3 días";

    private const string FacturaConsulta =
        "CENTRO MEDICO NORTE\nRUC 1799999999001\nFACTURA 001-001-000000123\nCLAVE DE ACCESO 999\nFecha Emisión: 08/11/2026\n" +
        "CONSULTA MEDICA ESPECIALIDAD 1 40.00 40.00\nVALOR TOTAL 40.00";

    // ------------------------------------------------------------------ paso 4: leer cada documento

    [Fact]
    public void De_la_factura_lee_fecha_total_ruc_numero_y_lo_que_cobra()
    {
        var d = LecturaDocumentos.Leer("f.pdf", FacturaInternacion, Cfg(), new DateTime(2026, 12, 5));
        Assert.Contains(ClaseDocumento.Factura, d.Clases);
        Assert.Equal(new DateTime(2026, 11, 5), d.FechaFactura);
        Assert.Equal(720.50m, d.TotalFactura);
        Assert.Equal("1790011674001", d.Ruc);
        Assert.Equal("001-002-000123456", d.NumeroFactura);
        Assert.True(d.EmisorHospital);
        Assert.Contains("habitación", d.CobraInternacion);
        Assert.Empty(d.CobraQuirofano);
    }

    [Fact]
    public void La_factura_de_quirofano_cobra_sala_y_anestesia()
    {
        var d = LecturaDocumentos.Leer("f.pdf", FacturaQuirofano, Cfg(), new DateTime(2026, 12, 5));
        Assert.Equal(430m, d.TotalFactura);
        Assert.Contains("derecho de sala", d.CobraQuirofano);
        Assert.Contains("anestesia", d.CobraQuirofano);
        Assert.Empty(d.CobraInternacion);
    }

    // ------------------------------------------------------------------ lo que cobra la factura, desde las listas

    private static TipoReembolsoLista Cobro(string lista, string valor, string etiqueta) =>
        new() { Lista = lista, Valor = valor, Etiqueta = etiqueta, Activa = true };

    private static ConfiguracionTipoReembolso CfgCon(params TipoReembolsoLista[] listas) =>
        TipoReembolsoService.ArmarConfiguracion(new Dictionary<string, string>(), listas, Array.Empty<TipoReembolsoRegla>(),
            new[] { new TipoReembolsoCategoria { Codigo = "HOSPITALARIO", Nombre = "Hospitalario", ValorZendesk = "", Activa = true } });

    [Fact]
    public void Sin_listas_de_cobros_valen_los_de_siempre()
    {
        var c = CfgCon();
        Assert.Equal(LecturaDocumentos.Internacion.Select(x => x.Nombre), c.CobroInternacion.Select(x => x.Nombre));
        Assert.Equal(LecturaDocumentos.Quirofano.Select(x => x.Nombre), c.CobroQuirofano.Select(x => x.Nombre));
    }

    [Fact]
    public void Lo_que_cobra_internacion_sale_de_su_lista()
    {
        // Solo «día cama» en la lista: la habitación ya no cuenta como internación; el quirófano sigue con los de siempre.
        var c = CfgCon(Cobro(TipoReembolsoService.ListaCobroInternacion, @"dias?\s*cama", "día cama"));
        var d = LecturaDocumentos.Leer("f.pdf", FacturaInternacion, c, new DateTime(2026, 12, 5));
        Assert.Empty(d.CobraInternacion);
        var d2 = LecturaDocumentos.Leer("f.pdf", FacturaInternacion.Replace("HABITACION INDIVIDUAL", "DIA CAMA"), c, new DateTime(2026, 12, 5));
        Assert.Equal(new[] { "día cama" }, d2.CobraInternacion);
        Assert.Equal(LecturaDocumentos.Quirofano.Length, c.CobroQuirofano.Count);
    }

    [Fact]
    public void Una_frase_agregada_en_la_pantalla_cuenta_como_cobro()
    {
        var (etiqueta, rx) = SenalesLegibles.Frase("Observación de emergencia");
        var c = CfgCon(Cobro(TipoReembolsoService.ListaCobroInternacion, rx, etiqueta));
        var d = LecturaDocumentos.Leer("f.pdf", FacturaConsulta + "\nOBSERVACION DE EMERGENCIA 1 80.00 80.00", c, new DateTime(2026, 12, 5));
        Assert.Equal(new[] { "observacion de emergencia" }, d.CobraInternacion);
    }

    [Fact]
    public void El_script_siembra_los_mismos_cobros_que_el_codigo()
    {
        var sql = File.ReadAllText(Path.Combine(CarpetaTests(), "..", "..", "Data", "Migrations", "SQL", "TipoReembolso11_CobrosConfigurables.sql"));
        var filas = System.Text.RegularExpressions.Regex.Matches(sql, @"\('(COBRO_\w+)',\s*N'([^']+)',\s*N'([^']+)'")
            .Select(m => (Lista: m.Groups[1].Value, Valor: m.Groups[2].Value, Nombre: m.Groups[3].Value)).ToList();
        Assert.Equal(LecturaDocumentos.Internacion.Select(x => (x.Nombre, x.Rx.ToString())),
                     filas.Where(f => f.Lista == TipoReembolsoService.ListaCobroInternacion).Select(f => (f.Nombre, f.Valor)));
        Assert.Equal(LecturaDocumentos.Quirofano.Select(x => (x.Nombre, x.Rx.ToString())),
                     filas.Where(f => f.Lista == TipoReembolsoService.ListaCobroQuirofano).Select(f => (f.Nombre, f.Valor)));
    }

    private static string CarpetaTests([System.Runtime.CompilerServices.CallerFilePath] string aqui = "") => Path.GetDirectoryName(aqui)!;

    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("430,00", 430.00)]
    [InlineData("12500.5", null)]
    [InlineData("12,5000", 12.50)]
    [InlineData("1.234,5600", 1234.56)]
    [InlineData("1.234", null)]
    public void Montos_con_coma_o_con_punto(string texto, double? esperado) =>
        Assert.Equal(esperado is double e ? (decimal)e : null, LecturaDocumentos.Monto(texto));

    [Theory]
    [InlineData("LABORATORIO XYZ\nRECIBO DE COBRO No. 001-002-000004567\nCONTRIBUYENTE ESPECIAL\nPERFIL LIPIDICO 1 25,00\nTOTAL $\n25,0000", 25.00)]
    [InlineData("CLINICA DEL SUR\nR.U.C.: 1799999999001\nDOCUMENTO: 001-001-000000321\nCONSULTA 45,00", null)]
    [InlineData("<factura id=\"comprobante\">\n<infoTributaria><ruc>1799999999001</ruc></infoTributaria>\n<infoFactura>\n<totalSinImpuestos>60.0000</totalSinImpuestos>\n<importeTotal>60.00</importeTotal>\n</infoFactura>", 60.00)]
    [InlineData("CENTRO MEDICO\n1234567890123456789012345678901234567890123456789\nECOGRAFIA ABDOMINAL 1 80.00", null)]
    public void Es_factura_por_el_comprobante_aunque_no_diga_total_a_pagar(string texto, double? total)
    {
        var d = LecturaDocumentos.Leer("f.jpg", texto, Cfg(), new DateTime(2026, 12, 5));
        Assert.True(d.EsFactura);
        Assert.Equal(total is double e ? (decimal)e : null, d.TotalFactura);
    }

    [Theory]
    [InlineData("INFORME DE RESULTADOS\nNº ORDEN 1234567\nCOLESTEROL TOTAL 180.00 mg/dl\nPROTEINAS TOTALES 7.10")]
    [InlineData("EPICRISIS\nHistoria clínica 123456\nCédula 1712345678\nDiagnóstico: K80.2")]
    public void Un_examen_o_una_epicrisis_con_numeros_no_es_factura(string texto) =>
        Assert.False(LecturaDocumentos.Leer("d.pdf", texto, Cfg(), new DateTime(2026, 12, 5)).EsFactura);

    [Theory]
    [InlineData(EpicrisisNoche, ClaseDocumento.Epicrisis)]
    [InlineData(ProtocoloMismoDiaHernia, ClaseDocumento.Protocolo)]
    [InlineData("HOJA DE EVOLUCION\n04/11/2026 paciente estable", ClaseDocumento.Evolucion)]
    [InlineData("RECETA MEDICA\nParacetamol 500 mg", ClaseDocumento.Receta)]
    [InlineData("RESULTADOS DE LABORATORIO\nHemograma", ClaseDocumento.Examen)]
    public void Reconoce_que_documento_es(string texto, string clase) =>
        Assert.Contains(clase, LecturaDocumentos.Leer("d.pdf", texto, Cfg(), new DateTime(2026, 12, 5)).Clases);

    [Fact]
    public void Un_documento_sin_marcas_no_tiene_clase()
    {
        Assert.Empty(LecturaDocumentos.Leer("d.pdf", "Cédula de identidad 1712345678", Cfg(), new DateTime(2026, 12, 5)).Clases);
    }

    [Fact]
    public void Lee_los_diagnosticos_escritos_y_no_confunde_una_direccion()
    {
        var d = LecturaDocumentos.Leer("e.pdf", EpicrisisNoche + "\nDirección: Av. Amazonas N34-120", Cfg(), new DateTime(2026, 12, 5));
        Assert.Equal(new[] { "K80" }, d.Diagnosticos);
    }

    [Fact]
    public void En_la_epicrisis_la_palabra_hospitalizacion_no_es_un_cobro()
    {
        var d = LecturaDocumentos.Leer("e.pdf", EpicrisisNoche, Cfg(), new DateTime(2026, 12, 5));
        Assert.Empty(d.CobraInternacion);
        Assert.DoesNotContain(ClaseDocumento.Factura, d.Clases);
    }

    // ------------------------------------------------------------------ paso 5: un análisis por tipo y la elección

    [Fact]
    public void Noche_y_factura_que_cobra_internacion_es_hospitalario()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(EpicrisisNoche, FacturaInternacion), Cfg());
        Assert.Equal(("HOSPITALARIO", "3 documentos"), (r.Categoria, r.Paso));
        Assert.Equal(ResultadoAnalisis.Confirmado, Analisis(r, "HOSPITALARIO").Resultado);
        Assert.Equal(ResultadoAnalisis.Descartado, Analisis(r, "AMBULATORIO").Resultado);
        Assert.Contains(Analisis(r, "HOSPITALARIO").Encontrado, h => h.Documento == "doc2.pdf" && h.Que.Contains("habitación"));
        Assert.Equal(ReglaFija.Documentos("HOSPITALARIO"), r.Regla);
    }

    [Fact]
    public void Lo_que_marco_el_cliente_en_el_App_no_decide()
    {
        // Sin documentos, ni el monto bajo sin «Atención hospitalaria» ni el monto alto deciden.
        Assert.Null(MotorTipoReembolso.Evaluar(SobreApp(200, new[] { "CON_MED" }, null, null), Cfg()).Categoria);
        Assert.Null(MotorTipoReembolso.Evaluar(SobreApp(15000, new[] { "ATE_HOS" }, null, null), Cfg()).Categoria);
        Assert.Null(MotorTipoReembolso.Evaluar(SobreApp(200, null, new[] { "Z37" }, null), Cfg()).Categoria);
        // Y con documentos de internación, aunque el cliente no marcó nada y el monto es bajo, es hospitalario.
        Assert.Equal("HOSPITALARIO", MotorTipoReembolso.Evaluar(SobreApp(90, null, null, null, EpicrisisNoche, FacturaInternacion), Cfg()).Categoria);
    }

    [Fact]
    public void Sin_texto_queda_para_revision_y_lo_dice()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(1500, new[] { "ATE_HOS" }, null, null), Cfg());
        Assert.Equal(("5 revisión", (string?)null), (r.Paso, r.Categoria));
        Assert.Contains("no tiene texto", r.Explicacion);
    }

    [Fact]
    public void Mismo_dia_y_factura_de_quirofano_es_hospital_del_dia_probable_y_va_a_revision()
    {
        // Medido el 8-dic-2026: los 5 sobres que se confirmaban así, el agente los puso Ambulatorio.
        var r = MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaHernia, FacturaQuirofano), Cfg());
        Assert.Null(r.Categoria);
        Assert.Equal("HOSPITAL_DIA", r.Sugerencia);
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "HOSPITAL_DIA").Resultado);
        Assert.Contains(Analisis(r, "HOSPITAL_DIA").NoEncontrado, x => x.Contains("persona"));
        Assert.Equal(ResultadoAnalisis.Descartado, Analisis(r, "HOSPITALARIO").Resultado);
        Assert.Equal(ResultadoAnalisis.Descartado, Analisis(r, "AMBULATORIO").Resultado);
    }

    [Fact]
    public void Con_diagnostico_HH_escrito_gana_HH_sobre_hospital_del_dia()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaCatarata, FacturaQuirofano), Cfg());
        Assert.Equal("HH", r.Categoria);
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "HOSPITAL_DIA").Resultado);
    }

    [Fact]
    public void Un_procedimiento_de_la_lista_HH_escrito_sin_codigo_tambien_cuenta()
    {
        var protocolo = ProtocoloMismoDiaHernia.Replace("K40.9 Hernia inguinal\nHernioplastia", "catarata ojo derecho\nFacoemulsificación");
        Assert.Equal("HH", MotorTipoReembolso.Evaluar(Sobre(protocolo, FacturaQuirofano), Cfg()).Categoria);
    }

    [Fact]
    public void El_diagnostico_HH_que_solo_puso_el_cliente_no_hace_HH_en_los_documentos()
    {
        // Sin regla aprendida para H25 en esta configuración: el cliente no desempata.
        var r = MotorTipoReembolso.Evaluar(SobreApp(900, new[] { "ATE_HOS" }, new[] { "H25" }, null, ProtocoloMismoDiaHernia, FacturaQuirofano), Cfg());
        Assert.Null(r.Categoria);
        var hh = Analisis(r, "HH");
        Assert.Equal(ResultadoAnalisis.Descartado, hh.Resultado);
        Assert.Contains(hh.EnContra, h => h.Que.Contains("cliente"));
    }

    [Fact]
    public void Con_HH_apagado_se_sugiere_hospital_del_dia()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaCatarata, FacturaQuirofano), Cfg(apagado: "HH"));
        Assert.Null(r.Categoria);
        Assert.Equal("HOSPITAL_DIA", r.Sugerencia);
    }

    // ------------------------------------------------------------------ los dos análisis: documentos y cliente

    private static ConfiguracionTipoReembolso CfgAprendido()
    {
        var c = Cfg();
        c.Reglas = new()
        {
            new(1, "dx O82", new[] { "dx O82" }, "HOSPITALARIO", 0.8996m, 0.9474m),
            new(2, "dx H25", new[] { "dx H25" }, "HH", 0.8289m, 0.9080m),
            new(3, "dx J06", new[] { "dx J06" }, "HH", 0.50m, 0.95m),                 // muestra chica: no cuenta
            new(4, "dx K35 & monto < 500", new[] { "dx K35", "monto < 500" }, "HOSPITALARIO", 0.9m, 0.95m),   // no es solo un diagnóstico
        };
        return c;
    }

    [Fact]
    public void El_diagnostico_fuerte_del_cliente_desempata_cuando_los_documentos_dudan()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(400, null, new[] { "O82" }, null, ProtocoloMismoDiaHernia, FacturaQuirofano), CfgAprendido());
        Assert.Equal("HOSPITALARIO", r.Categoria);
        Assert.Equal("3 documentos y cliente", r.Paso);
        Assert.Equal(ReglaFija.Aprendida(1), r.Regla);
        Assert.Contains("O82", r.Explicacion);
        Assert.Equal("HOSPITALARIO", r.Evidencia.Cliente!.Tipo);
    }

    [Fact]
    public void Si_los_documentos_confirman_otro_tipo_que_el_cliente_va_a_revision()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(400, null, new[] { "O82" }, null, FacturaConsulta), CfgAprendido());
        Assert.Null(r.Categoria);
        Assert.Contains("No coinciden", r.Explicacion);
    }

    [Fact]
    public void Si_los_documentos_y_el_cliente_coinciden_decide_el_documento()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(900, null, new[] { "H25" }, null, ProtocoloMismoDiaCatarata, FacturaQuirofano), CfgAprendido());
        Assert.Equal("HH", r.Categoria);
        Assert.Equal("3 documentos", r.Paso);
        Assert.Contains("Coincide con el cliente", r.Explicacion);
    }

    [Theory]
    [InlineData("J06")]   // regla con muestra chica
    [InlineData("K35")]   // regla de diagnóstico y monto
    public void Solo_cuentan_las_reglas_de_un_diagnostico_con_precision_y_muestra(string dx)
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(400, null, new[] { dx }, null, ProtocoloMismoDiaHernia, FacturaQuirofano), CfgAprendido());
        Assert.Null(r.Evidencia.Cliente!.Tipo);
        Assert.Null(r.Categoria);
    }

    [Fact]
    public void Sin_factura_y_sin_nada_de_otro_tipo_en_ninguno_de_los_dos_es_ambulatorio()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(80, new[] { "MED" }, new[] { "J06" }, null, RecetaSola), Cfg());
        Assert.Equal("AMBULATORIO", r.Categoria);
        Assert.Equal(ReglaFija.AmbCliente, r.Regla);
        Assert.Equal("3 documentos y cliente", r.Paso);
    }

    [Theory]
    [InlineData(80, "ATE_HOS", null, null)]       // marcó atención hospitalaria
    [InlineData(4500, "MED", null, null)]         // declaró más que el máximo de Ambulatorio
    [InlineData(80, "MED", "C50", null)]          // diagnóstico de la lista de cáncer
    [InlineData(80, "MED", null, "ONC")]          // producto oncológico
    public void Sin_factura_y_con_algo_de_otro_tipo_del_cliente_va_a_revision(int valor, string cat, string? dx, string? producto)
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(valor, new[] { cat }, dx == null ? null : new[] { dx }, producto, RecetaSola), Cfg());
        Assert.Null(r.Categoria);
        Assert.NotEmpty(r.Evidencia.Cliente!.DeOtroTipo);
    }

    [Fact]
    public void Lo_del_cliente_no_va_a_la_IA_ni_en_el_motivo()
    {
        var s = SobreApp(4321.09m, new[] { "ATE_HOS" }, new[] { "O82" }, null, RecetaSola);
        var r = MotorTipoReembolso.Evaluar(s, CfgAprendido());
        var m = IaTipoReembolso.ArmarMensajeConAviso(s, r, CfgAprendido(), 30000);
        Assert.DoesNotContain("O82", m.Texto);
        Assert.DoesNotContain("4.321", m.Texto);
        Assert.DoesNotContain("cliente", m.Texto);
    }

    [Fact]
    public void Facturas_sin_internacion_ni_quirofano_es_ambulatorio()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(FacturaConsulta), Cfg());
        Assert.Equal("AMBULATORIO", r.Categoria);
        Assert.Equal(ResultadoAnalisis.Confirmado, Analisis(r, "AMBULATORIO").Resultado);
    }

    [Fact]
    public void Facturas_que_pasan_del_maximo_de_ambulatorio_no_son_ambulatorio()
    {
        var cara = FacturaConsulta.Replace("40.00 40.00", "3500.00 3500.00").Replace("VALOR TOTAL 40.00", "VALOR TOTAL 3500.00");
        var c = Cfg(); c.MontoZona = 3000m;
        var r = MotorTipoReembolso.Evaluar(SobreApp(40, null, null, null, cara), c);     // el cliente declaró 40: no cuenta
        Assert.Null(r.Categoria);
        var am = Analisis(r, "AMBULATORIO");
        Assert.Equal(ResultadoAnalisis.Descartado, am.Resultado);
        Assert.Contains(am.EnContra, x => x.Que.Contains("3.500,00") && x.Que.Contains("3.000"));
        // Hasta el máximo sí es Ambulatorio, aunque el cliente declare más.
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(SobreApp(9000, null, null, null, FacturaConsulta), c).Categoria);
    }

    [Theory]
    [InlineData("Diagnóstico: H25.1 Catarata senil", "Diagnóstico H25 de la lista de HH")]
    [InlineData("Diagnóstico: O82 Cesárea", "Diagnóstico O82 de la lista de Hospitalario")]
    [InlineData("Diagnóstico: C50.9 Tumor maligno de mama", "Diagnóstico C50 de la lista de cáncer")]
    public void Un_diagnostico_de_otro_tipo_en_los_documentos_no_deja_confirmar_ambulatorio(string nota, string motivo)
    {
        // Con «Atención hospitalaria» marcada: si el cliente no puso nada así, decide AMB_SOLO_POSIBLE (prueba aparte).
        var r = MotorTipoReembolso.Evaluar(SobreApp(200, new[] { "ATE_HOS" }, null, null, "CERTIFICADO MEDICO\n" + nota, FacturaConsulta), Cfg());
        Assert.Null(r.Categoria);                                       // lo ve una persona
        var am = Analisis(r, "AMBULATORIO");
        Assert.Equal(ResultadoAnalisis.Probable, am.Resultado);         // no se descarta: puede ser una consulta de control
        Assert.Contains(am.EnContra, x => x.Que == motivo);
        Assert.Contains("Ambulatorio no se confirma", r.Explicacion);
    }

    [Fact]
    public void Con_producto_oncologico_ambulatorio_no_se_confirma()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(40, null, null, "ONC", FacturaConsulta), Cfg());
        Assert.Null(r.Categoria);
        Assert.Contains(Analisis(r, "AMBULATORIO").EnContra, x => x.Que.Contains("(ONC) es oncológico"));
        // Con otro producto y sin diagnósticos de las listas, sigue siendo Ambulatorio.
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(SobreApp(40, null, null, "IND", FacturaConsulta), Cfg()).Categoria);
    }

    [Fact]
    public void Una_epicrisis_vieja_adjunta_no_descarta_ambulatorio()
    {
        var vieja = EpicrisisNoche.Replace("03/11/2026", "01/06/2026").Replace("05/11/2026", "04/06/2026");
        var r = MotorTipoReembolso.Evaluar(Sobre(vieja, FacturaConsulta), Cfg());
        Assert.Equal("AMBULATORIO", r.Categoria);
        var h = Analisis(r, "HOSPITALARIO");
        Assert.Equal(ResultadoAnalisis.Descartado, h.Resultado);
        Assert.Contains(h.EnContra, x => x.Que.Contains("otro evento"));
    }

    [Fact]
    public void Una_internacion_en_las_mismas_fechas_que_la_factura_no_deja_decidir()
    {
        var consultaDelAlta = FacturaConsulta.Replace("08/11/2026", "05/11/2026");
        var r = MotorTipoReembolso.Evaluar(Sobre(EpicrisisNoche, consultaDelAlta), Cfg());
        Assert.Null(r.Categoria);
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "AMBULATORIO").Resultado);
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "HOSPITALARIO").Resultado);
    }

    [Fact]
    public void Parto_o_cesarea_con_factura_de_clinica_es_hospitalario_aunque_falten_las_fechas()
    {
        const string epicrisis = "EPICRISIS\nSe realiza cesárea segmentaria sin complicaciones. Recién nacido vivo.";
        const string factura = "CLINICA MATERNIDAD SANTA ANA\nFACTURA 001-001-000004444\nCLAVE DE ACCESO 1\nFecha Emisión: 06/11/2026\nSERVICIOS 1 900.00 900.00\nVALOR TOTAL 900.00";
        var r = MotorTipoReembolso.Evaluar(Sobre(epicrisis, factura), Cfg());
        Assert.Equal("HOSPITALARIO", r.Categoria);
    }

    [Fact]
    public void Facturas_ambulatorias_fuera_de_las_fechas_del_evento_pueden_ser_mixto_y_no_decide_el_motor()
    {
        var consultaDespues = FacturaConsulta.Replace("08/11/2026", "30/11/2026");
        var r = MotorTipoReembolso.Evaluar(Sobre(EpicrisisNoche, FacturaInternacion, consultaDespues), Cfg());
        Assert.Null(r.Categoria);
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "MIXTO").Resultado);
        Assert.Equal(ResultadoAnalisis.Confirmado, Analisis(r, "HOSPITALARIO").Resultado);
        Assert.Contains("Mixto", r.Explicacion);
        Assert.Equal("MIXTO", r.Sugerencia);   // va a revisión por Mixto: eso sugiere
    }

    [Fact]
    public void Onco_necesita_producto_oncologico_cancer_escrito_y_tratamiento()
    {
        const string informe = "INFORME MEDICO\nDiagnóstico: C50.9 Carcinoma de mama\nSe administra quimioterapia ciclo 3";
        Assert.Equal("ONCO", MotorTipoReembolso.Evaluar(SobreApp(800, null, null, "ONC", informe), Cfg()).Categoria);
        // Sin tratamiento escrito no es Onco.
        var sinTratamiento = MotorTipoReembolso.Evaluar(SobreApp(800, null, null, "ONC", "INFORME MEDICO\nDiagnóstico: C50.9 Carcinoma de mama"), Cfg());
        Assert.NotEqual("ONCO", sinTratamiento.Categoria);
        Assert.Equal(ResultadoAnalisis.Descartado, Analisis(sinTratamiento, "ONCO").Resultado);
        // Sin producto oncológico, no es Onco.
        Assert.NotEqual("ONCO", MotorTipoReembolso.Evaluar(SobreApp(800, null, null, "IND", informe), Cfg()).Categoria);
    }

    // ------------------------------------------------------------------ 2026.12.10: medido en mayo-septiembre

    [Fact]
    public void Producto_oncologico_y_cancer_que_puso_el_cliente_es_onco()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(800, new[] { "MED" }, new[] { "C50" }, "ONC", FacturaConsulta), Cfg());
        Assert.Equal("ONCO", r.Categoria);
        Assert.Contains(Analisis(r, "ONCO").Encontrado, h => h.Que.StartsWith("Diagnóstico de cáncer que puso el cliente: C50"));
    }

    [Fact]
    public void Cancer_del_cliente_y_gasto_oncologico_es_onco_aunque_el_contrato_no_sea_oncologico()
    {
        var s = SobreApp(800, new[] { "MED" }, new[] { "D05" }, "IND", FacturaConsulta);
        s.Marcas.Add("onco");
        var r = MotorTipoReembolso.Evaluar(s, Cfg());
        Assert.Equal("ONCO", r.Categoria);
        Assert.Contains(Analisis(r, "ONCO").Encontrado, h => h.Que == "El cliente marcó «Gasto oncológico»");
        Assert.Empty(Analisis(r, "ONCO").EnContra);
    }

    [Theory]
    [InlineData("C50", "IND", false)]   // cáncer sin producto ni casilla
    [InlineData(null, "ONC", false)]    // producto sin diagnóstico de cáncer
    [InlineData("J06", "IND", true)]    // casilla con un diagnóstico que no es de cáncer
    public void Una_sola_de_las_senales_no_hace_onco(string? dx, string producto, bool gasto)
    {
        var s = SobreApp(800, new[] { "MED" }, dx == null ? null : new[] { dx }, producto, FacturaConsulta);
        if (gasto) s.Marcas.Add("onco");
        var r = MotorTipoReembolso.Evaluar(s, Cfg());
        Assert.NotEqual("ONCO", r.Categoria);
        Assert.Equal(ResultadoAnalisis.Descartado, Analisis(r, "ONCO").Resultado);
    }

    [Fact]
    public void Solo_ambulatorio_posible_y_nada_hospitalario_del_cliente_es_ambulatorio()
    {
        // Un diagnóstico HH escrito deja Ambulatorio en probable; si el cliente no marcó atención hospitalaria, no puso cáncer
        // y declaró poco, es Ambulatorio (casi siempre es una consulta de control).
        const string controlCatarata = "INFORME DE CONSULTA\nFecha: 08/11/2026\nDiagnóstico: H25.1 Catarata senil\nControl en 3 meses";
        var r = MotorTipoReembolso.Evaluar(SobreApp(40, new[] { "CON_MED" }, null, null, FacturaConsulta, controlCatarata), Cfg());
        Assert.Equal("AMBULATORIO", r.Categoria);
        Assert.Equal(ReglaFija.AmbSoloPosible, r.Regla);
        Assert.Equal("3 documentos y cliente", r.Paso);
        Assert.Contains("no lo confirman del todo", r.Explicacion);
    }

    [Theory]
    [InlineData(40, "ATE_HOS", null, null)]       // marcó atención hospitalaria
    [InlineData(4500, "CON_MED", null, null)]     // declaró más que el máximo de Ambulatorio
    [InlineData(40, "CON_MED", "C50", null)]      // puso un diagnóstico de cáncer
    [InlineData(40, "CON_MED", null, "ONC")]      // producto oncológico
    public void Solo_ambulatorio_posible_con_algo_del_cliente_va_a_revision(int valor, string cat, string? dx, string? producto)
    {
        const string controlCatarata = "INFORME DE CONSULTA\nFecha: 08/11/2026\nDiagnóstico: H25.1 Catarata senil\nControl en 3 meses";
        var r = MotorTipoReembolso.Evaluar(SobreApp(valor, new[] { cat }, dx == null ? null : new[] { dx }, producto, FacturaConsulta, controlCatarata), Cfg());
        Assert.NotEqual(ReglaFija.AmbSoloPosible, r.Regla);
        Assert.NotEqual("AMBULATORIO", r.Categoria);
    }

    [Theory]
    [InlineData(1500, true)]
    [InlineData(1499.99, false)]
    public void Ambulatorio_con_atencion_hospitalaria_y_monto_alto_va_a_revision(double valor, bool revision)
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp((decimal)valor, new[] { "ATE_HOS" }, null, null, FacturaConsulta), Cfg());
        if (revision)
        {
            Assert.Null(r.Categoria);
            Assert.Contains("marcó «Atención hospitalaria» y declaró US$ 1.500,00", r.Explicacion);
            Assert.Equal("AMBULATORIO", r.Sugerencia);
        }
        else Assert.Equal("AMBULATORIO", r.Categoria);
    }

    [Fact]
    public void Con_el_monto_de_revision_en_cero_no_se_revisa()
    {
        var c = Cfg(); c.MontoRevisarAteHos = 0;
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(SobreApp(2500, new[] { "ATE_HOS" }, null, null, FacturaConsulta), c).Categoria);
    }

    // ------------------------------------------------------------------ tipos que siempre revisa una persona

    [Fact]
    public void Hospitalario_confirmado_va_a_revision_con_su_sugerencia_si_lo_revisa_siempre_una_persona()
    {
        var c = Cfg(); c.RevisarSiempre.Add("HOSPITALARIO");
        var r = MotorTipoReembolso.Evaluar(Sobre(EpicrisisNoche, FacturaInternacion), c);
        Assert.Null(r.Categoria);
        Assert.Equal(("HOSPITALARIO", "5 revisión"), (r.Sugerencia, r.Paso));
        Assert.Equal(ResultadoAnalisis.Confirmado, Analisis(r, "HOSPITALARIO").Resultado);
        Assert.Contains("«Hospitalario» lo revisa siempre una persona", r.Explicacion);
    }

    [Fact]
    public void HH_confirmado_va_a_revision_con_su_sugerencia_si_lo_revisa_siempre_una_persona()
    {
        var c = Cfg(); c.RevisarSiempre.Add("HH");
        var r = MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaCatarata, FacturaQuirofano), c);
        Assert.Null(r.Categoria);
        Assert.Equal("HH", r.Sugerencia);
    }

    [Fact]
    public void Revisar_un_tipo_no_toca_a_los_demas()
    {
        var c = Cfg(); c.RevisarSiempre.Add("HOSPITALARIO"); c.RevisarSiempre.Add("HH");
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(Sobre(FacturaConsulta), c).Categoria);
    }

    [Theory]
    [InlineData(null, null, "HH,HOSPITALARIO")]          // sin filas en la base: Hospitalario y HH
    [InlineData("0", null, "HH")]
    [InlineData("0", "0", "")]
    [InlineData("1", "1", "HH,HOSPITALARIO")]
    public void Sin_parametro_Hospitalario_y_HH_van_a_revision(string? hosp, string? hh, string esperado)
    {
        var p = new Dictionary<string, string>();
        if (hosp != null) p["REVISAR_HOSPITALARIO"] = hosp;
        if (hh != null) p["REVISAR_HH"] = hh;
        var cats = new[] { "AMBULATORIO", "HOSPITALARIO", "HH" }
            .Select(k => new TipoReembolsoCategoria { Codigo = k, Nombre = k, ValorZendesk = "", Activa = true }).ToArray();
        var c = TipoReembolsoService.ArmarConfiguracion(p, Array.Empty<TipoReembolsoLista>(), Array.Empty<TipoReembolsoRegla>(), cats);
        Assert.Equal(esperado, string.Join(",", c.RevisarSiempre.OrderBy(x => x, StringComparer.Ordinal)));
    }

    [Fact]
    public void Una_regla_aprendida_de_sobres_pasados_se_anota_pero_no_decide()
    {
        var c = Cfg();
        c.Reglas.Add(new ConfiguracionTipoReembolso.ReglaSenal(7, "dx J34", new[] { "dx J34" }, "HH", 0.95m, 0.97m));
        var r = MotorTipoReembolso.Evaluar(SobreApp(900, null, new[] { "J34" }, null), c);
        Assert.Null(r.Categoria);
        Assert.Contains(r.Evidencia.Reglas, x => x.Id == 7);
    }

    [Fact]
    public void Si_va_a_revision_sugiere_el_probable()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaHernia), Cfg());
        Assert.Null(r.Categoria);
        Assert.Equal("HOSPITAL_DIA", r.Sugerencia);
    }

    // ------------------------------------------------------------------ paso 6: lo que se le manda a la IA

    [Fact]
    public void A_la_IA_van_la_tabla_por_tipo_y_las_facturas_completas_primero()
    {
        var epicrisisLarga = EpicrisisNoche + "\n" + string.Join("\n", Enumerable.Range(0, 400).Select(i => $"control de signos vitales {i}"));
        var s = Sobre(epicrisisLarga, FacturaConsulta.Replace("08/11/2026", "05/11/2026"));
        var c = Cfg();
        var m = IaTipoReembolso.ArmarMensajeConAviso(s, MotorTipoReembolso.Evaluar(s, c), c, 30000);
        Assert.Contains("Hospitalario: Probable", m.Texto);
        Assert.Contains("Ambulatorio: Probable", m.Texto);
        Assert.Contains("CONSULTA MEDICA ESPECIALIDAD 1 40.00 40.00", m.Texto);
        Assert.True(m.Texto.IndexOf("=== doc2.pdf", StringComparison.Ordinal) < m.Texto.IndexOf("=== doc1.pdf", StringComparison.Ordinal));
        Assert.Empty(m.NoEntraron);
    }

    [Fact]
    public void Lo_que_lleno_el_cliente_en_el_App_no_va_a_la_IA()
    {
        var s = SobreApp(4321.09m, new[] { "ATE_HOS" }, new[] { "K35" }, null, EpicrisisNoche);
        var m = IaTipoReembolso.ArmarMensajeConAviso(s, MotorTipoReembolso.Evaluar(s, Cfg()), Cfg(), 30000);
        Assert.DoesNotContain("4.321", m.Texto);
        Assert.DoesNotContain("ATE_HOS", m.Texto);
        Assert.DoesNotContain("K35", m.Texto);
    }

    [Fact]
    public void Si_algo_no_entra_en_el_tope_lo_avisa()
    {
        var facturaLarga = FacturaInternacion + "\n" + string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"MEDICAMENTO {i} 1 1.00 1.00"));
        var s = Sobre(EpicrisisNoche, facturaLarga);
        var m = IaTipoReembolso.ArmarMensajeConAviso(s, MotorTipoReembolso.Evaluar(s, Cfg()), Cfg(), 3000);
        Assert.Contains(m.NoEntraron, x => x.Contains("doc2.pdf"));
        Assert.Contains(m.NoEntraron, x => x.Contains("doc1.pdf"));
    }

    [Fact]
    public void La_IA_puede_decir_HH_solo_si_los_documentos_traen_el_diagnostico_o_el_procedimiento()
    {
        var c = Cfg();
        Assert.True(AnalisisPorTipo.HHEscrito(MotorTipoReembolso.Evaluar(Sobre(ProtocoloMismoDiaCatarata), c).Evidencia, c));
        Assert.False(AnalisisPorTipo.HHEscrito(MotorTipoReembolso.Evaluar(SobreApp(900, null, new[] { "H25" }, null, ProtocoloMismoDiaHernia), c).Evidencia, c));
    }

    // ------------------------------------------------------------------ paso 7: lo del App contra lo del documento

    [Fact]
    public void Compara_lo_que_dijo_el_cliente_con_lo_que_dicen_los_documentos()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(720.50m, new[] { "CON_MED" }, new[] { "K80" }, null, EpicrisisNoche, FacturaInternacion, FacturaInternacion), Cfg());
        var k = r.Evidencia.Comparacion!;
        Assert.Equal((false, true, false), (k.AtencionApp, k.AtencionDocumentos, k.AtencionCoincide));
        // La misma factura adjunta dos veces se cuenta una vez.
        Assert.Equal((720.50m, 720.50m, true), (k.ValorApp, k.ValorDocumentos, k.ValorCoincide));
        Assert.Equal(true, k.DxCoincide);
    }

    // ------------------------------------------------------------------ lo que enseñó un sobre real (septoplastia, 7-dic-2026)
    // Textos anonimizados del sobre: la factura del SRI, su desglose subido dos veces (uno sin el número legible) y el
    // formulario de antecedentes con «número de cesáreas».

    private const string FacturaSri =
        "CENTRO QUIRURGICO EJEMPLO\nR.U.C: 1790000000001 FACTURA No. 001-001-000000219 NUMERO AUTORIZACION 2608202601\n" +
        "Fecha Emisión: 26/08/2026\nCODIGO CANT DESCRIPCION PRECIO UNITARIO DESCUENTO PRECIO TOTAL OTO001 1 INTERVENCION DE SEPTOPLASTIA\n" +
        "SUBTOTAL 0%\n$\n3,500.00\nIVA\n$\n0.00\nVALOR TOTAL\n$\n3,500.00\nRUC PROVEEDOR";

    private const string DesgloseConNumero =
        "DESGLOSE DE LA CUENTA\nNúmero de factura: 001-001-000000219 Fecha de la factura: 2026-08-26 Diagnóstico: desvío de tabique J34.2\n" +
        "CANT. DETALLE VALOR\nQUIROFANO 1 900,00\nANESTESIA 1 600,00\nRECUPERACION 1 200,00\nSUBTOTAL\n3.500,00\nIVA\n0,00\n" +
        "HONORARIOS PROFESIONALES MEDICO ANESTESIOLOGO TOTAL\n3500,00";

    private const string DesgloseSinNumero =
        "DESGLOSE DE LA CUENTA\nNúmero de factura: Fecha de la factura: Diagnóstico: desvío de tabique J34.2\n" +
        "CANT. DETALLE VALOR\nQUIROFANO 1 900,00\nANESTESIA 1 600,00\nRECUPERACION 1 200,00\nSUBTOTAL\n3.500,00\nIVA\n0,00\n" +
        "HONORARIOS PROFESIONALES MEDICO ANESTESIOLOGO TOTAL\n3500,00";

    private const string AntecedentesGineco =
        "ANTECEDENTES GINECO OBSTETRICOS\nNUMERO GESTAS NUMERO PARTOS NUMERO ABORTOS NUMERO CESAREAS NUMERO HIJOS VIVOS\n" +
        "FECHA ULTIMA MENSTRUACION FECHA ULTIMO PARTO\nANTECEDENTES PATOLOGICOS FAMILIARES: CANCER\n" +
        "1. CARDIOPATIA 2. HIPERTENSION 3. ENF. C. VASCULAR 4. METABOLICO 5. CANCER 6. TUBERCULOSIS 7. ENF. MENTAL";

    [Fact]
    public void Lee_el_total_de_la_factura_del_SRI_con_coma_de_miles_y_signo_de_dolar()
    {
        var d = LecturaDocumentos.Leer("f.pdf", FacturaSri, Cfg(), new DateTime(2026, 12, 5));
        Assert.Equal((3500m, "001-001-000000219", new DateTime(2026, 8, 26)), (d.TotalFactura, d.NumeroFactura, d.FechaFactura));
    }

    [Fact]
    public void Lee_la_fecha_escrita_como_fecha_de_la_factura()
    {
        var d = LecturaDocumentos.Leer("d.pdf", DesgloseConNumero, Cfg(), new DateTime(2026, 12, 5));
        Assert.Equal(new DateTime(2026, 8, 26), d.FechaFactura);
    }

    [Theory]
    [InlineData(AntecedentesGineco, false)]
    [InlineData("Antecedentes quirúrgicos: cesárea anterior hace 5 años", false)]
    [InlineData("Cesáreas previas: 2", false)]
    [InlineData("PROTOCOLO OPERATORIO\nProcedimiento: cesárea segmentaria", true)]
    [InlineData("EPICRISIS\nParto normal, recién nacido vivo", true)]
    [InlineData("Se realiza cesárea de emergencia", true)]
    public void El_parto_es_el_del_evento_no_el_de_los_antecedentes(string texto, bool parto)
    {
        Assert.Equal(parto, LecturaDocumentos.Leer("x.pdf", texto, Cfg(), new DateTime(2026, 12, 5)).Parto);
    }

    [Fact]
    public void Los_antecedentes_gineco_obstetricos_no_hacen_hospitalario_a_una_septoplastia()
    {
        var r = MotorTipoReembolso.Evaluar(SobreApp(3500m, new[] { "ATE_HOS" }, new[] { "J34" }, null,
                                                    FacturaSri, DesgloseConNumero, DesgloseSinNumero, AntecedentesGineco), Cfg());
        Assert.NotEqual(ResultadoAnalisis.Confirmado, Analisis(r, "HOSPITALARIO").Resultado);
        Assert.Null(r.Categoria);   // sin fechas de ingreso y alta no se confirma hospital del día: va a la IA o a revisión
        // Hospital del día y HH son posibles y la septoplastia está en la lista HH: sugiere HH.
        Assert.Equal("HH", r.Sugerencia);
    }

    [Fact]
    public void El_cancer_de_los_antecedentes_familiares_no_es_el_del_paciente()
    {
        Assert.Empty(LecturaDocumentos.Leer("x.pdf", AntecedentesGineco, Cfg(), new DateTime(2026, 12, 5)).Cancer);
        Assert.NotEmpty(LecturaDocumentos.Leer("x.pdf", "Diagnóstico: cáncer de mama, en quimioterapia", Cfg(), new DateTime(2026, 12, 5)).Cancer);
    }

    [Fact]
    public void La_factura_su_desglose_y_la_copia_sin_numero_cuentan_una_vez()
    {
        Assert.All(new[] { DesgloseConNumero, DesgloseSinNumero },
                   t => Assert.Contains(ClaseDocumento.Factura, LecturaDocumentos.Leer("d.pdf", t, Cfg(), new DateTime(2026, 12, 5)).Clases));
        var r = MotorTipoReembolso.Evaluar(SobreApp(3500m, new[] { "ATE_HOS" }, new[] { "J34" }, null,
                                                    FacturaSri, DesgloseConNumero, DesgloseSinNumero), Cfg());
        Assert.Equal((3500m, true), (r.Evidencia.Comparacion!.ValorDocumentos, r.Evidencia.Comparacion.ValorCoincide));
    }

    [Fact]
    public void Dos_facturas_distintas_con_el_mismo_total_se_suman()
    {
        var otra = FacturaConsulta.Replace("000000123", "000000124");
        var r = MotorTipoReembolso.Evaluar(SobreApp(80m, null, null, null, FacturaConsulta, otra), Cfg());
        Assert.Equal(80m, r.Evidencia.Comparacion!.ValorDocumentos);
    }

    // Emergencia sin hospitalización (caso real de producción, 7-dic-2026): el detalle de cargos del hospital no dice
    // «factura», pero trae SUBTOTAL, IVA y TOTAL; el formulario de emergencia trae fecha de ingreso y salida el mismo día.
    private const string CargosEmergencia =
        "EMERGENCIA\nFECHA DE INGRESO 3/12/2026 FECHA DE SALIDA 3/12/2026\nCONDICION AL SALIR: VIVO AUTORIZACION:\n" +
        "03/12/2026 EMERGENCIA\n10001 1 VISITA EN EMERGENCIA PARA EVALUACION Y MANEJO 1\n" +
        "03/12/2026 EMERGENCIA\n10002 1 CUBICULO DE EMERGENCIA\nTOTALES: 85.40\nSUBTOTAL:\nIVA:\nTOTAL:";

    [Fact]
    public void Un_detalle_de_cargos_sin_la_palabra_factura_es_factura()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(CargosEmergencia), Cfg());
        Assert.Equal(ResultadoAnalisis.Confirmado, Analisis(r, "AMBULATORIO").Resultado);   // cobra emergencia: ni internación ni quirófano
        Assert.Equal("AMBULATORIO", r.Categoria);                                          // el mismo día solo hace probable a Hospital del día
        Assert.Equal(ResultadoAnalisis.Probable, Analisis(r, "HOSPITAL_DIA").Resultado);
    }

    [Fact]
    public void Que_falte_la_factura_no_descarta_ambulatorio()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre("CERTIFICADO MEDICO\nACUDE A CONSULTA EXTERNA EL 03/12/2026"), Cfg());
        var am = Analisis(r, "AMBULATORIO");
        Assert.Equal(ResultadoAnalisis.Probable, am.Resultado);   // se descarta solo con algo en contra
        Assert.Contains("Una factura en los documentos", am.NoEncontrado);
        Assert.Empty(am.EnContra);
    }

    [Fact]
    public void Un_ticket_sin_validez_tributaria_no_es_factura()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre("(NO POSEE VALIDEZ TRIBUTARIA)\nTICKET NO.:\nTOTAL\nEMERGENCIA SIN IVA\nTOTAL 40.00"), Cfg());
        Assert.Contains("Una factura en los documentos", Analisis(r, "AMBULATORIO").NoEncontrado);
    }
}
