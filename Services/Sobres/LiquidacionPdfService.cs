using System.Net.Http.Json;
using app_tramites.Services.Ai.Tools;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Sobres;

/// <summary>
/// La liquidación de un reclamo en PDF, la misma carta que recibe el afiliado: la genera api-armonix
/// (<c>POST /api/reclamos/generarPdf</c>, el servicio que usa el reembolso automático para adjuntarla al ticket como
/// «{reclamo}-{alcance}.pdf»). Generarla solo LEE (reclamo, detalle, órdenes de pago); no marca nada como impreso.
/// Solo se entrega si el reclamo es del paciente del caso: el contrato se toma de la base, nunca del navegador.
/// </summary>
public sealed class LiquidacionPdfService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ISaludsaTokenProvider _token;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LiquidacionPdfService> _log;

    public LiquidacionPdfService(IConfiguration config, IHttpClientFactory http, ISaludsaTokenProvider token, IMemoryCache cache,
                                 ILogger<LiquidacionPdfService> log)
    {
        _config = config; _http = http; _token = token; _cache = cache; _log = log;
    }

    /// <summary>El PDF de la liquidación del reclamo y alcance, si es del paciente. Null si no es suyo o si Armonix no lo devuelve.</summary>
    public async Task<byte[]?> DelPacienteAsync(int personaNumero, long reclamo, int alcance, CancellationToken ct)
    {
        var clave = $"liq-pdf:{personaNumero}:{reclamo}:{alcance}";
        if (_cache.TryGetValue(clave, out byte[]? guardado) && guardado != null) return guardado;

        var contrato = await ContratoDelReclamoAsync(personaNumero, reclamo, alcance, ct);
        if (contrato == null) return null;
        var baseUrl = (_config["Saludsa:BaseUrls:ApiArmonix"] ?? "").TrimEnd('/');
        if (baseUrl.Length == 0) return null;

        var headers = await _token.GetAuthHeadersAsync(ct);
        using var http = _http.CreateClient("SaludsaInternalApi");
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/reclamos/generarPdf")
        {
            // isNuevaCarta: la carta actual, la que se adjunta hoy al afiliado (ReembolsoAutomaticoServices).
            Content = JsonContent.Create(new { CodigoContrato = contrato.Value, NumeroReclamo = reclamo, NumeroAlcance = alcance, isNuevaCarta = true })
        };
        foreach (var (nombre, valor) in headers) msg.Headers.TryAddWithoutValidation(nombre, valor);
        using var resp = await http.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode)
        {
            _log.LogWarning("api-armonix generarPdf respondió {Estado} para el reclamo {Reclamo}-{Alcance}.", (int)resp.StatusCode, reclamo, alcance);
            return null;
        }
        var pdf = await resp.Content.ReadAsByteArrayAsync(ct);
        if (pdf.Length < 5 || pdf[0] != '%' || pdf[1] != 'P' || pdf[2] != 'D' || pdf[3] != 'F') return null;
        _cache.Set(clave, pdf, TimeSpan.FromMinutes(30));
        return pdf;
    }

    /// <summary>El CodigoContrato del reclamo, solo si el reclamo es de esa persona.</summary>
    private async Task<long?> ContratoDelReclamoAsync(int personaNumero, long reclamo, int alcance, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = @"SELECT TOP 1 r.CodigoContrato FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
                            WHERE r.PersonaNumero = @persona AND r.NumeroReclamo = @reclamo AND r.NumeroAlcance = @alcance";
        cmd.Parameters.Add(new SqlParameter("@persona", System.Data.SqlDbType.Int) { Value = personaNumero });
        cmd.Parameters.Add(new SqlParameter("@reclamo", System.Data.SqlDbType.BigInt) { Value = reclamo });
        cmd.Parameters.Add(new SqlParameter("@alcance", System.Data.SqlDbType.Int) { Value = alcance });
        var r = await cmd.ExecuteScalarAsync(ct);
        return r == null || r == DBNull.Value ? null : Convert.ToInt64(r);
    }
}
