using app_ocr_ai_models.Services.Sobres;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Los soportes de los sobres anteriores del paciente. La lista de archivos tiene la forma de bdd_MessageBroker.dbo.Sobre
// medida el 26-oct-2026 (identificadores inventados): en orden, con su tipo («Facturas» o «Soportes») y su extensión; el N
// del nombre en M-Files es la posición (56 de 56 sobres).
// =============================================================================
public class DocumentosPreviosTests
{
    private const string Lista = """
        [{"IdentificadorArchivo":"a1","ExtensionArchivo":"pdf","CodigoCategoria":"Consulta médica","TipoDocumento":"Facturas","Metadata":[]},
         {"IdentificadorArchivo":"a2","ExtensionArchivo":"pdf","CodigoCategoria":"General","TipoDocumento":"Soportes","Metadata":[]},
         {"IdentificadorArchivo":"a3","ExtensionArchivo":"jpeg","CodigoCategoria":"General","TipoDocumento":"Soportes","Metadata":[]},
         {"IdentificadorArchivo":"a4","ExtensionArchivo":"pdf","CodigoCategoria":"Medicinas","TipoDocumento":"Facturas","Metadata":[]}]
        """;

    [Fact]
    public void Al_abrir_el_cajon_se_preparan_los_soportes_en_el_orden_de_la_busqueda_sin_las_facturas()
    {
        var d = DocumentosPreviosService.ConHistorial(Dos(), new List<AtencionPrevia> { new() { Sobre = "NA-2990001", Diagnosticos = { "E119" }, MismoDx = { "E119" } } });
        var docs = DocumentosPreviosService.SoportesParaPreparar(d);
        // Primero el sobre del mismo diagnóstico, y de él sus dos soportes (no la factura de la posición 2).
        Assert.Equal(new[] { ("NA-2990001", 1), ("NA-2990001", 3), ("NA-3000002", 2) }, docs.Select(x => (x.Sobre, x.Soporte.Posicion)));
    }

    [Fact]
    public void Las_facturas_se_leen_solo_si_lo_buscado_puede_estar_en_una()
    {
        // Los atajos piden documentos clínicos: una factura no es eso.
        Assert.False(DocumentosPreviosService.PidenFacturas(new[] { "Historia clínica", "Receta", "Orden o pedido de examen", "Informe o resultado de examen", "Epicrisis" }));
        Assert.False(DocumentosPreviosService.PidenFacturas(new[] { "historia clínica de gastroenterología" }));
        // Una factura, un número o una palabra suelta (un medicamento, un prestador) sí pueden estar en una.
        Assert.True(DocumentosPreviosService.PidenFacturas(new[] { "Receta", "Factura de farmacia" }));
        Assert.True(DocumentosPreviosService.PidenFacturas(new[] { "Factura" }));   // el atajo «Factura»
        Assert.True(DocumentosPreviosService.PidenFacturas(new[] { "0038380" }));
        Assert.True(DocumentosPreviosService.PidenFacturas(new[] { "Ozempic" }));
    }

    [Fact]
    public void Todos_los_documentos_con_su_posicion_y_cuales_son_facturas()
    {
        var docs = DocumentosPreviosService.Archivos(Lista);
        Assert.Equal(new[] { 1, 2, 3, 4 }, docs.Select(s => s.Posicion));   // el N de «NA-…-2.pdf» y «NA-…-3.jpg» en M-Files
        Assert.Equal(new[] { "pdf", "pdf", "jpg", "pdf" }, docs.Select(s => s.Extension));
        Assert.Equal(new[] { true, false, false, true }, docs.Select(s => s.EsFactura));
        var sobre = new SobrePrevio { Documentos = docs };
        Assert.Equal(new[] { 2, 3 }, sobre.Soportes.Select(s => s.Posicion));
        Assert.Equal(2, sobre.Facturas);
        Assert.Empty(DocumentosPreviosService.Archivos("no es json"));
        Assert.Empty(DocumentosPreviosService.Archivos(null));
    }

    private static DocumentosPrevios Dos() => new()
    {
        Referencia = new DateTime(2026, 10, 20), Dias = 90,
        Sobres =
        {
            new SobrePrevio { NumeroSobre = "NA-3000002", Enviado = new DateTime(2026, 10, 1), Documentos = { new SoportePrevio { Posicion = 2, Extension = "pdf" } } },
            new SobrePrevio { NumeroSobre = "NA-2990001", Enviado = new DateTime(2026, 8, 15), DiagnosticoCliente = "control de diabetes",
                              Documentos = { new SoportePrevio { Posicion = 1, Extension = "pdf" }, new SoportePrevio { Posicion = 2, Extension = "pdf", EsFactura = true },
                                             new SoportePrevio { Posicion = 3, Extension = "jpg" } } },
        },
    };

