using System;
using System.Collections.Generic;
using System.Linq;
using app_ocr_ai_models.Services.Portal;

namespace app_ocr_ai_models.Areas.Studio.Models;

// =============================================================================
// La liquidación contada como la cuenta el chat del cliente (y la carta de Salud).
//
// El chat ya tenía la forma que entiende el afiliado: «Recibe $X», una barra con
// lo que pasó con cada dólar (lo que recibe, su copago, su deducible, lo no
// cubierto, el copago de servicio), la cuenta escrita como una resta y por qué
// hay valores no cubiertos. Allí la arma el modelo con lo que devuelve la tool;
// aquí la arma el CÓDIGO, con las mismas cifras, así que no puede salir una
// cifra inventada ni una resta que no cuadre.
//
// Sirve para las dos cosas que enseña el portal:
//  · la liquidación REAL, cuando esa factura ya se liquidó (Lr02/Lr04);
//  · la ESTIMACIÓN, antes de liquidar: solo con lo que es seguro (lo no cubierto
//    por una regla, lo que va al deducible); lo demás dice «lo calcula la
//    liquidación».
// =============================================================================

public sealed record TramoLiquidacion(string Clase, string Rotulo, decimal Monto, decimal Porcentaje);

public sealed class LineaLiquidacionVm
{
    public string? Factura { get; init; }
    public string? Concepto { get; init; }
    public decimal Presentado { get; init; }
    public decimal Cubierto { get; init; }
    public decimal NoCubierto { get; init; }
    public decimal Copago { get; init; }
    public decimal Reembolsado { get; init; }
}

public sealed class LiquidacionClienteVm
{
    /// <summary>True = cálculo antes de liquidar; false = la liquidación real de Salud.</summary>
    public bool EsEstimacion { get; init; }

    public string? NumeroSobre { get; init; }
    public long? NumeroReclamo { get; init; }
    public string? Estado { get; init; }
    public string? FechaPago { get; init; }

    public decimal Presentado { get; init; }
    /// <summary>Null = todavía no se sabe (solo en la estimación).</summary>
    public decimal? NoCubierto { get; init; }
    public decimal? Deducible { get; init; }
    public decimal? Copago { get; init; }
    public decimal? PorcentajeCopago { get; init; }
    public decimal? CopagoServicio { get; init; }
    public decimal? Recibe { get; init; }

    public List<LineaLiquidacionVm> Lineas { get; init; } = new();
    public List<string> Motivos { get; init; } = new();

    /// <summary>Lo que el afiliado asumió y puede deducir ante el SRI (presentado − recibido).</summary>
    public decimal? SujetoDeduccionSri => Recibe is decimal r && !EsEstimacion ? Presentado - r : null;

    /// <summary>
    /// La resta cuadra: presentado − no cubierto − deducible − copago − servicio = recibe.
    /// Si no cuadra, la pantalla no enseña un total (igual que el chat).
    /// </summary>
    public bool Cuadra =>
        Recibe is decimal r
        && Math.Abs(Presentado - (NoCubierto ?? 0m) - (Deducible ?? 0m) - (Copago ?? 0m) - (CopagoServicio ?? 0m) - r) <= 0.02m;

    /// <summary>
    /// Los tramos de la barra, cada uno con su parte de lo presentado. En la estimación,
    /// lo que aún no se sabe va como un tramo «Lo calcula la liquidación».
    /// </summary>
    public List<TramoLiquidacion> Tramos
    {
        get
        {
            var t = new List<(string Clase, string Rotulo, decimal Monto)>
            {
                ("is-recibe", EsEstimacion ? "Le devolvemos" : "Lo que recibe", Recibe ?? 0m),
                ("is-copago", "Su copago", Copago ?? 0m),
                ("is-deducible", "A su deducible", Deducible ?? 0m),
                ("is-nocubierto", "No cubierto", NoCubierto ?? 0m),
                ("is-servicio", "Copago de servicio", CopagoServicio ?? 0m),
            };
            var sabido = t.Sum(x => x.Monto);
            if (EsEstimacion && Presentado - sabido > 0.009m)
                t.Add(("is-porcalcular", "Lo calcula la liquidación", Presentado - sabido));
            var total = t.Sum(x => x.Monto);
            if (total <= 0) return new List<TramoLiquidacion>();
            return t.Where(x => x.Monto > 0)
                    .Select(x => new TramoLiquidacion(x.Clase, x.Rotulo, x.Monto, Math.Round(x.Monto / total * 100m, 2)))
                    .ToList();
        }
    }

