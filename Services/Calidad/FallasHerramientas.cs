using System.Text.Json;
using app_ocr_ai_models.Data;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Calidad;

/// <summary>
/// Qué consultas del agente FALLARON de verdad al generar un dictamen.
///
/// ToolInvocation.IsError mezcla dos cosas. Medido en producción (5-oct-2026, 638 llamadas):
///  · «no hay datos»: {"Estado":"Error","Mensajes":["No existen resultados de búsqueda."]}. Preexistencias
///    lo devuelve SIEMPRE que el paciente no tiene ninguna (27 de 27). No es una falla: es la respuesta.
///  · falla técnica: {"error":"InvalidOperationException","message":"...SaludProcedimientos no está
///    configurada"} (convenio por RUC, 16 de 18) o {"error":"SqlException","message":"Execution Timeout
///    Expired"} (factura ya pagada, 8 de 65). El dictamen concluyó sin ese dato: el auditor tiene que saberlo.
/// </summary>
public static class FallasHerramientas
{
    public static bool EsFallaTecnica(bool isError, string? responseJson)
    {
        if (!isError) return false;
        if (string.IsNullOrWhiteSpace(responseJson)) return true;
        try
        {
            using var d = JsonDocument.Parse(responseJson);
            var r = d.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return true;
            if (r.TryGetProperty("error", out _)) return true;
            if (r.TryGetProperty("Mensajes", out var m) && m.ValueKind == JsonValueKind.Array)
            {
                var textos = m.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString() ?? string.Empty).ToList();
                if (textos.Count > 0 && textos.All(t => t.StartsWith("No existe", StringComparison.OrdinalIgnoreCase)))
                    return false;   // «no hay datos»: la respuesta de la consulta, no una falla
            }
            return true;
        }
        catch (JsonException) { return true; }
    }

    /// <summary>Lo que no se pudo consultar, en palabras del auditor.</summary>
    public static string Nombre(string toolCode) => toolCode switch
    {
        "resolver_convenio_por_ruc"             => "el convenio del prestador (por RUC)",
        "buscar_prestador_convenio"             => "el convenio del prestador",
        "factura_ya_pagada_bd"                  => "si la factura ya se pagó",
        "buscar_factura_repetida_bd"            => "las facturas repetidas",
        "obtener_factura_repositorio"           => "la factura en el repositorio del SRI",
        "cargar_factura_desde_sri"              => "la factura en el SRI",
        "consultar_preexistencias_por_cedula"   => "las preexistencias",
        "consultar_diagnosticos_preexistentes"  => "los diagnósticos preexistentes",
        "resolver_contrato_por_cedula"          => "el contrato del paciente",
        "historial_reembolsos_cliente_bd"       => "el historial de reembolsos",
        "consultar_liquidacion_sobre_bd"        => "la liquidación del sobre",
        "consultar_sobre_bd" or "consultar_detalle_sobre_bd" => "el sobre en la base",
        "consultar_autorizaciones"              => "las autorizaciones",
        _ when toolCode.StartsWith("anexo_")    => "el anexo del plan",
        _                                       => toolCode.Replace('_', ' ')
    };

    /// <summary>Los códigos de las herramientas con falla técnica en una ejecución del modelo.</summary>
    public static async Task<List<string>> DeEjecucionAsync(OCRDbContext db, long executionId, CancellationToken ct = default)
    {
        var filas = await db.ToolInvocation.AsNoTracking()
            .Where(t => t.ExecutionId == executionId && t.IsError)
            .Select(t => new { t.ToolCode, t.ResponseJson }).ToListAsync(ct);
        return filas.Where(f => EsFallaTecnica(true, f.ResponseJson)).Select(f => f.ToolCode).Distinct().OrderBy(x => x).ToList();
    }
}
