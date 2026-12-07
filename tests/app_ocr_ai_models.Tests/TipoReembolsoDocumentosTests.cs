using System.Text.Json;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Documentos del sobre, cuándo se evalúa y qué pasa cuando algo falla. Decisiones de Néstor (6-dic-2026):
//   · Todo sobre pasa por sus documentos: TODOS los adjuntos de su ticket en Zendesk, de todos los comentarios, y cada
//     adjunto se lee una sola vez.
//   · Un sobre ya evaluado no se vuelve a evaluar: solo si alguien lo pide (Recalificar o Relanzar).
//   · Recalificar vuelve a pasar TODOS los adjuntos por el OCR (Néstor, 7-dic-2026). Relanzar (bandeja «Con error») solo
//     reintenta lo que falló y lee lo que falta.
//   · Un sobre con error no cuenta como evaluado: la corrida siguiente lo reintenta, hasta 3 veces; después espera a una
//     persona. Nunca se relanza todo de golpe: la corrida se detiene sola si fallan 5 seguidos en el mismo paso, y baja el
//     ritmo si al cupo de Zendesk (compartido con producción) le queda poco.
// =============================================================================
public class TipoReembolsoDocumentosTests
{
    private static readonly OpcionesEvaluacion Corrida = new() { LeerOcr = true, UsarIa = true };
    private static readonly OpcionesEvaluacion AlAbrir = new() { LeerOcr = false };
    private static readonly OpcionesEvaluacion Recalificar = new() { LeerOcr = true, UsarIa = true, Forzar = true, ReleerDocumentos = true };
    private static readonly OpcionesEvaluacion Relanzar = new() { LeerOcr = true, UsarIa = true, Forzar = true };

    // ------------------------------------------------------------------ cuándo se evalúa un sobre

    [Fact]
    public void Un_sobre_ya_evaluado_con_sus_documentos_no_se_vuelve_a_evaluar()
    {
        Assert.Equal(QueHacerConElSobre.YaEvaluado, TipoReembolsoService.QueHacer(Corrida, "RO", null));
        Assert.Equal(QueHacerConElSobre.YaEvaluado, TipoReembolsoService.QueHacer(Corrida, "ROI", null));
    }

