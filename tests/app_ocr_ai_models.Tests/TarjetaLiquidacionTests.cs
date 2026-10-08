using System.Collections.Generic;
using System.Linq;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services.Portal;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// La liquidación contada como la cuenta el chat: la resta tiene que cuadrar, la
// barra repartir lo presentado y la estimación no inventar lo que no sabe.
// =============================================================================
public class TarjetaLiquidacionTests
{
    // El ejemplo de la carta que usa el chat: 468,22 presentado → 294,05 recibe.
    private static ConsultasDirectasPortal.LineaLiquidada Linea(string concepto, decimal pres, decimal cub, decimal nc,
        decimal cop, decimal pag, string? motivo = null) =>
        new("NA-100", 900, "001-001-000000123", "CLINICA", concepto, pres, cub, nc, 0m, cop, pag, motivo,
            468.22m, 424.11m, 44.11m, 0m, 127.18m, 30.0m, 296.93m, 2.88m, 294.05m, "2026-07-01", "2026-07-04", "liquidado y pagado");

    private static List<ConsultasDirectasPortal.LineaLiquidada> Filas() => new()
    {
        Linea("CONSULTA", 100m, 100m, 0m, 30m, 70m),
        Linea("SUMINISTROS", 368.22m, 324.11m, 44.11m, 97.18m, 226.93m, "Suministros no cubiertos por condiciones del plan"),
    };

    [Fact]
    public void La_liquidacion_real_cuadra_y_dice_lo_que_recibe()
    {
        var l = LiquidacionClienteVm.DesdeLiquidacion(Filas())!;

        Assert.False(l.EsEstimacion);
        Assert.Equal(294.05m, l.Recibe);
        Assert.True(l.Cuadra);
        Assert.Equal(174.17m, l.SujetoDeduccionSri);
        Assert.Equal(30.0m, l.PorcentajeCopago);
        Assert.Single(l.Motivos);
        Assert.Contains("Suministros no cubiertos", l.Motivos[0]);
        Assert.Equal(2, l.Lineas.Count);
    }

    [Fact]
    public void La_barra_reparte_todo_lo_presentado()
    {
        var l = LiquidacionClienteVm.DesdeLiquidacion(Filas())!;
        Assert.Equal(468.22m, l.Tramos.Sum(t => t.Monto));
        Assert.Equal(new[] { "is-recibe", "is-copago", "is-nocubierto", "is-servicio" }, l.Tramos.Select(t => t.Clase).ToArray());
    }

    [Fact]
    public void Sin_liquidacion_no_hay_tarjeta()
    {
        Assert.Null(LiquidacionClienteVm.DesdeLiquidacion(new List<ConsultasDirectasPortal.LineaLiquidada>()));
    }

    [Fact]
    public void La_estimacion_con_todo_al_deducible_cuadra_en_cero()
    {
        var r = new ResolucionClienteVm
        {
            EstadoPropuesto = "CONTROL_HUMANO", TotalPresentado = 110m, TotalesConocidos = false,
            Items =
            {
                new ItemResolucionVm { Descripcion = "CONSULTA", ValorPresentado = 30m, Estado = "TOTAL", AplicaDeducible = true },
                new ItemResolucionVm { Descripcion = "PLANTILLAS", ValorPresentado = 80m, Estado = "PARCIAL", AplicaDeducible = true },
            }
        };
        r.AplicarDeducible(300m, 0m, "Erik");
        var e = LiquidacionClienteVm.DesdeResolucion(r)!;

        Assert.True(e.EsEstimacion);
        Assert.Equal(0m, e.Recibe);
        Assert.Equal(110m, e.Deducible);
        Assert.True(e.Cuadra);
        Assert.Equal("is-deducible", Assert.Single(e.Tramos).Clase);
    }

    [Fact]
    public void La_estimacion_no_inventa_lo_que_no_sabe()
    {
        var r = new ResolucionClienteVm
        {
            EstadoPropuesto = "LIQUIDA_AUTO", TotalPresentado = 500m, TotalesConocidos = false,
            Items = { new ItemResolucionVm { Descripcion = "CIRUGIA", ValorPresentado = 500m, Estado = "TOTAL", AplicaDeducible = true } }
        };
        r.AplicarDeducible(300m, 250m, "Ana");      // completa el deducible con 50
        var e = LiquidacionClienteVm.DesdeResolucion(r)!;

        Assert.Null(e.Recibe);
        Assert.Null(e.Copago);
        Assert.Equal(50m, e.Deducible);
        Assert.Contains(e.Tramos, t => t.Clase == "is-porcalcular" && t.Monto == 450m);
    }
}

public class TarjetaLiquidacionSinDatoTests
{
    [Fact]
    public void Si_de_una_linea_no_se_sabe_si_va_al_deducible_no_se_afirma_cero()
    {
        var r = new ResolucionClienteVm
        {
            EstadoPropuesto = "CONTROL_HUMANO", TotalPresentado = 110m, TotalesConocidos = false,
            Items = { new ItemResolucionVm { Descripcion = "CONSULTA", ValorPresentado = 110m, Estado = "TOTAL", AplicaDeducible = null } }
        };
        r.AplicarDeducible(300m, 0m, "Erik");
        var e = LiquidacionClienteVm.DesdeResolucion(r)!;
        Assert.Null(e.Deducible);
        Assert.Null(e.Recibe);
    }
}
