using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_tramites.Models.ModelAi;
using app_tramites.Models.ViewModel;
using app_tramites.Services.Ai.Tools;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Documents;

// ============================================================
// REQ-019 T22 — Proveedor documental Armonix (REESCRITO al flujo real y PROBADO).
//
// Antes llamaba a endpoints /api/sobres/* de api-armonix apuntando a un
// ambiente donde el sobre no existía → "no busca en nada".
//
// Flujo correcto (validado en vivo con el sobre NA-2612551):
//   1) Sobre         → SQL directo a bdd_Salud_Consultas.dbo.Sobre (por NumeroSobre).
//   2) Documentos    → M-Files (ServicioGestionDocumentos):
//        buscar    POST {base}/Objetos/Busqueda?idClase=60  body [{Codigo:1095, Valor:NumeroSobre}]
//        descargar POST {base}/Archivos/Descarga?idClase=60 body [{Codigo:0,   Valor:Nombre}]
//   Auth vía ISaludsaTokenProvider (OAuth2 password grant + cabeceras Saludsa).
//
// Config:
//   ConnectionStrings:SaludConsultas         → cadena a bdd_Salud_Consultas (salud37 pruebas / salud34 prod)
//   Saludsa:BaseUrls:GestionDocumentos       → base del ServicioGestionDocumentos (incluye /api)
//   Saludsa:MFiles:IdClaseDocumentos         → idClase de búsqueda (default 60)
// ============================================================