    [Fact]
    public void Un_sobre_sin_evaluar_se_evalua()
    {
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Corrida, null, null));
    }

    [Fact]
    public void Una_evaluacion_que_no_paso_por_los_documentos_se_completa_en_la_corrida()
    {
        // Las de antes, decididas solo con lo que llenó el cliente en el App: todavía no son una evaluación terminada.
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Corrida, "R", null));
    }

    [Fact]
    public void Al_abrir_el_sobre_se_muestra_la_evaluacion_que_haya()
    {
        Assert.Equal(QueHacerConElSobre.YaEvaluado, TipoReembolsoService.QueHacer(AlAbrir, "R", null));
    }

    [Fact]
    public void Recalificar_y_relanzar_siempre_evaluan_de_nuevo()
    {
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Recalificar, "ROI", null));
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Recalificar, "RO", 7));
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Relanzar, null, 3));
    }

    [Fact]
    public void Un_sobre_con_error_se_reintenta_hasta_3_veces_y_despues_espera_a_una_persona()
    {
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Corrida, null, 1));
        Assert.Equal(QueHacerConElSobre.Evaluar, TipoReembolsoService.QueHacer(Corrida, "RO", 2));
        Assert.Equal(QueHacerConElSobre.EsperaPersona, TipoReembolsoService.QueHacer(Corrida, null, 3));
        // Aunque tenga una evaluación (la IA falló después de las reglas), el error manda.
        Assert.Equal(QueHacerConElSobre.EsperaPersona, TipoReembolsoService.QueHacer(Corrida, "ROI", 3));
    }

    // ------------------------------------------------------------------ qué adjuntos se leen

    private static BandejaZendesk.AdjuntoTicket A(long id) => new(id, $"doc{id}.pdf", $"https://x.zendesk.com/a/{id}", ".pdf", 100);

    private static readonly DocumentoGuardado[] UnoBienUnoMal = { new(1, null, 1), new(2, "falló", 5) };

    [Fact]
    public void En_la_corrida_se_leen_solo_los_adjuntos_que_faltan()
    {
        var porLeer = TipoReembolsoService.PorLeer(new[] { A(1), A(2), A(3) },
            new[] { new DocumentoGuardado(1, null, 1), new DocumentoGuardado(2, null, 1) }, Corrida);
        Assert.Equal(new long[] { 3 }, porLeer.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Al_recalificar_se_vuelven_a_leer_todos_los_adjuntos()
    {
        var porLeer = TipoReembolsoService.PorLeer(new[] { A(1), A(2), A(3) }, UnoBienUnoMal, Recalificar);
        Assert.Equal(new long[] { 1, 2, 3 }, porLeer.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Al_relanzar_se_reintenta_lo_que_fallo_y_se_lee_lo_que_falta_pero_no_lo_ya_leido()
    {
        var porLeer = TipoReembolsoService.PorLeer(new[] { A(1), A(2), A(3) }, UnoBienUnoMal, Relanzar);
        Assert.Equal(new long[] { 2, 3 }, porLeer.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void En_la_corrida_un_adjunto_que_fallo_se_reintenta_hasta_3_veces()
    {
        Assert.Single(TipoReembolsoService.PorLeer(new[] { A(1) }, new[] { new DocumentoGuardado(1, "falló", 2) }, Corrida));
        Assert.Empty(TipoReembolsoService.PorLeer(new[] { A(1) }, new[] { new DocumentoGuardado(1, "falló", 3) }, Corrida));
    }

    [Fact]
    public void En_la_corrida_un_adjunto_leido_no_se_vuelve_a_leer_aunque_haya_salido_sin_texto()
    {
        Assert.Empty(TipoReembolsoService.PorLeer(new[] { A(1) }, new[] { new DocumentoGuardado(1, null, 1) }, Corrida));
    }

    // ------------------------------------------------------------------ adjuntos del ticket

    private const string Comentarios = """
    {"comments":[
      {"id":1,"public":true,"author_id":10,"attachments":[
        {"id":101,"file_name":"factura.pdf","content_type":"application/pdf","size":2048,"content_url":"https://x.zendesk.com/attachments/token/a/?name=factura.pdf"},
        {"id":102,"file_name":"epicrisis.jpg","content_type":"image/jpeg","size":4096,"content_url":"https://x.zendesk.com/attachments/token/b/?name=epicrisis.jpg"},
        {"id":103,"file_name":"vacio.pdf","content_type":"application/pdf","size":0,"content_url":"https://x.zendesk.com/attachments/token/c/?name=vacio.pdf"},
        {"id":104,"file_name":"sin-url.pdf","content_type":"application/pdf","size":10}
      ]},
      {"id":2,"public":true,"author_id":20,"attachments":[
        {"id":201,"file_name":"respuesta-agente.pdf","content_type":"application/pdf","size":999,"content_url":"https://x.zendesk.com/attachments/token/d/?name=r.pdf"}
      ]},
      {"id":3,"public":false,"author_id":10,"attachments":[
        {"id":101,"file_name":"factura.pdf","content_type":"application/pdf","size":2048,"content_url":"https://x.zendesk.com/attachments/token/a/?name=factura.pdf"}
      ]}
    ]}
    """;

    [Fact]
    public void Se_leen_los_adjuntos_de_todos_los_comentarios_una_vez_cada_uno()
    {
        using var d = JsonDocument.Parse(Comentarios);
        var adj = BandejaZendesk.Adjuntos(d.RootElement);
        // Del cliente y del agente; el vacío y el que no trae dirección no; el repetido, una sola vez.
        Assert.Equal(new[] { "factura.pdf", "epicrisis.jpg", "respuesta-agente.pdf" }, adj.Select(a => a.Nombre).ToArray());
        Assert.Equal(".jpg", adj[1].Extension);
    }

    [Fact]
    public void Sin_comentarios_no_hay_adjuntos()
    {
        using var d = JsonDocument.Parse("""{"comments":[]}""");
        Assert.Empty(BandejaZendesk.Adjuntos(d.RootElement));
    }

    [Theory]
    [InlineData("factura.PDF", "application/pdf", ".pdf")]
    [InlineData("foto", "image/png", ".png")]
    [InlineData("foto", "image/jpeg", ".jpg")]
    [InlineData("factura.xml", "text/xml", ".xml")]
    [InlineData("raro", "application/octet-stream", ".pdf")]
    public void La_extension_sale_del_nombre_o_del_tipo(string nombre, string tipo, string esperada)
    {
        Assert.Equal(esperada, BandejaZendesk.Extension(nombre, tipo));
    }

    // ------------------------------------------------------------------ freno de la corrida

    [Fact]
    public void La_corrida_se_detiene_si_fallan_5_sobres_seguidos_en_el_mismo_paso()
    {
        var f = new FrenoCorrida();
        for (var i = 0; i < 4; i++) Assert.False(f.Registrar(PasosError.Adjuntos, "Zendesk respondió 503."));
        Assert.True(f.Registrar(PasosError.Adjuntos, "Zendesk respondió 503."));
        Assert.Contains("5 sobres seguidos", f.Motivo);
        Assert.Contains("Zendesk respondió 503.", f.Motivo);
    }

    [Fact]
    public void Un_sobre_que_sale_bien_reinicia_la_cuenta()
    {
        var f = new FrenoCorrida();
        for (var i = 0; i < 4; i++) f.Registrar(PasosError.Documento, "x");
        f.Registrar(null, null);
        for (var i = 0; i < 4; i++) Assert.False(f.Registrar(PasosError.Documento, "x"));
    }

    [Fact]
    public void Fallas_en_pasos_distintos_no_se_suman()
    {
        var f = new FrenoCorrida();
        for (var i = 0; i < 6; i++) Assert.False(f.Registrar(i % 2 == 0 ? PasosError.Documento : PasosError.Ia, "x"));
    }

    // ------------------------------------------------------------------ cupo de Zendesk

    [Fact]
    public void Con_cupo_de_sobra_no_se_espera()
    {
        Assert.Equal(TimeSpan.Zero, BandejaZendesk.EsperaPorCupo(700, 500, 30));
    }

    [Fact]
    public void Si_queda_menos_del_40_por_ciento_del_cupo_se_espera_a_que_se_renueve()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), BandejaZendesk.EsperaPorCupo(700, 200, 30));
    }

    [Fact]
    public void Sin_datos_del_cupo_no_se_espera()
    {
        Assert.Equal(TimeSpan.Zero, BandejaZendesk.EsperaPorCupo(null, null, null));
    }

    [Fact]
    public void La_espera_por_cupo_tiene_tope_de_un_minuto()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), BandejaZendesk.EsperaPorCupo(700, 10, 3600));
        Assert.Equal(TimeSpan.FromSeconds(60), BandejaZendesk.EsperaPorCupo(700, 10, null));
    }
}
