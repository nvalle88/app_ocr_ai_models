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

    // Respuestas reales del SRI (12-nov-2026): la autorizada y la de NA-3006431, que no existe.
    [Fact]
    public void Lee_la_respuesta_del_SRI()
    {
        var autorizada = "<RespuestaAutorizacionComprobante><claveAccesoConsultada>x</claveAccesoConsultada><numeroComprobantes>1</numeroComprobantes>"
                       + "<autorizaciones><autorizacion><estado>AUTORIZADO</estado><numeroAutorizacion>x</numeroAutorizacion>"
                       + "<fechaAutorizacion>2026-10-08T15:29:10-05:00</fechaAutorizacion><ambiente>PRODUCCIÓN</ambiente></autorizacion></autorizaciones></RespuestaAutorizacionComprobante>";
        Assert.Equal((true, "AUTORIZADO", new DateTime(2026, 10, 8)), RepositorioComprobantes.LeerSri(autorizada) is var (e, s, f) ? (e!.Value, s, f!.Value) : default);
        Assert.Equal((false, (string?)null), RepositorioComprobantes.LeerSri("<numeroComprobantes>0</numeroComprobantes><autorizaciones/>") is var (e2, s2, _) ? (e2!.Value, s2) : default);
        Assert.Null(RepositorioComprobantes.LeerSri("<html>Service Unavailable</html>").EnSri);   // no respondió: no es «no existe»
        Assert.False(RepositorioComprobantes.LeerSri("<numeroComprobantes>1</numeroComprobantes><estado>NO AUTORIZADO</estado>").EnSri);
    }

    // NA-2896224 (13-nov-2026): 8 facturas cargadas en el repositorio salieron «0 comprobantes» o «RECHAZADA» en el servicio del
    // SRI. El repositorio solo guarda facturas autorizadas: si está ahí, existe. Que el SRI no la devuelva no prueba que no exista.
    [Theory]
    [InlineData(true, true, "existe")]
    [InlineData(false, true, "existe")]                       // el SRI respondió «0», pero está en el repositorio
    [InlineData(true, false, "existe en el SRI; falta cargarla en el repositorio")]
    [InlineData(false, false, "no se pudo confirmar: no está en el repositorio y el SRI no la devolvió")]
    [InlineData(null, false, "no está en el repositorio (el SRI no respondió)")]
    public void Junta_lo_que_dicen_el_SRI_y_el_repositorio(bool? enSri, bool? enRepo, string esperado) =>
        Assert.Equal(esperado, new FacturaEnRepositorio(Clave, enRepo) { EnSri = enSri }.Veredicto);

    [Fact]
    public void El_resumen_y_el_bloque_del_dictamen()
    {
        var lista = new[]
        {
            RepositorioComprobantes.Leer(Clave, Existe) with { ANombreDe = "paciente", EnSri = false },   // el SRI dijo «0»: existe igual
            new FacturaEnRepositorio("0308202601179071031900127730030009999995658032319", false) { EnSri = false },
        };
        var r = RepositorioComprobantes.Resumir(lista);
        Assert.Equal("1 sin confirmar: verificar en el SRI", r.Nota);
        Assert.True(r.Alerta);
        var soloSinCargar = new FacturaEnRepositorio(Clave, false) { EnSri = true };
        Assert.Equal("1 de 1 existe", RepositorioComprobantes.Resumir(new[] { soloSinCargar }).Nota);
        Assert.False(RepositorioComprobantes.Resumir(new[] { soloSinCargar }).Alerta);
        Assert.Equal("1 de 1 existe", RepositorioComprobantes.Resumir(new[] { lista[0] }).Nota);
        var t = RepositorioComprobantes.TextoParaModelo(lista, sinClave: 1)!;
        Assert.Contains("Factura 773-003-000060428: EXISTE: está en el repositorio de comprobantes de Saludsa (que solo guarda facturas autorizadas por el SRI). Emisor FARMACIA X S.A. (RUC 1790710319001), emitida el 03/08/2026, total USD 123.61, a nombre del paciente.", t);
        Assert.Contains("Factura 773-003-000999999: NO SE PUDO CONFIRMAR", t);
        Assert.DoesNotContain("NO EXISTE", t);
        Assert.Contains("1 factura sin clave de acceso legible", t);
        Assert.Contains("NO afirmes que no existe", t);
        Assert.Null(RepositorioComprobantes.TextoParaModelo(Array.Empty<FacturaEnRepositorio>(), 0));
    }
}
