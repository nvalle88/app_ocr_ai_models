namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>
/// Los temas de «Auditando el caso» y en cuál cae cada consulta del modelo, con la frase que la pantalla muestra.
/// El modelo NO sigue un orden: medido el 9-oct-2026 en 90 dictámenes, abre con el anexo (cobertura, carencias,
/// exclusiones), sigue con preexistencias y después mezcla facturas, medicinas, sobres anteriores y, a veces, el
/// prestador. Por eso un paso de la pantalla no es una etapa que se cierra: es un tema, y se ilumina el que se consulta.
/// Antes, lo que no tenía tema se quedaba en el último iluminado y ACESS salía bajo «Cruzando historial».
/// </summary>
public static class PasosDelDictamen
{
    public const int Documentos = 0, Cobertura = 1, Condiciones = 2, Facturas = 3, Medicinas = 4, Prestador = 5, Historial = 6, Redactando = 7;

    private static readonly Dictionary<string, (int Paso, string Frase)> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["anexo_por_plan"]                       = (Cobertura, "Buscando el anexo del plan"),
        ["anexo_coberturas"]                     = (Cobertura, "Consultando las coberturas del anexo del plan"),
        ["coberturas_y_topes_del_plan"]          = (Cobertura, "Consultando coberturas y topes del plan"),
        ["codigo_liquidacion_y_cobertura"]       = (Cobertura, "Buscando el código de liquidación y su cobertura"),
        ["consultar_coberturas_convenio"]        = (Cobertura, "Revisando lo acordado con el prestador"),
        ["tarifario_prestador"]                  = (Cobertura, "Consultando el tarifario del prestador"),
        ["copago_del_prestador"]                 = (Cobertura, "Consultando el copago del prestador"),
        ["anexo_carencias"]                      = (Condiciones, "Revisando las carencias del anexo"),
        ["anexo_exclusiones"]                    = (Condiciones, "Revisando las exclusiones del contrato"),
        ["anexo_clausula"]                       = (Condiciones, "Leyendo una cláusula del contrato"),
        ["consultar_diagnosticos_preexistentes"] = (Condiciones, "Revisando diagnósticos preexistentes"),
        ["consultar_preexistencias_por_cedula"]  = (Condiciones, "Revisando preexistencias por cédula"),
        ["factura_ya_pagada_bd"]                 = (Facturas, "Verificando si la factura ya fue pagada"),
        ["buscar_factura_repetida_bd"]           = (Facturas, "Buscando facturas repetidas"),
        ["obtener_factura_repositorio"]          = (Facturas, "Trayendo la factura electrónica del repositorio"),
        ["cargar_factura_desde_sri"]             = (Facturas, "Validando la factura en el SRI"),
        ["buscar_medicina"]                      = (Medicinas, "Buscando la medicina en el catálogo"),
        ["buscar_medicina_catalogo_cf"]          = (Medicinas, "Buscando la medicina en el catálogo de crédito farmacia"),
        ["buscar_medicina_prestador_vademecum"]  = (Medicinas, "Buscando la medicina en el vademécum del prestador"),
        ["validar_medicina_vademecum"]           = (Medicinas, "Validando medicinas contra el vademécum"),
        ["resolver_convenio_por_ruc"]            = (Prestador, "Buscando el convenio del prestador en nuestra base"),
        ["buscar_prestador_convenio"]            = (Prestador, "Verificando el prestador y su convenio"),
        ["verificar_ruc_sri"]                    = (Prestador, "Verificando el RUC del prestador en el SRI"),
        ["verificar_permiso_arcsa"]              = (Prestador, "Verificando el permiso del establecimiento en ARCSA"),
        ["verificar_titulos_acess"]              = (Prestador, "Verificando los títulos del profesional en ACESS"),
        ["historial_reembolsos_cliente_bd"]      = (Historial, "Cruzando el historial de reembolsos del afiliado"),
        ["buscar_sobres_cliente_bd"]             = (Historial, "Buscando otros sobres del afiliado"),
        ["consultar_sobre_bd"]                   = (Historial, "Consultando un sobre del afiliado"),
        ["consultar_detalle_sobre_bd"]           = (Historial, "Revisando el detalle de un sobre"),
        ["consultar_liquidacion_sobre_bd"]       = (Historial, "Revisando cómo se liquidó un sobre"),
        ["consultar_autorizaciones"]             = (Historial, "Consultando autorizaciones previas"),
        ["obtener_documentos_sobre_armonix"]     = (Historial, "Trayendo los documentos del sobre en Armonix"),
        ["resolver_contrato_por_cedula"]         = (Historial, "Buscando el contrato por cédula"),
    };

    /// <summary>El tema de la tool y su frase. Una tool nueva cae por su nombre; si no se reconoce, -1 (va en el tema en curso).</summary>
    public static (int Paso, string Frase) DeLaTool(string tool)
    {
        var n = (tool ?? "").Trim();
        if (Tools.TryGetValue(n, out var t)) return t;
        var m = n.ToLowerInvariant();
        var paso = m.Contains("carencia") || m.Contains("preexist") || m.Contains("exclus") || m.Contains("clausula") ? Condiciones
                 : m.Contains("cobertura") || m.Contains("anexo") || m.Contains("tarifa") || m.Contains("copago") ? Cobertura
                 : m.Contains("medicina") || m.Contains("vademecum") || m.Contains("farmacia") ? Medicinas
                 : m.Contains("factura") ? Facturas
                 : m.Contains("ruc") || m.Contains("sri") || m.Contains("arcsa") || m.Contains("acess") || m.Contains("prestador") || m.Contains("convenio") ? Prestador
                 : m.Contains("historial") || m.Contains("sobre") || m.Contains("reclamo") || m.Contains("autoriz") ? Historial
                 : -1;
        return (paso, "Consultando " + n.Replace('_', ' '));
    }

    /// <summary>
    /// Lo que dice la pantalla cuando una tool falla: «sin resultados» si en realidad no encontró nada. El servicio de
    /// preexistencias contesta «Estado: Error · No existen resultados de búsqueda» cuando la persona NO tiene
    /// preexistencias (30 de 30 llamadas en una semana): mostrarlo como «falló» asusta y es falso.
    /// </summary>
    public static string? NotaDelError(string? respuesta) =>
        respuesta != null && respuesta.Contains("No existen resultados", StringComparison.OrdinalIgnoreCase) ? "sin resultados" : null;
}
