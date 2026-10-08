using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Calidad;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// REQ-046w — La revisión humana de los dictámenes: versiones que no se pierden al
// regenerar, una revisión por persona y versión, el estado (sin revisar / falta
// supervisor / revisado), qué cuenta como falla de una herramienta y la comparación
// con lo que se liquidó en Armonix.
// =============================================================================
public class CalidadDictamenesTests
{
    private const string DictamenParcial = "{\"recomendacion\":{\"resolucion\":\"Pago parcial\",\"nivelConfianza\":\"Medio\",\"riesgoLegal\":{\"nivel\":\"Bajo\",\"razon\":\"x\"}}}";
    private const string DictamenNegado  = "{\"recomendacion\":{\"resolucion\":\"Negado\",\"nivelConfianza\":\"Alto\",\"riesgoLegal\":{\"nivel\":\"Medio\"}}}";

    private static CalidadDictamenService Servicio(out ApplicationDbContext db)
    {
        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("calidad-" + Guid.NewGuid()).Options);
        return new CalidadDictamenService(db, NullLogger<CalidadDictamenService>.Instance);
    }

    private static List<SeccionRevisada> TodasDeAcuerdo() =>
        CatalogoRevision.Secciones.Select(s => new SeccionRevisada(s.Codigo, true, null, null)).ToList();

    // ── Veredictos ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Pago parcial", "Pago parcial")]
    [InlineData("PAGO PARCIAL", "Pago parcial")]
    [InlineData("Negado", "Negado")]
    [InlineData("Devolución para solicitar documentación", "Devolución para solicitar documentación")]
    [InlineData("Devolucion para solicitar documentacion", "Devolución para solicitar documentación")]
    [InlineData("Escalar", "Escalar")]
    [InlineData("Aprobado", "Aprobado")]
    public void El_veredicto_se_lee_igual_con_otra_mayuscula_o_sin_tilde(string crudo, string canonico) =>
        Assert.Equal(canonico, CatalogoRevision.Canonico(crudo));

    [Fact]
    public void Lee_la_recomendacion_del_json_del_dictamen()
    {
        var (r, c, riesgo) = CalidadDictamenService.LeerRecomendacion(DictamenParcial);
        Assert.Equal("Pago parcial", r);
        Assert.Equal("Medio", c);
        Assert.Equal("Bajo", riesgo);
        Assert.Equal((null, null, null), CalidadDictamenService.LeerRecomendacion("no es json"));
    }

    // ── Estado de la revisión ──────────────────────────────────────────────

    [Fact]
    public void Sin_revisiones_esta_sin_revisar()
    {
        var r = ResumenRevision.Calcular("Pago parcial", "Bajo", new List<(bool, string, DateTime)>());
        Assert.Equal(EstadoRevision.SinRevisar, r.Estado);
    }

    [Fact]
    public void Un_pago_parcial_revisado_por_un_auditor_queda_revisado()
    {
        var r = ResumenRevision.Calcular("Pago parcial", "Bajo", new List<(bool, string, DateTime)> { (false, "Pago parcial", DateTime.UtcNow) });
        Assert.Equal(EstadoRevision.Cerrado, r.Estado);
        Assert.Equal(0, r.Discrepan);
    }

    [Fact]
    public void Un_negado_espera_al_supervisor_aunque_el_auditor_este_de_acuerdo()
    {
        var r = ResumenRevision.Calcular("Negado", "Bajo", new List<(bool, string, DateTime)> { (false, "Negado", DateTime.UtcNow) });
        Assert.Equal(EstadoRevision.FaltaSupervisor, r.Estado);
        var conSup = ResumenRevision.Calcular("Negado", "Bajo", new List<(bool, string, DateTime)>
            { (false, "Negado", DateTime.UtcNow.AddMinutes(-5)), (true, "Pago parcial", DateTime.UtcNow) });
        Assert.Equal(EstadoRevision.Cerrado, conSup.Estado);
        Assert.Equal("Pago parcial", conSup.VeredictoFinal);   // manda el supervisor
    }

    [Fact]
    public void Riesgo_legal_alto_o_un_revisor_que_niega_piden_supervisor()
    {
        Assert.Equal(EstadoRevision.FaltaSupervisor, ResumenRevision.Calcular("Pago parcial", "Alto",
            new List<(bool, string, DateTime)> { (false, "Pago parcial", DateTime.UtcNow) }).Estado);
        var r = ResumenRevision.Calcular("Pago parcial", "Bajo", new List<(bool, string, DateTime)> { (false, "Negado", DateTime.UtcNow) });
        Assert.Equal(EstadoRevision.FaltaSupervisor, r.Estado);
        Assert.Equal(1, r.Discrepan);
    }

    // ── Fallas de herramientas (respuestas reales de producción, 5-oct-2026) ──

    [Theory]
    [InlineData("{\"error\":\"InvalidOperationException\",\"message\":\"[T5 Sql] La cadena de conexión 'ConnectionStrings:SaludProcedimientos' no está configurada.\"}", true)]
    [InlineData("{\"error\":\"SqlException\",\"message\":\"Execution Timeout Expired.\"}", true)]
    [InlineData("{\"Estado\":\"Error\",\"Datos\":null,\"Mensajes\":[\"No existen resultados de búsqueda.\"]}", false)]
    [InlineData("{\"Estado\":\"Error\",\"Datos\":null,\"Mensajes\":[\"No existen datos de: contratos\"]}", false)]
    [InlineData("{\"Estado\":\"Error\",\"Datos\":null,\"Mensajes\":[\"Error interno del servicio\"]}", true)]
    [InlineData("", true)]
    public void Solo_cuenta_como_falla_lo_tecnico_no_el_no_hay_datos(string respuesta, bool esFalla) =>
        Assert.Equal(esFalla, FallasHerramientas.EsFallaTecnica(true, respuesta));

    [Fact]
    public void Las_herramientas_se_nombran_en_palabras_del_auditor()
    {
        Assert.Equal("el convenio del prestador (por RUC)", FallasHerramientas.Nombre("resolver_convenio_por_ruc"));
        Assert.Equal("el anexo del plan", FallasHerramientas.Nombre("anexo_coberturas"));
    }

    // ── Comparación con Armonix ────────────────────────────────────────────

    [Theory]
    [InlineData(100, 0, 0, "Negado")]
    [InlineData(100, 100, 100, "Aprobado")]
    [InlineData(100, 100, 98.5, "Aprobado")]
    [InlineData(100, 100, 60, "Pago parcial")]          // reconocido entero, pagado con copago
    [InlineData(52, 52, 38.72, "Pago parcial")]         // NA-2981657, medido en producción
    [InlineData(100, 100, 0, "Aprobado")]               // aprobado en cola de pago: cuenta lo reconocido
    [InlineData(100, 40, 0, "Pago parcial")]
    public void Lo_que_recibe_el_afiliado_frente_a_lo_presentado(double presentado, double reconocido, double pagado, string esperado) =>
        Assert.Equal(esperado, TableroCalidadService.ResultadoArmonix((decimal)presentado, (decimal)reconocido, (decimal)pagado));

    [Fact]
    public void Devolver_o_escalar_no_se_comparan_con_armonix()
    {
        Assert.True(TableroCalidadService.Coinciden("Pago parcial", "Pago parcial"));
        Assert.False(TableroCalidadService.Coinciden("Negado", "Pago parcial"));
        Assert.Null(TableroCalidadService.Coinciden("Escalar", "Negado"));
        Assert.Null(TableroCalidadService.Coinciden("Pago parcial", "Sin liquidar"));
    }

    // ── Versiones y revisiones (base en memoria) ───────────────────────────

    [Fact]
    public async Task Regenerar_guarda_el_dictamen_anterior_como_version_1()
    {
        var s = Servicio(out var db);
        var caso = Guid.NewGuid();
        var v = await s.RegistrarAsync(caso, DictamenNegado, 20, "AGENTE", "h", new[] { "factura_ya_pagada_bd" }, "yvalle",
                                       (DictamenParcial, DateTime.UtcNow.AddHours(-1), "auditoria-casos-ia|yvalle", null));
        Assert.Equal(2, v.Numero);
        var todas = await db.DictamenVersion.Where(x => x.CaseCode == caso).OrderBy(x => x.Numero).ToListAsync();
        Assert.Equal(new[] { "Pago parcial", "Negado" }, todas.Select(x => x.Resolucion));
        Assert.Contains("factura_ya_pagada_bd", todas[1].HerramientasConFalla);
    }

    [Fact]
    public async Task Un_dictamen_de_antes_se_registra_una_sola_vez_al_revisarlo()
    {
        var s = Servicio(out var db);
        var caso = Guid.NewGuid();
        var a = await s.AsegurarVigenteAsync(caso, DictamenParcial, DateTime.UtcNow, "x", 10);
        var b = await s.AsegurarVigenteAsync(caso, DictamenParcial, DateTime.UtcNow, "x", 10);
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(1, await db.DictamenVersion.CountAsync());
        var c = await s.AsegurarVigenteAsync(caso, DictamenNegado, DateTime.UtcNow, "x", 11);   // cambió el dictamen
        Assert.Equal(2, c.Numero);
    }

    [Fact]
    public async Task Cada_persona_tiene_una_revision_por_version_y_la_puede_cambiar()
    {
        var s = Servicio(out var db);
        var caso = Guid.NewGuid();
        var v = await s.AsegurarVigenteAsync(caso, DictamenParcial, DateTime.UtcNow, "x", null);

        var secciones = TodasDeAcuerdo();
        secciones[2] = new SeccionRevisada("analisisContractual", false, new[] { "carencia" }, "La carencia ya se cumplió");
        await s.GuardarRevisionAsync(v, "yvalle", "Nestor Valle", false, "Pago parcial", null, secciones);
        await s.GuardarRevisionAsync(v, "yvalle", "Nestor Valle", false, "negado", "lo pensé mejor", TodasDeAcuerdo());
        await s.GuardarRevisionAsync(v, "acordero", "Ana Cordero", true, "Pago parcial", null, TodasDeAcuerdo());

        var revs = await db.RevisionDictamen.Include(r => r.Secciones).Where(r => r.VersionId == v.Id).ToListAsync();
        Assert.Equal(2, revs.Count);
        var mia = revs.Single(r => r.Usuario == "yvalle");
        Assert.Equal("Negado", mia.Veredicto);          // canónico
        Assert.True(mia.Discrepa);
        Assert.NotNull(mia.Modificado);
        Assert.All(mia.Secciones, x => Assert.True(x.Acuerdo));   // la segunda reemplazó a la primera
        Assert.Equal(6, await db.RevisionSeccion.CountAsync(x => x.RevisionId == mia.Id));

        var cal = await s.DelCasoAsync(caso, DictamenParcial, DateTime.UtcNow);
        Assert.Equal(v.Id, cal.Vigente!.Id);
        Assert.Equal(EstadoRevision.Cerrado, cal.Resumen.Estado);   // un negado con visto bueno del supervisor
        Assert.Equal("Pago parcial", cal.Resumen.VeredictoFinal);
    }

    [Fact]
    public void Cada_seccion_ofrece_lo_que_afirma_y_el_veredicto_todo()
    {
        var contractual = CatalogoRevision.MotivosDe("analisisContractual").Select(m => m.Codigo).ToList();
        Assert.Contains("deducible", contractual);
        Assert.Contains("carencia", contractual);
        Assert.Contains("contrato", contractual);
        Assert.DoesNotContain("pertinencia", contractual);
        Assert.Contains("pertinencia", CatalogoRevision.MotivosDe("analisisClinico").Select(m => m.Codigo));
        Assert.Equal(CatalogoRevision.Motivos.Count - 1, CatalogoRevision.MotivosDe("recomendacion").Count);   // todo menos «no responde»
        Assert.Contains("no_responde", CatalogoRevision.MotivosRespuesta.Select(m => m.Codigo));
        // Nadie ofrece un motivo vago: cada lista termina en «Otra cosa» y lo demás es un dato concreto.
        Assert.All(CatalogoRevision.Secciones, s => Assert.Equal("otro", CatalogoRevision.MotivosDe(s.Codigo).Last().Codigo));
    }

    [Fact]
    public void Cada_motivo_tiene_su_tema_y_se_encuentra_como_lo_dice_el_auditor()
    {
        Assert.All(CatalogoRevision.Motivos, m => Assert.False(string.IsNullOrWhiteSpace(CatalogoRevision.GrupoDe(m.Codigo))));
        Assert.Contains("doble", CatalogoRevision.PalabrasDe("doble_pago"));
        Assert.Contains("espera", CatalogoRevision.PalabrasDe("carencia"));
        Assert.Contains("cie10", CatalogoRevision.PalabrasDe("diagnostico"));
        Assert.Equal("Cobertura y valores", CatalogoRevision.GrupoDe("deducible"));
    }

    [Fact]
    public async Task Una_seccion_puede_estar_mal_en_varias_cosas_a_la_vez()
    {
        var s = Servicio(out var db);
        var v = await s.AsegurarVigenteAsync(Guid.NewGuid(), DictamenParcial, DateTime.UtcNow, "x", null);
        // Repetidos, desordenados y uno que no existe: se guardan sin repetir, en el orden del catálogo.
        await s.GuardarRevisionAsync(v, "u", null, false, "Pago parcial", null,
            new[] { new SeccionRevisada("analisisContractual", false, new[] { "monto", "deducible", "monto", "inventado" }, null) });
        var sec = await db.RevisionSeccion.SingleAsync();
        Assert.Equal("deducible,monto,otro", sec.Motivos);
        Assert.Equal("Deducible · Monto reclamado o cálculo · Otra cosa", CatalogoRevision.NombresMotivos(sec.Motivos));
    }

    [Fact]
    public async Task Una_correccion_sin_motivo_conocido_queda_como_otro()
    {
        var s = Servicio(out var db);
        var v = await s.AsegurarVigenteAsync(Guid.NewGuid(), DictamenParcial, DateTime.UtcNow, "x", null);
        await s.GuardarRevisionAsync(v, "u", null, false, "Pago parcial", null,
            new[] { new SeccionRevisada("analisisClinico", false, new[] { "inventado" }, "z"), new SeccionRevisada("no_existe", false, new[] { "otro" }, null) });
        var sec = await db.RevisionSeccion.SingleAsync();
        Assert.Equal("analisisClinico", sec.Seccion);
        Assert.Equal("otro", sec.Motivos);
    }

    [Fact]
    public async Task Marcar_y_desmarcar_una_cita()
    {
        var s = Servicio(out var db);
        var v = await s.AsegurarVigenteAsync(Guid.NewGuid(), DictamenParcial, DateTime.UtcNow, "x", null);
        Assert.True(await s.MarcarCitaAsync(v, "u", 4, "Exclusiones   específicas", "Anexo · pág. 4", true, null));
        Assert.True(await s.MarcarCitaAsync(v, "u", 4, "Exclusiones específicas", "Anexo · pág. 4", true, null));   // misma cita
        Assert.Equal(1, await db.RevisionCita.CountAsync());
        Assert.False(await s.MarcarCitaAsync(v, "u", 4, "Exclusiones específicas", "Anexo · pág. 4", false, null));
        Assert.Equal(0, await db.RevisionCita.CountAsync());
    }

    [Fact]
    public async Task La_respuesta_del_copiloto_se_revisa_por_persona()
    {
        var s = Servicio(out var db);
        var caso = Guid.NewGuid();
        await s.GuardarRespuestaAsync(caso, 0, "u", null, "¿carencia?", "Cumplida", false, new[] { "carencia", "deducible" }, "no");
        Assert.Equal("deducible,carencia", (await db.RevisionRespuesta.SingleAsync()).Motivos);
        await s.GuardarRespuestaAsync(caso, 0, "u", null, "¿carencia?", "Cumplida", true, new[] { "deducible" }, null);
        var r = await db.RevisionRespuesta.SingleAsync();
        Assert.True(r.Correcta);
        Assert.Null(r.Motivos);   // correcta no lleva motivos
    }

    [Fact]
    public async Task Un_caso_tiene_un_solo_control_activo_y_la_corrida_lleva_un_renglon_por_control()
    {
        var s = Servicio(out var db);
        var caso = Guid.NewGuid();
        var v = await s.AsegurarVigenteAsync(caso, DictamenParcial, DateTime.UtcNow, "x", 7);
        var secciones = TodasDeAcuerdo();
        secciones[1] = new SeccionRevisada("analisisClinico", false, new[] { "pertinencia" }, "Está justificado");
        var r1 = await s.GuardarRevisionAsync(v, "a", null, false, "Negado", "revisado", secciones);
        var r2 = await s.GuardarRevisionAsync(v, "b", null, true, "Pago parcial", null, TodasDeAcuerdo());

        await s.AgregarControlAsync(r1.Id, "NA-1", "yvalle");
        var c2 = await s.AgregarControlAsync(r2.Id, "NA-1", "yvalle");
        var activos = await s.ControlesActivosAsync();
        Assert.Single(activos);
        Assert.Equal(c2.Id, activos[0].Id);
        Assert.Equal("Pago parcial", activos[0].VeredictoEsperado);

        var c1 = await db.CasoControl.FirstAsync(c => c.RevisionId == r1.Id);
        Assert.Contains("Pertinencia médica", c1.Notas);

        var corrida = await s.CrearCorridaAsync("yvalle", "AGENTE", "h", null, "prueba");
        Assert.NotNull(corrida);
        Assert.Equal(1, corrida!.Total);
        Assert.Equal(EstadosCorrida.EnCola, corrida.Estado);
        Assert.Single((await s.CorridaAsync(corrida.Id))!.Casos);
    }

    [Fact]
    public void La_firma_de_una_cita_ignora_los_espacios_de_mas()
    {
        Assert.Equal(CalidadDictamenService.FirmaCita(4, "a  b", " x "), CalidadDictamenService.FirmaCita(4, "a b", "x"));
        Assert.NotEqual(CalidadDictamenService.FirmaCita(4, "a b", "x"), CalidadDictamenService.FirmaCita(5, "a b", "x"));
    }

    [Fact]
    public void Saca_el_json_de_la_respuesta_del_modelo()
    {
        Assert.Equal("{\"a\":1}", CalidadDictamenService.JsonDe("Aquí está: {\"a\":1} listo"));
        Assert.Null(CalidadDictamenService.JsonDe("sin llaves"));
    }
}
