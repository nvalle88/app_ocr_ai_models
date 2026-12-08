using System.Globalization;
using System.Text;

namespace app_ocr_ai_models.Services.Afiliado;

/// <summary>
/// Una preexistencia VIGENTE del paciente (Salud.dbo.Cl07DiagnosticosNoCubiertos, no anulada) con lo que
/// la hace cubrible o no. La carencia se calcula como la calcula Armonix al visar exclusiones
/// (ExclusionService.ObtenerTodasExclusionesCompleto): ver <see cref="ReglasPreexistencias"/>.
/// </summary>
public sealed class PreexistenciaFicha
{
    public string Codigo { get; set; } = "";
    public string? Nombre { get; set; }
    /// <summary>Cl07.CodigoTipoEnf (constantes de Armonix): 1 declarada · 2 no declarada · 3 hallazgo ·
    /// 4 discapacidad · 5 cambio de plan · 7 discapacidad (Registro Civil) · 0 sin tipo.</summary>
    public int Tipo { get; set; }
    /// <summary>FechaInicio del diagnóstico en Cl07, yyyy-MM-dd.</summary>
    public string? Desde { get; set; }
    public bool Congenita { get; set; }
    /// <summary>Hallazgo o no declarada: Armonix no la liquida (999 días).</summary>
    public bool NoSeCubre { get; set; }
    /// <summary>Declarada (o de otro tipo cubrible) que en Cl07 tiene 999 días o más: Armonix la visa con la carencia
    /// del plan, pero su autorización automática la toma como excluida. Se muestra el aviso, no se decide.</summary>
    public bool ExcluidaEnRegistro { get; set; }
    public int? DiasAmb { get; set; }
    public int? DiasHosp { get; set; }
    /// <summary>Inclusión del paciente + días (yyyy-MM-dd): desde cuándo se cubre.</summary>
    public string? CubreAmbDesde { get; set; }
    public string? CubreHospDesde { get; set; }
    /// <summary>Cobertura del plan de la que sale la carencia y el tope (PRX01 o DIS01), si el plan la tiene.</summary>
    public string? Cobertura { get; set; }
    public decimal? Tope { get; set; }
    /// <summary>Segundo escalón de las preexistencias del plan (PRX02): desde cuándo y hasta cuánto.</summary>
    public string? Tope2Desde { get; set; }
    public decimal? Tope2 { get; set; }
    /// <summary>El lado del cuerpo que se fijó en la visación: DER | IZQ | BIL (los valores de Armonix); null = sin lado.
    /// Sale de salud.dbo.Cl07DiagnosticosNoCubiertosAdicional (salud34), no de Cl07: ver <see cref="ReglasPreexistencias.AplicaPorLado"/>.</summary>
    public string? Lado { get; set; }
    /// <summary>Cl07.Observaciones: la nota de la visación («PINZAMIENTO CERVICAL 43% DISCAPACIDAD»).</summary>
    public string? Observaciones { get; set; }
    /// <summary>Cl07.PorcentajeDiscapacidad, solo si es mayor que 0 (viene en las de tipo discapacidad).</summary>
    public long? PorcentajeDiscapacidad { get; set; }
    /// <summary>Tipo 4 o 7: discapacidad (la del formulario o la del Registro Civil).</summary>
    public bool EsDiscapacidad => Tipo is 4 or 7;
}

/// <summary>Las reglas con que Armonix decide si una preexistencia se cubre y desde cuándo.</summary>
public static class ReglasPreexistencias
{
    /// <summary>Días con que Armonix marca lo que no se cubre (LiquidacionesConstants.DIAS_HALLAZGO).</summary>
    public const int DiasNoCubre = 999;

