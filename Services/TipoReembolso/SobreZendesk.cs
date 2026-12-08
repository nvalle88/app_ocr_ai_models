using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Los datos del sobre salen del ticket de Zendesk (Néstor, 7-dic-2026): lo que el cliente llenó en el App y la integración
// copió al ticket. Antes se leían del Message Broker; comparados en 119 sobres de la bandeja, los dos dicen lo mismo (valor,
// categorías, diagnósticos, producto y marcas). De cada lectura queda la foto de los campos usados en el paso «Datos del
// sobre» de la bitácora: si después alguien cambia el ticket, se sabe con qué se evaluó. Los datos personales del ticket
// (cédula, cuenta, celular, dirección, correos) no se leen ni se guardan: Nexus no los usa.
// =============================================================================

/// <summary>Un ticket de reembolso leído de Zendesk: sus fechas, su estado y los campos del sobre tal cual vienen.</summary>
public sealed record TicketSobre(long Ticket, DateTime? CreadoUtc, DateTime? ActualizadoUtc, string? Estado, string? NumeroSobre,
                                 string? TipoZendesk, IReadOnlyDictionary<string, string> Campos);

public static class SobreZendesk
{
    // Campos del formulario de reembolso (360000730692) que usa Nexus, con su nombre en Zendesk (así quedan en la foto).
    public const string Sobre = "Número de Sobre", Tipo = "Tipo de reembolso", Valor = "Valor Total Presentado",
        Categorias = "Categorías que va a reembolsar", Diagnostico = "Diagnóstico cliente reembolso", Producto = "Producto plan",
        Oncologico = "Gasto Oncológico", MedicinaContinua = "Medicina Continua Reembolsos", Embarazo = "Gasto por Embarazo",
        Coordinacion = "Coordinación de beneficios reembolsos";

    private static readonly Dictionary<long, string> CamposFijos = new()
    {
        [BandejaZendesk.CampoValor] = Valor, [360041345911] = Categorias, [360041389492] = Diagnostico, [360021839331] = Producto,
        [360043714032] = Oncologico, [360043714012] = MedicinaContinua, [5355266566029] = Embarazo, [19113509446925] = Coordinacion,
    };

    // Las categorías como las escribe el App en el ticket (sin tildes ni mayúsculas) y su código.
    private static readonly Dictionary<string, string> CodigoCategoria = new(StringComparer.Ordinal)
    {
        ["consulta medica"] = "CON_MED", ["medicinas"] = "MED", ["laboratorio clinico"] = "LAB_CLI", ["terapias"] = "TER",
        ["procedimientos"] = "PRO", ["atenciones en hospital"] = "ATE_HOS", ["laboratorio de imagen"] = "LAB_IMA",
        // Beneficio adicional (código 11 en el App) llega al ticket con este texto repetido: así lo escribe la integración.
        ["consulta medica consulta medica"] = "BEN_ADI",
    };

    private static readonly (string Campo, string Marca)[] Marcas =
    {
        (Oncologico, "onco"), (Embarazo, "maternidad"), (MedicinaContinua, "med_continua"), (Coordinacion, "coord_benef"),
    };

    private static readonly Regex RxDx = new(@"\b([A-Z]\d{2})\d?\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");

    /// <summary>El ticket (el objeto «ticket» de la API, o uno de los resultados de la búsqueda), con solo los campos que usa Nexus.</summary>
    public static TicketSobre Leer(JsonElement t, long campoSobre, long campoTipo, IReadOnlyDictionary<string, string>? estados = null)
    {
        var campos = new Dictionary<string, string>(StringComparer.Ordinal);
        if (t.TryGetProperty("custom_fields", out var cf) && cf.ValueKind == JsonValueKind.Array)
            foreach (var f in cf.EnumerateArray())
            {
                if (!f.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                    || !f.TryGetProperty("value", out var v) || v.ValueKind == JsonValueKind.Null) continue;
                var idc = id.GetInt64();
                var nombre = idc == campoSobre ? Sobre : idc == campoTipo ? Tipo : CamposFijos.GetValueOrDefault(idc);
                var txt = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
                if (nombre != null && !string.IsNullOrWhiteSpace(txt)) campos[nombre] = txt.Trim();
            }
        var estado = t.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
        return new TicketSobre(
            t.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt64() : 0,
            BandejaZendesk.FechaUtc(t, "created_at"), BandejaZendesk.FechaUtc(t, "updated_at"),
            estado is null ? null : estados?.GetValueOrDefault(estado, estado) ?? estado,
            campos.GetValueOrDefault(Sobre)?.ToUpperInvariant(), campos.GetValueOrDefault(Tipo), campos);
    }

