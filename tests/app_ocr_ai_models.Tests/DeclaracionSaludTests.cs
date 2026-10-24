using app_ocr_ai_models.Services.Afiliado;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// La declaración de salud del contrato (formulario de preexistencias) y su visación, como las leen las tablas de salud34. La
// forma de los datos es la de contratos reales medidos el 23-oct-2026 (sin nombres): IND 4537154 (el titular declaró E66 y
// K800; se mandó a visar por venta nueva), IND 4545626 (declaró una cirugía sin código; la visación agregó un hallazgo K529),
// IND 4549026 (no declaró nada; no se mandó a visar) e IND 4327258 (de antes del formulario digital).
// =============================================================================
public class DeclaracionSaludTests
{
    private const int Titular = 100, Hijo = 101;

    private static DeclaracionContrato Contrato4537154() => new()
    {
        Formularios =
        {
            new FormularioDeclaracion
            {
                Id = 1, Tipo = "SUSCRIPCION", Fecha = new DateTime(2026, 7, 13), Plan = "N3-D-S",
                Beneficiarios =
                {
                    new BeneficiarioDeclarado { Persona = Titular, Parentesco = "TITULAR", Items =
                    {
                        new ItemDeclarado { Pregunta = "PREEXISTENCIA", Cie10 = "E66", Descripcion = "OBESIDAD", Observaciones = "desde hace 3 años" },
                        new ItemDeclarado { Pregunta = "ENFERMEDAD", Cie10 = "K800", Descripcion = "CÁLCULO DE LA VESÍCULA BILIAR", Lado = null },
                    } },
                    new BeneficiarioDeclarado { Persona = Hijo, Parentesco = "HIJO", Items = { new ItemDeclarado { Pregunta = "PREEXISTENCIA", Cie10 = "E66" } } },
                },
            },
        },
        Visaciones =
        {
            new VisacionPersona { Persona = Titular, Visar = true, Codigo = "VS02", Motivo = "Visar venta nueva por formulario prexistencias", Fecha = new DateTime(2026, 7, 13) },
            new VisacionPersona { Persona = Hijo, Visar = false, Codigo = "VS00", Motivo = "" },
        },
    };

    [Fact]
    public void El_chip_dice_lo_que_declaro_el_paciente_y_si_se_mando_a_visar()
    {
        Assert.Equal(("Formulario de visaciones: declaró E66, K800 · visado", "muted"), DeclaracionSaludService.Chip(Contrato4537154(), Titular));
        Assert.Equal(("Formulario de visaciones: declaró E66 · no se mandó a visar", "muted"), DeclaracionSaludService.Chip(Contrato4537154(), Hijo));
        Assert.Equal(("Formulario de visaciones: el paciente no está en el formulario", "warn"), DeclaracionSaludService.Chip(Contrato4537154(), 999));
        // Sin formulario en las tablas ni ticket de visación no se dice nada: no hay chip.
        Assert.Null(DeclaracionSaludService.ChipVisaciones(new DeclaracionContrato(), Titular, null, null));
    }

    [Fact]
    public void Un_hallazgo_de_la_visacion_y_una_declaracion_sin_codigo_se_cuentan()
    {
        var d = new DeclaracionContrato
        {
            Formularios = { new FormularioDeclaracion { Tipo = "SUSCRIPCION", Fecha = new DateTime(2026, 8, 29), Beneficiarios =
                { new BeneficiarioDeclarado { Persona = Titular, Parentesco = "TITULAR", Items =
                    { new ItemDeclarado { Pregunta = "ENFERMEDAD", Observaciones = "ACCIDENTE MAXILOFACIAL, CIRUGÍA POR TRAUMATISMO DE ÓRBITA HACE 5 MESES" } } } } } },
            Visaciones = { new VisacionPersona { Persona = Titular, Visar = true, Codigo = "VS02", Hallazgos = { new HallazgoVisacion { Codigo = "HZ03", Motivo = "Hallazgo ambulatorio por beneficio", Cie10 = "K529" } } } },
        };
        Assert.Equal("Formulario de visaciones: declaró 1 sin código · visado · 1 hallazgo", DeclaracionSaludService.Chip(d, Titular).Texto);
        var t = DeclaracionSaludService.TextoParaModelo(d, Titular);
        Assert.Contains("Operado u hospitalizado: sin código — observación: «ACCIDENTE MAXILOFACIAL", t);
        Assert.Contains("Hallazgo de la visación (de reclamos anteriores): K529 — Hallazgo ambulatorio por beneficio.", t);
    }