    [Fact]
    public void El_sobre_del_mismo_diagnostico_va_primero_con_lo_que_dice_Armonix()
    {
        var atenciones = new List<AtencionPrevia>
        {
            new() { Sobre = "NA-2990001", Diagnosticos = { "E119" }, MismoDx = { "E119" }, Pagado = 40m },
            new() { Sobre = "NA-3000002", Diagnosticos = { "J069" }, Pagado = 0m, NoCubierto = 25m },
        };
        var d = DocumentosPreviosService.ConHistorial(Dos(), atenciones);
        Assert.Equal(new[] { "NA-2990001", "NA-3000002" }, d.Sobres.Select(s => s.NumeroSobre));
        Assert.True(d.Sobres[0].MismoDx);
        Assert.Equal("liquidado", d.Sobres[0].Estado);
        Assert.Equal("negado", d.Sobres[1].Estado);
        Assert.Equal((3, 1, 4, 1), (d.Soportes, d.Facturas, d.Documentos, d.SobresMismoDx));
        // Sin historial: el más nuevo primero y sin estado.
        var sin = DocumentosPreviosService.ConHistorial(Dos(), null);
        Assert.Equal("NA-3000002", sin.Sobres[0].NumeroSobre);
        Assert.Null(sin.Sobres[0].Estado);
    }

    [Fact]
    public void El_dictamen_sabe_que_llegaron_y_no_pide_devolverlos()
    {
        var d = DocumentosPreviosService.ConHistorial(Dos(), new List<AtencionPrevia> { new() { Sobre = "NA-2990001", Diagnosticos = { "E119" }, MismoDx = { "E119" } } });
        var t = DocumentosPreviosService.TextoParaModelo(d)!;
        Assert.Contains("## Soportes que el paciente envió en sus otros sobres: los 12 meses antes de este y los que llegaron después, hasta hoy", t);
        Assert.Contains("- NA-2990001 del 15/08/2026: 2 soportes · MISMO diagnóstico que este sobre · el cliente escribió: «control de diabetes».", t);
        Assert.Contains("NO pidas la devolución por ese documento", t);
        Assert.Null(DocumentosPreviosService.TextoParaModelo(new DocumentosPrevios()));
        Assert.Null(DocumentosPreviosService.TextoParaModelo(null));
        // Un sobre que solo trajo facturas no tiene la historia, la receta ni la orden: el dictamen no lo cuenta.
        var soloFacturas = new DocumentosPrevios { Sobres = { new SobrePrevio { NumeroSobre = "NA-1", Documentos = { new SoportePrevio { Posicion = 1, EsFactura = true } } } } };
        Assert.Null(DocumentosPreviosService.TextoParaModelo(soloFacturas));
    }

    [Fact]
    public void En_MFiles_el_soporte_se_halla_por_su_posicion_con_o_sin_extension()
    {
        // Como los devuelve M-Files (28-oct-2026): sin extensión y en cualquier orden.
        var nombres = new[] { "NA-2968072-Sierra-IND-4089310-3", "NA-2968072-Sierra-IND-4089310-11", "NA-2968072-Sierra-IND-4089310-1" };
        Assert.Equal("NA-2968072-Sierra-IND-4089310-1", DocumentosPreviosService.NombreEnMFiles(nombres, 1));
        Assert.Equal("NA-2968072-Sierra-IND-4089310-11", DocumentosPreviosService.NombreEnMFiles(nombres, 11));
        Assert.Null(DocumentosPreviosService.NombreEnMFiles(nombres, 2));
        Assert.Equal("NA-1-Costa-COR-9-2.pdf", DocumentosPreviosService.NombreEnMFiles(new[] { "NA-1-Costa-COR-9-2.pdf" }, 2));
    }

