using app_ocr_ai_models.Services.Auditoria;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Lo que el copiloto lee de los documentos. Caso real (NA-2989945, 14-oct-2026): el auditor preguntó si el paciente
// «corresponde a un triaje 3 en la escala de Manchester»; el copiloto lo aceptó y dijo que «los documentos lo
// respaldan», pero ninguna hoja dice triaje ni Manchester. Ahora se le dice explícitamente.
// =============================================================================
public class DocumentosParaCopilotoTests
{
    private static readonly HojaDocumento[] Hojas =
    {
        new(929, "NA-2989945-1.pdf", 1, "FACTURA 001-010-000001322 CLINICA GAVILANES CONSULTA DE EMERGENCIA SALA DE OBSERVACION MEDICACION"),
        new(926, "NA-2989945-5.pdf", 1, "FORMULARIO 008 EMERGENCIA MOTIVO DE CONSULTA DOLOR ABDOMINAL INTENSO DIAGNOSTICO K59.0"),
    };

    [Fact]
    public void Los_terminos_de_la_pregunta_sin_palabras_vacias()
    {
        var t = DocumentosParaCopiloto.TerminosDe("este paciente corresponde a un triaje 3 en la escala de Manchester, puede otorgarse la cobertura");
        Assert.Contains("TRIAJE", t);
        Assert.Contains("MANCHESTER", t);
        Assert.DoesNotContain("PACIENTE", t);   // está en cualquier documento
        Assert.DoesNotContain("ESTE", t);
        Assert.DoesNotContain("3", t);          // un dígito suelto no se busca
    }

    [Fact]
    public void Codigos_y_numeros_largos_si_se_buscan()
    {
        var t = DocumentosParaCopiloto.TerminosDe("¿la factura 001-010-000001322 tiene el diagnóstico K59?");
        Assert.Contains("000001322", t);
        Assert.Contains("K59", t);
    }

    [Fact]
    public void Lo_que_no_esta_en_ningun_documento_se_dice()
    {
        var s = DocumentosParaCopiloto.Armar(Hojas, "¿es un triaje 3 de Manchester?");
        Assert.Contains("«TRIAJE»: NO aparece en ningún documento", s);
        Assert.Contains("«MANCHESTER»: NO aparece en ningún documento", s);
    }

    [Fact]
    public void Lo_que_si_esta_dice_donde()
    {
        var s = DocumentosParaCopiloto.Armar(Hojas, "¿fue una emergencia con observación?");
        Assert.Contains("«OBSERVACION»: aparece en 1 hoja(s): NA-2989945-1.pdf pág. 1", s);
    }

    [Fact]
    public void Si_cabe_va_todo_con_su_pagina()
    {
        var s = DocumentosParaCopiloto.Armar(Hojas, "¿qué dice el formulario?");
        Assert.Contains("completos", s);
        Assert.Contains("### NA-2989945-5.pdf — pág. 1", s);
        Assert.Contains("DOLOR ABDOMINAL INTENSO", s);
    }

    [Fact]
    public void La_frase_citada_va_entre_comillas_para_ubicarla()
    {
        // El resolvedor solo toma como cita literal lo que va entre comillas; el copiloto la manda sin ellas.
        Assert.Equal("«Paciente femenina de 45 años refiere dolor»", DocumentosParaCopiloto.ReferenciaDeCita("  Paciente femenina de 45 años refiere \"dolor\" "));
        Assert.Equal("", DocumentosParaCopiloto.ReferenciaDeCita(null));
        var paginas = new[] { new app_ocr_ai_models.Services.Documents.PaginaDoc { DataFileId = 926, Nombre = "NA-2989945-5.pdf", Pagina = 1,
            Norm = " " + app_ocr_ai_models.Services.Documents.CitasDocumentoService.Norm("MOTIVO: Paciente femenina de 45 años de edad refiere dolor a nivel de región lumbar") + " " } };
        var frase = "Paciente femenina de 45 años de edad refiere dolor a nivel de región lumbar";
        Assert.Empty(app_ocr_ai_models.Services.Documents.CitasDocumentoService.Resolver(paginas, frase));
        Assert.Single(app_ocr_ai_models.Services.Documents.CitasDocumentoService.Resolver(paginas, DocumentosParaCopiloto.ReferenciaDeCita(frase)));
    }

    [Fact]
    public void Si_no_cabe_van_el_inicio_y_las_hojas_que_coinciden()
    {
        var relleno = string.Join(" ", Enumerable.Repeat("EVOLUCION SIN NOVEDAD", 200));   // ~4.400 caracteres por hoja
        var hojas = Enumerable.Range(1, 30).Select(p => new HojaDocumento(1, "HC.pdf", p, p == 17 ? relleno + " TRIAJE AMARILLO NIVEL 3" : relleno)).ToList();
        var s = DocumentosParaCopiloto.Armar(hojas, "¿qué triaje le dieron?", presupuesto: 12_000);
        Assert.Contains("no caben todas", s);
        Assert.Contains("### HC.pdf — pág. 1", s);    // el comienzo del documento
        Assert.Contains("### HC.pdf — pág. 17", s);   // la hoja donde está el término, completa
        Assert.Contains("TRIAJE AMARILLO NIVEL 3", s);
        Assert.DoesNotContain("### HC.pdf — pág. 5", s);
    }
}
