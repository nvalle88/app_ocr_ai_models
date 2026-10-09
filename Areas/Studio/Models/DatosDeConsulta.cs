using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>Un dato con que se hizo una consulta, como lo lee el auditor: «Factura · 002-006-000031344».</summary>
/// <param name="Completo">El valor entero cuando en pantalla va resumido (la clave de acceso, un texto largo).</param>
public sealed record DatoDeConsulta(string Etiqueta, string Valor, string? Completo = null);

/// <summary>
/// Los parámetros con que el modelo llamó una tool, legibles para la pantalla de «Auditando el caso».
/// factura_ya_pagada_bd llega con numeroFactura=…, claveAcceso=…, contratoActual=…; se muestra
/// «factura 002-006-000031344 · clave de acceso RUC 0992454407001 del 26/09/2026 · contrato 4017032».
/// Las etiquetas salen de los nombres reales del catálogo de tools (db-nexus-aud, 9-oct-2026).
/// </summary>
public static class DatosDeConsulta
{
    /// <summary>Más de cuatro datos ya no se leen de un vistazo.</summary>
    public const int Maximo = 4;
    private const int Largo = 40;

    private static readonly Dictionary<string, string> Etiquetas = new(StringComparer.OrdinalIgnoreCase)
    {
        ["numeroFactura"] = "Factura", ["claveAcceso"] = "Clave de acceso", ["establecimiento"] = "Establecimiento",
        ["valorTotal"] = "Valor", ["emisorRuc"] = "RUC emisor", ["ruc"] = "RUC",
        ["contratoActual"] = "Contrato", ["contrato"] = "Contrato", ["numeroContrato"] = "Contrato", ["contratoNumero"] = "Contrato",
        ["codigoContrato"] = "Código de contrato", ["tipoContrato"] = "Tipo de contrato",
        ["codigoProducto"] = "Producto", ["codigoPlan"] = "Plan", ["versionPlan"] = "Versión del plan", ["version"] = "Versión del plan",
        ["nivel"] = "Nivel", ["region"] = "Región", ["codigoRegion"] = "Región",
        ["numeroSobre"] = "Sobre", ["idSobre"] = "Sobre", ["numeroSobreExcluir"] = "Sin contar el sobre",
        ["numeroAutorizacion"] = "Autorización", ["numeroConvenio"] = "Convenio", ["enCentro"] = "Centro",
        ["cedula"] = "Cédula", ["identificacion"] = "Cédula", ["numeroDocumento"] = "Cédula", ["identificaciones"] = "Cédulas",
        ["numeroPersonaBeneficiario"] = "Persona", ["numeroPersona"] = "Persona", ["personaNumero"] = "Persona",
        ["persona"] = "Persona", ["numeroPersonaPaciente"] = "Paciente",
        ["codigoBeneficio"] = "Beneficio", ["codigosBeneficio"] = "Beneficios", ["beneficio"] = "Beneficio",
        ["codigoCobertura"] = "Cobertura", ["cobertura"] = "Cobertura", ["tipoCobertura"] = "Cobertura",
        ["codigoSaludsa"] = "Medicina", ["codigoMedicinaSaludsa"] = "Medicina", ["principioActivo"] = "Principio activo",
        ["tipoProducto"] = "Tipo", ["nombre"] = "Nombre",
        ["numeroProcedimiento"] = "Procedimiento", ["codigoProcedimiento"] = "Procedimiento",
        ["prestadorEnConvenio"] = "Con convenio", ["esAccidente"] = "Accidente",
        ["desde"] = "Desde", ["fechaDesde"] = "Desde", ["fechaInicio"] = "Desde", ["fechaHasta"] = "Hasta", ["fechaFin"] = "Hasta",
        ["texto"] = "Busca", ["consulta"] = "Busca", ["que"] = "Busca", ["documento"] = "Documento",
        ["tipoSucursal"] = "Tipo de sucursal", ["tipoTarifa"] = "Tarifa", ["situacion"] = "Situación", ["prestacion"] = "Prestación",
        ["estadoProceso"] = "Estado", ["radioKm"] = "Radio (km)",
    };

    // Lo que no le dice nada al auditor: paginación, canales, identificadores internos y listas que la tool se pasa a sí misma.
    private static readonly HashSet<string> Omitidos = new(StringComparer.OrdinalIgnoreCase)
    {
        "caseCodeExcluir", "numeroPagina", "registrosPagina", "numeroRegistros", "canalAcceso", "tipoDocumento",
        "archivosDeFactura", "facturasLeidas", "queryName", "soloBeneficiosActivos", "incluirSinConvenio",
    };

