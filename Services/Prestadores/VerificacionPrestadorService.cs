using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>
/// Verifica a los prestadores que facturaron en un caso. Primero mira lo GUARDADO en Nexus
/// (dbo.VerificacionPrestador); solo sale a consultar lo que falta o venció, lo guarda y lo usa.
/// Si una fuente no responde y había algo guardado, se muestra con su fecha («no se pudo
/// actualizar»); si nunca respondió, la pantalla ofrece reintentar. Los errores no se guardan
/// como resultado. Las fuentes se consultan en paralelo; la base se toca antes y después.
/// </summary>
public sealed class VerificacionPrestadorService
{
    private static readonly TimeSpan TiempoPorFuente = TimeSpan.FromSeconds(25);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly ApplicationDbContext _cal;
    private readonly OCRDbContext _ocr;
    private readonly IConsultorGobierno _gobierno;
    private readonly IConfiguration _config;
    private readonly ILogger<VerificacionPrestadorService> _log;
    private readonly Func<DateTime> _ahora;
    private readonly app_ocr_ai_models.Services.Documents.CitasDocumentoService? _citas;

    public VerificacionPrestadorService(ApplicationDbContext cal, OCRDbContext ocr, IConsultorGobierno gobierno,
                                        IConfiguration config, ILogger<VerificacionPrestadorService> log, Func<DateTime>? ahora = null,
                                        app_ocr_ai_models.Services.Documents.CitasDocumentoService? citas = null)
    {
        _cal = cal; _ocr = ocr; _gobierno = gobierno; _config = config; _log = log; _ahora = ahora ?? (() => DateTime.UtcNow); _citas = citas;
    }

    /// <summary>
    /// Las facturas del caso con su RUC: de la clasificación vigente de cada documento (trae nombre y tipo del
    /// emisor; la tienen el portal y el análisis de sobres) y del texto OCR (clave de acceso o «RUC:»; es lo
    /// que hay en Auditoría de Casos, cuyos documentos no pasan por el clasificador).
    /// </summary>
    public async Task<List<FacturaDelCaso>> FacturasDelCasoAsync(Guid caseCode, CancellationToken ct)
    {
        var clasificadas = await (from dc in _ocr.DocumentoClasificacion.AsNoTracking()
                                  join d in _ocr.DataFile.AsNoTracking() on dc.DataFileId equals d.Id
                                  where d.CaseCode == caseCode && dc.IsCurrent && dc.EmisorRuc != null && dc.EmisorRuc.Length == 13
                                  select new { dc.EmisorRuc, dc.EmisorNombre, dc.EmisorTipo, dc.NumeroFactura, dc.MedicoNombre, dc.MedicoEspecialidad })
                                 .ToListAsync(ct);
        var res = clasificadas.Where(f => ExtractorFacturasOcr.EsRucValido(f.EmisorRuc!))
            .Select(f => new FacturaDelCaso(f.EmisorRuc!, f.EmisorNombre, f.EmisorTipo, f.NumeroFactura, f.MedicoNombre, f.MedicoEspecialidad))
            .ToList();
        var textos = await _ocr.DataFile.AsNoTracking().Where(d => d.CaseCode == caseCode && d.Text != null)
            .Select(d => new { d.OriginalName, d.Text }).ToListAsync(ct);
        foreach (var f in ExtractorFacturasOcr.Extraer(textos.Select(t => (t.OriginalName, (string?)t.Text))))
        {
            // Lo clasificado manda (trae el nombre); del OCR solo lo que no estaba.
            var ya = res.FirstOrDefault(x => x.Ruc == f.Ruc);
            if (ya == null) res.Add(f);
            else if (f.NumeroFactura != null && !res.Any(x => x.Ruc == f.Ruc && x.NumeroFactura == f.NumeroFactura))
                res.Add(f with { EmisorNombre = ya.EmisorNombre, EmisorTipo = ya.EmisorTipo });
        }
        return res;
    }

