using System.Net;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Mandar el tipo a Zendesk a mano: la regla que decide qué se pone, qué se sobrescribe y qué no se toca (la misma para
// la vista previa y para lo que se manda), volver atrás, el chequeo antes de escribir y lo que se guarda de la
// respuesta de Zendesk. Contra un Zendesk SIMULADO: ningún ticket real se toca.
// =============================================================================
public class TipoReembolsoEnvioManualTests
{
    private const long Campo = 360029618432, Ticket = 123;
    private const string Raiz = "https://zd.test";
    private static readonly DateTime Ayer = new(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<string, string> Nombres = new() { ["AMBULATORIO"] = "Ambulatorio", ["HOSPITALARIO"] = "Hospitalario" };
    private static string Nombre(string? c) => c == null ? "" : Nombres.GetValueOrDefault(c, c);
    private static string? Codigo(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "ambulatorio" => "AMBULATORIO", "hospitalario" => "HOSPITALARIO", _ => null,
    };

    /// <summary>Un sobre que Nexus clasificó como hospitalario, con lo que se sabe de su ticket.</summary>
    private static CandidatoEnvio Sobre(string? enZendesk = null, bool cerrado = false, EnvioPrevio? abierto = null, EnvioPrevio? ultimo = null) => new()
    {
        NumeroSobre = "NA-1", Ticket = Ticket, Categoria = "HOSPITALARIO", Valor = "hospitalario",
        ZendeskValor = enZendesk, ZendeskCategoria = Codigo(enZendesk), Cerrado = cerrado, Abierto = abierto, Ultimo = ultimo,
    };

    private static EnvioPrevio Previo(string estado, string? categoria = "HOSPITALARIO", string? valor = "hospitalario", string? antes = null,
                                      string origen = EnviosZendeskTipo.OrigenManual) =>
        new(7, estado, categoria, valor, antes, origen, Ayer, estado == EstadoEnvio.Escrito ? Ayer : null);

    // ---------- Enviar: la regla ----------

    [Fact]
    public void Sin_tipo_en_Zendesk_se_pone()
    {
        var l = PlanEnvioZendesk.Decidir(Sobre(), enLote: true, Nombre);
        Assert.Equal(CasoEnvio.Va, l.Caso);
        Assert.True(l.SeManda);
        Assert.Contains("«Hospitalario»", l.Que);
    }

    [Fact]
    public void Con_otro_tipo_se_sobrescribe_y_dice_cual_tenia()
    {
        var l = PlanEnvioZendesk.Decidir(Sobre("ambulatorio"), enLote: true, Nombre);
        Assert.Equal(CasoEnvio.Sobrescribe, l.Caso);
        Assert.Contains("«Ambulatorio»", l.Que);
        Assert.Contains("«Hospitalario»", l.Que);
    }

    [Fact]
    public void Con_el_mismo_tipo_no_se_toca()
    {
        var l = PlanEnvioZendesk.Decidir(Sobre("Hospitalario", ultimo: Previo(EstadoEnvio.Escrito)), enLote: false, Nombre);
        Assert.Equal(CasoEnvio.YaTiene, l.Caso);
        Assert.False(l.SeManda);
        Assert.Contains("lo puso Nexus", l.Que);
    }

    [Fact]
    public void En_lote_lo_que_esta_en_la_cola_se_salta_y_uno_por_uno_lo_reemplaza()
    {
        var cola = Previo(EstadoEnvio.Pendiente, "AMBULATORIO", "ambulatorio");
        Assert.Equal(CasoEnvio.EnCola, PlanEnvioZendesk.Decidir(Sobre(abierto: cola), enLote: true, Nombre).Caso);
        var uno = PlanEnvioZendesk.Decidir(Sobre(abierto: cola), enLote: false, Nombre);
        Assert.Equal(CasoEnvio.Va, uno.Caso);
        Assert.Contains("Reemplaza el envío que estaba en la cola", uno.Que);
    }

    [Fact]
    public void En_lote_lo_que_alguien_cancelo_no_se_vuelve_a_mandar_pero_uno_por_uno_si()
    {
        var cancelado = Previo(EstadoEnvio.Cancelado);
        Assert.Equal(CasoEnvio.Cancelado, PlanEnvioZendesk.Decidir(Sobre(ultimo: cancelado), enLote: true, Nombre).Caso);
        Assert.Equal(CasoEnvio.Va, PlanEnvioZendesk.Decidir(Sobre(ultimo: cancelado), enLote: false, Nombre).Caso);
    }

    [Fact]
    public void Lo_que_no_se_puede_mandar_dice_por_que()
    {
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.Decidir(Sobre(cerrado: true), true, Nombre).Caso);
        var sinTicket = Sobre(); sinTicket.Ticket = null;
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.Decidir(sinTicket, true, Nombre).Caso);
        var noEsta = Sobre(); noEsta.NoEstaEnZendesk = true;
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.Decidir(noEsta, true, Nombre).Caso);
        var sinDecidir = Sobre(); sinDecidir.Categoria = null;
        Assert.Equal(CasoEnvio.ParaRevision, PlanEnvioZendesk.Decidir(sinDecidir, true, Nombre).Caso);
        var sinValor = Sobre(); sinValor.Valor = null;
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.Decidir(sinValor, true, Nombre).Caso);
    }

    // ---------- Volver atrás ----------

    /// <summary>Nexus escribió «hospitalario» donde había «ambulatorio» (o nada).</summary>
    private static CandidatoEnvio Deshacer(string? antes, string? ahora, string fuente = "ahora") => new()
    {
        NumeroSobre = "NA-1", Ticket = Ticket, Categoria = Codigo(antes), Valor = antes,
        Deshace = Previo(EstadoEnvio.Escrito, antes: antes), ZendeskValor = ahora, ZendeskCategoria = Codigo(ahora), ZendeskFuente = fuente,
    };

    [Fact]
    public void Volver_atras_pone_lo_que_tenia_antes_de_Nexus()
    {
        var l = PlanEnvioZendesk.DecidirDeshacer(Deshacer("ambulatorio", "hospitalario"), Nombre, Codigo);
        Assert.Equal(CasoEnvio.Va, l.Caso);
        Assert.Contains("vuelve a «Ambulatorio»", l.Que);
        var vacio = PlanEnvioZendesk.DecidirDeshacer(Deshacer(null, "hospitalario"), Nombre, Codigo);
        Assert.Equal(CasoEnvio.Va, vacio.Caso);
        Assert.Contains("queda sin tipo", vacio.Que);
    }

    [Fact]
    public void Volver_atras_no_toca_lo_que_alguien_cambio_despues_ni_lo_que_ya_volvio()
    {
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.DecidirDeshacer(Deshacer("ambulatorio", "otro tipo"), Nombre, Codigo).Caso);
        Assert.Equal(CasoEnvio.YaTiene, PlanEnvioZendesk.DecidirDeshacer(Deshacer("ambulatorio", "Ambulatorio"), Nombre, Codigo).Caso);
        var otro = Deshacer("ambulatorio", "hospitalario"); otro.HayOtroDespues = true;
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.DecidirDeshacer(otro, Nombre, Codigo).Caso);
        var noEscrito = Deshacer("ambulatorio", "hospitalario"); noEscrito.Deshace = Previo(EstadoEnvio.Omitido);
        Assert.Equal(CasoEnvio.NoSePuede, PlanEnvioZendesk.DecidirDeshacer(noEscrito, Nombre, Codigo).Caso);
    }

    // ---------- Antes de escribir ----------

    [Fact]
    public void Antes_de_escribir_solo_cambia_lo_que_la_persona_vio_al_confirmar()
    {
        // Ticket sin tipo: se escribe.
        Assert.Null(PlanEnvioZendesk.PuedeEscribir(null, null, false, false, Codigo, Nombre));
        // Confirmó sobrescribir «Ambulatorio» y sigue igual (aunque cambie la escritura): se escribe.
        Assert.Null(PlanEnvioZendesk.PuedeEscribir("Ambulatorio", "ambulatorio", true, false, Codigo, Nombre));
        // Vio el ticket vacío y ahora tiene algo: no se escribe.
        Assert.Contains("no tenía tipo", PlanEnvioZendesk.PuedeEscribir("ambulatorio", null, false, false, Codigo, Nombre));
        // Vio «Ambulatorio» y ahora hay otro: no se escribe.
        Assert.Contains("ahora tiene «otro»", PlanEnvioZendesk.PuedeEscribir("otro", "ambulatorio", true, false, Codigo, Nombre));
        // Volver atrás: solo si sigue lo que puso Nexus.
        Assert.Null(PlanEnvioZendesk.PuedeEscribir("hospitalario", "hospitalario", true, true, Codigo, Nombre));
        Assert.Contains("alguien lo cambió", PlanEnvioZendesk.PuedeEscribir(null, "hospitalario", true, true, Codigo, Nombre));
    }

    [Fact]
    public void De_lo_que_se_sabe_del_ticket_gana_lo_mas_reciente()
    {
        var c = Sobre();
        PlanEnvioZendesk.Saber(c, "ambulatorio", "AMBULATORIO", Ayer, "corrida");
        PlanEnvioZendesk.Saber(c, "hospitalario", "HOSPITALARIO", Ayer.AddDays(-3), "evaluacion");
        Assert.Equal("ambulatorio", c.ZendeskValor);
        PlanEnvioZendesk.Saber(c, "", null, Ayer.AddHours(1), "ahora");
        Assert.Null(c.ZendeskValor);
        Assert.Equal("ahora", c.ZendeskFuente);
    }

    [Theory]
    [InlineData(1, 30, "menos de un minuto")]
    [InlineData(300, 30, "unos 10 minutos")]
    [InlineData(3450, 30, "unas 1 h 55 min")]
    [InlineData(3600, 30, "unas 2 h")]
    public void Cuanto_tarda(int envios, int porMinuto, string esperado) => Assert.Equal(esperado, PlanEnvioZendesk.Duracion(envios, porMinuto));

    [Fact]
    public void La_huella_cambia_solo_si_cambia_lo_que_se_manda()
    {
        LineaPlan L(string sobre, CasoEnvio caso) => new(new CandidatoEnvio { NumeroSobre = sobre }, caso, "");
        var a = PlanEnvioZendesk.Huella(new[] { L("NA-1", CasoEnvio.Va), L("NA-2", CasoEnvio.Sobrescribe), L("NA-3", CasoEnvio.YaTiene) });
        Assert.Equal(a, PlanEnvioZendesk.Huella(new[] { L("NA-2", CasoEnvio.Sobrescribe), L("NA-1", CasoEnvio.Va) }));
        Assert.NotEqual(a, PlanEnvioZendesk.Huella(new[] { L("NA-1", CasoEnvio.Va), L("NA-2", CasoEnvio.Va) }));
        Assert.NotEqual(a, PlanEnvioZendesk.Huella(new[] { L("NA-1", CasoEnvio.Va), L("NA-2", CasoEnvio.Sobrescribe), L("NA-4", CasoEnvio.Va) }));
    }

    // ---------- Escribir y guardar la respuesta de Zendesk ----------

    private sealed class ZendeskFalso : HttpMessageHandler
    {
        public readonly List<string> Metodos = new();
        public Func<HttpRequestMessage, HttpResponseMessage?> Responder = _ => null;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Metodos.Add(r.Method.Method);
            return Task.FromResult(Responder(r) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode c = HttpStatusCode.OK) =>
        new(c) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };

    private static object TicketJson(string? valor) => new
    {
        ticket = new { id = Ticket, status = "open", updated_at = "2026-12-04T10:00:00Z", custom_fields = new object[] { new { id = Campo, value = valor } } },
    };

    [Fact]
    public async Task Volver_a_sin_tipo_borra_el_campo_y_guarda_el_cambio_que_registro_Zendesk()
    {
        var z = new ZendeskFalso
        {
            Responder = r => r.Method == HttpMethod.Get ? Json(TicketJson("hospitalario"))
                : Json(new
                {
                    ticket = new { id = Ticket, status = "open", updated_at = "2026-12-04T10:05:00Z", custom_fields = new object[] { new { id = Campo, value = (string?)null } }, description = "dato personal" },
                    audit = new
                    {
                        id = 555, created_at = "2026-12-04T10:05:00Z", author_id = 9, via = new { channel = "api" },
                        events = new object[] { new { id = 1, type = "Change", field_name = Campo.ToString(), previous_value = "hospitalario", value = (string?)null } },
                    },
                }),
        };
        var r = await EscrituraZendeskTipo.IntentarAsync(new HttpClient(z), Raiz, Ticket, Campo, null, false, default);
        Assert.Equal(ResultadoEnvio.Escrito, r.Resultado);
        Assert.Equal("hospitalario", r.Antes);
        Assert.Null(r.Despues);
        Assert.NotNull(r.Respuesta);
        Assert.Contains("555", r.Respuesta);
        Assert.DoesNotContain("dato personal", r.Respuesta);   // nunca el ticket completo
        var texto = RespuestaZendesk.Legible(r.Respuesta, v => v == null ? "sin tipo" : "«" + v + "»");
        Assert.Contains("de «hospitalario» a sin tipo", texto);
    }

    [Fact]
    public async Task Si_el_ticket_cambio_desde_que_se_confirmo_no_escribe_y_guarda_lo_que_leyo()
    {
        var z = new ZendeskFalso { Responder = r => r.Method == HttpMethod.Get ? Json(TicketJson("otro")) : Json(TicketJson("hospitalario")) };
        var r = await EscrituraZendeskTipo.IntentarAsync(new HttpClient(z), Raiz, Ticket, Campo, "hospitalario", false, default,
            actual => PlanEnvioZendesk.PuedeEscribir(actual, "ambulatorio", true, false, Codigo, Nombre));
        Assert.Equal(ResultadoEnvio.Omitido, r.Resultado);
        Assert.DoesNotContain("PUT", z.Metodos);
        Assert.Contains("\"valor_del_campo\":\"otro\"", r.Respuesta);
        Assert.Contains("Abierto".ToLowerInvariant(), RespuestaZendesk.Legible(r.Respuesta, v => v ?? "sin tipo"));
    }

    [Fact]
    public async Task Si_Zendesk_rechaza_guarda_el_codigo_y_lo_que_contesto()
    {
        var z = new ZendeskFalso
        {
            Responder = r => r.Method == HttpMethod.Get ? Json(TicketJson(null))
                : Json(new { error = "RecordInvalid", description = "Campo no válido" }, HttpStatusCode.UnprocessableEntity),
        };
        var r = await EscrituraZendeskTipo.IntentarAsync(new HttpClient(z), Raiz, Ticket, Campo, "hospitalario", false, default);
        Assert.NotEqual(ResultadoEnvio.Escrito, r.Resultado);
        Assert.Contains("422", r.Respuesta);
        Assert.Contains("RecordInvalid", r.Respuesta);
        Assert.StartsWith("Zendesk respondió 422", RespuestaZendesk.Legible(r.Respuesta, v => v ?? "sin tipo"));
    }

    [Fact]
    public void Una_respuesta_que_no_es_JSON_se_muestra_tal_cual_y_una_vacia_no_se_muestra()
    {
        Assert.Null(RespuestaZendesk.Legible(null, v => v ?? ""));
        Assert.Equal("no es json", RespuestaZendesk.Legible("no es json", v => v ?? ""));
    }
}
