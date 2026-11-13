using app_ocr_ai_models.Services.Auditoria;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// ¿Existe la factura? El repositorio de comprobantes contesta 200 en los dos casos: «OK» con Datos si está, y «Error» con
// «No existen datos de: documento electrónico» si no está (medido el 12-nov-2026 contra producción). Mirar solo el código
// HTTP diría que todas existen.
// =============================================================================
public class RepositorioComprobantesTests
{
    private const string Clave = "0308202601179071031900127730030000604285658032319";

    private const string Existe = """
        {"Estado":"OK","Datos":{"InfoTributaria":{"RazonSocial":"FARMACIA X S.A.","Ruc":"1790710319001","NumeroDocumento":"773-003-000060428"},
         "InfoFactura":{"FechaEmision":"2026-08-03T00:00:00","IdentificacionComprador":"0912345678","RazonSocialComprador":"X","ImporteTotal":123.61}},"Mensajes":[]}
        """;

    [Fact]
    public void Lee_la_factura_que_existe_con_emisor_fecha_y_total()
    {
        var f = RepositorioComprobantes.Leer(Clave, Existe);
        Assert.True(f.Existe);
        Assert.Equal(("FARMACIA X S.A.", "1790710319001", "773-003-000060428", 123.61m), (f.Emisor, f.Ruc, f.Numero, f.Total!.Value));
        Assert.Equal(new DateTime(2026, 8, 3), f.Fecha);
    }

    [Fact]
    public void No_existe_es_distinto_de_no_se_pudo_preguntar()
    {
        Assert.False(RepositorioComprobantes.Leer(Clave, """{"Estado":"Error","Datos":null,"Mensajes":["No existen datos de: documento electrónico o este no tiene XML"]}""").Existe);
        Assert.Null(RepositorioComprobantes.Leer(Clave, """{"Estado":"Error","Datos":null,"Mensajes":["Timeout"]}""").Existe);
        Assert.Null(RepositorioComprobantes.Leer(Clave, "<html>IIS</html>").Existe);
    }

    [Theory]
    [InlineData("0912345678", "0912345678", "1700000000", "titular")]
    [InlineData("0912345678001", "1700000000", "0912345678", "paciente")]   // RUC de persona natural
    [InlineData("912345678", "1700000000", "0912345678", "paciente")]       // cédula sin el cero inicial
    [InlineData("1799999999", "0912345678", "1700000000", "otra persona")]
    [InlineData("1790710319001", null, null, null)]                          // sin cédulas del caso: no se sabe
    public void Dice_a_nombre_de_quien_esta(string comprador, string? titular, string? paciente, string? esperado) =>
        Assert.Equal(esperado, RepositorioComprobantes.QuienCompra(comprador, titular, paciente));

    [Fact]
    public void El_resumen_y_el_bloque_del_dictamen()
    {
        var lista = new[]
        {
            RepositorioComprobantes.Leer(Clave, Existe) with { ANombreDe = "paciente" },
            new FacturaEnRepositorio("0308202601179071031900127730030009999995658032319", false),
        };
        var r = RepositorioComprobantes.Resumir(lista);
        Assert.Equal("1 no existe en el repositorio", r.Nota);
        Assert.True(r.Alerta);
        Assert.Equal("2 de 2 existen", RepositorioComprobantes.Resumir(new[] { lista[0], lista[0] }).Nota);
        var t = RepositorioComprobantes.TextoParaModelo(lista, sinClave: 1)!;
        Assert.Contains("Factura 773-003-000060428: EXISTE en el repositorio. Emisor FARMACIA X S.A. (RUC 1790710319001), emitida el 03/08/2026, total USD 123.61, a nombre del paciente.", t);
        Assert.Contains("Factura 773-003-000999999: NO EXISTE en el repositorio", t);
        Assert.Contains("1 factura sin clave de acceso legible", t);
        Assert.Contains("no es por eso falsa", t);
        Assert.Null(RepositorioComprobantes.TextoParaModelo(Array.Empty<FacturaEnRepositorio>(), 0));
    }
}
