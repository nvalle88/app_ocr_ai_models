using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http.Extensions;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

public class LoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TelemetryClient _telemetryClient;

    public LoggingMiddleware(RequestDelegate next, TelemetryClient telemetryClient)
    {
        _next = next;
        _telemetryClient = telemetryClient;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        using var activity = new Activity("HttpRequestTrace");
        activity.Start();

        var traceId = activity.TraceId.ToString();
        var stopwatch = Stopwatch.StartNew();
        context.Response.Headers["X-Trace-Id"] = traceId;

        context.Request.EnableBuffering();

        string requestBody = "";
        if (context.Request.ContentLength > 0 && context.Request.Body.CanRead)
        {
            context.Request.Body.Position = 0;
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            requestBody = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
        }
        requestBody = SinSecretos(context.Request.Path, requestBody);

        var operationName = $"{context.Request.Path}";

        _telemetryClient.Context.Operation.Id = traceId;
        _telemetryClient.Context.Operation.Name = operationName;

        var commonProps = new Dictionary<string, string>
        {
            { "TraceId", traceId },
            { "OperationName", operationName },
            { "Method", context.Request.Method },
            { "QueryString", context.Request.QueryString.ToString() },
            { "RequestBody", Truncate(requestBody, 10000) }
        };

        _telemetryClient.TrackTrace("➡️ HTTP Request Started", SeverityLevel.Information, commonProps);

        // La respuesta sale AL INSTANTE hacia el cliente; para la telemetría solo se guarda
        // el inicio (el log ya truncaba a 10.000). Antes el cuerpo entero iba a un
        // MemoryStream y se copiaba al final: ningún SSE llegaba en vivo (el progreso del
        // dictamen salía todo junto al terminar) y cada PDF del visor se retenía completo
        // en memoria antes de enviar el primer byte.
        var originalBody = context.Response.Body;
        var captura = new CapturaInicioStream(originalBody, 10000);
        context.Response.Body = captura;

        try
        {
            await _next(context);

            var responseBody = captura.Resumen(context.Response.ContentType);

            stopwatch.Stop();

            var salidaProps = new Dictionary<string, string>(commonProps)
            {
                { "StatusCode", context.Response.StatusCode.ToString() },
                { "ResponseBody", Truncate(responseBody, 10000) },
                { "DurationMs", stopwatch.ElapsedMilliseconds.ToString() }
            };

            _telemetryClient.TrackTrace("⬅️ HTTP Request Completed", SeverityLevel.Information, salidaProps);

            // TrackRequest para registrar la operación formal con status y duración
            var requestTelemetry = new RequestTelemetry
            {
                Name = $"{context.Request.Method} {context.Request.Path}",
                Timestamp = DateTimeOffset.UtcNow - stopwatch.Elapsed,
                Duration = stopwatch.Elapsed,
                ResponseCode = context.Response.StatusCode.ToString(),
                Success = context.Response.StatusCode < 400,
                Url = new Uri(context.Request.GetEncodedUrl())
            };

            requestTelemetry.Context.Operation.Id = traceId;
            requestTelemetry.Context.Operation.Name = operationName;

            requestTelemetry.Properties["RequestBody"] = Truncate(requestBody, 10000);
            requestTelemetry.Properties["QueryString"] = context.Request.QueryString.ToString();
            requestTelemetry.Properties["ResponseBody"] = Truncate(responseBody, 10000);

            _telemetryClient.TrackRequest(requestTelemetry);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            var errorProps = new Dictionary<string, string>(commonProps)
            {
                { "Exception", ex.ToString() },
                { "StatusCode", context.Response?.StatusCode.ToString() ?? "N/A" },
                { "DurationMs", stopwatch.ElapsedMilliseconds.ToString() }
            };

            _telemetryClient.TrackException(ex, errorProps);

            // También puedes registrar una request fallida si quieres:
            var failedRequestTelemetry = new RequestTelemetry
            {
                Name = $"{context.Request.Method} {context.Request.Path}",
                Timestamp = DateTimeOffset.UtcNow - stopwatch.Elapsed,
                Duration = stopwatch.Elapsed,
                ResponseCode = context.Response?.StatusCode.ToString() ?? "500",
                Success = false,
                Url = new Uri(context.Request.GetEncodedUrl())
            };

            failedRequestTelemetry.Context.Operation.Id = traceId;
            failedRequestTelemetry.Context.Operation.Name = operationName;
            failedRequestTelemetry.Properties["RequestBody"] = Truncate(requestBody, 10000);
            failedRequestTelemetry.Properties["QueryString"] = context.Request.QueryString.ToString();
            failedRequestTelemetry.Properties["ResponseBody"] = Truncate(ex.ToString(), 10000);
           
            _telemetryClient.TrackRequest(failedRequestTelemetry);

            throw;
        }
        finally
        {
            activity.Stop();
            context.Response.Body = originalBody;
        }
    }

    /// <summary>
    /// El cuerpo de la petición tal como va a la telemetría, sin contraseñas. Lo de ingreso y
    /// cuentas (/Account, /Identity, /Manage) no se guarda; en lo demás se tapa el valor de
    /// todo campo cuyo nombre lleve «pass» (formulario, JSON o multipart).
    /// </summary>
    public static string SinSecretos(PathString ruta, string cuerpo)
    {
        if (string.IsNullOrEmpty(cuerpo)) return cuerpo;
        if (ruta.StartsWithSegments("/Account") || ruta.StartsWithSegments("/Identity") || ruta.StartsWithSegments("/Manage"))
            return "[omitido: ingreso o cuenta]";

        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        // formulario: password=...&
        cuerpo = Regex.Replace(cuerpo, @"((?:^|&)[^=&]*pass[^=&]*=)[^&]*", "$1***", o);
        // JSON: "password": "..."
        cuerpo = Regex.Replace(cuerpo, @"(""[^""]*pass[^""]*""\s*:\s*)""(?:[^""\\]|\\.)*""", "$1\"***\"", o);
        // multipart: name="password" + línea en blanco + valor
        cuerpo = Regex.Replace(cuerpo, @"(name=""[^""]*pass[^""]*""\r?\n\r?\n)[^\r\n]*", "$1***", o);
        return cuerpo;
    }

    private string Truncate(string value, int maxLength)
    {
        return string.IsNullOrWhiteSpace(value) ? "" :
            value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...(truncated)";
    }
}

