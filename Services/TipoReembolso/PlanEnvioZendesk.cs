using System.Globalization;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Qué pasa con cada sobre cuando una persona manda el tipo a Zendesk a mano. UNA sola regla: la usan la vista previa
// (lo que se le muestra a la persona antes de confirmar) y el anotado (lo que de verdad se manda), así lo que se ve es
// lo que pasa.
//
//   · En LOTE (los marcados o todos los de un filtro de una corrida) van solo los que no se han enviado: lo que ya está
//     en la cola o se canceló se salta, y lo que Zendesk ya tiene no se toca.
//   · Uno por uno (desde el sobre o «Volver a enviar» en Envíos a Zendesk) también reemplaza lo que esté en la cola.
//   · Si el ticket ya tiene OTRO tipo, se sobrescribe solo si la persona lo deja marcado; en la vista previa se lista
//     uno por uno.
//   · Volver atrás vuelve a poner lo que tenía el ticket antes de que Nexus lo cambiara (o lo deja sin tipo, si así
//     estaba). Solo el último envío escrito de cada sobre.
// =============================================================================

public enum CasoEnvio
{
    /// <summary>Zendesk no tiene tipo: se pone.</summary>
    Va,
    /// <summary>Zendesk tiene otro tipo: se cambia si la persona lo deja marcado.</summary>
    Sobrescribe,
    /// <summary>Zendesk ya tiene ese tipo: no se toca.</summary>
    YaTiene,
    /// <summary>En lote: ya hay un envío en la cola para ese sobre.</summary>
    EnCola,
    /// <summary>En lote: alguien canceló el envío de ese mismo tipo.</summary>
    Cancelado,
    /// <summary>Nexus no decidió y nadie lo revisó.</summary>
    ParaRevision,
    /// <summary>Sin ticket, ticket cerrado, no está en Zendesk o (al volver atrás) no hay nada que deshacer.</summary>
    NoSePuede,
}

/// <summary>Un envío anterior del sobre, lo justo para decidir.</summary>
public sealed record EnvioPrevio(long Id, string Estado, string? Categoria, string? ValorZendesk, string? ValorAntes, string Origen,
                                 DateTime Actualizado, DateTime? Escrito);

/// <summary>Un sobre listo para decidir: qué hay que poner y lo último que se sabe de su ticket.</summary>
public sealed class CandidatoEnvio
{
    public string NumeroSobre { get; init; } = "";
    public long? Ticket { get; set; }
    /// <summary>Lo que hay que poner (código): lo que dijo la persona que lo revisó o, si nadie, lo que decidió Nexus.
    /// Al volver atrás, el tipo que había antes (null = sin tipo).</summary>
    public string? Categoria { get; set; }
    /// <summary>El valor del campo que hay que poner, tal cual (al volver atrás puede no ser ningún tipo de Nexus).</summary>
    public string? Valor { get; set; }
    /// <summary>Quién lo revisó; null = lo decidió Nexus.</summary>
    public string? RevisadoPor { get; set; }
    public long? EvaluacionId { get; set; }
    public long? RevisionId { get; set; }
    public string? Producto { get; set; }

    /// <summary>Lo que tiene el campo en Zendesk, según lo último que se sabe (null = sin tipo).</summary>
    public string? ZendeskValor { get; set; }
    /// <summary>Su código, si es un tipo de Nexus.</summary>
    public string? ZendeskCategoria { get; set; }
    /// <summary>Cuándo se supo (UTC) y de dónde: ahora, corrida, evaluación o envío.</summary>
    public DateTime? ZendeskVisto { get; set; }
    public string? ZendeskFuente { get; set; }
    public bool Cerrado { get; set; }
    public bool NoEstaEnZendesk { get; set; }
    /// <summary>Estado del ticket tal cual lo da Zendesk (closed, solved…), cuándo se supo (UTC) y de dónde: ahora o corrida.</summary>
    public string? EstadoTicket { get; set; }
    public DateTime? EstadoVisto { get; set; }
    public string? EstadoFuente { get; set; }
    /// <summary>Última modificación del ticket en Zendesk (UTC), si se leyó ahora.</summary>
    public DateTime? TicketModificado { get; set; }
    /// <summary>De la última corrida que trajo el ticket: a nombre de quién está y qué agente lo tiene.</summary>
    public string? Beneficiario { get; set; }
    public string? Agente { get; set; }

    public EnvioPrevio? Abierto { get; set; }
    public EnvioPrevio? Ultimo { get; set; }
    /// <summary>Al volver atrás: el envío que se deshace.</summary>
    public EnvioPrevio? Deshace { get; set; }
    /// <summary>Al volver atrás: hay un envío escrito después de este.</summary>
    public bool HayOtroDespues { get; set; }
}

