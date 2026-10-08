using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>Las consultas en línea a los sitios del gobierno. Cada una es una llamada; el guardado es de <see cref="VerificacionPrestadorService"/>.</summary>
public interface IConsultorGobierno
{
    Task<SriContribuyente?> SriContribuyenteAsync(string ruc, CancellationToken ct);
    /// <summary>Null si el SRI no respondió o no dio establecimientos (siempre hay al menos la matriz: vacío = falla).</summary>
    Task<List<SriEstablecimiento>?> SriEstablecimientosAsync(string ruc, CancellationToken ct);
    /// <summary>La lista de permisos del RUC en ARCSA y el detalle SOLO de los establecimientos pedidos.</summary>
    Task<ArcsaConsulta> ArcsaPermisosAsync(string ruc, IReadOnlyCollection<string> establecimientos, CancellationToken ct);
    Task<AcessProfesional?> AcessTitulosAsync(string cedula, CancellationToken ct);
}

/// <summary>
/// SRI, ARCSA y ACESS por sus servicios públicos (probados el 6-oct-2026):
///  · SRI: JSON, sin clave; sin un User-Agent de navegador se queda colgado.
///  · ARCSA: el POST que hace la pantalla pública de consulta (reporteperfunc_new.php) y el detalle de cada
///    permiso (perfunctabla.php). Solo cubre farmacias y lo demás que vigila ARCSA; la consulta de
///    permisos de ACESS para hospitales y consultorios no tiene pantalla pública que funcione.
///  · ACESS títulos: GET con la cédula; devuelve HTML con la tabla de títulos y especialidades.
/// </summary>
public sealed class ConsultorGobierno : IConsultorGobierno
{
    public const string ClienteHttp = "Gobierno";
    private const string SriBase = "https://srienlinea.sri.gob.ec/sri-catastro-sujeto-servicio-internet/rest/";
    private const string ArcsaBase = "https://permisosfuncionamiento.controlsanitario.gob.ec/consulta_permisosf/";
    private const string AcessBase = "https://saccs.acess.gob.ec/publico/talentohumano/consultareg/";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _http;
    private readonly ILogger<ConsultorGobierno> _log;

    public ConsultorGobierno(IHttpClientFactory http, ILogger<ConsultorGobierno> log) { _http = http; _log = log; }

    public async Task<SriContribuyente?> SriContribuyenteAsync(string ruc, CancellationToken ct)
    {
        var json = await GetAsync(SriBase + "ConsolidadoContribuyente/obtenerPorNumerosRuc?ruc=" + Uri.EscapeDataString(ruc), null, ct);
        return LectorGobierno.SriContribuyente(json);
    }

    public async Task<List<SriEstablecimiento>?> SriEstablecimientosAsync(string ruc, CancellationToken ct)
    {
        var json = await GetAsync(SriBase + "Establecimiento/consultarPorNumeroRuc?numeroRuc=" + Uri.EscapeDataString(ruc), null, ct);
        var lista = LectorGobierno.SriEstablecimientos(json);
        return lista.Count == 0 ? null : lista;   // un RUC siempre tiene su matriz: vacío es que el SRI no contestó bien
    }

    public async Task<ArcsaConsulta> ArcsaPermisosAsync(string ruc, IReadOnlyCollection<string> establecimientos, CancellationToken ct)
    {
        var cliente = _http.CreateClient(ClienteHttp);
        using var req = new HttpRequestMessage(HttpMethod.Post, ArcsaBase + "reporteperfunc_new.php")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["t_ruc"] = ruc, ["t_establecimiento"] = "", ["t_permisof"] = "", ["r_tipobusqueda"] = "ruc"
            })
        };
        req.Headers.Referrer = new Uri(ArcsaBase + "index.php");
        using var resp = await cliente.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var lista = LectorGobierno.ArcsaLista(await resp.Content.ReadAsStringAsync(ct));
        var res = new ArcsaConsulta { Total = lista.Count };
        // El detalle solo de los establecimientos de la factura: DIFARE tiene 1.604 permisos.
        var quiero = new HashSet<string>(establecimientos.Select(LectorGobierno.NormalizarEstablecimiento));
        foreach (var p in lista)
        {
            var esDeLaFactura = quiero.Contains(LectorGobierno.NormalizarEstablecimiento(p.Establecimiento));
            if (esDeLaFactura && !string.IsNullOrWhiteSpace(p.Id))
            {
                try
                {
                    var html = await GetAsync(ArcsaBase + "perfunctabla.php?idpf=" + Uri.EscapeDataString(p.Id) + "&numperf=", ArcsaBase + "index.php", ct);
                    LectorGobierno.ArcsaDetalle(html, p);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { _log.LogWarning(ex, "ARCSA: sin detalle del permiso {Id} ({Ruc}).", p.Id, ruc); }
            }
            if (esDeLaFactura || lista.Count <= 20) res.Permisos.Add(p);
        }
        return res;
    }

    public async Task<AcessProfesional?> AcessTitulosAsync(string cedula, CancellationToken ct)
    {
        var html = await GetAsync(AcessBase + "titulosreg/" + Uri.EscapeDataString(cedula), AcessBase, ct);
        var p = LectorGobierno.AcessTitulos(html);
        if (p != null) p.Cedula = cedula;
        return p;
    }

    private async Task<string> GetAsync(string url, string? referer, CancellationToken ct)
    {
        var cliente = _http.CreateClient(ClienteHttp);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (referer != null) req.Headers.Referrer = new Uri(referer);
        using var resp = await cliente.SendAsync(req, ct);
        // El SRI contesta 404 con su página de error cuando está caído o bloquea (medido 6-oct-2026): es una falla, no «sin datos».
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)resp.StatusCode} {resp.ReasonPhrase} en {req.RequestUri?.Host}");
        return await resp.Content.ReadAsStringAsync(ct);
    }
}

