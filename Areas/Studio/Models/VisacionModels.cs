using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Afiliado;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>
/// Una declaración de salud que el paciente firmó en OTRO contrato (hallada por su cédula en Zendesk), para su tarjeta gris
/// debajo de la del contrato del caso.
/// </summary>
public sealed class OtraDeclaracion
{
    public TicketVisacionLeido Ticket { get; init; } = default!;
    /// <summary>La declaración leída del PDF, con el paciente primero; null si no se pudo leer (escaneada) o el ticket no la trae.</summary>
    public VistaDeclaracion? Vista { get; init; }
    /// <summary>Cuándo se firmó (la fecha del ticket de visación).</summary>
    public DateTime Fecha { get; init; }
    /// <summary>El número de contrato que dice el ticket; null si no lo dice.</summary>
    public int? Numero { get; init; }
    /// <summary>El contrato como se dice en Operaciones: «IND STAR15-70 v27 4057638» (o «contrato 4057638» si Armonix no lo trae).</summary>
    public string Contrato { get; set; } = "";
    /// <summary>Cómo se relaciona con el del caso: «contrato anterior», «contrato anterior · como cónyuge»…</summary>
    public string? Relacion { get; set; }
    /// <summary>La relación con sus fechas: «La firmó al entrar a ese contrato; de ahí pasó al del caso el 06/03/2023.»</summary>
    public string? Frase { get; set; }
    /// <summary>Lo que dice del paciente: «Declaró en 2 preguntas», «Dejó el detalle en blanco»…</summary>
    public string Titular { get; init; } = "";
    /// <summary>Los «sí» del paciente, cada uno con si la declaración del contrato del caso no lo dice.</summary>
    public List<(FilaVista Fila, bool LaDelCasoNoLoDice)> Si { get; init; } = new();
    public bool DiceAlgoNuevo => Si.Any(s => s.LaDelCasoNoLoDice);
}

/// <summary>
/// El formulario de visaciones del caso, listo para el chip y su cajón. Arriba, siempre, la declaración del CONTRATO DEL CASO
/// (de las tablas si el paciente está en ellas; si no, del PDF de su ticket de visación), o el aviso de que ese contrato no
/// tiene. Debajo, por fecha de firma, las que el paciente firmó en OTROS contratos (por su cédula, en Zendesk).
/// </summary>
public sealed class VisacionVM
{
    public Guid CaseCode { get; set; }
    /// <summary>«IND 4063007».</summary>
    public string Contrato { get; set; } = "";
    /// <summary>El contrato del caso con su plan: «IND ESEN-S v33 4063007» (del recorrido del paciente en Armonix).</summary>
    public string? DetalleCaso { get; set; }
    public (string Texto, string Tono) Chip { get; set; }
    /// <summary>Lo que dice el chip al pasar el mouse (null: el de siempre).</summary>
    public string? ChipTitulo { get; set; }
    /// <summary>La declaración del contrato del caso.</summary>
    public VistaDeclaracion? Vista { get; set; }
    /// <summary>El ticket de Zendesk de la declaración del caso (o el más reciente del contrato): sus documentos y notas.</summary>
    public TicketVisacionLeido? Ticket { get; set; }
    /// <summary>Los demás tickets de visación del contrato del caso (casi nunca hay: 4 de 102 contratos).</summary>
    public List<TicketVisacionLeido> OtrosTickets { get; set; } = new();
    /// <summary>La visación del paciente en las tablas (YuPersonas), si la hay.</summary>
    public VisacionPersona? VisacionPaciente { get; set; }
    /// <summary>La visación de cada persona del contrato en las tablas (para su tarjeta).</summary>
    public List<VisacionPersona> Visaciones { get; set; } = new();
    /// <summary>Zendesk no respondió por el contrato (lo de las tablas se muestra igual).</summary>
    public bool ZendeskNoRespondio { get; set; }
    /// <summary>El contrato del caso no tiene declaración: ni formulario en las tablas ni ticket de visación.</summary>
    public bool CasoSinDeclaracion { get; set; }
    /// <summary>Las declaraciones del paciente en otros contratos, de la más nueva a la más vieja.</summary>
    public List<OtraDeclaracion> Otras { get; set; } = new();
    /// <summary>Cuántas hay en otros contratos (se leen las más nuevas: <see cref="VisacionZendeskService.MaxOtrosContratos"/>).</summary>
    public int OtrasTotal { get; set; }
    /// <summary>No se pudo buscar por la cédula del paciente (Zendesk no respondió).</summary>
    public bool OtrasNoRespondio { get; set; }
    /// <summary>No hay nada: ni en el contrato del caso ni en otros contratos del paciente.</summary>
    public bool NoEncontrado { get; set; }

