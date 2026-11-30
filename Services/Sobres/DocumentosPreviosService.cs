using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Documents;
using Azure;
using Azure.AI.DocumentIntelligence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using UglyToad.PdfPig;

namespace app_ocr_ai_models.Services.Sobres;

// =============================================================================
// Los sobres que el paciente envió en los últimos 12 meses, por todas sus fichas de Armonix con la misma cédula, con todos sus
// documentos: los soportes (historia clínica, receta, orden, informe…) y las facturas. El cliente manda un documento una sola vez y Nexus lo pedía de nuevo: el
// 96 % de los dictámenes reales dice que falta algo (174 de 182, medido el 29-oct-2026) y 182 de esas 455 faltas son una historia
// clínica, un informe, una receta o una orden, que pueden estar en un sobre anterior.
//   · Los sobres y sus archivos: bdd_MessageBroker.dbo.Sobre (NumeroPersonaBeneficiario = el paciente). ListaFichero dice, por
//     archivo y en orden, si es «Facturas» o «Soportes»; no dice qué documento es (todos «General», sin metadatos).
//   · El archivo está en M-Files como «NA-…-Región-Producto-Contrato-N» (sin extensión): N es su posición en ListaFichero.
//   · Agrupados frente a los diagnósticos de este sobre: el mismo (categoría CIE-10), uno relacionado (el «grupo relacionado de
//     diagnósticos» de Armonix: Lr13Diagnosticos.GrupoDiagnostico → Lr07) y los demás.
//   · Buscar el que falta: cada documento se lee UNA vez (PDF con texto, gratis; escaneado o foto, con el OCR de la app) y se
//     guarda en disco; el tipo (historia clínica, receta, orden, informe…) sale de reglas sobre su texto, sin modelo.
// «Vigente» es 90 días para todo documento, por ahora: se ajusta por tipo cuando Auditoría Médica lo defina.
// =============================================================================

/// <summary>Un documento de un sobre anterior: un soporte o una factura.</summary>
public sealed class SoportePrevio
{
    /// <summary>Su lugar en el sobre (1, 2, …): el N de su nombre en M-Files.</summary>
    public int Posicion { get; set; }
    public string Extension { get; set; } = "";
    /// <summary>El broker lo marca como factura («TipoDocumento: Facturas»).</summary>
    public bool EsFactura { get; set; }
    public bool EsPdf => Extension.Equals("pdf", StringComparison.OrdinalIgnoreCase);
    public bool EsFoto => Extension.ToLowerInvariant() is "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp";
    /// <summary>Su nombre en M-Files («NA-2968072-Sierra-IND-4089310-3»): así se llama en la pantalla. Null si M-Files no respondió.</summary>
    public string? Nombre { get; set; }
    /// <summary>Si llegó por Zendesk después del envío (no está en M-Files): el id del adjunto en el ticket del sobre.</summary>
    public long? AdjuntoZendesk { get; set; }
    public bool DeZendesk => AdjuntoZendesk != null;
}

public sealed class SobrePrevio
{
    public string NumeroSobre { get; set; } = "";
    public DateTime Enviado { get; set; }
    /// <summary>Lo que escribió el cliente al enviarlo (su diagnóstico, con sus palabras).</summary>
    public string? DiagnosticoCliente { get; set; }
    /// <summary>Todos sus documentos, en su orden del broker: los soportes y las facturas.</summary>
    public List<SoportePrevio> Documentos { get; set; } = new();
    // De solo lectura: un «Soportes = { … }» no compila (se perdería en una lista que nadie guarda).
    public IReadOnlyList<SoportePrevio> Soportes => Documentos.Where(p => !p.EsFactura).ToList();
    public int Facturas => Documentos.Count(p => p.EsFactura);
    /// <summary>Sus diagnósticos: de Armonix si ya se liquidó; si no, los códigos que escribió el cliente.</summary>
    public List<string> Diagnosticos { get; set; } = new();
    /// <summary>mismo | relacionado | otro: frente a los diagnósticos de este sobre.</summary>
    public string Grupo { get; set; } = "otro";
    public bool MismoDx => Grupo == "mismo";
    public string? Estado { get; set; }
    /// <summary>Días entre este sobre y el del caso (antes o después).</summary>
    public int Dias { get; set; }
    /// <summary>
    /// Llegó DESPUÉS del sobre del caso: un caso que se audita tarde (o que se devolvió) puede tener lo que falta en un sobre que el
    /// paciente envió luego. Liquidaciones ya los muestra (12 meses desde hoy); sin esto, el dictamen mandaba a buscar aquí un
    /// sobre que este cajón no traía (NA-2887273, 10-nov-2026: NA-2995665 y NA-3033834).
    /// </summary>
    public bool Posterior { get; set; }
    public bool Vigente => Dias <= DocumentosPreviosService.DiasVigencia;
}