    /// <summary>La liquidación REAL, desde las líneas que devuelve la consulta del chat.</summary>
    public static LiquidacionClienteVm? DesdeLiquidacion(IReadOnlyList<ConsultasDirectasPortal.LineaLiquidada> filas)
    {
        if (filas.Count == 0) return null;
        // Un sobre puede tener varios reclamos (uno por persona o por alcance): se suman las cabeceras.
        var cabeceras = filas.GroupBy(f => f.Reclamo).Select(g => g.First()).ToList();
        var h = cabeceras[0];
        decimal Suma(Func<ConsultasDirectasPortal.LineaLiquidada, decimal> f) => cabeceras.Sum(f);
        var cubiertoMenosDed = Suma(x => x.TotalCubierto) - Suma(x => x.TotalDeducible);
        return new LiquidacionClienteVm
        {
            EsEstimacion   = false,
            NumeroSobre    = h.NumeroSobre,
            NumeroReclamo  = cabeceras.Count == 1 ? h.Reclamo : null,
            Estado         = h.Estado,
            FechaPago      = cabeceras.Select(x => x.FechaPago).Where(x => x != null).Max(),
            Presentado     = Suma(x => x.TotalPresentado),
            NoCubierto     = Suma(x => x.TotalNoCubierto),
            Deducible      = Suma(x => x.TotalDeducible),
            Copago         = Suma(x => x.TotalCopago),
            PorcentajeCopago = cubiertoMenosDed > 0 ? Math.Round(100m * Suma(x => x.TotalCopago) / cubiertoMenosDed, 1) : null,
            CopagoServicio = Suma(x => x.CopagoDeServicio),
            Recibe         = Suma(x => x.TotalARecibir),
            Lineas = filas.Select(f => new LineaLiquidacionVm
            {
                Factura = f.Factura, Concepto = f.Concepto, Presentado = f.Presentado, Cubierto = f.Cubierto,
                NoCubierto = f.NoCubierto, Copago = f.Copago, Reembolsado = f.Pagado
            }).ToList(),
            Motivos = filas.Where(f => f.NoCubierto > 0 && !string.IsNullOrWhiteSpace(f.MotivoNoCubierto))
                           .GroupBy(f => (f.Concepto ?? "Gasto") + "|" + f.MotivoNoCubierto)
                           .Select(g => $"{g.First().Concepto ?? "Gasto"} ($ {g.Sum(x => x.NoCubierto):N2}): {g.First().MotivoNoCubierto}")
                           .ToList()
        };
    }

    /// <summary>
    /// La ESTIMACIÓN, desde la resolución del portal: solo lo que es seguro. Lo no cubierto
    /// por una regla y lo que va al deducible; el copago y el copago de servicio los fija la
    /// liquidación (el arancel puede cambiar lo cubierto).
    /// </summary>
    public static LiquidacionClienteVm? DesdeResolucion(ResolucionClienteVm r)
    {
        if (r.Items.Count == 0 || r.TotalPresentado <= 0) return null;
        var noCubierto = r.Items.Where(i => !i.EsCubierto && !i.PendienteDeRevision).Sum(i => i.ValorPresentado);
        // El deducible se afirma solo si se sabe de TODAS las líneas si van contra él; si de
        // alguna no se sabe (resoluciones de antes de guardarlo), es «lo calcula la liquidación».
        var deducible = r.Deducible is { YaCubierto: not null, LineasSinDato: 0 } d ? d.VaAlDeducible : (decimal?)null;
        return new LiquidacionClienteVm
        {
            EsEstimacion = true,
            Presentado   = r.TotalPresentado,
            NoCubierto   = noCubierto,
            Deducible    = deducible,
            Copago       = r.TodoAlDeducible ? 0m : null,
            Recibe       = r.TodoAlDeducible || (noCubierto >= r.TotalPresentado) ? 0m : null,
            Motivos      = r.Items.Where(i => !i.EsCubierto && !i.PendienteDeRevision)
                                  .Select(i => $"{i.Descripcion} ($ {i.ValorPresentado:N2}): {(string.IsNullOrWhiteSpace(i.PorQueEnCristiano) ? "no entra en este reembolso" : i.PorQueEnCristiano)}")
                                  .ToList()
        };
    }
}

/// <summary>Esa misma factura ya se presentó en una solicitud del App.</summary>
public sealed class PresentacionPreviaVm
{
    public string NumeroSobre { get; init; } = string.Empty;
    public string? Estado { get; init; }
    public string? Fecha { get; init; }
    public decimal? Valor { get; init; }

    /// <summary>True = es la misma factura (por su clave). False = solo coincide el valor.</summary>
    public bool Exacta { get; init; }

    /// <summary>La liquidación real de esa solicitud, si ya se liquidó.</summary>
    public LiquidacionClienteVm? Liquidacion { get; init; }
}