    /// <summary>
    /// Lo que el dictamen recibe cuando el paciente no tiene nada en Cl07. Un hallazgo solo llega a Armonix cuando un
    /// auditor lo registra, así que «sin registros» no quiere decir «sin preexistencia»: el que aparece en los documentos
    /// del sobre se señala, con su evidencia. Antes se le pedía no reportarlo como hallazgo, y el dictamen recomendaba
    /// pagar gastos de condiciones anteriores al contrato (NA-3007535, NA-3004142).
    /// </summary>
    public const string SinRegistrosParaDictamen =
        "- El PACIENTE no tiene preexistencias registradas en Armonix: ni declaradas ni hallazgos. No las pidas como dato faltante.\n"
        + "  Un hallazgo solo aparece en Armonix después de que un auditor lo registra. Si los documentos del sobre muestran que la "
        + "condición facturada ya existía antes de la cobertura del paciente —un diagnóstico, tratamiento o cirugía con fecha anterior, "
        + "o una antigüedad referida («hace 2 años», «desde la infancia») que la ubica antes—, es un POSIBLE HALLAZGO de preexistencia "
        + "no declarada. Primero mira el formulario de visaciones: si el paciente la declaró ahí, no es hallazgo.\n"
        + "  Si es un posible hallazgo, ponlo en preexistencias.hallazgo con su evidencia (documento, frase literal y fecha) y la cuenta "
        + "de fechas frente al inicio de cobertura. Con esa evidencia documental, no recomiendes pagar lo que deriva de esa condición: "
        + "Negado, o Pago parcial sin esa parte. Si es solo una sospecha, sin fecha ni antigüedad que la ubique antes, recomienda Escalar. "
        + "Un antecedente que no tiene relación con lo facturado no cambia la resolución.";

    public sealed record FilaCl07(string Codigo, string? Nombre, int Tipo, DateTime? Inicio, int? DiasCarencia, bool Congenito,
        string? Observaciones = null, long? PorcentajeDiscapacidad = null);
    public sealed record CoberturaPlan(string Codigo, int DiasAmb, int DiasHosp, decimal? Monto);

    /// <summary>
    /// Como ExclusionService de Armonix: parte de los días de Cl07; si el plan tiene la cobertura de
    /// preexistencias (PRX01), manda la carencia de su cobertura (DIS01 para discapacidades); si el contrato
    /// la tiene levantada para la persona (Cl23), manda esa; hallazgos y no declaradas no se cubren.
    /// La carencia se cuenta desde la inclusión del paciente (AutorizacionAutomatizacionService).
    /// </summary>
    public static PreexistenciaFicha Armar(FilaCl07 f, IReadOnlyDictionary<string, CoberturaPlan> plan,
        IReadOnlyList<CarenciaContrato> contrato, DateTime? inclusion)
    {
        var p = new PreexistenciaFicha
        {
            Codigo = f.Codigo.Trim(),
            Nombre = Capitalizar(f.Nombre),
            Tipo = f.Tipo,
            Desde = f.Inicio?.ToString("yyyy-MM-dd"),
            Congenita = f.Congenito,
            Observaciones = f.Observaciones,
            PorcentajeDiscapacidad = f.PorcentajeDiscapacidad,
        };
        if (f.Tipo is 2 or 3)
        {
            p.NoSeCubre = true;
            return p;
        }

        var discapacidad = f.Tipo is 4 or 7;
        var codigo = discapacidad ? "DIS01" : "PRX01";
        int amb = f.DiasCarencia ?? 0, hosp = f.DiasCarencia ?? 0;
        plan.TryGetValue(codigo, out var cob);
        // Armonix solo reemplaza si el plan tiene PRX01 (y, para discapacidades, si además tiene DIS01).
        if (plan.ContainsKey("PRX01") && cob != null)
        {
            (amb, hosp) = (cob.DiasAmb, cob.DiasHosp);
            p.Cobertura = cob.Codigo;
            p.Tope = cob.Monto;
        }
        var levantada = contrato.FirstOrDefault(c => string.Equals(c.Cobertura, codigo, StringComparison.OrdinalIgnoreCase));
        if (levantada != null) (amb, hosp) = (levantada.DiasAmb, levantada.DiasHos);

        p.DiasAmb = amb;
        p.DiasHosp = hosp;
        p.ExcluidaEnRegistro = (f.DiasCarencia ?? 0) >= DiasNoCubre;
        if (inclusion is DateTime inc)
        {
            p.CubreAmbDesde = inc.AddDays(amb).ToString("yyyy-MM-dd");
            p.CubreHospDesde = inc.AddDays(hosp).ToString("yyyy-MM-dd");
            if (!discapacidad && plan.TryGetValue("PRX02", out var prx2))
            {
                p.Tope2Desde = inc.AddDays(prx2.DiasAmb).ToString("yyyy-MM-dd");
                p.Tope2 = prx2.Monto;
            }
        }
        return p;
    }