    /// <summary>Hay algo que mirar: el paciente no está en la del caso, la familia declaró y él no, el contrato del caso no tiene
    /// declaración o una de otro contrato dice algo que la del caso no.</summary>
    public bool HayAviso => Vista != null && (!Vista.PacienteEncontrado || (Vista.PacienteSi == 0 && Vista.AlguienDeclaro))
                            || CasoSinDeclaracion || Otras.Any(o => o.DiceAlgoNuevo);

    /// <param name="zendesk">Los tickets de visación del CONTRATO DEL CASO (null si Zendesk no respondió).</param>
    /// <param name="otras">Los tickets del paciente en OTROS contratos, por su cédula, ya leídos (null si Zendesk no respondió).</param>
    /// <param name="otrasTotal">Cuántos hay en otros contratos (pueden ser más que los leídos).</param>
    /// <param name="nombres">Los beneficiarios del contrato en Armonix por número de persona: las tablas no traen nombres.</param>
    /// <returns>Null si no se puede decir nada: el contrato del caso no tiene declaración y no se pudo buscar en otros contratos.</returns>
    public static VisacionVM? Armar(Guid caseCode, string contrato, DeclaracionContrato? tablas, int? paciente, string? nombrePaciente,
                                    List<TicketVisacionLeido>? zendesk, List<TicketVisacionLeido>? otras, int otrasTotal = -1,
                                    IReadOnlyDictionary<int, string>? nombres = null)
    {
        var tickets = zendesk ?? new List<TicketVisacionLeido>();
        var vm = new VisacionVM
        {
            CaseCode = caseCode, Contrato = contrato, ZendeskNoRespondio = zendesk == null, OtrasNoRespondio = otras == null,
            VisacionPaciente = tablas?.VisacionDe(paciente), Visaciones = tablas?.Visaciones ?? new(),
        };

        // ── La del contrato del caso ──
        VistaDeclaracion? vistaPdf = null;
        if (tablas?.DeLaPersona(paciente) is { } dp)
        {
            vm.Vista = VistaDeclaracion.DesdeTablas(dp.Formulario, paciente, nombres);
            vm.Ticket = tickets.FirstOrDefault();
        }
        else if (tickets.FirstOrDefault(t => t.Declaracion is { Vacia: false }) is { } conPdf)
        {
            vm.Vista = vistaPdf = VistaDeclaracion.DesdePdf(conPdf.Declaracion!, conPdf.Creado, nombrePaciente);
            vm.Ticket = conPdf;
        }
        else if (tablas is { TieneFormulario: true } && tablas.Formularios.OrderByDescending(f => f.Fecha).First() is { } f)
        {
            vm.Vista = VistaDeclaracion.DesdeTablas(f, paciente, nombres);   // el paciente no está: la pantalla lo dice
            vm.Ticket = tickets.FirstOrDefault();
        }
        else vm.Ticket = tickets.FirstOrDefault();
        vm.OtrosTickets = tickets.Where(t => t != vm.Ticket).ToList();
        vm.CasoSinDeclaracion = vm.Vista == null && vm.Ticket == null;

        // ── Las de otros contratos, de la más nueva a la más vieja ──
        var yaDelCaso = tickets.Select(t => t.Ticket).ToHashSet();
        foreach (var o in (otras ?? new()).Where(o => !yaDelCaso.Contains(o.Ticket)))
        {
            var vo = o.Declaracion is { Vacia: false } d ? VistaDeclaracion.DesdePdf(d, o.Creado, nombrePaciente) : null;
            var si = vo is { PacienteEncontrado: true } ? vo.ConClase(0, ClaseRespuesta.Si) : new List<FilaVista>();
            vm.Otras.Add(new OtraDeclaracion
            {
                Ticket = o, Vista = vo, Fecha = vo?.Fecha ?? o.Creado,
                Numero = int.TryParse(o.ContratoDelTicket, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
                Contrato = string.IsNullOrWhiteSpace(o.ContratoDelTicket) ? "ticket sin número de contrato" : $"contrato {o.ContratoDelTicket}",
                Titular = TitularDe(vo, o),
                Si = si.Select(fila => (fila, !LaDelCasoLoDice(vm.Vista, fila))).ToList(),
            });
        }
        vm.Otras = vm.Otras.OrderByDescending(o => o.Fecha).ToList();
        vm.OtrasTotal = Math.Max(otrasTotal, vm.Otras.Count);

        // ── El chip ──
        if (vm.CasoSinDeclaracion)
        {
            // Si una fuente no respondió no se sabe si el contrato del caso tiene declaración, ni si hay en otros: no se dice.
            if (otras == null || zendesk == null || tablas == null) return null;
            if (vm.Otras.Count == 0)
            {
                // Se buscó en todo y no hay: se dice en un chip apagado (el auditor sabe que se buscó), sin cajón.
                vm.NoEncontrado = true;
                vm.Chip = ($"{DeclaracionSaludService.NombreChip}: no se encontró la visación ni en Armonix ni en Zendesk", "muted");
                return vm;
            }
            var k = vm.OtrasTotal;
            vm.Chip = ($"{DeclaracionSaludService.NombreChip}: el contrato del caso no tiene · {k} en otro{(k == 1 ? "" : "s")} contrato{(k == 1 ? "" : "s")}, {(k == 1 ? "del" : "la última del")} {DeclaracionSaludService.F(vm.Otras[0].Fecha)}", "warn");
            vm.ChipTitulo = "El contrato del caso no tiene declaración de salud: se muestran las que el paciente firmó en otros contratos";
            return vm;
        }
        var chip = DeclaracionSaludService.ChipVisaciones(tablas, paciente, vistaPdf, vm.Ticket?.Creado)
                   ?? ($"{DeclaracionSaludService.NombreChip}: del contrato del caso", "muted");
        if (vm.Otras.Count > 0)
        {
            var k = vm.OtrasTotal;
            var nueva = vm.Otras.Any(o => o.DiceAlgoNuevo);
            chip = (chip.Texto + $" · y {k} en otro{(k == 1 ? "" : "s")} contrato{(k == 1 ? "" : "s")}", nueva ? "warn" : chip.Tono);
            if (nueva) vm.ChipTitulo = "Una declaración de otro contrato dice algo que la del contrato del caso no dice";
        }
        vm.Chip = chip;
        return vm;
    }

    /// <summary>Lo que dice una declaración de otro contrato sobre el paciente, para su titular.</summary>
    private static string TitularDe(VistaDeclaracion? v, TicketVisacionLeido t)
    {
        if (v == null) return t.Tipo == "Visación" ? "La declaración está en el documento" : t.Tipo;
        if (!v.PacienteEncontrado) return "El paciente no está en esta declaración";
        if (v.PacienteSi > 0) return $"Declaró en {v.PacienteSi} pregunta{(v.PacienteSi == 1 ? "" : "s")}";
        return v.PacienteEnBlanco ? "Dejó el detalle en blanco" : "No declaró nada";
    }

    // Palabras de una declaración que no dicen qué enfermedad es: no cuentan para saber si dos declaraciones dicen lo mismo.
    private static readonly HashSet<string> Relleno = new(StringComparer.Ordinal)
    {
        "desde", "hasta", "tiene", "tenia", "tuvo", "hace", "meses", "anos", "dias", "semanas", "diario", "diaria", "diarios", "diarias",
        "control", "controles", "tratamiento", "tratamientos", "medicacion", "medicamento", "medicamentos", "actualmente", "actual",
        "paciente", "titular", "conyuge", "esposa", "esposo", "otros", "otras", "ninguno", "ninguna", "sobre", "segun", "porque",
        "cuando", "durante", "aproximadamente", "fecha", "tomando", "toma", "realizada", "realizado", "presenta", "presento",
        "diagnostico", "diagnosticado", "diagnosticada", "cirugia", "operacion", "operado", "operada", "enfermedad", "enfermedades",
    };

    /// <summary>
    /// Si la declaración del contrato del caso ya dice lo de este «sí» de otro contrato: el paciente declaró ahí algo con una
    /// palabra en común (sin acentos; «tiroides» ~ «hipotiroidismo» por sus 5 primeras letras). Si el «sí» no trae detalle,
    /// basta un «sí» en la misma pregunta. Sin declaración del caso (o sin el paciente en ella), no lo dice.
    /// </summary>
    public static bool LaDelCasoLoDice(VistaDeclaracion? caso, FilaVista otra)
    {
        if (caso is not { PacienteEncontrado: true }) return false;
        var siCaso = caso.ConClase(0, ClaseRespuesta.Si);
        if (siCaso.Count == 0) return false;
        var palabras = Palabras(otra.Celdas.Count > 0 ? otra.Celdas[0].Detalle : null);
        if (palabras.Count == 0) return siCaso.Any(s => string.Equals(s.Corta, otra.Corta, StringComparison.OrdinalIgnoreCase));
        var delCaso = siCaso.SelectMany(s => Palabras(s.Celdas[0].Detalle)).ToList();
        return palabras.Any(a => delCaso.Any(b => b.Contains(a[..5], StringComparison.Ordinal) || a.Contains(b[..5], StringComparison.Ordinal)));
    }

    private static List<string> Palabras(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return new();
        var sinAcentos = new string(texto.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        return Regex.Split(sinAcentos, @"[^a-z]+", RegexOptions.None, TimeSpan.FromSeconds(1))
            .Where(w => w.Length >= 5 && !Relleno.Contains(w)).Distinct().ToList();
    }

    /// <summary>Un contrato de salud del paciente (de su recorrido en Armonix): para decir cómo se relaciona con el del caso.</summary>
    /// <param name="Papel">Null si es el titular; si no, su parentesco («cónyuge», «hijo»).</param>
    public sealed record ContratoDelPaciente(int Numero, string Detalle, DateTime Desde, DateTime? Hasta, bool EsDelCaso, string? Papel = null);

    /// <summary>
    /// Cada declaración de otro contrato con su contrato completo y cómo se relaciona con el del caso, con fechas: anterior (y si
    /// pasó de uno al otro sin interrupción), al mismo tiempo o posterior; y como qué estaba ahí si no era el titular.
    /// </summary>
    public void Relacionar(IReadOnlyList<ContratoDelPaciente> contratos)
    {
        string F(DateTime d) => DeclaracionSaludService.F(d);
        var caso = contratos.FirstOrDefault(c => c.EsDelCaso);
        if (caso != null) DetalleCaso = caso.Detalle;
        foreach (var o in Otras)
        {
            if (o.Numero is not int n)
            {
                o.Contrato = "Ticket sin número de contrato";
                o.Relacion = "el ticket no dice su contrato";
                o.Frase = "Se encontró por la cédula del paciente.";
                continue;
            }
            var c = contratos.FirstOrDefault(x => x.Numero == n);
            o.Contrato = c?.Detalle ?? $"contrato {n}";
            if (c == null) { o.Relacion = "otro contrato"; o.Frase = "Armonix no lo tiene entre los contratos del paciente."; continue; }
            var papel = c.Papel is { Length: > 0 } p ? $" · como {p}" : "";
            if (caso == null) { o.Relacion = "otro contrato" + papel; continue; }
            var alEntrar = o.Fecha >= c.Desde.AddDays(-60) && o.Fecha <= c.Desde.AddDays(90);
            if (c.Desde < caso.Desde && c.Hasta is DateTime h && h <= caso.Desde.AddDays(31))
            {
                var seguido = Math.Abs((caso.Desde - h).TotalDays) <= 1;
                o.Relacion = "contrato anterior" + papel;
                o.Frase = (alEntrar, seguido) switch
                {
                    (true, true) => $"La firmó al entrar a ese contrato; de ahí pasó al del caso el {F(caso.Desde)}.",
                    (true, false) => $"La firmó al entrar a ese contrato. Salió el {F(h)} y entró al del caso el {F(caso.Desde)}.",
                    (false, true) => $"De ese contrato pasó al del caso el {F(caso.Desde)}.",
                    _ => $"Salió de ese contrato el {F(h)} y entró al del caso el {F(caso.Desde)}.",
                };
            }
            else if (c.Desde > caso.Desde)
            {
                o.Relacion = "contrato posterior" + papel;
                o.Frase = $"Entró a ese contrato el {F(c.Desde)}, después que al del caso.";
            }
            else
            {
                o.Relacion = "al mismo tiempo que el del caso" + papel;
                o.Frase = "Tuvo ese contrato al mismo tiempo que el del caso.";
            }
        }
    }

    /// <summary>Producto, plan y número, como se dicen en Operaciones: «IND ESEN-S v33 4063007».</summary>
    public static string Describir(string? producto, string numero, string? plan, int? version)
    {
        var partes = new List<string>();
        if (!string.IsNullOrWhiteSpace(producto)) partes.Add(producto.Trim());
        if (!string.IsNullOrWhiteSpace(plan)) partes.Add($"{plan.Trim()}{(version is int v ? $" v{v}" : "")}");
        partes.Add(numero);
        return string.Join(" ", partes);
    }
}
