using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_tramites.Services.Ai;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Calidad;

public sealed class TableroCalidadVM
{
    public int Dias { get; set; }
    public DateTime Desde { get; set; }

    // Cifras
    public int Dictamenes { get; set; }
    public int Revisados { get; set; }
    public int Cerrados { get; set; }
    public int FaltaSupervisor { get; set; }
    public int ConDiscrepancia { get; set; }
    public int RevisionesTotal { get; set; }
    public int RevisionesDeAcuerdo { get; set; }

    public List<FilaSeccion> Secciones { get; set; } = new();
    /// <summary>[veredicto de la IA][veredicto del revisor] → revisiones.</summary>
    public Dictionary<string, Dictionary<string, int>> Matriz { get; set; } = new();
    public List<(string Motivo, int Veces)> Motivos { get; set; } = new();
    public List<CitaMarcadaFila> Citas { get; set; } = new();
    public int RespuestasRevisadas { get; set; }
    public int RespuestasCorrectas { get; set; }
    public List<(string Motivo, int Veces)> MotivosRespuesta { get; set; } = new();
    public int MuestraPorcentaje { get; set; }
    public List<CasoTablero> Muestra { get; set; } = new();

    /// <summary>Herramientas SQL del agente con la conexión sin configurar o la consulta que no compila (ComprobadorHerramientas).</summary>
    public List<app_ocr_ai_models.Services.Herramientas.ProblemaHerramienta> HerramientasRotas { get; set; } = new();
    public int HerramientasComprobadas { get; set; }
    public DateTime? HerramientasComprobadasEn { get; set; }
}

/// <summary>«Lo que la IA no pudo consultar»: sección que se pide aparte, para que el tablero no la espere.</summary>
public sealed class TableroFallasVM
{
    public int Dias { get; set; }
    public int DictamenesConTools { get; set; }
    public List<(string Herramienta, int Dictamenes)> Fallas { get; set; } = new();
}

/// <summary>«Frente a Armonix»: sección aparte. Depende de la base de reclamos on-premise (por la VPN):
/// si esa no contesta, solo esta sección lo dice; el resto del tablero ya está a la vista.</summary>
public sealed class TableroArmonixVM
{
    public int Dias { get; set; }
    public List<ContrasteFila> Contraste { get; set; } = new();
    public string? ErrorArmonix { get; set; }
}

public sealed record FilaSeccion(string Seccion, int Marcas, int Acuerdo, int Corregidas, string? MotivoPrincipal);
public sealed record CitaMarcadaFila(Guid CaseCode, string? Sobre, string? Etiqueta, int? Pagina, string? Texto, string Usuario, DateTime Cuando);
public sealed record CasoTablero(Guid CaseCode, string? Sobre, string? Paciente, string? VeredictoIa, string? VeredictoFinal, string Estado);
public sealed record ContrasteFila(Guid CaseCode, string? Sobre, string? VeredictoIa, string? VeredictoFinal, string Armonix,
                                   decimal? Presentado, decimal? Reconocido, decimal? Pagado, bool? Coincide);

/// <summary>
/// El tablero de calidad de los dictámenes: dónde se equivoca la IA según las revisiones, qué
/// no pudo consultar, y cómo terminó cada sobre en Armonix. Solo lee.
/// </summary>
public sealed class TableroCalidadService
{
    private const string NotaDictamen = "AuditoriaCasos";
    private const string NotaFicha = "FichaAfiliado";

    private readonly ApplicationDbContext _cal;
    private readonly OCRDbContext _ocr;
    private readonly IConfiguration _config;
    private readonly ILogger<TableroCalidadService> _log;

    private readonly app_ocr_ai_models.Services.Herramientas.EstadoHerramientas? _herramientas;

    public TableroCalidadService(ApplicationDbContext cal, OCRDbContext ocr, IConfiguration config, ILogger<TableroCalidadService> log,
                                 app_ocr_ai_models.Services.Herramientas.EstadoHerramientas? herramientas = null)
    {
        _cal = cal; _ocr = ocr; _config = config; _log = log; _herramientas = herramientas;
    }

    private sealed record FilaDictamen(Guid CaseCode, string? Detail, DateTime CreatedAt);
    private sealed record NotaContexto(Guid CaseCode, string Title, string? Detail);
    private sealed record Vigente(int Id, Guid CaseCode, string? Resolucion, string? RiesgoLegal);

