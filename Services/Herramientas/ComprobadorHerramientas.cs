using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Herramientas;

/// <summary>Lo que está roto en el catálogo de herramientas SQL del agente, para verlo en Calidad y no en un dictamen.</summary>
public sealed class ProblemaHerramienta
{
    public string Herramienta { get; init; } = "";
    public string Problema { get; init; } = "";
}

public sealed class EstadoHerramientas
{
    private readonly object _candado = new();
    private List<ProblemaHerramienta> _problemas = new();
    public DateTime? ComprobadoEn { get; private set; }
    public int Comprobadas { get; private set; }
    public IReadOnlyList<ProblemaHerramienta> Problemas { get { lock (_candado) return _problemas.ToList(); } }
    public void Poner(List<ProblemaHerramienta> problemas, int comprobadas, DateTime cuando)
    {
        lock (_candado) { _problemas = problemas; Comprobadas = comprobadas; ComprobadoEn = cuando; }
    }
}

/// <summary>
/// Comprueba al arrancar (y cada 6 horas) que cada herramienta SQL activa del agente tenga su conexión
/// configurada en la app y que su consulta compile en la base. Nació el 6-oct-2026: resolver_convenio_por_ruc
/// llevaba desde el 26-ago apuntando a una conexión que web-nexus-aud no tiene (73 fallas en 30 días) y nadie
/// lo vio hasta que un dictamen salió sin el convenio; consultar_ticket_sobre pedía una columna inexistente.
/// La consulta se compila con sp_describe_first_result_set: no se ejecuta ni escribe nada.
/// </summary>
public sealed class ComprobadorHerramientas : BackgroundService
{
    private static readonly TimeSpan Espera = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Cada = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly EstadoHerramientas _estado;
    private readonly ILogger<ComprobadorHerramientas> _log;

    public ComprobadorHerramientas(IServiceScopeFactory scopes, IConfiguration config, EstadoHerramientas estado, ILogger<ComprobadorHerramientas> log)
    {
        _scopes = scopes; _config = config; _estado = estado; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(Espera, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await ComprobarAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "No se pudo comprobar el catálogo de herramientas."); }
            try { await Task.Delay(Cada, ct); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task ComprobarAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OCRDbContext>();
        var habilitadas = await db.OPAIModelTool.AsNoTracking().Where(m => m.IsEnabled).Select(m => m.ToolCode).Distinct().ToListAsync(ct);
        var tools = await db.OPAITool.AsNoTracking()
            .Where(t => t.IsActive && t.BindingType == "Sql" && habilitadas.Contains(t.Code))
            .Select(t => new { t.Code, t.BindingConfig }).ToListAsync(ct);

        var problemas = new List<ProblemaHerramienta>();
        foreach (var t in tools)
        {
            ct.ThrowIfCancellationRequested();
            string? conexion = null, consulta = null;
            try
            {
                using var j = JsonDocument.Parse(t.BindingConfig ?? "{}");
                if (j.RootElement.TryGetProperty("connection", out var c) && c.ValueKind == JsonValueKind.String) conexion = c.GetString();
                if (j.RootElement.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String) consulta = q.GetString();
            }
            catch (JsonException) { problemas.Add(new() { Herramienta = t.Code, Problema = "Su configuración no es un JSON válido." }); continue; }
            if (string.IsNullOrWhiteSpace(consulta)) { problemas.Add(new() { Herramienta = t.Code, Problema = "No tiene consulta." }); continue; }
            conexion = string.IsNullOrWhiteSpace(conexion) ? "SaludConsultas" : conexion;
            var cs = _config.GetConnectionString(conexion);
            if (string.IsNullOrWhiteSpace(cs)) { problemas.Add(new() { Herramienta = t.Code, Problema = $"Usa la conexión «{conexion}», que esta app no tiene configurada." }); continue; }
            var error = await CompilaAsync(cs, consulta, ct);
            if (error != null) problemas.Add(new() { Herramienta = t.Code, Problema = $"Su consulta no compila en la base ({conexion}): {error}" });
        }
        _estado.Poner(problemas, tools.Count, DateTime.UtcNow);
        if (problemas.Count > 0)
            _log.LogWarning("Catálogo de herramientas: {N} con problemas: {Lista}", problemas.Count, string.Join(" | ", problemas.Select(p => p.Herramienta + ": " + p.Problema)));
    }

    /// <summary>Compila la consulta sin ejecutarla. Null si compila; si no, el mensaje de la base.</summary>
    public static async Task<string?> CompilaAsync(string connectionString, string consulta, CancellationToken ct)
    {
        var parametros = Regex.Matches(consulta, @"@([A-Za-z_][A-Za-z0-9_]*)").Select(m => m.Groups[1].Value).Distinct().ToList();
        var decl = string.Join(", ", parametros.Select(p => "@" + p + " nvarchar(400)"));
        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 20;
            cmd.CommandText = "EXEC sp_describe_first_result_set @tsql = @t, @params = @p";
            cmd.Parameters.Add(new SqlParameter("@t", System.Data.SqlDbType.NVarChar, -1) { Value = consulta });
            cmd.Parameters.Add(new SqlParameter("@p", System.Data.SqlDbType.NVarChar, -1) { Value = decl });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return null;
        }
        catch (SqlException ex) { return ex.Message.Split('\n')[0].Trim(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "no se pudo conectar: " + ex.Message.Split('\n')[0].Trim(); }
    }
}