/// <summary>Cómo se lee lo que devuelve cada sitio. Funciones puras: se prueban con respuestas capturadas.</summary>
public static class LectorGobierno
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static SriContribuyente? SriContribuyente(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var d = JsonDocument.Parse(json);
        var raiz = d.RootElement;
        if (raiz.ValueKind == JsonValueKind.Array) { if (raiz.GetArrayLength() == 0) return null; raiz = raiz[0]; }
        if (raiz.ValueKind != JsonValueKind.Object) return null;
        string? S(string n) => raiz.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var c = new SriContribuyente
        {
            NumeroRuc = S("numeroRuc"), RazonSocial = S("razonSocial"), Estado = S("estadoContribuyenteRuc"),
            ActividadPrincipal = S("actividadEconomicaPrincipal"), TipoContribuyente = S("tipoContribuyente"),
            Fantasma = Si(S("contribuyenteFantasma")), TransaccionesInexistentes = Si(S("transaccionesInexistente")),
            MotivoCancelacion = S("motivoCancelacionSuspension"),
        };
        if (raiz.TryGetProperty("informacionFechasContribuyente", out var f) && f.ValueKind == JsonValueKind.Object)
        {
            string? F(string n) => f.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? Fecha(v.GetString()) : null;
            c.FechaInicio = F("fechaInicioActividades"); c.FechaCese = F("fechaCese"); c.FechaReinicio = F("fechaReinicioActividades");
        }
        if (raiz.TryGetProperty("representantesLegales", out var r) && r.ValueKind == JsonValueKind.Array)
            foreach (var x in r.EnumerateArray())
                if (x.TryGetProperty("nombre", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                    c.RepresentantesLegales.Add(n.GetString()!);
        return c;
    }

    public static List<SriEstablecimiento> SriEstablecimientos(string? json)
    {
        var res = new List<SriEstablecimiento>();
        if (string.IsNullOrWhiteSpace(json)) return res;
        using var d = JsonDocument.Parse(json);
        if (d.RootElement.ValueKind != JsonValueKind.Array) return res;
        foreach (var e in d.RootElement.EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            res.Add(new SriEstablecimiento
            {
                Numero = S("numeroEstablecimiento"), NombreComercial = S("nombreFantasiaComercial"), Tipo = S("tipoEstablecimiento"),
                Direccion = S("direccionCompleta"), Estado = S("estado"), Matriz = Si(S("matriz"))
            });
        }
        return res;
    }

    public static List<ArcsaPermiso> ArcsaLista(string? json)
    {
        var res = new List<ArcsaPermiso>();
        if (string.IsNullOrWhiteSpace(json)) return res;
        using var d = JsonDocument.Parse(json);
        if (d.RootElement.ValueKind != JsonValueKind.Array) return res;
        foreach (var e in d.RootElement.EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.ToString() : null) : null;
            res.Add(new ArcsaPermiso { Id = S("id"), Establecimiento = S("numero_establecimiento"), RazonSocial = S("razon_social"), Observacion = S("observacion") });
        }
        return res;
    }

    /// <summary>El detalle del permiso (perfunctabla.php): una tabla de etiqueta | valor.</summary>
    public static void ArcsaDetalle(string? html, ArcsaPermiso p)
    {
        var celdas = Celdas(html);
        string? V(string etiqueta)
        {
            for (var i = 0; i + 1 < celdas.Count; i++)
                if (string.Equals(celdas[i], etiqueta, StringComparison.OrdinalIgnoreCase)) return celdas[i + 1];
            return null;
        }
        p.NumeroPermiso = V("NÚMERO DE PERMISO DE FUNCIONAMIENTO");
        p.FechaEmision = FechaDmy(V("FECHA DE EMISIÓN DEL PERMISO"));
        p.FechaVigencia = FechaDmy(V("FECHA DE VIGENCIA DEL PERMISO"));
        p.TipoEstablecimiento = V("TIPO DE ESTABLECIMIENTO");
        p.Direccion = V("DIRECCIÓN");
        var cad = V("CADUCADO");
        p.Caducado = cad == null ? null : Si(cad);
    }

    public static AcessProfesional? AcessTitulos(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var p = new AcessProfesional();
        var mNombre = Regex.Match(Texto(Regex.Replace(html, @"<table.*?</table>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase)),
                                  @"Nombres:\s*(.+?)\s*$", RegexOptions.IgnoreCase);
        if (mNombre.Success) p.Nombres = mNombre.Groups[1].Value.Trim();
        var filas = Filas(html);
        var encabezado = filas.FindIndex(f => f.Count >= 5 && f.Any(c => c.StartsWith("Título", StringComparison.OrdinalIgnoreCase)));
        if (encabezado < 0) return string.IsNullOrWhiteSpace(p.Nombres) ? null : p;
        var cols = filas[encabezado];
        int Col(string nombre) => cols.FindIndex(c => c.Contains(nombre, StringComparison.OrdinalIgnoreCase));
        int iTit = Col("Título"), iNiv = Col("Nivel"), iIns = Col("Institución"), iTipo = Col("Tipo"), iGrad = Col("Graduación"),
            iReg = Col("Número de Registro"), iProf = Col("Profesión"), iFReg = Col("Fecha de Registro");
        foreach (var f in filas.Skip(encabezado + 1))
        {
            if (f.Count < cols.Count) continue;
            string? C(int i) => i >= 0 && i < f.Count && !string.IsNullOrWhiteSpace(f[i]) ? f[i] : null;
            if (C(iTit) == null && C(iProf) == null) continue;
            p.Titulos.Add(new AcessTitulo
            {
                Titulo = C(iTit), Nivel = C(iNiv), Institucion = C(iIns), Tipo = C(iTipo), FechaGraduacion = C(iGrad),
                NumeroRegistro = C(iReg), Profesion = C(iProf), FechaRegistro = C(iFReg)
            });
        }
        return p.Titulos.Count == 0 && string.IsNullOrWhiteSpace(p.Nombres) ? null : p;
    }

    /// <summary>"001" de "001-040-000006396"; "237" y "0237" son el mismo establecimiento.</summary>
    public static string? EstablecimientoDeFactura(string? numeroFactura)
    {
        if (string.IsNullOrWhiteSpace(numeroFactura)) return null;
        var m = Regex.Match(numeroFactura.Trim(), @"^(\d{3})-\d{3}-\d{6,9}$");
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string NormalizarEstablecimiento(string? e) =>
        int.TryParse((e ?? "").Trim(), out var n) ? n.ToString() : (e ?? "").Trim();

    // ── auxiliares ──
    private static bool Si(string? v) => string.Equals(v?.Trim(), "SI", StringComparison.OrdinalIgnoreCase);

    /// <summary>"2017-05-18 00:00:00.0" → "2017-05-18".</summary>
    private static string? Fecha(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim().Length >= 10 ? v.Trim()[..10] : v.Trim();

    /// <summary>"05-06-2016" (ARCSA) → "2016-06-05".</summary>
    private static string? FechaDmy(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var m = Regex.Match(v.Trim(), @"^(\d{2})-(\d{2})-(\d{4})");
        return m.Success ? $"{m.Groups[3].Value}-{m.Groups[2].Value}-{m.Groups[1].Value}" : v.Trim();
    }

    private static string Texto(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(Regex.Replace(html, @"<(script|style).*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase),
            @"<[^>]+>", " "), @"\s+", " ")).Trim();

    private static List<List<string>> Filas(string? html)
    {
        var res = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(html)) return res;
        var limpio = Regex.Replace(html, @"<(script|style).*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match fila in Regex.Matches(limpio, @"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            res.Add(Regex.Matches(fila.Groups[1].Value, @"<t[dh][^>]*>(.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
                .Select(c => Texto(c.Groups[1].Value)).ToList());
        return res;
    }

    private static List<string> Celdas(string? html) => Filas(html).SelectMany(f => f).ToList();
}
