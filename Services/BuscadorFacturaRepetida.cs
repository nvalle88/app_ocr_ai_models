using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace app_ocr_ai_models.Services;

// =============================================================================
// REQ-024b — Decirlo cuando adjunta la factura, no cuando ya subió todo
//
// El bloqueo por factura repetida vivía al final, cuando el afiliado ya había
// elegido beneficiario, subido cada documento y esperado el cálculo. Enterarse
// entonces de que esa factura ya estaba registrada es hacerle recorrer el
// camino entero para darle un no que se sabía desde el primer papel.
//
// La clave de acceso se conoce en cuanto el documento se identifica: queda en
// DocumentoClasificacion.ClaveAcceso. Desde ahí ya se puede preguntar.
//
// -- Por qué NO se reusa aquí la herramienta del agente ----------------------
// Porque dependería de que el agente la hubiera llamado, y en ese momento el
// agente todavía no ha corrido. La regla no puede esperar a que alguien decida
// consultarla: se pregunta directamente.
//
// -- Por qué se consulta en cada render y no se guarda ------------------------
// Medido: 150-280 ms. A cambio, la respuesta es siempre la de ahora. Un
// veredicto guardado envejece —entre que se guarda y que el afiliado vuelve,
// la misma factura puede haber entrado por otra vía— y un duplicado que se
// perdió por leer un dato viejo se paga dos veces.
//
// La consulta es la misma que la de la herramienta, y por el mismo motivo:
// busca en TODA la base, sin limitar por contrato ni exigir la misma persona.
// La factura es única.
// =============================================================================

public interface IBuscadorFacturaRepetida
{
    /// <summary>
    /// ¿Alguna de estas facturas ya está registrada? Devuelve el JSON con la
    /// misma forma que la herramienta, para que lo juzgue la misma regla.
    /// </summary>
    Task<string?> BuscarAsync(IEnumerable<(string? NumeroFactura, string? ClaveAcceso)> facturas,
                              CancellationToken ct = default);

    /// <summary>
    /// Para el dictamen: cada factura del sobre y los OTROS reclamos donde está, con su sobre y si se pagó. Las dos
    /// búsquedas a la vez: por la clave (contra ClaveAcceso y NumeroAutorizacion) y por número de factura + RUC. Sin
    /// clave legible, solo la segunda. Se omiten los reclamos del propio sobre. Null si Armonix no respondió.
    /// </summary>
    Task<List<app_ocr_ai_models.Services.Auditoria.FacturaComprobada>?> ComprobarAsync(
        IEnumerable<app_ocr_ai_models.Services.Auditoria.FacturaParaBuscar> facturas, string? sobreActual, CancellationToken ct = default);
}

public sealed class BuscadorFacturaRepetida : IBuscadorFacturaRepetida
{
    private const string ConnName = "SaludReclamos";

