using app_ocr_ai_models.Services.Anexos;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Las citas contractuales del dictamen (cobertura, carencia, exclusión) se abren en el
// documento y la página de la fila de la biblioteca de la que salen, no donde dijo el modelo.
// Caso real 8e230106 (5-oct-2026): la carencia venía como «anexo, pág. 17», el anexo
// STAR15-70 solo tiene carencias en las páginas 1 a 3, y el texto es la cláusula trigésima
// primera del contrato individual, en su página 30. Las filas de abajo son las de producción.
// =============================================================================
public class CitaContractualTests
{
    private static readonly List<CandidatoCita> Biblioteca =
    [
        new("anexo", 1, "Hospital del Día ", "90 días"),
        new("anexo", 1, "Ambulancia terrestre nacional 24 horas Emergencia / 30 días ambulatorio / 90 días hospitalario",
            "24 horas Emergencia\n/ 30 días ambulatorio\n/ 90 días hospitalario"),
        new("anexo", 1, "Emergencia y Urgencia médica o por Accidente 24 horas", "24 horas"),
        new("anexo", 1, "Financiamiento preexistencias a partir del mes 25 24 meses", "24 meses"),
        new("anexo", 1, "Maternidad Contada desde la suscripción para la concepción", "45 días"),
        new("anexo", 1, "Servicios hospitalarios ", "Servicios hospitalarios"),
        new("anexo", 3, "Discapacidad preexistente 3 meses", "3 meses"),
        new("contrato", 30, "MODALIDAD DE FINANCIAMIENTO El Financiamiento se otorgará en modalidad abierta, mixta o cerrada según lo establecido. En todo Financiamiento el Usuario asumirá los valores no financiados: Deducible, Valor No Financiado, diferencia de Tarifario, Copagos, Gastos Administrativos.",
            "CLÁUSULA TRIGÉSIMA: MODALIDAD DE FINANCIAMIENTO"),
        new("contrato", 30, "CARENCIAS Las Prestaciones de Salud se sujetarán a períodos de Carencia: Emergencia Médica 24 horas, Urgencia 24 horas, Apendicectomía 24 horas, Atención Ambulatoria 30 días, Maternidad 45 días, Hospitalaria 90 días, Hospital del Día 90 días, Enfermedades preexistentes calificadas como discapacidad 3 meses, Preexistencias declaradas 24 meses.",
            "CLÁUSULA TRIGÉSIMA PRIMERA: CARENCIAS"),
    ];

    // Lo que trajo el dictamen como textoOrigen: el modelo lo resumió con sus palabras.
    private const string CarenciaDelDictamen =
        "Las Prestaciones de Salud se sujetarán a periodos de Carencia contados desde la suscripción y/o inclusión: " +
        "Emergencia Médica 24 horas, Ambulatoria 30 días, Maternidad 45 días, Hospitalaria 90 días, Discapacidades 3 meses, " +
        "Preexistencias declaradas 24 meses.";

    [Fact]
    public void La_carencia_del_caso_8e230106_se_abre_en_el_contrato_pagina_30()
    {
        var r = CitaContractual.Resolver(Biblioteca, "anexo", 17, CarenciaDelDictamen);

        Assert.NotNull(r);
        Assert.Equal("contrato", r!.Documento);
        Assert.Equal(30, r.Pagina);
        Assert.Equal("CLÁUSULA TRIGÉSIMA PRIMERA: CARENCIAS", r.Evid);
    }

    [Fact]
    public void Una_cita_bien_hecha_al_anexo_no_se_cambia_por_la_clausula_que_tambien_la_menciona()
    {
        // «90 días» en la pág. 1 del anexo existe tal cual: se respeta, aunque la cláusula del
        // contrato también diga «Hospital del Día 90 días» y cubra más palabras de la explicación.
        var r = CitaContractual.Resolver(Biblioteca, "anexo", 1, "90 días", "Hospital del Día tiene 90 días de carencia");

        Assert.NotNull(r);
        Assert.Equal("anexo", r!.Documento);
        Assert.Equal(1, r.Pagina);
    }

    [Fact]
    public void Sin_pagina_pero_con_el_texto_literal_se_completa_la_pagina()
    {
        var r = CitaContractual.Resolver(Biblioteca, "anexo", null, "Servicios hospitalarios");

        Assert.Equal(1, r?.Pagina);
        Assert.Equal("anexo", r?.Documento);
    }

    [Fact]
    public void Si_no_se_halla_en_ninguna_fila_queda_lo_que_dijo_el_modelo()
    {
        Assert.Null(CitaContractual.Resolver(Biblioteca, "anexo", 17,
            "Reembolso de gastos médicos presentados dentro de los noventa días siguientes a la atención"));
        Assert.Null(CitaContractual.Resolver(Biblioteca, "anexo", 17, null, ""));
    }

    [Fact]
    public void La_explicacion_solo_se_usa_si_el_segmento_no_se_ubica()
    {
        // Segmento vacío: se ubica por el detalle, que copia la cláusula casi entera.
        var r = CitaContractual.Resolver(Biblioteca, "anexo", 17, null, CarenciaDelDictamen);
        Assert.Equal(30, r?.Pagina);
    }

    [Fact]
    public void Las_palabras_ignoran_tildes_y_mayusculas_y_conservan_los_numeros()
    {
        var p = CitaContractual.Palabras("Períodos de CARENCIA: 3 meses");
        Assert.Contains("periodos", p);
        Assert.Contains("carencia", p);
        Assert.Contains("3", p);
        Assert.DoesNotContain("de", p);
    }
}