    [Fact]
    public void Los_sobres_se_agrupan_por_el_mismo_diagnostico_uno_relacionado_y_los_demas()
    {
        // El caso es por gastritis (K297). Un sobre anterior por gastritis (mismo), otro por reflujo (K21: mismo grupo relacionado de
        // Armonix, «enfermedades del esófago, estómago y duodeno») y otro por una gripe (otro). El de reflujo no está en Armonix
        // todavía: su diagnóstico sale de lo que escribió el cliente.
        var d = new DocumentosPrevios
        {
            Referencia = new DateTime(2026, 10, 20), Dias = 90,
            Sobres =
            {
                new SobrePrevio { NumeroSobre = "NA-1", Enviado = new DateTime(2026, 3, 1), Documentos = { new SoportePrevio { Posicion = 1, Extension = "pdf" } } },
                new SobrePrevio { NumeroSobre = "NA-2", Enviado = new DateTime(2026, 9, 1), DiagnosticoCliente = "K21.9 - reflujo", Documentos = { new SoportePrevio { Posicion = 2, Extension = "jpg" } } },
                new SobrePrevio { NumeroSobre = "NA-3", Enviado = new DateTime(2026, 10, 1), Documentos = { new SoportePrevio { Posicion = 1, Extension = "pdf" } } },
            },
        };
        var atenciones = new List<AtencionPrevia>
        {
            new() { Sobre = "NA-1", Diagnosticos = { "K295" } },
            new() { Sobre = "NA-3", Diagnosticos = { "J069" } },
        };
        var grupos = new Dictionary<string, string> { ["K297"] = "ESOFAGO, ESTOMAGO Y DUODENO", ["K295"] = "ESOFAGO, ESTOMAGO Y DUODENO", ["K219"] = "ESOFAGO, ESTOMAGO Y DUODENO", ["J069"] = "VIAS RESPIRATORIAS" };
        var r = DocumentosPreviosService.ConHistorial(d, atenciones, new[] { "K297" }, grupos);
        Assert.Equal(new[] { ("NA-1", "mismo"), ("NA-2", "relacionado"), ("NA-3", "otro") }, r.Sobres.Select(s => (s.NumeroSobre, s.Grupo)));
        Assert.Equal(new[] { "K219" }, r.Sobres[1].Diagnosticos);
        Assert.False(r.Sobres[0].Vigente);   // 233 días: más de 90
        Assert.True(r.Sobres[2].Vigente);
        Assert.Equal(1, r.SobresMismoDx);
        var t = DocumentosPreviosService.TextoParaModelo(r)!;
        Assert.Contains("NA-1 del 01/03/2026: 1 soporte · MISMO diagnóstico que este sobre · hace 233 días (más de 90: puede no valer).", t);
        Assert.Contains("NA-2 del 01/09/2026: 1 soporte · diagnóstico RELACIONADO (K219)", t);
    }

    [Fact]
    public void Los_codigos_del_cliente_se_leen_de_lo_que_escribio()
    {
        Assert.Equal(new[] { "N760", "N811" }, DocumentosPreviosService.CodigosDe("N760 - VAGINITIS AGUDA, N811 - CISTOCELE"));
        Assert.Equal(new[] { "K219", "E11" }, DocumentosPreviosService.CodigosDe("reflujo k21.9 y diabetes E11"));
        Assert.Empty(DocumentosPreviosService.CodigosDe("control de diabetes"));
        Assert.Empty(DocumentosPreviosService.CodigosDe(null));
    }

    [Fact]
    public void El_documento_que_falta_se_reconoce_por_su_tipo_y_sus_palabras()
    {
        // Como los escribe el dictamen (medido el 29-oct-2026 en 182 dictámenes reales).
        var falta = "Historia clínica / informe de la consulta de gastroenterología que sustente el cuadro clínico";
        Assert.Equal(new[] { "Historia clínica", "Informe o resultado" }, DocumentosPreviosService.TiposBuscados(falta));
        Assert.Equal(new[] { "gastroenterologia" }, DocumentosPreviosService.PalabrasClave(falta));
        Assert.True(DocumentosPreviosService.PideDocumento("Pedido/receta médica que respalde los colirios de Pharmacys"));
        Assert.True(DocumentosPreviosService.PideDocumento("Epicrisis / historia clínica del ingreso"));
        Assert.False(DocumentosPreviosService.PideDocumento("Aclaración de por qué la liquidación pertenece a otro contrato"));
        Assert.False(DocumentosPreviosService.PideDocumento("Aclaración de la técnica real aplicada: el pedido indica ACUPUNTURA pero el informe describe electroterapia"));
        Assert.True(DocumentosPreviosService.PideDocumento("Evaluación/historia clínica de base que justifique 20 sesiones para cervicalgia"));
        // Qué es un documento, por su texto.
        Assert.Equal("Historia clínica", DocumentosPreviosService.TipoDe("HISTORIA CLINICA\nMotivo de consulta: dolor epigástrico\nExamen físico: abdomen blando"));
        Assert.Equal("Receta", DocumentosPreviosService.TipoDe("Rp. Omeprazol 20 mg tomar 1 cada 12 horas vía oral por 30 días"));
        Assert.Equal("Informe o resultado", DocumentosPreviosService.TipoDe("INFORME DE ENDOSCOPIA DIGESTIVA ALTA. Hallazgos: gastritis eritematosa. Conclusión:"));
        Assert.Equal("Documento", DocumentosPreviosService.TipoDe("Comprobante de pago"));
    }

