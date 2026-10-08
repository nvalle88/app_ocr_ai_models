using System.Text.Json.Nodes;
using app_ocr_ai_models.Areas.Studio.Controllers;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Portal;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El paso propio del portal: el modelo interpreta, el código pone las cifras.
//
// La respuesta del modelo se ajusta a lo que el código sabe antes de guardarse:
// las cifras de dinero no las escribe él, el porcentaje del plan sale de
// Pr05Beneficios y, con algo sin comprobar, no se liquida en automático.
// =============================================================================
public class PortalResolucionPropiaTests
{
    private static DatosDelCasoPortal Datos()
    {
        var d = new DatosDelCasoPortal { Huella = "abcdef0123456789" };
        d.Gastos.Add(new GastoDelCaso
        {
            Numero = 1, DocId = 10, Descripcion = "CONSULTA DE MARCHA", Valor = 30m,
            Plan = new GastoEvaluado
            {
                Descripcion = "CONSULTA DE MARCHA", ValorPresentado = 30m,
                PorcentajeDelPlan = 80m, NombreBeneficio = "CONSULTA MEDICA"
            }
        });
        d.Gastos.Add(new GastoDelCaso { Numero = 2, DocId = 10, Descripcion = "PLANTILLAS ORTOPEDICAS", Valor = 80m });
        return d;
    }

    private const string RespuestaDelModelo = """
        {"estadoPropuesto":"LIQUIDA_AUTO","confianza":0.9,
         "items":[
           {"gasto":1,"descripcion":"consulta","cubierto":"TOTAL","valorPresentado":31,"valorCubierto":24,"valorCopago":6},
           {"gasto":2,"descripcion":"plantillas","cubierto":"NO_CUBIERTO","reglaAplicada":"EXCLUSION_CONTRATO","valorPresentado":80}
         ],
         "totales":{"presentado":111,"cubierto":24,"estimadoPagar":24}}
        """;

    [Fact]
    public void Las_cifras_de_dinero_no_las_escribe_el_modelo()
    {
        var r = JsonNode.Parse(ResolucionPortalService.Pulir(RespuestaDelModelo, Datos())!)!;
        var it = r["items"]![0]!;

        Assert.Null(it["valorCubierto"]);
        Assert.Null(it["valorCopago"]);
        Assert.Null(r["totales"]!["cubierto"]);
        Assert.Null(r["totales"]!["estimadoPagar"]);
        // El valor presentado es el de la factura, no el que escribió el modelo.
        Assert.Equal(30m, it["valorPresentado"]!.GetValue<decimal>());
        Assert.Equal(110m, r["totales"]!["presentado"]!.GetValue<decimal>());
    }

    [Fact]
    public void El_porcentaje_y_la_descripcion_salen_del_gasto_no_del_modelo()
    {
        var r = JsonNode.Parse(ResolucionPortalService.Pulir(RespuestaDelModelo, Datos())!)!;
        var it = r["items"]![0]!;

        Assert.Equal("CONSULTA DE MARCHA", it["descripcion"]!.GetValue<string>());
        Assert.Equal(80m, it["porcentajeDelPlan"]!.GetValue<decimal>());
        Assert.Contains("80", it["explicacionDelPlan"]!.GetValue<string>());
    }

    [Fact]
    public void Lo_que_no_entra_por_una_regla_segura_queda_entero_a_su_cargo()
    {
        var r = JsonNode.Parse(ResolucionPortalService.Pulir(RespuestaDelModelo, Datos())!)!;

        Assert.Equal(80m, r["items"]![1]!["valorNoCubierto"]!.GetValue<decimal>());
        Assert.Equal(80m, r["totales"]!["noCubierto"]!.GetValue<decimal>());
        Assert.Equal(30m, r["totales"]!["pendiente"]!.GetValue<decimal>());
    }

    [Fact]
    public void Sin_nada_pendiente_de_comprobar_se_respeta_la_decision()
    {
        var r = JsonNode.Parse(ResolucionPortalService.Pulir(RespuestaDelModelo, Datos())!)!;
        Assert.Equal("LIQUIDA_AUTO", r["estadoPropuesto"]!.GetValue<string>());
    }

