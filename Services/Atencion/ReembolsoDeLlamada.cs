using System.Globalization;
using app_ocr_ai_models.Services.Sobres;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — un reembolso (un sobre) dicho para quien atiende la llamada: en qué va, cuánto se pagó de lo que
// presentó, qué no se cubrió y por qué, y la frase para decírselo al cliente. Sale de lo que ya leen los servicios de
// Auditoría: el sobre y sus documentos (broker y M-Files) y sus liquidaciones en Armonix (HistorialPaciente). Puro: no lee nada.
// =============================================================================
public sealed class ReembolsoDeLlamada
{
    private static readonly CultureInfo Ec = CultureInfo.GetCultureInfo("es-EC");

    public SobrePrevio Sobre { get; init; } = new();
    /// <summary>Las liquidaciones de este sobre en Armonix (un reclamo puede tener varios alcances). Vacía: todavía no se liquida.</summary>
    public List<AtencionPrevia> Liquidaciones { get; init; } = new();
    /// <summary>Lo que no se le cubrió en este sobre, con el motivo que le dio Armonix.</summary>
    public List<NegacionPrevia> Negado { get; init; } = new();
    public long Ticket { get; init; }
    public string? TicketUrl { get; init; }
    public DateTime Hoy { get; init; } = DateTime.Today;

    public decimal Presentado => Liquidaciones.Sum(l => l.Presentado);
    public decimal Pagado => Liquidaciones.Sum(l => l.Pagado);
    public decimal NoCubierto => Liquidaciones.Sum(l => l.NoCubierto);
    /// <summary>Lo presentado que ni se pagó ni figura como no cubierto: queda a cargo del cliente (deducible, copago o topes del plan).</summary>
    public decimal ACargo => Math.Max(0, Presentado - Pagado - NoCubierto);
    /// <summary>La fecha de la atención que se liquidó (la de Armonix; no es la fecha en que se liquidó).</summary>
    public DateTime? Liquidado => Liquidaciones.Count == 0 ? null : Liquidaciones.Max(l => l.Fecha);
    public int DiasDesdeElEnvio => Math.Max(0, (Hoy - Sobre.Enviado.Date).Days);

    /// <summary>
    /// En qué va: en_revision (sin liquidar) · sin_pago (liquidado y no se pagó nada) · en_pago (enviado al banco) ·
    /// por_pagar (orden de pago creada) · ventanilla · pagado · liquidado (otro estado de Armonix).
    /// </summary>
    public string Paso
    {
        get
        {
            if (Liquidaciones.Count == 0) return "en_revision";
            if (Pagado <= 0 && NoCubierto > 0) return "sin_pago";
            bool Hay(string e) => Liquidaciones.Any(l => l.Estado.StartsWith(e, StringComparison.OrdinalIgnoreCase));
            if (Hay("en pago")) return "en_pago";
            if (Hay("por pagar")) return "por_pagar";
            if (Hay("a ventanilla")) return "ventanilla";
            return Liquidaciones.All(l => l.Estado.Equals("pagado", StringComparison.OrdinalIgnoreCase)) ? "pagado" : "liquidado";
        }
    }

    public string Estado => Paso switch
    {
        "en_revision" => "En revisión",
        "sin_pago" => "Liquidado sin pago",
        "en_pago" => "En pago: enviado al banco",
        "por_pagar" => "Liquidado, por pagar",
        "ventanilla" => "Pago por ventanilla",
        "pagado" => NoCubierto > 0 ? "Pagado en parte" : "Pagado",
        _ => "Liquidado (" + string.Join(", ", Liquidaciones.Select(l => l.Estado).Distinct()) + ")",
    };

    /// <summary>ok | bad | warn | info | muted.</summary>
    public string Tono => Paso switch
    {
        "en_revision" => "info",
        "sin_pago" => "bad",
        "pagado" => NoCubierto > 0 ? "warn" : "ok",
        "en_pago" or "por_pagar" or "ventanilla" => "warn",
        _ => "muted",
    };

    /// <summary>Los grupos por los que se filtra en el cajón.</summary>
    public string Grupos => string.Join(' ', new[]
    {
        Paso == "en_revision" ? "revision" : null,
        Paso is "en_pago" or "por_pagar" or "ventanilla" ? "porpagar" : null,
        Paso == "pagado" ? "pagado" : null,
        NoCubierto > 0 ? "nocubierto" : null,
    }.Where(g => g != null));