    // Tres documentos ya leídos de dos sobres: una historia clínica de fisiatría, una receta y una factura (no sirve para nada).
    private static LecturaPrevia Leidos()
    {
        var s1 = new SobrePrevio { NumeroSobre = "NA-1", Enviado = new DateTime(2026, 9, 1), Grupo = "mismo", Dias = 30 };
        var s2 = new SobrePrevio { NumeroSobre = "NA-2", Enviado = new DateTime(2026, 5, 1), Grupo = "otro", Dias = 150 };
        var c = new List<CandidatoPrevio>
        {
            new("D1", s1, new SoportePrevio { Posicion = 1, Extension = "jpg" }, "Historia clínica", "HISTORIA CLINICA FISIATRIA\nMotivo de consulta: cervicalgia de 3 meses\nExamen físico: contractura"),
            new("D2", s1, new SoportePrevio { Posicion = 2, Extension = "pdf" }, "Receta", "Rp. Diclofenaco 50 mg tomar 1 cada 12 horas"),
            new("D3", s2, new SoportePrevio { Posicion = 1, Extension = "pdf" }, "Documento", "Comprobante de pago 001-002"),
        };
        return new LecturaPrevia { Candidatos = c, Revisados = 3, Sobres = 2 };
    }

    [Fact]
    public void Buscar_un_sobre_por_su_numero_trae_sus_documentos_aunque_no_lo_digan()
    {
        // Ningún documento lleva escrito el número de su sobre: el número se compara con el sobre de cada documento.
        var l = Leidos();
        var largo = new SobrePrevio { NumeroSobre = "NA-2993409", Enviado = new DateTime(2026, 10, 6), Grupo = "otro", Dias = 14 };
        var conLargo = new LecturaPrevia
        {
            Candidatos = l.Candidatos.Append(new CandidatoPrevio("D4", largo, new SoportePrevio { Posicion = 1, Extension = "pdf", EsFactura = true }, "Factura", "FACTURA 001-002-000123")).ToList(),
            Revisados = 4, Sobres = 3,
        };
        foreach (var pedido in new[] { "NA-2993409", "2993409" })
        {
            var h = DocumentosPreviosService.PorReglas(conLargo, new[] { pedido }).Pedidos[0].Hallazgos.Single();
            Assert.Equal("NA-2993409", h.Sobre.NumeroSobre);
            Assert.True(h.Coincide);
            Assert.Equal("Es el sobre NA-2993409, enviado el 06/10/2026", h.Porque);
        }
        // Sus documentos se leen primero, que el tope no los deje afuera.
        var d = new DocumentosPrevios { Sobres = { largo, new SobrePrevio { NumeroSobre = "NA-1" } } };
        Assert.Equal(new[] { "NA-2993409" }, DocumentosPreviosService.SobresNombrados(d, new[] { "el sobre na-2993409" }));
        Assert.Empty(DocumentosPreviosService.SobresNombrados(d, new[] { "Historia clínica" }));
    }

    [Fact]
    public void Varios_pedidos_a_la_vez_cada_uno_con_lo_suyo_por_reglas()
    {
        var b = DocumentosPreviosService.PorReglas(Leidos(), new[] { "Historia clínica de base que justifique 20 sesiones para cervicalgia", "Receta", "Orden o pedido de examen" });
        Assert.False(b.ConIa);
        Assert.Equal(3, b.Pedidos.Count);
        Assert.Equal("NA-1", b.Pedidos[0].Hallazgos.Single().Sobre.NumeroSobre);
        Assert.True(b.Pedidos[0].Hallazgos[0].Coincide);   // historia clínica y dice «cervicalgia»
        Assert.Equal("Receta", b.Pedidos[1].Hallazgos.Single().Tipo);
        Assert.Empty(b.Pedidos[2].Hallazgos);               // no hay orden: se dice que no está
        // A la IA van primero los que más se acercan por reglas.
        Assert.Equal(new[] { "D1", "D2" }, DocumentosPreviosService.ParaIa(Leidos(), new[] { "Historia clínica de cervicalgia", "Receta" }, 2).Select(c => c.Id));
    }

