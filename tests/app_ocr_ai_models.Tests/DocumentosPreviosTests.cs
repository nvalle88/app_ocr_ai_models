using app_ocr_ai_models.Services.Sobres;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Los soportes de los sobres anteriores del paciente. La lista de archivos tiene la forma de bdd_MessageBroker.dbo.Sobre
// medida el 26-oct-2026 (identificadores inventados): en orden, con su tipo («Facturas» o «Soportes») y su extensión; el N
// del nombre en M-Files es la posición (56 de 56 sobres).
// =============================================================================
public class DocumentosPreviosTests
{
    private const string Lista = """
        [{"IdentificadorArchivo":"a1","ExtensionArchivo":"pdf","CodigoCategoria":"Consulta médica","TipoDocumento":"Facturas","Metadata":[]},
         {"IdentificadorArchivo":"a2","ExtensionArchivo":"pdf","CodigoCategoria":"General","TipoDocumento":"Soportes","Metadata":[]},
         {"IdentificadorArchivo":"a3","ExtensionArchivo":"jpeg","CodigoCategoria":"General","TipoDocumento":"Soportes","Metadata":[]},
         {"IdentificadorArchivo":"a4","ExtensionArchivo":"pdf","CodigoCategoria":"Medicinas","TipoDocumento":"Facturas","Metadata":[]}]
        """;

    [Fact]
    public void Solo_los_soportes_con_su_posicion_y_sin_las_facturas()
    {
        var (soportes, facturas) = DocumentosPreviosService.Archivos(Lista);
        Assert.Equal(new[] { 2, 3 }, soportes.Select(s => s.Posicion));   // el N de «NA-…-2.pdf» y «NA-…-3.jpg» en M-Files
        Assert.Equal(new[] { "pdf", "jpg" }, soportes.Select(s => s.Extension));
        Assert.Equal(2, facturas);
        Assert.Empty(DocumentosPreviosService.Archivos("no es json").Soportes);
        Assert.Empty(DocumentosPreviosService.Archivos(null).Soportes);
    }

    private static DocumentosPrevios Dos() => new()
    {
        Referencia = new DateTime(2026, 10, 20), Dias = 90,
        Sobres =
        {
            new SobrePrevio { NumeroSobre = "NA-3000002", Enviado = new DateTime(2026, 10, 1), Soportes = { new SoportePrevio { Posicion = 2, Extension = "pdf" } } },
            new SobrePrevio { NumeroSobre = "NA-2990001", Enviado = new DateTime(2026, 8, 15), DiagnosticoCliente = "control de diabetes",
                              Soportes = { new SoportePrevio { Posicion = 1, Extension = "pdf" }, new SoportePrevio { Posicion = 3, Extension = "jpg" } }, Facturas = 1 },
        },
    };

    [Fact]
    public void El_sobre_del_mismo_diagnostico_va_primero_con_lo_que_dice_Armonix()
    {
        var atenciones = new List<AtencionPrevia>
        {
            new() { Sobre = "NA-2990001", Diagnosticos = { "E119" }, MismoDx = { "E119" }, Pagado = 40m },
            new() { Sobre = "NA-3000002", Diagnosticos = { "J069" }, Pagado = 0m, NoCubierto = 25m },
        };
        var d = DocumentosPreviosService.ConHistorial(Dos(), atenciones);
        Assert.Equal(new[] { "NA-2990001", "NA-3000002" }, d.Sobres.Select(s => s.NumeroSobre));
        Assert.True(d.Sobres[0].MismoDx);
        Assert.Equal("liquidado", d.Sobres[0].Estado);
        Assert.Equal("negado", d.Sobres[1].Estado);
        Assert.Equal((3, 1), (d.Soportes, d.SobresMismoDx));
        // Sin historial: el más nuevo primero y sin estado.
        var sin = DocumentosPreviosService.ConHistorial(Dos(), null);
        Assert.Equal("NA-3000002", sin.Sobres[0].NumeroSobre);
        Assert.Null(sin.Sobres[0].Estado);
    }

    [Fact]
    public void El_dictamen_sabe_que_llegaron_y_no_pide_devolverlos()
    {
        var d = DocumentosPreviosService.ConHistorial(Dos(), new List<AtencionPrevia> { new() { Sobre = "NA-2990001", Diagnosticos = { "E119" }, MismoDx = { "E119" } } });
        var t = DocumentosPreviosService.TextoParaModelo(d)!;
        Assert.Contains("## Soportes que el paciente envió en sus sobres de los últimos 90 días", t);
        Assert.Contains("- NA-2990001 del 15/08/2026: 2 soportes · MISMO diagnóstico que este sobre · el cliente escribió: «control de diabetes».", t);
        Assert.Contains("NO pidas la devolución por ese documento", t);
        Assert.Null(DocumentosPreviosService.TextoParaModelo(new DocumentosPrevios()));
        Assert.Null(DocumentosPreviosService.TextoParaModelo(null));
    }
}