    [Fact]
    public void El_modelo_recibe_lo_declarado_y_que_lo_demas_no_se_declaro()
    {
        var t = DeclaracionSaludService.TextoParaModelo(Contrato4537154(), Titular);
        Assert.Contains("Formulario de suscripción del 13/07/2026 (plan N3-D-S); el paciente es titular.", t);
        Assert.Contains("Lo que DECLARÓ el paciente (lo que no está aquí, no lo declaró):", t);
        Assert.Contains("Enfermedad diagnosticada antes del contrato: E66 Obesidad — observación: «desde hace 3 años»", t);
        Assert.Contains("Visación: Se mandó a visar: venta nueva por formulario de preexistencias (13/07/2026).", t);
    }

    [Fact]
    public void No_declarar_nada_y_no_tener_formulario_son_cosas_distintas()
    {
        var nada = new DeclaracionContrato
        {
            Formularios = { new FormularioDeclaracion { Tipo = "SUSCRIPCION", Fecha = new DateTime(2026, 9, 16), Beneficiarios = { new BeneficiarioDeclarado { Persona = Titular, Parentesco = "TITULAR" } } } },
            Visaciones = { new VisacionPersona { Persona = Titular, Visar = false, Codigo = "VS00" } },
        };
        Assert.Equal("Formulario de visaciones: no declaró nada · no se mandó a visar", DeclaracionSaludService.Chip(nada, Titular).Texto);
        Assert.Contains("respondió «No» a todas las preguntas", DeclaracionSaludService.TextoParaModelo(nada, Titular));

        // Sin formulario en las tablas, las tablas no dicen nada (la declaración puede venir del ticket de Zendesk).
        Assert.Null(DeclaracionSaludService.TextoParaModelo(new DeclaracionContrato(), Titular));
        Assert.Null(DeclaracionSaludService.TextoParaModelo(null, Titular));
    }

    [Fact]
    public void Un_contrato_de_antes_de_las_tablas_toma_el_chip_del_ticket_de_visacion()
    {
        // IND 4327258: sin fila en el formulario (empieza en jul-2025) y con el ticket de visación del 3-oct-2025. Si su PDF no se
        // pudo leer, el chip dice solo de cuándo es; el modelo recibe lo que escribió quien visó y que no afirme qué declaró.
        Assert.Equal(("Formulario de visaciones: del 03/10/2025", "muted"), DeclaracionSaludService.ChipVisaciones(new DeclaracionContrato(), Titular, null, new DateTime(2025, 10, 3)));
        var t = new TicketVisacionLeido
        {
            Ticket = 7386453, Asunto = "VISACIÓN IND 4327258", Creado = new DateTime(2025, 10, 3), Concluida = true, ConcluidaEl = new DateTime(2025, 10, 3),
            Documentos = { new DocumentoVisacion { Id = 1, Nombre = "FUN-1-Preexistencias.pdf", Forma = "escaneado" } },
            Notas = { new NotaVisacion { Cuando = new DateTime(2025, 10, 3), Autor = "Visador", Texto = "Contrato viene con continuidad, no requiere ser visado." } },
        };
        var txt = DeclaracionSaludService.TextoZendeskParaModelo(t, null);
        Assert.Contains("Ticket de visación de Zendesk del 03/10/2025 (visación); visación concluida el 03/10/2025.", txt);
        Assert.Contains("no afirmes qué declaró", txt);
        Assert.Contains("Escribió Visador (03/10/2025): «Contrato viene con continuidad, no requiere ser visado.»", txt);
    }

