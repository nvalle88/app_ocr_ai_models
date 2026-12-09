using app_ocr_ai_models.Services.Auditoria;
using Microsoft.Data.SqlClient;

namespace app_ocr_ai_models.Services.TipoReembolso;

/// <summary>
/// Busca las facturas electrónicas de un sobre para el motor de tipo de reembolso: las claves de acceso escritas en sus
/// documentos, el detalle de cada una en el repositorio de comprobantes (SOLO LEE: el mismo GET que «Validar facturas»,
/// nunca el POST que pide la factura al SRI y la guarda) y el tipo de prestador del emisor en el catálogo de convenios.
/// Si algo no responde, el sobre sigue sin esas facturas: el motor no decide por ellas y nada se rompe.
/// </summary>
public sealed class LectorFacturasSobre
{
    private readonly RepositorioComprobantes _repo;
    private readonly IConfiguration _config;
    private readonly ILogger<LectorFacturasSobre> _log;

    public LectorFacturasSobre(RepositorioComprobantes repo, IConfiguration config, ILogger<LectorFacturasSobre> log)
    { _repo = repo; _config = config; _log = log; }

    public async Task<List<FacturaElectronica>> LeerAsync(IReadOnlyList<(string Nombre, string Texto)> documentos, CancellationToken ct)
    {
        var claves = documentos.SelectMany(d => ResumenFacturas.Claves(d.Texto)).Distinct().Take(20).ToList();
        if (claves.Count == 0) return new();
        List<FacturaEnRepositorio> leidas;
        try { leidas = await _repo.ConsultarAsync(claves, ct, conSri: false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[TipoReembolso] No se pudo leer el repositorio de comprobantes.");
            return new();
        }
        var tipos = await TiposPrestadorAsync(ct);
        return leidas.Where(f => f.Existe == true)
                     .Select(f => new FacturaElectronica(f.Clave, f.Ruc, f.Emisor,
                                                         f.Ruc != null && tipos.TryGetValue(f.Ruc.Trim(), out var t) ? t : null,
                                                         f.Lineas.Select(l => new RenglonFactura(l.Descripcion, l.Cantidad, l.Valor ?? 0m,
                                                                                                  CobroRenglon.Clase(l.Descripcion))).ToList()))
                     .ToList();
    }

    // El tipo de prestador de cada RUC con convenio (el más frecuente entre sus convenios, prefiriendo los activos). Se lee
    // una vez cada 6 horas: cambia poco.
    private static Dictionary<string, string> _tipos = new(StringComparer.Ordinal);
    private static DateTime _tiposHasta = DateTime.MinValue;
    private static readonly SemaphoreSlim _candado = new(1, 1);

    private async Task<Dictionary<string, string>> TiposPrestadorAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow < _tiposHasta) return _tipos;
        await _candado.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < _tiposHasta) return _tipos;
            var cs = _config.GetConnectionString("SaludReclamos");
            if (string.IsNullOrWhiteSpace(cs)) return _tipos;
            var filas = new List<(string Ruc, string Tipo, bool Activo)>();
            await using (var cn = new SqlConnection(cs))
            {
                await cn.OpenAsync(ct);
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 30;
                cmd.CommandText = @"SET LOCK_TIMEOUT 5000; SET DEADLOCK_PRIORITY LOW;
                                    SELECT REPLACE(RTRIM(LTRIM(Rucins)), ' ', ''), RTRIM(LTRIM(TipoPrestador)), EstadoConvenio
                                    FROM Salud.dbo.Co03Convenio WITH (NOLOCK)
                                    WHERE Rucins IS NOT NULL AND TipoPrestador IS NOT NULL";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    if (r[0] is string ruc && ruc.Length == 13 && r[1] is string tipo && tipo.Length > 0)
                        filas.Add((ruc, tipo, r[2] != DBNull.Value && Convert.ToInt32(r[2]) == 1));
            }
            _tipos = filas.GroupBy(f => f.Ruc, StringComparer.Ordinal)
                          .ToDictionary(g => g.Key, g => g.GroupBy(f => f.Tipo).OrderByDescending(x => x.Count(f => f.Activo))
                                                         .ThenByDescending(x => x.Count()).First().Key, StringComparer.Ordinal);
            _tiposHasta = DateTime.UtcNow.AddHours(6);
            return _tipos;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[TipoReembolso] No se pudo leer el catálogo de convenios.");
            _tiposHasta = DateTime.UtcNow.AddMinutes(10);
            return _tipos;
        }
        finally { _candado.Release(); }
    }
}
