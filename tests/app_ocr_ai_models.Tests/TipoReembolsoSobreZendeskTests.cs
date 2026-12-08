using System.Text.Json;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>
/// Los datos del sobre salen de su ticket de Zendesk (antes, del Message Broker): qué campos se leen, cómo quedan en código
/// y la foto que queda en la bitácora. Los valores son de prueba.
/// </summary>
public class TipoReembolsoSobreZendeskTests
{
    private const long CampoSobre = 360029154411, CampoTipo = 360029618432;

    // Un ticket como lo devuelve la API: los campos del sobre y, además, datos personales que Nexus no debe leer.
    private static JsonElement Ticket(string categorias = "Consulta Médica, Medicinas", string dx = "J029 FARINGITIS AGUDA, R509",
                                      string onco = "NO", string continua = "SI", string tipo = "") => JsonDocument.Parse($$"""
        {
          "id": 10231095, "status": "open", "created_at": "2026-12-07T15:04:26Z", "updated_at": "2026-12-07T16:10:00Z",
          "custom_fields": [
            { "id": {{CampoSobre}}, "value": "na-3082590" },
            { "id": {{CampoTipo}}, "value": "{{tipo}}" },
            { "id": 360029155291, "value": "99.0" },
            { "id": 360041345911, "value": "{{categorias}}" },
            { "id": 360041389492, "value": "{{dx}}" },
            { "id": 360021839331, "value": "IND" },
            { "id": 360043714032, "value": "{{onco}}" },
            { "id": 360043714012, "value": "{{continua}}" },
            { "id": 5355266566029, "value": "NO" },
            { "id": 19113509446925, "value": null },
            { "id": 360022133372, "value": "1712345678" },
            { "id": 360029209711, "value": "2200112233" },
            { "id": 360025060152, "value": "0999999999" },
            { "id": 360021773692, "value": "PERSONA DE PRUEBA" }
          ]
        }
        """).RootElement;

    private static TicketSobre Leer(JsonElement t) =>
        SobreZendesk.Leer(t, CampoSobre, CampoTipo, new Dictionary<string, string> { ["open"] = "Abierto" });

    [Fact]
    public void Lee_solo_los_campos_que_usa_Nexus_sin_datos_personales()
    {
        var t = Leer(Ticket());
        Assert.Equal(10231095, t.Ticket);
        Assert.Equal("NA-3082590", t.NumeroSobre);
        Assert.Equal("Abierto", t.Estado);
        Assert.Equal(new DateTime(2026, 12, 7, 15, 4, 26, DateTimeKind.Utc), t.CreadoUtc);
        Assert.Null(t.TipoZendesk);   // vacío en el ticket
        Assert.Equal(8, t.Campos.Count);   // sobre, valor, categorías, dx, producto y las tres marcas con valor
        Assert.DoesNotContain(t.Campos.Values, v => v.Contains("1712345678") || v.Contains("2200112233") || v.Contains("0999999999") || v.Contains("PRUEBA"));
    }

    [Fact]
    public void Arma_los_datos_del_sobre_como_los_daba_el_broker()
    {
        var d = SobreZendesk.Datos(Leer(Ticket()), "NA-3082590", out var sinCodigo);
        Assert.Equal("99.00", d.Valor.ToString(System.Globalization.CultureInfo.InvariantCulture));   // como el broker: misma huella
        Assert.Equal(new[] { "CON_MED", "MED" }, d.Categorias.OrderBy(x => x));
        Assert.Equal(new[] { "J02", "R50" }, d.Diagnosticos.OrderBy(x => x));
        Assert.Equal("IND", d.Producto);
        Assert.Equal(new[] { "med_continua" }, d.Marcas);
        Assert.Equal(new DateTime(2026, 12, 7, 10, 4, 26), d.FechaSobre);   // hora de Ecuador
        Assert.Empty(sinCodigo);
    }

    [Theory]
    [InlineData("Atenciones en Hospital", "ATE_HOS")]
    [InlineData("Laboratorio Clínico", "LAB_CLI")]
    [InlineData("Laboratorio de Imagen", "LAB_IMA")]
    [InlineData("Procedimientos", "PRO")]
    [InlineData("Terapias", "TER")]
    [InlineData("Consulta Médica Consulta Médica", "BEN_ADI")]   // así llega «beneficio adicional» del App
    public void Cada_categoria_del_App_tiene_su_codigo(string texto, string codigo)
    {
        var d = SobreZendesk.Datos(Leer(Ticket(categorias: texto)), "NA-1", out var sinCodigo);
        Assert.Equal(new[] { codigo }, d.Categorias);
        Assert.Empty(sinCodigo);
    }

    [Fact]
    public void La_categoria_que_no_se_reconoce_no_cuenta_y_se_dice()
    {
        var d = SobreZendesk.Datos(Leer(Ticket(categorias: "Medicinas, Medicinas, Óptica")), "NA-1", out var sinCodigo);
        Assert.Equal(new[] { "MED" }, d.Categorias);
        Assert.Equal(new[] { "Óptica" }, sinCodigo);
        Assert.Equal("Leído: US$ 99,00, 1 categoría y 2 diagnósticos. No se reconoce: «Óptica»", SobreZendesk.Resumen(d, sinCodigo));
    }

