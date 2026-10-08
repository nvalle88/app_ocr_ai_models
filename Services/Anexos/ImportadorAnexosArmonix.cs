using System.Diagnostics;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.ContratoArmonix;
using app_tramites.Models.ViewModel;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Anexos;

// =============================================================================
// Los anexos OFICIALES de Armonix, a la biblioteca de Auditoría de Casos.
//
// La biblioteca se llenaba a mano: 24 anexos guardados con el nombre comercial
// («Elite 5D») y sin la versión del plan, así que casi ningún caso encontraba el
// suyo. Aquí se importan los de las versiones de plan con más contratos activos,
// con el código interno y la versión como identidad («STAR15-70 v32»): es la misma
// llave con la que la ficha del caso los busca, y las tools de Auditoría (que filtran
// por CodigoPlan) no mezclan dos versiones del mismo plan.
//
// Reglas:
//  · Lo que ya está en la biblioteca NO se toca: si la clave ya existe, se salta.
//  · Solo se INSERTA (IAnexoIngestService.ImportarNuevoAsync): nunca se reutiliza un
//    contrato o un anexo existente.
//  · Corre dentro de la aplicación, que es donde están las credenciales de M-Files.
// =============================================================================

public sealed class ImportadorAnexosArmonix
{
    /// <summary>Lo que se guarda en CreatedBy: así se distingue lo importado de lo cargado a mano.</summary>
    public const string Marca = "armonix";

    public sealed class Item
    {
        public string Clave { get; init; } = string.Empty;
        public string Producto { get; init; } = string.Empty;
        public string CodigoPlan { get; init; } = string.Empty;
        public int Version { get; init; }
        public string Region { get; init; } = string.Empty;
        public int Contratos { get; init; }
        public string? Nombre { get; set; }
        public string Estado { get; set; } = "En cola";
        public string? Mensaje { get; set; }
        public double? Segundos { get; set; }
        public int? AnexoId { get; set; }
        public int? Coberturas { get; set; }
    }

    public sealed class Estado
    {
        public bool Corriendo { get; set; }
        public DateTime? Inicio { get; set; }
        public DateTime? Fin { get; set; }
        public string? Usuario { get; set; }
        public string? Error { get; set; }
        public List<Item> Items { get; set; } = new();
        public List<string> Contratos { get; set; } = new();
    }

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<ImportadorAnexosArmonix> _log;
    private readonly object _candado = new();
    private Estado _estado = new();
    private CancellationTokenSource _parar = new();

    /// <summary>Corta la importación: lo que ya empezó termina, lo que falta no arranca.</summary>
    public void Detener() { lock (_candado) if (_estado.Corriendo) _parar.Cancel(); }

    public ImportadorAnexosArmonix(IServiceScopeFactory scopes, IConfiguration config, ILogger<ImportadorAnexosArmonix> log)
    {
        _scopes = scopes; _config = config; _log = log;
    }

    public Estado Leer()
    {
        lock (_candado)
            return new Estado
            {
                Corriendo = _estado.Corriendo, Inicio = _estado.Inicio, Fin = _estado.Fin, Usuario = _estado.Usuario,
                Error = _estado.Error, Contratos = _estado.Contratos.ToList(),
                Items = _estado.Items.Select(i => new Item
                {
                    Clave = i.Clave, Producto = i.Producto, CodigoPlan = i.CodigoPlan, Version = i.Version, Region = i.Region,
                    Contratos = i.Contratos, Nombre = i.Nombre, Estado = i.Estado, Mensaje = i.Mensaje,
                    Segundos = i.Segundos, AnexoId = i.AnexoId, Coberturas = i.Coberturas
                }).ToList()
            };
    }