/// <summary>
/// Envoltorio de la respuesta: cada escritura y cada Flush pasan DE INMEDIATO al stream
/// real (streaming, SSE y descargas funcionan en vivo) y solo los primeros
/// <c>max</c> bytes se copian aparte para la telemetría.
/// </summary>
internal sealed class CapturaInicioStream : Stream
{
    private readonly Stream _inner;
    private readonly MemoryStream _captura = new();
    private readonly int _max;
    private long _escritos;

    public CapturaInicioStream(Stream inner, int max) { _inner = inner; _max = max; }

    private void Capturar(ReadOnlySpan<byte> datos)
    {
        _escritos += datos.Length;
        var falta = _max - (int)_captura.Length;
        if (falta > 0) _captura.Write(datos[..Math.Min(falta, datos.Length)]);
    }

    /// <summary>Texto para el log: el inicio si la respuesta es texto; si es binaria, solo tipo y tamaño.</summary>
    public string Resumen(string? contentType)
    {
        var ct = contentType ?? "";
        var esTexto = ct.Length == 0 || ct.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                   || ct.Contains("json", StringComparison.OrdinalIgnoreCase)
                   || ct.Contains("xml", StringComparison.OrdinalIgnoreCase)
                   || ct.Contains("javascript", StringComparison.OrdinalIgnoreCase);
        if (!esTexto) return $"[{ct} · {_escritos} bytes]";
        var texto = Encoding.UTF8.GetString(_captura.GetBuffer(), 0, (int)_captura.Length);
        return _escritos > _max ? texto + "...(truncated)" : texto;
    }

    public override void Write(byte[] buffer, int offset, int count) { Capturar(buffer.AsSpan(offset, count)); _inner.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer) { Capturar(buffer); _inner.Write(buffer); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { Capturar(buffer.AsSpan(offset, count)); return _inner.WriteAsync(buffer, offset, count, cancellationToken); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { Capturar(buffer.Span); return _inner.WriteAsync(buffer, cancellationToken); }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _escritos;
    public override long Position { get => _escritos; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