    [Fact]
    public void Las_marcas_salen_de_los_SI()
    {
        var d = SobreZendesk.Datos(Leer(Ticket(onco: "SI", continua: "NO")), "NA-1", out _);
        Assert.Equal(new[] { "onco" }, d.Marcas);
    }

    [Theory]
    [InlineData("SI", true)]
    [InlineData("Sí", true)]
    [InlineData("si_gasto", true)]
    [InlineData("true", true)]
    [InlineData("NO", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Que_es_un_SI(string? valor, bool si) => Assert.Equal(si, SobreZendesk.EsSi(valor));

    [Fact]
    public void La_foto_guarda_de_donde_cuando_y_los_campos_tal_cual()
    {
        var foto = SobreZendesk.Foto(Leer(Ticket(tipo: "ambulatorio")), new DateTime(2026, 12, 7, 21, 0, 5, DateTimeKind.Utc));
        using var doc = JsonDocument.Parse(foto);
        var r = doc.RootElement;
        Assert.Equal("Zendesk", r.GetProperty("Fuente").GetString());
        Assert.Equal(10231095, r.GetProperty("Ticket").GetInt64());
        Assert.Equal("2026-12-07T21:00:05Z", r.GetProperty("Leído (UTC)").GetString());
        Assert.Equal("2026-12-07T16:10:00Z", r.GetProperty("Última modificación del ticket (UTC)").GetString());
        var c = r.GetProperty("Campos");
        Assert.Equal("99.0", c.GetProperty(SobreZendesk.Valor).GetString());
        Assert.Equal("ambulatorio", c.GetProperty(SobreZendesk.Tipo).GetString());
        Assert.Equal("J029 FARINGITIS AGUDA, R509", c.GetProperty(SobreZendesk.Diagnostico).GetString());
        Assert.Contains("Categorías que va a reembolsar", foto);   // legible: sin í
        Assert.DoesNotContain("1712345678", foto);
    }

    [Fact]
    public void La_foto_se_muestra_legible_con_fecha_de_Ecuador_US_y_Si_No()
    {
        var foto = SobreZendesk.Foto(Leer(Ticket(tipo: "hospitalario")), new DateTime(2026, 12, 8, 0, 37, 1, DateTimeKind.Utc));
        var filas = SobreZendesk.FotoLegible(foto, t => t == "hospitalario" ? "Hospitalario" : null)!.ToDictionary(x => x.Dato, x => x.Valor);
        Assert.Equal("10231095", filas["Ticket de Zendesk"]);
        Assert.Equal("Abierto", filas["Estado del ticket"]);
        Assert.Equal("07/12/2026 10:04:26", filas["Creado en Zendesk"]);               // 15:04 UTC
        Assert.Equal("07/12/2026 11:10:00", filas["Última modificación del ticket"]);
        Assert.Equal("07/12/2026 19:37:01", filas["Leído por Nexus"]);                 // 00:37 UTC del día siguiente
        Assert.Equal("US$ 99,00", filas[SobreZendesk.Valor]);
        Assert.Equal("Hospitalario", filas["Tipo de reembolso en Zendesk"]);
        Assert.Equal("Sí", filas[SobreZendesk.MedicinaContinua]);
        Assert.Equal("No", filas[SobreZendesk.Oncologico]);
        Assert.Equal("na-3082590", filas[SobreZendesk.Sobre]);   // tal cual lo tenía el ticket
        Assert.DoesNotContain(filas.Values, v => v.Contains("1712345678"));
    }

    [Fact]
    public void Sin_tipo_en_Zendesk_lo_dice_y_sin_foto_no_hay_tabla()
    {
        var filas = SobreZendesk.FotoLegible(SobreZendesk.Foto(Leer(Ticket()), DateTime.UtcNow))!;
        Assert.Contains(("Tipo de reembolso en Zendesk", "Sin tipo"), filas);
        Assert.Null(SobreZendesk.FotoLegible(null));
        Assert.Null(SobreZendesk.FotoLegible("INSTRUCCIONES: esto no es una foto"));
    }

    [Fact]
    public void Un_resultado_de_la_busqueda_se_lee_igual()
    {
        // La búsqueda devuelve los tickets con la misma forma; sin «status» ni fechas, no se cae.
        using var doc = JsonDocument.Parse($$"""{ "id": 5, "custom_fields": [ { "id": {{CampoSobre}}, "value": "NA-9" } ] }""");
        var t = Leer(doc.RootElement);
        Assert.Equal("NA-9", t.NumeroSobre);
        Assert.Null(t.Estado);
        Assert.Null(t.CreadoUtc);
        var d = SobreZendesk.Datos(t, "NA-9", out _);
        Assert.Equal(0m, d.Valor);
        Assert.Null(d.FechaSobre);
    }
}