    /// <summary>Arranca la importación en segundo plano. False si ya hay una corriendo.</summary>
    public bool Iniciar(int cuantos, string? usuario)
    {
        lock (_candado)
        {
            if (_estado.Corriendo) return false;
            _estado = new Estado { Corriendo = true, Inicio = DateTime.UtcNow, Usuario = usuario };
            _parar = new CancellationTokenSource();
        }
        _ = Task.Run(async () =>
        {
            try { await CorrerAsync(Math.Clamp(cuantos, 1, 500), usuario); }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Armonix→Biblioteca] La importación se cortó.");
                lock (_candado) _estado.Error = "La importación se cortó: " + ex.Message;
            }
            finally
            {
                lock (_candado) { _estado.Corriendo = false; _estado.Fin = DateTime.UtcNow; }
            }
        });
        return true;
    }

    /// <summary>La clave con la que se guarda un anexo importado.</summary>
    public static string ClaveDe(string codigoPlan, int version) => $"{codigoPlan.Trim()} v{version}";

    private async Task CorrerAsync(int cuantos, string? usuario)
    {
        var creador = $"{Marca}|{usuario}";
        var planes = await PlanesConMasContratosAsync(cuantos);
        lock (_candado) _estado.Items = planes;

        // Lo que ya está en la biblioteca, con esa misma clave, no se toca.
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OCRDbContext>();
            var claves = planes.Select(p => p.Clave).ToList();
            var existentes = await db.Anexo.AsNoTracking().Where(a => claves.Contains(a.CodigoPlan))
                .Select(a => a.CodigoPlan).ToListAsync();
            foreach (var p in planes.Where(p => existentes.Contains(p.Clave)))
                Marcar(p, "Ya estaba", "Esa versión ya está en la biblioteca: no se toca.");
        }

        // Qué documentos tiene cada plan en Armonix.
        var docs = new Dictionary<string, IReadOnlyList<DocumentoArmonix>>();
        foreach (var p in planes.Where(p => p.Estado == "En cola"))
        {
            using var scope = _scopes.CreateScope();
            var armonix = scope.ServiceProvider.GetRequiredService<IContratoArmonixService>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                docs[p.Clave] = await armonix.DocumentosDelPlanAsync(
                    new PlanDelCaso(p.Region, p.Producto, p.CodigoPlan, p.Version, p.Nombre), cts.Token);
            }
            catch (Exception ex) { Marcar(p, "Error", "No se pudo consultar Armonix: " + ex.Message); }
            if (p.Estado == "En cola" && (!docs.TryGetValue(p.Clave, out var d) || d.All(x => x.Tipo != ContratoArmonixService.TipoPlan)))
                Marcar(p, "Sin documento", "Armonix no tiene el anexo de esta versión.");
        }

        // 1) Los contratos base (cláusulas y exclusiones), una vez cada uno.
        var contratoPorDocumento = new Dictionary<string, int?>();
        var contratos = docs.Values.SelectMany(d => d).Where(d => d.Tipo == ContratoArmonixService.TipoContrato)
            .GroupBy(d => d.Clave).Select(g => g.First()).ToList();
        foreach (var c in contratos)
        {
            contratoPorDocumento[c.Clave] = await ContratoAsync(c, creador);
        }

        // 2) Los anexos de cada plan, de dos en dos.
        using var turno = new SemaphoreSlim(2, 2);
        await Task.WhenAll(planes.Where(p => p.Estado == "En cola").Select(async p =>
        {
            await turno.WaitAsync();
            try
            {
                if (_parar.IsCancellationRequested) { Marcar(p, "Detenido", "Se detuvo la importación antes de empezar este."); return; }
                var anexo = docs[p.Clave].First(x => x.Tipo == ContratoArmonixService.TipoPlan);
                var contrato = docs[p.Clave].FirstOrDefault(x => x.Tipo == ContratoArmonixService.TipoContrato);
                int? contratoId = contrato != null && contratoPorDocumento.TryGetValue(contrato.Clave, out var cid) ? cid : null;
                await AnexoAsync(p, anexo, contratoId, creador);
            }
            finally { turno.Release(); }
        }));
    }

    private async Task<int?> ContratoAsync(DocumentoArmonix doc, string creador)
    {
        var etiqueta = doc.Url ?? doc.Clave;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OCRDbContext>();

        // Ya importado antes: se reusa ESE (el importado), nunca uno cargado a mano.
        var archivo = ("armonix: " + doc.Clave);
        if (archivo.Length > 300) archivo = archivo[..300];
        var previo = await db.AnexoIngesta.AsNoTracking()
            .Where(i => i.Archivo == archivo && i.Estado == "GUARDADO" && i.ContratoId != null)
            .OrderByDescending(i => i.Id).Select(i => i.ContratoId).FirstOrDefaultAsync();
        if (previo != null)
        {
            lock (_candado) _estado.Contratos.Add($"{etiqueta}: ya importado (contrato {previo}).");
            return previo;
        }

        var reloj = Stopwatch.StartNew();
        try
        {
            var armonix = scope.ServiceProvider.GetRequiredService<IContratoArmonixService>();
            var ingest = scope.ServiceProvider.GetRequiredService<IAnexoIngestService>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            var arch = await armonix.ArchivoDeAsync(doc, cts.Token);
            if (arch == null)
            {
                lock (_candado) _estado.Contratos.Add($"{etiqueta}: Armonix no lo entregó.");
                return null;
            }
            var res = await ingest.ImportarNuevoAsync(Archivo(arch, "contrato-base"),
                new ImportacionAnexo(true, "Contrato base " + doc.Plan.Producto, null, doc.Plan.Producto, null, null,
                                     TipoContratoDe(doc.Plan.Producto), doc.Clave), creador, cts.Token);
            lock (_candado)
                _estado.Contratos.Add(res.Estado == "GUARDADO"
                    ? $"{etiqueta}: guardado (contrato {res.ContratoId}, {res.Clausulas} cláusulas, {res.Exclusiones} exclusiones, {reloj.Elapsed.TotalSeconds:0} s)."
                    : $"{etiqueta}: {res.Estado} — {string.Join("; ", res.Advertencias)}");
            return res.Estado == "GUARDADO" ? res.ContratoId : null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Armonix→Biblioteca] Contrato base {Doc}.", etiqueta);
            lock (_candado) _estado.Contratos.Add($"{etiqueta}: error — {ex.Message}");
            return null;
        }
    }

    private async Task AnexoAsync(Item p, DocumentoArmonix doc, int? contratoId, string creador)
    {
        var reloj = Stopwatch.StartNew();
        try
        {
            using var scope = _scopes.CreateScope();
            var armonix = scope.ServiceProvider.GetRequiredService<IContratoArmonixService>();
            var ingest = scope.ServiceProvider.GetRequiredService<IAnexoIngestService>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(12));

            Marcar(p, "Bajando el anexo");
            var arch = await armonix.ArchivoDeAsync(doc, cts.Token);
            if (arch == null) { Marcar(p, "Sin documento", "Armonix no entregó el archivo.", reloj); return; }

            Marcar(p, "Leyendo y estructurando");
            var res = await ingest.ImportarNuevoAsync(Archivo(arch, p.Clave),
                new ImportacionAnexo(false, p.Clave, p.Nombre, p.Producto, p.Version.ToString(), contratoId,
                                     TipoContratoDe(p.Producto), doc.Clave), creador, cts.Token);

            if (res.Estado == "GUARDADO")
            {
                p.AnexoId = res.AnexoIds.FirstOrDefault();
                p.Coberturas = res.Coberturas;
                var avisos = new List<string>();
                if (doc.OtraVersion) avisos.Add($"Armonix entregó el de la versión {doc.VersionDocumento}");
                if (contratoId == null) avisos.Add("sin contrato base vinculado");
                avisos.AddRange(res.Advertencias);
                Marcar(p, "Guardado", $"{res.Coberturas} coberturas, {res.Carencias} carencias, {res.Exclusiones} exclusiones"
                                     + (avisos.Count > 0 ? ". " + string.Join("; ", avisos) : "."), reloj);
            }
            else Marcar(p, "Error", string.Join("; ", res.Advertencias), reloj);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Armonix→Biblioteca] Anexo {Clave}.", p.Clave);
            Marcar(p, "Error", ex.Message, reloj);
        }
    }

    private static OcrFile Archivo(ArchivoArmonix a, string nombre)
    {
        var ext = a.Nombre.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ? ".docx" : ".pdf";
        return new OcrFile { FileName = nombre + ext, Extension = ext, Content = Convert.ToBase64String(a.Bytes), Url = string.Empty };
    }

    private static string TipoContratoDe(string producto) => producto.ToUpperInvariant() switch
    {
        "ONC" => "Oncologico",
        _ => "Individual"
    };

    private void Marcar(Item p, string estado, string? mensaje = null, Stopwatch? reloj = null)
    {
        lock (_candado)
        {
            p.Estado = estado;
            if (mensaje != null) p.Mensaje = mensaje;
            if (reloj != null) p.Segundos = Math.Round(reloj.Elapsed.TotalSeconds, 0);
        }
    }

    /// <summary>
    /// Las versiones de plan de IND, ONC y XPR (los productos con anexo en Armonix) con más
    /// contratos activos, con su región más frecuente y el nombre comercial de Pr02Planes.
    /// </summary>
    private async Task<List<Item>> PlanesConMasContratosAsync(int cuantos)
    {
        const string sql = @"
SELECT c.CodigoProducto, c.CodigoPlan, c.VersionPlan, UPPER(LTRIM(RTRIM(c.Region))) AS Region, COUNT(*) AS N
FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK)
WHERE c.CodigoEstadoContrato = 1 AND c.CodigoProducto IN ('IND','ONC','XPR')
GROUP BY c.CodigoProducto, c.CodigoPlan, c.VersionPlan, UPPER(LTRIM(RTRIM(c.Region)))";
        var filas = new List<(string Prod, string Plan, int Ver, string Reg, int N)>();
        await using (var cn = new SqlConnection(_config.GetConnectionString("SaludReclamos")))
        {
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                filas.Add((r.GetString(0).Trim(), r.GetString(1).Trim(), Convert.ToInt32(r[2]),
                           r.IsDBNull(3) ? "" : r.GetString(3), Convert.ToInt32(r[4])));
        }

        var top = filas.GroupBy(f => (f.Prod, f.Plan, f.Ver))
            .Select(g => new { g.Key, Total = g.Sum(x => x.N), Region = g.OrderByDescending(x => x.N).First().Reg })
            .OrderByDescending(x => x.Total).Take(cuantos).ToList();

        var items = top.Select(t => new Item
        {
            Clave = ClaveDe(t.Key.Plan, t.Key.Ver), Producto = t.Key.Prod, CodigoPlan = t.Key.Plan, Version = t.Key.Ver,
            Region = System.Globalization.CultureInfo.GetCultureInfo("es-EC").TextInfo.ToTitleCase(t.Region.ToLowerInvariant()),
            Contratos = t.Total
        }).ToList();

        // El nombre comercial, para enseñarlo y para elegir el plan si el PDF trae varios.
        await using (var cn = new SqlConnection(_config.GetConnectionString("SaludReclamos")))
        {
            await cn.OpenAsync();
            foreach (var it in items)
            {
                await using var cmd = new SqlCommand(@"SELECT TOP 1 NombreComercial, NombrePlan FROM Salud.dbo.Pr02Planes WITH (NOLOCK)
WHERE CodigoPlan = @plan AND VersionPlan = @ver AND CodigoProducto = @prod", cn) { CommandTimeout = 20 };
                cmd.Parameters.Add(new SqlParameter("@plan", System.Data.SqlDbType.VarChar, 24) { Value = it.CodigoPlan });
                cmd.Parameters.Add(new SqlParameter("@ver", System.Data.SqlDbType.Int) { Value = it.Version });
                cmd.Parameters.Add(new SqlParameter("@prod", System.Data.SqlDbType.VarChar, 4) { Value = it.Producto });
                await using var r = await cmd.ExecuteReaderAsync();
                if (await r.ReadAsync())
                    it.Nombre = (r.IsDBNull(0) ? null : r.GetString(0)?.Trim()) is { Length: > 0 } nc ? nc
                              : r.IsDBNull(1) ? null : r.GetString(1)?.Trim();
            }
        }
        return items;
    }
}
