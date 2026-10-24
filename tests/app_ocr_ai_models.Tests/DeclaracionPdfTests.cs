using app_ocr_ai_models.Services.Afiliado;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// La declaración de salud en PDF del ticket de visación (formulario viejo), leída del texto del propio PDF. Los renglones
// tienen la forma de los PDF reales medidos el 23-oct-2026 (300 tickets de 2022 a 2026); los nombres son inventados.
// =============================================================================
public class DeclaracionPdfTests
{
    private static List<LineaPdf> L(params string[] lineas) => lineas.Select(l => new LineaPdf(1, l)).ToList();

    // El PDF de preexistencias de una familia: cabecera con tres beneficiarios; el nombre del titular viene partido en dos
    // renglones con su respuesta en medio, la cónyuge dejó una pregunta en blanco y el hijo respondió «NO».
    private static List<LineaPdf> Preexistencias() => L(
        "Contrato tipo Plan Individual Contrato de Prestación de Servicios de Atención Integral de Salud Prepagada",
        "Declaración de Preexistencias de Titular y Beneficiarios :",
        "Beneficiario Nombres Parentesco",
        "1 LUIS ALBERTO MORA VEGA TITULAR",
        "2 ANA LUCIA RIOS PAZ CÓNYUGE",
        "3 TOMAS MORA RIOS HIJO",
        "A continuación y en cada una de las preguntas del listado sírvase responder: Si, No y en caso de respuesta afirmativa ampliar",
        "1 -. ¿Usted o alguno de los Beneficiarios ha presentado síntomas y/o signos de enfermedad o han sido diagnosticados de alguna",
        "enfermedad anterior a la emisión de este contrato?",
        "DETALLE:",
        "LUIS ALBERTO MORA HIPERTENSION ARTERIAL 2019 - RODILLA DERECHA",
        "VEGA",
        "ANA LUCIA RIOS PAZ",
        "TOMAS MORA RIOS NO",
        "2 -. ¿Al momento padece alguna enfermedad que se encuentre en tratamiento? DETALLE:",
        "LUIS ALBERTO MORA VEGA NO",
        "ANA LUCIA RIOS PAZ NO",
        "TOMAS MORA RIOS NO",
        "3 -. ¿Ha estado hospitalizado por cualquier razon? En caso de respuesta positiva indique por qué,",
        "DETALLE:",
        "LUIS ALBERTO MORA VEGA NO",
        "ANA LUCIA RIOS PAZ CESAREA 2021 CLINICA",
        "TOMAS MORA RIOS NO",
        "¿Cuál de las siguientes enfermades ha tenido usted y/o su familia?",
        "Artritis, artrosis, reumatismo",
        "El Usuario certifica que ha leído y revisado todos los puntos anteriores");

    // El de información médica no trae cabecera: usa los beneficiarios del de preexistencias.
    private static List<LineaPdf> Informacion() => L(
        "1 -. ¿Acudió usted a una consulta médica en los últimos 6 meses? En caso de respuesta afirmativa, favor detallar",
        "DETALLE:",
        "LUIS ALBERTO MORA VEGA NO",
        "ANA LUCIA RIOS PAZ NO",
        "TOMAS MORA RIOS NO",
        "2 -. Tiene conocimiento si usted o alguno de los Beneficiarios de su Contrato ha presentado síntomas y/o signos de",
        "enfermedad entre las siguientes detalladas:",
        "DETALLE:",
        "LUIS ALBERTO MORA VEGA NO",
        "ANA LUCIA RIOS PAZ NO",
        "TOMAS MORA RIOS",
        "A .- Convulsiones, ataques y/o desmayos",
        "DETALLE:",
        "LUIS ALBERTO MORA VEGA NO",
        "ANA LUCIA RIOS PAZ NO",
        "TOMAS MORA RIOS CONVULSION FEBRIL A LOS 2 AÑOS",
        "AUTORIZACIÓN PARA ACCEDER A INFORMACIÓN MÉDICA");

    private static DeclaracionPdf Familia() =>
        LectorDeclaracionPdf.Leer(new List<(string, IReadOnlyList<LineaPdf>)> { ("informacion", Informacion()), ("preexistencias", Preexistencias()) })!;

    [Fact]
    public void La_cabecera_dice_quienes_son_y_su_parentesco()
    {
        var p = LectorDeclaracionPdf.Personas(Preexistencias());
        Assert.Equal(new[] { "LUIS ALBERTO MORA VEGA", "ANA LUCIA RIOS PAZ", "TOMAS MORA RIOS" }, p.Select(x => x.Nombre));
        Assert.Equal(new[] { "TITULAR", "CONYUGE", "HIJO" }, p.Select(x => x.Parentesco));
        Assert.Equal("preexistencias", LectorDeclaracionPdf.Forma(Preexistencias().Concat(L(new string('x', 200))).ToList()));
    }