    [Fact]
    public void Todo_enlace_a_otro_sistema_es_el_mismo_boton()
    {
        var html = app_ocr_ai_models.Services.EnlacesSistemas.Boton(
            app_ocr_ai_models.Services.EnlacesSistemas.TicketZendesk(app_ocr_ai_models.Services.EnlacesSistemas.ZendeskTicket("https://x.zendesk.com/", 9481448), 9481448, "visación"));
        using var sw = new StringWriter();
        html.WriteTo(sw, System.Text.Encodings.Web.HtmlEncoder.Default);
        var s = sw.ToString();
        Assert.Contains("class=\"hp-acc-btn st-enlace\"", s);
        Assert.Contains("href=\"https://x.zendesk.com/agent/tickets/9481448\"", s);
        Assert.Contains("data-ventana=\"zendesk\"", s);
        Assert.Contains("target=\"_blank\"", s);
        Assert.Contains("fa-ticket", s);
        Assert.Contains("Zendesk #9481448</a>", s);
        Assert.Equal("https://a/web/#/liquidacion/visorArchivosRespaldo/2/NA-1/7", app_ocr_ai_models.Services.EnlacesSistemas.ArmonixSobre("https://a/web/", "NA-1", 7));
    }

    [Fact]
    public void El_ticket_de_visacion_es_el_del_formulario_con_el_contrato_en_su_campo()
    {
        // La forma de la búsqueda de Zendesk medida el 23-oct-2026 (sin datos de personas): la visación de IND 4327258; una
        // solicitud de inclusión de otro formulario con el número en el asunto; la visación de otro contrato del mismo titular;
        // y una del mismo número en otro producto. Solo la primera es del contrato.
        const string json = """
        {"results": [
          {"id": 7386453, "subject": "VISACIÓN IND 4327258", "created_at": "2025-10-03T15:20:00Z", "ticket_form_id": 1900000228947,
           "custom_fields": [{"id": 360021839771, "value": "4327258"}, {"id": 360021839331, "value": "IND"}]},
          {"id": 9797094, "subject": "INCLUSION 4327258", "created_at": "2026-10-08T10:00:00Z", "ticket_form_id": 39869193669773,
           "custom_fields": [{"id": 360021839771, "value": null}]},
          {"id": 5390057, "subject": "VISACION IND 4100001", "created_at": "2024-01-10T10:00:00Z", "ticket_form_id": 1900000228947,
           "custom_fields": [{"id": 360021839771, "value": "4100001"}, {"id": 360021839331, "value": "IND"}]},
          {"id": 6000001, "subject": "VISACION ONC 4327258", "created_at": "2025-11-01T10:00:00Z", "ticket_form_id": 1900000228947,
           "custom_fields": [{"id": 360021839771, "value": "4327258"}, {"id": 360021839331, "value": "ONC"}]}
        ]}
        """;
        using var d = System.Text.Json.JsonDocument.Parse(json);
        var t = Assert.Single(app_ocr_ai_models.Services.Sobres.VinculoSobreService.TicketsDeVisacion(d.RootElement, "https://x.zendesk.com/", "IND", 4327258));
        Assert.Equal(7386453, t.Ticket);
        Assert.Equal("https://x.zendesk.com/agent/tickets/7386453", t.Url);
        Assert.Equal(new DateTime(2025, 10, 3), t.Creado.Date);
    }

    [Fact]
    public void Una_respuesta_con_lado_y_discapacidad_se_lee_entera()
    {
        var i = new ItemDeclarado { Pregunta = "DISCAPACIDAD", Cie10 = "m23", Descripcion = "TRASTORNO INTERNO DE LA RODILLA", Lado = "DER", Discapacidad = 30 };
        Assert.Equal("M23 Trastorno interno de la rodilla (lado derecho) · 30 % de discapacidad", DeclaracionSaludService.TextoItem(i));
        Assert.Equal("Discapacidad", DeclaracionSaludService.NombrePregunta("discapacidad"));
        Assert.Equal("Inclusión de beneficiario", DeclaracionSaludService.NombreTipo("INCLUSION_BENEFICIARIO"));
    }
}
