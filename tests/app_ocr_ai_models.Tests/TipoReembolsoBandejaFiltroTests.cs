using app_ocr_ai_models.Areas.Studio.Controllers;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El filtro de la bandeja viaja a la vista previa del envío como su propia consulta (fb): lo que se manda con «todos los
// del filtro» tiene que ser lo mismo que se veía. Y buscar un sobre o un ticket no queda tapado por las fechas.
// =============================================================================
public class TipoReembolsoBandejaFiltroTests
{
    [Fact]
    public void El_filtro_vuelve_igual_desde_su_consulta()
    {
        var f = new FiltroBandeja
        {
            Q = "PEREZ", Estado = "nexus", Tipo = new() { "HOSPITALARIO", "ONCO" }, Como = new() { "ia" }, Agente = new() { "Ana Pérez" },
            Envio = "sin", Desde = new DateTime(2026, 11, 22), Hasta = new DateTime(2026, 12, 7),
        };
        var g = FiltroBandeja.DeQs(f.Qs());
        Assert.Equal(f.Qs(), g.Qs());
        Assert.Equal(new[] { "HOSPITALARIO", "ONCO" }, g.Tipos);
        Assert.Equal("Ana Pérez", Assert.Single(g.Agentes));
        Assert.Equal("sin", g.Envio);
        Assert.Equal(new DateTime(2026, 11, 22), g.Desde);
    }

    [Fact]
    public void Sin_consulta_no_hay_filtro()
    {
        var g = FiltroBandeja.DeQs(null);
        Assert.False(g.Hay);
    }

    [Theory]
    [InlineData("NA-3083853", true)]
    [InlineData("na-3083853", true)]
    [InlineData("10217533", true)]
    [InlineData("PEREZ", false)]
    [InlineData("", false)]
    public void Buscar_un_sobre_o_un_ticket_no_mira_las_fechas(string q, bool uno) =>
        Assert.Equal(uno, new FiltroBandeja { Q = q }.BuscaUno);

    [Fact]
    public void Las_fechas_por_defecto_son_los_ultimos_15_dias()
    {
        var f = new FiltroBandeja();
        f.PonerFechasPorDefecto();
        Assert.Equal(FiltroBandeja.DiasPorDefecto, (f.Hasta!.Value - f.Desde!.Value).Days);
    }
}
