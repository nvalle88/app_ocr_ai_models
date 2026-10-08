using System.Linq;
using app_ocr_ai_models.Areas.Studio.Models;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Lo que pasa con el deducible, dicho con cifras.
//
// Caso real (producción, 2-oct-2026, contrato 4522840): factura de $110 para el
// hijo, consulta $30 + plantillas $80, las dos contra el deducible; deducible de
// $300 y $0 cubierto. La pantalla decía «Su caso está en revisión» y «por
// calcular» en cada línea. Lo que pasaba: los $110 se iban enteros al deducible.
// =============================================================================
public class DeducibleQueVeElClienteTests
{
    private static ResolucionClienteVm Caso(string estado = "CONTROL_HUMANO", bool? dedConsulta = true) => new()
    {
        EstadoPropuesto = estado,
        TotalPresentado = 110m,
        TotalPendiente  = 110m,
        TotalesConocidos = false,
        Items =
        {
            new ItemResolucionVm { Descripcion = "CONSULTA DE MARCHA", ValorPresentado = 30m, Estado = "TOTAL",
                                   AplicaDeducible = dedConsulta, PorcentajeDesde = 80m, PorcentajeHasta = 100m, ConCifra = false },
            new ItemResolucionVm { Descripcion = "ELABORACION DE PLANTILLAS ORTOPEDICAS", ValorPresentado = 80m, Estado = "PARCIAL",
                                   AplicaDeducible = true, PorcentajeDelPlan = 100m, ConCifra = false },
        }
    };

    [Fact]
    public void Si_todo_cabe_en_el_deducible_se_dice_que_se_abona_y_que_hoy_no_se_devuelve_nada()
    {
        var r = Caso();
        r.AplicarDeducible(300m, 0m, "Erik");

        Assert.True(r.TodoAlDeducible);
        Assert.Equal(110m, r.Deducible!.VaAlDeducible);
        Assert.Equal(190m, r.Deducible.PendienteDespues);
        Assert.Equal("Se abona a su deducible", r.TitularCifra);
        Assert.False(r.SinCifraTodavia);
        Assert.All(r.Items, i => Assert.True(i.DevolucionEnCero));
        Assert.Equal(new decimal?[] { 30m, 80m }, r.Items.Select(i => i.AlDeducible).ToArray());
        Assert.Contains("deducible", r.SiguientePaso);
    }

    [Fact]
    public void Si_la_factura_completa_el_deducible_no_se_afirma_que_no_se_devuelve_nada()
    {
        var r = Caso();
        r.AplicarDeducible(300m, 250m, "Erik");

        Assert.False(r.TodoAlDeducible);
        Assert.True(r.Deducible!.LoCompleta);
        Assert.Equal(50m, r.Deducible.VaAlDeducible);
        Assert.Equal(new decimal?[] { 30m, 20m }, r.Items.Select(i => i.AlDeducible).ToArray());
        Assert.DoesNotContain(r.Items, i => i.DevolucionEnCero);
    }

    [Fact]
    public void Si_de_un_gasto_no_se_sabe_si_va_al_deducible_no_se_afirma_nada()
    {
        var r = Caso(dedConsulta: null);
        r.AplicarDeducible(300m, 0m, "Erik");

        Assert.False(r.TodoAlDeducible);
        Assert.Equal(1, r.Deducible!.LineasSinDato);
        Assert.Equal(80m, r.Deducible.VaAlDeducible);
    }

    [Fact]
    public void Sin_saber_lo_ya_cubierto_se_explica_pero_no_se_reparte()
    {
        var r = Caso();
        r.AplicarDeducible(300m, null, "Carmen");

        Assert.NotNull(r.Deducible);
        Assert.False(r.TodoAlDeducible);
        Assert.Equal(0m, r.Deducible!.VaAlDeducible);
        Assert.All(r.Items, i => Assert.Null(i.AlDeducible));
    }

    [Fact]
    public void Una_negativa_no_habla_de_deducible()
    {
        var r = Caso("NEGATIVA");
        r.AplicarDeducible(300m, 0m, "Erik");
        Assert.Null(r.Deducible);
    }

    [Fact]
    public void El_rango_del_plan_se_ensena_cuando_no_es_un_solo_valor()
    {
        var r = Caso();
        Assert.Equal("80–100%", r.Items[0].PorcentajeTexto);
        Assert.Equal("100%", r.Items[1].PorcentajeTexto);
    }
}

public class RangoDelPlanTests
{
    [Fact]
    public void Con_rango_y_sin_porcentaje_unico_se_dice_el_rango_y_el_deducible()
    {
        var g = new app_ocr_ai_models.Services.GastoEvaluado
        {
            Descripcion = "CONSULTA DE MARCHA", ValorPresentado = 30m, NombreBeneficio = "CONSULTA MEDICA",
            PorcentajeDesde = 80m, PorcentajeHasta = 100m, AplicaDeducible = true, BeneficioEnElPlan = true,
            PorQueNoSeSabe = "Estamos confirmando el porcentaje exacto que le corresponde."
        };
        Assert.Equal("Su plan cubre entre el 80% y el 100% de consulta médica; el porcentaje exacto lo confirma "
                   + "la liquidación. Este gasto va contra su deducible.", g.ParaElCliente);
    }
}

public class ClaveDeAnexoImportadoTests
{
    [Theory]
    [InlineData("STAR15-70", 32, "STAR15-70 v32")]
    [InlineData("  N5-D-C ", 33, "N5-D-C v33")]
    public void La_clave_es_codigo_interno_mas_version(string plan, int version, string clave)
    {
        Assert.Equal(clave, app_ocr_ai_models.Services.Anexos.ImportadorAnexosArmonix.ClaveDe(plan, version));
    }
}