    public static string Usd(decimal v) => "US$ " + v.ToString("#,0.00", Ec);
    private static string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>La respuesta en una o dos frases, con las cifras del sobre.</summary>
    public string ParaElCliente
    {
        get
        {
            var n = Sobre.NumeroSobre;
            // El motivo sale del historial solo para los más recientes; si no vino, está en la carta de liquidación.
            var donde = Negado.Count > 0 ? "el motivo está abajo" : "el motivo consta en la carta de liquidación";
            var noCubierto = NoCubierto > 0 ? $" No se cubrieron {Usd(NoCubierto)}: {donde}." : "";
            var aCargo = ACargo > 0.009m ? $" {Usd(ACargo)} quedan a su cargo según su plan (deducible, copago o topes)." : "";
            return Paso switch
            {
                "en_revision" => $"Su solicitud {n} se recibió el {F(Sobre.Enviado)} y está en revisión: todavía no tiene liquidación."
                                 + (DiasDesdeElEnvio > 0 ? $" Lleva {(DiasDesdeElEnvio == 1 ? "1 día" : DiasDesdeElEnvio + " días")}." : ""),
                "sin_pago" => $"Su solicitud {n} ya se liquidó, pero no tuvo valor a pagar: los {Usd(NoCubierto)} no se cubrieron; {donde}.",
                "en_pago" => $"Su solicitud {n} ya se liquidó por {Usd(Pagado)} y el pago se envió al banco: falta la confirmación del banco.{noCubierto}{aCargo}",
                "por_pagar" => $"Su solicitud {n} ya se liquidó por {Usd(Pagado)} y el pago está por salir.{noCubierto}{aCargo}",
                "ventanilla" => $"Su solicitud {n} ya se liquidó por {Usd(Pagado)}; el pago sale por ventanilla.{noCubierto}{aCargo}",
                "pagado" => $"Su solicitud {n} ya se pagó: {Usd(Pagado)} de los {Usd(Presentado)} que presentó.{noCubierto}{aCargo}",
                _ => $"Su solicitud {n} ya se liquidó por {Usd(Pagado)} de los {Usd(Presentado)} presentados.{noCubierto}{aCargo}",
            };
        }
    }

    /// <summary>Arma los reembolsos de la persona: cada sobre con sus liquidaciones y lo que no se le cubrió, del más nuevo al más viejo.</summary>
    public static List<ReembolsoDeLlamada> Armar(DocumentosPrevios sobres, HistorialPaciente? historial,
                                                 IReadOnlyDictionary<string, (long Ticket, string Url)> tickets, DateTime hoy)
    {
        var atenciones = historial?.Atenciones ?? new List<AtencionPrevia>();
        var negado = historial?.Negado ?? new List<NegacionPrevia>();
        return sobres.Sobres.OrderByDescending(s => s.Enviado).Select(s =>
        {
            tickets.TryGetValue(s.NumeroSobre, out var t);
            return new ReembolsoDeLlamada
            {
                Sobre = s, Hoy = hoy, Ticket = t.Ticket, TicketUrl = t.Url,
                Liquidaciones = atenciones.Where(a => string.Equals(a.Sobre, s.NumeroSobre, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.Alcance).ToList(),
                Negado = negado.Where(x => string.Equals(x.Sobre, s.NumeroSobre, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Valor).ToList(),
            };
        }).ToList();
    }
}

/// <summary>
/// Una atención pagada al prestador (en la red), con la autorización de la que nació si la tuvo (Lr02.NumeroAutorizacion):
/// IMED o el Portal (en línea en el prestador) o una hospitalaria. <see cref="Aut"/> es null si el número no está entre las
/// autorizaciones leídas (más de 18 meses o más de las que se listan).
/// </summary>
public sealed record AtencionEnRed(AtencionPrevia A, string? NumeroAutorizacion, AutorizacionDeLlamada? Aut)
{
    /// <summary>imed | portal | hospitalaria | linea | red (sin autorización): para el filtro y el color.</summary>
    public string Clase => Aut?.ClaseCorta ?? (NumeroAutorizacion != null ? "linea" : "red");
    public string ClaseTexto => Aut?.Clase ?? (NumeroAutorizacion != null ? "Con autorización" : "En la red");
}

public sealed class ReembolsosCliente
{
    public List<ReembolsoDeLlamada> Lista { get; init; } = new();
    public int Meses { get; init; }
    public int Fichas { get; init; }
    /// <summary>Armonix no dio las liquidaciones: los sobres salen sin su estado de pago, y se dice.</summary>
    public bool SinLiquidaciones { get; init; }
    /// <summary>El nombre de cada diagnóstico («J20» → «Bronquitis aguda»).</summary>
    public Func<string, string> NombreDx { get; init; } = c => c;
    /// <summary>Las atenciones en la red (sin sobre: se pagaron al prestador), cada una con la autorización de la que nació.</summary>
    public List<AtencionEnRed> Red { get; init; } = new();
    /// <summary>Lo que se le negó en los últimos meses y por qué (los motivos de Armonix), de reembolsos y de la red.</summary>
    public List<NegacionPrevia> Negado { get; init; } = new();
    public int EnRevision => Lista.Count(r => r.Paso == "en_revision");
    public int PorPagar => Lista.Count(r => r.Paso is "en_pago" or "por_pagar" or "ventanilla");
    public int ConNoCubierto => Lista.Count(r => r.NoCubierto > 0);
}
