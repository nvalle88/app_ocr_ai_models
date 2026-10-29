using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// La declaración de salud de un contrato y su visación, de las tablas (el ticket de visación de Zendesk, con la declaración en
// PDF de los contratos anteriores, lo lee VisacionZendeskService). Las dos están en salud34 y se buscan por contrato (región +
// producto + número):
//   · Saludsa.FormularioPreexistencias.* — el formulario que llena el cliente al suscribir o incluir a un beneficiario
//     (desde jul-2025; medido el 23-oct-2026: 47.887 formularios, en 89–93 % de los IND nuevos desde jun-2026). Una fila por
//     pregunta y beneficiario; lo declarado es Seleccionado = 1, con CIE-10, lado y observaciones.
//   · bdd_Salud_Consultas.dbo.YuPersonas / YuHallazgos — la visación automática (api-armonix, proceso Yunity): si se mandó a
//     visar, por qué (venta nueva, continuidad, edad…) y los hallazgos que agregó de reclamos anteriores. Repite filas: manda
//     la última de cada persona.
// Los contratos de antes del formulario no tienen nada aquí: lo que declararon está en Cl07 como «Declarada».
// =============================================================================

public sealed class DeclaracionContrato
{
    public List<FormularioDeclaracion> Formularios { get; set; } = new();
    public List<VisacionPersona> Visaciones { get; set; } = new();
    public bool TieneFormulario => Formularios.Count > 0;

    /// <summary>Lo que declaró la persona en el formulario más reciente donde aparece (null si no aparece en ninguno).</summary>
    public (FormularioDeclaracion Formulario, BeneficiarioDeclarado Beneficiario)? DeLaPersona(int? persona)
    {
        if (persona is not int p) return null;
        foreach (var f in Formularios.OrderByDescending(f => f.Fecha))
            if (f.Beneficiarios.FirstOrDefault(b => b.Persona == p) is { } b) return (f, b);
        return null;
    }

    public VisacionPersona? VisacionDe(int? persona) => persona is int p ? Visaciones.FirstOrDefault(v => v.Persona == p) : null;
}

public sealed class FormularioDeclaracion
{
    public int Id { get; set; }
    /// <summary>SUSCRIPCION | INCLUSION_BENEFICIARIO.</summary>
    public string Tipo { get; set; } = "";
    public DateTime Fecha { get; set; }
    public string? Plan { get; set; }
    public List<BeneficiarioDeclarado> Beneficiarios { get; set; } = new();
}

public sealed class BeneficiarioDeclarado
{
    public int Persona { get; set; }
    public string? Parentesco { get; set; }
    /// <summary>Solo lo que marcó («Sí»). Vacío = respondió «No» a todo.</summary>
    public List<ItemDeclarado> Items { get; set; } = new();
}

public sealed class ItemDeclarado
{
    /// <summary>PREEXISTENCIA | EXAMEN_CLINICO_IMAGEN | ENFERMEDAD | DISCAPACIDAD | SINTOMA | MEDICACION.</summary>
    public string Pregunta { get; set; } = "";
    public string? Cie10 { get; set; }
    public string? Descripcion { get; set; }
    /// <summary>DER | IZQ | BIL (normalizado como en las preexistencias); null sin lado.</summary>
    public string? Lado { get; set; }
    public string? Observaciones { get; set; }
    public decimal? Discapacidad { get; set; }
    /// <summary>Cuelga de otra respuesta (una complicación, el diagnóstico de una medicación).</summary>
    public bool Derivado { get; set; }
}

public sealed class VisacionPersona
{
    public int Persona { get; set; }
    public bool Visar { get; set; }
    /// <summary>VS00 no se visa · VS01 XPR · VS02 venta nueva por formulario · VS03 edad 60 o más · VS04 discapacidad (Registro
    /// Civil) · VS05 continuidad por formulario · VS06 continuidad por cambio de producto.</summary>
    public string? Codigo { get; set; }
    public string? Motivo { get; set; }
    public DateTime? Fecha { get; set; }
    public List<HallazgoVisacion> Hallazgos { get; set; } = new();
}

public sealed class HallazgoVisacion
{
    /// <summary>HZ01 hospitalario · HZ02 ambulatorio por procedimiento · HZ03 ambulatorio por beneficio · HZ04 diagnóstico primario
    /// · HZ05 psiquiatría · HZ06 terapias ortopédicas.</summary>
    public string? Codigo { get; set; }
    public string? Motivo { get; set; }
    public string? Cie10 { get; set; }
}

