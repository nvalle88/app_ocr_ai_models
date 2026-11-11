using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Auditoria;
using app_ocr_ai_models.Services.Calidad;
using app_ocr_ai_models.Services.Documents;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Carta al cliente: cuándo se ofrece, qué resolución comunica, cómo se lee lo que devuelve el modelo, qué citas están de
// verdad en los documentos y qué reglas fijas de la instrucción de Auditoría Médica se comprueban sin leer la carta. Los
// textos son del caso didáctico del informe de Auditoría Médica (19-oct-2026), no de un paciente.
// =============================================================================
public class CartaClienteTests
{
    private static RevisionDictamen Rev(string usuario, string veredicto, DateTime cuando, bool supervisor = false) =>
        new() { Usuario = usuario, Nombre = usuario.ToUpperInvariant(), Veredicto = veredicto, FechaHora = cuando, EsSupervisor = supervisor };

    private static PaginaDoc Hoja(int doc, int pagina, string texto) =>
        new() { DataFileId = doc, Nombre = $"NA-123456-{doc}.pdf", Pagina = pagina, Norm = " " + CitasDocumentoService.Norm(texto) + " " };

    // Desde el 11-nov-2026 la carta sale siempre, y las casillas «Qué comunica la carta» vienen marcadas con lo que dice la
    // resolución que manda. En 331 casos de Nexus, lo que el auditor comunicó coincidió con el dictamen en uno de cada tres:
    // por eso se ven siempre y se pueden cambiar.
    [Theory]
    [InlineData("Negado", false, "N")]
    [InlineData("negado", true, "N")]
    [InlineData("Pago parcial", true, "P,N")]
    [InlineData("Pago parcial", false, "P")]   // solo el porcentaje, el deducible o el copago: la carta explica lo pagado
    [InlineData("Aprobado", false, "P")]
    [InlineData("Devolución para solicitar documentación", false, "D")]
    [InlineData("Escalar", true, "D")]          // no decide: lo más frecuente en los escalados
    [InlineData(null, false, "D")]
    public void Las_casillas_vienen_marcadas_con_lo_que_dice_la_resolucion(string? veredicto, bool niegaUnaParte, string codigo) =>
        Assert.Equal(codigo, CartaCliente.Sugerida(veredicto, niegaUnaParte).Codigo);

    [Theory]
    [InlineData("Negado", false, true)]
    [InlineData("Pago parcial", true, true)]
    [InlineData("Pago parcial", false, false)]
    [InlineData("Aprobado", false, false)]
    [InlineData("Devolución para solicitar documentación", false, false)]
    [InlineData("Escalar", false, false)]
    public void El_dictamen_niega_algo_si_es_una_negativa_o_un_pago_parcial_que_niega_una_parte(string veredicto, bool niegaUnaParte, bool niega) =>
        Assert.Equal(niega, CartaCliente.DictamenNiega(veredicto, niegaUnaParte));

    [Theory]
    [InlineData(true, null, null, "No aplica", "Pertinente", true)]
    [InlineData(null, true, null, null, null, true)]
    [InlineData(null, null, false, null, null, true)]
    [InlineData(null, null, true, "Consecuencia directa: M232", "Pertinente", true)]
    [InlineData(null, null, true, "Factor de riesgo", null, true)]
    // NA-3005511: nada negado por el contrato, pero un medicamento sin sustento y la nutrición sobre el tope.
    [InlineData(false, false, true, "No aplica", "Pertinente parcialmente", true)]
    [InlineData(false, false, true, "No aplica", "No determinable con la documentación actual", true)]
    [InlineData(false, false, true, "No aplica", "Pertinente", false)]   // solo porcentaje, deducible o nivel
    [InlineData(false, false, true, "No aplica", "pertinente.", false)]
    [InlineData(null, null, null, "Sin nexo con preexistencias", null, false)]
    [InlineData(null, null, null, "", "", false)]
    public void Un_pago_parcial_niega_una_parte_por_el_contrato_o_por_la_pertinencia(bool? exclusion, bool? carencia, bool? incluido, string? nexo,
                                                                                 string? pertinencia, bool niega) =>
        Assert.Equal(niega, CartaCliente.NiegaUnaParte(exclusion, carencia, incluido, nexo, pertinencia));

