using app_ocr_ai_models.Services.Afiliado;

namespace app_ocr_ai_models.Areas.Studio.Models;

/// <summary>
/// El formulario de visaciones del caso, listo para el chip y su panel: la declaración que se muestra (de las tablas si el
/// paciente está en ellas; si no, del PDF del ticket de visación), el ticket del que salen los documentos y la nota de quien
/// visó, y la visación de las tablas.
/// </summary>
public sealed class VisacionVM
{
    public Guid CaseCode { get; set; }
    public string Contrato { get; set; } = "";
    public (string Texto, string Tono) Chip { get; set; }
    public VistaDeclaracion? Vista { get; set; }
    /// <summary>El ticket de Zendesk de la declaración (o el más reciente): sus documentos y notas.</summary>
    public TicketVisacionLeido? Ticket { get; set; }
    /// <summary>Los demás tickets de visación del contrato (casi nunca hay: 4 de 102 contratos).</summary>
    public List<TicketVisacionLeido> OtrosTickets { get; set; } = new();
    /// <summary>La visación del paciente en las tablas (YuPersonas), si la hay.</summary>
    public VisacionPersona? VisacionPaciente { get; set; }
    /// <summary>La visación de cada persona del contrato en las tablas (para su tarjeta).</summary>
    public List<VisacionPersona> Visaciones { get; set; } = new();
    /// <summary>Zendesk no respondió (lo de las tablas se muestra igual).</summary>
    public bool ZendeskNoRespondio { get; set; }

    /// <param name="nombres">Los beneficiarios del contrato en Armonix por número de persona: las tablas no traen nombres.</param>
    public static VisacionVM? Armar(Guid caseCode, string contrato, DeclaracionContrato? tablas, int? paciente, string? nombrePaciente,
                                    List<TicketVisacionLeido>? zendesk, IReadOnlyDictionary<int, string>? nombres = null)
    {
        var tickets = zendesk ?? new List<TicketVisacionLeido>();
        var vm = new VisacionVM
        {
            CaseCode = caseCode, Contrato = contrato, ZendeskNoRespondio = zendesk == null,
            VisacionPaciente = tablas?.VisacionDe(paciente), Visaciones = tablas?.Visaciones ?? new(),
        };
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
        var chip = DeclaracionSaludService.ChipVisaciones(tablas, paciente, vistaPdf, vm.Ticket?.Creado);
        if (chip == null) return null;
        vm.Chip = chip.Value;
        return vm;
    }
}