    // Por la CLAVE DE ACCESO (es el mismo número de autorización: iguales en el 100 % de las
    // líneas de Lr04 que traen los dos). El número de factura sale de la propia clave
    // (posiciones 25-39) y es lo que usa el índice. Antes se exigía número Y clave en la
    // misma línea, pero el 86 % de Lr04 se guardó SIN clave (muestra de 20.000 líneas,
    // 1-oct-2026): un duplicado contra esos reclamos salía «no presentada».
    // Cada fila dice qué es:
    //   MISMA   → la clave coincide: es esa factura. Bloquea.
    //   POSIBLE → mismo número y MISMO EMISOR, pero ese reclamo se guardó sin clave:
    //             solo avisa. El emisor se compara por su convenio: Lr04 no guarda el
    //             RUC, pero sí NumeroConvenio, y Co03Convenio da los convenios de un RUC
    //             (también el «No convenio», estado 41). Sin esto, un número corriente
    //             como 002-001-000000111 casaba con 20 reclamos de 20 prestadores
    //             distintos (medido el 2-oct-2026) y todo salía «posible duplicado».
    // Las líneas con el mismo número y OTRA clave son de otro emisor: no se devuelven.
    //
    // Los parámetros van como VARCHAR a propósito: NroFacturaPrestador es
    // varchar(30) y NumeroAutorizacion varchar(60). Pasarlos como NVARCHAR obliga
    // a SQL Server a convertir la COLUMNA, el índice IdxNroFactNumConvenio deja
    // de servir y la consulta pasa de 0 ms a 47 segundos. Medido.
    private const string Consulta = @"
SELECT TOP 20
       CASE WHEN d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso THEN 'MISMA' ELSE 'POSIBLE' END AS Coincidencia,
       d.NumeroReclamo, d.NumeroAlcance, d.ContratoNumero, d.PersonaNumero,
       MAX(r.EstadoReclamo)             AS EstadoReclamo,
       MAX(r.FechaPresentacionReclamo)  AS FechaPresentacion,
       MAX(r.FechaPagoReclamo)          AS FechaPago,
       MAX(r.MontoPagado)               AS MontoPagadoDelReclamo,
       MAX(CASE WHEN r.EstadoReclamo = 10 AND r.FechaAnulacion IS NULL THEN 1 ELSE 0 END) AS YaPagado,
       MAX(CASE WHEN r.FechaAnulacion IS NOT NULL THEN 1 ELSE 0 END)                      AS Anulada
  FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
  LEFT JOIN Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
         ON r.NumeroReclamo = d.NumeroReclamo AND r.NumeroAlcance = d.NumeroAlcance
 WHERE d.NroFacturaPrestador = @numeroFactura
   AND (d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso
        OR (LEN(ISNULL(d.ClaveAcceso, '')) = 0 AND LEN(ISNULL(d.NumeroAutorizacion, '')) = 0
            AND d.NumeroConvenio IN (SELECT c.NumeroConvenio FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
                                      WHERE REPLACE(RTRIM(LTRIM(c.Rucins)), ' ', '') = @rucEmisor)))
 GROUP BY d.NumeroReclamo, d.NumeroAlcance, d.ContratoNumero, d.PersonaNumero,
          CASE WHEN d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso THEN 'MISMA' ELSE 'POSIBLE' END";

    // La misma consulta, con el sobre de cada reclamo: el dictamen tiene que poder decir «está en el sobre NA-… y no se pagó».
    // Y para el dictamen, «posible» es todo reclamo con el mismo número del mismo emisor, tenga o no OTRA clave: el sobre
    // puede traer un comprobante sin valor tributario o una reimpresión con otra clave mientras la factura real ya se pagó
    // (NA-3006431, 11-nov-2026: «no consta» y estaba pagada en NA-3032081). El portal sigue con su consulta, que bloquea.
    private static readonly string ConsultaConSobre = System.Text.RegularExpressions.Regex.Replace(
        Consulta.Replace("MAX(r.MontoPagado)               AS MontoPagadoDelReclamo,",
                         "MAX(r.MontoPagado)               AS MontoPagadoDelReclamo,\n       MAX(r.NumeroSobre)               AS NumeroSobre,"),
        @"OR \(LEN\(ISNULL\(d\.ClaveAcceso, ''\)\) = 0 AND LEN\(ISNULL\(d\.NumeroAutorizacion, ''\)\) = 0\s+AND d\.NumeroConvenio IN",
        "OR (d.NumeroConvenio IN");