    [Fact]
    public void La_respuesta_de_la_IA_se_lee_y_no_se_le_cree_un_documento_que_no_se_le_dio()
    {
        var l = Leidos();
        var pedidos = new[] { "Historia clínica de cervicalgia", "Orden de resonancia" };
        var r = DocumentosPreviosService.ConIa(l, pedidos, l.Candidatos, """
            Aquí va: {"pedidos":[{"n":1,"documentos":[{"id":"D1","nivel":"coincide","porque":"Historia clínica de fisiatría por cervicalgia"},
                                                        {"id":"D9","nivel":"coincide","porque":"inventado"}]},
                                  {"n":2,"documentos":[]}]}
            """)!;
        Assert.True(r.ConIa);
        Assert.Equal("NA-1", r.Pedidos[0].Hallazgos.Single().Sobre.NumeroSobre);   // D9 no existe: se ignora
        Assert.Equal("Historia clínica de fisiatría por cervicalgia", r.Pedidos[0].Hallazgos[0].Porque);
        Assert.Empty(r.Pedidos[1].Hallazgos);
        Assert.Null(DocumentosPreviosService.ConIa(l, pedidos, l.Candidatos, "no sé"));   // sin JSON: van las reglas
        var m = DocumentosPreviosService.MensajeIa(pedidos, l.Candidatos);
        Assert.Contains("1. Historia clínica de cervicalgia", m);
        Assert.Contains("### D1 · sobre NA-1 del 01/09/2026 · MISMO diagnóstico que este reembolso · foto · parece: Historia clínica", m);
    }

    [Fact]
    public void Un_numero_se_busca_entero_aunque_lleve_ceros_delante()
    {
        // La receta N°0038380 estaba en un sobre anterior y por palabras no salía: los números se descartaban (29-oct-2026).
        Assert.Equal(new[] { "38380" }, DocumentosPreviosService.PalabrasClave("0038380"));
        Assert.Equal(new[] { "38380", "gastroenterologia" }, DocumentosPreviosService.PalabrasClave("Receta N° 0038380 de gastroenterología, 20 mg"));
        var s = new SobrePrevio { NumeroSobre = "NA-7", Enviado = new DateTime(2026, 1, 13), Grupo = "relacionado", Dias = 280 };
        var l = new LecturaPrevia
        {
            Candidatos = new List<CandidatoPrevio>
            {
                new("D1", s, new SoportePrevio { Posicion = 1, Extension = "pdf" }, "Receta", "Dr. Pérez\nINDICACIONES\nN°0038380\nFECHA: QUITO, 19 DE DICIEMBRE 2025"),
                new("D2", s, new SoportePrevio { Posicion = 2, Extension = "pdf" }, "Documento", "Factura 001-002-1003838012"),
                new("D3", s, new SoportePrevio { Posicion = 3, Extension = "pdf" }, "Receta", "Rp. N° 0038381"),
            },
            Revisados = 3, Sobres = 1,
        };
        var h = DocumentosPreviosService.PorReglas(l, new[] { "0038380" }).Pedidos.Single().Hallazgos.Single();
        Assert.Equal((1, true, "N°0038380"), (h.Soporte.Posicion, h.Coincide, h.Porque));
        Assert.Equal(1, DocumentosPreviosService.PorReglas(l, new[] { "Receta 38380" }).Pedidos[0].Hallazgos.Count(x => x.Coincide));
    }

    [Fact]
    public void Un_diagnostico_corto_se_busca_por_su_codigo_su_sigla_y_el_diagnostico_del_sobre()
    {
        Assert.Equal(new[] { "m542", "hta", "asma", "dm2" }, DocumentosPreviosService.PalabrasClave("M54.2 HTA asma para la DM2"));
        Assert.True(DocumentosPreviosService.Aparece("dx: m54.2 cervicalgia", "m54"));     // la categoría encuentra sus subcategorías
        Assert.True(DocumentosPreviosService.Aparece("dx: m542", "m542"));
        Assert.False(DocumentosPreviosService.Aparece("dx: m45 espondilitis", "m54"));
        Assert.True(DocumentosPreviosService.Aparece("paciente con hta controlada", "hta"));
        Assert.False(DocumentosPreviosService.Aparece("plasma rico en plaquetas", "asma"));   // una sigla, entera

        var s1 = new SobrePrevio { NumeroSobre = "NA-8", Enviado = new DateTime(2026, 9, 23), Grupo = "mismo", Dias = 20, Diagnosticos = { "M542" } };
        var s2 = new SobrePrevio { NumeroSobre = "NA-9", Enviado = new DateTime(2026, 6, 4), Grupo = "otro", Dias = 130, Diagnosticos = { "M45" } };
        var l = new LecturaPrevia
        {
            Candidatos = new List<CandidatoPrevio>
            {
                new("D1", s1, new SoportePrevio { Posicion = 2 }, "Historia clínica", "HISTORIA CLINICA\nMotivo de consulta: dolor de cuello"),
                new("D2", s2, new SoportePrevio { Posicion = 1 }, "Receta", "Rp. Diagnóstico: ESPONDILITIS ANQUILOSANTE (M45)"),
            },
            Revisados = 2, Sobres = 2, NombresDx = new(StringComparer.OrdinalIgnoreCase) { ["M542"] = "CERVICALGIA" },
        };
        // El documento no dice «M54» ni «cervicalgia», pero su sobre es por cervicalgia: sale, y dice por qué.
        var porCodigo = DocumentosPreviosService.PorReglas(l, new[] { "M54" }).Pedidos[0].Hallazgos.Single();
        Assert.Equal(("NA-8", "Sobre por Cervicalgia (M542)"), (porCodigo.Sobre.NumeroSobre, porCodigo.Porque));
        Assert.Equal("NA-8", DocumentosPreviosService.PorReglas(l, new[] { "cervicalgia" }).Pedidos[0].Hallazgos.Single().Sobre.NumeroSobre);
        // El código escrito en el documento: el renglón que lo dice.
        var m45 = DocumentosPreviosService.PorReglas(l, new[] { "M45" }).Pedidos[0].Hallazgos.Single();
        Assert.Equal(("NA-9", "Rp. Diagnóstico: ESPONDILITIS ANQUILOSANTE (M45)"), (m45.Sobre.NumeroSobre, m45.Porque));
    }

