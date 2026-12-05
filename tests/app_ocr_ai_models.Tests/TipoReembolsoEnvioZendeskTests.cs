using System.Net;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Escritura del tipo en Zendesk contra un Zendesk SIMULADO (ningún ticket real se toca): cuándo escribe, cuándo no y por
// qué, que solo manda el campo del tipo, y cómo se reintenta lo que falla.
// =============================================================================
public class TipoReembolsoEnvioZendeskTests
{
    private const long Campo = 360029618432, Ticket = 123;
    private const string Raiz = "https://zd.test";

    /// <summary>Zendesk de mentira: responde según método y ruta, y guarda lo que le mandaron.</summary>
    private sealed class ZendeskFalso : HttpMessageHandler
    {
        public readonly List<(string Metodo, string Ruta, string? Cuerpo)> Pedidos = new();
        public Func<HttpRequestMessage, HttpResponseMessage?> Responder = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var cuerpo = r.Content == null ? null : await r.Content.ReadAsStringAsync(ct);
            Pedidos.Add((r.Method.Method, r.RequestUri!.AbsolutePath, cuerpo));
            return Responder(r) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode c = HttpStatusCode.OK) =>
        new(c) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };

    private static object TicketJson(string? valor, string estado = "open") => new
    {
        ticket = new { id = Ticket, status = estado, updated_at = "2026-12-04T10:00:00Z", custom_fields = new object[] { new { id = Campo, value = valor }, new { id = 1, value = "x" } } },
    };

    private static object Auditorias(string canal) => new
    {
        audits = new object[]
        {
            new { author_id = 1, via = new { channel = "api" }, events = new object[] { new { type = "Create", field_name = Campo.ToString(), value = "ambulatorio" } } },
            new { author_id = 77, via = new { channel = canal }, events = new object[] { new { type = "Change", field_name = Campo.ToString(), value = "hospitalario" } } },
        },
        next_page = (string?)null,
    };

    private static (HttpClient, ZendeskFalso) Cliente(Func<HttpRequestMessage, HttpResponseMessage?> responder)
    {
        var z = new ZendeskFalso { Responder = responder };
        return (new HttpClient(z), z);
    }

    [Fact]
    public async Task Escribe_solo_el_campo_del_tipo_con_proteccion_contra_cambios_al_mismo_tiempo()
    {
        var (cli, z) = Cliente(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/tickets/123.json") ? Json(TicketJson("ambulatorio"))
                                  : r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("audits") ? Json(new { audits = Array.Empty<object>() })
                                  : r.Method == HttpMethod.Put ? Json(TicketJson("hospital_del_dia")) : null);
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "hospital_del_dia", true, default);
        Assert.Equal(ResultadoEnvio.Escrito, r.Resultado);
        Assert.Equal("ambulatorio", r.Antes);
        Assert.Equal("hospital_del_dia", r.Despues);
        var put = Assert.Single(z.Pedidos, p => p.Metodo == "PUT");
        using var doc = JsonDocument.Parse(put.Cuerpo!);
        var t = doc.RootElement.GetProperty("ticket");
        // Solo custom_fields (un campo), safe_update y el sello: nada de comentario, estado, grupo ni agente.
        Assert.Equal(new[] { "custom_fields", "safe_update", "updated_stamp" }, t.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ToArray());
        Assert.Single(t.GetProperty("custom_fields").EnumerateArray());
        Assert.True(t.GetProperty("safe_update").GetBoolean());
    }

    [Fact]
    public async Task No_escribe_si_ya_tiene_ese_valor_o_si_el_ticket_esta_cerrado()
    {
        var (cli, z) = Cliente(_ => Json(TicketJson("hospitalario")));
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "hospitalario", true, default);
        Assert.Equal(ResultadoEnvio.Omitido, r.Resultado);
        Assert.Contains("ya tenía", r.Mensaje);

        var (cli2, z2) = Cliente(_ => Json(TicketJson("ambulatorio", "closed")));
        var r2 = await EscrituraZendeskTipo.IntentarAsync(cli2, Raiz, Ticket, Campo, "hospitalario", true, default);
        Assert.Equal(ResultadoEnvio.Omitido, r2.Resultado);
        Assert.Contains("cerrado", r2.Mensaje);
        Assert.DoesNotContain(z.Pedidos.Concat(z2.Pedidos), p => p.Metodo == "PUT");
    }

    [Fact]
    public async Task No_pisa_el_tipo_que_puso_una_persona_en_Zendesk()
    {
        var (cli, z) = Cliente(r => r.RequestUri!.AbsolutePath.EndsWith("/tickets/123.json") ? Json(TicketJson("hospitalario"))
                                  : r.RequestUri!.AbsolutePath.Contains("audits") ? Json(Auditorias("web"))
                                  : r.RequestUri!.AbsolutePath.Contains("/users/77") ? Json(new { user = new { name = "Ana Pérez" } }) : null);
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "ambulatorio", true, default);
        Assert.Equal(ResultadoEnvio.Omitido, r.Resultado);
        Assert.Contains("Ana Pérez", r.Mensaje);
        Assert.DoesNotContain(z.Pedidos, p => p.Metodo == "PUT");
    }

    [Fact]
    public async Task Un_cambio_de_una_integracion_o_un_disparador_si_se_corrige()
    {
        var (cli, _) = Cliente(r => r.Method == HttpMethod.Put ? Json(TicketJson("ambulatorio"))
                                  : r.RequestUri!.AbsolutePath.Contains("audits") ? Json(Auditorias("rule"))
                                  : Json(TicketJson("hospitalario")));
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "ambulatorio", true, default);
        Assert.Equal(ResultadoEnvio.Escrito, r.Resultado);
    }

    [Theory]
    [InlineData(409, "Reintentar")]
    [InlineData(429, "Reintentar")]
    [InlineData(503, "Reintentar")]
    [InlineData(401, "Fallido")]
    [InlineData(403, "Fallido")]
    [InlineData(404, "Fallido")]
    public async Task Lo_que_se_reintenta_y_lo_que_no(int codigo, string esperado)
    {
        var (cli, _) = Cliente(r => r.Method == HttpMethod.Put ? new HttpResponseMessage((HttpStatusCode)codigo)
                                  : r.RequestUri!.AbsolutePath.Contains("audits") ? Json(new { audits = Array.Empty<object>() })
                                  : Json(TicketJson(null)));
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "ambulatorio", true, default);
        Assert.Equal(esperado, r.Resultado);
        Assert.Equal(codigo, r.Http);
    }

    [Fact]
    public async Task Si_Zendesk_no_responde_se_reintenta()
    {
        var (cli, _) = Cliente(_ => throw new HttpRequestException("se cortó"));
        var r = await EscrituraZendeskTipo.IntentarAsync(cli, Raiz, Ticket, Campo, "ambulatorio", true, default);
        Assert.Equal(ResultadoEnvio.Reintentar, r.Resultado);
    }

    [Fact]
    public void Cada_reintento_espera_mas_y_al_agotarlos_queda_fallido()
    {
        var e = new TipoReembolsoEnvio { Estado = EstadoEnvio.Pendiente };
        var t0 = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);
        var falla = new ResultadoEnvio(ResultadoEnvio.Reintentar, 503, "Zendesk falló.");
        var esperas = new List<TimeSpan>();
        for (var i = 0; i < 3; i++) { EnviosZendeskTipo.Aplicar(e, falla, 3, "x", t0); if (e.ProximoIntento is DateTime p) esperas.Add(p - t0); }
        Assert.Equal(new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5) }, esperas);
        Assert.Equal(EstadoEnvio.Fallido, e.Estado);
        Assert.Contains("Se agotaron los 3 intentos", e.Motivo);
        Assert.Null(e.ProximoIntento);
    }

    [Fact]
    public void Si_Zendesk_pide_esperar_mas_se_respeta()
    {
        var e = new TipoReembolsoEnvio { Estado = EstadoEnvio.Pendiente };
        var t0 = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);
        EnviosZendeskTipo.Aplicar(e, new ResultadoEnvio(ResultadoEnvio.Reintentar, 429, "Esperar.", Espera: TimeSpan.FromMinutes(10)), 5, "x", t0);
        Assert.Equal(t0.AddMinutes(10), e.ProximoIntento);
    }

    [Fact]
    public void El_valor_se_busca_por_etiqueta_o_por_nombre_sin_tildes()
    {
        var ops = new List<(string, string)> { ("Hospital del Día", "hospital_del_dia"), ("Ambulatorio", "ambulatorio") };
        Assert.Equal("hospital_del_dia", EscrituraZendeskTipo.Opcion(ops, "Hospital del dia"));
        Assert.Equal("ambulatorio", EscrituraZendeskTipo.Opcion(ops, "AMBULATORIO"));
        Assert.Null(EscrituraZendeskTipo.Opcion(ops, "Mixto"));
    }
}