    // Sin clave legible en el sobre: solo número de factura + RUC (todas las líneas de ese número de ese emisor, tengan o no
    // clave guardada). Nunca es «MISMA»: sin la clave no se sabe con certeza.
    private const string ConsultaPorNumeroRuc = @"
SELECT TOP 20
       'POSIBLE' AS Coincidencia,
       d.NumeroReclamo, d.NumeroAlcance, d.ContratoNumero, d.PersonaNumero,
       MAX(r.EstadoReclamo)             AS EstadoReclamo,
       MAX(r.FechaPresentacionReclamo)  AS FechaPresentacion,
       MAX(r.FechaPagoReclamo)          AS FechaPago,
       MAX(r.MontoPagado)               AS MontoPagadoDelReclamo,
       MAX(r.NumeroSobre)               AS NumeroSobre,
       MAX(CASE WHEN r.EstadoReclamo = 10 AND r.FechaAnulacion IS NULL THEN 1 ELSE 0 END) AS YaPagado,
       MAX(CASE WHEN r.FechaAnulacion IS NOT NULL THEN 1 ELSE 0 END)                      AS Anulada
  FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
  LEFT JOIN Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
         ON r.NumeroReclamo = d.NumeroReclamo AND r.NumeroAlcance = d.NumeroAlcance
 WHERE d.NroFacturaPrestador = @numeroFactura
   AND d.NumeroConvenio IN (SELECT c.NumeroConvenio FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
                             WHERE REPLACE(RTRIM(LTRIM(c.Rucins)), ' ', '') = @rucEmisor)
 GROUP BY d.NumeroReclamo, d.NumeroAlcance, d.ContratoNumero, d.PersonaNumero";

    private readonly IConfiguration _config;
    private readonly ILogger<BuscadorFacturaRepetida> _log;

    public BuscadorFacturaRepetida(IConfiguration config, ILogger<BuscadorFacturaRepetida> log)
    {
        _config = config;
        _log = log;
    }

