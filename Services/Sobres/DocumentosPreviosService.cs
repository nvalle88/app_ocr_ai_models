using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Documents;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Sobres;

// =============================================================================
// Los soportes (historia clínica, receta, orden, informe…) que el paciente envió en sus sobres de los últimos 90 días. El
// cliente manda un documento una sola vez y Nexus lo pedía de nuevo: se devolvía el sobre por un papel que ya estaba en otro.
// Medido el 26-oct-2026: el 77 % de los casos (30 de 39) tiene sobres anteriores en 90 días; la mitad de los archivos que sube
// el cliente son «Soportes» (3.356 de 6.657) y el 72 % de los sobres trae al menos uno.
//   · Los sobres y sus archivos: bdd_MessageBroker.dbo.Sobre (NumeroPersonaBeneficiario = el paciente, 39 de 39). ListaFichero
//     dice, por archivo y en orden, si es «Facturas» o «Soportes».
//   · El archivo está en M-Files como «NA-…-Región-Producto-Contrato-N.ext»: N es su posición en ListaFichero (56 de 56 sobres,
//     también los de extensiones mezcladas). Así se trae solo el soporte, sin las facturas.
// No se leen (no hay OCR ni modelo): se muestran al auditor, y el dictamen sabe que existen antes de pedir una devolución.
// La vigencia es 90 días para todo documento, por ahora; se ajusta por tipo cuando Auditoría Médica la defina.
// =============================================================================

public sealed class SoportePrevio
{
    /// <summary>Su lugar en el sobre (1, 2, …): el N de su nombre en M-Files.</summary>
    public int Posicion { get; set; }
    public string Extension { get; set; } = "";
    public bool EsPdf => Extension.Equals("pdf", StringComparison.OrdinalIgnoreCase);
}

public sealed class SobrePrevio
{
    public string NumeroSobre { get; set; } = "";
    public DateTime Enviado { get; set; }
    /// <summary>Lo que escribió el cliente al enviarlo (su diagnóstico, con sus palabras).</summary>
    public string? DiagnosticoCliente { get; set; }
    public List<SoportePrevio> Soportes { get; set; } = new();
    public int Facturas { get; set; }
    /// <summary>De Armonix (si ya se liquidó): sus diagnósticos, si alguno es el de este sobre, y cómo terminó.</summary>
    public List<string> Diagnosticos { get; set; } = new();
    public bool MismoDx { get; set; }
    public string? Estado { get; set; }
}

public sealed class DocumentosPrevios
{
    public DateTime Referencia { get; set; }
    public int Dias { get; set; }
    /// <summary>Los sobres con soportes, los del mismo diagnóstico primero y luego del más nuevo al más viejo.</summary>
    public List<SobrePrevio> Sobres { get; set; } = new();
    public int Soportes => Sobres.Sum(s => s.Soportes.Count);
    public int SobresMismoDx => Sobres.Count(s => s.MismoDx);
}

public sealed class DocumentosPreviosService
{
    /// <summary>Cuánto vale un documento enviado antes: 90 días para todos, hasta que Auditoría Médica defina uno por tipo.</summary>
    public const int DiasVigencia = 90;

    /// <summary>
    /// Encendido solo con «DocumentosPrevios:Habilitado = true» (en Azure, DocumentosPrevios__Habilitado): apagado, no se registra
    /// el servicio, el caso no pide nada y el dictamen y el chat no reciben el aviso. Así se publica sin verse hasta probarlo.
    /// </summary>
    public static bool Habilitado(IConfiguration c) => c.GetValue<bool>("DocumentosPrevios:Habilitado");

    private readonly IConfiguration _config;
    private readonly ArmonixDocumentProvider _mfiles;
    private readonly IMemoryCache _cache;
    private readonly ILogger<DocumentosPreviosService> _log;

    public DocumentosPreviosService(IConfiguration config, ArmonixDocumentProvider mfiles, IMemoryCache cache, ILogger<DocumentosPreviosService> log)
    {
        _config = config; _mfiles = mfiles; _cache = cache; _log = log;
    }