    [Fact]
    public void Las_notas_de_Zendesk_dicen_lo_que_se_busco_y_quedan_con_la_busqueda()
    {
        var s = new SobrePrevio { NumeroSobre = "NA-5", Enviado = new DateTime(2026, 6, 4) };
        var l = new LecturaPrevia
        {
            Notas = new List<NotaPrevia>
            {
                new(s, "Nota de Auditora", "Auditora", "2026-06-10T15:00:00Z", "Revisado.\nSe devuelve por falta de historia clínica de traumatología"),
                new(s, "Respuesta al cliente", null, "2026-06-12T15:00:00Z", "Por medio de la presente le informamos el pago"),
            },
        };
        var n = DocumentosPreviosService.NotasDe(l, "Historia clínica").Single();
        Assert.Equal(("NA-5", "Nota de Auditora", "Se devuelve por falta de historia clínica de traumatología"), (n.Sobre, n.Tipo, n.Frase));
        Assert.Empty(DocumentosPreviosService.NotasDe(l, "Receta"));

        var b = DocumentosPreviosService.PorReglas(l, new[] { "Historia clínica" });
        var json = DocumentosPreviosService.AgregarGuardada(null, DocumentosPreviosService.ParaGuardar(b, "u", DateTime.UtcNow));
        var vuelta = DocumentosPreviosService.DeGuardada(DocumentosPreviosService.LeerGuardadas(json).Single());
        Assert.Equal("NA-5", vuelta.Pedidos[0].Notas.Single().Sobre);
        Assert.Equal(2, vuelta.NotasLeidas);
    }

    [Fact]
    public void La_busqueda_se_guarda_en_la_nota_del_caso_y_vuelve_igual()
    {
        var b = DocumentosPreviosService.PorReglas(Leidos(), new[] { "Historia clínica de cervicalgia", "Orden o pedido de examen" });
        var g = DocumentosPreviosService.ParaGuardar(b, @"SALUDSA\yvalle", new DateTime(2026, 10, 29, 15, 0, 0, DateTimeKind.Utc));
        var json = DocumentosPreviosService.AgregarGuardada(null, g);
        Assert.Contains("\"usuario\"", json);   // camelCase, como el resto de notas

        var leida = DocumentosPreviosService.LeerGuardadas(json).Single();
        var otra = DocumentosPreviosService.DeGuardada(leida);
        Assert.Equal(b.Revisados, otra.Revisados);
        Assert.Equal(new[] { "Historia clínica de cervicalgia", "Orden o pedido de examen" }, otra.Pedidos.Select(p => p.Texto));
        var h = otra.Pedidos[0].Hallazgos.Single();
        Assert.Equal(("NA-1", true, "mismo"), (h.Sobre.NumeroSobre, h.Coincide, h.Sobre.Grupo));
        Assert.Equal(b.Pedidos[0].Hallazgos[0].Soporte.Posicion, h.Soporte.Posicion);
        Assert.Empty(otra.Pedidos[1].Hallazgos);   // lo que no se encontró también queda: es la base para pedírselo al cliente
    }

