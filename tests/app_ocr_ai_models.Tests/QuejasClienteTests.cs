using System.Text.Json;
using app_ocr_ai_models.Services.Afiliado;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>Las quejas del cliente en Zendesk: qué se busca y cuáles de los resultados son de verdad suyas.</summary>
public class QuejasClienteTests
{
    private static readonly IdentidadQuejas Id = new("0912345678", "1700000001", 4057638, "IND", "S", "NA-2974946", 9684505);

    // Campos del formulario «Queja»: contrato, identificación del cliente (titular) y del beneficiario, producto, región.
    private static string Ticket(long id, long form, string? benef, string? cliente, string? contrato, string? prod, string? reg,
                                 string estado = "solved", string texto = "No me pagaron el reembolso") => $$"""
        { "id": {{id}}, "ticket_form_id": {{form}}, "status": "{{estado}}", "created_at": "2026-0{{id % 9 + 1}}-10T15:00:00Z",
          "subject": "Solicitud de queja.", "via": { "channel": "api" }, "tags": ["app_canal_de_ingreso"],
          "custom_fields": [
            { "id": 360039692572, "value": {{(benef == null ? "null" : $"\"{benef}\"")}} },
            { "id": 360032254511, "value": {{(cliente == null ? "null" : $"\"{cliente}\"")}} },
            { "id": 360039631111, "value": {{(contrato == null ? "null" : contrato)}} },
            { "id": 360039637031, "value": {{(prod == null ? "null" : $"\"{prod}\"")}} },
            { "id": 360021559251, "value": {{(reg == null ? "null" : $"\"{reg}\"")}} },
            { "id": 8132224258445, "value": "app_tipo_problema" },
            { "id": 8168531923085, "value": "{{texto}}" } ] }
        """;

    [Fact]
    public void Se_busca_por_las_dos_cedulas_el_contrato_y_el_formulario_comercial()
    {
        var q = QuejasClienteService.Consultas(Id, "2025-10-30");
        Assert.Equal(4, q.Count);
        Assert.Contains("912345678", q[0]);                       // la cédula sin el cero de adelante
        Assert.Contains("1700000001", q[1]);
        Assert.Contains("custom_field_360039631111:4057638", q[2]);
        Assert.Contains("ticket_form_id:37436803896205", q[3]);
        Assert.All(q, x => Assert.Contains("created>2025-10-30", x));
        // Si el paciente es el titular, no se busca dos veces.
        Assert.Equal(3, QuejasClienteService.Consultas(Id with { CedulaTitular = "912345678" }, "2025-10-30").Count);
    }

    [Fact]
    public void Solo_las_quejas_de_este_cliente_y_de_este_contrato()
    {
        var json = "{ \"results\": [" + string.Join(",",
            Ticket(1, QuejasClienteService.FormularioQueja, "912345678", "1700000001", "4057638", "producto_ind", "sierra", "open", "Reclamo por el sobre NA-2974946"),
            Ticket(2, QuejasClienteService.FormularioQueja, "1799999999", "1700000001", "4057638", "producto_ind", "sierra"),  // titular, otro beneficiario
            Ticket(3, QuejasClienteService.FormularioQueja, "1788888888", "1788888888", "4057638", "producto_cor", "sierra"),  // mismo número, otro producto
            Ticket(4, QuejasClienteService.FormularioQueja, "1788888888", "1788888888", "4057638", "producto_ind", "costa"),   // mismo número, otra región
            Ticket(5, QuejasClienteService.FormularioQueja, "1777777777", "1777777777", "4057638", null, null),                 // mismo número, sin producto ni región, otra persona
            Ticket(6, QuejasClienteService.FormularioQueja, "1766666666", "1766666666", "999", "producto_ind", "sierra", "solved", "teléfono 0912345678"),  // la cédula solo en el texto
            Ticket(7, 360000730692, "912345678", null, null, null, null),                                                      // otro formulario
            Ticket(8, QuejasClienteService.FormularioQueja, "1755555555", "1755555555", "4057638", "producto_ind", null),      // sin región, pero es del contrato
            Ticket(9, QuejasClienteService.FormularioQueja, "1744444444", "1744444444", "4057638", "producto_ind", "sierra")   // contrato confirmado
        ) + "]}";
        using var d = JsonDocument.Parse(json);
        var conPersonas = Id with { CedulasContrato = new[] { "1700000001", "0912345678", "1755555555" } };
        var r = QuejasClienteService.Quejas(new[] { d.RootElement }, conPersonas, "https://z");

        // El 5 no: mismo número de contrato, sin producto ni región y su cédula no es de nadie del contrato (puede ser otro contrato).
        Assert.Equal(new long[] { 1, 2, 8, 9 }, r.Quejas.Select(x => x.Ticket).OrderBy(x => x));
        var del = r.Quejas.Single(x => x.Ticket == 1);
        Assert.Equal(("Del paciente", "Recibida", true, true, "App"), (del.DeQuien, del.Estado, del.Abierta, del.DeEsteReembolso, del.Canal));
        Assert.Equal("Del titular", r.Quejas.Single(x => x.Ticket == 2).DeQuien);
        Assert.Equal("De otra persona del contrato", r.Quejas.Single(x => x.Ticket == 8).DeQuien);
        // Sin las personas del contrato, un ticket sin producto o región no entra.
        Assert.DoesNotContain(QuejasClienteService.Quejas(new[] { d.RootElement }, Id, "https://z").Quejas, x => x.Ticket == 8);
        Assert.Equal(1, r.Abiertas);
        Assert.True(r.AlgunaDeEsteReembolso);
    }

    [Fact]
    public void La_region_del_contrato_se_lee_como_la_de_Zendesk()
    {
        Assert.Equal("sierra", QuejasClienteService.RegionZendesk("S"));
        Assert.Equal("costa", QuejasClienteService.RegionZendesk("COSTA"));
        Assert.Equal("austro", QuejasClienteService.RegionZendesk("a"));
        Assert.Null(QuejasClienteService.RegionZendesk(" "));
    }
}