    // «Escalar» no decide: antes la tarjeta no aparecía (53 de 303 dictámenes desde el 1-oct-2026, NA-3001118). Ahora aparece
    // y el auditor marca qué comunica la carta. Son tres cosas que se pueden dar juntas, como en las macros de Zendesk: en 143
    // comunicaciones de casos de Nexus, 16 mezclaban decisiones (pagar una parte y negar otra, negar y pedir documentos…).
    [Theory]
    [InlineData("D", false, false, true, "Devolución para solicitar documentación", false)]
    [InlineData("N", false, true, false, "Negado", false)]
    [InlineData("P,N", true, true, false, "Pago parcial", false)]
    [InlineData("P", true, false, false, "Aprobado", true)]   // solo pagar: la liquidación, con su propia frase
    // Varias juntas: si faltan documentos manda la devolución, y la decisión se le dice al modelo con su propia frase.
    [InlineData("P,D", true, false, true, "Devolución para solicitar documentación", true)]
    [InlineData("N,D", false, true, true, "Devolución para solicitar documentación", true)]
    [InlineData("P,N,D", true, true, true, "Devolución para solicitar documentación", true)]
    [InlineData(" d , p ", null, null, null, null, false)]   // solo se aceptan los códigos exactos
    // Una versión guardada antes de las casillas trae el nombre de la resolución.
    [InlineData("Negado", false, true, false, "Negado", false)]
    [InlineData("pago parcial", true, true, false, "Pago parcial", false)]
    [InlineData("Devolución para solicitar documentación", false, false, true, "Devolución para solicitar documentación", false)]
    [InlineData("Aprobado", true, false, false, "Aprobado", true)]
    [InlineData("Escalar", null, null, null, null, false)]
    [InlineData("", null, null, null, null, false)]
    [InlineData(null, null, null, null, null, false)]
    public void Lo_que_comunica_la_carta_de_un_caso_escalado_se_lee_y_puede_combinar_varias_cosas(string? texto, bool? paga, bool? niega, bool? documentos,
                                                                                                  string? resolucion, bool combinada)
    {
        var c = Comunica.Leer(texto);
        if (paga == null) { Assert.Null(c); return; }
        Assert.Equal(new Comunica(paga.Value, niega!.Value, documentos!.Value), c);
        Assert.True(c!.Value.LlevaCarta);
        Assert.Equal(resolucion, c.Value.Resolucion);
        Assert.Equal(combinada, c.Value.Decision != null);
        Assert.Equal(c, Comunica.Leer(c.Value.Codigo));   // el código va y vuelve
    }

    [Fact]
    public void Cada_combinacion_le_dice_al_modelo_con_que_arranca_la_carta()
    {
        Assert.Contains("fue liquidada parcialmente", new Comunica(true, false, true).Decision);
        Assert.Contains("No es una negativa", new Comunica(true, false, true).Decision);
        Assert.Contains("no pudo ser liquidada", new Comunica(false, true, true).Decision);
        Assert.Contains("fue liquidada parcialmente", new Comunica(true, true, true).Decision);
        Assert.Contains("no tiene cobertura", new Comunica(true, true, true).Decision);
        // Solo pagar también lleva carta: la de la liquidación (M13a), que no es una negativa.
        Assert.True(new Comunica(true, false, false).LlevaCarta);
        Assert.Contains("ha sido liquidada de acuerdo con las condiciones de cobertura de su plan", new Comunica(true, false, false).Decision);
        Assert.Contains("No es una negativa", new Comunica(true, false, false).Decision);
        Assert.False(new Comunica(false, false, false).LlevaCarta);
    }