    // ── Lateralidad ──────────────────────────────────────────────────────────
    // Armonix guarda el lado de la preexistencia aparte, en salud.dbo.Cl07DiagnosticosNoCubiertosAdicional (salud34), por
    // contrato, persona y diagnóstico: lo fija la visación. Medido el 23-oct-2026: 25.366 con lado (DER 9.881, IZQ 8.703, BIL
    // 6.756, casi todas desde 2024), y unas 26 escritas con la palabra entera («DERECHA»). Al liquidar, Armonix compara ese
    // lado con el que el liquidador marca en cada diagnóstico del reclamo (LiquidacionUtils.ControlLateralidad).

    /// <summary>«DER», «Derecha», «derecho» → «DER»; «IZQ…» → «IZQ»; «BIL…» → «BIL»; vacío, «-» u otra cosa → null.</summary>
    public static string? NormalizarLado(string? valor)
    {
        var v = (valor ?? "").Trim().ToUpperInvariant();
        return v.StartsWith("DER") ? "DER" : v.StartsWith("IZQ") ? "IZQ" : v.StartsWith("BIL") ? "BIL" : null;
    }

    /// <summary>«lado derecho», «lado izquierdo», «bilateral»; null sin lado.</summary>
    public static string? NombreLado(string? lado) => NormalizarLado(lado) switch
    {
        "DER" => "lado derecho",
        "IZQ" => "lado izquierdo",
        "BIL" => "bilateral",
        _ => null
    };

    /// <summary>
    /// La regla de Armonix al liquidar (LiquidacionUtils.ControlLateralidad): la preexistencia aplica, salvo que las dos
    /// tengan lado, ninguna sea bilateral y los lados sean distintos. Sin lado en alguna de las dos, aplica.
    /// </summary>
    public static bool AplicaPorLado(string? ladoPreexistencia, string? ladoAtencion)
    {
        var p = NormalizarLado(ladoPreexistencia);
        var a = NormalizarLado(ladoAtencion);
        if (p == null || a == null || p == "BIL" || a == "BIL") return true;
        return p == a;
    }

    public static string NombreTipo(int tipo) => tipo switch
    {
        1 => "Declarada",
        2 => "No declarada",
        3 => "Hallazgo",
        4 => "Discapacidad",
        5 => "Cambio de plan",
        7 => "Discapacidad (Registro Civil)",
        0 => "Sin tipo",
        _ => $"Tipo {tipo}",
    };

    private static (string uno, string varios) Palabra(int tipo) => tipo switch
    {
        1 => ("declarada", "declaradas"),
        2 => ("no declarada", "no declaradas"),
        3 => ("hallazgo", "hallazgos"),
        4 or 7 => ("discapacidad", "discapacidades"),
        5 => ("por cambio de plan", "por cambio de plan"),
        0 => ("sin tipo", "sin tipo"),
        _ => ("de otro tipo", "de otro tipo"),
    };

    /// <summary>«4 hallazgos», «2 declaradas · 1 hallazgo»: lo que se lee en el chip.</summary>
    public static string Resumen(IReadOnlyList<PreexistenciaFicha> lista)
    {
        var orden = new[] { 3, 2, 1, 0, 5, 4, 7 };
        return string.Join(" · ", lista
            .GroupBy(p => p.Tipo is 7 ? 4 : p.Tipo)
            .OrderBy(g => Array.IndexOf(orden, g.Key) is var i && i < 0 ? 99 : i)
            .Select(g => { var (uno, varios) = Palabra(g.Key); return $"{g.Count()} {(g.Count() == 1 ? uno : varios)}"; }));
    }

    /// <summary>bad = alguna no se cubre · warn = alguna aún en carencia (a hoy) · ok = todas se cubren.</summary>
    public static string Tono(IReadOnlyList<PreexistenciaFicha> lista, DateTime hoy) =>
        lista.Any(p => TonoDe(p, hoy) == "bad") ? "bad" : lista.Any(p => TonoDe(p, hoy) == "warn") ? "warn" : "ok";

    /// <summary>El color de UNA preexistencia: bad = no se cubre (hallazgo, no declarada) · warn = aún en
    /// carencia (a hoy) o con el aviso de 999 días · ok = ya se cubre. Es el color de su código en el chip.</summary>
    public static string TonoDe(PreexistenciaFicha p, DateTime hoy)
    {
        if (p.NoSeCubre) return "bad";
        var h = hoy.ToString("yyyy-MM-dd");
        return p.ExcluidaEnRegistro || string.CompareOrdinal(p.CubreAmbDesde ?? "9999", h) > 0
                                    || string.CompareOrdinal(p.CubreHospDesde ?? "9999", h) > 0 ? "warn" : "ok";
    }