/// <summary>
/// Implementación de <see cref="IDocumentSourceProvider"/> que resuelve el sobre
/// consultando directamente <c>bdd_Salud_Consultas.dbo.Sobre</c> y obtiene sus
/// documentos escaneados desde M-Files (ServicioGestionDocumentos).
/// </summary>
public sealed class ArmonixDocumentProvider : IDocumentSourceProvider
{
    // Códigos de metadato M-Files (de MFilesConstants de api-armonix)
    private const int CODIGO_NUMERO_SOBRE   = 1095; // filtro de búsqueda por sobre
    private const int CODIGO_BUSQUEDA_ARCHIVO = 0;   // filtro de descarga por nombre de archivo
    private const int DEFAULT_ID_CLASE_DOCS = 60;    // clase "Sobres-Reembolso-Electronico" (pruebas y prod)

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISaludsaTokenProvider _tokenProvider;
    private readonly IOcrIngestService _ingest;
    private readonly IConfiguration _config;
    private readonly ILogger<ArmonixDocumentProvider> _logger;

    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    /// <summary>Inicializa el proveedor con sus dependencias.</summary>
    public ArmonixDocumentProvider(
        IHttpClientFactory httpClientFactory,
        ISaludsaTokenProvider tokenProvider,
        IOcrIngestService ingest,
        IConfiguration config,
        ILogger<ArmonixDocumentProvider> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _tokenProvider     = tokenProvider     ?? throw new ArgumentNullException(nameof(tokenProvider));
        _ingest            = ingest            ?? throw new ArgumentNullException(nameof(ingest));
        _config            = config            ?? throw new ArgumentNullException(nameof(config));
        _logger            = logger            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ── BuscarSobres — SQL directo a bdd_Salud_Consultas ──────────────────

    /// <summary>
    /// Resuelve el/los sobre(s) consultando <c>bdd_Salud_Consultas.dbo.Sobre</c>.
    /// Soporta tres criterios (REQ-019 búsqueda unificada):
    /// <list type="bullet">
    ///   <item><b>Número de sobre</b> — igualdad exacta (p. ej. "NA-2612551").</item>
    ///   <item><b>Nombre del cliente</b> — LIKE sobre <c>PersonaContacto</c> (mín. 4 caracteres).</item>
    ///   <item><b>Cédula</b> — resuelve contratos vía api-contrato
    ///     (<c>ObtenerContratosPorDocumentoChatBot</c>, requiere año de nacimiento)
    ///     y trae los sobres de esos contratos.</item>
    /// </list>
    /// El estado se resuelve contra <c>dbo.EstadosSobre</c> (nombre real, no el id).
    /// </summary>
    /// <param name="numeroSobre">Número del sobre (p. ej. "NA-2612551").</param>
    /// <param name="cedula">Cédula del afiliado (requiere <paramref name="anioNacimiento"/>).</param>
    /// <param name="nombre">Nombre (o parte) del cliente/titular.</param>
    /// <param name="anioNacimiento">Año de nacimiento del titular (solo búsqueda por cédula).</param>
    /// <param name="ct">Token de cancelación.</param>
    public async Task<IReadOnlyList<ArmonixSobreResueltoDto>> BuscarSobresAsync(
        string? numeroSobre,
        string? cedula,
        string? nombre = null,
        int? anioNacimiento = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(numeroSobre))
        {
            return await ConsultarSobresSqlAsync(
                "s.NumeroSobre = @p0",
                cmd => cmd.Parameters.Add(new SqlParameter("@p0", System.Data.SqlDbType.VarChar, 50)
                    { Value = numeroSobre.Trim() }),
                top: 20, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(nombre))
        {
            var termino = nombre.Trim();
            if (termino.Length < 4)
                throw new ArgumentException(
                    "Para buscar por nombre escribe al menos 4 caracteres (p. ej. un apellido).");

            // Escapar comodines de LIKE para que el término sea literal.
            var like = "%" + termino
                .Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";

            return await ConsultarSobresSqlAsync(
                "s.PersonaContacto LIKE @p0",
                cmd => cmd.Parameters.Add(new SqlParameter("@p0", System.Data.SqlDbType.NVarChar, 200)
                    { Value = like }),
                top: 30, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(cedula))
        {
            // 1) cédula → contratos (api-contrato ObtenerContratoPorDocumento: solo cédula, sin año)
            var contratos = await ResolverContratosPorCedulaAsync(cedula.Trim(), ct)
                .ConfigureAwait(false);

            if (contratos.Count == 0)
                return Array.Empty<ArmonixSobreResueltoDto>();

            // 2) contratos → sobres (IN parametrizado)
            var paramNames = contratos.Select((_, i) => $"@p{i}").ToArray();
            return await ConsultarSobresSqlAsync(
                $"s.NumeroContrato IN ({string.Join(", ", paramNames)})",
                cmd =>
                {
                    for (var i = 0; i < contratos.Count; i++)
                        cmd.Parameters.Add(new SqlParameter($"@p{i}", System.Data.SqlDbType.Int)
                            { Value = contratos[i] });
                },
                top: 50, ct).ConfigureAwait(false);
        }

        throw new ArgumentException(
            "Debe informar el número de sobre, la cédula (+ año de nacimiento) o el nombre del cliente.");
    }

    /// <summary>
    /// SELECT compartido de sobres con el nombre real del estado
    /// (<c>dbo.EstadosSobre.NombreEstado</c>) y ordenado por recepción descendente.
    /// </summary>
    private async Task<IReadOnlyList<ArmonixSobreResueltoDto>> ConsultarSobresSqlAsync(
        string whereClause,
        Action<SqlCommand> bindParams,
        int top,
        CancellationToken ct)
    {
        var connStr    = ResolveSaludConsultasConnectionString();
        var resultados = new List<ArmonixSobreResueltoDto>();

        var sql = $@"
            SELECT TOP ({top})
                   s.IdSobre, s.NumeroSobre, s.IdEstadoSobre, es.NombreEstado, s.NumeroContrato,
                   s.CodigoRegion, s.CodigoProducto, s.ValorPresentado,
                   s.PersonaContacto, s.FechaRecepcion
            FROM   dbo.Sobre s WITH (NOLOCK)
            LEFT JOIN dbo.EstadosSobre es WITH (NOLOCK) ON es.IdEstadoSobre = s.IdEstadoSobre
            WHERE  {whereClause}
            ORDER BY s.FechaRecepcion DESC, s.IdSobre DESC;";

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = new SqlCommand(sql, conn);
        bindParams(cmd);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var numContrato = reader["NumeroContrato"]  == DBNull.Value ? (int?)null : Convert.ToInt32(reader["NumeroContrato"]);
            var idEstado    = reader["IdEstadoSobre"]   == DBNull.Value ? 0          : Convert.ToInt32(reader["IdEstadoSobre"]);
            var nombreEst   = reader["NombreEstado"]    == DBNull.Value ? null       : reader["NombreEstado"]?.ToString();
            var fechaRecep  = reader["FechaRecepcion"]  == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(reader["FechaRecepcion"]);
            var valor       = reader["ValorPresentado"] == DBNull.Value ? (decimal?)null  : Convert.ToDecimal(reader["ValorPresentado"]);

            resultados.Add(new ArmonixSobreResueltoDto
            {
                NumeroSobre           = reader["NumeroSobre"]?.ToString()    ?? string.Empty,
                CodigoRegion          = reader["CodigoRegion"]?.ToString()   ?? string.Empty,
                CodigoProducto        = reader["CodigoProducto"]?.ToString() ?? string.Empty,
                NumeroContrato        = numContrato?.ToString()              ?? string.Empty,
                NumeroPersonaPaciente = string.Empty, // M-Files no lo requiere para el filtro por sobre
                NombreTitular         = reader["PersonaContacto"]?.ToString() ?? string.Empty,
                EstadoSobre           = string.IsNullOrWhiteSpace(nombreEst) ? $"Estado {idEstado}" : nombreEst,
                FechaRecepcion        = fechaRecep,
                ValorPresentado       = valor
            });
        }

        return resultados;
    }

    /// <summary>
    /// Resuelve los números de contrato de un afiliado por cédula llamando a
    /// <c>GET {api-contrato}/api/contrato/ObtenerContratoPorDocumento</c>
    /// (contratos activos; NO requiere año de nacimiento).
    /// El parseo es tolerante: recorre la respuesta buscando <c>NumeroContrato</c>.
    /// </summary>
    private async Task<List<int>> ResolverContratosPorCedulaAsync(
        string cedula, CancellationToken ct)
    {
        var baseUrl = _config["Saludsa:BaseUrls:ApiContrato"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "[T22 B1] 'Saludsa:BaseUrls:ApiContrato' no está configurada " +
                "(necesaria para buscar sobres por cédula).");

        // tipoDocumento=C (no "CEDULA"): la API SOLO acepta la letra. Con la
        // palabra completa devuelve "No existen datos de: contratos" -mismo caso
        // que resolver_contrato_por_cedula-. Y canalAcceso=APP-WEB para que
        // traiga TODOS los contratos, no vacio en corporativos/telemedicina.
        var url = $"{baseUrl.TrimEnd('/')}/api/contrato/ObtenerContratoPorDocumento" +
                  $"?tipoDocumento=C&numeroDocumento={Uri.EscapeDataString(cedula)}" +
                  $"&codigoProducto=True&canalAcceso=APP-WEB";

        var authHeaders = await _tokenProvider.GetAuthHeadersAsync(ct).ConfigureAwait(false);

        using var http = _httpClientFactory.CreateClient("SaludsaInternalApi");
        using var msg  = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in authHeaders)
            msg.Headers.TryAddWithoutValidation(name, value);

        using var response = await http.SendAsync(msg, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"[T22] api-contrato respondió {(int)response.StatusCode} al resolver la cédula: {body}",
                null, response.StatusCode);

        // Parseo tolerante al shape (RespuestaGenericaServicio<RespuestaPaginado<Contrato>>):
        // se recorre TODO el árbol recolectando cualquier propiedad "NumeroContrato".
        var contratos = new List<int>();
        using var doc = JsonDocument.Parse(body);
        RecolectarNumerosContrato(doc.RootElement, contratos);
        return contratos.Distinct().ToList();
    }