    /// <summary>
    /// Los sobres del paciente con soportes en los <see cref="DiasVigencia"/> días antes de este sobre (o de hoy, si el broker no
    /// lo tiene). <paramref name="atenciones"/>: su historial de Armonix, para el diagnóstico y el estado de cada sobre. Null si
    /// el broker no responde.
    /// </summary>
    public async Task<DocumentosPrevios?> DelPacienteAsync(int persona, string? numeroSobre, IReadOnlyList<AtencionPrevia>? atenciones,
                                                           CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs) || persona <= 0) return null;
        var sobre = (numeroSobre ?? "").Trim().ToUpperInvariant();
        var clave = $"docprev:v1:{persona}|{sobre}";
        if (!forzar && _cache.TryGetValue(clave, out DocumentosPrevios? guardado) && guardado != null) return ConHistorial(guardado, atenciones);
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            // La fecha de referencia: cuándo llegó este sobre (el broker la tiene); si no, hoy.
            DateTime referencia = DateTime.Now;
            if (sobre.Length > 0)
            {
                await using var c0 = new SqlCommand("SELECT TOP 1 FechaCreacion FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroSobre = @s ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
                c0.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = sobre });
                if (await c0.ExecuteScalarAsync(ct) is DateTime f) referencia = f;
            }
            await using var cmd = new SqlCommand(
                @"SELECT NumeroSobre, FechaCreacion, CONVERT(nvarchar(max), ListaFichero), DiagnosticoCliente
                  FROM dbo.Sobre WITH (NOLOCK)
                  WHERE NumeroPersonaBeneficiario = @p AND NumeroSobre <> @s AND ISNULL(Eliminar, 0) = 0
                    AND FechaCreacion < @ref AND FechaCreacion >= DATEADD(day, -@dias, @ref)
                  ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
            cmd.Parameters.Add(new SqlParameter("@p", System.Data.SqlDbType.Int) { Value = persona });
            cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = sobre });
            cmd.Parameters.Add(new SqlParameter("@ref", System.Data.SqlDbType.DateTime2) { Value = referencia });
            cmd.Parameters.Add(new SqlParameter("@dias", System.Data.SqlDbType.Int) { Value = DiasVigencia });
            var res = new DocumentosPrevios { Referencia = referencia, Dias = DiasVigencia };
            await using (var rd = await cmd.ExecuteReaderAsync(ct))
                while (await rd.ReadAsync(ct))
                {
                    var s = new SobrePrevio
                    {
                        NumeroSobre = rd.GetString(0).Trim(), Enviado = rd.GetDateTime(1),
                        DiagnosticoCliente = rd.IsDBNull(3) ? null : Limpio(rd.GetString(3)),
                    };
                    (s.Soportes, s.Facturas) = Archivos(rd.IsDBNull(2) ? null : rd.GetString(2));
                    if (s.Soportes.Count > 0) res.Sobres.Add(s);
                }
            _cache.Set(clave, res, TimeSpan.FromMinutes(30));
            return ConHistorial(res, atenciones);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudieron leer los sobres anteriores de la persona {Persona}.", persona);
            return null;
        }
    }

    /// <summary>Los soportes y cuántas facturas, de la lista de archivos del broker (en orden: la posición es el N de M-Files).</summary>
    public static (List<SoportePrevio> Soportes, int Facturas) Archivos(string? listaFichero)
    {
        var soportes = new List<SoportePrevio>();
        var facturas = 0;
        if (string.IsNullOrWhiteSpace(listaFichero)) return (soportes, 0);
        try
        {
            using var d = JsonDocument.Parse(listaFichero);
            if (d.RootElement.ValueKind != JsonValueKind.Array) return (soportes, 0);
            var i = 0;
            foreach (var a in d.RootElement.EnumerateArray())
            {
                i++;
                var tipo = a.TryGetProperty("TipoDocumento", out var t) ? t.GetString() : null;
                if (string.Equals(tipo, "Facturas", StringComparison.OrdinalIgnoreCase)) { facturas++; continue; }
                var ext = a.TryGetProperty("ExtensionArchivo", out var e) ? (e.GetString() ?? "").Trim().TrimStart('.').ToLowerInvariant() : "";
                soportes.Add(new SoportePrevio { Posicion = i, Extension = ext == "jpeg" ? "jpg" : ext });
            }
        }
        catch (JsonException) { /* una lista dañada: el sobre no aporta soportes */ }
        return (soportes, facturas);
    }

    /// <summary>El diagnóstico y el estado de cada sobre, de su historial en Armonix; y el orden: mismo diagnóstico primero.</summary>
    public static DocumentosPrevios ConHistorial(DocumentosPrevios d, IReadOnlyList<AtencionPrevia>? atenciones)
    {
        var copia = new DocumentosPrevios { Referencia = d.Referencia, Dias = d.Dias };
        foreach (var s in d.Sobres)
        {
            var at = atenciones?.Where(a => string.Equals(a.Sobre, s.NumeroSobre, StringComparison.OrdinalIgnoreCase)).ToList() ?? new();
            copia.Sobres.Add(new SobrePrevio
            {
                NumeroSobre = s.NumeroSobre, Enviado = s.Enviado, DiagnosticoCliente = s.DiagnosticoCliente, Soportes = s.Soportes, Facturas = s.Facturas,
                Diagnosticos = at.SelectMany(a => a.Diagnosticos).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                MismoDx = at.Any(a => a.MismoDx.Count > 0),
                Estado = at.Count == 0 ? null : at.All(a => a.Pagado <= 0 && a.NoCubierto > 0) ? "negado" : "liquidado",
            });
        }
        copia.Sobres = copia.Sobres.OrderBy(s => s.MismoDx ? 0 : 1).ThenByDescending(s => s.Enviado).ToList();
        return copia;
    }

    /// <summary>
    /// Un soporte de un sobre anterior, para el visor: solo si el sobre es del paciente y en esa posición hay un soporte (no una
    /// factura). El nombre real sale de M-Files (el que termina en «-N.ext»). Null si no corresponde o M-Files no responde.
    /// </summary>
    public async Task<(byte[] Bytes, string Nombre)?> AbrirSoporteAsync(int persona, string numeroSobre, int posicion, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs) || persona <= 0 || posicion <= 0 || string.IsNullOrWhiteSpace(numeroSobre)) return null;
        var sobre = numeroSobre.Trim().ToUpperInvariant();
        string? lista;
        await using (var cn = new SqlConnection(cs))
        {
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT TOP 1 CONVERT(nvarchar(max), ListaFichero) FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroSobre = @s AND NumeroPersonaBeneficiario = @p", cn) { CommandTimeout = 20 };
            cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = sobre });
            cmd.Parameters.Add(new SqlParameter("@p", System.Data.SqlDbType.Int) { Value = persona });
            lista = await cmd.ExecuteScalarAsync(ct) as string;
        }
        if (lista == null || !Archivos(lista).Soportes.Any(s => s.Posicion == posicion)) return null;
        var clave = $"docprev-nombres:{sobre}";
        if (!_cache.TryGetValue(clave, out IReadOnlyList<string>? nombres) || nombres == null)
        {
            nombres = await _mfiles.ListarDocumentosAsync(new SobreDocumentosFilter { NumeroSobre = sobre }, ct);
            _cache.Set(clave, nombres, TimeSpan.FromMinutes(30));
        }
        var nombre = nombres.FirstOrDefault(n => Regex.IsMatch(n, $@"-{posicion}\.[A-Za-z0-9]+$", RegexOptions.None, TimeSpan.FromSeconds(1)));
        if (nombre == null) return null;
        var bytes = await _mfiles.DescargarArchivoAsync(nombre, ct);
        return bytes == null ? null : (bytes, nombre);
    }

    /// <summary>Para el modelo (dictamen y chat): qué soportes llegaron antes y qué hacer con eso. Null si no hay.</summary>
    public static string? TextoParaModelo(DocumentosPrevios? d)
    {
        if (d == null || d.Sobres.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"## Soportes que el paciente envió en sus sobres de los últimos {d.Dias} días (no leídos: el auditor los ve en «Documentos de sobres anteriores»)");
        foreach (var s in d.Sobres.Take(8))
            sb.AppendLine($"- {s.NumeroSobre} del {s.Enviado.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}: {s.Soportes.Count} soporte{(s.Soportes.Count == 1 ? "" : "s")}"
                          + (s.MismoDx ? " · MISMO diagnóstico que este sobre" : s.Diagnosticos.Count > 0 ? $" · diagnóstico {string.Join(", ", s.Diagnosticos.Take(3))}" : "")
                          + (s.DiagnosticoCliente != null ? $" · el cliente escribió: «{Recortar(s.DiagnosticoCliente, 120)}»" : "") + ".");
        if (d.Sobres.Count > 8) sb.AppendLine($"- y {d.Sobres.Count - 8} sobre{(d.Sobres.Count - 8 == 1 ? "" : "s")} más.");
        sb.AppendLine("- Si este sobre no trae la historia clínica, la receta, la orden o el informe, pudo enviarlos en esos sobres: NO pidas la devolución por ese documento; di que el auditor revise los soportes de esos sobres (cítalos por su número y fecha).");
        return sb.ToString().TrimEnd();
    }

    private static string Limpio(string s) => Regex.Replace(s, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
    private static string Recortar(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
}