    /// <summary>Lo que se cubre o no, en una línea: para la pantalla, el PDF y el modelo.</summary>
    public static string Detalle(PreexistenciaFicha p)
    {
        if (p.NoSeCubre)
            return p.Tipo == 3 ? "No se cubre: es un hallazgo y Armonix no lo liquida" : "No se cubre: no fue declarada";
        var sb = new StringBuilder();
        if (p.DiasAmb == p.DiasHosp)
            sb.Append($"Carencia {p.DiasAmb} d · se cubre desde {Fecha(p.CubreAmbDesde)}");
        else
            sb.Append($"Ambulatoria {p.DiasAmb} d (desde {Fecha(p.CubreAmbDesde)}) · hospitalaria {p.DiasHosp} d (desde {Fecha(p.CubreHospDesde)})");
        if (p.Tope is decimal t && t > 0) sb.Append($" · desde entonces, hasta USD {Usd(t)}");
        if (p.Tope2 is decimal t2 && t2 > 0 && p.Tope2Desde != null) sb.Append($" · desde {Fecha(p.Tope2Desde)} hasta USD {Usd(t2)}");
        if (p.ExcluidaEnRegistro) sb.Append($" · en el registro de Armonix figura con {DiasNoCubre} días (exclusión)");
        return sb.ToString();
    }

    /// <summary>Las preexistencias para el modelo: tipo, si se cubre y desde cuándo. Null si la ficha es de antes.</summary>
    public static string? TextoParaModelo(IReadOnlyList<PreexistenciaFicha>? lista)
    {
        if (lista == null) return null;
        if (lista.Count == 0) return "- El paciente no tiene preexistencias vigentes en Armonix.";
        var sb = new StringBuilder();
        sb.AppendLine("- Preexistencias VIGENTES del paciente en Armonix (CIE-10). Compara el diagnóstico facturado con cada una por código "
                      + "y por sus 3 primeros caracteres (Armonix también empareja por la cabecera del diagnóstico):");
        foreach (var p in lista)
            sb.AppendLine($"  · {p.Codigo}{(p.Nombre != null ? " " + p.Nombre : "")}{(NombreLado(p.Lado) is string lado ? $" ({lado.ToUpperInvariant()})" : "")} — " +
                          $"{NombreTipo(p.Tipo).ToUpperInvariant()}{(p.Congenita ? " (congénita)" : "")}: {Detalle(p)}.");
        // NA-3025744 (11-nov-2026, Freda): con «carencia 365 d · se cubre desde 26/05/2027 · tope USD 700» y una atención al día
        // 92, el dictamen propuso pagar hasta los USD 700 «del primer año». El tope rige DESPUÉS de la carencia, no durante.
        if (lista.Any(p => !p.NoSeCubre))
            sb.AppendLine("- CARENCIA DE UNA DECLARADA: una preexistencia declarada se cubre SOLO desde su fecha «se cubre desde». Si la atención " +
                          "es anterior, está en carencia y NO tiene cobertura: la resolución es «Negado» (preexistencia declarada en carencia), no un " +
                          "pago parcial. El monto máximo («hasta USD …») es lo que se paga a partir de esa fecha; durante la carencia no se paga nada, " +
                          "ni siquiera hasta ese monto. Lo mismo vale para los tramos de financiamiento de preexistencias del anexo («preexistencias " +
                          "1 año», «mes 13 al 24»): cada uno paga solo después de su propia carencia.");
        if (lista.Any(p => NormalizarLado(p.Lado) != null))
            sb.AppendLine("- LATERALIDAD (regla de Armonix al liquidar): una preexistencia con lado NO aplica si la atención es del lado " +
                          "contrario (lado derecho frente a lado izquierdo). Si una de las dos es bilateral, o si la atención no dice el lado, " +
                          "aplica. Lee el lado de la atención en los documentos del sobre («rodilla izquierda», «ojo derecho») y dilo.");
        return sb.ToString().TrimEnd();
    }

    public static string Fecha(string? yyyyMMdd) =>
        DateTime.TryParseExact(yyyyMMdd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd/MM/yyyy") : "—";

    private static string Usd(decimal v) => v.ToString("N2", CultureInfo.GetCultureInfo("es-EC"));

    private static string? Capitalizar(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim().ToLower(CultureInfo.GetCultureInfo("es-EC"));
        return char.ToUpper(t[0], CultureInfo.GetCultureInfo("es-EC")) + t[1..];
    }
}