    [Fact]
    public void Cada_respuesta_queda_con_su_duenio_aunque_el_nombre_venga_partido()
    {
        var d = Familia();
        var enfermedad = d.Preguntas[0];
        Assert.Equal("Enfermedad o síntomas antes del contrato", enfermedad.Corta);
        Assert.Equal(ClaseRespuesta.Si, enfermedad.Respuestas[0].Clase);
        Assert.Equal("HIPERTENSION ARTERIAL 2019 - RODILLA DERECHA", enfermedad.Respuestas[0].Detalle);   // sin el «VEGA» del renglón de abajo
        Assert.Equal(ClaseRespuesta.EnBlanco, enfermedad.Respuestas[1].Clase);
        Assert.Equal(ClaseRespuesta.No, enfermedad.Respuestas[2].Clase);
        var hosp = d.Preguntas.Single(p => p.Corta == "Hospitalizado");
        Assert.Equal(("CESAREA 2021 CLINICA", ClaseRespuesta.Si), (hosp.Respuestas[1].Detalle, hosp.Respuestas[1].Clase));
        Assert.True(d.TieneListaDeCasillas);
    }

    [Fact]
    public void La_informacion_medica_usa_los_beneficiarios_de_la_declaracion_y_no_se_come_la_autorizacion()
    {
        var info = Familia().Preguntas.Where(p => p.Documento == "informacion").ToList();
        Assert.Equal(new[] { "1", "2", "A" }, info.Select(p => p.Clave));
        Assert.Equal("Síntomas de la lista", info[1].Corta);
        Assert.Equal("Convulsiones, ataques y/o desmayos", info[2].Corta);
        Assert.Equal("CONVULSION FEBRIL A LOS 2 AÑOS", info[2].Respuestas[2].Detalle);
        Assert.DoesNotContain(info, p => (p.SinDueno ?? "").Contains("AUTORIZACI"));
    }

    [Fact]
    public void La_vista_pone_al_paciente_primero_y_a_todos_con_su_nombre()
    {
        var v = VistaDeclaracion.DesdePdf(Familia(), new DateTime(2023, 5, 12), "Ríos Paz Ana Lucía");
        Assert.True(v.PacienteEncontrado);
        Assert.Equal(new[] { "Ana Lucia Rios Paz", "Luis Alberto Mora Vega", "Tomas Mora Rios" }, v.Personas.Select(p => p.Nombre));
        Assert.Equal(new[] { "Cónyuge", "Titular", "Hijo" }, v.Personas.Select(p => p.Parentesco));
        Assert.True(v.Personas[0].EsPaciente);
        Assert.Equal("AR", v.Personas[0].Iniciales);
        Assert.Equal(1, v.PacienteSi);
        Assert.Equal(new[] { "Titular", "Hijo" }, v.OtrosQueDeclararon.Select(p => p.Parentesco));
        var txt = v.TextoParaModelo();
        Assert.Contains("· Hospitalizado: «CESAREA 2021 CLINICA»", txt);
        Assert.Contains("- Dejó en blanco: enfermedad o síntomas antes del contrato (en blanco no es «no»).", txt);
        Assert.Contains("- Respondió «no» a: en tratamiento, consulta médica (últimos 6 meses) y 1 síntoma de la lista.", txt);
        Assert.DoesNotContain("No se pudo leer", txt);
        Assert.Contains("Titular (Luis Alberto Mora Vega) — Enfermedad o síntomas antes del contrato: «HIPERTENSION ARTERIAL 2019 - RODILLA DERECHA»", txt);
        Assert.Contains("lista de enfermedades con casillas que no se lee del PDF", txt);
        Assert.Equal(("Formulario de visaciones: declaró en 1 pregunta · 12/05/2023", "muted"), DeclaracionSaludService.ChipVisaciones(null, 1, v, null));
    }

    [Fact]
    public void Si_el_paciente_no_esta_en_la_declaracion_no_se_afirma_nada()
    {
        var v = VistaDeclaracion.DesdePdf(Familia(), new DateTime(2023, 5, 12), "PEDRO NUÑEZ CANO");
        Assert.False(v.PacienteEncontrado);
        Assert.Contains("El paciente NO aparece en esta declaración", v.TextoParaModelo());
        Assert.Equal("warn", DeclaracionSaludService.ChipVisaciones(null, 1, v, null)!.Value.Tono);
    }