public sealed class DeclaracionSaludService
{
    private readonly IConfiguration _config;
    private readonly ILogger<DeclaracionSaludService> _log;
    private readonly IMemoryCache? _cache;
    public static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);

    public DeclaracionSaludService(IConfiguration config, ILogger<DeclaracionSaludService> log, IMemoryCache? cache = null)
    {
        _config = config; _log = log; _cache = cache;
    }

    /// <summary>La declaración y la visación del contrato. Null si no hay cadenas configuradas. Lo leído se guarda media hora
    /// (la pantalla, el dictamen, el chat y la carta lo piden); <paramref name="forzar"/> vuelve a consultar.</summary>
    public async Task<DeclaracionContrato?> DelContratoAsync(string? region, string? producto, int contrato, CancellationToken ct, bool forzar = false)
    {
        var csForm = _config.GetConnectionString("SaludsaCreditoFarmacia");   // salud34, base Saludsa
        var csVisa = _config.GetConnectionString("SaludConsultas");           // salud34, base bdd_Salud_Consultas
        if (string.IsNullOrWhiteSpace(region) || string.IsNullOrWhiteSpace(producto) || contrato <= 0
            || string.IsNullOrWhiteSpace(csForm) || string.IsNullOrWhiteSpace(csVisa)) return null;
        var clave = $"decl:v1:{region.Trim().ToUpperInvariant()}|{producto.Trim().ToUpperInvariant()}|{contrato}";
        if (!forzar && _cache != null && _cache.TryGetValue(clave, out DeclaracionContrato? guardada) && guardada != null) return guardada;

        // Dos bases, dos conexiones: van a la vez.
        var formularios = LeerFormulariosAsync(csForm, region.Trim(), producto.Trim(), contrato, ct);
        var visaciones = LeerVisacionesAsync(csVisa, region.Trim(), producto.Trim(), contrato, ct);
        await Task.WhenAll(formularios, visaciones);
        var d = new DeclaracionContrato { Formularios = formularios.Result, Visaciones = visaciones.Result };
        _cache?.Set(clave, d, Vigencia);
        return d;
    }

    private static async Task<List<FormularioDeclaracion>> LeerFormulariosAsync(string cs, string region, string producto, int contrato, CancellationToken ct)
    {
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            @"SELECT f.Id, f.TipoFormulario, f.FechaRegistro, f.CodigoPlan, b.NumeroPersonaBeneficiario, b.Parentesco,
                     e.Id, e.CodigoDeclaracion, e.CodigoDiagnostico, e.DescripcionDiagnostico, e.Lateralidad, e.Observaciones,
                     e.PorcentajeDiscapacidad, e.IdDeclaracionReferencia
              FROM FormularioPreexistencias.FormularioPreexistencias f WITH (NOLOCK)
              JOIN FormularioPreexistencias.DeclaracionBeneficiario b WITH (NOLOCK) ON b.IdFormularioPreexistencias = f.Id
              LEFT JOIN FormularioPreexistencias.DeclaracionEnfermedades e WITH (NOLOCK) ON e.IdDeclaracionBeneficiario = b.Id AND e.Seleccionado = 1
              WHERE f.Region = @reg AND f.CodigoProducto = @prod AND f.ContratoNumero = @c AND f.Estado = '1'
              ORDER BY f.FechaRegistro, b.NumeroPersonaBeneficiario, ISNULL(e.IdDeclaracionReferencia, e.Id), e.Id", cn) { CommandTimeout = 20 };
        // VARCHAR e INT, como las columnas (un NVARCHAR anula el índice por ContratoNumero).
        cmd.Parameters.Add(new SqlParameter("@reg", System.Data.SqlDbType.VarChar, 50) { Value = region });
        cmd.Parameters.Add(new SqlParameter("@prod", System.Data.SqlDbType.VarChar, 50) { Value = producto });
        cmd.Parameters.Add(new SqlParameter("@c", System.Data.SqlDbType.Int) { Value = contrato });
        var res = new List<FormularioDeclaracion>();
        static string? Txt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim() is { Length: > 0 } s ? s : null;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var idForm = Convert.ToInt32(rd.GetValue(0));
            var f = res.FirstOrDefault(x => x.Id == idForm);
            if (f == null)
            {
                f = new FormularioDeclaracion { Id = idForm, Tipo = Txt(rd, 1) ?? "", Fecha = Convert.ToDateTime(rd.GetValue(2)), Plan = Txt(rd, 3) };
                res.Add(f);
            }
            var persona = rd.IsDBNull(4) ? 0 : Convert.ToInt32(rd.GetValue(4));
            var b = f.Beneficiarios.FirstOrDefault(x => x.Persona == persona);
            if (b == null) { b = new BeneficiarioDeclarado { Persona = persona, Parentesco = Txt(rd, 5) }; f.Beneficiarios.Add(b); }
            if (rd.IsDBNull(6)) continue;   // respondió «No» a todo
            b.Items.Add(new ItemDeclarado
            {
                Pregunta = Txt(rd, 7) ?? "",
                Cie10 = Txt(rd, 8),
                Descripcion = Txt(rd, 9),
                Lado = ReglasPreexistencias.NormalizarLado(Txt(rd, 10)),
                Observaciones = Txt(rd, 11),
                Discapacidad = rd.IsDBNull(12) ? null : Convert.ToDecimal(rd.GetValue(12)),
                Derivado = !rd.IsDBNull(13),
            });
        }
        return res;
    }

    private static async Task<List<VisacionPersona>> LeerVisacionesAsync(string cs, string region, string producto, int contrato, CancellationToken ct)
    {
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            @"SELECT p.PersonaNumero, p.Visar, p.CodigoMotivoVisacion, p.MotivoVisacion, p.FechaCreacion,
                     h.CodigoHallazgo, h.MotivoHallazgo, h.CodigoDiagnostico
              FROM (SELECT Id, PersonaNumero, Visar, CodigoMotivoVisacion, MotivoVisacion, FechaCreacion,
                           ROW_NUMBER() OVER (PARTITION BY PersonaNumero ORDER BY FechaCreacion DESC, Id DESC) AS rn
                    FROM dbo.YuPersonas WITH (NOLOCK)
                    WHERE Region = @reg AND CodigoProducto = @prod AND ContratoNumero = @c) p
              LEFT JOIN dbo.YuHallazgos h WITH (NOLOCK) ON h.YuPersonaId = p.Id
              WHERE p.rn = 1
              ORDER BY p.PersonaNumero", cn) { CommandTimeout = 20 };
        cmd.Parameters.Add(new SqlParameter("@reg", System.Data.SqlDbType.VarChar, 50) { Value = region });
        cmd.Parameters.Add(new SqlParameter("@prod", System.Data.SqlDbType.VarChar, 10) { Value = producto });
        cmd.Parameters.Add(new SqlParameter("@c", System.Data.SqlDbType.BigInt) { Value = (long)contrato });
        var res = new List<VisacionPersona>();
        static string? Txt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim() is { Length: > 0 } s ? s : null;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var persona = Convert.ToInt32(rd.GetValue(0));
            var v = res.FirstOrDefault(x => x.Persona == persona);
            if (v == null)
            {
                v = new VisacionPersona
                {
                    Persona = persona, Visar = !rd.IsDBNull(1) && Convert.ToBoolean(rd.GetValue(1)), Codigo = Txt(rd, 2), Motivo = Txt(rd, 3),
                    Fecha = rd.IsDBNull(4) ? null : Convert.ToDateTime(rd.GetValue(4)),
                };
                res.Add(v);
            }
            if (Txt(rd, 5) is string cod)
                v.Hallazgos.Add(new HallazgoVisacion { Codigo = cod, Motivo = Txt(rd, 6), Cie10 = Txt(rd, 7) });
        }
        return res;
    }

    // ── Cómo se dice (pantalla y modelo) ────────────────────────────────────

    public static string NombrePregunta(string? pregunta) => (pregunta ?? "").Trim().ToUpperInvariant() switch
    {
        "PREEXISTENCIA" => "Enfermedad diagnosticada antes del contrato",
        "EXAMEN_CLINICO_IMAGEN" => "Examen clínico o de imagen con hallazgo (3 meses)",
        "ENFERMEDAD" => "Operado u hospitalizado",
        "DISCAPACIDAD" => "Discapacidad",
        "SINTOMA" => "Síntoma",
        "MEDICACION" => "Medicación",
        _ => "Otra respuesta"
    };

    public static string NombreTipo(string? tipo) => (tipo ?? "").Trim().ToUpperInvariant() switch
    {
        "SUSCRIPCION" => "Suscripción",
        "INCLUSION_BENEFICIARIO" => "Inclusión de beneficiario",
        "INCLUSION_INTRAUTERINA" => "Inclusión intrauterina",
        _ => string.IsNullOrWhiteSpace(tipo) ? "Formulario" : tipo.Trim()
    };

    /// <summary>«Visar venta nueva por formulario prexistencias» → «Se mandó a visar: venta nueva por formulario de preexistencias».</summary>
    public static string TextoVisacion(VisacionPersona v)
    {
        if (!v.Visar || v.Codigo == "VS00") return "No se mandó a visar";
        var m = (v.Motivo ?? "").Trim();
        if (m.StartsWith("Visar ", StringComparison.OrdinalIgnoreCase)) m = m[6..];
        m = m.Replace("prexistencias", "preexistencias", StringComparison.OrdinalIgnoreCase).Replace("formulario preexistencias", "formulario de preexistencias", StringComparison.OrdinalIgnoreCase);
        return m.Length == 0 ? "Se mandó a visar" : "Se mandó a visar: " + m;
    }

    /// <summary>«E66 Obesidad (lado derecho)» o la descripción sola si no hay código.</summary>
    public static string TextoItem(ItemDeclarado i)
    {
        var sb = new StringBuilder();
        if (i.Cie10 != null) sb.Append(i.Cie10.ToUpperInvariant());
        if (i.Descripcion != null) sb.Append(sb.Length > 0 ? " " : "").Append(Capital(i.Descripcion));
        if (sb.Length == 0) sb.Append("sin código");
        if (ReglasPreexistencias.NombreLado(i.Lado) is string lado) sb.Append($" ({lado})");
        if (i.Discapacidad is decimal pd && pd > 0) sb.Append($" · {pd:0.#} % de discapacidad");
        return sb.ToString();
    }

    public const string NombreChip = "Formulario de visaciones";

    /// <summary>
    /// El chip del formulario de visaciones: de las tablas si el paciente está en ellas; si no, de la declaración en PDF del
    /// ticket de visación (formulario viejo); si el ticket no se pudo leer, su fecha. Null si no hay nada: no se dice nada.
    /// </summary>
    public static (string Texto, string Tono)? ChipVisaciones(DeclaracionContrato? tablas, int? paciente, VistaDeclaracion? vistaPdf, DateTime? ticket)
    {
        if (tablas is { TieneFormulario: true } && tablas.DeLaPersona(paciente) != null) return Chip(tablas, paciente);
        if (vistaPdf != null)
        {
            var cuando = vistaPdf.Fecha is DateTime d ? " · " + F(d) : "";
            if (!vistaPdf.PacienteEncontrado) return ($"{NombreChip}: el paciente no está en la declaración{cuando}", "warn");
            var n = vistaPdf.PacienteSi;
            if (n == 0 && vistaPdf.PacienteEnBlanco) return ($"{NombreChip}: detalle en blanco{cuando}", "muted");
            return (n == 0 ? $"{NombreChip}: no declaró nada{cuando}" : $"{NombreChip}: declaró en {n} pregunta{(n == 1 ? "" : "s")}{cuando}", "muted");
        }
        if (tablas is { TieneFormulario: true }) return Chip(tablas, paciente);
        return ticket is DateTime t ? ($"{NombreChip}: del {F(t)}", "muted") : null;
    }

    /// <summary>El texto del chip cuando el contrato tiene el formulario en las tablas: lo que declaró el paciente y si se mandó a visar.</summary>
    public static (string Texto, string Tono) Chip(DeclaracionContrato d, int? paciente)
    {
        if (d.DeLaPersona(paciente) is not { } dp)
            return ($"{NombreChip}: el paciente no está en el formulario", "warn");
        var items = dp.Beneficiario.Items.Where(i => !i.Derivado).ToList();
        var codigos = items.Select(i => i.Cie10?.ToUpperInvariant()).Where(c => c != null).Distinct().ToList();
        var lo = items.Count == 0 ? "no declaró nada"
               : codigos.Count > 0 ? $"declaró {string.Join(", ", codigos.Take(4))}{(codigos.Count > 4 ? "…" : "")}{(items.Count > codigos.Count ? " y más" : "")}"
               : $"declaró {items.Count} sin código";
        var v = d.VisacionDe(paciente);
        var visa = v == null ? "" : !v.Visar || v.Codigo == "VS00" ? " · no se mandó a visar" : " · visado";
        var hallazgos = v?.Hallazgos.Count ?? 0;
        return ($"{NombreChip}: {lo}{visa}{(hallazgos > 0 ? $" · {hallazgos} hallazgo{(hallazgos == 1 ? "" : "s")}" : "")}", "muted");
    }

    /// <summary>
    /// La declaración de las tablas para el modelo (dictamen, chat, carta): lo del paciente y su visación. Null si el contrato no
    /// tiene el formulario en las tablas: entonces no se dice nada (la declaración puede venir del ticket de Zendesk).
    /// </summary>
    public static string? TextoParaModelo(DeclaracionContrato? d, int? paciente)
    {
        if (d is not { TieneFormulario: true }) return null;
        var sb = new StringBuilder();
        if (d.DeLaPersona(paciente) is not { } dp)
        {
            sb.AppendLine("- El paciente NO aparece en el formulario de preexistencias del contrato (puede haberse incluido antes del formulario digital): no afirmes qué declaró.");
        }
        else
        {
            var f = dp.Formulario;
            sb.AppendLine($"- Formulario de {NombreTipo(f.Tipo).ToLowerInvariant()} del {F(f.Fecha)}{(f.Plan != null ? $" (plan {f.Plan})" : "")}; el paciente es {dp.Beneficiario.Parentesco?.ToLowerInvariant() ?? "beneficiario"}.");
            if (dp.Beneficiario.Items.Count == 0)
                sb.AppendLine("- El paciente respondió «No» a todas las preguntas: NO declaró ninguna enfermedad, examen, operación, discapacidad ni medicación.");
            else
            {
                sb.AppendLine("- Lo que DECLARÓ el paciente (lo que no está aquí, no lo declaró):");
                foreach (var i in dp.Beneficiario.Items)
                    sb.AppendLine($"  · {NombrePregunta(i.Pregunta)}: {TextoItem(i)}{(i.Observaciones != null ? $" — observación: «{i.Observaciones}»" : "")}{(i.Derivado ? " (ligado a la respuesta anterior)" : "")}");
            }
        }
        if (d.VisacionDe(paciente) is { } v)
        {
            sb.AppendLine($"- Visación: {TextoVisacion(v)}{(v.Fecha is DateTime fv ? $" ({F(fv)})" : "")}.");
            foreach (var h in v.Hallazgos)
                sb.AppendLine($"  · Hallazgo de la visación (de reclamos anteriores): {h.Cie10 ?? "sin código"} — {h.Motivo ?? h.Codigo}.");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// El ticket de visación de Zendesk para el modelo: qué es, si se concluyó, la declaración leída del PDF (si es el
    /// formulario viejo) y lo que escribió quien visó. <paramref name="vista"/>: la declaración del PDF, ya con el paciente.
    /// </summary>
    public static string TextoZendeskParaModelo(TicketVisacionLeido t, VistaDeclaracion? vista, string? deOtroContrato = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- Ticket de visación de Zendesk del {F(t.Creado)} ({t.Tipo.ToLowerInvariant()}){(t.Concluida ? $"; visación concluida{(t.ConcluidaEl is DateTime c ? $" el {F(c)}" : "")}" : "")}.");
        if (deOtroContrato != null)
            sb.AppendLine($"- OJO: este ticket es de {deOtroContrato}, no del contrato del caso: es lo que el paciente declaró ahí, no prueba lo que declaró en este contrato (pero lo que declaró ahí sí lo sabía).");
        if (vista != null)
        {
            sb.AppendLine("- Declaración de salud firmada por el cliente (PDF del ticket):");
            foreach (var l in vista.TextoParaModelo().Split('\n')) sb.AppendLine("  " + l.TrimEnd('\r'));
        }
        else if (t.Documentos.Any(d => d.Forma == "nuevo"))
            sb.AppendLine("- Su PDF es el formulario digital: lo declarado es lo de las tablas.");
        var sinLeer = t.Documentos.Count(d => d.Forma is "escaneado" or "no_leido");
        if (vista == null && sinLeer > 0)
            sb.AppendLine($"- Trae {sinLeer} documento{(sinLeer == 1 ? "" : "s")} que no se pudo leer (escaneado): no afirmes qué declaró; si importa, pregúntale al auditor.");
        foreach (var n in t.Notas.TakeLast(3))
            sb.AppendLine($"- Escribió {(n.Autor is { Length: > 0 } a ? a : "quien visó")} ({F(n.Cuando)}): «{(n.Texto.Length > 400 ? n.Texto[..400] + "…" : n.Texto).Replace('\n', ' ')}»");
        return sb.ToString().TrimEnd();
    }

    public static string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string Capital(string s)
    {
        var t = s.Trim().ToLower(CultureInfo.GetCultureInfo("es-EC"));
        return t.Length == 0 ? t : char.ToUpper(t[0], CultureInfo.GetCultureInfo("es-EC")) + t[1..];
    }
}