    private static readonly CultureInfo Ec = CultureInfo.GetCultureInfo("es-EC");
    private static readonly Regex RxFecha = new(@"^(\d{4})-(\d{2})-(\d{2})(?:[T ].*)?$", RegexOptions.Compiled);
    private static readonly Regex RxClaveAcceso = new(@"^\d{49}$", RegexOptions.Compiled);

    /// <summary>Los datos para la pantalla, en el orden en que los mandó el modelo; sin vacíos ni repetidos.</summary>
    public static List<DatoDeConsulta> ParaPantalla(IReadOnlyDictionary<string, object?>? parametros)
    {
        var res = new List<DatoDeConsulta>();
        if (parametros == null) return res;
        foreach (var (clave, valor) in Aplanar(parametros))
        {
            if (res.Count >= Maximo) break;
            if (Omitidos.Contains(clave)) continue;
            var dato = Dato(clave, valor);
            if (dato == null || res.Any(d => d.Etiqueta == dato.Etiqueta && d.Valor == dato.Valor)) continue;
            res.Add(dato);
        }
        return res;
    }

    // Las tools de consulta predefinida llegan como queryName + params {cedula, …}: se muestran los de adentro.
    private static IEnumerable<(string Clave, object? Valor)> Aplanar(IReadOnlyDictionary<string, object?> parametros)
    {
        foreach (var (clave, valor) in parametros)
        {
            if (valor is string s && s.TrimStart().StartsWith('{'))
            {
                List<(string, object?)>? adentro = null;
                try
                {
                    using var doc = JsonDocument.Parse(s);
                    adentro = doc.RootElement.EnumerateObject()
                        .Where(p => p.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                        .Select(p => (p.Name, (object?)(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())))
                        .ToList();
                }
                catch (JsonException) { /* no era un objeto: se trata como texto */ }
                if (adentro != null) { foreach (var a in adentro) yield return a; continue; }
            }
            yield return (clave, valor);
        }
    }

    private static DatoDeConsulta? Dato(string clave, object? valor)
    {
        var texto = valor switch
        {
            null => null,
            bool b => b ? "sí" : "no",
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => valor.ToString(),
        };
        texto = Regex.Replace(texto ?? "", @"\s+", " ").Trim();
        if (texto.Length == 0) return null;
        if (texto.StartsWith('[')) texto = Lista(texto);
        if (texto.Length == 0) return null;
        if (texto is "true" or "false") texto = texto == "true" ? "sí" : "no";

        var etiqueta = Etiquetas.TryGetValue(clave, out var e) ? e : Legible(clave);

        // La clave de acceso son 49 dígitos que nadie lee: se dice de quién es la factura y de qué día (posiciones del SRI).
        if (RxClaveAcceso.IsMatch(texto) && DateTime.TryParseExact(texto[..8], "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var emitida))
            return new DatoDeConsulta(etiqueta, $"RUC {texto[10..23]} del {emitida:dd/MM/yyyy}", texto);

        var m = RxFecha.Match(texto);
        if (m.Success) return new DatoDeConsulta(etiqueta, $"{m.Groups[3].Value}/{m.Groups[2].Value}/{m.Groups[1].Value}");

        if (clave.StartsWith("valor", StringComparison.OrdinalIgnoreCase)
            && decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out var monto))
            return new DatoDeConsulta(etiqueta, "US$ " + monto.ToString("N2", Ec));

        return texto.Length > Largo
            ? new DatoDeConsulta(etiqueta, texto[..(Largo - 1)].TrimEnd() + "…", texto)
            : new DatoDeConsulta(etiqueta, texto);
    }

    // ["0911002475","0922334455"] → «0911002475, 0922334455». Una lista de objetos no se muestra.
    private static string Lista(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return json;
            var items = doc.RootElement.EnumerateArray().ToList();
            if (items.Any(i => i.ValueKind is JsonValueKind.Object or JsonValueKind.Array)) return "";
            return string.Join(", ", items.Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : i.GetRawText()));
        }
        catch (JsonException) { return json; }
    }

    // codigoBeneficioExtra → «Codigo beneficio extra»: para un parámetro nuevo que todavía no tiene etiqueta.
    private static string Legible(string clave)
    {
        var palabras = Regex.Replace(clave.Replace('_', ' '), "(?<=[a-z0-9])(?=[A-Z])", " ").ToLowerInvariant().Trim();
        return palabras.Length == 0 ? clave : char.ToUpperInvariant(palabras[0]) + palabras[1..];
    }
}