    /// <summary>Lo que comparten el tablero y la sección de Armonix: los dictámenes del periodo y sus revisiones.</summary>
    private sealed class Base
    {
        public List<FilaDictamen> Dictamenes { get; init; } = new();
        public List<NotaContexto> Contexto { get; init; } = new();
        public Dictionary<Guid, Vigente> Vigentes { get; init; } = new();
        public List<RevisionDictamen> Revisiones { get; init; } = new();
        public Dictionary<Guid, ResumenRevision> Resumen { get; init; } = new();

        public string? Campo(Guid c, string titulo, string campo)
        {
            var d = Contexto.FirstOrDefault(x => x.CaseCode == c && x.Title == titulo)?.Detail;
            if (string.IsNullOrWhiteSpace(d)) return null;
            try
            {
                using var j = JsonDocument.Parse(d);
                return j.RootElement.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
        public string? Sobre(Guid c) => Campo(c, OcrPromptHelper.ContextoSobreNoteTitle, "numeroSobre");
    }

    private static DateTime Desde(int dias) => DateTime.UtcNow.AddDays(-Math.Clamp(dias, 7, 3650));

    private async Task<Base> BaseAsync(DateTime desde, CancellationToken ct)
    {
        // Los casos con dictamen vigente en el periodo (la nota es el dictamen que se ve).
        var notas = await _ocr.Note.AsNoTracking()
            .Where(n => n.Title == NotaDictamen && n.CreatedAt >= desde)
            .Select(n => new { n.CaseCode, n.Detail, n.CreatedAt }).ToListAsync(ct);
        var dictamenes = notas.GroupBy(n => n.CaseCode)
            .Select(g => g.OrderByDescending(n => n.CreatedAt).First())
            .Select(n => new FilaDictamen(n.CaseCode, n.Detail, n.CreatedAt)).ToList();
        var casos = dictamenes.Select(d => d.CaseCode).ToList();

        var contexto = (await _ocr.Note.AsNoTracking()
                .Where(n => casos.Contains(n.CaseCode) && (n.Title == OcrPromptHelper.ContextoSobreNoteTitle || n.Title == NotaFicha))
                .Select(n => new { n.CaseCode, n.Title, n.Detail }).ToListAsync(ct))
            .Select(n => new NotaContexto(n.CaseCode, n.Title, n.Detail)).ToList();

        // Las revisiones de la versión vigente de cada caso.
        var versiones = (await _cal.DictamenVersion.AsNoTracking().Where(v => casos.Contains(v.CaseCode))
                .Select(v => new { v.Id, v.CaseCode, v.Numero, v.Resolucion, v.RiesgoLegal, v.Json }).ToListAsync(ct))
            .GroupBy(v => v.CaseCode).Select(g => g.OrderByDescending(v => v.Numero).First()).ToList();
        var vigentes = versiones.Where(v => dictamenes.Any(d => d.CaseCode == v.CaseCode && string.Equals((d.Detail ?? "").Trim(), v.Json.Trim())))
            .ToDictionary(v => v.CaseCode, v => new Vigente(v.Id, v.CaseCode, v.Resolucion, v.RiesgoLegal));
        var idsVig = vigentes.Values.Select(v => v.Id).ToList();
        var revisiones = await _cal.RevisionDictamen.AsNoTracking().Include(r => r.Secciones)
            .Where(r => idsVig.Contains(r.VersionId)).ToListAsync(ct);

        var resumen = new Dictionary<Guid, ResumenRevision>();
        foreach (var d in dictamenes)
        {
            var (resIa, _, riesgoIa) = vigentes.TryGetValue(d.CaseCode, out var vv)
                ? (vv.Resolucion, (string?)null, vv.RiesgoLegal)
                : CalidadDictamenService.LeerRecomendacion(d.Detail);
            var revs = vv == null ? new List<RevisionDictamen>() : revisiones.Where(r => r.VersionId == vv.Id).ToList();
            resumen[d.CaseCode] = ResumenRevision.Calcular(resIa, riesgoIa,
                revs.Select(r => (r.EsSupervisor, r.Veredicto, r.Modificado ?? r.FechaHora)).ToList());
        }
        return new Base { Dictamenes = dictamenes, Contexto = contexto, Vigentes = vigentes, Revisiones = revisiones, Resumen = resumen };
    }

    /// <summary>
    /// Lo que sale de las revisiones (base propia de Nexus): se arma al abrir el tablero. Las fallas de
    /// herramientas y la comparación con Armonix se piden aparte (<see cref="FallasAsync"/>, <see cref="ArmonixAsync"/>).
    /// </summary>
    public async Task<TableroCalidadVM> ArmarAsync(int dias, int muestraPorcentaje, CancellationToken ct)
    {
        dias = Math.Clamp(dias, 7, 3650);
        var vm = new TableroCalidadVM { Dias = dias, Desde = Desde(dias), MuestraPorcentaje = Math.Clamp(muestraPorcentaje, 1, 100) };
        var b = await BaseAsync(vm.Desde, ct);
        var revisiones = b.Revisiones;
        var resumen = b.Resumen;

        // Lo que el comprobador encontró roto en el catálogo de herramientas (en memoria: sale al instante).
        if (_herramientas != null)
        {
            vm.HerramientasRotas = _herramientas.Problemas.ToList();
            vm.HerramientasComprobadas = _herramientas.Comprobadas;
            vm.HerramientasComprobadasEn = _herramientas.ComprobadoEn;
        }

        vm.Dictamenes = b.Dictamenes.Count;
        vm.Revisados = resumen.Values.Count(r => r.Revisiones > 0);
        vm.Cerrados = resumen.Values.Count(r => r.Estado == EstadoRevision.Cerrado);
        vm.FaltaSupervisor = resumen.Values.Count(r => r.Estado == EstadoRevision.FaltaSupervisor);
        vm.ConDiscrepancia = resumen.Values.Count(r => r.Discrepan > 0);
        vm.RevisionesTotal = revisiones.Count;
        vm.RevisionesDeAcuerdo = revisiones.Count(r => !r.Discrepa);

        // Por sección: cuántas veces se marcó, cuántas de acuerdo, y el motivo que más se repite.
        var marcas = revisiones.SelectMany(r => r.Secciones).ToList();
        vm.Secciones = CatalogoRevision.Secciones.Select(s =>
        {
            var ms = marcas.Where(m => m.Seccion == s.Codigo).ToList();
            // Una corrección puede tener varios motivos: cada uno cuenta.
            var principal = ms.Where(m => !m.Acuerdo).SelectMany(m => CatalogoRevision.Codigos(m.Motivos)).GroupBy(c => c)
                .OrderByDescending(g => g.Count()).Select(g => CatalogoRevision.NombreMotivo(g.Key)).FirstOrDefault();
            return new FilaSeccion(s.Nombre, ms.Count, ms.Count(m => m.Acuerdo), ms.Count(m => !m.Acuerdo), principal);
        }).ToList();
        foreach (var r in revisiones)
        {
            var ia = CatalogoRevision.Canonico(r.VeredictoIa) ?? "—";
            var rev = CatalogoRevision.Canonico(r.Veredicto) ?? "—";
            if (!vm.Matriz.TryGetValue(ia, out var fila)) vm.Matriz[ia] = fila = new();
            fila[rev] = fila.TryGetValue(rev, out var n) ? n + 1 : 1;
        }
        vm.Motivos = marcas.Where(m => !m.Acuerdo).SelectMany(m => CatalogoRevision.Codigos(m.Motivos)).GroupBy(c => c)
            .Select(g => (CatalogoRevision.NombreMotivo(g.Key), g.Count())).OrderByDescending(x => x.Item2).ToList();

        // Citas marcadas como falsas y respuestas del copiloto, en el periodo.
        var citas = await _cal.RevisionCita.AsNoTracking().Where(c => c.FechaHora >= vm.Desde)
            .OrderByDescending(c => c.FechaHora).Take(50).ToListAsync(ct);
        var sobresCitas = await SobresDeAsync(citas.Select(c => c.CaseCode).Distinct().ToList(), ct);
        vm.Citas = citas.Select(c => new CitaMarcadaFila(c.CaseCode, sobresCitas.GetValueOrDefault(c.CaseCode), c.Etiqueta, c.Pagina,
                                                          c.Texto, c.Usuario, c.FechaHora)).ToList();
        var resp = await _cal.RevisionRespuesta.AsNoTracking().Where(r => r.FechaHora >= vm.Desde)
            .Select(r => new { r.Correcta, r.Motivos }).ToListAsync(ct);
        vm.RespuestasRevisadas = resp.Count;
        vm.RespuestasCorrectas = resp.Count(r => r.Correcta);
        vm.MotivosRespuesta = resp.Where(r => !r.Correcta).SelectMany(r => CatalogoRevision.Codigos(r.Motivos)).GroupBy(c => c)
            .Select(g => (CatalogoRevision.NombreMotivo(g.Key), g.Count())).OrderByDescending(x => x.Item2).ToList();

        // La muestra para el supervisor: de los revisados sin visto bueno, un porcentaje fijo y
        // estable (por huella del caso, no al azar en cada visita: la lista no cambia sola).
        var candidatos = resumen.Where(kv => kv.Value.Revisiones > 0 && !kv.Value.TieneSupervisor).Select(kv => kv.Key)
            .OrderBy(Huella).ToList();
        var cuantos = candidatos.Count == 0 ? 0 : Math.Max(1, (int)Math.Ceiling(candidatos.Count * vm.MuestraPorcentaje / 100.0));
        vm.Muestra = candidatos.Take(cuantos).Select(c =>
        {
            var r = resumen[c];
            var ia = b.Vigentes.TryGetValue(c, out var v) ? v.Resolucion : null;
            return new CasoTablero(c, b.Sobre(c), b.Campo(c, NotaFicha, "PacienteNombre"), ia, r.VeredictoFinal, r.Texto);
        }).ToList();
        return vm;
    }

    /// <summary>Qué herramientas fallaron de verdad en los dictámenes del periodo (las pruebas de control no cuentan).</summary>
    public async Task<TableroFallasVM> FallasAsync(int dias, CancellationToken ct)
    {
        var vm = new TableroFallasVM { Dias = Math.Clamp(dias, 7, 3650) };
        var desde = Desde(vm.Dias);
        var ejecuciones = await _ocr.StepExecution.AsNoTracking()
            .Where(s => s.ModelCode == ColaCorridasControl.AgenteAuditor && s.Status == "Completed" && s.StartDate >= desde
                        && s.ResponseContent != null && s.ResponseContent.Contains("\"resolucion\"")
                        && (s.RequestContent == null || !s.RequestContent.StartsWith(ColaCorridasControl.MarcaEjecucion)))
            .Select(s => s.ExecutionId).ToListAsync(ct);
        vm.DictamenesConTools = ejecuciones.Count;
        if (ejecuciones.Count == 0) return vm;
        var errores = await _ocr.ToolInvocation.AsNoTracking()
            .Where(t => ejecuciones.Contains(t.ExecutionId) && t.IsError)
            .Select(t => new { t.ExecutionId, t.ToolCode, t.ResponseJson }).ToListAsync(ct);
        vm.Fallas = errores.Where(e => FallasHerramientas.EsFallaTecnica(true, e.ResponseJson))
            .GroupBy(e => FallasHerramientas.Nombre(e.ToolCode))
            .Select(g => (g.Key, g.Select(e => e.ExecutionId).Distinct().Count()))
            .OrderByDescending(x => x.Item2).ToList();
        return vm;
    }

    /// <summary>
    /// Cómo terminó cada sobre en Armonix (Salud.dbo.Lr02Reclamos, por número de sobre), frente al
    /// veredicto que manda: el del revisor si lo hay, si no el de la IA. Lo pagado contra lo
    /// presentado dice si fue total, parcial o nada. Un sobre sin reclamo aún no se liquidó (o se devolvió).
    /// </summary>
    public async Task<TableroArmonixVM> ArmonixAsync(int dias, CancellationToken ct)
    {
        var vm = new TableroArmonixVM { Dias = Math.Clamp(dias, 7, 3650) };
        var b = await BaseAsync(Desde(vm.Dias), ct);
        var porSobre = b.Dictamenes.Select(d => (d.CaseCode, Sobre: b.Sobre(d.CaseCode), d.Detail))
            .Where(x => !string.IsNullOrWhiteSpace(x.Sobre)).Take(300).ToList();
        if (porSobre.Count == 0) return vm;

        var liquidado = new Dictionary<string, (decimal Presentado, decimal Reconocido, decimal Pagado)>(StringComparer.OrdinalIgnoreCase);
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) { vm.ErrorArmonix = "No está configurada la conexión a la base de reclamos (SaludReclamos)."; }
        else
        {
            try
            {
                await using var cn = new SqlConnection(cs);
                await cn.OpenAsync(ct);
                var sobres = porSobre.Select(x => x.Sobre!).Distinct().ToList();
                foreach (var lote in sobres.Chunk(100))
                {
                    await using var cmd = cn.CreateCommand();
                    // VARCHAR, como la columna (varchar(60)). Con AddWithValue iba como NVARCHAR: SQL convertía
                    // la columna fila por fila y no usaba IdxNumeroSobre. Medido el 5-oct-2026 con 47 sobres:
                    // 14 s contra 0,13 s, y el tablero tardaba 19,6 s en abrir.
                    var ps = lote.Select((s, i) =>
                    {
                        cmd.Parameters.Add(new SqlParameter("@s" + i, System.Data.SqlDbType.VarChar, 60) { Value = s });
                        return "@s" + i;
                    }).ToList();
                    cmd.CommandText = "SELECT r.NumeroSobre, SUM(r.MontoPresentado), SUM(r.MontoCubierto), SUM(r.MontoPagado) "
                                    + "FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK) WHERE r.NumeroSobre IN (" + string.Join(",", ps) + ") "
                                    + "GROUP BY r.NumeroSobre";
                    cmd.CommandTimeout = 30;
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct))
                        liquidado[rd.GetString(0)] = (Dec(rd, 1), Dec(rd, 2), Dec(rd, 3));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[Calidad] No se pudo consultar Armonix para el contraste.");
                vm.ErrorArmonix = "No se pudo consultar la liquidación en Armonix: " + ex.Message;
            }
        }

