using System.Text;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Documents;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Una nota de crédito y una liquidación de Salud citan facturas, pero no son facturas.
// =============================================================================
public class TipoDeComprobanteTests
{
    private static string N(string s) => " " + CitasDocumentoService.Norm(s) + " ";

    // Lo que trae una liquidación real de Salud (texto OCR, recortado).
    private const string Liquidacion = @"Saludsa
LIQUIDACIÓN DE RECLAMOS Crédito Corporativo
No. Reclamo : 2133794993-1
DETALLES LIQUIDACIÓN DEL RECLAMO
Observaciones Por Factura:
(1) FACT: 001-004-000003942 - RUC: 1792997917001";

    private const string NotaCreditoXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<autorizacion><estado>AUTORIZADO</estado><numeroAutorizacion>2207202604179217168700120071130000015683638319212</numeroAutorizacion>
<comprobante><![CDATA[<notaCredito id=""comprobante"" version=""1.1.0""><infoTributaria><razonSocial>CENTRO MEDICO</razonSocial><ruc>1792171687001</ruc>
<claveAcceso>2207202604179217168700120071130000015683638319212</claveAcceso><estab>007</estab><ptoEmi>113</ptoEmi><secuencial>000001568</secuencial></infoTributaria>
<infoNotaCredito><fechaEmision>22/07/2026</fechaEmision><razonSocialComprador>SALUD S.A.</razonSocialComprador><identificacionComprador>1791257049001</identificacionComprador>
<codDocModificado>01</codDocModificado><numDocModificado>007-113-000015063</numDocModificado><fechaEmisionDocSustento>22/07/2026</fechaEmisionDocSustento>
<totalSinImpuestos>168.17</totalSinImpuestos><valorModificacion>168.17</valorModificacion><motivo>ANULACION</motivo></infoNotaCredito>
<detalles><detalle><descripcion>BIOMETRIA HEMATICA</descripcion><cantidad>1.0</cantidad><precioUnitario>7.58</precioUnitario><precioTotalSinImpuesto>4.06</precioTotalSinImpuesto></detalle></detalles>
</notaCredito>]]></comprobante></autorizacion>";

    [Fact]
    public void La_liquidacion_de_Salud_no_es_una_factura()
    {
        var tipo = CitasDocumentoService.TipoDeHoja(N(Liquidacion));
        Assert.Equal("liquidacion", tipo.Clave);
        Assert.Equal("Liquidación de Salud S.A.", CitasDocumentoService.Etiqueta(new[] { N(Liquidacion) }, "x-1.pdf"));
    }

    [Fact]
    public void El_XML_de_una_nota_de_credito_dice_lo_que_es_y_que_factura_modifica()
    {
        var texto = OcrIngestService.ExtraerTextoDeFacturaXml(Encoding.UTF8.GetBytes(NotaCreditoXml));
        Assert.StartsWith("NOTA DE CREDITO ELECTRONICA", texto);
        Assert.Contains("Nota de credito: 007-113-000001568", texto);
        Assert.Contains("Modifica la factura: 007-113-000015063", texto);
        Assert.Contains("Motivo: ANULACION", texto);
        Assert.Contains("VALOR DE LA MODIFICACION: 168.17", texto);
        Assert.Contains("Fecha de emision: 22/07/2026", texto);
        Assert.Equal("nota-credito", CitasDocumentoService.TipoDeXml(CitasDocumentoService.Norm(texto)).Clave);
    }

    [Fact]
    public void Una_nota_de_credito_ya_cargada_como_factura_se_reconoce_por_su_XML()
    {
        // Así quedó guardado antes de la corrección: título de factura y el XML crudo al final.
        var viejo = "FACTURA ELECTRONICA\nFactura: 007-113-000001568\n--- XML del comprobante ---\n<notaCredito id=\"comprobante\"><infoNotaCredito><codDocModificado>01</codDocModificado></infoNotaCredito></notaCredito>";
        Assert.Equal("nota-credito", CitasDocumentoService.TipoDeXml(CitasDocumentoService.Norm(viejo)).Clave);
    }

    [Fact]
    public void Una_nota_de_credito_en_PDF_no_es_una_factura()
    {
        var ride = "R.U.C.: 1792171687001 NOTA DE CRÉDITO No. 007-113-000001568 Comprobante que se modifica FACTURA: 007-113-000015063 Razón de modificación: ANULACION";
        Assert.Equal("nota-credito", CitasDocumentoService.TipoDeHoja(N(ride)).Clave);
    }

    [Fact]
    public void Una_factura_sigue_siendo_factura()
    {
        var factura = "R.U.C: 1792997917001 FACTURA ELECTRÓNICA No. 001-004-000003942 Número de autorización: 1109202601179299791700120010040000039422612197614";
        Assert.Equal("factura", CitasDocumentoService.TipoDeHoja(N(factura)).Clave);
        var xml = "<factura id=\"comprobante\"><infoTributaria><estab>001</estab></infoTributaria><infoFactura><importeTotal>783.00</importeTotal></infoFactura></factura>";
        var texto = OcrIngestService.ExtraerTextoDeFacturaXml(Encoding.UTF8.GetBytes(xml));
        Assert.StartsWith("FACTURA ELECTRONICA", texto);
        Assert.Contains("IMPORTE TOTAL: 783.00", texto);
        Assert.Equal("factura", CitasDocumentoService.TipoDeXml(CitasDocumentoService.Norm(texto)).Clave);
    }
}
