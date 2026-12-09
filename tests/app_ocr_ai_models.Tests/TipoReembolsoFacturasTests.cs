using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>Facturas electrónicas del sobre (motores 2026.12.12 a 2026.12.14): clave de acceso, tipo de cobro de cada renglón
/// y las reglas AMB_FACTURAS, AMB_XML y AMB_CANCER_XML.</summary>
public class TipoReembolsoFacturasTests
{
    private const string Clave = "0103202601099147521400120010040001967580019675810";

    [Theory]
    [InlineData("HABITACION PRIVADA", CobroRenglon.Habitacion)]
    [InlineData("Paracetamol suspensión 120 ml", CobroRenglon.Medicamento)]   // «suspensión» no es «pensión»
    [InlineData("DERECHO DE SALA DE OPERACIONES", CobroRenglon.Quirofano)]
    [InlineData("Honorarios cirujano principal", CobroRenglon.HonorarioCirugia)]
    [InlineData("HEMOGRAMA COMPLETO", CobroRenglon.Laboratorio)]
    [InlineData("Consulta médica especialidad", CobroRenglon.Consulta)]
    [InlineData("QUIMIOTERAPIA CICLO 3", CobroRenglon.Onco)]
    [InlineData("TAXUS COMP 20MG CAJ*30", CobroRenglon.Onco)]
    [InlineData("XALUT 40MG (ENZALUTAMIDA) CAP.X120", CobroRenglon.Onco)]
    [InlineData("PET CT CUERPO TOTAL", CobroRenglon.Onco)]
    [InlineData("INSTILACION VESICAL DE QT", CobroRenglon.Onco)]
    [InlineData("algo que no se sabe", CobroRenglon.SinClasificar)]
    public void Clasifica_el_renglon(string descripcion, string cobro) => Assert.Equal(cobro, CobroRenglon.Clase(descripcion));

    [Fact]
    public void Encuentra_la_clave_partida_y_pegada_a_la_fecha()
    {
        Assert.True(ResumenFacturas.ClaveValida(Clave));
        Assert.Equal(new[] { Clave }, ResumenFacturas.Claves("CLAVE DE ACCESO\n" + Clave[..20] + " " + Clave[20..40] + "\n" + Clave[40..] + "03032026"));
        Assert.Empty(ResumenFacturas.Claves(Clave[..48] + "9"));   // dígito verificador malo
    }

    private static ResumenFacturas Resumen(params (string Desc, decimal Valor)[] renglones)
    {
        var f = new FacturaElectronica(Clave, "0991475214001", "FARMACIA", "Farmacia",
                                       renglones.Select(r => new RenglonFactura(r.Desc, 1, r.Valor, CobroRenglon.Clase(r.Desc))).ToList());
        return ResumenFacturas.Armar(new[] { f }, new[] { ("factura.pdf", "FACTURA clave de acceso " + Clave + " subtotal iva total") },
                                     new[] { new LecturaDocumento { Nombre = "factura.pdf", Clases = { ClaseDocumento.Factura } } });
    }

    private static readonly ConfiguracionTipoReembolso C = new() { RevisarSiempre = new() };

    [Fact]
    public void Solo_cosas_de_ambulatorio_decide_Ambulatorio()
    {
        var r = AnalisisPorTipo.Elegir(new List<AnalisisTipo>(), C, new AnalisisCliente { Valor = 40m },
                                       Resumen(("Amoxicilina 500 mg capsulas", 25m), ("HEMOGRAMA", 15m)));
        Assert.Equal(MotorTipoReembolso.Ambulatorio, r.Tipo);
        Assert.Equal(ReglaFija.AmbFacturas, r.Regla);
        Assert.Contains("medicinas", r.Motivo);
    }

    [Fact]
    public void Con_habitacion_o_honorarios_no_decide()
    {
        Assert.Null(AnalisisPorTipo.Elegir(new List<AnalisisTipo>(), C, new AnalisisCliente { Valor = 400m }, Resumen(("HABITACION", 200m))).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(new List<AnalisisTipo>(), C, new AnalisisCliente { Valor = 400m }, Resumen(("HONORARIOS DR", 200m))).Tipo);
    }