public sealed record LineaPlan(CandidatoEnvio C, CasoEnvio Caso, string Que)
{
    public bool SeManda => Caso is CasoEnvio.Va or CasoEnvio.Sobrescribe;
}

public static class PlanEnvioZendesk
{
    /// <summary>Cuántos tickets se leen de Zendesk en el momento para la vista previa (de a 100 por pedido).</summary>
    public const int LeerAhoraHasta = 300;

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");
    private static string Fecha(DateTime utc) => HoraEcuador.DeUtc(utc).ToString("dd/MM/yyyy HH:mm", Es);

    public static bool Vacio(string? v) => string.IsNullOrWhiteSpace(v);

    /// <summary>Dos valores del campo son el mismo tipo: iguales sin tildes ni mayúsculas, o del mismo código.</summary>
    public static bool Igual(string? a, string? b, Func<string?, string?> codigo)
    {
        if (Vacio(a) || Vacio(b)) return Vacio(a) && Vacio(b);
        if (EscrituraZendeskTipo.N(a) == EscrituraZendeskTipo.N(b)) return true;
        var ca = codigo(a);
        return ca != null && ca == codigo(b);
    }

    /// <summary>Enviar o volver a enviar: qué pasa con este sobre.</summary>
    public static LineaPlan Decidir(CandidatoEnvio c, bool enLote, Func<string?, string> nombre)
    {
        string Tipo(string? cod) => "«" + nombre(cod) + "»";
        string EnZd() => c.ZendeskCategoria != null ? Tipo(c.ZendeskCategoria) : "«" + c.ZendeskValor + "»";

        if (c.Ticket is null) return new(c, CasoEnvio.NoSePuede, "El sobre no tiene ticket de Zendesk.");
        if (c.NoEstaEnZendesk) return new(c, CasoEnvio.NoSePuede, "El ticket no está en Zendesk.");
        if (c.Cerrado) return new(c, CasoEnvio.NoSePuede, "El ticket está cerrado: Zendesk no deja cambiarlo.");
        if (c.Categoria is null) return new(c, CasoEnvio.ParaRevision, "Nexus no decidió el tipo y nadie lo revisó.");
        if (Vacio(c.Valor)) return new(c, CasoEnvio.NoSePuede, $"El tipo {Tipo(c.Categoria)} no tiene su valor de Zendesk: revisarlo en Tipos de reembolso.");
        if (enLote && c.Abierto is { } ab)
            return new(c, CasoEnvio.EnCola, $"Ya está en la cola para poner {Tipo(ab.Categoria)} (desde el {Fecha(ab.Actualizado)}).");
        if (c.ZendeskCategoria == c.Categoria && !Vacio(c.ZendeskValor))
            return new(c, CasoEnvio.YaTiene, $"Zendesk ya tiene {Tipo(c.Categoria)}"
                + (c.Ultimo is { Estado: EstadoEnvio.Escrito, Escrito: DateTime w } u && u.Categoria == c.Categoria ? $": lo puso Nexus el {Fecha(w)}." : "."));
        if (enLote && c.Ultimo is { Estado: EstadoEnvio.Cancelado } can && can.Categoria == c.Categoria)
            return new(c, CasoEnvio.Cancelado, $"Se canceló el envío de {Tipo(c.Categoria)} el {Fecha(can.Actualizado)}.");

        var cola = !enLote && c.Abierto != null ? " Reemplaza el envío que estaba en la cola." : "";
        if (Vacio(c.ZendeskValor))
            return new(c, CasoEnvio.Va, $"Sin tipo en Zendesk: se pone {Tipo(c.Categoria)}.{cola}");
        var deNexus = c.Ultimo is { Estado: EstadoEnvio.Escrito, Escrito: DateTime e } ul && ul.Categoria == c.ZendeskCategoria
            ? $" (lo puso Nexus el {Fecha(e)})" : "";
        return new(c, CasoEnvio.Sobrescribe, $"En Zendesk tiene {EnZd()}{deNexus}: se cambia por {Tipo(c.Categoria)}.{cola}");
    }

