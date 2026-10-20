using app_ocr_ai_models.Services.Sobres;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Historial del paciente en Armonix, también para un sobre nuevo. Datos reales del 13-oct-2026: NA-2990758 (somatropina en
// Farmarapid, factura 006-100-000066363, CIE-10 E784 · M891 · M892) y las compras anteriores del mismo paciente.
// =============================================================================
public class HistorialPacienteTests
{
    private static readonly DateTime Hoy = new(2026, 10, 13);
    private const string Farmarapid = "0992699043001";
    private static string Clave(string ruc) => "0109202601" + ruc + new string('1', 26);

    private static FilaHistorial Compra(long reclamo, string sobre, string fecha, decimal presentado, decimal pagado, string factura,
                                        string dx = "E784", decimal noCubierto = 0, string? motivo = null, string concepto = "MEDICINA",
                                        string prestador = "FARMARAPID CIA. LTDA") =>
        new(reclamo, 0, sobre, DateTime.Parse(fecha), 10, presentado, noCubierto, pagado, dx, null, null, dx, concepto, prestador, factura, noCubierto, motivo);

    private static FacturaArmonix Lr22(long reclamo, string factura, string ruc = Farmarapid) => new(reclamo, 0, factura, Clave(ruc));

    private static readonly FilaHistorial[] Compras =
    {
        Compra(1, "NA-2880964", "2026-07-18", 480m, 285.12m, "006-100-000060001"),
        Compra(2, "NA-2943504", "2026-09-01", 240m, 141.12m, "006-100-000064731"),
        Compra(3, "NA-2960019", "2026-09-14", 50m, 27.12m, "006-100-000066019"),
        Compra(4, "NA-2996128", "2026-09-30", 240m, 121.14m, "006-100-000067804"),
    };
    private static readonly FacturaArmonix[] FacturasCompras =
    {
        Lr22(1, "006-100-000060001"), Lr22(2, "006-100-000064731"), Lr22(3, "006-100-000066019"), Lr22(4, "006-100-000067804"),
    };
    private static readonly Dictionary<string, string> Catalogo = new() { ["E784"] = "OTRA HIPERLIPIDEMIA" };

    [Fact]
    public void Los_cie10_se_leen_junto_a_diagnostico_y_no_en_cualquier_codigo_del_documento()
    {
        var textos = new[]
        {
            "Diagnóstico: E784 Otra hiperlipidemia - M891 Detención del crecimiento epifisario - M892 Otros trastornos del desarrollo",
            "BIOSID C 16 4 43257- HHT 4.0 UI SOMATROPINA AMP X1 127771 202609 H507051 18.00",   // registro sanitario: no es un CIE-10
            "CIE-10: J20.9 bronquitis aguda",
            null,
        };
        Assert.Equal(new[] { "E784", "J209", "M891", "M892" }, HistorialPacienteService.Cie10DeTextos(textos));
    }

    [Fact]
    public void Los_cie10_que_declara_el_afiliado_se_leen_del_ticket()
    {
        // El primer comentario del ticket de NA-2943504 y de NA-2980788 (tal cual los manda el App).
        Assert.Equal(new[] { "E784", "M891", "M892" }, HistorialPacienteService.Cie10Declarados(
            "E784 - OTRA HIPERLIPIDEMIA,  M891 - DETENCION DEL CRECIMIENTO EPIFISARIO,  M892 - OTROS TRASTORNOS DEL DESARROLLO"));
        Assert.Equal(new[] { "J20", "J304" }, HistorialPacienteService.Cie10Declarados("J20 - BRONQUITIS AGUDA,  J304 - RINITIS ALERGICA, NO ESPECIFICADA"));
        Assert.Empty(HistorialPacienteService.Cie10Declarados("📋 Resumen ✅ Factura validada con XML: 1"));
    }

    [Theory]
    [InlineData("006-100-000066363", "6-100-66363")]
    [InlineData("6-100-66363", "6-100-66363")]
    [InlineData("006100000066363", "6-100-66363")]
    [InlineData("FACTURA No. 001 002 000012988", "1-2-12988")]
    [InlineData("12345", null)]
    [InlineData(null, null)]
    public void El_numero_de_factura_se_compara_sin_ceros_ni_separadores(string? numero, string? esperado) =>
        Assert.Equal(esperado, HistorialPacienteService.ClaveFactura(numero));

    [Fact]
    public void Un_sobre_nuevo_ve_las_compras_seguidas_del_mismo_diagnostico_al_mismo_prestador()
    {
        var h = HistorialPacienteService.Armar(Compras, FacturasCompras, new[] { "E784", "M891", "M892" },
            new[] { new FacturaDelSobre(Farmarapid, "006-100-000066363") }, Catalogo, Hoy);

        Assert.Equal(4, h.MismoDx.Count);
        Assert.All(h.Atenciones, a => Assert.Equal(Farmarapid, a.Ruc));
        Assert.Null(h.Atenciones.FirstOrDefault(a => a.FacturaDeEsteSobre != null));
        var s = Assert.Single(h.Senales);
        Assert.Equal("warn", s.Tono);
        Assert.Equal("4 veces en 30 días", s.Corto);   // las tres de septiembre y este sobre (misma farmacia por RUC)
        Assert.Contains("3 en 30 días (01-sep, 14-sep, 30-sep) por US$ 530,00, y este sobre", s.Texto);
        Assert.Contains("Las facturas son distintas: no es doble pago.", s.Texto);
        Assert.Equal("E784 Otra hiperlipidemia", h.ConDescripcion("E784"));

        var texto = HistorialPacienteService.TextoParaModelo(h)!;
        Assert.Contains("4 atenciones (4 por reembolso, 0 en la red)", texto);
        Assert.Contains("AVISO: FARMARAPID CIA. LTDA, por el mismo diagnóstico (E784)", texto);
        Assert.Contains("30/09/2026 · sobre NA-2996128 · reclamo 4-0 · FARMARAPID CIA. LTDA · MEDICINA · factura 006-100-000067804", texto);
        Assert.Contains("NO son un duplicado: duplicado es la MISMA factura", texto);
    }

    [Fact]
    public void La_misma_factura_de_este_sobre_ya_liquidada_en_otro_sobre_es_alerta()
    {
        var h = HistorialPacienteService.Armar(Compras, FacturasCompras, new[] { "E784" },
            new[] { new FacturaDelSobre(Farmarapid, "6-100-64731") }, Catalogo, Hoy);

        var alerta = Assert.Single(h.Senales, s => s.Tono == "bad");
        Assert.Contains("La factura 006-100-000064731 de este sobre ya se liquidó en el sobre NA-2943504 el 01-sep (pagado US$ 141,12)", alerta.Texto);
        Assert.Contains("reconsideración", alerta.Texto);
    }

    [Fact]
    public void El_mismo_numero_de_otro_prestador_no_es_la_misma_factura()
    {
        var h = HistorialPacienteService.Armar(Compras, FacturasCompras, new[] { "E784" },
            new[] { new FacturaDelSobre("1790010937001", "006-100-000064731") }, Catalogo, Hoy);
        Assert.DoesNotContain(h.Senales, s => s.Tono == "bad");
    }

    [Fact]
    public void Lo_negado_se_agrupa_por_motivo_con_cuantas_veces_y_cuanto()
    {
        const string vitaminas = "Los gastos por vitaminas no tienen cobertura, ya que forman parte de las exclusiones de su contrato";
        var filas = new[]
        {
            Compra(10, "NA-2980788", "2026-09-26", 76.55m, 0m, "037-100-000675427", "J20", 41.85m, vitaminas, "GASTO NO BONIFICADO", "VERIS S.A."),
            Compra(11, "NA-2900001", "2026-05-02", 20m, 0m, "037-100-000600000", "J20", 20m, vitaminas + "  ", "GASTO NO BONIFICADO", "VERIS S.A."),
            Compra(12, "NA-2990772", "2026-10-02", 63m, 0m, "001-002-000012988", "E784", 31m, "Su plan reconoce hasta $32.00 por consultas médicas.", "Visita en consultorio", "ACOSTA CARDENAS JOHANNA MARCELA"),
        };
        var h = HistorialPacienteService.Armar(filas, Array.Empty<FacturaArmonix>(), new[] { "E784" }, Array.Empty<FacturaDelSobre>(), Catalogo, Hoy);

        Assert.Equal(2, h.Negado.Count);
        Assert.Equal(3, h.LineasNegadas);
        Assert.Equal(2, h.MotivosNegados);
        var v = h.Negado.Single(n => n.Motivo.StartsWith("Los gastos por vitaminas"));
        Assert.Equal(2, v.Veces);
        Assert.Equal(61.85m, v.Valor);
        Assert.Equal(new DateTime(2026, 9, 26), v.Ultima);
        Assert.Contains("26/09/2026 · GASTO NO BONIFICADO · US$ 61,85 no cubierto (2 veces): Los gastos por vitaminas", HistorialPacienteService.TextoParaModelo(h));
    }

    [Fact]
    public void Se_ven_los_ocho_motivos_mas_recientes_y_se_cuentan_todos()
    {
        var filas = Enumerable.Range(1, 10).Select(i => Compra(100 + i, $"NA-{i}", $"2026-{i:00}-05", 10m, 0m, $"001-001-{i:000000000}", "J20", 10m, $"Motivo {i}")).ToArray();
        var h = HistorialPacienteService.Armar(filas, Array.Empty<FacturaArmonix>(), new[] { "J20" }, Array.Empty<FacturaDelSobre>(), Catalogo, Hoy);
        Assert.Equal(8, h.Negado.Count);
        Assert.Equal("Motivo 10", h.Negado[0].Motivo);
        Assert.Equal(10, h.MotivosNegados);
        Assert.Equal(10, h.LineasNegadas);
        Assert.Contains("… y 2 motivos más, anteriores.", HistorialPacienteService.TextoParaModelo(h));
    }

    [Fact]
    public void Sin_cie10_en_los_documentos_no_se_busca_el_mismo_diagnostico_ni_se_avisa_frecuencia()
    {
        var h = HistorialPacienteService.Armar(Compras, FacturasCompras, Array.Empty<string>(), Array.Empty<FacturaDelSobre>(), Catalogo, Hoy);
        Assert.Empty(h.MismoDx);
        Assert.Empty(h.Senales);
        Assert.Contains("No se leyó un CIE-10 en los documentos de este sobre", HistorialPacienteService.TextoParaModelo(h));
    }

    [Fact]
    public void Paciente_sin_atenciones_no_le_dice_nada_al_modelo()
    {
        var h = HistorialPacienteService.Armar(Array.Empty<FilaHistorial>(), Array.Empty<FacturaArmonix>(), new[] { "E230" }, Array.Empty<FacturaDelSobre>(), Catalogo, Hoy);
        Assert.Empty(h.Atenciones);
        Assert.Null(HistorialPacienteService.TextoParaModelo(h));
    }

    [Theory]
    [InlineData(10, "Pagado", "pagado")]
    [InlineData(6, "Asume Pagado", "por pagar")]
    [InlineData(22, "En Proceso", "en pago (enviado al banco)")]
    [InlineData(43, "Pagado por Contabilidad", "pagado por contabilidad")]
    [InlineData(250, null, "estado 250")]
    public void El_estado_se_dice_con_el_catalogo_de_armonix(int codigo, string? catalogo, string esperado) =>
        Assert.Equal(esperado, HistorialPacienteService.Estado(codigo, catalogo));

    [Fact]
    public void Las_fechas_de_otro_anio_llevan_el_anio()
    {
        Assert.Equal("16-sep", HistorialPacienteService.Fecha(new DateTime(2026, 9, 16), Hoy));
        Assert.Equal("18-dic-25", HistorialPacienteService.Fecha(new DateTime(2025, 12, 18), Hoy));
    }

    // Lo leído se guarda media hora para la pantalla, el dictamen y el chat: la clave lleva todo lo que cambia el resultado.
    [Fact]
    public void La_clave_de_lo_leido_no_depende_del_orden_pero_si_de_la_persona_y_el_sobre()
    {
        var f1 = new FacturaDelSobre("1790010937001", "001-002-000123");
        var f2 = new FacturaDelSobre("0990004196001", "002-001-000456");
        var a = HistorialPacienteService.ClaveHistorial(4534905, "NA-2992838", new[] { "K29", "D126" }, new[] { f1, f2 });
        var b = HistorialPacienteService.ClaveHistorial(4534905, "na-2992838 ", new[] { "D126", "K29" }, new[] { f2, f1 });
        Assert.Equal(a, b);
        Assert.NotEqual(a, HistorialPacienteService.ClaveHistorial(4534906, "NA-2992838", new[] { "K29", "D126" }, new[] { f1, f2 }));
        Assert.NotEqual(a, HistorialPacienteService.ClaveHistorial(4534905, "NA-2992839", new[] { "K29", "D126" }, new[] { f1, f2 }));
        Assert.NotEqual(a, HistorialPacienteService.ClaveHistorial(4534905, "NA-2992838", new[] { "K29" }, new[] { f1, f2 }));
    }
}