    [Fact]
    public void Si_el_cliente_marco_atencion_hospitalaria_o_cancer_no_decide()
    {
        var f = Resumen(("Amoxicilina 500 mg capsulas", 25m));
        Assert.Null(AnalisisPorTipo.Elegir(new List<AnalisisTipo>(), C, new AnalisisCliente { Valor = 25m, AtencionHospitalaria = true }, f).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(new List<AnalisisTipo>(), C, new AnalisisCliente { Valor = 25m, DxCancer = { "C50" } }, f).Tipo);
    }

    [Fact]
    public void Una_factura_sin_su_electronica_impide_decidir()
    {
        var f = new FacturaElectronica(Clave, null, null, null, new[] { new RenglonFactura("HEMOGRAMA", 1, 15m, CobroRenglon.Laboratorio) });
        var r = ResumenFacturas.Armar(new[] { f }, new[] { ("a.pdf", "clave " + Clave), ("b.pdf", "factura sin clave") },
                                      new[] { new LecturaDocumento { Nombre = "a.pdf", Clases = { ClaseDocumento.Factura } },
                                              new LecturaDocumento { Nombre = "b.pdf", Clases = { ClaseDocumento.Factura } } });
        Assert.Equal(new[] { "b.pdf" }, r.SinElectronica);
        Assert.False(r.SoloAmbulatorio);
    }

    // ---- AMB_XML: el OCR habla de hospital, pero las facturas electrónicas no lo cobran.

    private static List<AnalisisTipo> AmbulatorioEnContra(params string[] enContra) => new()
    {
        new AnalisisTipo { Tipo = MotorTipoReembolso.Ambulatorio, Resultado = ResultadoAnalisis.Descartado,
                           EnContra = enContra.Select(q => new Hallazgo(q, "factura.pdf")).ToList() },
        new AnalisisTipo { Tipo = MotorTipoReembolso.Hospitalario, Resultado = ResultadoAnalisis.Probable },
    };

    /// <summary>Una factura electrónica y otra sin electrónica: AMB_FACTURAS no decide, así se prueba solo AMB_XML.</summary>
    private static ResumenFacturas ConUnaSinXml(params (string Desc, decimal Valor)[] renglones)
    {
        var f = new FacturaElectronica(Clave, "0991475214001", "LABORATORIO", "LabCli",
                                       renglones.Select(r => new RenglonFactura(r.Desc, 1, r.Valor, CobroRenglon.Clase(r.Desc))).ToList());
        return ResumenFacturas.Armar(new[] { f }, new[] { ("a.pdf", "clave " + Clave), ("b.pdf", "factura sin clave") },
                                     new[] { new LecturaDocumento { Nombre = "a.pdf", Clases = { ClaseDocumento.Factura } },
                                             new LecturaDocumento { Nombre = "b.pdf", Clases = { ClaseDocumento.Factura } } });
    }

    [Fact]
    public void Palabras_de_hospital_que_el_xml_no_cobra_deciden_Ambulatorio()
    {
        var r = AnalisisPorTipo.Elegir(AmbulatorioEnContra("La factura cobra internación: hospitalización"), C,
                                       new AnalisisCliente { Valor = 120m }, ConUnaSinXml(("BIOMETRIA HEMATICA", 60m), ("CREATININA", 60m)));
        Assert.Equal(MotorTipoReembolso.Ambulatorio, r.Tipo);
        Assert.Equal(ReglaFija.AmbXml, r.Regla);
        Assert.Contains("hospitalización", r.Motivo);
    }

    [Fact]
    public void Decide_aunque_haya_una_factura_sin_electronica()
    {
        var f = new FacturaElectronica(Clave, null, "AXXISGASTRO", "CentroMéd", new[]
        {
            new RenglonFactura("ENDOSCOPIA DIGESTIVA ALTA", 1, 200m, CobroRenglon.Clase("ENDOSCOPIA DIGESTIVA ALTA")),
            new RenglonFactura("HEMOGRAMA", 1, 15m, CobroRenglon.Laboratorio),
        });
        var res = ResumenFacturas.Armar(new[] { f }, new[] { ("a.pdf", "clave " + Clave), ("b.pdf", "factura sin clave") },
                                        new[] { new LecturaDocumento { Nombre = "a.pdf", Clases = { ClaseDocumento.Factura } },
                                                new LecturaDocumento { Nombre = "b.pdf", Clases = { ClaseDocumento.Factura } } });
        Assert.True(res.SinCobroDeHospital);
        var r = AnalisisPorTipo.Elegir(AmbulatorioEnContra("Parto o cesárea con factura de hospital o clínica"), C, new AnalisisCliente { Valor = 215m }, res);
        Assert.Equal(ReglaFija.AmbXml, r.Regla);
    }