    /// <summary>Volver atrás: qué pasa con este envío escrito.</summary>
    public static LineaPlan DecidirDeshacer(CandidatoEnvio c, Func<string?, string> nombre, Func<string?, string?> codigo)
    {
        string Como(string? valor) => Vacio(valor) ? "sin tipo" : "«" + (codigo(valor) is string cod ? nombre(cod) : valor) + "»";
        var d = c.Deshace;
        if (d is null || d.Estado != EstadoEnvio.Escrito) return new(c, CasoEnvio.NoSePuede, "Ese envío no se escribió en Zendesk: no hay nada que deshacer.");
        if (c.Ticket is null) return new(c, CasoEnvio.NoSePuede, "El sobre no tiene ticket de Zendesk.");
        if (c.HayOtroDespues) return new(c, CasoEnvio.NoSePuede, "Después se escribió otro envío en ese ticket: se deshace el último.");
        if (c.NoEstaEnZendesk) return new(c, CasoEnvio.NoSePuede, "El ticket no está en Zendesk.");
        if (c.Cerrado) return new(c, CasoEnvio.NoSePuede, "El ticket está cerrado: Zendesk no deja cambiarlo.");
        if (c.Abierto != null) return new(c, CasoEnvio.EnCola, "Hay otro envío en la cola para ese sobre.");
        // Lo que se sabe ahora del ticket: si ya volvió a lo de antes, nada que hacer; si alguien lo cambió, no se toca.
        if (c.ZendeskFuente == "ahora")
        {
            if (Igual(c.ZendeskValor, c.Valor, codigo)) return new(c, CasoEnvio.YaTiene, $"Ya está {Como(c.Valor)}, como antes de Nexus.");
            if (!Igual(c.ZendeskValor, d.ValorZendesk, codigo))
                return new(c, CasoEnvio.NoSePuede, $"Después de Nexus alguien lo cambió a {Como(c.ZendeskValor)}: no se deshace.");
        }
        var w = d.Escrito is DateTime e ? $" el {Fecha(e)}" : "";
        return new(c, CasoEnvio.Va, Vacio(c.Valor)
            ? $"Nexus puso {Como(d.ValorZendesk)}{w}; antes no tenía tipo: queda sin tipo."
            : $"Nexus puso {Como(d.ValorZendesk)}{w}; vuelve a {Como(c.Valor)}.");
    }

    /// <summary>
    /// Antes de escribir lo que pidió una persona: ¿lo que tiene ahora el ticket es lo que vio al confirmar? Null = se
    /// escribe; si no, el motivo para no escribir. Con el ticket vacío siempre se escribe.
    /// </summary>
    public static string? PuedeEscribir(string? actual, string? visto, bool sobrescribir, bool deshacer,
                                        Func<string?, string?> codigo, Func<string?, string> nombre)
    {
        if (Vacio(actual) && !deshacer) return null;
        if (sobrescribir && Igual(actual, visto, codigo)) return null;
        string Como(string? v) => Vacio(v) ? "sin tipo" : "«" + nombre(codigo(v) ?? v) + "»";
        if (deshacer) return $"Después de Nexus alguien lo cambió a {Como(actual)}: no se deshace.";
        return Vacio(visto)
            ? $"Cuando se confirmó el ticket no tenía tipo; ahora tiene {Como(actual)}. No se cambia sin volver a confirmarlo."
            : $"Cuando se confirmó tenía {Como(visto)}; ahora tiene {Como(actual)}. No se cambia sin volver a confirmarlo.";
    }

    /// <summary>Lo último que se sabe del campo en el ticket: de varias lecturas, la más reciente.</summary>
    public static void Saber(CandidatoEnvio c, string? valor, string? categoria, DateTime cuando, string fuente)
    {
        if (c.ZendeskVisto is DateTime ya && ya > cuando) return;
        c.ZendeskValor = Vacio(valor) ? null : valor; c.ZendeskCategoria = Vacio(valor) ? null : categoria;
        c.ZendeskVisto = cuando; c.ZendeskFuente = fuente;
    }

    /// <summary>
    /// Lo último que se sabe del estado del ticket. Un ticket cerrado no se reabre en Zendesk: basta una lectura que lo
    /// diga para darlo por cerrado.
    /// </summary>
    public static void SaberEstado(CandidatoEnvio c, string? estado, DateTime cuando, string fuente)
    {
        if (EnviosZendeskTipo.EsCerrado(estado)) c.Cerrado = true;
        if (Vacio(estado) || c.EstadoVisto is DateTime ya && ya > cuando) return;
        c.EstadoTicket = estado; c.EstadoVisto = cuando; c.EstadoFuente = fuente;
    }

    /// <summary>
    /// Qué se manda y cómo, en pocas letras: la vista previa la envía al confirmar y se compara con el plan rehecho. Si
    /// difiere (otro proceso anotó o mandó algo, o el ticket cambió), se vuelve a mostrar la lista.
    /// </summary>
    public static string Huella(IEnumerable<LineaPlan> plan)
    {
        var s = string.Join(",", plan.Where(l => l.SeManda).Select(l => $"{l.C.NumeroSobre}:{(int)l.Caso}").OrderBy(x => x, StringComparer.Ordinal));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];
    }

    /// <summary>Cuánto tarda en mandarse, al ritmo de envíos por minuto.</summary>
    public static string Duracion(int envios, int porMinuto)
    {
        var min = (int)Math.Ceiling(envios / (double)Math.Max(1, porMinuto));
        if (min <= 1) return "menos de un minuto";
        if (min < 60) return $"unos {min} minutos";
        var h = min / 60; var m = min % 60;
        return $"unas {h} h{(m > 0 ? $" {m} min" : "")}";
    }
}