    [Fact]
    public void Con_muchas_personas_no_se_esconde_a_nadie()
    {
        // Una declaración llegó a tener 10 personas: todas tienen su tarjeta.
        var personas = Enumerable.Range(1, 6).Select(i => new PersonaDeclarada { Nombre = $"NOMBRE{i} APELLIDO{i}", Parentesco = i == 1 ? "TITULAR" : "HIJO" }).ToList();
        var d = new DeclaracionPdf
        {
            Personas = personas,
            Preguntas = { new PreguntaDeclarada { Corta = "Operado", Respuestas = Enumerable.Range(1, 6).Select(i => i == 6 ? new RespuestaDeclarada { Clase = ClaseRespuesta.Si, Detalle = "APENDICE" } : new RespuestaDeclarada { Clase = ClaseRespuesta.No }).ToList() } },
        };
        var v = VistaDeclaracion.DesdePdf(d, DateTime.Today, "NOMBRE1 APELLIDO1");
        Assert.Equal(6, v.Personas.Count);
        Assert.Equal("Nombre6 Apellido6", v.Personas[5].Nombre);
        Assert.Equal(("APENDICE", ClaseRespuesta.Si), (v.Filas[0].Celdas[5].Detalle, v.Filas[0].Celdas[5].Clase));
        Assert.Equal(1, v.SiDe(5));
    }

    [Fact]
    public void Una_persona_que_no_declaro_nada_dice_que_respondio()
    {
        var lineas = L(
            "Declaración de Preexistencias de Titular y Beneficiarios :", "1 LUIS ALBERTO MORA VEGA TITULAR", "A continuación…",
            "1 -. ¿Ha sido operado por alguna enfermedad? DETALLE:", "LUIS ALBERTO MORA VEGA NO",
            "2 -. ¿Ha tomado o está tomando alguna medicación? DETALLE:", "LUIS ALBERTO MORA VEGA");
        var d = LectorDeclaracionPdf.Leer(new List<(string, IReadOnlyList<LineaPdf>)> { ("preexistencias", lineas) })!;
        var v = VistaDeclaracion.DesdePdf(d, DateTime.Today, "MORA VEGA LUIS ALBERTO");
        Assert.Single(v.Personas);
        Assert.False(v.AlguienDeclaro);
        Assert.Equal(new[] { "Operado" }, v.ConClase(0, ClaseRespuesta.No).Select(f => f.Corta));
        Assert.Equal(new[] { "Medicación" }, v.ConClase(0, ClaseRespuesta.EnBlanco).Select(f => f.Corta));
        Assert.Contains("no declaró nada", DeclaracionSaludService.ChipVisaciones(null, 1, v, null)!.Value.Texto);
    }

    [Fact]
    public void La_declaracion_de_las_tablas_toma_los_nombres_de_Armonix()
    {
        var f = new FormularioDeclaracion
        {
            Tipo = "SUSCRIPCION", Fecha = new DateTime(2026, 7, 13),
            Beneficiarios =
            {
                new BeneficiarioDeclarado { Persona = 100, Parentesco = "TITULAR" },
                new BeneficiarioDeclarado { Persona = 101, Parentesco = "HIJO", Items = { new ItemDeclarado { Pregunta = "PREEXISTENCIA", Cie10 = "J45", Descripcion = "ASMA", Lado = null } } },
            },
        };
        var v = VistaDeclaracion.DesdeTablas(f, 101, new Dictionary<int, string> { [100] = "MORA VEGA LUIS", [101] = "MORA RIOS TOMAS" });
        Assert.Equal(new[] { "Mora Rios Tomas", "Mora Vega Luis" }, v.Personas.Select(p => p.Nombre));
        Assert.Equal("Ana Lucía de la Paz", VistaDeclaracion.NombrePersona("ANA  LUCÍA DE LA PAZ"));
        Assert.Equal(new int?[] { 101, 100 }, v.Personas.Select(p => p.Persona));
        Assert.Equal("J45 Asma", v.ConClase(0, ClaseRespuesta.Si).Single().Celdas[0].Detalle);
        Assert.Equal("Suscripción", v.Tipo);
    }

    [Fact]
    public void Las_lineas_del_pdf_se_rehacen_por_renglon()
    {
        // Un PDF de verdad, hecho aquí: el nombre y la respuesta van en columnas distintas del mismo renglón.
        var b = new PdfDocumentBuilder();
        var fuente = b.AddStandard14Font(Standard14Font.Helvetica);
        var hoja = b.AddPage(595, 842);
        hoja.AddText("3 -. Ha sido operado por alguna enfermedad? DETALLE:", 10, new PdfPoint(40, 700), fuente);
        hoja.AddText("LUIS ALBERTO MORA VEGA", 10, new PdfPoint(40, 680), fuente);
        hoja.AddText("NO", 10, new PdfPoint(400, 680), fuente);
        var lineas = LectorDeclaracionPdf.Lineas(b.Build());
        Assert.Equal(new[] { "3 -. Ha sido operado por alguna enfermedad? DETALLE:", "LUIS ALBERTO MORA VEGA NO" }, lineas.Select(l => l.Texto));
        Assert.Empty(LectorDeclaracionPdf.Lineas(new byte[] { 1, 2, 3 }));   // un PDF dañado no rompe: se muestra, no se lee
    }
}