    [Fact]
    public void Si_el_xml_cobra_hospital_no_decide()
    {
        foreach (var renglon in new[] { "HABITACION PRIVADA", "DERECHO DE SALA DE OPERACIONES", "Honorarios cirujano principal", "QUIMIOTERAPIA CICLO 3" })
            Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra("La factura cobra quirófano: quirófano"), C,
                                               new AnalisisCliente { Valor = 300m }, Resumen((renglon, 300m))).Tipo);
    }

    [Fact]
    public void Si_hay_otra_cosa_en_contra_o_el_cliente_puso_algo_no_decide()
    {
        var f = ConUnaSinXml(("HEMOGRAMA", 15m));
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra("La factura cobra internación: hospitalización", "Diagnóstico C50 de la lista de cáncer"),
                                           C, new AnalisisCliente { Valor = 15m }, f).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra("La factura cobra internación: hospitalización"), C,
                                           new AnalisisCliente { Valor = 15m, DeOtroTipo = { "Marcó «Atención hospitalaria»" } }, f).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra("La factura cobra internación: hospitalización"), C,
                                           new AnalisisCliente { Valor = 15m, GastoOncologico = true }, f).Tipo);
    }

    // ---- AMB_CANCER_XML: hay cáncer, pero las facturas electrónicas no cobran tratamiento ni hospital.

    private const string DxC50 = "Diagnóstico C50 de la lista de cáncer";

    private static AnalisisCliente ClienteConCancer(bool? oncoAntes) =>
        new() { Valor = 40m, DxCancer = { "C50" }, DeOtroTipo = { DxC50 }, OncoAntes = oncoAntes };

    [Fact]
    public void Cancer_sin_tratamiento_en_el_xml_y_sin_historia_oncologica_decide_Ambulatorio()
    {
        var r = AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(false), Resumen(("Consulta médica especialidad", 40m)));
        Assert.Equal(MotorTipoReembolso.Ambulatorio, r.Tipo);
        Assert.Equal(ReglaFija.AmbCancerXml, r.Regla);
        Assert.Contains("no tuvo antes un reembolso oncológico", r.Motivo);
    }

    [Fact]
    public void Cancer_con_historia_oncologica_o_sin_saberla_no_decide()
    {
        var f = Resumen(("Consulta médica especialidad", 40m));
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(true), f).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(null), f).Tipo);
    }

    [Fact]
    public void Cancer_con_tratamiento_en_el_xml_o_factura_de_hospital_oncologico_no_decide()
    {
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(false), Resumen(("TAXUS COMP 20MG CAJ*30", 40m))).Tipo);
        var solca = new FacturaElectronica(Clave, "0990000000001", "SOCIEDAD DE LUCHA CONTRA EL CANCER DEL ECUADOR", "Clínica/Hospital",
                                           new[] { new RenglonFactura("Consulta médica especialidad", 1, 40m, CobroRenglon.Consulta) });
        var f = ResumenFacturas.Armar(new[] { solca }, new[] { ("factura.pdf", "FACTURA clave de acceso " + Clave) },
                                      new[] { new LecturaDocumento { Nombre = "factura.pdf", Clases = { ClaseDocumento.Factura } } });
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(false), f).Tipo);
    }

    [Fact]
    public void Cancer_con_otra_cosa_en_contra_o_factura_sin_electronica_no_decide()
    {
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50, "La factura cobra quirófano: quirófano"), C, ClienteConCancer(false),
                                           Resumen(("Consulta médica especialidad", 40m))).Tipo);
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, ClienteConCancer(false), ConUnaSinXml(("HEMOGRAMA", 15m))).Tipo);
        var marco = ClienteConCancer(false); marco.DeOtroTipo.Add("Marcó «Atención hospitalaria»");
        Assert.Null(AnalisisPorTipo.Elegir(AmbulatorioEnContra(DxC50), C, marco, Resumen(("Consulta médica especialidad", 40m))).Tipo);
    }
}
