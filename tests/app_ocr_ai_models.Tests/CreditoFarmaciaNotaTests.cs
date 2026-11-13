using app_ocr_ai_models.Services.Afiliado;
using Xunit;

namespace app_ocr_ai_models.Tests;

// «Verificando si las medicinas entraron por Milena (crédito de farmacia)»: lo que se lee en la pantalla de avance del dictamen.
public class CreditoFarmaciaNotaTests
{
    private static CompraCredito Venta() => new() { Clave = "s1", Fecha = new DateTime(2026, 10, 1), Farmacia = "X", Estado = CompraCredito.EstadoDespachada };

    [Fact]
    public void Dice_primero_lo_mas_grave_y_si_nada_coincide_cuantas_ventas_hubo()
    {
        Assert.Equal("no usó el crédito en 12 meses", CreditoFarmaciaService.Nota(new CreditoFarmaciaCaso { Buscado = true, Meses = 12 }));
        Assert.Equal("nada coincide · 2 ventas en 12 meses",
            CreditoFarmaciaService.Nota(new CreditoFarmaciaCaso { Buscado = true, Meses = 12, Compras = new() { Venta(), Venta() } }));
        var m = new CreditoFarmaciaCaso
        {
            Buscado = true, Meses = 12, Compras = new() { Venta() },
            Alertas = new() { new("Mismo medicamento despachado", "warn", "", "s1"), new("Misma factura", "bad", "", "s1"), new("Mismo medicamento despachado", "warn", "", "s1") }
        };
        Assert.Equal("1 misma factura ya pagada por crédito · 2 mismo medicamento despachado", CreditoFarmaciaService.Nota(m));
    }
}