    public async Task<List<app_ocr_ai_models.Services.Auditoria.FacturaComprobada>?> ComprobarAsync(
        IEnumerable<app_ocr_ai_models.Services.Auditoria.FacturaParaBuscar> facturas, string? sobreActual, CancellationToken ct = default)
    {
        var lista = app_ocr_ai_models.Services.Auditoria.FacturasEnOtrosReclamos.Unir(facturas).Take(40).ToList();
        if (lista.Count == 0) return new();
        var cs = _config.GetConnectionString(ConnName);
        if (string.IsNullOrWhiteSpace(cs))
        {
            _log.LogWarning("[FacturaRepetida] Falta ConnectionStrings:{Conn}. El dictamen no comprueba las facturas.", ConnName);
            return null;
        }
        var res = new List<app_ocr_ai_models.Services.Auditoria.FacturaComprobada>();
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            foreach (var f in lista)
            {
                var (numero, ruc) = (f.Numero, f.Ruc);
                var otros = new List<app_ocr_ai_models.Services.Auditoria.FacturaEnReclamo>();
                // Con clave: por la clave (ClaveAcceso o NumeroAutorizacion) y por número + RUC, en la misma consulta.
                // Sin clave: solo por número + RUC.
                await using (var cmd = new SqlCommand(f.PorClave ? ConsultaConSobre : ConsultaPorNumeroRuc, cn) { CommandTimeout = 15 })
                {
                    cmd.Parameters.Add(new SqlParameter("@numeroFactura", SqlDbType.VarChar, 30) { Value = numero });
                    if (f.PorClave) cmd.Parameters.Add(new SqlParameter("@claveAcceso", SqlDbType.VarChar, 120) { Value = f.Clave });
                    cmd.Parameters.Add(new SqlParameter("@rucEmisor", SqlDbType.VarChar, 20) { Value = ruc });
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct))
                    {
                        T? Val<T>(string col) where T : struct => rd[col] is DBNull ? (T?)null : (T)Convert.ChangeType(rd[col], typeof(T), System.Globalization.CultureInfo.InvariantCulture);
                        var sobre = rd["NumeroSobre"] is DBNull ? null : rd["NumeroSobre"]?.ToString()?.Trim();
                        // El propio sobre no es «otro reclamo»: es su liquidación (o un alcance que la completa).
                        // Armonix guarda «00003001781» y Nexus «NA-3001781»: se comparan solo los dígitos.
                        var propio = app_ocr_ai_models.Services.Auditoria.FacturasEnOtrosReclamos.SobreComparable(sobreActual);
                        if (propio != null && propio == app_ocr_ai_models.Services.Auditoria.FacturasEnOtrosReclamos.SobreComparable(sobre)) continue;
                        otros.Add(new app_ocr_ai_models.Services.Auditoria.FacturaEnReclamo(
                            rd["Coincidencia"]?.ToString() ?? "POSIBLE", Val<long>("NumeroReclamo") ?? 0, Val<int>("NumeroAlcance") ?? 0, sobre,
                            Val<int>("EstadoReclamo"), Val<DateTime>("FechaPago"), Val<decimal>("MontoPagadoDelReclamo"),
                            (Val<int>("YaPagado") ?? 0) == 1, (Val<int>("Anulada") ?? 0) == 1)
                        { Contrato = Val<long>("ContratoNumero"), Persona = Val<int>("PersonaNumero") });
                    }
                }
                res.Add(new app_ocr_ai_models.Services.Auditoria.FacturaComprobada(numero, ruc, true, otros, f.PorClave) { Origen = f });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Sin respuesta, el dictamen no recibe el bloque y la regla de no afirmar pagos sin prueba sigue en el texto de
            // los documentos previos. Queda en el log.
            _log.LogWarning(ex, "[FacturaRepetida] No se pudieron comprobar las facturas del sobre {Sobre} para el dictamen.", sobreActual);
            return null;
        }
        return res;
    }

    public async Task<string?> BuscarAsync(
        IEnumerable<(string? NumeroFactura, string? ClaveAcceso)> facturas,
        CancellationToken ct = default)
    {
        // Hace falta la clave: el número solo no identifica nada (001-100-000000916 sale en
        // 37 líneas con 17 claves distintas). De una clave de 49 dígitos sale el número; si
        // no es de 49, se usa el número leído del documento.
        var buscables = facturas
            .Where(f => !string.IsNullOrWhiteSpace(f.ClaveAcceso))
            .Select(f =>
            {
                var clave = new string(f.ClaveAcceso!.Where(char.IsDigit).ToArray());
                var numero = clave.Length == 49
                    ? $"{clave.Substring(24, 3)}-{clave.Substring(27, 3)}-{clave.Substring(30, 9)}"
                    : f.NumeroFactura?.Trim();
                return (Numero: numero, Clave: clave.Length == 49 ? clave : f.ClaveAcceso!.Trim());
            })
            .Where(f => !string.IsNullOrWhiteSpace(f.Numero))
            .Select(f => (Numero: f.Numero!, f.Clave))
            .Distinct()
            .ToList();

        if (buscables.Count == 0) return null;

        var cs = _config.GetConnectionString(ConnName);
        if (string.IsNullOrWhiteSpace(cs))
        {
            _log.LogWarning("[FacturaRepetida] Falta ConnectionStrings:{Conn}. No se comprueba.", ConnName);
            return null;
        }

        var filas = new List<Dictionary<string, object?>>();

        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            foreach (var (numero, clave) in buscables)
            {
                await using var cmd = new SqlCommand(Consulta, cn) { CommandTimeout = 15 };
                cmd.Parameters.Add(new SqlParameter("@numeroFactura", SqlDbType.VarChar, 30) { Value = numero });
                cmd.Parameters.Add(new SqlParameter("@claveAcceso",   SqlDbType.VarChar, 120) { Value = clave });
                // El RUC del emisor va dentro de la clave (posiciones 11-23). Sin clave de
                // 49 dígitos no hay emisor seguro y no se buscan posibles: solo la misma.
                cmd.Parameters.Add(new SqlParameter("@rucEmisor",     SqlDbType.VarChar, 20)
                {
                    Value = clave.Length == 49 && clave.All(char.IsDigit) ? clave.Substring(10, 13) : (object)DBNull.Value
                });

                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    var fila = new Dictionary<string, object?>();
                    for (var i = 0; i < rd.FieldCount; i++)
                        fila[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
                    filas.Add(fila);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;      // el afiliado cerró la pestaña: no es un fallo
        }
        catch (Exception ex)
        {
            // Que no se pueda comprobar NO puede bloquear a nadie: sin respuesta,
            // la regla deja pasar. Pero queda en el log, porque si esto falla a
            // menudo el control deja de existir sin que se note.
            _log.LogWarning(ex, "[FacturaRepetida] No se pudo comprobar si la factura ya estaba.");
            return null;
        }

        return JsonSerializer.Serialize(new { rowCount = filas.Count, rows = filas });
    }
}
