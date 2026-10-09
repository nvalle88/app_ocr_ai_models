using app_ocr_ai_models.Services.Documents;
using app_ocr_ai_models.Services.Prestadores;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Quién ATENDIÓ sin facturar, por el membrete de las hojas (NA-2974560: Biodimed hizo el laboratorio, las recetas y el
// informe; la única factura es de la farmacia). Los textos son de casos reales del 8-oct-2026, recortados.
// =============================================================================
public class DetectorAtendieronTests
{
    private static readonly List<ConvenioConNombre> Convenios = new()
    {
        new(5087123, "1792932793001", "Biodimed", "BIODIMED S.A.", "Centro de Médicos"),
        new(5093001, "1793178138001", "Hospital Metropolitano", "HOSPIMETROPOLITANO S.A.", "Clínica/Hospital"),
        new(51493, "1790710319001", "Sana Sana", "FARMACIAS Y COMISARIATOS DE MEDICINAS S.A.", "Farmacia"),
        new(9001, "0999999999001", "Laboratorio Clínico", "CENTRO MEDICO", "Laboratorio Clínico"),   // solo palabras genéricas
    };

    private static PaginaDoc Hoja(string archivo, int pagina, string texto) =>
        new() { DataFileId = archivo.GetHashCode(), Nombre = archivo, Pagina = pagina, Norm = " " + CitasDocumentoService.Norm(texto) + " " };

    [Fact]
    public void Los_nombres_genericos_no_se_buscan()
    {
        var claves = DetectorAtendieron.Diccionario(Convenios).Select(d => d.Clave).ToList();
        Assert.Contains("BIODIMED", claves);
        Assert.Contains("HOSPITAL METROPOLITANO", claves);
        Assert.DoesNotContain("LABORATORIO CLINICO", claves);
        Assert.DoesNotContain("CENTRO MEDICO", claves);
    }

    [Fact]
    public void Reconoce_el_membrete_y_dice_donde_aparece()
    {
        var paginas = new[]
        {
            Hoja("NA-2974560-Sierra-IND-4080956-1.jpg", 1, "BIODIMED. MEDICINA INTEGRAL CON RESULTADOS CONFIABLES INFORME DE RESULTADOS DE LABORATORIO CLÍNICO Paciente: SHANTI"),
            Hoja("NA-2974560-Sierra-IND-4080956-9.jpg", 1, "WWW BIODIMED COM CAPP BIODIMED RECETARIO Paciente: Diagnóstico CIE10: R739"),
            Hoja("NA-2974560-Sierra-IND-4080956-10.jpg", 1, "SANA SANA FACTURA 018-025-000083804 RUC 1790710319001 OZEMPIC"),
        };
        var hallados = DetectorAtendieron.Detectar(paginas, DetectorAtendieron.Diccionario(Convenios), new HashSet<string> { "1790710319001" });

        var bio = Assert.Single(hallados);   // la farmacia facturó: no va entre los que atendieron sin facturar
        Assert.Equal("1792932793001", bio.Ruc);
        Assert.Equal("Biodimed", bio.Nombre);
        Assert.Equal(new[] { "Laboratorio", "Receta" }, bio.Apariciones.Select(a => a.Etiqueta));
        Assert.Equal("laboratorio (doc. 1) · receta (doc. 9)", DetectorAtendieron.DondeAparece(bio.Apariciones));
        Assert.Equal("BIODIMED", bio.Apariciones[0].Evidencia);   // lo que se marca al abrir la hoja
    }

    [Fact]
    public void Una_direccion_no_es_quien_atendio()
    {
        // NA-2984622: el consultorio de un médico «frente al Hospital Metropolitano». El hospital no atendió.
        var paginas = new[]
        {
            Hoja("NA-2984622-Sierra-IND-1043266-2.pdf", 1, "CENTRO MEDICO MEDITROPOLI AV MARIANA DE JESUS Y AV OCCIDENTAL FRENTE AL HOSPITAL METROPOLITANO CONSULTORIO 504"),
        };
        Assert.Empty(DetectorAtendieron.Detectar(paginas, DetectorAtendieron.Diccionario(Convenios), new HashSet<string>()));

        // En cambio, el membrete del hospital sí cuenta.
        var membrete = new[] { Hoja("NA-2962479-Sierra-IND-54819-13.pdf", 2, "H HOSPITAL METROPOLITANO INFORME ECOGRAFICO DR FERNANDO ANDRADE ECOGRAFIA PELVICA") };
        var h = Assert.Single(DetectorAtendieron.Detectar(membrete, DetectorAtendieron.Diccionario(Convenios), new HashSet<string>()));
        Assert.Equal("informe de imagen (doc. 13, hoja 2)", DetectorAtendieron.DondeAparece(h.Apariciones));

        // Una hoja que el clasificador no reconoce se dice «otra hoja», no «sin identificar».
        var otra = new[] { Hoja("NA-2962479-Sierra-IND-54819-7.pdf", 1, "HOSPITAL METROPOLITANO PACIENTE GINA MANGIA") };
        Assert.Equal("otra hoja (doc. 7)", DetectorAtendieron.DondeAparece(Assert.Single(DetectorAtendieron.Detectar(otra, DetectorAtendieron.Diccionario(Convenios), new HashSet<string>())).Apariciones));
    }

    [Fact]
    public void Solo_mira_el_membrete_no_toda_la_hoja()
    {
        // Un nombre al final de una hoja larga (una mención en el cuerpo) no es el membrete.
        var cuerpo = "INFORME MEDICO " + new string('X', 600) + " SE SUGIERE CONTROL EN BIODIMED";
        Assert.Empty(DetectorAtendieron.Detectar(new[] { Hoja("NA-1-1.pdf", 1, cuerpo) }, DetectorAtendieron.Diccionario(Convenios), new HashSet<string>()));
    }

    [Fact]
    public void El_texto_para_el_modelo_los_pone_aparte_y_aclara_que_no_son_facturas()
    {
        var bio = new PrestadorVerificado
        {
            Ruc = "1792932793001", Nombre = "Biodimed", SinFactura = true,
            Apariciones = { new CitaDocumento { Nombre = "NA-2974560-Sierra-IND-4080956-1.jpg", Pagina = 1, Etiqueta = "Laboratorio" } },
        };
        var farmacia = new PrestadorVerificado { Ruc = "1790710319001", Nombre = "Sana Sana", Facturas = { "018-025-000083804" } };
        var t = ReglasPrestador.TextoParaModelo(new[] { farmacia, bio })!;
        Assert.Contains("- Sana Sana · RUC 1790710319001 · facturas 018-025-000083804", t);
        Assert.Contains("## Prestadores que atendieron sin facturar en este sobre", t);
        Assert.Contains("- Biodimed · RUC 1792932793001 · aparece en: laboratorio (doc. 1)", t);
        Assert.Contains("No son facturas ni se pagan por ellos.", t);
    }
}