    /// <summary>Recorre recursivamente el JSON recolectando valores de "NumeroContrato".</summary>
    private static void RecolectarNumerosContrato(JsonElement el, List<int> acc)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "NumeroContrato", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var n))
                            acc.Add(n);
                        else if (prop.Value.ValueKind == JsonValueKind.String
                                 && int.TryParse(prop.Value.GetString(), out var s))
                            acc.Add(s);
                    }
                    else
                    {
                        RecolectarNumerosContrato(prop.Value, acc);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                    RecolectarNumerosContrato(item, acc);
                break;
        }
    }

    // ── ListarDocumentos — M-Files /Objetos/Busqueda ──────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Busca en M-Files los objetos del sobre (idClase=60, filtrando SOLO por
    /// número de sobre — agregar región/producto/contrato hace fallar la búsqueda)
    /// y devuelve los nombres de los documentos, sin descargar el binario.
    /// </remarks>
    public async Task<IReadOnlyList<string>> ListarDocumentosAsync(
        SobreDocumentosFilter filter,
        CancellationToken ct = default)
    {
        ValidarNumeroSobre(filter);
        var objetos = await BuscarObjetosMFilesAsync(filter.NumeroSobre.Trim(), ct).ConfigureAwait(false);
        return objetos
            .Select(o => o.Nombre ?? string.Empty)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();
    }

    /// <summary>
    /// Un archivo de M-Files por su nombre (el que da la búsqueda del sobre), sin OCR: para verlo en el visor. Null si M-Files
    /// no lo devuelve. Quien lo llama ya comprobó que el sobre y el archivo le corresponden.
    /// </summary>
    public async Task<byte[]?> DescargarArchivoAsync(string nombreArchivo, CancellationToken ct = default)
    {
        try
        {
            var b64 = await DescargarDocumentoMFilesAsync(nombreArchivo, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(b64) ? null : Convert.FromBase64String(b64);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "M-Files no devolvió {Archivo}.", nombreArchivo);
            return null;
        }
    }

    // ── ImportarDocumentos — M-Files /Archivos/Descarga → OCR → DataFile ──

    /// <inheritdoc />
    /// <remarks>
    /// Descarga cada documento del sobre desde M-Files (Base64), ejecuta OCR con
    /// <see cref="IOcrIngestService"/> y crea los <see cref="DataFile"/> en el caso.
    /// </remarks>
    public async Task<ImportarDocumentosResult> ImportarDocumentosAsync(
        SobreDocumentosFilter filter,
        ProcessCase caso,
        OCRDbContext db,
        CancellationToken ct = default)
    {
        ValidarNumeroSobre(filter);
        var numeroSobre = filter.NumeroSobre.Trim();

        // 1) Listar objetos (nombre + extensión) del sobre en M-Files
        var objetos = await BuscarObjetosMFilesAsync(numeroSobre, ct).ConfigureAwait(false);

        var dataFileIds  = new List<int>();
        var advertencias = new List<string>();

        if (objetos.Count == 0)
            advertencias.Add($"No se encontraron documentos en M-Files para el sobre '{numeroSobre}'.");

        // 2) Descargar → OCR → DataFile por cada documento
        foreach (var obj in objetos)
        {
            var nombre = obj.Nombre;
            if (string.IsNullOrWhiteSpace(nombre))
                continue;

            try
            {
                var extension = NormalizarExtension(obj.Archivos?.FirstOrDefault()?.Extension);

                var contenidoB64 = await DescargarDocumentoMFilesAsync(nombre, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(contenidoB64))
                {
                    advertencias.Add($"El documento '{nombre}' llegó sin contenido desde M-Files.");
                    continue;
                }

                var fileName = nombre.Contains('.') ? nombre : nombre + extension;

                string fileUrl;
                string ocrText;
                List<PaginaOcr> paginasOcr = new();
                try
                {
                    var ocrFile = new OcrFile
                    {
                        FileName  = fileName,
                        Content   = contenidoB64,
                        Extension = extension
                    };
                    // REQ-019: versión detallada → conserva el OCR por página
                    var ocrRes = await _ingest.ProcessFileDetailedAsync(ocrFile).ConfigureAwait(false);
                    fileUrl    = ocrRes.Url;
                    ocrText    = ocrRes.Text;
                    paginasOcr = ocrRes.Paginas;
                }
                catch (Exception ocrEx)
                {
                    _logger.LogWarning(ocrEx, "[T22] OCR falló para documento M-Files {NombreDoc}; se sube solo el blob.", nombre);
                    advertencias.Add($"OCR no disponible para '{nombre}': {ocrEx.Message}");

                    var bytes = Convert.FromBase64String(contenidoB64);
                    using var ms = new MemoryStream(bytes);
                    fileUrl = await _ingest.UploadFileAsync(ms, extension).ConfigureAwait(false);
                    ocrText = string.Empty;
                }

                var dataFile = new DataFile
                {
                    IsFileUri    = true,
                    FileUri      = fileUrl,
                    Text         = ocrText,
                    CaseCode     = caso.CaseCode,
                    CreatedDate  = DateTime.UtcNow,
                    OriginalName = fileName
                };
                db.DataFile.Add(dataFile);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                dataFileIds.Add(dataFile.Id);

                // REQ-019: OCR POR PÁGINA (habilita tags/clasificación por página)
                var paginas = OcrPaginaPersistencia.Materializar(dataFile.Id, paginasOcr);
                if (paginas.Count > 0)
                {
                    db.DataFilePage.AddRange(paginas);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[T22] Error al procesar documento M-Files {NombreDoc}.", nombre);
                advertencias.Add($"No se pudo procesar '{nombre}': {ex.Message}");
            }
        }

        return new ImportarDocumentosResult
        {
            DataFileIds  = dataFileIds,
            Advertencias = advertencias
        };
    }

    /// <summary>
    /// Agrega al caso UN documento que ya se bajó (un soporte de un sobre anterior): lo mismo que la importación del sobre — OCR
    /// por hoja, el archivo al blob y su <see cref="DataFile"/> con sus páginas. Si el OCR falla, sube solo el archivo (sin texto).
    /// <paramref name="extension"/> con punto («.pdf»). Devuelve el Id del DataFile.
    /// </summary>
    public async Task<int> AgregarArchivoAlCasoAsync(byte[] bytes, string fileName, string extension, ProcessCase caso, OCRDbContext db, CancellationToken ct = default)
    {
        string fileUrl, ocrText;
        List<PaginaOcr> paginasOcr = new();
        try
        {
            var ocrRes = await _ingest.ProcessFileDetailedAsync(new OcrFile { FileName = fileName, Content = Convert.ToBase64String(bytes), Extension = extension }).ConfigureAwait(false);
            fileUrl = ocrRes.Url; ocrText = ocrRes.Text; paginasOcr = ocrRes.Paginas;
        }
        catch (Exception ocrEx)
        {
            _logger.LogWarning(ocrEx, "OCR falló para {Archivo}; se sube solo el archivo.", fileName);
            using var ms = new MemoryStream(bytes);
            fileUrl = await _ingest.UploadFileAsync(ms, extension).ConfigureAwait(false);
            ocrText = string.Empty;
        }
        var dataFile = new DataFile { IsFileUri = true, FileUri = fileUrl, Text = ocrText, CaseCode = caso.CaseCode, CreatedDate = DateTime.UtcNow, OriginalName = fileName };
        db.DataFile.Add(dataFile);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var paginas = OcrPaginaPersistencia.Materializar(dataFile.Id, paginasOcr);
        if (paginas.Count > 0)
        {
            db.DataFilePage.AddRange(paginas);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return dataFile.Id;
    }

    // ── ImportarDocumentos SIN OCR (rápido) — solo descarga + blob ─────────

    /// <summary>
    /// Trae los documentos del sobre desde M-Files y los sube a Blob como
    /// <see cref="DataFile"/> <b>sin ejecutar OCR</b> (Text vacío). Es la parte
    /// "rápida" para que el auditor vea los PDF de inmediato en el visor; el OCR
    /// se hace después, en la generación del dictamen (<see cref="OcrDocumentosPendientesAsync"/>).
    /// </summary>
    public async Task<ImportarDocumentosResult> ImportarDocumentosSinOcrAsync(
        SobreDocumentosFilter filter,
        ProcessCase caso,
        OCRDbContext db,
        CancellationToken ct = default)
    {
        ValidarNumeroSobre(filter);
        var numeroSobre = filter.NumeroSobre.Trim();

        var objetos = await BuscarObjetosMFilesAsync(numeroSobre, ct).ConfigureAwait(false);
        var ids  = new List<int>();
        var adv  = new List<string>();
        if (objetos.Count == 0)
            adv.Add($"No se encontraron documentos en M-Files para el sobre '{numeroSobre}'.");

        foreach (var obj in objetos)
        {
            var nombre = obj.Nombre;
            if (string.IsNullOrWhiteSpace(nombre)) continue;
            try
            {
                var ext = NormalizarExtension(obj.Archivos?.FirstOrDefault()?.Extension);
                var b64 = await DescargarDocumentoMFilesAsync(nombre, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(b64)) { adv.Add($"'{nombre}' llegó sin contenido."); continue; }

                var fileName = nombre.Contains('.') ? nombre : nombre + ext;
                var bytes = Convert.FromBase64String(b64);
                using var ms = new MemoryStream(bytes);
                var fileUrl = await _ingest.UploadFileAsync(ms, ext).ConfigureAwait(false);

                var dataFile = new DataFile
                {
                    IsFileUri    = true,
                    FileUri      = fileUrl,
                    Text         = string.Empty,   // OCR diferido
                    CaseCode     = caso.CaseCode,
                    CreatedDate  = DateTime.UtcNow,
                    OriginalName = fileName
                };
                db.DataFile.Add(dataFile);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                ids.Add(dataFile.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[T22] Fast import falló para {NombreDoc}.", nombre);
                adv.Add($"No se pudo traer '{nombre}': {ex.Message}");
            }
        }

        return new ImportarDocumentosResult { DataFileIds = ids, Advertencias = adv };
    }

    /// <summary>
    /// OCR diferido: para los <see cref="DataFile"/> del caso que no tienen texto,
    /// re-descarga el binario de M-Files, ejecuta OCR y actualiza el texto (+ páginas).
    /// Devuelve cuántos documentos se OCR-izaron.
    /// </summary>
    public async Task<int> OcrDocumentosPendientesAsync(
        string numeroSobre,
        ProcessCase caso,
        OCRDbContext db,
        CancellationToken ct = default)
    {
        // Pendiente = sin texto Y sin hojas. Un documento en blanco ya leído tiene su hoja guardada
        // (vacía): re-leerlo en cada dictamen chocaba con UQ_DataFilePage_File_Page y dejaba la hoja
        // rechazada en el ChangeTracker → el SaveChanges siguiente (la ejecución) fallaba con
        // "An error occurred while saving the entity changes" (NA-2964202, 30-sep-2026).
        var ids = caso.DataFile.Select(f => f.Id).ToList();
        var conHojas = (await db.DataFilePage.AsNoTracking()
                .Where(p => ids.Contains(p.DataFileId))
                .Select(p => p.DataFileId).Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var pendientes = caso.DataFile.Where(f => string.IsNullOrWhiteSpace(f.Text) && !conHojas.Contains(f.Id)).ToList();
        if (pendientes.Count == 0) return 0;

        var objetos = await BuscarObjetosMFilesAsync(numeroSobre.Trim(), ct).ConfigureAwait(false);
        var ocrCount = 0;

        foreach (var df in pendientes)
        {
            var obj = objetos.FirstOrDefault(o =>
                !string.IsNullOrWhiteSpace(o.Nombre) &&
                df.OriginalName != null &&
                df.OriginalName.StartsWith(o.Nombre!, StringComparison.OrdinalIgnoreCase));
            if (obj?.Nombre == null) continue;

            try
            {
                var ext = NormalizarExtension(obj.Archivos?.FirstOrDefault()?.Extension);
                var b64 = await DescargarDocumentoMFilesAsync(obj.Nombre, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(b64)) continue;

                var ocrFile = new OcrFile { FileName = df.OriginalName!, Content = b64, Extension = ext };
                var ocrRes  = await _ingest.ProcessFileDetailedAsync(ocrFile).ConfigureAwait(false);
                df.Text = ocrRes.Text;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);

                var paginas = OcrPaginaPersistencia.Materializar(df.Id, ocrRes.Paginas);
                if (paginas.Count > 0)
                {
                    db.DataFilePage.AddRange(paginas);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
                ocrCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[T22] OCR diferido falló para {Doc}.", df.OriginalName);
                // Lo que no se pudo guardar NO puede quedar pendiente en el contexto: el siguiente
                // SaveChanges del llamador lo reintentaría y fallaría por algo que ya se manejó aquí.
                foreach (var e in db.ChangeTracker.Entries<DataFilePage>().Where(e => e.State == EntityState.Added).ToList())
                    e.State = EntityState.Detached;
                var entrada = db.Entry(df);
                if (entrada.State == EntityState.Modified) { entrada.CurrentValues.SetValues(entrada.OriginalValues); entrada.State = EntityState.Unchanged; }
            }
        }
        return ocrCount;
    }

    /// <summary>
    /// Trae y LEE los documentos del sobre en UNA sola pasada: una búsqueda en M-Files y,
    /// por documento, una descarga cuyos mismos bytes van a Blob y a OCR
    /// (<see cref="IOcrIngestService.ProcessFileDetailedAsync"/> hace las dos cosas).
    /// Antes eran dos pasadas secuenciales (importar sin OCR + OCR diferido): 2 búsquedas,
    /// 2 descargas y 2 subidas por documento, y la segunda copia en Blob quedaba huérfana.
    /// </summary>
    /// <remarks>
    /// Los documentos se procesan en paralelo (<paramref name="paralelo"/> a la vez). Cada
    /// trabajador usa su PROPIO scope de DI: el servicio de OCR lee su configuración del
    /// DbContext y un DbContext no admite dos operaciones a la vez. Este método NO escribe
    /// en la base; lo leído se guarda después con <see cref="GuardarDocumentosLeidosAsync"/>.
    /// </remarks>
    /// <param name="alEncontrar">(total) apenas M-Files devuelve la lista del sobre.</param>
    /// <param name="alAvanzar">(listos, total, nombre) cada vez que termina un documento.</param>
    public async Task<LecturaSobreResult> LeerDocumentosSobreAsync(
        string numeroSobre,
        IServiceScopeFactory scopes,
        Func<int, Task>? alEncontrar,
        Func<int, int, string, Task>? alAvanzar,
        int paralelo = 4,
        CancellationToken ct = default)
    {
        var objetos = (await BuscarObjetosMFilesAsync(numeroSobre.Trim(), ct).ConfigureAwait(false))
            .Where(o => !string.IsNullOrWhiteSpace(o.Nombre)).ToList();
        var resultado = new LecturaSobreResult { Encontrados = objetos.Count };
        if (alEncontrar != null) await alEncontrar(objetos.Count).ConfigureAwait(false);
        if (objetos.Count == 0)
        {
            resultado.Advertencias.Add($"No se encontraron documentos en M-Files para el sobre '{numeroSobre}'.");
            return resultado;
        }

        using var cupo = new SemaphoreSlim(Math.Max(1, paralelo));
        var listos = 0;
        var tareas = objetos.Select(async (obj, orden) =>
        {
            await cupo.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nombre = obj.Nombre!;
                var ext = NormalizarExtension(obj.Archivos?.FirstOrDefault()?.Extension);
                var fileName = nombre.Contains('.') ? nombre : nombre + ext;
                string? b64 = null;
                DocumentoLeido leido;
                try
                {
                    b64 = await DescargarDocumentoMFilesAsync(nombre, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(b64))
                        leido = new DocumentoLeido { Orden = orden, Nombre = fileName, Error = "llegó sin contenido" };
                    else
                    {
                        using var scope = scopes.CreateScope();
                        var ingest = scope.ServiceProvider.GetRequiredService<IOcrIngestService>();
                        var ocr = await ingest.ProcessFileDetailedAsync(
                            new OcrFile { FileName = fileName, Content = b64, Extension = ext }).ConfigureAwait(false);
                        leido = new DocumentoLeido { Orden = orden, Nombre = fileName, Url = ocr.Url, Texto = ocr.Text ?? "", Paginas = ocr.Paginas };
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Falló el OCR pero el archivo llegó: se sube igual para que el auditor lo VEA
                    // y queda sin texto (el OCR se reintenta al generar el dictamen).
                    _logger.LogWarning(ex, "[REQ-046] Lectura de {Doc} falló.", fileName);
                    string? url = null;
                    if (!string.IsNullOrWhiteSpace(b64))
                    {
                        try
                        {
                            using var scope = scopes.CreateScope();
                            var ingest = scope.ServiceProvider.GetRequiredService<IOcrIngestService>();
                            using var ms = new MemoryStream(Convert.FromBase64String(b64));
                            url = await ingest.UploadFileAsync(ms, ext).ConfigureAwait(false);
                        }
                        catch (Exception exUp) { _logger.LogWarning(exUp, "[REQ-046] Tampoco se pudo subir {Doc}.", fileName); }
                    }
                    leido = new DocumentoLeido { Orden = orden, Nombre = fileName, Url = url, Error = ex.Message };
                }

                var n = Interlocked.Increment(ref listos);
                if (alAvanzar != null) await alAvanzar(n, objetos.Count, fileName).ConfigureAwait(false);
                return leido;
            }
            finally { cupo.Release(); }
        }).ToList();

        var leidos = await Task.WhenAll(tareas).ConfigureAwait(false);
        resultado.Leidos.AddRange(leidos.OrderBy(d => d.Orden));
        foreach (var d in resultado.Leidos.Where(d => d.Error != null))
            resultado.Advertencias.Add(d.Url == null ? $"No se pudo traer '{d.Nombre}': {d.Error}"
                                                     : $"'{d.Nombre}' se trajo pero sin OCR: {d.Error}");
        return resultado;
    }

    /// <summary>
    /// Guarda en la base lo que leyó <see cref="LeerDocumentosSobreAsync"/>: un
    /// <see cref="DataFile"/> por documento (en el orden de M-Files) y sus páginas OCR.
    /// Secuencial y sobre el DbContext del request.
    /// </summary>
    public async Task<List<int>> GuardarDocumentosLeidosAsync(
        ProcessCase caso, OCRDbContext db, LecturaSobreResult lectura, CancellationToken ct = default)
    {
        var ids = new List<int>();
        var t0 = DateTime.UtcNow;
        foreach (var d in lectura.Leidos.Where(d => d.Url != null))
        {
            var df = new DataFile
            {
                IsFileUri    = true,
                FileUri      = d.Url,
                Text         = d.Texto,
                CaseCode     = caso.CaseCode,
                CreatedDate  = t0.AddMilliseconds(d.Orden),   // conserva el orden de M-Files
                OriginalName = d.Nombre
            };
            db.DataFile.Add(df);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            ids.Add(df.Id);

            var paginas = OcrPaginaPersistencia.Materializar(df.Id, d.Paginas);
            if (paginas.Count > 0)
            {
                db.DataFilePage.AddRange(paginas);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }
        return ids;
    }

    // ── Helpers M-Files ───────────────────────────────────────────────────

    /// <summary>
    /// Llama a <c>POST {base}/Objetos/Busqueda?idClase={idClase}</c> filtrando SOLO por
    /// número de sobre (Codigo 1095). Devuelve los objetos documentales encontrados.
    /// </summary>
    private async Task<List<MFilesObjeto>> BuscarObjetosMFilesAsync(string numeroSobre, CancellationToken ct)
    {
        var (baseUrl, idClase) = ResolveMFilesConfig();
        var criterios = new[]
        {
            new MFilesValor { Codigo = CODIGO_NUMERO_SOBRE, Valor = numeroSobre }
        };

        var envelope = await PostMFilesAsync<List<MFilesObjeto>>(
            $"{baseUrl}/Objetos/Busqueda?idClase={idClase}", criterios, ct).ConfigureAwait(false);

        if (!EsOk(envelope))
        {
            // "No existen resultados de búsqueda" es un caso normal (0 documentos), no un error fatal.
            _logger.LogInformation("[T22] M-Files Busqueda sobre {Sobre}: {Mensaje}",
                numeroSobre, DescribirMensajes(envelope));
            return new List<MFilesObjeto>();
        }

        return envelope!.Datos ?? new List<MFilesObjeto>();
    }

    /// <summary>
    /// Llama a <c>POST {base}/Archivos/Descarga?idClase={idClase}</c> con el nombre del
    /// archivo (Codigo 0) y devuelve el contenido en Base64.
    /// </summary>
    private async Task<string?> DescargarDocumentoMFilesAsync(string nombreArchivo, CancellationToken ct)
    {
        var (baseUrl, idClase) = ResolveMFilesConfig();
        var criterios = new[]
        {
            new MFilesValor { Codigo = CODIGO_BUSQUEDA_ARCHIVO, Valor = nombreArchivo }
        };

        var envelope = await PostMFilesAsync<MFilesContenido>(
            $"{baseUrl}/Archivos/Descarga?idClase={idClase}", criterios, ct).ConfigureAwait(false);

        if (!EsOk(envelope))
            throw new HttpRequestException($"[T22] M-Files Descarga de '{nombreArchivo}' falló: {DescribirMensajes(envelope)}");

        return envelope!.Datos?.Contenido;
    }

    /// <summary>
    /// POST genérico al ServicioGestionDocumentos con las cabeceras de autenticación Saludsa
    /// y el cuerpo JSON de criterios. Deserializa la envoltura <see cref="MFilesEnvelope{T}"/>.
    /// </summary>
    private async Task<MFilesEnvelope<T>?> PostMFilesAsync<T>(
        string url, IReadOnlyList<MFilesValor> criterios, CancellationToken ct)
    {
        var authHeaders = await _tokenProvider.GetAuthHeadersAsync(ct).ConfigureAwait(false);

        var json    = JsonSerializer.Serialize(criterios);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var http = _httpClientFactory.CreateClient("SaludsaInternalApi");
        using var msg  = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        foreach (var (name, value) in authHeaders)
            msg.Headers.TryAddWithoutValidation(name, value);

        using var response = await http.SendAsync(msg, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"[T22] ServicioGestionDocumentos respondió {(int)response.StatusCode} en {url}: {body}",
                null, response.StatusCode);

        return JsonSerializer.Deserialize<MFilesEnvelope<T>>(body, JsonOptions);
    }

    private static bool EsOk<T>(MFilesEnvelope<T>? e) =>
        e != null && string.Equals(e.Estado, "OK", StringComparison.OrdinalIgnoreCase);

    private static string DescribirMensajes<T>(MFilesEnvelope<T>? e) =>
        e?.Mensajes is { Count: > 0 } m ? string.Join("; ", m) : (e?.Estado ?? "sin respuesta");

    // ── Helpers de configuración / validación ─────────────────────────────

    /// <summary>Resuelve la cadena de conexión a bdd_Salud_Consultas (B1).</summary>
    private string ResolveSaludConsultasConnectionString()
    {
        var connStr = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(connStr))
            throw new InvalidOperationException(
                "[T22 B1] La cadena de conexión 'ConnectionStrings:SaludConsultas' no está configurada " +
                "(bdd_Salud_Consultas). Configúrela en appsettings / Key Vault.");
        return connStr;
    }

    /// <summary>Resuelve la base del ServicioGestionDocumentos (M-Files) y el idClase (B1).</summary>
    private (string BaseUrl, int IdClase) ResolveMFilesConfig()
    {
        const string configKey = "Saludsa:BaseUrls:GestionDocumentos";
        var baseUrl = _config[configKey];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                $"[T22 B1] La base del ServicioGestionDocumentos no está configurada. " +
                $"Configure '{configKey}' en appsettings / Key Vault.");

        var idClase = int.TryParse(_config["Saludsa:MFiles:IdClaseDocumentos"], out var v) && v > 0
            ? v
            : DEFAULT_ID_CLASE_DOCS;

        return (baseUrl.TrimEnd('/'), idClase);
    }

    private static void ValidarNumeroSobre(SobreDocumentosFilter filter)
    {
        if (string.IsNullOrWhiteSpace(filter.NumeroSobre))
            throw new ArgumentException("NumeroSobre es obligatorio para consultar M-Files.", nameof(filter));
    }

    private static string NormalizarExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return ".pdf"; // los sobres de reembolso electrónico son PDF
        var ext = extension.Trim().TrimStart('.');
        return "." + ext.ToLowerInvariant();
    }
}
