using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// El modelo que decide lo que el motor deja en revisión (paso «3 modelo»). La paridad completa con Python se mide con
// TipoReembolsoBancoMedidor sobre el banco; aquí, lo que no depende del banco.
public class TipoReembolsoModeloTests
{
    private static ResultadoTipo Revision(params string[] cancer)
    {
        var r = new ResultadoTipo { Paso = "5 revisión" };
        r.Evidencia.Documentos.Add(new LecturaDocumento { Cancer = cancer.ToList() });
        return r;
    }

    [Fact]
    public void Los_pesos_vienen_dentro_de_la_aplicacion()
    {
        Assert.Equal("2026.12.15", ModeloTipoReembolso.Version);
        var p = ModeloTipoReembolso.Probabilidades(new DatosSobreTipo { Valor = 40m }, Revision());
        Assert.Equal(6, p.Count);
        Assert.Equal(1d, p.Values.Sum(), 6);
    }

    [Theory]
    [InlineData("Diagnóstico C50 de la lista de ONCO", "Dx lista ONCO")]
    [InlineData("Ingreso el 03/05/2026 y alta el 05/05/2026: 2 noches", "Ingreso el // y alta el //")]
    [InlineData("La factura cobra internación: habitación", "La factura cobra internación")]
    public void La_frase_se_normaliza_como_en_python(string frase, string esperado) =>
        Assert.Equal(esperado, ModeloTipoReembolso.Norm(frase));

    [Fact]
    public void Oncologico_solo_con_tratamiento()
    {
        var s = new DatosSobreTipo { Valor = 300m };
        Assert.False(ModeloTipoReembolso.ConTratamiento(s, Revision("cancer")));
        s.Facturas.Add(new FacturaElectronica("1", null, null, null, new[] { new RenglonFactura("LETROZOL 2.5 MG", 30, 45m, "FARMACIA") }));
        Assert.True(ModeloTipoReembolso.ConTratamiento(s, Revision("cancer")));
    }

    [Fact]
    public void Apagado_el_sobre_sigue_a_revision()
    {
        var c = new ConfiguracionTipoReembolso { ModeloDecide = false };
        var r = MotorTipoReembolso.Evaluar(new DatosSobreTipo { NumeroSobre = "NA-1", Valor = 50m }, c);
        Assert.Null(r.Categoria);
        Assert.Equal("5 revisión", r.Paso);
    }

    [Fact]
    public void Encendido_decide_sin_ia_y_sin_oncologico_sin_tratamiento()
    {
        var c = new ConfiguracionTipoReembolso { ModeloDecide = true };
        var s = new DatosSobreTipo { NumeroSobre = "NA-2", Valor = 80m, Producto = "ONC" };
        s.Diagnosticos.Add("C50");
        var r = MotorTipoReembolso.Evaluar(s, c);
        Assert.NotNull(r.Categoria);
        Assert.NotEqual(MotorTipoReembolso.Onco, r.Categoria);
        Assert.Equal("3 modelo", r.Paso);
        Assert.Equal(ModeloTipoReembolso.Regla, r.Regla);
        Assert.Null(r.Sugerencia);
    }
}