    /// <summary>
    /// Lo que se sabe del sobre, como lo leía del broker: valor, categorías en código, diagnósticos a 3 caracteres, producto y
    /// marcas. La fecha del sobre es la de creación del ticket, en hora de Ecuador. <paramref name="sinCodigo"/>: las
    /// categorías que el ticket trae y Nexus no reconoce (no cuentan, y se dicen en la bitácora).
    /// </summary>
    public static DatosSobreTipo Datos(TicketSobre t, string numeroSobre, out List<string> sinCodigo)
    {
        sinCodigo = new();
        var d = new DatosSobreTipo
        {
            NumeroSobre = numeroSobre,
            FechaSobre = t.CreadoUtc is DateTime c ? HoraEcuador.DeUtc(c) : null,
            // Con dos decimales, como lo daba el broker («99.0» → 99.00): la huella de la evaluación no cambia por la fuente.
            Valor = decimal.Round(BandejaZendesk.Numero(t.Campos.GetValueOrDefault(Valor)) ?? 0m, 2, MidpointRounding.AwayFromZero) + 0.00m,
            Producto = t.Campos.GetValueOrDefault(Producto),
        };
        foreach (var cat in (t.Campos.GetValueOrDefault(Categorias) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var n = string.Join(' ', MotorTipoReembolso.Normalizar(cat).Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (CodigoCategoria.TryGetValue(n, out var cod)) d.Categorias.Add(cod);
            else if (!sinCodigo.Contains(cat)) sinCodigo.Add(cat);
        }
        foreach (Match m in RxDx.Matches((t.Campos.GetValueOrDefault(Diagnostico) ?? "").ToUpperInvariant())) d.Diagnosticos.Add(m.Groups[1].Value);
        foreach (var (campo, marca) in Marcas)
            if (EsSi(t.Campos.GetValueOrDefault(campo))) d.Marcas.Add(marca);
        return d;
    }

    /// <summary>«SI», «Sí», «si_…», «true» o «1».</summary>
    public static bool EsSi(string? v)
    {
        var n = MotorTipoReembolso.Normalizar(v).Trim();
        return n is "si" or "true" or "1" || n.StartsWith("si_", StringComparison.Ordinal);
    }

    /// <summary>La foto de lo leído, para la bitácora: de dónde, cuándo y los campos tal cual los tenía el ticket.</summary>
    public static string Foto(TicketSobre t, DateTime leidoUtc)
    {
        static string? Iso(DateTime? f) => f?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var foto = new Dictionary<string, object?>
        {
            ["Fuente"] = "Zendesk", ["Ticket"] = t.Ticket, ["Leído (UTC)"] = Iso(leidoUtc),
            ["Creado en Zendesk (UTC)"] = Iso(t.CreadoUtc), ["Última modificación del ticket (UTC)"] = Iso(t.ActualizadoUtc),
            ["Estado del ticket"] = t.Estado, ["Campos"] = t.Campos.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value),
        };
        return JsonSerializer.Serialize(foto, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>
    /// La foto, para leerla en el paso a paso: cada dato con su nombre y su valor listo para mostrar (fecha y hora de Ecuador,
    /// US$, Sí/No y el nombre del tipo). <paramref name="nombreTipo"/> traduce el tipo de Zendesk («hospitalario») al nombre
    /// del tipo. Null si no hay foto o no se entiende.
    /// </summary>
    public static List<(string Dato, string Valor)>? FotoLegible(string? foto, Func<string, string?>? nombreTipo = null)
    {
        if (string.IsNullOrWhiteSpace(foto)) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(foto); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var filas = new List<(string, string)>();
            static string? Txt(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;
            static string? Fecha(string? iso) =>
                DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var f)
                    ? HoraEcuador.DeUtc(f).ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) : iso;
            void Fila(string dato, string? valor) { if (!string.IsNullOrWhiteSpace(valor)) filas.Add((dato, valor)); }

            Fila("Ticket de Zendesk", Txt(r, "Ticket"));
            Fila("Estado del ticket", Txt(r, "Estado del ticket"));
            Fila("Creado en Zendesk", Fecha(Txt(r, "Creado en Zendesk (UTC)")));
            Fila("Última modificación del ticket", Fecha(Txt(r, "Última modificación del ticket (UTC)")));
            Fila("Leído por Nexus", Fecha(Txt(r, "Leído (UTC)")));
            if (r.TryGetProperty("Campos", out var c) && c.ValueKind == JsonValueKind.Object)
            {
                Fila(Sobre, Txt(c, Sobre));
                var valor = Txt(c, Valor);
                Fila(Valor, BandejaZendesk.Numero(valor) is decimal n ? "US$ " + n.ToString("N2", Es) : valor);
                Fila(Categorias, Txt(c, Categorias));
                Fila(Diagnostico, Txt(c, Diagnostico));
                Fila(Producto, Txt(c, Producto));
                var tipo = Txt(c, Tipo);
                Fila("Tipo de reembolso en Zendesk", tipo is null ? "Sin tipo" : nombreTipo?.Invoke(tipo) ?? tipo);
                foreach (var m in new[] { Oncologico, Embarazo, MedicinaContinua, Coordinacion })
                {
                    var v = Txt(c, m);
                    Fila(m, v is null ? null : EsSi(v) ? "Sí" : MotorTipoReembolso.Normalizar(v).Trim() is "no" or "false" or "0" ? "No" : v);
                }
            }
            return filas;
        }
    }

    /// <summary>Lo que dice la bitácora al leer: «Leído: US$ 99,00, 2 categorías y 1 diagnóstico».</summary>
    public static string Resumen(DatosSobreTipo d, IReadOnlyCollection<string> sinCodigo)
    {
        static string N(int n, string uno, string varios) => n == 1 ? $"1 {uno}" : $"{n} {varios}";
        var r = $"Leído: US$ {d.Valor.ToString("N2", Es)}, {N(d.Categorias.Count, "categoría", "categorías")} y {N(d.Diagnosticos.Count, "diagnóstico", "diagnósticos")}";
        if (sinCodigo.Count > 0) r += $". No se reconoce: {string.Join(", ", sinCodigo.Select(x => $"«{x}»"))}";
        return r;
    }
}