        foreach (var x in porSobre)
        {
            var (ia, _, _) = CalidadDictamenService.LeerRecomendacion(x.Detail);
            var final = b.Resumen.TryGetValue(x.CaseCode, out var r) && r.VeredictoFinal != null ? r.VeredictoFinal : ia;
            string armonix; decimal? pre = null, rec = null, pag = null;
            if (vm.ErrorArmonix != null) armonix = "—";
            else if (!liquidado.TryGetValue(x.Sobre!, out var l)) armonix = "Sin liquidar";
            else
            {
                (pre, rec, pag) = (l.Presentado, l.Reconocido, l.Pagado);
                armonix = ResultadoArmonix(l.Presentado, l.Reconocido, l.Pagado);
            }
            vm.Contraste.Add(new ContrasteFila(x.CaseCode, x.Sobre, CatalogoRevision.Canonico(ia), CatalogoRevision.Canonico(final),
                                               armonix, pre, rec, pag, Coinciden(final, armonix)));
        }
        return vm;
    }

    /// <summary>
    /// Lo que recibió el afiliado frente a lo que presentó: nada, todo o una parte (2 % de margen por
    /// redondeos). Cuenta lo PAGADO, no lo reconocido: medido el 5-oct-2026, NA-2981657 presentó 52,00,
    /// le reconocieron 52,00 y le pagaron 38,72 (copago): para él es un pago parcial, y así lo dijo la IA.
    /// Si todavía no se paga (aprobado en cola), cuenta lo reconocido.
    /// </summary>
    public static string ResultadoArmonix(decimal presentado, decimal reconocido, decimal pagado)
    {
        var recibe = pagado > 0.005m ? pagado : reconocido;
        return recibe <= 0.005m ? "Negado"
             : presentado > 0 && recibe >= presentado * 0.98m ? "Aprobado"
             : "Pago parcial";
    }

