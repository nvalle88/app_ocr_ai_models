using app_ocr_ai_models.Services.Sobres;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Liquidaciones del reclamo en Armonix con la factura de cada alcance. El 12-oct-2026 el dictamen de NA-2268147 marcó
// «doble cobro» tres veces por «mismo reclamo y mismo valor»: eran los alcances 0 y 1 del reclamo 2131502472, con facturas
// distintas (compra mensual del mismo tratamiento). Datos reales de Lr02 / Lr22.
// =============================================================================
public class LiquidacionesReclamoTests
{
    private static FilaLiquidacion Fila(int alcance, string sobre, string c1, string c2, string c3, string emitida, string? clave,
                                       DateTime? pago = null) =>
        new(2131502472, alcance, sobre, pago ?? new DateTime(2025, 3, 24), 4067.05m, c1, c2, c3, DateTime.Parse(emitida), 6893.30m,
            "5088076", "Welkom", clave);

    [Fact]
    public void Mismo_reclamo_con_otro_alcance_y_otra_factura_no_es_doble_pago()
    {
        var filas = new[]
        {
            Fila(0, "NA-2248619", "1", "3", "2661", "2025-03-07", "0703202501179299791700120010030000026610000266115"),
            Fila(1, "NA-2268147", "1", "6", "10001130", "2025-04-03", "0304202501179299791700120010060100011301000113015", new DateTime(2025, 4, 8)),
        };
        var r = Assert.Single(LiquidacionesReclamoService.Armar(filas, "NA-2268147"));
        Assert.Equal(2, r.Alcances.Count);
        Assert.Empty(r.Repetidas);
        Assert.True(r.TieneOtrosAlcances);
        Assert.True(r.Alcances[1].EsEste);
        Assert.Equal("001-003-000002661", r.Alcances[0].Facturas[0].Numero);
        Assert.Equal("001-006-010001130", r.Alcances[1].Facturas[0].Numero);
        Assert.Equal("1792997917001", r.Alcances[1].Facturas[0].Ruc);   // de la clave de acceso, posiciones 11 a 23

        var texto = LiquidacionesReclamoService.TextoParaModelo(new[] { r })!;
        Assert.Contains("alcance 1 · sobre NA-2268147 (ESTE sobre)", texto);
        Assert.Contains("factura 001-003-000002661 emitida 07/03/2025", texto);
        Assert.Contains("Las facturas de los alcances son distintas: no es un doble pago.", texto);
        Assert.DoesNotContain("ATENCIÓN", texto);
    }

    [Fact]
    public void La_misma_factura_en_dos_alcances_se_marca_para_revisar_reconsideracion_o_doble_pago()
    {
        const string clave = "0703202501179299791700120010030000026610000266115";
        var filas = new[]
        {
            Fila(0, "NA-2248619", "1", "3", "2661", "2025-03-07", clave),
            Fila(1, "NA-2268147", "1", "3", "2661", "2025-03-07", clave),
        };
        var r = Assert.Single(LiquidacionesReclamoService.Armar(filas, "NA-2268147"));
        var rep = Assert.Single(r.Repetidas);
        Assert.Equal("001-003-000002661", rep.Factura.Numero);
        Assert.Equal(new[] { 0, 1 }, rep.Alcances.Select(a => a.Alcance));
        var texto = LiquidacionesReclamoService.TextoParaModelo(new[] { r })!;
        Assert.Contains("ATENCIÓN: la factura 001-003-000002661 (USD 6,893.30) está liquidada en los alcances 0 (sobre NA-2248619) y 1 (sobre NA-2268147)", texto);
        Assert.Contains("completa lo no cubierto del anterior (reconsideración) o la vuelve a pagar", texto);
        Assert.Contains("pagado 24/03/2025 por USD 4,067.05", texto);
    }

    [Fact]
    public void Sin_clave_de_acceso_la_factura_se_reconoce_por_prestador_y_numero_y_un_alcance_sin_factura_no_rompe()
    {
        var filas = new[]
        {
            Fila(0, "NA-1", "1", "2", "35034", "2026-06-13", null),
            Fila(1, "NA-2", "001", "002", "000035034", "2026-06-13", null),     // el mismo número escrito con ceros
            new FilaLiquidacion(2131502472, 2, "NA-3", null, null, null, null, null, null, null, null, null, null),
        };
        var r = Assert.Single(LiquidacionesReclamoService.Armar(filas, "NA-3"));
        Assert.Single(r.Repetidas);                       // misma factura del mismo convenio en los alcances 0 y 1
        Assert.Empty(r.Alcances[2].Facturas);
        Assert.Contains("sin factura registrada", LiquidacionesReclamoService.TextoParaModelo(new[] { r }));
    }

    [Fact]
    public void Sobre_sin_liquidar_no_dice_nada()
    {
        Assert.Empty(LiquidacionesReclamoService.Armar(Array.Empty<FilaLiquidacion>(), "NA-2939942"));
        Assert.Null(LiquidacionesReclamoService.TextoParaModelo(new List<ReclamoLiquidado>()));
    }
}
