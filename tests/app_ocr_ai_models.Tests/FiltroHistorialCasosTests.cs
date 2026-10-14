using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Auditoria;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Búsqueda del historial de Auditoría de Casos: lo que se le pasa al SQL. El filtrado, el conteo y el paginado ocurren en la
// base (FiltroHistorialCasos.ContarAsync / PaginaAsync); aquí se prueba cómo se prepara lo escrito. Cédulas de la ficha de
// NA-2990758 (14-oct-2026): paciente 0955391149, titular 0909345647.
// =============================================================================
public class FiltroHistorialCasosTests
{
    [Theory]
    [InlineData("0955391149", "955391149")]   // con el cero inicial: se busca sin él (así la guarda la base)
    [InlineData("955391149", "955391149")]    // ya sin el cero
    [InlineData(" 0909345647 ", "909345647")]
    public void Lo_que_tiene_forma_de_cedula_se_busca_como_cedula(string q, string cedula) =>
        Assert.Equal(cedula, FiltroHistorialCasos.PrepararBusqueda(q).Cedula);

    [Theory]
    [InlineData("533313")]          // contrato: 6 dígitos
    [InlineData("2990758")]         // parte del sobre
    [InlineData("NA-2990758")]
    [InlineData("09553911490")]     // 11 dígitos
    [InlineData("0000000000")]      // solo ceros: no es una cédula
    [InlineData("villavicencio")]
    public void Lo_demas_no_es_cedula(string q) =>
        Assert.Null(FiltroHistorialCasos.PrepararBusqueda(q).Cedula);

    [Fact]
    public void Sin_texto_no_se_busca()
    {
        var b = FiltroHistorialCasos.PrepararBusqueda("   ");
        Assert.Null(b.Texto); Assert.Null(b.Patron); Assert.Null(b.Cedula);
    }

    [Theory]
    [InlineData("borja", "%borja%")]
    [InlineData("100%", @"%100\%%")]          // lo escrito se busca tal cual: % y _ no son comodines
    [InlineData("a_b", @"%a\_b%")]
    [InlineData("[x]", @"%\[x]%")]
    [InlineData(@"c:\d", @"%c:\\d%")]
    public void El_patron_escapa_los_comodines(string q, string patron) =>
        Assert.Equal(patron, FiltroHistorialCasos.PrepararBusqueda(q).Patron);

    [Fact]
    public void El_dia_de_Ecuador_empieza_a_las_cinco_UTC()
    {
        // El rango de fechas se compara con StartDate (UTC): el 13-oct en Ecuador va de 13-oct 05:00 a 14-oct 05:00 UTC.
        Assert.Equal(new DateTime(2026, 10, 13, 5, 0, 0), HoraEcuador.AUtc(new DateTime(2026, 10, 13)));
        Assert.Equal(new DateTime(2026, 10, 14, 5, 0, 0), HoraEcuador.AUtc(new DateTime(2026, 10, 14)));
    }

    [Theory]
    [InlineData("Devolución para solicitar documentación", "devolucion para solicitar documentacion")]
    [InlineData("  Negado ", "negado")]
    public void Normalizar_quita_tildes_y_mayusculas(string s, string esperado) =>
        Assert.Equal(esperado, FiltroHistorialCasos.Normalizar(s));
}