    [Fact]
    public void Las_busquedas_guardadas_van_la_mas_nueva_primero_y_con_tope()
    {
        string? json = null;
        for (var i = 0; i < DocumentosPreviosService.MaxBusquedasGuardadas + 5; i++)
            json = DocumentosPreviosService.AgregarGuardada(json, new BusquedaGuardada { FechaUtc = new DateTime(2026, 10, 1).AddHours(i), Pedidos = { new PedidoGuardado { Texto = $"p{i}" } } });
        var l = DocumentosPreviosService.LeerGuardadas(json);
        Assert.Equal(DocumentosPreviosService.MaxBusquedasGuardadas, l.Count);
        Assert.Equal($"p{DocumentosPreviosService.MaxBusquedasGuardadas + 4}", l[0].Pedidos[0].Texto);
        Assert.Empty(DocumentosPreviosService.LeerGuardadas("esto no es json"));   // una nota dañada no rompe el cajón
        Assert.Empty(DocumentosPreviosService.LeerGuardadas(null));
    }

    [Fact]
    public void Un_numero_de_sobre_se_reconoce_en_lo_que_escribe_el_auditor_y_no_se_confunde_con_una_cedula_ni_una_factura()
    {
        // NA-2887273, 10-nov-2026: el auditor escribió esto en «Pregúntale al caso».
        Assert.Equal(new[] { "NA-2995665", "NA-3033834" },
            DocumentosPreviosService.NumerosDeSobreEn(new[] { "Estos documentos están en estos sobres NA-2995665 y NA-3033834" }));
        Assert.Equal(new[] { "NA-2995665" }, DocumentosPreviosService.NumerosDeSobreEn(new[] { "busca en el 2995665", "na 2995665" }));
        Assert.Empty(DocumentosPreviosService.NumerosDeSobreEn(new[] { "cédula 0951746817", "factura 001-001-000000498", "Historia clínica" }));
        // El nombre de un archivo trae el contrato pegado a un guion: ese no es un sobre.
        Assert.Equal(new[] { "NA-2995665" }, DocumentosPreviosService.NumerosDeSobreEn(new[] { "NA-2995665-Sierra-IND-4330699-23.jpg" }));
        // Con «NA» es sin duda un sobre; un número suelto puede ser un contrato.
        Assert.Equal(new[] { "NA-3033834" }, DocumentosPreviosService.NumerosDeSobreEn(new[] { "el NA-3033834 y el contrato 4330699" }, soloConPrefijo: true));
    }

    [Fact]
    public void El_sobre_que_llego_despues_del_caso_se_marca_posterior_y_la_IA_lo_sabe()
    {
        var d = Dos();
        d.Sobres.Insert(0, new SobrePrevio { NumeroSobre = "NA-3033834", Enviado = new DateTime(2026, 11, 3), DiagnosticoCliente = "N182 - INSUFICIENCIA RENAL CRONICA",
                                             Documentos = { new SoportePrevio { Posicion = 1, Extension = "pdf" } } });
        var r = DocumentosPreviosService.ConHistorial(d, null);
        var despues = r.Sobres.Single(s => s.NumeroSobre == "NA-3033834");
        Assert.True(despues.Posterior);
        Assert.Equal(14, despues.Dias);                                     // 14 días DESPUÉS del 20/10 (no 0)
        Assert.False(r.Sobres.Single(s => s.NumeroSobre == "NA-3000002").Posterior);
        Assert.Contains("NA-3033834 del 03/11/2026: 1 soporte · diagnóstico N182 · POSTERIOR a este sobre (14 días después)",
                        DocumentosPreviosService.TextoParaModelo(r));
    }

    [Fact]
    public void El_chat_no_lee_el_sobre_que_nombra_el_auditor_le_dice_como_agregarlo_al_caso()
    {
        var t = DocumentosPreviosService.InstruccionSobresNombrados(new[] { "NA-2995665", "NA-3033834" })!;
        Assert.StartsWith("## El auditor nombró los sobres NA-2995665 y NA-3033834", t);
        Assert.Contains("No tienes sus documentos", t);
        Assert.Contains("no los pongas en «citas»", t);
        Assert.Contains("«Previos»", t);
        Assert.Contains("«Agregar al caso»", t);
        Assert.Contains("«Regenerar dictamen»", t);
        Assert.StartsWith("## El auditor nombró el sobre NA-2995665\n", DocumentosPreviosService.InstruccionSobresNombrados(new[] { "NA-2995665" }));
        Assert.Null(DocumentosPreviosService.InstruccionSobresNombrados(Array.Empty<string>()));
    }

