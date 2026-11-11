using app_ocr_ai_models.Services.Afiliado;
using Xunit;
using static app_ocr_ai_models.Services.Afiliado.ReglasPreexistencias;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Las preexistencias del paciente con su TIPO y su carencia, como las visa Armonix
// (ExclusionService): el chip decía «Preexistencias: E282, J304, L21, L70» y las cuatro
// eran HALLAZGOS, que Armonix no liquida (caso real del 6-oct-2026). Plan real:
// ESEN-S v32 — PRX01 365/365 d tope 600, PRX02 730 d tope 9.400, DIS01 90 d tope 9.400.
// =============================================================================
public class PreexistenciasFichaTests
{
    private static readonly DateTime Inclusion = new(2026, 1, 29);
    private static readonly Dictionary<string, CoberturaPlan> PlanEsenS = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PRX01"] = new("PRX01", 365, 365, 600m),
        ["PRX02"] = new("PRX02", 730, 730, 9400m),
        ["DIS01"] = new("DIS01", 90, 90, 9400m),
    };
    private static readonly List<CarenciaContrato> SinCl23 = new();

    private static FilaCl07 Fila(string codigo, int tipo, int? dias = 0, string? nombre = null) =>
        new(codigo, nombre ?? codigo, tipo, Inclusion, dias, false);

    [Fact]
    public void Los_hallazgos_del_caso_real_no_se_cubren_y_el_chip_lo_dice()
    {
        var lista = new[] { Fila("E282", 3, nombre: "SINDROME DE OVARIO POLIQUISTICO"), Fila("J304", 3), Fila("L21", 3), Fila("L70", 3) }
            .Select(f => Armar(f, PlanEsenS, SinCl23, Inclusion)).ToList();

        Assert.All(lista, p => Assert.True(p.NoSeCubre));
        Assert.Equal("Sindrome de ovario poliquistico", lista[0].Nombre);   // Lr13 lo guarda en mayúsculas y sin tildes
        Assert.Equal("4 hallazgos", Resumen(lista));
        Assert.Equal("bad", Tono(lista, new DateTime(2026, 10, 6)));
        Assert.StartsWith("No se cubre: es un hallazgo", Detalle(lista[0]));
    }

    [Fact]
    public void Una_declarada_toma_la_carencia_y_el_tope_de_la_cobertura_del_plan()
    {
        var p = Armar(Fila("E039", 1, dias: 365), PlanEsenS, SinCl23, Inclusion);

        Assert.False(p.NoSeCubre);
        Assert.Equal(365, p.DiasAmb);
        Assert.Equal("2027-01-29", p.CubreAmbDesde);
        Assert.Equal(600m, p.Tope);
        Assert.Equal("2028-01-29", p.Tope2Desde);
        Assert.Equal(9400m, p.Tope2);
        Assert.Equal("Carencia 365 d · se cubre desde 29/01/2027 · desde entonces, hasta USD 600,00 · desde 29/01/2028 hasta USD 9.400,00", Detalle(p));
        Assert.Equal("warn", Tono(new[] { p }, new DateTime(2026, 10, 6)));   // aún en carencia
        Assert.Equal("ok", Tono(new[] { p }, new DateTime(2027, 2, 1)));
    }

    [Fact]
    public void La_carencia_levantada_del_contrato_manda_sobre_la_del_plan()
    {
        var cl23 = new List<CarenciaContrato> { new() { Cobertura = "PRX01", DiasAmb = 1, DiasHos = 1 } };
        var p = Armar(Fila("E039", 1, dias: 365), PlanEsenS, cl23, Inclusion);

        Assert.Equal(1, p.DiasAmb);
        Assert.Equal("2026-01-30", p.CubreAmbDesde);
    }

    [Fact]
    public void Una_discapacidad_usa_su_propia_cobertura_y_no_el_escalon_de_preexistencias()
    {
        var p = Armar(Fila("G800", 4, dias: 365), PlanEsenS, SinCl23, Inclusion);

        Assert.Equal("DIS01", p.Cobertura);
        Assert.Equal(90, p.DiasAmb);
        Assert.Null(p.Tope2);
    }

    [Fact]
    public void Sin_la_cobertura_en_el_plan_quedan_los_dias_del_registro_y_el_999_se_avisa()
    {
        var sinPrx = new Dictionary<string, CoberturaPlan>(StringComparer.OrdinalIgnoreCase);
        var p = Armar(Fila("I10", 1, dias: 999), sinPrx, SinCl23, Inclusion);

        Assert.False(p.NoSeCubre);              // la visación de Armonix no la marca como no cubierta…
        Assert.True(p.ExcluidaEnRegistro);      // …pero su registro dice 999 días: se avisa, no se decide
        Assert.Contains("999 días (exclusión)", Detalle(p));
    }

    [Fact]
    public void Cada_codigo_lleva_el_color_de_lo_que_es()
    {
        var hoy = new DateTime(2026, 10, 6);
        Assert.Equal("bad", TonoDe(Armar(Fila("L70", 3), PlanEsenS, SinCl23, Inclusion), hoy));                    // hallazgo
        Assert.Equal("bad", TonoDe(Armar(Fila("K21", 2), PlanEsenS, SinCl23, Inclusion), hoy));                    // no declarada
        Assert.Equal("warn", TonoDe(Armar(Fila("E039", 1, 365), PlanEsenS, SinCl23, Inclusion), hoy));             // declarada en carencia
        Assert.Equal("ok", TonoDe(Armar(Fila("E039", 1, 365), PlanEsenS, SinCl23, new DateTime(2017, 1, 23)), hoy)); // declarada que ya se cubre
        var sinPrx = new Dictionary<string, CoberturaPlan>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("warn", TonoDe(Armar(Fila("I10", 1, 999), sinPrx, SinCl23, new DateTime(2017, 1, 23)), hoy));    // aviso de 999 días
    }

    [Fact]
    public void El_resumen_pone_primero_lo_que_no_se_cubre()
    {
        var lista = new[] { Fila("E039", 1, 365), Fila("I10", 1, 365), Fila("L70", 3) }
            .Select(f => Armar(f, PlanEsenS, SinCl23, Inclusion)).ToList();
        Assert.Equal("1 hallazgo · 2 declaradas", Resumen(lista));
    }

    [Fact]
    public void El_texto_para_el_modelo_dice_el_tipo_y_si_se_cubre()
    {
        Assert.Null(TextoParaModelo(null));   // ficha de antes de la v4: el llamador usa los códigos
        Assert.Contains("no tiene preexistencias", TextoParaModelo(new List<PreexistenciaFicha>()));
        var t = TextoParaModelo(new[] { Armar(Fila("L70", 3, nombre: "ACNE"), PlanEsenS, SinCl23, Inclusion) })!;
        Assert.Contains("L70 Acne — HALLAZGO: No se cubre", t);
        Assert.Contains("3 primeros caracteres", t);
        Assert.DoesNotContain("CARENCIA DE UNA DECLARADA", t);   // un hallazgo no tiene carencia que explicar
    }

    // NA-3025744 (11-nov-2026, Freda): «carencia 365 d · se cubre desde 26/05/2027 · tope USD 700» y atención al día 92; el
    // dictamen propuso pagar hasta los USD 700. El monto máximo rige DESPUÉS de la carencia, y el texto ya no lo deja en duda.
    [Fact]
    public void Una_declarada_en_carencia_no_se_paga_ni_siquiera_hasta_el_tope()
    {
        var p = Armar(Fila("C859", 1, 365, nombre: "LINFOMA NO HODGKIN"), PlanEsenS, SinCl23, Inclusion);
        Assert.Contains("se cubre desde 29/01/2027 · desde entonces, hasta USD 600,00", Detalle(p));
        Assert.DoesNotContain("tope USD", Detalle(p));
        var t = TextoParaModelo(new[] { p })!;
        Assert.Contains("CARENCIA DE UNA DECLARADA", t);
        Assert.Contains("la resolución es «Negado» (preexistencia declarada en carencia), no un pago parcial", t);
        Assert.Contains("durante la carencia no se paga nada", t);
    }

    // ── Lateralidad: salud.dbo.Cl07DiagnosticosNoCubiertosAdicional guarda DER, IZQ, BIL (y unas pocas con la palabra entera).

    [Theory]
    [InlineData("DER", "DER")]
    [InlineData("Derecha", "DER")]
    [InlineData(" izq ", "IZQ")]
    [InlineData("IZQUIERDA", "IZQ")]
    [InlineData("BIL", "BIL")]
    [InlineData("BILATERAL", "BIL")]
    [InlineData("-", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void El_lado_se_lee_como_lo_guarda_Armonix(string? valor, string? lado) => Assert.Equal(lado, NormalizarLado(valor));

    // La regla de Armonix al liquidar (LiquidacionUtils.ControlLateralidad).
    [Theory]
    [InlineData("DER", "IZQ", false)]   // rodilla derecha declarada, atención de la izquierda: no aplica
    [InlineData("IZQ", "DER", false)]
    [InlineData("DER", "DER", true)]
    [InlineData("DER", "BIL", true)]
    [InlineData("BIL", "IZQ", true)]
    [InlineData("DER", null, true)]     // la atención no dice el lado: aplica
    [InlineData(null, "IZQ", true)]     // la preexistencia no tiene lado: aplica
    [InlineData("DERECHA", "izq", false)]
    public void Una_preexistencia_con_lado_no_aplica_al_lado_contrario(string? preexistencia, string? atencion, bool aplica) =>
        Assert.Equal(aplica, AplicaPorLado(preexistencia, atencion));

    [Fact]
    public void El_modelo_recibe_el_lado_y_la_regla_solo_si_alguna_preexistencia_lo_tiene()
    {
        var rodilla = Armar(Fila("M232", 1, nombre: "TRASTORNO DE MENISCO"), PlanEsenS, SinCl23, Inclusion);
        rodilla.Lado = "DER";
        var t = TextoParaModelo(new[] { rodilla })!;
        Assert.Contains("M232 Trastorno de menisco (LADO DERECHO) — DECLARADA", t);
        Assert.Contains("LATERALIDAD (regla de Armonix al liquidar)", t);

        var sinLado = TextoParaModelo(new[] { Armar(Fila("E11", 1), PlanEsenS, SinCl23, Inclusion) })!;
        Assert.DoesNotContain("LATERALIDAD", sinLado);
        Assert.Equal("bilateral", NombreLado("BIL"));
        Assert.Null(NombreLado("-"));
    }

    [Fact]
    public void Sin_registros_en_Armonix_el_dictamen_puede_senalar_un_hallazgo_nuevo()
    {
        // Antes se le pedía «NO reportes preexistencia como faltante ni como hallazgo» y pagaba condiciones anteriores al contrato.
        Assert.DoesNotContain("ni como hallazgo", SinRegistrosParaDictamen);
        Assert.Contains("POSIBLE HALLAZGO", SinRegistrosParaDictamen);
        Assert.Contains("formulario de visaciones", SinRegistrosParaDictamen);
        Assert.Contains("No las pidas como dato faltante", SinRegistrosParaDictamen);
    }
}