    public async Task<List<PrestadorVerificado>> VerificarCasoAsync(Guid caseCode, bool forzar, CancellationToken ct)
    {
        var plan = await PlanDelCasoAsync(caseCode, ct);
        var lista = await VerificarAsync(await FacturasDelCasoAsync(caseCode, ct), forzar, ct, plan: plan);
        // Los que ATENDIERON sin facturar (por el membrete de sus hojas) se verifican igual, por su RUC, y van aparte.
        try { lista.AddRange(await AtendieronSinFacturarAsync(caseCode, lista, forzar, plan, ct)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _log.LogWarning(ex, "No se pudo buscar en {CaseCode} a los prestadores que atendieron sin facturar.", caseCode); }
        return lista;
    }

    /// <summary>
    /// Quién aparece en el membrete de las hojas del caso y no facturó en él (<see cref="DetectorAtendieron"/>), ya
    /// verificado por el RUC de su convenio. Sin el servicio de hojas o sin los convenios, ninguno.
    /// </summary>
    private async Task<List<PrestadorVerificado>> AtendieronSinFacturarAsync(Guid caseCode, List<PrestadorVerificado> facturaron,
                                                                            bool forzar, PlanDelCaso? plan, CancellationToken ct)
    {
        if (_citas == null) return new();
        var diccionario = await DiccionarioDeConveniosAsync(ct);
        if (diccionario.Count == 0) return new();
        var paginas = await _citas.PaginasDelCasoAsync(caseCode, ct);
        var hallados = DetectorAtendieron.Detectar(paginas, diccionario, facturaron.Select(p => p.Ruc).ToHashSet(StringComparer.Ordinal));
        if (hallados.Count == 0) return new();
        var verificados = await VerificarAsync(hallados.Select(h => new FacturaDelCaso(h.Ruc, null, null, null, null, null)).ToList(), forzar, ct, plan: plan);
        foreach (var v in verificados)
        {
            var h = hallados.First(x => x.Ruc == v.Ruc);
            v.Nombre = h.Nombre;          // el del membrete (su convenio), no el que se completa de otra fuente
            v.SinFactura = true;
            v.Apariciones = h.Apariciones;
        }
        return verificados;
    }

    // Los nombres que se buscan en los membretes: los convenios activos que no son médicos (un nombre de persona se repite
    // demasiado: «Dra. Eugenia Vera» coincide con 5). Se leen de la base una vez cada pocas horas: cambian poco.
    private static List<(string Clave, ConvenioConNombre Convenio)> _diccionario = new();
    private static DateTime _diccionarioHasta = DateTime.MinValue;
    private static readonly SemaphoreSlim _diccionarioCandado = new(1, 1);

    private async Task<List<(string Clave, ConvenioConNombre Convenio)>> DiccionarioDeConveniosAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow < _diccionarioHasta) return _diccionario;
        await _diccionarioCandado.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < _diccionarioHasta) return _diccionario;
            var cs = _config.GetConnectionString("SaludReclamos");
            if (string.IsNullOrWhiteSpace(cs)) return _diccionario;
            var convenios = new List<ConvenioConNombre>();
            await using (var cn = new SqlConnection(cs))
            {
                await cn.OpenAsync(ct);
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 30;
                cmd.CommandText = @"SELECT NumeroConvenio, REPLACE(RTRIM(LTRIM(Rucins)), ' ', ''), NombreComercial, NombrePrestador, TipoPrestador
                                    FROM Salud.dbo.Co03Convenio WITH (NOLOCK)
                                    WHERE EstadoConvenio = 1 AND ISNULL(TipoPrestador, '') NOT LIKE 'M%dico'";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var ruc = r[1] as string;
                    if (string.IsNullOrWhiteSpace(ruc) || ruc.Length != 13) continue;
                    convenios.Add(new ConvenioConNombre(Convert.ToInt32(r[0]), ruc, (r[2] as string)?.Trim(), (r[3] as string)?.Trim(), (r[4] as string)?.Trim()));
                }
            }
            _diccionario = DetectorAtendieron.Diccionario(convenios);
            _diccionarioHasta = DateTime.UtcNow.AddHours(6);
            return _diccionario;
        }
        finally { _diccionarioCandado.Release(); }
    }

    /// <summary>El plan del contrato, de la ficha del caso. Null si la ficha no lo resolvió: sin plan no hay red que mirar.</summary>
    public async Task<PlanDelCaso?> PlanDelCasoAsync(Guid caseCode, CancellationToken ct)
    {
        var detalle = await _ocr.Note.AsNoTracking()
            .Where(n => n.CaseCode == caseCode && n.Title == "FichaAfiliado")
            .OrderByDescending(n => n.CreatedAt).Select(n => n.Detail).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(detalle)) return null;
        app_ocr_ai_models.Services.Afiliado.FichaAfiliado? f;
        try { f = JsonSerializer.Deserialize<app_ocr_ai_models.Services.Afiliado.FichaAfiliado>(detalle, JsonOpts); }
        catch (JsonException) { return null; }
        if (f == null || string.IsNullOrWhiteSpace(f.CodigoPlanInterno) || f.VersionPlan is not int version || string.IsNullOrWhiteSpace(f.Producto))
            return null;
        return new PlanDelCaso(f.Producto.Trim(), f.CodigoPlanInterno.Trim(), version, f.NombreComercial ?? f.NombrePlan,
                               f.NivelContrato, f.CodigoContrato, f.NumeroContrato, f.Region);
    }

    /// <summary>
    /// UNA fuente para UN prestador, como JSON para las tools del agente (verificar_ruc_sri, verificar_permiso_arcsa,
    /// verificar_titulos_acess): lo guardado si no venció, si no en línea. Para ACESS la clave es la cédula (o el RUC
    /// de persona natural). Lleva la URL pública para que el auditor lo compruebe por su cuenta.
    /// </summary>
    public async Task<string> VerificarFuenteJsonAsync(string fuente, string? clave, string? establecimiento, bool forzar, CancellationToken ct)
    {
        clave = new string((clave ?? "").Where(char.IsDigit).ToArray());
        if (fuente == FuentesPrestador.Acess && clave.Length == 10) clave += "001";
        if (!ExtractorFacturasOcr.EsRucValido(clave))
            return JsonSerializer.Serialize(new { error = "RucInvalido", message = "Hace falta un RUC de 13 dígitos (o la cédula de 10 para ACESS)." });
        if (fuente == FuentesPrestador.Acess && !EsPersonaNatural(clave))
            return JsonSerializer.Serialize(new { error = "NoEsPersonaNatural", message = "ACESS registra títulos de personas; este RUC es de una sociedad." });
        var fuentes = fuente == FuentesPrestador.Sri ? new[] { FuentesPrestador.Sri, FuentesPrestador.SriEstablecimientos } : new[] { fuente };
        var est = string.IsNullOrWhiteSpace(establecimiento) ? null : LectorGobierno.NormalizarEstablecimiento(establecimiento).PadLeft(3, '0');
        var factura = new FacturaDelCaso(clave, null, null, est != null ? $"{est}-001-000000001" : null, null, null);
        var p = (await VerificarAsync(new[] { factura }, forzar, ct, fuentes)).FirstOrDefault();
        if (p == null) return JsonSerializer.Serialize(new { error = "SinDatos", message = "No se pudo verificar." });
        return JsonSerializer.Serialize(new
        {
            ruc = p.Ruc, nombre = p.Nombre, personaNatural = p.PersonaNatural,
            fuentes = p.Fuentes.Select(f => new { fuente = f.Nombre, estado = f.Tono, resumen = f.Resumen, consultadoEn = f.ConsultadoEn?.ToString("yyyy-MM-dd HH:mm"), desactualizado = f.Desactualizada, error = f.Error, url = f.Url }),
            alertas = p.Alertas.Select(a => new { nivel = a.Tono == "bad" ? "ALERTA" : "AVISO", fuente = FuentesPrestador.Nombre(a.Fuente), texto = a.Texto }),
            comoCitar = "Cita la fuente y la fecha de consulta; la URL es para que el auditor lo compruebe."
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public async Task<List<PrestadorVerificado>> VerificarAsync(IReadOnlyList<FacturaDelCaso> facturas, bool forzar, CancellationToken ct,
                                                               IReadOnlyCollection<string>? soloFuentes = null, PlanDelCaso? plan = null)
    {
        var fuentes = (soloFuentes ?? FuentesPrestador.Todas).ToHashSet();
        if (plan == null) fuentes.Remove(FuentesPrestador.Red);
        var red = plan == null ? null : new ConsultaRed(plan);
        var prestadores = facturas.GroupBy(f => f.Ruc).Select(g =>
        {
            var primera = g.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.EmisorNombre)) ?? g.First();
            return new PrestadorVerificado
            {
                Ruc = g.Key,
                Nombre = primera.EmisorNombre?.Trim(),
                NombreFactura = primera.EmisorNombre?.Trim(),   // el de la factura, sin completar (null si llegó solo por OCR)
                Tipo = g.Select(f => f.EmisorTipo).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
                PersonaNatural = EsPersonaNatural(g.Key),
                Facturas = g.Select(f => f.NumeroFactura).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Select(n => n!).ToList(),
                Establecimientos = g.Select(f => LectorGobierno.EstablecimientoDeFactura(f.NumeroFactura)).Where(e => e != null).Distinct().Select(e => e!).ToList(),
                MedicoNombre = g.Select(f => f.MedicoNombre).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
                MedicoEspecialidad = g.Select(f => f.MedicoEspecialidad).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            };
        }).ToList();
        if (prestadores.Count == 0) return prestadores;

        // 1) Lo guardado, de una vez para todos.
        var pedidos = prestadores.SelectMany(p => Pedidos(p, red)).Where(p => fuentes.Contains(p.Fuente)).ToList();
        var claves = pedidos.Select(p => p.Clave).Distinct().ToList();
        var guardadas = await _cal.VerificacionPrestador.Where(v => claves.Contains(v.Clave)).ToListAsync(ct);
        var filas = guardadas.ToDictionary(v => (v.Fuente, v.Clave));
        var ahora = _ahora();

        // 2) En línea, en paralelo, solo lo que falta o venció (sin tocar la base).
        // Lo que venció se vuelve a pedir; lo que falló, pasados ReintentoTrasFalla (no en cada apertura).
        var porConsultar = pedidos.Where(p => forzar || !filas.TryGetValue((p.Fuente, p.Clave), out var v) || v.VenceEn <= ahora).ToList();
        // La red necesita la consulta de la tool (del catálogo, en Nexus) y el nivel del contrato: una vez, ANTES de
        // salir en paralelo, porque el DbContext no admite dos consultas a la vez.
        if (red != null && porConsultar.Any(p => p.Fuente == FuentesPrestador.Red))
            await PrepararRedAsync(red, ct);
        var resultados = await Task.WhenAll(porConsultar.Select(async p =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TiempoPorFuente);
            try { return (p, json: await p.EnLinea(cts.Token), error: (string?)null); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Verificación de prestador: {Fuente} no respondió para {Clave}.", p.Fuente, p.Clave);
                return (p, json: null, error: ex is OperationCanceledException ? "No respondió a tiempo" : Recortar(ex.Message, 390));
            }
        }));

        // 3) Se guarda: lo bueno con su vigencia; la falla sin pisar lo bueno anterior.
        ahora = _ahora();
        foreach (var (p, json, error) in resultados)
        {
            if (!filas.TryGetValue((p.Fuente, p.Clave), out var fila))
            {
                fila = new VerificacionPrestador { Fuente = p.Fuente, Clave = p.Clave, ConsultadoEn = ahora };
                _cal.VerificacionPrestador.Add(fila);
                filas[(p.Fuente, p.Clave)] = fila;
            }
            if (json != null)
            {
                fila.Json = json; fila.Ok = true; fila.Error = null; fila.ConsultadoEn = ahora;
                fila.VenceEn = ahora + FuentesPrestador.Vigencia(p.Fuente);
            }
            else
            {
                fila.Error = error; fila.VenceEn = ahora + FuentesPrestador.ReintentoTrasFalla;
                if (fila.Json == null) { fila.Ok = false; fila.ConsultadoEn = ahora; }
            }
        }
        try { await _cal.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _log.LogWarning(ex, "Verificación de prestador: no se pudo guardar lo consultado."); }

        // 4) Lo que dice cada fuente, ya leído, y las alertas.
        var fallasHoy = resultados.Where(r => r.json == null).Select(r => (r.p.Fuente, r.p.Clave)).ToHashSet();
        foreach (var pr in prestadores)
        {
            T? Leer<T>(string fuente, string clave, out VerificacionPrestador? f) where T : class
            {
                f = filas.GetValueOrDefault((fuente, clave));
                if (f?.Json == null) return null;
                try { return JsonSerializer.Deserialize<T>(f.Json, JsonOpts); }
                catch (JsonException) { return null; }
            }
            VerificacionPrestador? fSri = null, fEst = null, fNuestra = null, fArcsa = null, fAcess = null;
            var sri = fuentes.Contains(FuentesPrestador.Sri) ? Leer<SriContribuyente>(FuentesPrestador.Sri, pr.Ruc, out fSri) : null;
            var est = fuentes.Contains(FuentesPrestador.SriEstablecimientos) ? Leer<List<SriEstablecimiento>>(FuentesPrestador.SriEstablecimientos, pr.Ruc, out fEst) : null;
            var nuestra = fuentes.Contains(FuentesPrestador.Nuestra) ? Leer<ConveniosNuestros>(FuentesPrestador.Nuestra, pr.Ruc, out fNuestra) : null;
            var arcsa = fuentes.Contains(FuentesPrestador.Arcsa) ? Leer<ArcsaConsulta>(FuentesPrestador.Arcsa, ClaveArcsa(pr), out fArcsa) : null;
            var conAcess = pr.PersonaNatural && fuentes.Contains(FuentesPrestador.Acess);
            var acess = conAcess ? Leer<AcessProfesional>(FuentesPrestador.Acess, pr.Ruc[..10], out fAcess) : null;
            VerificacionPrestador? fRed = null;
            var redPlan = red != null && fuentes.Contains(FuentesPrestador.Red) ? Leer<RedDelPlan>(FuentesPrestador.Red, ClaveRed(pr.Ruc, red.Plan), out fRed) : null;

            // Sin nombre en la factura (vino del OCR): el del SRI, o el de nuestra base, o el de ACESS.
            if (string.IsNullOrWhiteSpace(pr.Nombre))
                pr.Nombre = new[] { nuestra?.Convenios.FirstOrDefault(c => c.Estado == 1)?.NombreComercial, sri?.RazonSocial,
                                    nuestra?.Convenios.FirstOrDefault()?.NombrePrestador, nuestra?.Convenios.FirstOrDefault()?.NombreComercial, acess?.Nombres }
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => ReglasPrestador.Nombre(n!)).FirstOrDefault();
            pr.Tipo ??= nuestra?.Convenios.FirstOrDefault(c => c.Estado == 1)?.TipoPrestador;
            ReglasPrestador.Evaluar(pr, sri, est, nuestra, arcsa, acess, ahora.Date, redPlan);
            if (fuentes.Contains(FuentesPrestador.Sri)) Marcar(pr, FuentesPrestador.Sri, fSri, fallasHoy);
            if (fuentes.Contains(FuentesPrestador.SriEstablecimientos)) Marcar(pr, FuentesPrestador.SriEstablecimientos, fEst, fallasHoy);
            if (fuentes.Contains(FuentesPrestador.Nuestra)) Marcar(pr, FuentesPrestador.Nuestra, fNuestra, fallasHoy);
            if (fuentes.Contains(FuentesPrestador.Arcsa)) Marcar(pr, FuentesPrestador.Arcsa, fArcsa, fallasHoy);
            if (conAcess) Marcar(pr, FuentesPrestador.Acess, fAcess, fallasHoy);
            if (red != null && fuentes.Contains(FuentesPrestador.Red)) Marcar(pr, FuentesPrestador.Red, fRed, fallasHoy);
            pr.ConsultadoEn = pr.Fuentes.Where(f => f.ConsultadoEn != null).Select(f => f.ConsultadoEn).Max();
            // Una fuente que nunca respondió es un aviso: el auditor tiene que saber que ESO no se validó.
            // (el SRI son dos consultas, contribuyente y establecimientos: un solo aviso)
            foreach (var g in pr.Fuentes.Where(f => f.Tono == "sin").GroupBy(f => f.Fuente == FuentesPrestador.SriEstablecimientos ? FuentesPrestador.Sri : f.Fuente))
            {
                var f = g.First();
                pr.Alertas.Add(new AlertaPrestador { Fuente = g.Key, Tono = "warn", Texto = $"no se pudo consultar {FuentesPrestador.Nombre(g.Key)}{(f.Error != null ? " (" + f.Error + ")" : "")}: queda sin validar ahí" });
            }
            pr.Tono = pr.Fuentes.All(f => f.Tono == "sin") ? "sin"
                    : pr.Alertas.Any(a => a.Tono == "bad") ? "bad"
                    : pr.Alertas.Count > 0 ? "warn" : "ok";
        }
        return prestadores;
    }

    private static void Marcar(PrestadorVerificado pr, string fuente, VerificacionPrestador? fila, HashSet<(string, string)> fallasHoy)
    {
        var f = pr.Fuentes.FirstOrDefault(x => x.Fuente == fuente);
        if (fila?.Json != null)
        {
            if (f == null) { f = new FuenteVerificada { Fuente = fuente, Tono = "muted", Resumen = "sin dato" }; pr.Fuentes.Add(f); }
            f.ConsultadoEn = fila.ConsultadoEn;
            f.Desactualizada = fila.Error != null && fallasHoy.Contains((fuente, fila.Clave));
            f.Error = f.Desactualizada ? fila.Error : null;
        }
        else
        {
            // Nunca respondió: se ve que no se pudo validar (y se puede reintentar).
            if (f == null) { f = new FuenteVerificada { Fuente = fuente }; pr.Fuentes.Add(f); }
            f.Tono = "sin"; f.Resumen = "no se pudo consultar"; f.Error = fila?.Error;
        }
    }

    private sealed record Pedido(string Fuente, string Clave, Func<CancellationToken, Task<string?>> EnLinea);

    private IEnumerable<Pedido> Pedidos(PrestadorVerificado p, ConsultaRed? red)
    {
        yield return new(FuentesPrestador.Sri, p.Ruc, async ct => Json(await _gobierno.SriContribuyenteAsync(p.Ruc, ct)));
        yield return new(FuentesPrestador.SriEstablecimientos, p.Ruc, async ct => Json(await _gobierno.SriEstablecimientosAsync(p.Ruc, ct)));
        yield return new(FuentesPrestador.Nuestra, p.Ruc, async ct => Json(await ConveniosAsync(p.Ruc, ct)));
        yield return new(FuentesPrestador.Arcsa, ClaveArcsa(p), async ct => Json(await _gobierno.ArcsaPermisosAsync(p.Ruc, p.Establecimientos, ct)));
        if (p.PersonaNatural)
            yield return new(FuentesPrestador.Acess, p.Ruc[..10], async ct => Json(await _gobierno.AcessTitulosAsync(p.Ruc[..10], ct)));
        if (red != null)
            yield return new(FuentesPrestador.Red, ClaveRed(p.Ruc, red.Plan), async ct => Json(await RedDelPlanAsync(p.Ruc, red, ct)));
    }

    // ── Red del plan ─────────────────────────────────────────────────────────

    /// <summary>La tool cuya consulta decide si un prestador está en la red del plan (la misma del chat y del dictamen).</summary>
    public const string ToolRed = "buscar_prestador_convenio";

    /// <summary>Lo que la red necesita una vez por caso: la consulta de la tool, el nivel del contrato y si el plan tiene red propia.</summary>
    private sealed class ConsultaRed(PlanDelCaso plan)
    {
        public PlanDelCaso Plan { get; } = plan;
        public app_tramites.Services.Ai.Tools.ToolBindingConfig? Binding { get; set; }
        public int? Nivel { get; set; }
        public int? Modelo { get; set; }
        public string? SuperPlan { get; set; }
        public List<string> RedesDelPlan { get; set; } = new();
        public string? Error { get; set; }
    }

    /// <summary>
    /// La red depende del plan, de su versión y del nivel del contrato: van en la clave, resumidos (la columna es de 40).
    /// Con el contrato y no solo el plan, porque el nivel es del contrato (dos contratos del mismo plan pueden diferir).
    /// </summary>
    public static string ClaveRed(string ruc, PlanDelCaso plan)
    {
        // «v2»: desde que la respuesta trae las redes del convenio y del plan (lo guardado antes no las tiene).
        var datos = $"v2|{plan.Producto}|{plan.CodigoPlan}|{plan.VersionPlan}|{plan.Nivel}|{plan.CodigoContrato ?? plan.NumeroContrato + "/" + plan.Region}";
        return ruc + "|" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(datos)))[..16];
    }

    private async Task PrepararRedAsync(ConsultaRed red, CancellationToken ct)
    {
        try
        {
            var tool = await _ocr.OPAITool.AsNoTracking().Where(t => t.Code == ToolRed && t.IsActive)
                .Select(t => new { t.BindingType, t.BindingConfig }).FirstOrDefaultAsync(ct);
            if (tool == null || !string.Equals(tool.BindingType, "Sql", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(tool.BindingConfig))
            { red.Error = $"la tool {ToolRed} no está activa como consulta SQL en el catálogo"; return; }
            red.Binding = JsonSerializer.Deserialize<app_tramites.Services.Ai.Tools.ToolBindingConfig>(tool.BindingConfig, JsonOpts);
            await DatosDelPlanAsync(red, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Red del plan: no se pudo preparar la consulta para {Plan}.", red.Plan.CodigoPlan);
            red.Error = Recortar(ex.Message, 300);
        }
    }

    /// <summary>
    /// Si el RUC está en la red del plan: la consulta de buscar_prestador_convenio, la misma que usan el agente y la guía
    /// médica del App, con el plan, la versión y el nivel del contrato. Una sola regla, en un solo lugar (el catálogo).
    /// </summary>
    private async Task<RedDelPlan> RedDelPlanAsync(string ruc, ConsultaRed red, CancellationToken ct)
    {
        if (red.Binding == null) throw new InvalidOperationException(red.Error ?? "No se pudo preparar la consulta de la red.");
        var entrada = new Dictionary<string, object?>
        {
            ["ruc"] = ruc,
            ["codigoProducto"] = red.Plan.Producto,
            ["codigoPlan"] = red.Plan.CodigoPlan,
            ["versionPlan"] = red.Plan.VersionPlan.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["nivel"] = red.Nivel?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["incluirSinConvenio"] = "1",   // un prestador concreto: todos sus estados, también «No Convenio»
        };
        var json = await app_tramites.Services.Ai.Tools.InternalApiToolExecutor.EjecutarConsultaSqlAsync(red.Binding, entrada, null, _config, ct);
        var res = ReglasPrestador.LeerRed(json, red.Plan, red.Nivel, red.Modelo);
        res.SuperPlan = red.SuperPlan;
        res.RedesDelPlan = red.RedesDelPlan;
        if (res.Convenios.Count > 0) await RedesDeLosConveniosAsync(res.Convenios, ct);
        return res;
    }

    /// <summary>
    /// En qué redes está cada convenio hoy: la evidencia de «en su red» / «fuera de su red». Con el mismo filtro de la
    /// consulta de la red (activa, ya empezada y sin vencer), para que lo que se muestra cuadre con lo que se decide.
    /// </summary>
    private async Task RedesDeLosConveniosAsync(List<RedConvenio> convenios, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return;
        var numeros = convenios.Select(c => c.NumeroConvenio).Distinct().Take(20).ToList();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = $@"SELECT DISTINCT d.NumeroConvenio, LTRIM(RTRIM(d.CodigoRed))
                             FROM Salud.dbo.Co19DetalleRed d WITH (NOLOCK)
                             WHERE d.NumeroConvenio IN ({string.Join(", ", numeros.Select((_, i) => "@c" + i))})
                               AND d.EstadoRed = 1 AND d.FechaInicio <= GETDATE()
                               AND (d.FechaFin IS NULL OR d.FechaFin >= CAST(GETDATE() AS date))
                               AND LEN(LTRIM(RTRIM(d.CodigoRed))) > 0";
        for (var i = 0; i < numeros.Count; i++) cmd.Parameters.Add(new SqlParameter("@c" + i, System.Data.SqlDbType.Int) { Value = numeros[i] });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var numero = Convert.ToInt32(r[0]); var codigo = (string)r[1];
            foreach (var c in convenios.Where(c => c.NumeroConvenio == numero && !c.Redes.Contains(codigo, StringComparer.OrdinalIgnoreCase)))
                c.Redes.Add(codigo);
        }
        foreach (var c in convenios) c.Redes.Sort(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lo del plan que la red necesita, una vez por caso: el nivel del contrato (Cl04Contratos.NivelReferencia, el que usa
    /// Armonix; la ficha lo trae desde el 8-oct-2026); si el plan tiene red propia (1), red preferencial (2) o ninguna (0)
    /// —la tool lo dice en su primera fila, pero un RUC sin convenio no trae filas; es la misma regla de su paso «modelo»—;
    /// y el superplan con sus redes, que se muestran como evidencia.
    /// </summary>
    private async Task DatosDelPlanAsync(ConsultaRed red, CancellationToken ct)
    {
        var plan = red.Plan;
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("No está configurada la conexión SaludReclamos.");
        // CodigoContrato es decimal(17,2) y la ficha lo guarda como texto con la cultura del servidor: «95573.00» o «95573,00».
        var mcc = System.Text.RegularExpressions.Regex.Match(plan.CodigoContrato ?? "", @"^\s*(\d+)(?:[.,]0*)?\s*$");
        decimal? codigoContrato = mcc.Success ? decimal.Parse(mcc.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        int? numeroContrato = int.TryParse(plan.NumeroContrato, out var nc) ? nc : null;
        // La llave del contrato: CodigoContrato (único) o número + producto + región; el número solo se repite entre productos.
        var dondeContrato = codigoContrato != null ? "c.CodigoContrato = @cc"
                          : numeroContrato != null && !string.IsNullOrWhiteSpace(plan.Region) ? "c.ContratoNumero = @nc AND c.CodigoProducto = @prod AND c.Region = @reg"
                          : "1 = 0";
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = $@"SELECT n.Nivel,
       Modelo = CASE WHEN EXISTS (SELECT 1 FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
                                  JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan
                                  JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion
                                  WHERE p.CodigoProducto = @prod AND p.CodigoPlan = @cp AND p.VersionPlan = @vp) THEN 1
                     WHEN EXISTS (SELECT 1 FROM Salud.dbo.Pr63RedAtencion r WITH (NOLOCK)
                                  WHERE r.Estado = 1 AND r.Producto = @prod AND r.Nivel = n.Nivel AND r.TipoOperacion = 'INC') THEN 2
                     ELSE 0 END,
       SuperPlan = (SELECT TOP 1 LTRIM(RTRIM(p.CodigoSuperPlan)) FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
                    WHERE p.CodigoProducto = @prod AND p.CodigoPlan = @cp AND p.VersionPlan = @vp AND LEN(ISNULL(p.CodigoSuperPlan, '')) > 0),
       /* Solo las redes que existen en el catálogo (Co18Redes): los grupos traen también SKYESPE, STARESPE…, sin prestadores. */
       RedesPlan = STUFF((SELECT DISTINCT ',' + LTRIM(RTRIM(g.CodigoRed))
                          FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
                          JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan
                          JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion
                          JOIN Salud.dbo.Co18Redes rd WITH (NOLOCK) ON rd.CodigoRed = g.CodigoRed
                          WHERE p.CodigoProducto = @prod AND p.CodigoPlan = @cp AND p.VersionPlan = @vp FOR XML PATH('')), 1, 1, '')
FROM (SELECT Nivel = COALESCE(@nivel, (SELECT TOP 1 c.NivelReferencia FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK) WHERE {dondeContrato}))) n";
        // VARCHAR como las columnas (ver ConveniosAsync).
        cmd.Parameters.Add(new SqlParameter("@prod", System.Data.SqlDbType.VarChar, 10) { Value = plan.Producto });
        cmd.Parameters.Add(new SqlParameter("@cp", System.Data.SqlDbType.VarChar, 50) { Value = plan.CodigoPlan });
        cmd.Parameters.Add(new SqlParameter("@vp", System.Data.SqlDbType.Int) { Value = plan.VersionPlan });
        cmd.Parameters.Add(new SqlParameter("@nivel", System.Data.SqlDbType.Int) { Value = (object?)plan.Nivel ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@cc", System.Data.SqlDbType.Decimal) { Value = (object?)codigoContrato ?? DBNull.Value, Precision = 17, Scale = 2 });
        cmd.Parameters.Add(new SqlParameter("@nc", System.Data.SqlDbType.Int) { Value = (object?)numeroContrato ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@reg", System.Data.SqlDbType.VarChar, 20) { Value = (object?)plan.Region ?? DBNull.Value });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        red.Nivel = plan.Nivel;
        if (!await r.ReadAsync(ct)) return;
        red.Nivel = r[0] == DBNull.Value ? null : Convert.ToInt32(r[0]);
        red.Modelo = Convert.ToInt32(r[1]);
        red.SuperPlan = r[2] as string;
        red.RedesDelPlan = ((r[3] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                                   .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>El detalle de ARCSA depende de los establecimientos de la factura: van en la clave.</summary>
    private static string ClaveArcsa(PrestadorVerificado p)
    {
        if (p.Establecimientos.Count == 0) return p.Ruc;
        var est = string.Join(",", p.Establecimientos.Select(LectorGobierno.NormalizarEstablecimiento).OrderBy(x => x));
        var clave = p.Ruc + "|" + est;
        return clave.Length <= 40 ? clave : p.Ruc + "|" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(est)))[..12];
    }

    /// <summary>RUC de persona natural = cédula + 001; el tercer dígito de la cédula es 0 a 5 (6 = público, 9 = sociedad privada).</summary>
    public static bool EsPersonaNatural(string ruc) => ruc.Length == 13 && ruc.EndsWith("001") && ruc[2] >= '0' && ruc[2] <= '5';

    /// <summary>Los convenios del RUC en Salud.dbo.Co03Convenio (la misma consulta que la tool resolver_convenio_por_ruc, con el estado en palabras).</summary>
    private async Task<ConveniosNuestros> ConveniosAsync(string ruc, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("No está configurada la conexión SaludReclamos.");
        var res = new ConveniosNuestros();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = @"SELECT TOP 20 c.NumeroConvenio, c.NombrePrestador, c.NombreComercial, c.TipoPrestador, c.EstadoConvenio, e.NombreEstadoContrato,
                                   CONVERT(varchar(10), c.FechaInicioConvenio, 23), CONVERT(varchar(10), c.FechaFinConvenio, 23), CONVERT(varchar(10), c.FechaPermisoFin, 23),
                                   c.ListaEspecialidades, c.TituloEspecialidad
                            FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
                            LEFT JOIN Salud.dbo.Cl13EstadoContrato e ON e.CodigoEstadoContrato = c.EstadoConvenio
                            WHERE REPLACE(RTRIM(LTRIM(c.Rucins)), ' ', '') = @ruc
                            ORDER BY CASE WHEN c.EstadoConvenio = 1 THEN 0 ELSE 1 END, c.NumeroConvenio DESC";
        // VARCHAR como la columna: con NVARCHAR SQL no usa el índice (ver Lr02Reclamos, 6-oct-2026).
        cmd.Parameters.Add(new SqlParameter("@ruc", System.Data.SqlDbType.VarChar, 20) { Value = ruc });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            res.Convenios.Add(new ConvenioNuestro
            {
                NumeroConvenio = Convert.ToInt32(r[0]), NombrePrestador = r[1] as string, NombreComercial = (r[2] as string)?.Trim(),
                TipoPrestador = (r[3] as string)?.Trim(), Estado = r[4] == DBNull.Value ? null : Convert.ToInt32(r[4]), EstadoNombre = (r[5] as string)?.Trim(),
                FechaInicio = r[6] as string, FechaFin = r[7] as string, FechaPermisoFin = r[8] as string,
                Especialidades = (r[9] as string)?.Trim(), TituloEspecialidad = (r[10] as string)?.Trim()
            });
        return res;
    }

    private static string? Json<T>(T? dato) => dato == null ? null : JsonSerializer.Serialize(dato);
    private static string Recortar(string s, int n) => s.Length <= n ? s : s[..n];
}