    [Fact]
    public void El_sobre_buscado_por_su_numero_dice_si_es_del_paciente_aunque_MFiles_no_devuelva_sus_documentos()
    {
        // NA-2347252, 10-nov-2026: es del paciente (06/06/2025) pero M-Files no lo tiene; la pantalla decía «no está en sus reembolsos».
        var d = new DocumentosPrevios
        {
            Referencia = new DateTime(2026, 7, 28),
            Sobres = { new SobrePrevio { NumeroSobre = "NA-2347252", Enviado = new DateTime(2025, 6, 6) },
                       new SobrePrevio { NumeroSobre = "NA-3033834", Enviado = new DateTime(2026, 11, 3), Posterior = true, Dias = 98 } },
        };
        var b = new BusquedaPrevia { Pedidos = { new PedidoPrevio { Texto = "NA-2347252" }, new PedidoPrevio { Texto = "NA-1234567" },
                                                 new PedidoPrevio { Texto = "4330699" }, new PedidoPrevio { Texto = "Receta" } } };
        DocumentosPreviosService.MarcarSobresNombrados(b, d, new[] { "NA-1234567", "NA-4330699" });
        Assert.Equal("NA-2347252", b.Pedidos[0].Sobre!.Numero);
        Assert.False(b.Pedidos[0].Sobre!.Posterior);
        Assert.True(b.Pedidos[1].SobreAjeno);                     // con «NA-»: no es un sobre suyo
        Assert.False(b.Pedidos[2].SobreAjeno);                    // un número suelto puede ser un contrato: no se afirma nada
        Assert.Null(b.Pedidos[3].Sobre);

        // Guardada y vuelta a leer: lo mismo, y el hallazgo de un sobre posterior sigue siéndolo («llegó … después», no «vigente»).
        b.Pedidos[3].Hallazgos.Add(new HallazgoPrevio { Sobre = d.Sobres[1], Soporte = new SoportePrevio { Posicion = 1, Extension = "jpg" }, Tipo = "Receta" });
        var g = DocumentosPreviosService.DeGuardada(DocumentosPreviosService.LeerGuardadas(
            DocumentosPreviosService.AgregarGuardada(null, DocumentosPreviosService.ParaGuardar(b, "yvalle", DateTime.UtcNow)))[0]);
        Assert.Equal("NA-2347252", g.Pedidos[0].Sobre!.Numero);
        Assert.True(g.Pedidos[1].SobreAjeno);
        Assert.True(g.Pedidos[3].Hallazgos[0].Sobre.Posterior);
    }

    // NA-3063515 (30-nov-2026): «alto costo» no lo escribe ningún documento, pero 3 notas de Zendesk sí. Antes decía «No está en
    // sus reembolsos» y «0 de 1 con algo»; ahora cuenta como encontrado y trae los documentos de esos sobres como «pueden servir».
    [Fact]
    public void Lo_que_solo_dice_Zendesk_trae_los_documentos_de_ese_sobre()
    {
        var conNota = new SobrePrevio { NumeroSobre = "NA-3011569", Enviado = new DateTime(2026, 10, 19) };
        var otro = new SobrePrevio { NumeroSobre = "NA-2900001", Enviado = new DateTime(2026, 8, 1) };
        var l = new LecturaPrevia
        {
            Candidatos =
            {
                new CandidatoPrevio("D1", conNota, new SoportePrevio { Posicion = 1, Extension = "pdf", EsFactura = true }, "Documento", "FACTURA LUPRON"),
                new CandidatoPrevio("D2", conNota, new SoportePrevio { Posicion = 2, Extension = "pdf" }, "Receta", "Rp. Lupron Depot 11,25 mg"),
                new CandidatoPrevio("D3", otro, new SoportePrevio { Posicion = 1, Extension = "pdf" }, "Receta", "Paracetamol 500 mg"),
            },
            Notas = { new NotaPrevia(conNota, "Nota de un analista", null, "2026-10-27T22:44:43Z", "medicina de alto costo\nLUPRON DEPOT") },
        };
        var p = DocumentosPreviosService.PorReglas(l, new[] { "alto costo" }).Pedidos[0];
        Assert.True(p.ConAlgo);
        var h = Assert.Single(p.Hallazgos);                                     // sin la factura y sin el sobre que Zendesk no nombra
        Assert.Equal(("NA-3011569", 2, false, true), (h.Sobre.NumeroSobre, h.Soporte.Posicion, h.Coincide, h.PorZendesk));
        Assert.Equal("Zendesk de este sobre: «medicina de alto costo»", h.Porque);

        var g = DocumentosPreviosService.DeGuardada(DocumentosPreviosService.ParaGuardar(new BusquedaPrevia { Pedidos = { p } }, "x", DateTime.UtcNow));
        Assert.True(g.Pedidos[0].Hallazgos[0].PorZendesk);

        var nada = DocumentosPreviosService.PorReglas(new LecturaPrevia { Candidatos = { l.Candidatos[2] } }, new[] { "alto costo" }).Pedidos[0];
        Assert.False(nada.ConAlgo);
    }
}