    /// <summary>Solo se comparan veredictos que Armonix puede confirmar; devolver o escalar no tienen par.</summary>
    public static bool? Coinciden(string? veredicto, string armonix)
    {
        var v = CatalogoRevision.Canonico(veredicto);
        if (v is not ("Aprobado" or "Pago parcial" or "Negado")) return null;
        if (armonix is not ("Aprobado" or "Pago parcial" or "Negado")) return null;
        return v == armonix;
    }

    private async Task<Dictionary<Guid, string?>> SobresDeAsync(List<Guid> casos, CancellationToken ct)
    {
        var filas = await _ocr.Note.AsNoTracking().Where(n => casos.Contains(n.CaseCode) && n.Title == OcrPromptHelper.ContextoSobreNoteTitle)
            .Select(n => new { n.CaseCode, n.Detail }).ToListAsync(ct);
        var res = new Dictionary<Guid, string?>();
        foreach (var f in filas)
        {
            try
            {
                using var j = JsonDocument.Parse(f.Detail ?? "{}");
                res[f.CaseCode] = j.RootElement.TryGetProperty("numeroSobre", out var s) ? s.GetString() : null;
            }
            catch (JsonException) { }
        }
        return res;
    }

    private static decimal Dec(SqlDataReader r, int i) => r.IsDBNull(i) ? 0m : Convert.ToDecimal(r.GetValue(i));

    private static string Huella(Guid c) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(c.ToString())));
}