    [Fact]
    public void Con_algo_sin_comprobar_no_se_liquida_en_automatico()
    {
        var d = Datos();
        d.NoSePudo.Add("la factura en el SRI");

        var r = JsonNode.Parse(ResolucionPortalService.Pulir(RespuestaDelModelo, d)!)!;

        Assert.Equal("CONTROL_HUMANO", r["estadoPropuesto"]!.GetValue<string>());
        Assert.Contains(r["observaciones"]!.AsArray(), o => o!.GetValue<string>().Contains("SRI"));
    }

    [Fact]
    public void Una_respuesta_que_no_es_json_no_se_guarda()
    {
        Assert.Null(ResolucionPortalService.Pulir(ResolucionPortalService.ExtraerJson("No pude resolver."), Datos()));
        Assert.NotNull(ResolucionPortalService.ExtraerJson("```json\n{\"a\":1}\n```"));
    }

    [Fact]
    public void Sin_cifras_no_se_anuncia_un_cero()
    {
        var r = new ResolucionClienteVm
        {
            EstadoPropuesto  = "LIQUIDA_AUTO",
            TotalPresentado  = 110m,
            TotalesConocidos = false
        };

        Assert.True(r.SinCifraTodavia);
        Assert.Equal("Cumple las condiciones de su plan", r.TitularCifra);
        Assert.DoesNotContain("devolver", r.TitularCifra);
    }

    [Fact]
    public void En_revision_y_sin_pendiente_tampoco_se_anuncia_un_cero()
    {
        // Medido: 4 de las 8 resoluciones en revisión traían «pendiente» vacío.
        var r = new ResolucionClienteVm
        {
            EstadoPropuesto  = "CONTROL_HUMANO",
            TotalPresentado  = 110m,
            TotalPendiente   = 0m,
            TotalesConocidos = false
        };

        Assert.True(r.SinCifraTodavia);
        Assert.Equal("Su caso está en revisión", r.TitularCifra);
    }

    [Theory]
    [InlineData("Factura electrónica válida (SRI)", "Elegibilidad")]
    [InlineData("Vigencia del contrato y del beneficiario", "Elegibilidad")]
    [InlineData("Extemporaneidad (plazo de presentación)", "Elegibilidad")]
    [InlineData("Factura a nombre del afiliado (no consumidor final)", "Elegibilidad")]
    [InlineData("Deducible del año", "Deducibles")]
    public void Lo_que_falta_comprobar_no_se_dice_como_comprobado(string regla, string familia)
    {
        // Prueba E2E del 2-oct-2026: con el SRI sin confirmar, bajo «Lo que estamos
        // terminando de comprobar» salía «Su factura es válida y está autorizada».
        var ok = new ReglaClienteVm { Familia = familia, Regla = regla, Resultado = "CUMPLE" };
        var ch = new ReglaClienteVm { Familia = familia, Regla = regla, Resultado = "REQUIERE_CH" };

        Assert.NotEqual(ok.ParaElCliente, ch.ParaElCliente);
        Assert.StartsWith("Que ", ch.ParaElCliente!.Replace("Cuánto", "Que"));
    }

    [Theory]
    [InlineData("La orden de la pediatra docId 380 respalda el estudio.", "La orden de la pediatra respalda el estudio.")]
    [InlineData("Revise el reporte (docId 381).", "Revise el reporte.")]
    [InlineData("Sin ids aquí.", "Sin ids aquí.")]
    public void Lo_que_lee_el_afiliado_no_lleva_ids_internos(string entra, string sale)
    {
        Assert.Equal(sale, ResolucionPortalService.SinIds(entra));
    }

    [Theory]
    [InlineData("0102030400", true)]
    [InlineData("0102030405", false)]   // dígito verificador
    [InlineData("2602030400", false)]   // provincia que no existe
    [InlineData("010203040", false)]    // nueve dígitos
    public void La_cedula_se_valida_antes_de_consultar(string cedula, bool valida)
    {
        Assert.Equal(valida, ClienteController.CedulaValida(cedula));
    }
}