    // Viene marcado lo más probable, medido en los dictámenes escalados (12 de 20 fueron devoluciones): lo que nombra el Bloque
    // para redactor acertaba menos y ya no decide.
    [Fact]
    public void En_un_caso_escalado_viene_marcado_lo_mas_probable_pedir_documentos()
    {
        Assert.True(CartaCliente.Escala("Escalar"));
        Assert.True(CartaCliente.Escala("escalar"));
        Assert.False(CartaCliente.Escala("Pago parcial"));
        Assert.False(CartaCliente.Escala(null));
        Assert.Equal(new Comunica(false, false, true), CartaCliente.MasProbableAlEscalar());
        Assert.Null(CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", false, CartaCliente.MasProbableAlEscalar().Codigo).Error);
    }

    [Fact]
    public void Al_redactar_un_caso_escalado_manda_lo_que_marco_el_auditor_y_se_comprueba()
    {
        // Escalado: sin marcar no se redacta; un caso escalado no tiene resolución de dónde sacar las casillas.
        Assert.Contains("escala el caso", CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", true, null).Error);
        Assert.NotNull(CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", true, "  ").Error);
        // Solo que se pagó: la carta de la liquidación.
        var pago = CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", true, "P");
        Assert.Null(pago.Error);
        Assert.Equal("Aprobado", pago.Veredicto);
        Assert.Contains("Liquidación", pago.Decision);
        // Negar algo que el dictamen no niega necesita que el auditor diga qué y por qué.
        Assert.Contains("Nota para la carta", CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", false, "N").Error);
        Assert.Contains("Nota para la carta", CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", false, "P,N,D", "  ").Error);
        Assert.Null(CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", false, "N", "No cubre la cirugía estética.").Error);
        Assert.Null(CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", false, "D").Error);   // pedir documentos no necesita nota

        // Marcado y válido: la carta comunica lo del auditor, y dice de dónde venía el escalamiento.
        Assert.Equal(("Pago parcial", "la decisión del auditor (el dictamen escalaba el caso)", (string?)null, (string?)null),
                     CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", true, "P,N"));
        Assert.Equal(("Negado", "la decisión del auditor (la revisión de SUP escalaba el caso)", (string?)null, (string?)null),
                     CartaCliente.ResolucionParaRedactar("Escalar", "la revisión de SUP", true, "N"));
        var (veredicto, _, error, decision) = CartaCliente.ResolucionParaRedactar("Escalar", "el dictamen", true, "N,D");
        Assert.Null(error);
        Assert.Equal(CartaCliente.Devolucion, veredicto);
        Assert.Contains("no pudo ser liquidada", decision);

        // Sin escalar, igual que antes si se deja lo que viene marcado (o si la pantalla no manda casillas)...
        Assert.Equal(("Negado", "el dictamen", (string?)null, (string?)null), CartaCliente.ResolucionParaRedactar("Negado", "el dictamen", false, "N"));
        Assert.Equal(("Negado", "el dictamen", (string?)null, (string?)null), CartaCliente.ResolucionParaRedactar("Negado", "el dictamen", false, null));
        Assert.Equal(("Pago parcial", "tu revisión", (string?)null, (string?)null), CartaCliente.ResolucionParaRedactar("Pago parcial", "tu revisión", true, "P,N"));
        Assert.Equal((CartaCliente.Devolucion, "el dictamen", (string?)null, (string?)null), CartaCliente.ResolucionParaRedactar(CartaCliente.Devolucion, "el dictamen", false, "D"));
        // ...y ahora también un pago parcial que no niega nada o una aprobación: la carta de la liquidación.
        var parcial = CartaCliente.ResolucionParaRedactar("Pago parcial", "el dictamen", false, "P");
        Assert.Equal(("Pago parcial", "el dictamen", (string?)null), (parcial.Veredicto, parcial.Fuente, parcial.Error));
        Assert.Contains("ha sido liquidada", parcial.Decision);
        Assert.Equal("Aprobado", CartaCliente.ResolucionParaRedactar("Aprobado", "tu revisión", false, null).Veredicto);
        // Lo que el auditor cambia manda, y la carta dice de dónde venía.
        var cambiada = CartaCliente.ResolucionParaRedactar("Negado", "el dictamen", false, "P,N,D");
        Assert.Equal((CartaCliente.Devolucion, "la decisión del auditor (el dictamen decía «Negado»)", (string?)null), (cambiada.Veredicto, cambiada.Fuente, cambiada.Error));
        Assert.Contains("liquidada parcialmente", cambiada.Decision);
        Assert.Equal("Negado", CartaCliente.ResolucionParaRedactar("Aprobado", "tu revisión", true, "N").Veredicto);
        // Negar lo que el dictamen no niega sigue pidiendo la nota.
        Assert.Contains("Nota para la carta", CartaCliente.ResolucionParaRedactar("Pago parcial", "el dictamen", false, "N").Error);
        Assert.Contains("Nota para la carta", CartaCliente.ResolucionParaRedactar("Aprobado", "el dictamen", false, "P,N").Error);
        Assert.Null(CartaCliente.ResolucionParaRedactar("Aprobado", "el dictamen", false, "P,N", "La consulta nutricional está excluida.").Error);
    }

    [Fact]
    public void Manda_mi_revision_luego_la_del_supervisor_y_al_final_el_dictamen()
    {
        var t = new DateTime(2026, 10, 21, 10, 0, 0);
        var otra = Rev("ana", "Aprobado", t);
        var sup = Rev("sup", "Negado", t.AddHours(-1), supervisor: true);
        var mia = Rev("yvalle", "Pago parcial", t.AddHours(-2));

        Assert.Equal(("Pago parcial", "tu revisión"), CartaCliente.ResolucionEfectiva("Aprobado", mia, new[] { otra, sup, mia }));
        // Sin la mía: el supervisor aunque haya revisado antes que otro.
        Assert.Equal(("Negado", "la revisión de SUP"), CartaCliente.ResolucionEfectiva("Aprobado", null, new[] { otra, sup }));
        Assert.Equal(("Aprobado", "la revisión de ANA"), CartaCliente.ResolucionEfectiva("Negado", null, new[] { otra }));
        Assert.Equal(("Negado", "el dictamen"), CartaCliente.ResolucionEfectiva("Negado", null, null));
    }

    [Fact]
    public void Lee_el_json_del_modelo_aunque_venga_entre_vallas_y_deja_fuera_lo_vacio()
    {
        var texto = "```json\n{\"correcciones\":[{\"antes\":\"VEris\",\"despues\":\"Veris\",\"porque\":\"nombre propio\"},{\"antes\":\"\",\"despues\":\"\"}]," +
                    "\"preguntas\":[{\"pregunta\":\"¿Estimado o Estimada?\",\"porque\":\"el saludo\",\"opciones\":[\"Estimado\",\"Estimada\",\"\"]},{\"pregunta\":\" \"}]," +
                    "\"avisos\":[\"No encontré un patrón exacto\",\"\"],\"carta\":\"Estimada María:\\r\\n\\r\\nPor medio de la presente…   \"}\n```";
        var r = CartaCliente.Parsear(texto);
        Assert.False(r.SinFormato);
        Assert.Single(r.Correcciones);
        Assert.Equal("Veris", r.Correcciones[0].Despues);
        var p = Assert.Single(r.Preguntas);
        Assert.Equal(new[] { "Estimado", "Estimada" }, p.Opciones);
        Assert.Single(r.Avisos);
        Assert.Equal("Estimada María:\n\nPor medio de la presente…", r.Carta);
    }

    [Fact]
    public void Si_el_json_se_corta_rescata_la_carta_y_lo_avisa()
    {
        var r = CartaCliente.Parsear("{\"correcciones\":[],\"preguntas\":[],\"avisos\":[],\"carta\":\"Estimada María:\\n\\nLos gastos presentados corresponden a su hosp");
        Assert.True(r.SinFormato);
        Assert.StartsWith("Estimada María:\n\nLos gastos", r.Carta);
        Assert.Contains(r.Avisos, a => a.Contains("se cortó"));
    }

    [Fact]
    public void Sin_json_la_carta_es_el_texto_y_se_avisa()
    {
        var r = CartaCliente.Parsear("Estimada María:\n\nPor medio de la presente, lamentamos comunicarle…");
        Assert.True(r.SinFormato);
        Assert.StartsWith("Estimada María:", r.Carta);
        Assert.NotEmpty(r.Avisos);
    }

    [Fact]
    public void Una_cita_vale_si_esta_literal_en_una_hoja_sin_importar_tildes_ni_mayusculas()
    {
        var hojas = new[]
        {
            Hoja(10, 3, "ANTECEDENTES PERSONALES: Hipertensión desde hace 5 años, en tratamiento."),
            Hoja(11, 7, "Diagnóstico: INFARTO CEREBRAL ISQUÉMICO. Plan: ..."),
        };
        var carta = "El 1 de noviembre de 2022, el médico registró \"hipertension desde hace 5 años\". " +
                    "Luego registra “infarto cerebral isquémico” y «lesión isquémica aguda».";
        var citas = CartaCliente.VerificarCitas(carta, hojas);
        Assert.Equal(3, citas.Count);
        Assert.True(citas[0].Encontrada);
        Assert.Equal((10, 3), (citas[0].DataFileId!.Value, citas[0].Pagina!.Value));
        Assert.Equal("\"hipertension desde hace 5 años\"", citas[0].Crudo);
        Assert.True(citas[1].Encontrada);
        Assert.Equal(7, citas[1].Pagina);
        Assert.False(citas[2].Encontrada);   // no está en ningún documento: se avisa
    }

    [Fact]
    public void Una_cita_con_puntos_suspensivos_vale_si_todos_sus_trozos_estan_en_la_misma_hoja()
    {
        var hojas = new[] { Hoja(1, 1, "Paciente con diabetes mellitus de 3 meses de evolución, controlada con dieta."), Hoja(1, 2, "controlada con dieta") };
        Assert.True(CartaCliente.VerificarCitas("registra \"diabetes mellitus… controlada con dieta\"", hojas)[0].Encontrada);
        // Un trozo en otra hoja no hace literal la cita.
        var otra = new[] { Hoja(1, 1, "Paciente con diabetes mellitus de 3 meses"), Hoja(1, 2, "controlada con dieta") };
        Assert.False(CartaCliente.VerificarCitas("registra \"diabetes mellitus… controlada con dieta\"", otra)[0].Encontrada);
        // Solo una palabra suelta dentro de otra no cuenta: se busca por palabra entera.
        Assert.False(CartaCliente.VerificarCitas("\"tension\"", new[] { Hoja(1, 1, "hipertension") })[0].Encontrada);
    }

    private const string Cierre = "Para cualquier consulta adicional, estamos para servirle a través de nuestros canales de atención:\n📱 WhatsApp: 099 037 6254\n📞 PBX: 602 0920";

    [Fact]
    public void Una_carta_que_cumple_las_reglas_fijas_no_tiene_avisos()
    {
        var carta = "Estimada María Alejandra Gómez López:\n\nPor medio de la presente, lamentamos comunicarle que su solicitud de reembolso NA-123456 ha sido negada.\n\n" +
                    "El 1 de noviembre de 2022, durante una consulta médica en Veris, el médico registró \"hipertensión desde hace 5 años\".\n\n" +
                    "De acuerdo con la cláusula de Preexistencias de su contrato…\n\n" + Cierre + "\n\nAtentamente,\nNéstor Valle\nAuditoría Médica – Reembolsos\nSaludsa";
        Assert.Empty(CartaCliente.RevisarReglas(carta));
    }

    [Fact]
    public void Avisa_lo_que_la_instruccion_no_permite()
    {
        var carta = "Estimada, María:\n\nEl 01/02/2026 se procesó su solicitud con el diagnóstico I10 por USD 120,50. Esto demuestra un error. Según la cláusula de Prexistencias… [XX]";
        var avisos = CartaCliente.RevisarReglas(carta);
        Assert.Contains(avisos, a => a.Contains("sin coma"));
        Assert.Contains(avisos, a => a.Contains("01/02/2026"));
        Assert.Contains(avisos, a => a.Contains("I10"));
        Assert.Contains(avisos, a => a.Contains("monto"));
        Assert.Contains(avisos, a => a.Contains("«error»"));
        Assert.Contains(avisos, a => a.Contains("esto demuestra"));
        Assert.Contains(avisos, a => a.Contains("Preexistencias"));
        Assert.Contains(avisos, a => a.Contains("canales"));
        Assert.Contains(avisos, a => a.Contains("[XX]"));
    }

    // 11-nov-2026: en las pruebas de la carta, el modelo dejó dos veces un hueco con lo que faltaba decidir adentro
    // («[XX: una vez confirmado…]», «[XX — los documentos…]»), y el aviso solo buscaba «[XX]» exacto.
    [Theory]
    [InlineData("necesitamos [XX: nombrar cada documento que debe aportar el cliente].")]
    [InlineData("necesitamos [XX — los documentos que debe aportar el cliente].")]
    [InlineData("necesitamos [ xx ].")]
    public void Avisa_un_hueco_aunque_traiga_texto_adentro(string cuerpo) =>
        Assert.Contains(CartaCliente.RevisarReglas("Estimado Juan Pérez:\n\n" + cuerpo + "\n\n" + Cierre), a => a.Contains("[XX]"));

    [Fact]
    public void Los_canales_y_el_numero_de_solicitud_no_se_toman_por_montos_ni_codigos()
    {
        var carta = "Estimado Juan Pérez:\n\nSu solicitud NA-2868457 y su contrato anterior N.° 4036933.\n\n" + Cierre;
        Assert.Empty(CartaCliente.RevisarReglas(carta));
    }

    [Fact]
    public void Las_versiones_se_numeran_y_se_marca_la_copiada()
    {
        var versiones = CartaCliente.Leer(null);
        CartaCliente.Agregar(versiones, new CartaVersion { Carta = "uno" });
        var json = CartaCliente.Agregar(versiones, new CartaVersion { Carta = "dos" });
        var leidas = CartaCliente.Leer(json);
        Assert.Equal(new[] { 1, 2 }, leidas.Select(v => v.Numero));
        var cuando = new DateTime(2026, 10, 21, 15, 43, 0, DateTimeKind.Utc);
        Assert.True(CartaCliente.MarcarCopiada(leidas, 2, cuando));
        Assert.Equal(cuando, leidas[1].Copiada);
        Assert.False(CartaCliente.MarcarCopiada(leidas, 9, cuando));
        Assert.Empty(CartaCliente.Leer("{no es json"));
    }

    [Fact]
    public void La_marca_del_dictamen_viaja_como_texto_para_no_perder_cifras_en_el_navegador()
    {
        var ticks = new DateTime(2026, 10, 20, 19, 8, 41, 123, DateTimeKind.Utc).Ticks + 4567;   // 18 cifras
        var json = CartaCliente.Agregar(new List<CartaVersion>(), new CartaVersion { DictamenTicks = ticks });
        Assert.Contains($"\"DictamenTicks\":\"{ticks}\"", json);
        Assert.Equal(ticks, CartaCliente.Leer(json)[0].DictamenTicks);
        Assert.Equal(ticks, CartaCliente.Leer($"[{{\"DictamenTicks\":{ticks}}}]")[0].DictamenTicks);   // también como número
    }

    [Fact]
    public void El_mensaje_lleva_lo_que_eligio_el_auditor_sus_respuestas_y_la_carta_anterior()
    {
        var e = new EntradaCarta("NA-123456", "Pago parcial", "tu revisión", CartaCliente.Revision, "Néstor Valle", CartaCliente.AreaPorDefecto, null,
            new[] { new RespuestaAuditor { Pregunta = "¿Estimado o Estimada?", Respuesta = "Estimada" }, new RespuestaAuditor { Pregunta = "¿Otra?", Respuesta = " " } },
            new CartaVersion { Numero = 2, Carta = "Estimada María:\n\nTexto anterior." },
            "- Titular: X", "{\"recomendacion\":{}}", null, null, "- 06/03/2024 · Veris · laboratorio · dx E282", null, null, null, null,
            "## Documentos del sobre\n### a.pdf — pág. 1\ntexto");
        var m = CartaCliente.ArmarMensaje(e);
        Assert.Contains("Respuesta a una solicitud de revisión", m);
        Assert.Contains("Cobertura parcial (Pago parcial) — la resolución sale de tu revisión", m);
        Assert.Contains("Número de solicitud de reembolso: NA-123456", m);
        Assert.Contains("(sin nota)", m);
        Assert.Contains("¿Estimado o Estimada? → Estimada", m);
        Assert.DoesNotContain("¿Otra?", m);   // sin respuesta no se manda
        Assert.Contains("Carta anterior (versión 2)", m);
        Assert.DoesNotContain("## Revisión del auditor", m);   // sección vacía: no va
        Assert.Contains("## Antecedentes en Armonix", m);
        Assert.EndsWith("texto", m.TrimEnd());
        Assert.DoesNotContain("recomendaba escalar", m);

        // El dictamen que lee el modelo dice «Escalar»: se le dice que comunique la decisión del auditor, sin el escalamiento.
        var escalado = CartaCliente.ArmarMensaje(e with { Resolucion = "Negado", FuenteResolucion = "la decisión del auditor (el dictamen escalaba el caso)", DictamenEscalaba = true });
        Assert.Contains("Negativa total (Negado) — la resolución sale de la decisión del auditor (el dictamen escalaba el caso)", escalado);
        Assert.Contains("El dictamen recomendaba escalar el caso y el auditor ya lo resolvió", escalado);
        Assert.Contains("No menciones el escalamiento", escalado);

        // Varias cosas juntas: al modelo le llega la frase de la combinación, no el nombre de una sola resolución.
        var combinada = CartaCliente.ArmarMensaje(e with { Resolucion = CartaCliente.Devolucion, FuenteResolucion = "la decisión del auditor (el dictamen escalaba el caso)",
                                                          DictamenEscalaba = true, Decision = new Comunica(false, true, true).Decision });
        Assert.Contains("- Decisión a comunicar: Negativa de una parte y documentos pendientes para el resto.", combinada);
        Assert.DoesNotContain("no es una negativa)", combinada);
    }

    [Fact]
    public void Los_contratos_dicen_cual_es_el_del_caso_y_el_hueco_sin_cobertura()
    {
        static ContratoDePersona C(int numero, DateTime inicio, int estado = 1) =>
            new("01", "IND", "Individual", numero, "STAR15LITE-70", 32, "Star15lite-70", estado, null, inicio, null, null, null,
                1, null, null, false, 100, "TITULAR", 1, "Titular", 1, inicio, null);
        var r = new RecorridoContratos
        {
            Filas =
            {
                new FilaRecorrido { C = C(4036933, new DateTime(2021, 7, 28), estado: 2), EsTitular = true, Desde = new DateTime(2021, 7, 28), Hasta = new DateTime(2024, 8, 28) },
                new FilaRecorrido { C = C(5100200, new DateTime(2026, 4, 25)), EsTitular = true, Desde = new DateTime(2026, 4, 25), Abierto = true, EsDelCaso = true },
            },
            Referencia = new DateTime(2026, 7, 13), ReferenciaEsAtencion = true,
            SinInterrupcionDesde = new DateTime(2026, 4, 25),
            UltimoHueco = (new DateTime(2024, 8, 29), new DateTime(2026, 4, 24)),
        };
        var t = CartaCliente.TextoContratos(r)!;
        var lineas = t.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("5100200", lineas[0]);   // el más reciente primero
        Assert.Contains("ES EL CONTRATO DEL CASO", lineas[0]);
        Assert.Contains("4036933", lineas[1]);
        Assert.Contains("hasta el 28/08/2024", lineas[1]);
        Assert.Contains("sin interrupción desde el 25/04/2026 hasta el día de la atención (13/07/2026)", t);
        Assert.Contains("del 29/08/2024 al 24/04/2026", t);
        Assert.Null(CartaCliente.TextoContratos(null));
    }

    [Fact]
    public void Los_antecedentes_van_por_contrato_y_en_orden_de_fecha_sin_montos()
    {
        // Como NA-2868457 (21-oct-2026): reclamos con E28 del contrato anterior 4036933; el contrato del caso es el 4524191.
        static app_ocr_ai_models.Services.Sobres.ReclamoAntecedente R(int contrato, string fecha, string? sobre, string prestador, string concepto, params string[] dx) =>
            new(1, "IND", contrato, 1, 0, sobre, DateTime.Parse(fecha), dx.ToList(), prestador, concepto);
        var lista = new[]
        {
            R(4036933, "2024-03-12", "NA-1826476", "Farmacias Y Comisariatos De Medicinas S.A. Farcomed", "MEDICINA", "E282"),
            R(4036933, "2024-03-06", "NA-1826459", "VERIS S.A.", "MISCELANEO LABORATORIO", "E282", "E559"),
            R(4036933, "2022-09-17", null, "CENTRO MEDICO AMBULATORIO METROAMBULAT S.A.", "Visita en consultorio", "E282"),
        };
        var t = app_ocr_ai_models.Services.Sobres.HistorialPacienteService.TextoAntecedentes(lista, new[] { "E282", "K75" }, new DateTime(2026, 4, 25), 4524191)!;
        Assert.Contains("categoría E28, K75, anteriores al 25/04/2026", t);
        Assert.Contains("### Contrato IND N.° 4036933: 3 reclamo(s) entre el 17/09/2022 y el 12/03/2024", t);
        Assert.DoesNotContain("(el contrato del caso)", t);
        var lineas = t.Split('\n').Where(l => l.StartsWith("- ")).ToList();
        Assert.StartsWith("- 17/09/2022 · atención en la red · CENTRO MEDICO", lineas[0]);   // el más antiguo primero
        Assert.Contains("reembolso NA-1826459 · VERIS S.A. · MISCELANEO LABORATORIO · dx E282, E559", lineas[1]);
        Assert.DoesNotContain("US$", t);
        Assert.Null(app_ocr_ai_models.Services.Sobres.HistorialPacienteService.TextoAntecedentes(Array.Empty<app_ocr_ai_models.Services.Sobres.ReclamoAntecedente>(), new[] { "E282" }, DateTime.Today, null));
    }

    [Fact]
    public void La_instruccion_de_Auditoria_Medica_va_al_agente_y_el_contrato_de_Nexus_queda_en_el_codigo()
    {
        Assert.StartsWith("# ROL", InstruccionCarta.Auditoria);
        Assert.Contains("# PASO 2 — REVISIÓN DE LO QUE INGRESA EL AUDITOR", InstruccionCarta.Auditoria);
        Assert.Contains("099 037 6254", InstruccionCarta.Auditoria);
        Assert.DoesNotContain("# SALIDA EN NEXUS", InstruccionCarta.Auditoria);
        // Lo que el código lee: el JSON con sus cuatro campos.
        Assert.Contains("# SALIDA EN NEXUS", InstruccionCarta.Nexus);
        foreach (var campo in new[] { "\"correcciones\"", "\"preguntas\"", "\"avisos\"", "\"carta\"" })
            Assert.Contains(campo, InstruccionCarta.Nexus);
        Assert.DoesNotContain("\n        ", InstruccionCarta.Auditoria + InstruccionCarta.Nexus);   // la sangría del literal no llega al modelo
    }

    private static string RaizDelProyecto([System.Runtime.CompilerServices.CallerFilePath] string aqui = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(aqui)!, "..", ".."));

    [Fact]
    public void El_script_del_agente_lleva_la_misma_instruccion_que_el_codigo()
    {
        var sql = File.ReadAllText(Path.Combine(RaizDelProyecto(), "Data", "Migrations", "SQL", "Req047b_PROD_AgenteCartaCliente.sql")).Replace("\r\n", "\n");
        Assert.Contains("N'" + InstruccionCarta.Auditoria.Replace("'", "''") + "'", sql);
        Assert.Contains("'AGENTE_CARTA_CLIENTE'", sql);
    }

    [Fact]
    public void El_aviso_de_formatos_solo_se_apaga_con_los_formatos_de_Auditoria_Medica()
    {
        Assert.False(CartaCliente.TieneFormatos(new[] { ("CARTA_CLIENTE_MOTIVOS", true) }));
        Assert.False(CartaCliente.TieneFormatos(new[] { ("CARTA_FORMATOS_COMPLEJAS", false) }));
        Assert.True(CartaCliente.TieneFormatos(new[] { ("CARTA_CLIENTE_MOTIVOS", true), ("CARTA_FORMATOS_COMPLEJAS", true) }));
    }

    [Fact]
    public void La_devolucion_se_describe_como_devolucion_y_su_cierre_no_es_una_cita()
    {
        Assert.StartsWith("Devolución para solicitar documentación", CartaCliente.NombreDecision("Devolución para solicitar documentación"));
        Assert.Equal("Negativa total (Negado)", CartaCliente.NombreDecision("Negado"));
        Assert.Empty(CartaCliente.VerificarCitas("podrá cargarla desde la App Saludsa, en la sección \"Solicitudes Devueltas\", indicando", new List<PaginaDoc>()));
    }
}
