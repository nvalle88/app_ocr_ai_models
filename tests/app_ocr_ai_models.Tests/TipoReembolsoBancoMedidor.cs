using System.Text.Json;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Medidor del banco de prueba: corre el motor REAL sobre sobres ya leídos y deja el resultado para compararlo con el tipo
// que puso el agente en Zendesk. No toca bases ni Zendesk: lee los archivos que dejó banco_bajar.py.
// Solo corre si TR_BANCO apunta a la carpeta del banco (entrada.jsonl y config.json); sin eso no hace nada, así que no
// pesa en las pruebas normales. TR_BANCO_SALIDA pone el nombre del archivo de salida (por defecto salida.jsonl) y
// TR_BANCO_CONFIG el de la configuración (por defecto config.json), para medir un cambio de listas antes de hacerlo.
//   $env:TR_BANCO = "...\_scratch\nexus-aud-ops\banco"; dotnet test --filter TipoReembolsoBancoMedidor
// =============================================================================
public class TipoReembolsoBancoMedidor
{
    [Fact]
    public void Medir_el_motor_sobre_el_banco()
    {
        var dir = Environment.GetEnvironmentVariable("TR_BANCO");
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "entrada.jsonl"))) return;
        var salida = Path.Combine(dir, Environment.GetEnvironmentVariable("TR_BANCO_SALIDA") ?? "salida.jsonl");

        var cfgJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, Environment.GetEnvironmentVariable("TR_BANCO_CONFIG") ?? "config.json"))).RootElement;
        var p = cfgJson.GetProperty("parametros").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString() ?? "");
        var listas = cfgJson.GetProperty("listas").EnumerateArray().Select(x => new TipoReembolsoLista
        {
            Id = x.GetProperty("id").GetInt32(), Lista = x.GetProperty("lista").GetString()!, Valor = x.GetProperty("valor").GetString()!,
            Etiqueta = x.GetProperty("etiqueta").GetString(), Categoria = x.GetProperty("categoria").GetString(),
            Activa = x.GetProperty("activa").GetBoolean(), Decide = x.GetProperty("decide").GetBoolean(),
        }).Where(x => x.Activa).ToList();
        var reglas = cfgJson.GetProperty("reglas").EnumerateArray().Select(x => new TipoReembolsoRegla
        {
            Id = x.GetProperty("id").GetInt32(), Senal = x.GetProperty("senal").GetString()!, Categoria = x.GetProperty("categoria").GetString()!,
            Precision = x.GetProperty("precision").ValueKind == JsonValueKind.Number ? x.GetProperty("precision").GetDecimal() : null,
            PrecisionMinima = x.GetProperty("precisionMinima").ValueKind == JsonValueKind.Number ? x.GetProperty("precisionMinima").GetDecimal() : null,
            Activa = x.GetProperty("activa").GetBoolean(),
        }).Where(x => x.Activa).ToList();
        var cats = cfgJson.GetProperty("categorias").EnumerateArray().Select(x => new TipoReembolsoCategoria
        {
            Codigo = x.GetProperty("codigo").GetString()!, Nombre = x.GetProperty("nombre").GetString()!, ValorZendesk = "",
            Activa = x.GetProperty("activa").GetBoolean(), Orden = x.GetProperty("orden").GetInt32(),
        }).Where(x => x.Activa).OrderBy(x => x.Orden).ToList();
        var c = TipoReembolsoService.ArmarConfiguracion(p, listas, reglas, cats);
        // El motor se mide sin el modelo, y el modelo aparte sobre lo que el motor dejó en revisión (campos modelo y
        // modeloTipo): así la salida sirve para entrenar y para comparar las probabilidades con las de Python.
        c.ModeloDecide = false;

        // Las facturas electrónicas de cada sobre (TR_BANCO_FACTURAS: jsonl con sobre y facturas[clave, ruc, emisor, tipo,
        // renglones[d, c, v]]), como las traería LectorFacturasSobre del repositorio. Sin el archivo, el motor no las tiene.
        var facturas = new Dictionary<string, List<FacturaElectronica>>(StringComparer.Ordinal);
        if (Environment.GetEnvironmentVariable("TR_BANCO_FACTURAS") is { Length: > 0 } fx && File.Exists(fx))
            foreach (var l in File.ReadLines(fx))
            {
                var e = JsonDocument.Parse(l).RootElement;
                static string? S(JsonElement o, string p) => o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                static decimal? D(JsonElement o, string p) => o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
                facturas[e.GetProperty("sobre").GetString()!] = e.GetProperty("facturas").EnumerateArray().Select(f => new FacturaElectronica(
                    f.GetProperty("clave").GetString()!, S(f, "ruc"), S(f, "emisor"), S(f, "tipo"),
                    f.GetProperty("renglones").EnumerateArray().Select(x => new RenglonFactura(S(x, "d") ?? "", D(x, "c"), D(x, "v") ?? 0m,
                                                                                                CobroRenglon.Clase(S(x, "d")))).ToList())).ToList();
            }

        // Si el paciente tuvo antes un sobre cerrado como Oncológico (TR_BANCO_HISTORIAL: jsonl con sobre y oncoAntes).
        var oncoAntes = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (Environment.GetEnvironmentVariable("TR_BANCO_HISTORIAL") is { Length: > 0 } hx && File.Exists(hx))
            foreach (var l in File.ReadLines(hx))
            {
                var e = JsonDocument.Parse(l).RootElement;
                oncoAntes[e.GetProperty("sobre").GetString()!] = e.GetProperty("oncoAntes").GetBoolean();
            }

        using var w = new StreamWriter(salida);
        foreach (var linea in File.ReadLines(Path.Combine(dir, "entrada.jsonl")))
        {
            var e = JsonDocument.Parse(linea).RootElement;
            var s = new DatosSobreTipo
            {
                NumeroSobre = e.GetProperty("sobre").GetString()!,
                FechaSobre = DateTime.Parse(e.GetProperty("fecha").GetString()!),
                Valor = decimal.TryParse(e.GetProperty("valor").ToString(), System.Globalization.NumberStyles.Number,
                                         System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0m,
                Producto = e.GetProperty("producto").ValueKind == JsonValueKind.String ? e.GetProperty("producto").GetString() : null,
                Documentos = e.GetProperty("docs").EnumerateArray().Select(d => (d.GetProperty("nombre").GetString() ?? "", d.GetProperty("texto").GetString() ?? "")).ToList(),
            };
            foreach (var x in e.GetProperty("categorias").EnumerateArray()) s.Categorias.Add(x.GetString()!);
            foreach (var x in e.GetProperty("diagnosticos").EnumerateArray()) s.Diagnosticos.Add(x.GetString()!);
            if (e.TryGetProperty("marcas", out var mk)) foreach (var x in mk.EnumerateArray()) s.Marcas.Add(x.GetString()!);
            if (facturas.TryGetValue(s.NumeroSobre, out var fs)) s.Facturas = fs;
            if (oncoAntes.TryGetValue(s.NumeroSobre, out var oa)) s.OncoAntes = oa;
            var r =MotorTipoReembolso.Evaluar(s, c);
            var docs = r.Evidencia.Documentos;
            w.WriteLine(JsonSerializer.Serialize(new
            {
                sobre = s.NumeroSobre,
                agente = e.GetProperty("agente").ValueKind == JsonValueKind.String ? e.GetProperty("agente").GetString() : null,
                antes = e.GetProperty("antes").ValueKind == JsonValueKind.String ? e.GetProperty("antes").GetString() : null,
                categoria = r.Categoria, sugerencia = r.Sugerencia, paso = r.Paso, regla = r.Regla, explicacion = r.Explicacion,
                conTexto = r.Evidencia.DocumentosConTexto,
                facturas = docs.Count(d => d.EsFactura),
                facturasConTotal = docs.Count(d => d.EsFactura && d.TotalFactura != null),
                clases = docs.SelectMany(d => d.Clases).Distinct().OrderBy(x => x).ToList(),
                analisis = r.Evidencia.Analisis.ToDictionary(a => a.Tipo, a => a.Resultado),
                enContra = r.Evidencia.Analisis.ToDictionary(a => a.Tipo, a => a.EnContra.Select(h => h.Que).ToList()),
                cliente = r.Evidencia.Cliente?.DeOtroTipo,
                fechas = r.Evidencia.Fechas,
                // Lo leído de los documentos, junto, para estudiar las fallas sin volver a leer el texto.
                totalFacturas = AnalisisPorTipo.FacturasUnaVez(docs).Where(x => x.Total != null).Sum(x => x.Total!.Value),
                emisorHospital = docs.Any(d => d.EsFactura && d.EmisorHospital),
                xml = r.Evidencia.Facturas is { } rf ? new { n = rf.Electronicas.Count, sinXml = rf.SinElectronica.Count, otro = rf.DeOtroTipo, rf.Noches } : null,
                internacion = docs.SelectMany(d => d.CobraInternacion).Distinct().ToList(),
                quirofano = docs.SelectMany(d => d.CobraQuirofano).Distinct().ToList(),
                dxDocs = docs.SelectMany(d => d.Diagnosticos).Distinct().ToList(),
                cancer = docs.SelectMany(d => d.Cancer).Distinct().ToList(),
                tratamiento = docs.SelectMany(d => d.TratamientoOnco).Distinct().ToList(),
                parto = docs.Any(d => d.Parto),
                frases = r.Evidencia.Analisis.SelectMany(a => a.Frases.Select(f => a.Tipo + ":" + f.Que)).Distinct().ToList(),
                modelo = ModeloTipoReembolso.Probabilidades(s, r).ToDictionary(x => x.Key, x => Math.Round(x.Value, 6)),
                modeloTipo = r.Categoria == null ? ModeloTipoReembolso.Decidir(s, r, c)?.Tipo : null,
            }));
        }
    }
}