public sealed class DocumentosPrevios
{
    public DateTime Referencia { get; set; }
    /// <summary>La vigencia de un documento (días).</summary>
    public int Dias { get; set; }
    /// <summary>Hasta cuántos meses atrás se buscó.</summary>
    public int Meses { get; set; } = DocumentosPreviosService.MesesBusqueda;
    /// <summary>En cuántas fichas de Armonix (la misma cédula) se buscó.</summary>
    public int Fichas { get; set; } = 1;
    /// <summary>Todos sus sobres (también los que solo traen facturas): los del mismo diagnóstico, los relacionados y los demás;
    /// cada grupo del más nuevo al más viejo.</summary>
    public List<SobrePrevio> Sobres { get; set; } = new();
    /// <summary>Los diagnósticos de este sobre (los que definen «mismo» y «relacionado»).</summary>
    public List<string> DxDelCaso { get; set; } = new();
    /// <summary>Del catálogo de Armonix: el nombre de cada código y el título de su grupo relacionado.</summary>
    public Dictionary<string, string> NombresDx { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> GrupoDx { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Soportes => Sobres.Sum(s => s.Soportes.Count);
    public int Facturas => Sobres.Sum(s => s.Facturas);
    public int Documentos => Sobres.Sum(s => s.Documentos.Count);
    public int SobresMismoDx => Sobres.Count(s => s.Grupo == "mismo");
    public IEnumerable<SobrePrevio> DelGrupo(string g) => Sobres.Where(s => s.Grupo == g);

    /// <summary>«Vaginitis aguda (N760)», o el código solo si el catálogo no lo tiene.</summary>
    public string NombreDx(string codigo) =>
        NombresDx.TryGetValue(codigo, out var n) && n.Length > 0 ? $"{DocumentosPreviosService.Oracion(n)} ({codigo})" : codigo;
}

/// <summary>Un soporte de un sobre anterior ya leído: su id para la IA («D3»), qué es según sus palabras y su texto.</summary>
public sealed record CandidatoPrevio(string Id, SobrePrevio Sobre, SoportePrevio Soporte, string Tipo, string Texto);

/// <summary>Los soportes leídos para una búsqueda.</summary>
public sealed class LecturaPrevia
{
    public List<CandidatoPrevio> Candidatos { get; init; } = new();
    /// <summary>Cuántos documentos se revisaron, de cuántos sobres, y cuántos no se pudieron leer.</summary>
    public int Revisados { get; init; }
    public int Sobres { get; init; }
    public int SinTexto { get; init; }
    /// <summary>Documentos que no se revisaron (más de <see cref="DocumentosPreviosService.MaxDocumentosBusqueda"/>).</summary>
    public int Pendientes { get; init; }
    /// <summary>El nombre de cada diagnóstico de los sobres (catálogo de Armonix): una búsqueda por diagnóstico también los mira.</summary>
    public Dictionary<string, string> NombresDx { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Las notas y respuestas de los tickets de Zendesk de los sobres, y de cuántos sobres no se pudo leer el ticket.</summary>
    public List<NotaPrevia> Notas { get; init; } = new();
    public int SinZendesk { get; init; }
}

/// <summary>Un documento de un sobre anterior que puede ser el que falta.</summary>
public sealed class HallazgoPrevio
{
    public SobrePrevio Sobre { get; init; } = default!;
    public SoportePrevio Soporte { get; init; } = default!;
    /// <summary>Qué es, según su texto: «Historia clínica», «Receta»…, o «Documento».</summary>
    public string Tipo { get; init; } = "Documento";
    /// <summary>Por qué sirve: lo que dijo la IA o, sin ella, el renglón del documento que lo muestra.</summary>
    public string? Porque { get; init; }
    /// <summary>Lo cumple (coincide) o puede servir (parcial).</summary>
    public bool Coincide { get; init; }
    public int Puntos { get; init; }
    /// <summary>Ningún documento lo dice: salió porque una nota de Zendesk de su sobre lo nombra («medicina de alto costo»).</summary>
    public bool PorZendesk { get; init; }
}

/// <summary>Uno de los documentos que se buscan y lo que se encontró para él.</summary>
public sealed class PedidoPrevio
{
    public string Texto { get; init; } = "";
    public List<HallazgoPrevio> Hallazgos { get; init; } = new();
    /// <summary>Lo que dicen de él las notas y respuestas de Zendesk de los sobres anteriores («se devuelve por falta de…»).</summary>
    public List<NotaHallazgo> Notas { get; init; } = new();
    /// <summary>Encontró algo: un documento o una nota de Zendesk que lo dice. «No está» solo si no hay ninguno de los dos.</summary>
    public bool ConAlgo => Hallazgos.Count > 0 || Notas.Count > 0;
    /// <summary>
    /// El sobre del paciente que este pedido nombra por su número. Con él, «no se halló» se dice bien: es su sobre pero M-Files no
    /// devolvió sus documentos (NA-2347252, 10-nov-2026), no «no está en sus reembolsos».
    /// </summary>
    public SobreNombrado? Sobre { get; set; }
    /// <summary>Nombra con «NA-» un sobre que no es del paciente (o no existe).</summary>
    public bool SobreAjeno { get; set; }
}

/// <summary>Completa un pedido sin documentos con los de los sobres que sus notas de Zendesk nombran.</summary>
public static class PedidoPrevioExtensiones
{
    public static PedidoPrevio ConDocumentosDeSusNotas(this PedidoPrevio p, LecturaPrevia l, IReadOnlyCollection<string> tipos)
    {
        if (p.Hallazgos.Count == 0 && p.Notas.Count > 0) p.Hallazgos.AddRange(DocumentosPreviosService.DocumentosDeSusNotas(l, p.Notas, tipos));
        return p;
    }
}

/// <summary>El sobre que nombra un pedido: su número, cuándo llegó y si fue después del sobre del caso.</summary>
public sealed class SobreNombrado
{
    public string Numero { get; set; } = "";
    public DateTime Enviado { get; set; }
    public bool Posterior { get; set; }
}

/// <summary>Un documento que llegó por Zendesk DESPUÉS del envío del sobre: lo mandó el cliente cuando se lo pidieron, o lo
/// agregó el ejecutivo. No está en M-Files.</summary>
public sealed record AdjuntoPrevio(SobrePrevio Sobre, long Ticket, long Id, string Nombre, string Extension, bool DelAfiliado);

/// <summary>Una nota o respuesta del ticket de un sobre anterior, para buscar en ella.</summary>
public sealed record NotaPrevia(SobrePrevio Sobre, string Tipo, string? Autor, string? Cuando, string Texto);

/// <summary>Una nota de Zendesk que dice algo de lo que se busca (también como queda guardada en el caso).</summary>
public sealed class NotaHallazgo
{
    public string Sobre { get; set; } = "";
    public DateTime Enviado { get; set; }
    /// <summary>«Nota de …», «Respuesta al cliente» o «Se le pidieron documentos».</summary>
    public string Tipo { get; set; } = "";
    public string? Cuando { get; set; }
    /// <summary>El renglón de la nota que lo dice, completo.</summary>
    public string Frase { get; set; } = "";
    /// <summary>La nota entera (para «Ver nota completa»).</summary>
    public string? Texto { get; set; }
}

public sealed class BusquedaPrevia
{
    public List<PedidoPrevio> Pedidos { get; init; } = new();
    public int Revisados { get; init; }
    public int Sobres { get; init; }
    public int SinTexto { get; init; }
    public int Pendientes { get; init; }
    /// <summary>Cuántas notas y respuestas de Zendesk se leyeron, y de cuántos sobres no se pudo leer el ticket.</summary>
    public int NotasLeidas { get; init; }
    public int SinZendesk { get; init; }
    /// <summary>Lo decidió la IA (si no, las reglas sobre el texto); y, si la IA no respondió, por qué.</summary>
    public bool ConIa { get; init; }
    public string? AvisoIa { get; init; }
}

/// <summary>Un documento encontrado, como queda guardado en el caso.</summary>
public sealed class HallazgoGuardado
{
    public string Sobre { get; set; } = "";
    public DateTime Enviado { get; set; }
    public string Grupo { get; set; } = "otro";
    public int Dias { get; set; }
    /// <summary>El sobre llegó después del del caso (las guardadas antes de esto no lo traen: false).</summary>
    public bool Posterior { get; set; }
    public int Posicion { get; set; }
    public string Extension { get; set; } = "";
    public string? Nombre { get; set; }
    /// <summary>Si llegó por Zendesk: el id del adjunto en el ticket del sobre.</summary>
    public long? Adjunto { get; set; }
    /// <summary>Salió porque una nota de Zendesk de su sobre lo nombra (las guardadas antes de esto no lo traen: false).</summary>
    public bool PorZendesk { get; set; }
    public string Tipo { get; set; } = "Documento";
    public bool Coincide { get; set; }
    public string? Porque { get; set; }
}

public sealed class PedidoGuardado
{
    public string Texto { get; set; } = "";
    public List<HallazgoGuardado> Hallazgos { get; set; } = new();
    public List<NotaHallazgo> Notas { get; set; } = new();
    public SobreNombrado? Sobre { get; set; }
    public bool SobreAjeno { get; set; }
}

/// <summary>Una búsqueda guardada en el caso (nota «BusquedasSoportesPrevios»): no se pierde aunque el auditor la limpie.</summary>
public sealed class BusquedaGuardada
{
    public DateTime FechaUtc { get; set; }
    public string Usuario { get; set; } = "";
    public bool ConIa { get; set; }
    public int Revisados { get; set; }
    public int Sobres { get; set; }
    public int SinTexto { get; set; }
    public int Pendientes { get; set; }
    public int NotasLeidas { get; set; }
    public int SinZendesk { get; set; }
    public List<PedidoGuardado> Pedidos { get; set; } = new();
}

public sealed class DocumentosPreviosService
{
    /// <summary>Cuánto vale un documento enviado antes: 90 días para todos, hasta que Auditoría Médica defina uno por tipo.</summary>
    public const int DiasVigencia = 90;
    /// <summary>Hasta cuándo se busca: 12 meses, como el historial de Liquidaciones.</summary>
    public const int MesesBusqueda = 12;
    /// <summary>Cuántos documentos se leen en una búsqueda: los soportes y después las facturas, cada uno de los grupos más cercanos primero.</summary>
    public const int MaxDocumentosBusqueda = 60;
    /// <summary>Cuántos documentos llegados por Zendesk se leen en una búsqueda, además de los de M-Files.</summary>
    public const int MaxAdjuntosZendesk = 15;
    /// <summary>Cuántos documentos se bajan y leen a la vez la primera vez (con 4, 60 documentos tardaban 40 s; 30-oct-2026).</summary>
    public const int LecturasALaVez = 12;

    /// <summary>
    /// ¿Hay que leer las facturas para estos pedidos? Sí si alguno pide una factura o no nombra un tipo de documento clínico (un
    /// número, un medicamento, un prestador: puede estar en una factura). No si todos piden historia clínica, receta, orden,
    /// informe, epicrisis o certificado: una factura no es eso, y leerlas duplica la primera búsqueda.
    /// </summary>
    public static bool PidenFacturas(IEnumerable<string> pedidos) =>
        pedidos.Any(p => TiposBuscados(p) is var t && (t.Count == 0 || t.Contains(Factura)));

    /// <summary>
    /// Encendido solo con «DocumentosPrevios:Habilitado = true» (en Azure, DocumentosPrevios__Habilitado): apagado, no se registra
    /// el servicio, el caso no pide nada y el dictamen y el chat no reciben el aviso. Así se publica sin verse hasta probarlo.
    /// </summary>
    public static bool Habilitado(IConfiguration c) => c.GetValue<bool>("DocumentosPrevios:Habilitado");

    private readonly IConfiguration _config;
    private readonly ArmonixDocumentProvider _mfiles;
    private readonly OCRDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<DocumentosPreviosService> _log;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Candados = new();

    public DocumentosPreviosService(IConfiguration config, ArmonixDocumentProvider mfiles, OCRDbContext db, IMemoryCache cache, ILogger<DocumentosPreviosService> log)
    {
        _config = config; _mfiles = mfiles; _db = db; _cache = cache; _log = log;
    }

    // ── Los sobres ───────────────────────────────────────────────────────

    /// <summary>
    /// Los sobres del paciente, con todos sus documentos, en los <see cref="MesesBusqueda"/> meses antes de este sobre (o de hoy, si el broker no
    /// lo tiene) y los que llegaron después, hasta hoy (<see cref="SobrePrevio.Posterior"/>), de todas sus fichas (<paramref name="personas"/>: la del caso y las de su misma cédula). <paramref name="historial"/>:
    /// su historial de Armonix, para el diagnóstico y el estado de cada sobre y los diagnósticos de este. Null si el broker no responde.
    /// </summary>
    public async Task<DocumentosPrevios?> DelPacienteAsync(IReadOnlyCollection<int> personas, string? numeroSobre, HistorialPaciente? historial,
                                                           CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        var ps = personas.Where(p => p > 0).Distinct().OrderBy(p => p).Take(10).ToList();
        if (string.IsNullOrWhiteSpace(cs) || ps.Count == 0) return null;
        var sobre = (numeroSobre ?? "").Trim().ToUpperInvariant();
        var clave = $"docprev:v5:{string.Join(",", ps)}|{sobre}";
        try
        {
            DocumentosPrevios? leido = null;
            if (!forzar) _cache.TryGetValue(clave, out leido);
            if (leido == null)
            {
                leido = await LeerBrokerAsync(cs, ps, sobre, ct);
                _cache.Set(clave, leido, TimeSpan.FromMinutes(30));
            }
            var dxCaso = historial?.Cie10DelSobre ?? new List<string>();
            var codigos = dxCaso.Concat(historial?.Atenciones.SelectMany(a => a.Diagnosticos) ?? Enumerable.Empty<string>())
                                .Concat(leido.Sobres.SelectMany(s => CodigosDe(s.DiagnosticoCliente)));
            var (nombres, grupos) = await CatalogoAsync(codigos, ct);
            var d = ConHistorial(leido, historial?.Atenciones, dxCaso, grupos);
            d.Fichas = ps.Count;
            d.NombresDx = nombres;
            return d;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudieron leer los sobres anteriores de {Personas}.", string.Join(",", ps));
            return null;
        }
    }

    private static async Task<DocumentosPrevios> LeerBrokerAsync(string cs, IReadOnlyList<int> personas, string sobre, CancellationToken ct)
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
        // «Eliminar = 1» NO es un sobre anulado: el broker lo marca al borrar su copia temporal en el SFTP después de procesarlo
        // (estado Archivos_Eliminados, el 93 % de los sobres de 90 días); los documentos siguen en M-Files. No cuentan los que
        // no terminaron de llegar (Prerecibido) ni los reversados.
        var nombres = personas.Select((_, i) => "@p" + i).ToList();
        await using var cmd = new SqlCommand(
            $@"SELECT NumeroSobre, FechaCreacion, CONVERT(nvarchar(max), ListaFichero), DiagnosticoCliente
               FROM dbo.Sobre WITH (NOLOCK)
               WHERE NumeroPersonaBeneficiario IN ({string.Join(",", nombres)}) AND NumeroSobre <> @s
                 AND ISNULL(Estado, '') NOT IN ('Prerecibido', 'Reversado_Armonix', 'Reversado_Mfiles', 'Error_ReversandoMFiles')
                 AND FechaCreacion >= DATEADD(month, -@meses, @ref)
               ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 30 };
        for (var i = 0; i < personas.Count; i++) cmd.Parameters.Add(new SqlParameter(nombres[i], System.Data.SqlDbType.Int) { Value = personas[i] });
        cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = sobre });
        cmd.Parameters.Add(new SqlParameter("@ref", System.Data.SqlDbType.DateTime2) { Value = referencia });
        cmd.Parameters.Add(new SqlParameter("@meses", System.Data.SqlDbType.Int) { Value = MesesBusqueda });
        var res = new DocumentosPrevios { Referencia = referencia, Dias = DiasVigencia };
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var s = new SobrePrevio
            {
                NumeroSobre = rd.GetString(0).Trim(), Enviado = rd.GetDateTime(1),
                DiagnosticoCliente = rd.IsDBNull(3) ? null : Limpio(rd.GetString(3)),
            };
            s.Documentos = Archivos(rd.IsDBNull(2) ? null : rd.GetString(2));
            // Todos: también los que solo traen facturas (75 de 234 en los últimos 20 casos, medido el 30-oct-2026).
            if (!res.Sobres.Any(x => x.NumeroSobre == s.NumeroSobre)) res.Sobres.Add(s);
        }
        return res;
    }

    /// <summary>
    /// Los números de sobre que nombra una búsqueda («NA-2995665», «na 2995665» o solo «2995665»), como los guarda el broker
    /// («NA-2995665»). El broker solo tiene «NA-» + 7 cifras (787.700 sobres desde 2025, medido el 10-nov-2026): cualquier otra
    /// palabra delante no es prefijo («busca en el 2995665» no es «EL-2995665»). Una cédula (10 cifras), una factura o el contrato
    /// pegado a un guion en el nombre de un archivo («…-IND-4330699-23.jpg») no entran. <paramref name="soloConPrefijo"/>: solo los
    /// escritos con «NA», que son sin duda un sobre (un número suelto de 7 cifras puede ser un contrato).
    /// </summary>
    public static List<string> NumerosDeSobreEn(IEnumerable<string> pedidos, bool soloConPrefijo = false)
    {
        var res = new List<string>();
        foreach (var pedido in pedidos)
            foreach (Match m in RxNumeroSobre.Matches((pedido ?? "").ToUpperInvariant()))
            {
                if (soloConPrefijo && !m.Groups[1].Success) continue;
                var n = "NA-" + m.Groups[2].Value.TrimStart('0');
                if (!res.Contains(n)) res.Add(n);
            }
        return res;
    }

    private static readonly Regex RxNumeroSobre = new(@"(?<![A-Z0-9\-])(NA[\s\-]*)?(\d{7,8})(?!\d)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Un sobre del paciente buscado por su número aunque no esté en la lista del cajón (más viejo que la ventana): de cualquiera de
    /// sus fichas, con todos sus documentos. Null si no existe o no es del paciente (no se dice cuál, para no mostrar sobres ajenos).
    /// </summary>
    public async Task<SobrePrevio?> SobreDelPacienteAsync(IReadOnlyCollection<int> personas, string numeroSobre, DateTime referencia, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        var ps = personas.Where(p => p > 0).Distinct().Take(10).ToList();
        if (string.IsNullOrWhiteSpace(cs) || ps.Count == 0 || string.IsNullOrWhiteSpace(numeroSobre)) return null;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        var nombres = ps.Select((_, i) => "@p" + i).ToList();
        await using var cmd = new SqlCommand(
            $@"SELECT TOP 1 NumeroSobre, FechaCreacion, CONVERT(nvarchar(max), ListaFichero), DiagnosticoCliente FROM dbo.Sobre WITH (NOLOCK)
               WHERE NumeroSobre = @s AND NumeroPersonaBeneficiario IN ({string.Join(",", nombres)})
                 AND ISNULL(Estado, '') NOT IN ('Prerecibido', 'Reversado_Armonix', 'Reversado_Mfiles', 'Error_ReversandoMFiles')
               ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
        cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = numeroSobre.Trim().ToUpperInvariant() });
        for (var i = 0; i < ps.Count; i++) cmd.Parameters.Add(new SqlParameter(nombres[i], System.Data.SqlDbType.Int) { Value = ps[i] });
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var enviado = rd.GetDateTime(1);
        var cliente = rd.IsDBNull(3) ? null : Limpio(rd.GetString(3));
        return new SobrePrevio
        {
            NumeroSobre = rd.GetString(0).Trim(), Enviado = enviado, DiagnosticoCliente = cliente,
            Documentos = Archivos(rd.IsDBNull(2) ? null : rd.GetString(2)), Diagnosticos = CodigosDe(cliente),
            Dias = Math.Abs((int)(referencia.Date - enviado.Date).TotalDays), Posterior = enviado > referencia,
        };
    }

    /// <summary>Los documentos de la lista de archivos del broker, soportes y facturas (en orden: la posición es el N de M-Files).</summary>
    public static List<SoportePrevio> Archivos(string? listaFichero)
    {
        var docs = new List<SoportePrevio>();
        if (string.IsNullOrWhiteSpace(listaFichero)) return docs;
        try
        {
            using var d = JsonDocument.Parse(listaFichero);
            if (d.RootElement.ValueKind != JsonValueKind.Array) return docs;
            var i = 0;
            foreach (var a in d.RootElement.EnumerateArray())
            {
                i++;
                var tipo = a.TryGetProperty("TipoDocumento", out var t) ? t.GetString() : null;
                var ext = a.TryGetProperty("ExtensionArchivo", out var e) ? (e.GetString() ?? "").Trim().TrimStart('.').ToLowerInvariant() : "";
                docs.Add(new SoportePrevio { Posicion = i, Extension = ext == "jpeg" ? "jpg" : ext,
                                             EsFactura = string.Equals(tipo, "Facturas", StringComparison.OrdinalIgnoreCase) });
            }
        }
        catch (JsonException) { /* una lista dañada: el sobre sale sin documentos */ }
        return docs;
    }

    /// <summary>
    /// El diagnóstico, el estado y el grupo de cada sobre: <paramref name="dxDelCaso"/> define «mismo» (misma categoría CIE-10) y,
    /// con <paramref name="grupos"/> (código → grupo relacionado de Armonix), «relacionado». Sin historial de Armonix, el diagnóstico
    /// de un sobre sale de los códigos que escribió el cliente. Orden: mismo, relacionado y otros; cada grupo, del más nuevo al más viejo.
    /// </summary>
    public static DocumentosPrevios ConHistorial(DocumentosPrevios d, IReadOnlyList<AtencionPrevia>? atenciones,
                                                 IReadOnlyCollection<string>? dxDelCaso = null, IReadOnlyDictionary<string, string>? grupos = null)
    {
        var caso = (dxDelCaso ?? Array.Empty<string>()).Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length >= 3).Distinct().ToList();
        var categoriasCaso = caso.Select(c => c[..3]).ToHashSet();
        var gruposCaso = grupos == null ? new HashSet<string>() : caso.Select(c => grupos.GetValueOrDefault(c)).Where(g => g != null).Select(g => g!).ToHashSet();
        var copia = new DocumentosPrevios
        {
            Referencia = d.Referencia, Dias = d.Dias, Meses = d.Meses, Fichas = d.Fichas, DxDelCaso = caso,
            NombresDx = d.NombresDx, GrupoDx = grupos == null ? new(StringComparer.OrdinalIgnoreCase) : new(grupos, StringComparer.OrdinalIgnoreCase),
        };
        foreach (var s in d.Sobres)
        {
            var at = atenciones?.Where(a => string.Equals(a.Sobre, s.NumeroSobre, StringComparison.OrdinalIgnoreCase)).ToList() ?? new();
            var dx = at.SelectMany(a => a.Diagnosticos).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (dx.Count == 0) dx = CodigosDe(s.DiagnosticoCliente);
            var mismo = at.Any(a => a.MismoDx.Count > 0) || dx.Any(c => c.Length >= 3 && categoriasCaso.Contains(c[..3]));
            var relacionado = !mismo && dx.Any(c => grupos != null && grupos.TryGetValue(c, out var g) && gruposCaso.Contains(g));
            copia.Sobres.Add(new SobrePrevio
            {
                NumeroSobre = s.NumeroSobre, Enviado = s.Enviado, DiagnosticoCliente = s.DiagnosticoCliente, Documentos = s.Documentos,
                Diagnosticos = dx, Grupo = mismo ? "mismo" : relacionado ? "relacionado" : "otro",
                Estado = at.Count == 0 ? null : at.All(a => a.Pagado <= 0 && a.NoCubierto > 0) ? "negado" : "liquidado",
                Dias = Math.Abs((int)(d.Referencia.Date - s.Enviado.Date).TotalDays), Posterior = s.Enviado > d.Referencia,
            });
        }
        copia.Sobres = copia.Sobres.OrderBy(s => s.Grupo switch { "mismo" => 0, "relacionado" => 1, _ => 2 }).ThenByDescending(s => s.Enviado).ToList();
        return copia;
    }

    private static readonly Regex Cie10 = new(@"\b([A-TV-Z]\d{2})(?:\.?(\d{1,2}|X))?\b", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>Los códigos CIE-10 que escribió el cliente («N760 - VAGINITIS AGUDA, N811 - CISTOCELE» → N760, N811).</summary>
    public static List<string> CodigosDe(string? texto) =>
        string.IsNullOrWhiteSpace(texto) ? new()
        : Cie10.Matches(texto.ToUpperInvariant()).Select(m => m.Groups[1].Value + m.Groups[2].Value).Distinct().Take(6).ToList();

    /// <summary>
    /// Del catálogo de Armonix: el nombre de cada código (Lr13) y el título de su grupo relacionado (Lr07). Se guarda 12 h por
    /// código. Si el catálogo no responde, sin nombres ni grupos (los sobres quedan en «mismo» u «otros»).
    /// </summary>
    private async Task<(Dictionary<string, string> Nombres, Dictionary<string, string> Grupos)> CatalogoAsync(IEnumerable<string> codigos, CancellationToken ct)
    {
        var nombres = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var grupos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var faltan = new List<string>();
        foreach (var c in codigos.Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length >= 3).Distinct())
            if (_cache.TryGetValue($"dxcat:{c}", out (string Nombre, string? Grupo) v)) { nombres[c] = v.Nombre; if (v.Grupo != null) grupos[c] = v.Grupo; }
            else faltan.Add(c);
        var cs = _config.GetConnectionString("SaludReclamos");
        if (faltan.Count == 0 || string.IsNullOrWhiteSpace(cs)) return (nombres, grupos);
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            foreach (var lote in faltan.Take(300).Chunk(100))
            {
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 20;
                var ps = lote.Select((_, i) => "@c" + i).ToList();
                cmd.CommandText = $@"SELECT LTRIM(RTRIM(d.CodigoDiagnostico)), d.NombreEspanol, g.Titulo
                                     FROM Salud.dbo.Lr13Diagnosticos d WITH (NOLOCK)
                                     LEFT JOIN Salud.dbo.Lr07GrupoDiagnosticos g WITH (NOLOCK) ON g.Grupo = d.GrupoDiagnostico
                                     WHERE d.CodigoDiagnostico IN ({string.Join(",", ps)})";
                for (var i = 0; i < lote.Length; i++) cmd.Parameters.Add(new SqlParameter(ps[i], System.Data.SqlDbType.VarChar, 10) { Value = lote[i] });
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    if (rd.IsDBNull(0)) continue;
                    var c = rd.GetString(0).Trim().ToUpperInvariant();
                    var n = rd.IsDBNull(1) ? "" : Convert.ToString(rd.GetValue(1), CultureInfo.InvariantCulture)!.Trim();
                    var g = rd.IsDBNull(2) ? null : Convert.ToString(rd.GetValue(2), CultureInfo.InvariantCulture)!.Trim();
                    nombres[c] = n;
                    if (!string.IsNullOrWhiteSpace(g)) grupos[c] = g!;
                    _cache.Set($"dxcat:{c}", (n, g), TimeSpan.FromHours(12));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _log.LogWarning(ex, "Sin el catálogo de diagnósticos de Armonix para los sobres anteriores."); }
        return (nombres, grupos);
    }

    // ── Los documentos en M-Files ────────────────────────────────────────

    /// <summary>
    /// Un documento de un sobre anterior (soporte o factura), para el visor: solo si el sobre es del paciente (alguna de sus fichas)
    /// y en esa posición hay un documento. Null si no corresponde o M-Files no lo tiene; si M-Files falla, lanza (el controlador lo dice).
    /// </summary>
    public async Task<(byte[] Bytes, string Nombre)?> AbrirSoporteAsync(IReadOnlyCollection<int> personas, string numeroSobre, int posicion, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        var ps = personas.Where(p => p > 0).Distinct().Take(10).ToList();
        if (string.IsNullOrWhiteSpace(cs) || ps.Count == 0 || posicion <= 0 || string.IsNullOrWhiteSpace(numeroSobre)) return null;
        var sobre = numeroSobre.Trim().ToUpperInvariant();
        string? lista;
        await using (var cn = new SqlConnection(cs))
        {
            await cn.OpenAsync(ct);
            var nombres = ps.Select((_, i) => "@p" + i).ToList();
            await using var cmd = new SqlCommand($"SELECT TOP 1 CONVERT(nvarchar(max), ListaFichero) FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroSobre = @s AND NumeroPersonaBeneficiario IN ({string.Join(",", nombres)})", cn) { CommandTimeout = 20 };
            cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 50) { Value = sobre });
            for (var i = 0; i < ps.Count; i++) cmd.Parameters.Add(new SqlParameter(nombres[i], System.Data.SqlDbType.Int) { Value = ps[i] });
            lista = await cmd.ExecuteScalarAsync(ct) as string;
        }
        var soporte = lista == null ? null : Archivos(lista).FirstOrDefault(s => s.Posicion == posicion);
        return soporte == null ? null : await BajarAsync(sobre, soporte, ct);
    }

    /// <summary>El archivo de M-Files de un soporte. En M-Files el objeto se llama sin extensión («NA-2968072-Sierra-IND-4089310-1»,
    /// medido el 28-oct): se baja con ese nombre, como la importación del caso, y la extensión sale de la lista del broker.</summary>
    private async Task<(byte[] Bytes, string Nombre)?> BajarAsync(string sobre, SoportePrevio soporte, CancellationToken ct)
    {
        var nombres = await NombresDelSobreAsync(sobre, ct);
        var nombre = NombreEnMFiles(nombres, soporte.Posicion);
        if (nombre == null)
        {
            _log.LogInformation("M-Files no tiene el soporte {N} del sobre {Sobre}; tiene: {Nombres}", soporte.Posicion, sobre, string.Join(" | ", nombres.Take(30)));
            return null;
        }
        var bytes = await _mfiles.DescargarArchivoAsync(nombre, ct);
        return bytes == null ? null : (bytes, Path.HasExtension(nombre) ? nombre : $"{nombre}.{soporte.Extension}");
    }

    /// <summary>Los objetos de M-Files de un sobre (una búsqueda; se guarda 30 min para el cajón y el visor).</summary>
    private async Task<IReadOnlyList<string>> NombresDelSobreAsync(string sobre, CancellationToken ct)
    {
        var clave = $"docprev-nombres:{sobre}";
        if (_cache.TryGetValue(clave, out IReadOnlyList<string>? nombres) && nombres != null) return nombres;
        nombres = await _mfiles.ListarDocumentosAsync(new SobreDocumentosFilter { NumeroSobre = sobre }, ct);
        _cache.Set(clave, nombres, TimeSpan.FromMinutes(30));
        return nombres;
    }

    /// <summary>
    /// El nombre de M-Files de cada documento: una búsqueda por sobre, hasta 4 a la vez (solo los de <paramref name="soloSobres"/>,
    /// si se pasa: los de lo que encontró una búsqueda, para abrirlos y saber si ya están en el caso). Si M-Files no responde por
    /// un sobre, sus documentos quedan sin nombre (la pantalla dice el sobre y el número). Solo para la pantalla.
    /// </summary>
    public async Task PonerNombresAsync(DocumentosPrevios d, CancellationToken ct, IEnumerable<string>? soloSobres = null)
    {
        var solo = soloSobres?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var cupo = new SemaphoreSlim(4);
        await Task.WhenAll(d.Sobres.Where(s => (solo == null || solo.Contains(s.NumeroSobre)) && s.Documentos.Any(p => p.Nombre == null)).Select(async s =>
        {
            await cupo.WaitAsync(ct);
            try
            {
                var nombres = await NombresDelSobreAsync(s.NumeroSobre.Trim().ToUpperInvariant(), ct);
                foreach (var p in s.Documentos) p.Nombre ??= NombreEnMFiles(nombres, p.Posicion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { _log.LogWarning(ex, "Sin los nombres de M-Files del sobre {Sobre}.", s.NumeroSobre); }
            finally { cupo.Release(); }
        }));
    }

    /// <summary>El objeto de M-Files del archivo en la posición <paramref name="posicion"/> del sobre: el que termina en «-N», con
    /// o sin extensión («NA-2968072-Sierra-IND-4089310-1»). Null si no está.</summary>
    public static string? NombreEnMFiles(IEnumerable<string> nombres, int posicion) =>
        nombres.FirstOrDefault(n => Regex.IsMatch(n, $@"-{posicion}(\.[A-Za-z0-9]+)?$", RegexOptions.None, TimeSpan.FromSeconds(1)));

    // ── Buscar el documento que falta ────────────────────────────────────

    /// <summary>Qué documento es, por su texto: cada tipo con las palabras que lo delatan (el primero que más coincide gana).</summary>
    public static readonly IReadOnlyList<(string Tipo, Regex Patron)> TiposDocumento = new List<(string, Regex)>
    {
        ("Epicrisis", new(@"epicrisis|informe de alta|resumen de alta", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        ("Historia clínica", new(@"historia\s+cl[ií]nica|nota\s+de\s+evoluci[oó]n|evoluci[oó]n\s+m[eé]dica|anamnesis|motivo\s+de\s+(la\s+)?consulta|enfermedad\s+actual|examen\s+f[ií]sico|antecedentes\s+(personales|patol)", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        ("Receta", new(@"\breceta\b|prescripci[oó]n|\brp\b|posolog[ií]a|indicaciones\s+m[eé]dicas|cada\s+\d+\s*(h\b|horas)|v[ií]a\s+oral|tomar\s+\d", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        ("Orden o pedido", new(@"\borden\s+(de|m[eé]dica)|pedido\s+(de|m[eé]dico)|solicitud\s+de\s+(examen|ex[aá]menes|laboratorio|imagen|estudio)|se\s+solicita", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        ("Informe o resultado", new(@"\binforme\b|\bresultados?\b|hallazgos|conclusi[oó]n|impresi[oó]n\s+diagn|valores?\s+de\s+referencia|ecograf|tomograf|resonancia|radiograf|endoscop|biopsia|patolog[ií]a|laboratorio\s+cl[ií]nico|hemograma", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        ("Certificado", new(@"certificado\s+m[eé]dico|certifico\s+que|reposo\s+(m[eé]dico|de\s+\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
        // Solo para entender lo que se pide («la factura 001-002-…»): qué documento es una factura lo dice el broker, no su texto.
        (Factura, new(@"\bfacturas?\b|comprobante\s+de\s+venta|nota\s+de\s+venta", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1))),
    };

    public const string Factura = "Factura";

    /// <summary>Qué tipos de documento pide una búsqueda («historia clínica / informe de la consulta…» → historia clínica e informe).</summary>
    public static List<string> TiposBuscados(string consulta)
    {
        var tipos = TiposDocumento.Where(t => t.Patron.IsMatch(consulta)).Select(t => t.Tipo).ToList();
        if (tipos.Contains("Epicrisis") && !tipos.Contains("Historia clínica")) tipos.Add("Historia clínica");
        return tipos;
    }

    // Un «Falta: …» que pide una aclaración o una verificación, no un documento («Aclaración de la técnica: el pedido indica…»).
    private static readonly Regex NoEsDocumento = new(@"^\s*(aclaraci[oó]n|confirmar|confirmaci[oó]n|validaci[oó]n|validar|verificar|verificaci[oó]n|discrepancia|explicaci[oó]n|explicar|no se pudo|detalle real|precisar)",
                                                     RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// ¿El texto (un «Falta: …» del dictamen) pide un documento que pudo llegar en un sobre anterior? El tipo tiene que estar al
    /// principio (lo que se pide), no de paso: «Aclaración de la técnica: el pedido indica…» no es pedir un pedido.
    /// </summary>
    public static bool PideDocumento(string texto) =>
        !NoEsDocumento.IsMatch(texto) && TiposBuscados(texto.Length > 70 ? texto[..70] : texto).Count > 0;

    /// <summary>Qué documento es un texto: el tipo con más coincidencias en su primera parte; «Documento» si ninguno.</summary>
    public static string TipoDe(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return "Documento";
        var t = texto.Length > 5000 ? texto[..5000] : texto;
        var mejor = TiposDocumento.Where(x => x.Tipo != Factura).Select((x, i) => (x.Tipo, N: x.Patron.Matches(t).Count, i)).Where(x => x.N > 0)
                                  .OrderByDescending(x => x.N).ThenBy(x => x.i).FirstOrDefault();
        return mejor.N > 0 ? mejor.Tipo : "Documento";
    }

    // Palabras de una búsqueda que no dicen QUÉ se busca (el tipo ya lo dicen las reglas): no cuentan como palabra clave.
    private static readonly HashSet<string> Relleno = new(StringComparer.Ordinal)
    {
        "historia", "clinica", "clinico", "clinicos", "clinicas", "informe", "informes", "resultado", "resultados", "receta", "recetas", "orden", "ordenes", "pedido", "medico",
        "medica", "consulta", "sustente", "sustenta", "cuadro", "documento", "soporte", "justifique", "justifica", "respalde", "respalda",
        "actualizado", "firmado", "sellado", "especialista", "tratante", "indique", "diagnostico", "principal", "evolucion", "solicitado",
        "solicitud", "constancia", "nota", "solo", "consta", "epicrisis", "ingreso", "criterio", "manejo", "ambulatorio", "prescripcion",
        "donde", "desde", "hasta", "sobre", "segun", "falta", "examen", "examenes", "estudio", "certificado", "paciente", "atencion",
        "fecha", "favor", "ultimo", "ultima", "anterior", "anteriores", "reembolso", "reembolsos", "factura", "facturas", "comprobante",
    };

    // Palabras cortas (3 y 4 letras) que no dicen nada: el resto de las cortas sí cuentan (siglas como HTA, IVU, EPOC; «asma»).
    private static readonly HashSet<string> Cortas = new(StringComparer.Ordinal)
    {
        "que", "del", "los", "las", "por", "con", "una", "uno", "unos", "unas", "sus", "les", "mas", "sin", "son", "fue", "hay", "ser",
        "ver", "dar", "dia", "dias", "mes", "ano", "anos", "para", "como", "esta", "este", "esto", "esos", "esas", "pero", "cada", "todo",
        "toda", "otro", "otra", "algo", "bien", "caso", "hoja", "base", "tipo", "dato", "cual", "sea", "debe", "solo", "nota", "dra",
        "med", "doc", "foto", "pdf", "cie", "cod", "num", "nro", "vez", "tras", "ante", "bajo", "hace", "han", "muy", "tan", "dos",
        "tres", "seis", "ocho", "diez", "mil", "pide", "haya", "sido", "ella", "alta", "dela", "alas",
    };
    // Un código CIE-10 de la búsqueda, ya sin punto y en minúsculas («M54.2» → «m542»).
    private static readonly Regex ClaveCie = new(@"^[a-z]\d{2}[0-9x]{0,2}$", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Las palabras clave de una búsqueda, sin acentos y en minúsculas, en este orden: sus números de 4 cifras o más (el de una receta,
    /// una orden o una factura: «0038380», sin los ceros de adelante), sus códigos CIE-10 («M54», «M54.2»), sus palabras
    /// (especialidad, examen, medicamento…) y sus siglas o palabras cortas («HTA», «DM2», «asma»).
    /// </summary>
    public static List<string> PalabrasClave(string consulta)
    {
        var cie = Cie10.Matches(SinAcentos(consulta).ToUpperInvariant()).ToList();
        var plano = SinAcentos(Cie10.Replace(consulta.ToUpperInvariant(), " "));
        var fichas = Regex.Matches(plano, @"[a-z0-9]+", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Value).ToList();
        var numeros = fichas.Where(f => f.Length >= 4 && f.All(char.IsDigit)).Select(f => f.TrimStart('0')).Where(n => n.Length >= 3);
        var codigos = cie.Select(m => (m.Groups[1].Value + m.Groups[2].Value).ToLowerInvariant());
        var palabras = fichas.Where(f => f.Length >= 5 && f.All(char.IsLetter) && !Relleno.Contains(f));
        var cortas = fichas.Where(f => char.IsLetter(f[0]) && !f.All(char.IsDigit) && f.Length >= 3 && (f.Length <= 4 || f.Any(char.IsDigit)) && !Cortas.Contains(f));
        return numeros.Concat(codigos).Concat(palabras).Concat(cortas).Distinct().Take(8).ToList();
    }

    /// <summary>
    /// ¿Está la palabra clave en el texto (sin acentos)?
    /// · Un número, entero y sin los ceros de adelante: «38380» encuentra «N°0038380», no «1003838012».
    /// · Un código CIE-10, como código: «m54» encuentra «M54», «M542» y «M54.2»; «m542», solo el suyo.
    /// · Una palabra, por su raíz (sus 5 primeras letras): «cervical» encuentra «cervicalgia».
    /// · Una sigla o palabra corta, entera: «asma» no encuentra «plasma»; «hta», no «htal».
    /// </summary>
    public static bool Aparece(string plano, string clave)
    {
        if (clave.All(char.IsDigit))
            return Regex.Matches(plano, @"\d+", RegexOptions.None, TimeSpan.FromSeconds(1)).Any(m => m.Value.TrimStart('0') == clave);
        if (ClaveCie.IsMatch(clave))
            return Cie10.Matches(plano.ToUpperInvariant()).Any(m => (m.Groups[1].Value + m.Groups[2].Value).StartsWith(clave, StringComparison.OrdinalIgnoreCase));
        if (clave.Length >= 5 && clave.All(char.IsLetter))
            return plano.Contains(clave[..5], StringComparison.Ordinal);
        return Regex.IsMatch(plano, $@"\b{Regex.Escape(clave)}\b", RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// El diagnóstico del sobre, para buscar también ahí: sus códigos con su nombre del catálogo y lo que escribió el cliente. Así
    /// «M54» o «cervicalgia» encuentran los documentos de un sobre por cervicalgia aunque el documento no lo escriba.
    /// </summary>
    private static string DxDelSobre(LecturaPrevia l, SobrePrevio s) =>
        SinAcentos(string.Join(" ", s.Diagnosticos.Select(c => c + " " + l.NombresDx.GetValueOrDefault(c, ""))) + " " + s.DiagnosticoCliente);

    /// <summary>El número de un sobre como lo deja <see cref="PalabrasClave"/>: «NA-2993409» → «2993409».</summary>
    public static string NumeroDeSobre(string numeroSobre) => new string(numeroSobre.Where(char.IsDigit).ToArray()).TrimStart('0');

    /// <summary>
    /// Los sobres del paciente que un pedido nombra por su número («NA-2993409» o «2993409»): sus documentos se leen primero (que
    /// el tope no los deje afuera) y salen como hallazgo aunque el número no esté escrito en ellos (nunca lo está).
    /// </summary>
    public static HashSet<string> SobresNombrados(DocumentosPrevios d, IEnumerable<string> pedidos)
    {
        var numeros = pedidos.SelectMany(PalabrasClave).Where(k => k.All(char.IsDigit)).ToHashSet();
        return d.Sobres.Where(s => numeros.Contains(NumeroDeSobre(s.NumeroSobre))).Select(s => s.NumeroSobre).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Por qué salió un documento solo por su sobre: es el sobre que se buscó por su número, el diagnóstico buscado
    /// («Sobre por cervicalgia (M542)») o, si salió por lo que escribió el cliente, eso.</summary>
    private static string PorSuSobre(LecturaPrevia l, SobrePrevio s, List<string> claves)
    {
        if (claves.Contains(NumeroDeSobre(s.NumeroSobre)))
            return $"Es el sobre {s.NumeroSobre}, enviado el {s.Enviado.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}{(s.Posterior ? ", después de este sobre" : "")}";
        string Nombre(string c) => l.NombresDx.TryGetValue(c, out var n) && n.Length > 0 ? $"{Oracion(n)} ({c})" : c;
        var buscados = s.Diagnosticos.Where(c => claves.Any(k => Aparece(SinAcentos(c + " " + l.NombresDx.GetValueOrDefault(c, "")), k))).ToList();
        return buscados.Count > 0 ? "Sobre por " + string.Join(", ", buscados.Take(3).Select(Nombre))
             : $"El cliente escribió: «{Recortar(Limpio(s.DiagnosticoCliente ?? ""), 140)}»";
    }

    /// <summary>
    /// Lee los documentos de los sobres anteriores para una búsqueda: hasta <see cref="MaxDocumentosBusqueda"/> (los soportes y
    /// después las facturas, si <paramref name="conFacturas"/>; cada uno, de los grupos más cercanos y los más nuevos primero),
    /// de a <see cref="LecturasALaVez"/>, cada uno UNA vez y guardado. Cada leído lleva su id para la IA («D1», «D2»…) y su tipo
    /// según sus palabras. También, si se pasan, los documentos que llegaron DESPUÉS por Zendesk (hasta
    /// <see cref="MaxAdjuntosZendesk"/>, bajados con <paramref name="bajar"/>) y las notas de los tickets, para buscar en ellas.
    /// </summary>
    public async Task<LecturaPrevia> LeerAsync(DocumentosPrevios d, CancellationToken ct,
        IReadOnlyList<AdjuntoPrevio>? adjuntos = null, Func<AdjuntoPrevio, CancellationToken, Task<byte[]?>>? bajar = null,
        IReadOnlyList<NotaPrevia>? notas = null, int sinZendesk = 0, bool conFacturas = true, IReadOnlySet<string>? primero = null)
    {
        // Primero los sobres que se buscan por su número (<paramref name="primero"/>), con todos sus documentos; después los
        // soportes y al final las facturas.
        var todos = d.Sobres.SelectMany(s => s.Documentos.Where(p => conFacturas || !p.EsFactura || primero?.Contains(s.NumeroSobre) == true)
                                                         .Select(p => (Sobre: s, Soporte: p)))
                            .OrderByDescending(x => primero?.Contains(x.Sobre.NumeroSobre) == true).ThenBy(x => x.Soporte.EsFactura).ToList();
        var revisar = todos.Take(MaxDocumentosBusqueda).ToList();
        var textos = new ConcurrentDictionary<(string, int), string?>();
        using var cupo = new SemaphoreSlim(LecturasALaVez);
        await Task.WhenAll(revisar.Select(async x =>
        {
            await cupo.WaitAsync(ct);
            try { textos[(x.Sobre.NumeroSobre, x.Soporte.Posicion)] = await TextoAsync(x.Sobre.NumeroSobre, x.Soporte, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "No se pudo leer el soporte {N} del sobre {Sobre}.", x.Soporte.Posicion, x.Sobre.NumeroSobre);
                textos[(x.Sobre.NumeroSobre, x.Soporte.Posicion)] = null;
            }
            finally { cupo.Release(); }
        }));
        var candidatos = new List<CandidatoPrevio>();
        foreach (var (s, p) in revisar)
            if (textos.GetValueOrDefault((s.NumeroSobre, p.Posicion)) is { Length: > 0 } t && !string.IsNullOrWhiteSpace(t))
                candidatos.Add(new CandidatoPrevio($"D{candidatos.Count + 1}", s, p, p.EsFactura ? Factura : TipoDe(t), t));

        // Lo que llegó por Zendesk después del envío (el cliente lo mandó cuando se lo pidieron): solo PDF y fotos.
        var zd = (adjuntos ?? Array.Empty<AdjuntoPrevio>()).Where(a => a.Extension is "pdf" or "jpg" or "jpeg" or "png" or "heic" or "tif" or "tiff")
                                                         .Take(MaxAdjuntosZendesk).ToList();
        var textosZd = new ConcurrentDictionary<long, string?>();
        if (bajar != null)
            await Task.WhenAll(zd.Select(async a =>
            {
                await cupo.WaitAsync(ct);
                try
                {
                    var soporte = new SoportePrevio { Extension = a.Extension, Nombre = a.Nombre, AdjuntoZendesk = a.Id };
                    textosZd[a.Id] = await TextoGuardadoAsync($"zd|{a.Ticket}|{a.Id}", soporte, c => bajar(a, c), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "No se pudo leer el documento {Adjunto} del ticket {Ticket} (sobre {Sobre}).", a.Id, a.Ticket, a.Sobre.NumeroSobre);
                    textosZd[a.Id] = null;
                }
                finally { cupo.Release(); }
            }));
        foreach (var a in zd)
            if (textosZd.GetValueOrDefault(a.Id) is { Length: > 0 } t && !string.IsNullOrWhiteSpace(t))
                candidatos.Add(new CandidatoPrevio($"D{candidatos.Count + 1}", a.Sobre,
                    new SoportePrevio { Extension = a.Extension, Nombre = a.Nombre, AdjuntoZendesk = a.Id }, TipoDe(t), t));

        var leidos = revisar.Count + zd.Count;
        _log.LogInformation("Sobres anteriores: {Leidos} documentos · {Guardados} ya leídos antes · {Bajados} bajados ({Ocr} con OCR).",
            leidos, _yaGuardados, _bajados, _conOcr);
        return new LecturaPrevia
        {
            Candidatos = candidatos, Revisados = leidos, Sobres = revisar.Select(x => x.Sobre.NumeroSobre).Concat(zd.Select(a => a.Sobre.NumeroSobre)).Distinct().Count(),
            SinTexto = leidos - candidatos.Count, Pendientes = todos.Count - revisar.Count, NombresDx = d.NombresDx,
            Notas = notas?.ToList() ?? new(), SinZendesk = sinZendesk,
        };
    }

    /// <summary>Qué tan cerca está un documento leído de un pedido, por reglas: su tipo, las palabras del pedido en su texto (2 puntos
    /// cada una) o solo en su sobre —su diagnóstico o su número— (1) y su sobre (mismo diagnóstico, vigente). Útil: del tipo
    /// pedido, o (si el pedido no nombra tipo) con alguna de sus palabras.</summary>
    private static (int Puntos, bool Util, bool Coincide, List<string> EnTexto, bool PorSobre) Puntaje(LecturaPrevia l, CandidatoPrevio c, List<string> tipos, List<string> claves)
    {
        var plano = SinAcentos(c.Texto);
        var enTexto = claves.Where(k => Aparece(plano, k)).ToList();
        var dx = claves.Count > enTexto.Count ? DxDelSobre(l, c.Sobre) : "";
        var numeroSobre = NumeroDeSobre(c.Sobre.NumeroSobre);
        var enSobre = claves.Except(enTexto).Count(k => k == numeroSobre || Aparece(dx, k));
        var aciertos = enTexto.Count + enSobre;
        var delTipo = tipos.Contains(c.Tipo);
        var mencionaTipo = !delTipo && tipos.Any(t => TiposDocumento.First(x => x.Tipo == t).Patron.IsMatch(c.Texto));
        var puntos = (delTipo ? 4 : mencionaTipo ? 1 : 0) + 2 * enTexto.Count + enSobre
                     + (c.Sobre.Grupo == "mismo" ? 2 : c.Sobre.Grupo == "relacionado" ? 1 : 0) + (c.Sobre.Vigente ? 1 : 0);
        var util = tipos.Count == 0 ? aciertos > 0 : delTipo || (mencionaTipo && aciertos > 0);
        return (puntos, util, (tipos.Count == 0 || delTipo) && (claves.Count == 0 || aciertos > 0), enTexto, enTexto.Count == 0 && enSobre > 0);
    }

    /// <summary>La búsqueda sin IA: por reglas sobre el texto de cada documento, para cada pedido (hasta 6 por pedido).</summary>
    public static BusquedaPrevia PorReglas(LecturaPrevia l, IReadOnlyList<string> pedidos, string? avisoIa = null) => new()
    {
        Revisados = l.Revisados, Sobres = l.Sobres, SinTexto = l.SinTexto, Pendientes = l.Pendientes, ConIa = false, AvisoIa = avisoIa,
        NotasLeidas = l.Notas.Count, SinZendesk = l.SinZendesk,
        Pedidos = pedidos.Select(p =>
        {
            var tipos = TiposBuscados(p); var claves = PalabrasClave(p);
            return new PedidoPrevio
            {
                Texto = p,
                Notas = NotasDe(l, p),
                Hallazgos = l.Candidatos.Select(c => (c, r: Puntaje(l, c, tipos, claves))).Where(x => x.r.Util)
                    // Primero los que lo cumplen y, entre ellos, los que lo dicen en su texto antes que los que solo lo tienen en su sobre.
                    .OrderByDescending(x => x.r.Coincide).ThenBy(x => x.r.PorSobre).ThenByDescending(x => x.r.Puntos).ThenByDescending(x => x.c.Sobre.Enviado).Take(6)
                    .Select(x => new HallazgoPrevio
                    {
                        Sobre = x.c.Sobre, Soporte = x.c.Soporte, Tipo = x.c.Tipo, Puntos = x.r.Puntos, Coincide = x.r.Coincide,
                        // El renglón que lo delató; si lo que se buscó está solo en el diagnóstico de su sobre, ese diagnóstico.
                        Porque = x.r.PorSobre ? PorSuSobre(l, x.c.Sobre, claves) : Extracto(x.c.Texto, x.r.EnTexto.Count > 0 ? x.r.EnTexto : null, tipos),
                    }).ToList(),
            }.ConDocumentosDeSusNotas(l, tipos);
        }).ToList(),
    };

    /// <summary>
    /// Ningún documento lo dice pero Zendesk sí («Medicina alto costo», NA-3063515, 30-nov-2026): lo que se busca suele ser cómo
    /// el analista clasificó el sobre, no algo que escriba la receta. Entonces los documentos de esos sobres «pueden servir», con la
    /// frase de la nota como el porqué (hasta 6, los del tipo buscado primero).
    /// </summary>
    public static List<HallazgoPrevio> DocumentosDeSusNotas(LecturaPrevia l, IReadOnlyList<NotaHallazgo> notas, IReadOnlyCollection<string> tipos)
    {
        var res = new List<HallazgoPrevio>();
        foreach (var n in notas.GroupBy(n => n.Sobre, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            res.AddRange(l.Candidatos.Where(c => string.Equals(c.Sobre.NumeroSobre, n.Sobre, StringComparison.OrdinalIgnoreCase)
                                                 && (!c.Soporte.EsFactura || tipos.Contains(Factura)))
                .OrderByDescending(c => tipos.Contains(c.Tipo)).ThenBy(c => c.Tipo == "Documento").ThenBy(c => c.Soporte.Posicion)
                .Select(c => new HallazgoPrevio
                {
                    Sobre = c.Sobre, Soporte = c.Soporte, Tipo = c.Tipo, Coincide = false, PorZendesk = true,
                    Porque = Recortar($"Zendesk de este sobre: «{n.Frase}»", 180),
                }));
        return res.Take(6).ToList();
    }

    /// <summary>Los documentos que se le dan a la IA: hasta <paramref name="max"/>, los que más se acercan por reglas a algún pedido
    /// primero (luego los del mismo diagnóstico y los más nuevos). Así la IA no lee 40 documentos para elegir entre 3.</summary>
    public static List<CandidatoPrevio> ParaIa(LecturaPrevia l, IReadOnlyList<string> pedidos, int max = 20)
    {
        var reglas = pedidos.Select(p => (Tipos: TiposBuscados(p), Claves: PalabrasClave(p))).ToList();
        return l.Candidatos.Select(c => (c, p: reglas.Max(r => Puntaje(l, c, r.Tipos, r.Claves).Puntos)))
            .OrderByDescending(x => x.p).ThenBy(x => x.c.Sobre.Grupo switch { "mismo" => 0, "relacionado" => 1, _ => 2 }).ThenByDescending(x => x.c.Sobre.Enviado)
            .Take(max).Select(x => x.c).ToList();
    }

    /// <summary>La instrucción de la búsqueda con IA (va como sistema). La respuesta es solo JSON.</summary>
    public const string InstruccionIa = """
        Ayudas al AUDITOR MÉDICO de Saludsa a encontrar documentos que faltan en un reembolso entre los que el MISMO paciente ya
        envió en sobres anteriores. Recibes: (1) la lista numerada de lo que falta y (2) los documentos anteriores, cada uno con su
        id («D1»…), su sobre, su fecha, si es del mismo diagnóstico o no y su texto leído (OCR, puede tener errores).
        Para CADA cosa que falta, di qué documentos anteriores la cumplen:
        - «coincide»: es ese documento (el tipo pedido y, si el pedido nombra algo más —especialidad, examen, medicamento, médico,
          fechas—, el documento lo dice).
        - «parcial»: puede servir y el auditor decide: el tipo pedido pero de otra especialidad, fecha o diagnóstico, o uno que
          habla de la misma zona del cuerpo o del mismo problema aunque no lo justifique del todo. Ante la duda, márcalo «parcial»
          y di qué le falta: es peor que el auditor no vea un documento que sí estaba.
        - Si ninguno tiene relación, deja su lista vacía. NUNCA inventes: solo lo que está en el texto. Si un documento no se lee
          bien, no lo uses.
        En «porque», una frase corta y concreta con lo que dice el documento (tipo, especialidad, médico, fecha, diagnóstico) y, si es
        «parcial», qué le falta; sin datos que no estén.
        Responde SOLO con JSON, sin texto antes ni después:
        {"pedidos":[{"n":1,"documentos":[{"id":"D3","nivel":"coincide","porque":"Historia clínica de fisiatría del 12/08/2026 con evaluación inicial de cervicalgia"}]}]}
        """;

    /// <summary>El mensaje de la búsqueda con IA: lo que falta y los documentos (cada uno hasta 1.200 caracteres de su texto).</summary>
    public static string MensajeIa(IReadOnlyList<string> pedidos, IReadOnlyList<CandidatoPrevio> candidatos, string? diagnosticosDelCaso = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(diagnosticosDelCaso)) sb.AppendLine($"## Este reembolso es por: {diagnosticosDelCaso}").AppendLine();
        sb.AppendLine("## Lo que falta en este reembolso");
        for (var i = 0; i < pedidos.Count; i++) sb.AppendLine($"{i + 1}. {Recortar(Limpio(pedidos[i]), 300)}");
        sb.AppendLine().AppendLine("## Documentos que el paciente envió antes");
        foreach (var c in candidatos)
        {
            sb.AppendLine($"### {c.Id} · sobre {c.Sobre.NumeroSobre} del {c.Sobre.Enviado.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
                          + (c.Sobre.Grupo == "mismo" ? " · MISMO diagnóstico que este reembolso" : c.Sobre.Grupo == "relacionado" ? " · diagnóstico relacionado" : "")
                          + $" · {(c.Soporte.EsFoto ? "foto" : c.Soporte.EsPdf ? "PDF" : c.Soporte.Extension)} · parece: {c.Tipo}"
                          + (c.Soporte.DeZendesk ? " · llegó DESPUÉS del envío, por Zendesk" : ""));
            sb.AppendLine(Recortar(Limpio(c.Texto), 1200));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Lo que respondió la IA, ya con sus documentos. Null si la respuesta no se puede leer (entonces van las reglas). Los ids que
    /// no existen se ignoran (no se le cree un documento que no se le dio).
    /// </summary>
    public static BusquedaPrevia? ConIa(LecturaPrevia l, IReadOnlyList<string> pedidos, IReadOnlyList<CandidatoPrevio> candidatos, string respuesta)
    {
        var json = Regex.Match(respuesta ?? "", @"\{[\s\S]*\}", RegexOptions.None, TimeSpan.FromSeconds(1)).Value;
        if (json.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("pedidos", out var ps) || ps.ValueKind != JsonValueKind.Array) return null;
            var porId = candidatos.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
            var res = pedidos.Select(p => new PedidoPrevio { Texto = p, Notas = NotasDe(l, p) }).ToList();
            foreach (var p in ps.EnumerateArray())
            {
                if (!p.TryGetProperty("n", out var n) || !n.TryGetInt32(out var i) || i < 1 || i > res.Count) continue;
                if (!p.TryGetProperty("documentos", out var ds) || ds.ValueKind != JsonValueKind.Array) continue;
                foreach (var dd in ds.EnumerateArray())
                {
                    var id = dd.TryGetProperty("id", out var x) ? x.GetString() : null;
                    if (id == null || !porId.TryGetValue(id, out var c) || res[i - 1].Hallazgos.Any(h => h.Soporte == c.Soporte)) continue;
                    var nivel = dd.TryGetProperty("nivel", out var nv) ? nv.GetString() : null;
                    res[i - 1].Hallazgos.Add(new HallazgoPrevio
                    {
                        Sobre = c.Sobre, Soporte = c.Soporte, Tipo = c.Tipo, Coincide = string.Equals(nivel, "coincide", StringComparison.OrdinalIgnoreCase),
                        Porque = dd.TryGetProperty("porque", out var pq) ? Recortar(Limpio(pq.GetString() ?? ""), 240) : null,
                    });
                }
            }
            foreach (var r in res) r.Hallazgos.Sort((a, b) => b.Coincide.CompareTo(a.Coincide));
            foreach (var r in res) r.ConDocumentosDeSusNotas(l, TiposBuscados(r.Texto));
            return new BusquedaPrevia
            {
                Pedidos = res, Revisados = l.Revisados, Sobres = l.Sobres, SinTexto = l.SinTexto, Pendientes = l.Pendientes, ConIa = true,
                NotasLeidas = l.Notas.Count, SinZendesk = l.SinZendesk,
            };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Las notas y respuestas de Zendesk que hablan de lo que se busca: nombran su tipo («se devuelve por falta de historia
    /// clínica») o sus palabras (un número de receta, un diagnóstico). Por reglas también en la búsqueda con IA: no cuesta nada.
    /// Hasta 3, las más nuevas primero.
    /// </summary>
    public static List<NotaHallazgo> NotasDe(LecturaPrevia l, string pedido)
    {
        var tipos = TiposBuscados(pedido); var claves = PalabrasClave(pedido);
        if (l.Notas.Count == 0 || (tipos.Count == 0 && claves.Count == 0)) return new();
        bool Dice(string renglon) =>
            tipos.Any(t => TiposDocumento.First(x => x.Tipo == t).Patron.IsMatch(renglon)) || claves.Any(k => Aparece(SinAcentos(renglon), k));
        return l.Notas
            .Select(n => (n, r: n.Texto.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(Dice)))
            .Where(x => x.r != null)
            .OrderByDescending(x => x.n.Cuando, StringComparer.Ordinal).Take(3)
            .Select(x => new NotaHallazgo { Sobre = x.n.Sobre.NumeroSobre, Enviado = x.n.Sobre.Enviado, Tipo = x.n.Tipo, Cuando = x.n.Cuando, Frase = Limpio(x.r!), Texto = x.n.Texto })
            .ToList();
    }

    /// <summary>Un renglón del documento que muestra por qué salió: el que tiene una palabra clave o, si no, la marca de su tipo.</summary>
    private static string? Extracto(string texto, List<string>? claves, List<string> tipos)
    {
        var renglones = texto.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? r = null;
        if (claves != null) r = renglones.FirstOrDefault(l => claves.Any(k => Aparece(SinAcentos(l), k)));
        r ??= renglones.FirstOrDefault(l => tipos.Any(t => TiposDocumento.First(x => x.Tipo == t).Patron.IsMatch(l)));
        r ??= renglones.FirstOrDefault(l => l.Length > 20);
        return r == null ? null : Recortar(Limpio(r), 180);
    }

    /// <summary>
    /// El texto de un soporte, leído UNA vez y guardado en disco (el archivo de M-Files no cambia): de un PDF con texto, sus palabras
    /// (gratis); de un PDF escaneado o una foto, el OCR de la app (Document Intelligence «prebuilt-read», las 3 primeras hojas).
    /// </summary>
    private Task<string?> TextoAsync(string sobre, SoportePrevio p, CancellationToken ct) =>
        TextoGuardadoAsync($"{sobre}|{p.Posicion}", p, async c => (await BajarAsync(sobre, p, c))?.Bytes, ct);

    /// <summary>
    /// Lo que se lee al ABRIR el cajón, antes de buscar (<see cref="PreparacionDocumentosPrevios"/>): los soportes que leería una
    /// búsqueda, en su orden (los grupos más cercanos y los más nuevos primero), sin las facturas (se leen solo si se busca una).
    /// </summary>
    public static List<(string Sobre, SoportePrevio Soporte)> SoportesParaPreparar(DocumentosPrevios d) =>
        d.Sobres.SelectMany(s => s.Soportes.Select(p => (s.NumeroSobre, p))).Take(MaxDocumentosBusqueda).ToList();

    /// <summary>Lee y guarda un soporte para que la búsqueda lo encuentre listo (mismo camino y mismo guardado que la búsqueda:
    /// si los dos lo piden a la vez, se baja una sola vez). Devuelve qué es, por su texto («Receta», «Historia clínica»…), para
    /// nombrarlo en el cajón; null si M-Files no lo tiene.</summary>
    public async Task<string?> PrepararAsync(string sobre, SoportePrevio p, CancellationToken ct) =>
        await TextoAsync(sobre, p, ct) is { } t ? TipoDe(t) : null;

    /// <summary>La clave de un documento de un sobre anterior en la pantalla («NA-2993409|2»).</summary>
    public static string ClaveDocumento(string sobre, SoportePrevio p) => $"{sobre}|{p.Posicion}";

    /// <summary>
    /// Qué es cada soporte que ya se leyó alguna vez (su texto está guardado), para nombrarlo en el cajón sin esperar: «Receta»,
    /// «Historia clínica»… Los que nunca se leyeron no salen (el cajón dice «Soporte» hasta que la preparación los lea).
    /// </summary>
    public async Task<Dictionary<string, string>> TiposYaLeidosAsync(DocumentosPrevios d, CancellationToken ct)
    {
        var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = DirCache();
        foreach (var s in d.Sobres)
            foreach (var p in s.Soportes)
            {
                var id = ClaveDocumento(s.NumeroSobre, p);
                if (!_cache.TryGetValue("docprev-texto:" + id, out string? t))
                {
                    var ruta = Path.Combine(dir, Hash(id) + ".txt");
                    t = File.Exists(ruta) ? await File.ReadAllTextAsync(ruta, ct) : null;
                }
                if (!string.IsNullOrWhiteSpace(t)) res[id] = TipoDe(t);
            }
        return res;
    }

    // De dónde salió cada texto en esta búsqueda (el servicio es por request): para el log de lo que tarda.
    private int _yaGuardados, _bajados, _conOcr;

    /// <summary>El texto de un archivo, leído UNA vez y guardado en disco con su <paramref name="id"/> (venga de M-Files o de Zendesk).</summary>
    private async Task<string?> TextoGuardadoAsync(string id, SoportePrevio p, Func<CancellationToken, Task<byte[]?>> bajar, CancellationToken ct)
    {
        var clave = "docprev-texto:" + id;
        if (_cache.TryGetValue(clave, out string? guardado)) { Interlocked.Increment(ref _yaGuardados); return guardado; }
        var ruta = Path.Combine(DirCache(), Hash(id) + ".txt");
        var candado = Candados.GetOrAdd(ruta, _ => new SemaphoreSlim(1, 1));
        await candado.WaitAsync(ct);
        try
        {
            string? texto = null;
            if (File.Exists(ruta)) { texto = await File.ReadAllTextAsync(ruta, ct); Interlocked.Increment(ref _yaGuardados); }
            else
            {
                var bytes = await bajar(ct);
                if (bytes == null) return null;
                Interlocked.Increment(ref _bajados);
                if (p.EsPdf) texto = TextoPdf(bytes);
                if ((texto?.Length ?? 0) < 80 && (p.EsPdf || p.EsFoto || p.Extension is "heic" or "tif" or "tiff"))
                { Interlocked.Increment(ref _conOcr); texto = await OcrAsync(bytes, ct); }
                texto ??= "";
                await File.WriteAllTextAsync(ruta, texto, ct);
            }
            _cache.Set(clave, texto, TimeSpan.FromHours(12));
            return texto;
        }
        finally { candado.Release(); }
    }

    /// <summary>Las palabras de las 3 primeras hojas de un PDF, por renglón (sin OCR). Vacío si es un escaneo.</summary>
    public static string TextoPdf(byte[] bytes)
    {
        try
        {
            using var pdf = PdfDocument.Open(bytes);
            var sb = new StringBuilder();
            foreach (var hoja in pdf.GetPages().Take(3))
                foreach (var renglon in hoja.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom / 3)).OrderByDescending(g => g.Key))
                    sb.AppendLine(string.Join(" ", renglon.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)));
            return sb.ToString();
        }
        catch (Exception) { return ""; }   // un PDF dañado o cifrado: que lo intente el OCR
    }

    private static readonly SemaphoreSlim CandadoOcr = new(1, 1);

    /// <summary>La configuración del OCR: una consulta y guardada 1 h. Los documentos se leen de a 4 y el DbContext no admite dos
    /// consultas a la vez («A second operation was started on this context»): por eso, con candado.</summary>
    private async Task<app_tramites.Models.ModelAi.OCRSetting?> ConfigOcrAsync(CancellationToken ct)
    {
        const string clave = "docprev-ocr";
        if (_cache.TryGetValue(clave, out app_tramites.Models.ModelAi.OCRSetting? c)) return c;
        await CandadoOcr.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(clave, out c)) return c;
            c = await _db.OCRSetting.AsNoTracking().FirstOrDefaultAsync(x => x.SettingCode == "DEFAULT" && x.PlatformCode == "AZURE", ct);
            _cache.Set(clave, c, TimeSpan.FromHours(1));
            return c;
        }
        finally { CandadoOcr.Release(); }
    }

    private async Task<string?> OcrAsync(byte[] bytes, CancellationToken ct)
    {
        var ocr = await ConfigOcrAsync(ct);
        if (ocr == null || string.IsNullOrWhiteSpace(ocr.ApiKey)) return null;
        var cliente = new DocumentIntelligenceClient(new Uri(ocr.Endpoint), new AzureKeyCredential(ocr.ApiKey));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        var op = await cliente.AnalyzeDocumentAsync(WaitUntil.Completed,
            new AnalyzeDocumentOptions("prebuilt-read", BinaryData.FromBytes(bytes)) { Pages = "1-3" }, cts.Token);
        return string.Join("\n", (op.Value.Pages ?? (IReadOnlyList<DocumentPage>)Array.Empty<DocumentPage>()).OrderBy(h => h.PageNumber)
            .SelectMany(h => (h.Lines ?? (IReadOnlyList<DocumentLine>)Array.Empty<DocumentLine>()).Select(l => l.Content)));
    }

    private static string DirCache()
    {
        // En App Service, D:\home es persistente y compartido entre instancias.
        var home = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") != null ? Environment.GetEnvironmentVariable("HOME") : null;
        var dir = home != null ? Path.Combine(home, "data", "nexus-docprevios") : Path.Combine(Path.GetTempPath(), "nexus-docprevios");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // ── Las búsquedas, guardadas en el caso ──────────────────────────────

    /// <summary>La nota del caso con sus búsquedas (JSON, la más nueva primero).</summary>
    public const string NotaBusquedas = "BusquedasSoportesPrevios";
    /// <summary>Cuántas búsquedas se guardan por caso (las más nuevas).</summary>
    public const int MaxBusquedasGuardadas = 30;

    private static readonly JsonSerializerOptions JsonGuardadas = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Una búsqueda como queda guardada: lo que se buscó, cómo, quién, cuándo y lo que salió de cada documento.</summary>
    public static BusquedaGuardada ParaGuardar(BusquedaPrevia b, string usuario, DateTime utc) => new()
    {
        FechaUtc = utc, Usuario = usuario, ConIa = b.ConIa, Revisados = b.Revisados, Sobres = b.Sobres, SinTexto = b.SinTexto, Pendientes = b.Pendientes,
        NotasLeidas = b.NotasLeidas, SinZendesk = b.SinZendesk,
        Pedidos = b.Pedidos.Select(p => new PedidoGuardado
        {
            Texto = p.Texto,
            Hallazgos = p.Hallazgos.Select(h => new HallazgoGuardado
            {
                Sobre = h.Sobre.NumeroSobre, Enviado = h.Sobre.Enviado, Grupo = h.Sobre.Grupo, Dias = h.Sobre.Dias, Posterior = h.Sobre.Posterior,
                Posicion = h.Soporte.Posicion, Extension = h.Soporte.Extension, Nombre = h.Soporte.Nombre, Adjunto = h.Soporte.AdjuntoZendesk,
                Tipo = h.Tipo, Coincide = h.Coincide, Porque = h.Porque, PorZendesk = h.PorZendesk,
            }).ToList(),
            Notas = p.Notas,
            Sobre = p.Sobre, SobreAjeno = p.SobreAjeno,
        }).ToList(),
    };

    /// <summary>La búsqueda guardada, otra vez como resultado (para mostrarla con la misma pantalla).</summary>
    public static BusquedaPrevia DeGuardada(BusquedaGuardada g) => new()
    {
        ConIa = g.ConIa, Revisados = g.Revisados, Sobres = g.Sobres, SinTexto = g.SinTexto, Pendientes = g.Pendientes,
        NotasLeidas = g.NotasLeidas, SinZendesk = g.SinZendesk,
        Pedidos = g.Pedidos.Select(p => new PedidoPrevio
        {
            Texto = p.Texto,
            Hallazgos = p.Hallazgos.Select(h => new HallazgoPrevio
            {
                Sobre = new SobrePrevio { NumeroSobre = h.Sobre, Enviado = h.Enviado, Grupo = h.Grupo, Dias = h.Dias, Posterior = h.Posterior },
                Soporte = new SoportePrevio { Posicion = h.Posicion, Extension = h.Extension, Nombre = h.Nombre, AdjuntoZendesk = h.Adjunto },
                Tipo = h.Tipo, Coincide = h.Coincide, Porque = h.Porque, PorZendesk = h.PorZendesk,
            }).ToList(),
            Notas = p.Notas ?? new(),
            Sobre = p.Sobre, SobreAjeno = p.SobreAjeno,
        }).ToList(),
    };

    /// <summary>
    /// A cada pedido que nombra un sobre por su número, ese sobre (si es del paciente: está en la lista) o la marca de que no es suyo
    /// (solo si se escribió con «NA-»: un número suelto puede ser un contrato o una receta). <paramref name="noEstan"/>: los que se
    /// buscaron en el broker y no son del paciente.
    /// </summary>
    public static void MarcarSobresNombrados(BusquedaPrevia b, DocumentosPrevios d, IReadOnlyCollection<string> noEstan)
    {
        foreach (var p in b.Pedidos)
        {
            var n = NumerosDeSobreEn(new[] { p.Texto }).FirstOrDefault();
            if (n == null) continue;
            if (d.Sobres.FirstOrDefault(s => s.NumeroSobre.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } s)
                p.Sobre = new SobreNombrado { Numero = s.NumeroSobre, Enviado = s.Enviado, Posterior = s.Posterior };
            else p.SobreAjeno = noEstan.Contains(n) && NumerosDeSobreEn(new[] { p.Texto }, soloConPrefijo: true).Contains(n);
        }
    }

    /// <summary>Las búsquedas guardadas de la nota (vacía si no hay o no se lee).</summary>
    public static List<BusquedaGuardada> LeerGuardadas(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<BusquedaGuardada>>(json, JsonGuardadas) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>La nota con la búsqueda nueva primero (hasta <see cref="MaxBusquedasGuardadas"/>).</summary>
    public static string AgregarGuardada(string? json, BusquedaGuardada g) =>
        JsonSerializer.Serialize(new[] { g }.Concat(LeerGuardadas(json)).Take(MaxBusquedasGuardadas).ToList(), JsonGuardadas);

    // ── Para el modelo ───────────────────────────────────────────────────

    /// <summary>Para el modelo (dictamen y chat): qué soportes llegaron antes, de qué diagnóstico y qué hacer con eso. Null si no hay.</summary>
    public static string? TextoParaModelo(DocumentosPrevios? d)
    {
        // Solo los sobres con soportes: un sobre que solo trajo facturas no tiene la historia, la receta ni la orden que falte.
        var conSoportes = d?.Sobres.Where(s => s.Soportes.Count > 0).ToList() ?? new();
        if (d == null || conSoportes.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"## Soportes que el paciente envió en sus otros sobres: los {d.Meses} meses antes de este y los que llegaron después, hasta hoy (no leídos: el auditor los ve y los busca en «Documentos de sobres anteriores»)");
        foreach (var s in conSoportes.Take(10))
            sb.AppendLine($"- {s.NumeroSobre} del {s.Enviado.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}: {s.Soportes.Count} soporte{(s.Soportes.Count == 1 ? "" : "s")}"
                          + (s.Grupo == "mismo" ? " · MISMO diagnóstico que este sobre"
                             : s.Grupo == "relacionado" ? " · diagnóstico RELACIONADO" + (s.Diagnosticos.Count > 0 ? $" ({string.Join(", ", s.Diagnosticos.Take(3))})" : "")
                             : s.Diagnosticos.Count > 0 ? $" · diagnóstico {string.Join(", ", s.Diagnosticos.Take(3))}" : "")
                          + (s.Posterior ? $" · POSTERIOR a este sobre ({s.Dias} días después)" : s.Vigente ? "" : $" · hace {s.Dias} días (más de {DiasVigencia}: puede no valer)")
                          + (s.DiagnosticoCliente != null ? $" · el cliente escribió: «{Recortar(s.DiagnosticoCliente, 120)}»" : "") + ".");
        if (conSoportes.Count > 10) sb.AppendLine($"- y {conSoportes.Count - 10} sobre{(conSoportes.Count - 10 == 1 ? "" : "s")} más.");
        sb.AppendLine("- Si este sobre no trae la historia clínica, la receta, la orden o el informe, pudo enviarlos en esos sobres (sobre todo en los del mismo diagnóstico): NO pidas la devolución por ese documento; di que el auditor lo busque en «Documentos de sobres anteriores» (cita los sobres por su número y fecha).");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Para «Pregúntale al caso», cuando el auditor nombra un sobre («están en el NA-2995665»): el chat NO lee sus documentos —no están
    /// en el caso y una respuesta con ellos no tendría su prueba a la vista—; dice si es uno de los sobres del paciente (la lista de
    /// «Soportes que el paciente envió en sus otros sobres», que ya tiene) y cómo traerlos al caso. Null si no nombra ninguno.
    /// </summary>
    public static string? InstruccionSobresNombrados(IReadOnlyList<string> numeros)
    {
        if (numeros.Count == 0) return null;
        var cuales = numeros.Count == 1 ? $"el sobre {numeros[0]}" : "los sobres " + string.Join(" y ", numeros);
        return $"## El auditor nombró {cuales}\n" +
               "No tienes sus documentos: no están en este caso y no se leyeron. No digas ni supongas qué traen, y no los pongas en «citas». " +
               "Si está en la lista de «Soportes que el paciente envió en sus otros sobres», di cuándo llegó y si fue antes o después de este sobre; " +
               "si no está, di que no aparece en esa lista y que igual se puede buscar por su número. " +
               "Y dile cómo usarlos, en pasos: 1) abrir la pestaña «Previos» de la izquierda (Documentos de sobres anteriores); 2) escribir el " +
               "número del sobre en la búsqueda y pulsar «Buscar»; 3) en cada documento que sirva, pulsar «Agregar al caso»; 4) pulsar " +
               "«Regenerar dictamen» para que lo tome en cuenta. Ya en el caso, puede volver a preguntarte por ellos.";
    }

    /// <summary>«VAGINITIS AGUDA» → «Vaginitis aguda».</summary>
    public static string Oracion(string s)
    {
        var t = Limpio(s).ToLower(new CultureInfo("es-EC"));
        return t.Length == 0 ? t : char.ToUpper(t[0], new CultureInfo("es-EC")) + t[1..];
    }

    public static string SinAcentos(string s) =>
        new string(s.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();

    private static string Limpio(string s) => Regex.Replace(s, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
    private static string Recortar(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
}
