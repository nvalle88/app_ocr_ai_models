using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Sobres;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// El crédito de farmacia del paciente (esquema CreditoFarmacia de salud34, base Saludsa) frente al sobre del caso: cada crédito
// despachado con su número, su factura, sus diagnósticos, sus medicinas y quién pagó cuánto; cada negativa con sus
// diagnósticos y su motivo por medicina; y lo que coincide con las facturas del sobre, buscado de cuatro maneras porque
// ninguna sola alcanza:
//   1. la misma factura (clave de acceso o número): el crédito ya la pagó;
//   2. una factura de la misma farmacia (RUC de la clave) a ±3 días de un despacho del crédito;
//   3. el mismo medicamento (principio activo o marca) despachado por el crédito entre 90 días antes y 15 después;
//   4. el mismo medicamento negado por el crédito en esa ventana, con su motivo, sea cual sea.
//
// LOS VALORES NO SE INVENTAN AQUÍ: es el método que ya usa DeveloperAI.
//   · Por línea, la fórmula de CADA cadena (tools/_formula_credito_farmacia.py → valores_linea, que copia
//     ObtenerValorSaludExcel de api-prestador): el precio de la línea, lo que paga Saludsa y lo que pone el paciente.
//   · Por crédito (el cruce farmacia-reembolso, _scratch/cruce-doble-canal/cruce_v2.py → montos): lo que cubre Saludsa es
//     CFConciliacionCredito.ValorTotalRegistrado y, si aún no hay cuadre, la regla de cada cadena; lo que pagó el paciente,
//     también por cadena (en Farmaenlace «ValorCopago» es un PORCENTAJE).
//   · CFSolicitud.TotalFactura y ValorCopago están en 0: los montos reales son los del JSON del ingreso (CFIngreso).
//   · Veris, Farmacias 911 y Farmaciamia facturan al paciente solo lo que él paga; las demás facturan a Saludsa el total.
// El crédito es el INGRESO (CFIngreso), no la cobertura aprobada: una cobertura caduca a las 2 h y puede no usarse nunca.
// Medido sep-oct 2026 (302 casos): 2 con la misma factura. Solo lee, sin bloquear (READ UNCOMMITTED).
// =============================================================================

/// <summary>Un diagnóstico CIE-10 con su nombre.</summary>
public sealed record DiagnosticoCredito(string Codigo, string? Nombre)
{
    public override string ToString() => Nombre is { Length: > 0 } n ? $"{Codigo} · {n}" : Codigo;
}

/// <summary>Una ida a la farmacia con el crédito: el despacho (con su factura y quién pagó qué), o la negativa (los reintentos iguales, juntos).</summary>
public sealed class CompraCredito
{
    /// <summary>«s123» (cobertura despachada) o «r456» (negativa): el ancla del cajón.</summary>
    public string Clave { get; init; } = "";
    public DateTime Fecha { get; init; }
    public string Farmacia { get; init; } = "";
    public int Convenio { get; init; }
    /// <summary>Despachada · Anulada por la farmacia · Negada.</summary>
    public string Estado { get; init; } = "";
    /// <summary>Crédito N° = CFIngreso.Id: el despacho, lo que la farmacia le cobra a Saludsa.</summary>
    public int? IdCredito { get; init; }
    /// <summary>Cobertura N° = CFSolicitud.Id: la autorización (la farmacia la llama «código de cobertura»).</summary>
    public int? IdCobertura { get; init; }
    /// <summary>Negativa N° = CFSolicitudRechazo.Id.</summary>
    public int? IdNegativa { get; init; }
    /// <summary>La negativa fue de toda la solicitud (no solo de algunas medicinas).</summary>
    public bool NegativaTotal { get; init; }
    public string? Sucursal { get; init; }
    public string? Ciudad { get; init; }
    /// <summary>El paciente a quien se dio el crédito (o se le negó), como lo guarda el crédito: nombre y documento.</summary>
    public string? Paciente { get; init; }
    public string? DocumentoPaciente { get; init; }
    /// <summary>
    /// El cliente que registró la farmacia en el crédito (Factura.NombreCliente/IdCliente del JSON): el paciente o quien compró
    /// por él. ⚠ NO es a nombre de quién salió la factura electrónica: en Difare, Fybeca y Farmaenlace el JSON dice el paciente
    /// y la factura real sale a nombre de Saludsa (medido en el cruce farmacia-reembolso de 2026: Difare 446 de 468).
    /// </summary>
    public string? ClienteFarmacia { get; init; }
    public string? DocumentoClienteFarmacia { get; init; }
    public string? Factura { get; init; }
    public string? ClaveAcceso { get; init; }
    public DateTime? FechaFactura { get; init; }
    /// <summary>Veris, Farmacias 911 y Farmaciamia facturan al paciente solo lo que él paga; las demás, a Saludsa el total.</summary>
    public bool FacturaNeta { get; init; }
    public string? Plan { get; init; }
    public int? Contrato { get; init; }
    public string? Medico { get; init; }
    public string? Especialidad { get; init; }
    public string? Receta { get; init; }
    public bool TratamientoContinuo { get; init; }
    public List<DiagnosticoCredito> Diagnosticos { get; init; } = new();
    /// <summary>El total de la factura que informó la farmacia.</summary>
    public decimal? Total { get; init; }
    /// <summary>Lo que paga Saludsa por el crédito.</summary>
    public decimal? Cubierto { get; init; }
    /// <summary>true: lo registrado en el cuadre con la farmacia; false: calculado con la regla de la cadena (aún sin cuadre).</summary>
    public bool CubiertoConciliado { get; init; }
    /// <summary>Lo que pagó el paciente en la farmacia (copago; en Veris, 911 y Farmaciamia incluye lo que no era del crédito).</summary>
    public decimal? Copago { get; init; }
    /// <summary>Lo que el paciente abonó a su deducible en esa compra (CFDetalleDeducible).</summary>
    public decimal? AbonoDeducible { get; init; }
    /// <summary>El estado del cuadre con la farmacia, con nombre de negocio.</summary>
    public string? Conciliacion { get; init; }
    public bool ConciliacionConProblema { get; init; }
    public DateTime? FechaAnulacion { get; init; }
    public string? MotivoAnulacion { get; init; }
    public int Intentos { get; set; } = 1;
    public List<MedicinaCredito> Medicinas { get; init; } = new();
    public bool Despachada => Estado == EstadoDespachada;
    public bool TieneNegadas => Medicinas.Any(m => m.Negada);
    /// <summary>
    /// Lo que dice el portal del crédito (web-credito-farmacia, «Negativas»): Aprobación total, Rechazo parcial o Rechazo total.
    /// Es independiente de la venta: un rechazo parcial puede terminar en venta (de lo aprobado) o no.
    /// </summary>
    public string Aprobacion => Estado == EstadoNegada ? (NegativaTotal || IdCobertura == null ? RechazoTotal : RechazoParcial)
                              : TieneNegadas ? RechazoParcial : AprobacionTotal;
    public const string AprobacionTotal = "Aprobación total", RechazoParcial = "Rechazo parcial", RechazoTotal = "Rechazo total";
    /// <summary>El reclamo de Armonix con que Saludsa le pagó este crédito a la farmacia, si ya se liquidó.</summary>
    public PagoFarmacia? Pago { get; set; }
    /// <summary>Terminó en venta (aunque después la farmacia la anulara).</summary>
    public bool ConVenta => Estado is EstadoDespachada or EstadoAnulada;
    /// <summary>
    /// Si esta solicitud no se vendió pero la misma farmacia vendió alguna de sus medicinas en los 3 días siguientes con otro crédito
    /// (el reintento habitual: pide la cobertura, no la usa y vende con otra): ese crédito.
    /// </summary>
    public int? VendidaEnCredito { get; set; }
    public string? VendidaEnClave { get; set; }
    /// <summary>
    /// En una venta: las coberturas aprobadas del todo que la farmacia pidió antes para lo mismo y no usó (sus números y cuántas,
    /// contando los intentos iguales). No son tarjetas aparte: son el camino a esta venta.
    /// </summary>
    public List<int> CoberturasPrevias { get; } = new();
    public int IntentosPrevios { get; set; }
    /// <summary>Lo que el paciente pagó por productos que no eran del crédito, en la misma factura.</summary>
    public decimal FueraDelCredito => Medicinas.Where(m => m.Despachada && !m.EnCredito).Sum(m => m.Paciente ?? 0);
    public const string EstadoDespachada = "Despachada";
    public const string EstadoAnulada = "Anulada por la farmacia";
    public const string EstadoNegada = "Negada";
    /// <summary>Cobertura con rechazo parcial que la farmacia no llegó a vender: lo aprobado quedó sin usar.</summary>
    public const string EstadoSinVenta = "Sin venta";
}

/// <summary>
/// Una medicina del crédito. Despachada: <see cref="Valor"/> es el precio de la línea y <see cref="Saludsa"/> y
/// <see cref="Paciente"/> lo que pagó cada uno. Negada: <see cref="Valor"/> es lo que informó la farmacia (por unidad si
/// <see cref="UnidadValor"/> lo dice) y el motivo va con nombre de negocio.
/// </summary>
public sealed record MedicinaCredito(string Producto, string? PrincipioActivo, int? Cantidad, decimal? Valor, bool Despachada,
                                     string? Motivo = null, string? Mensaje = null, bool DeCobertura = false)
{
    /// <summary>El porcentaje de cobertura del plan.</summary>
    public decimal? Cobertura { get; init; }
    public decimal? Saludsa { get; init; }
    public decimal? Paciente { get; init; }
    /// <summary>false: el producto vino en la misma factura pero no era del crédito (lo pagó entero el paciente).</summary>
    public bool EnCredito { get; init; } = true;
    /// <summary>Los CIE-10 que aprobaron ESTA medicina (no todos los del paciente).</summary>
    public IReadOnlyList<string> Diagnosticos { get; init; } = Array.Empty<string>();
    /// <summary>«c/u» cuando la cadena informa el valor de una unidad y no el de la línea.</summary>
    public string? UnidadValor { get; init; }
    /// <summary>Aprobada y luego quitada por la farmacia antes del despacho: no es una negativa.</summary>
    public bool Anulada { get; init; }
    /// <summary>Aprobada por el crédito en una cobertura que no llegó a venta: no se pagó, pero tampoco es una negativa.</summary>
    public bool AprobadaSinVenta { get; init; }
    /// <summary>Negada por el crédito (no aplica), con su motivo.</summary>
    public bool Negada => !Despachada && !Anulada && !AprobadaSinVenta;
    /// <summary>El código del producto en la farmacia (el que manda la cadena).</summary>
    public string? CodigoFarmacia { get; init; }
    /// <summary>
    /// Cómo la llama la farmacia: lo que mandó o, si mandó vacío o «Prestación NNNN» (Veris), su catálogo de productos o el nombre
    /// que la misma farmacia puso a ese código en otra venta del paciente.
    /// </summary>
    public string? DescripcionFarmacia { get; init; }
    /// <summary>Lo que la farmacia envió tal cual, aunque no sea un nombre («Prestación 3211»): se muestra cuando no hay otro.</summary>
    public string? DescripcionEnviada { get; init; }
    /// <summary>El código de la medicina en Saludsa (CFMedicina): el del despacho o, si no, el del vademécum de esa cadena.</summary>
    public string? CodigoSaludsa { get; init; }
    /// <summary>Cómo la llama Saludsa (CFMedicina.Descripcion) para ese código.</summary>
    public string? DescripcionSaludsa { get; init; }
    /// <summary>Ni la farmacia mandó el nombre ni está en el vademécum ni en su catálogo: se identifica por su código.</summary>
    public bool SinNombre => Producto == CreditoFarmaciaService.SinNombre;

    /// <summary>
    /// El nombre que se muestra, UNO solo: el de Saludsa (la referencia del vademécum); si Saludsa no la tiene, el de la farmacia;
    /// si ninguno, el que se dedujo (el principio activo de una negativa por diagnóstico). null: no hay descripción en ninguna parte.
    /// </summary>
    public string? Nombre => DescripcionSaludsa ?? DescripcionFarmacia
                             ?? (SinNombre || Producto.StartsWith("Prestaci", StringComparison.OrdinalIgnoreCase) ? null : Producto);

    /// <summary>
    /// Cómo la llama la farmacia (como sale en su factura), solo si NO es lo mismo que el nombre de Saludsa: el catálogo de
    /// Saludsa copia el texto de la farmacia en muchos casos (Difare: 2.426 de 6.552) y repetirlo es ruido.
    /// </summary>
    public string? NombreEnFarmacia => DescripcionSaludsa != null && DescripcionFarmacia != null
                                       && !CreditoFarmaciaService.MismoNombre(DescripcionSaludsa, DescripcionFarmacia) ? DescripcionFarmacia : null;
}

/// <summary>
/// Cómo le pagó Saludsa el crédito a la farmacia en Armonix: el reclamo que generó la conciliación (Lr02) y su orden de pago
/// (Lr10). Se llega por CFConciliacionDetalle → Mi07CargaMasiva (su clave primaria) → NumeroReclamo.
/// </summary>
public sealed record PagoFarmacia(long Reclamo, int Alcance, DateTime? Liquidado, decimal? MontoPagado, long? OrdenPago, long? Spp,
                                  DateTime? FechaPago, DateTime? Acreditado, DateTime? Anulado);

/// <summary>Una coincidencia con el sobre. Tono «bad» (la misma factura) o «warn».</summary>
public sealed record AlertaCredito(string Manera, string Tono, string Texto, string CompraClave)
{
    /// <summary>«del titular» / «de otro beneficiario del contrato» si el crédito no era del paciente; null si era suyo.</summary>
    public string? AQuien { get; init; }
}

/// <summary>Lo que se muestra en el caso: las compras de 12 meses y lo que coincide con el sobre.</summary>
public sealed class CreditoFarmaciaCaso
{
    public bool Buscado { get; init; }
    public int Meses { get; init; } = CreditoFarmaciaService.Meses;
    public List<CompraCredito> Compras { get; init; } = new();
    public List<AlertaCredito> Alertas { get; init; } = new();
    /// <summary>«clave de compra» y «clave#índice» de cada medicina que coincide con el sobre (no se tocan las compras guardadas).</summary>
    public HashSet<string> Coinciden { get; init; } = new();
    /// <summary>Coberturas aprobadas que la farmacia no llegó a despachar: el crédito no las pagó y no se listan.</summary>
    public int SinDespachar { get; init; }
    /// <summary>Ventas con crédito de OTRAS personas del contrato (titular, otros beneficiarios) revisadas contra el sobre.</summary>
    public int VentasDeOtros { get; init; }
    /// <summary>Los créditos de OTRAS personas del contrato que coinciden con el sobre, con a nombre de quién: el cajón los lista
    /// para que «Ver el crédito N°» lleve a ellos (no están en la lista del paciente).</summary>
    public List<(CompraCredito Compra, string Quien)> DeOtrosQueCoinciden { get; init; } = new();
    /// <summary>Cuántas otras personas del contrato se revisaron (null: no se revisó el contrato).</summary>
    public int? PersonasDeOtros { get; set; }
    public List<DateTime> FechasSobre { get; init; } = new();
    /// <summary>La ventana del cruce: 90 días antes de la primera factura del sobre y 15 después de la última.</summary>
    public DateTime VentanaDesde { get; init; }
    public DateTime VentanaHasta { get; init; }
    public DateTime Leido { get; init; }
    public int Despachos => Compras.Count(c => c.Despachada);
    public int Negativas => Compras.Count(c => c.Aprobacion != CompraCredito.AprobacionTotal);
    public bool MismaFactura => Alertas.Any(a => a.Tono == "bad");
}

/// <summary>Lo que se lee de los documentos del sobre: claves de acceso, el texto entero y el de las hojas que son factura.</summary>
/// <summary>Una línea de una factura del sobre, como la trae el XML del SRI (repositorio de comprobantes).</summary>
public sealed record LineaSobre(string Descripcion, decimal? Cantidad, DateTime Fecha, string Factura);

public sealed class DocumentosSobre
{
    public HashSet<string> Claves { get; } = new();
    public List<(DateTime Fecha, string Ruc, string Numero, string Clave)> Facturas { get; } = new();
    /// <summary>Todo el texto con los espacios juntos (para el número de factura EEE-PPP-SSSSSSSSS).</summary>
    public string Plano { get; set; } = "";
    /// <summary>Las hojas que son factura o nota de venta, normalizadas (sin tildes, mayúsculas, solo letras y números).</summary>
    public string TextoFacturas { get; set; } = " ";
}

public sealed class CreditoFarmaciaService
{
    public const int Meses = 12;
    public static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);
    /// <summary>La ventana del mismo medicamento: de 90 días antes de la primera factura del sobre a 15 después de la última.</summary>
    public const int DiasAntes = 90, DiasDespues = 15, DiasMismaFarmacia = 3;
    /// <summary>
    /// La misma compra cobrada dos veces: la factura del reembolso de 3 días antes a 7 después del despacho del crédito. Medido el
    /// 13-nov-2026 (ene-nov 2026, 69.920 pares crédito × factura de reembolso de la misma persona, con sus líneas): más allá, la
    /// misma medicina aparece igual o más (la recompra del tratamiento del mes), así que no se marca.
    /// </summary>
    public const int DiasCompraAntes = 3, DiasCompraDespues = 7;

    // Convenios (el nombre comercial sale de CFPrestador; estos números solo eligen la fórmula de la cadena).
    public const int Veris = 11715, Farmaenlace = 1273, Difare = 52876, Fybeca = 51493, SanaSana = 5101976, SanaSanaViejo = 1848,
                     Farmacias911 = 58091, Farmaciamia = 61995, Sinaifarm = 4951, Mediglobal = 61486;

    /// <summary>
    /// Cadenas que usan los MISMOS códigos de producto (medido el 6-nov-2026 en el vademécum: el 98-99 % de los códigos que
    /// comparten apunta a la misma medicina de Saludsa). Entre cadenas de distinta familia el mismo número es OTRO producto
    /// (0 % de coincidencia): ahí no se toma prestado el nombre.
    /// </summary>
    private static readonly int[][] Familias = { new[] { Fybeca, SanaSana, SanaSanaViejo }, new[] { Difare, Mediglobal, Farmacias911 } };

    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CreditoFarmaciaService> _log;

    public CreditoFarmaciaService(IConfiguration config, IMemoryCache cache, ILogger<CreditoFarmaciaService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    /// <summary>Encendido salvo «CreditoFarmacia:Habilitado» = false, y si hay cadena «SaludsaCreditoFarmacia».</summary>
    public static bool Habilitado(IConfiguration config) =>
        config.GetValue("CreditoFarmacia:Habilitado", true) && !string.IsNullOrWhiteSpace(config.GetConnectionString("SaludsaCreditoFarmacia"));

    // ── Cuidar a salud34: es la base de producción del crédito (las farmacias escriben ahí todo el día). ──
    //  · Como mucho 2 lecturas del cajón a la vez desde Nexus: si varios auditores abren casos juntos, esperan su turno
    //    (en segundo plano: la página del caso no espera) en vez de sumar lecturas sobre la base.
    //  · Lo leído de un paciente se guarda 30 min; un segundo pedido del mismo paciente usa eso, aunque llegue mientras se lee.
    //  · READ UNCOMMITTED: no toma bloqueos compartidos, no frena a las farmacias. ApplicationIntent=ReadOnly.
    //  · Ninguna consulta recorre una tabla grande entera (medido el 6-nov-2026 con STATISTICS IO, ver los comentarios de cada una).
    private static readonly SemaphoreSlim Turno = new(2, 2);
    private static readonly TimeSpan VigenciaLimites = TimeSpan.FromHours(6);

    /// <summary>
    /// Los créditos y negativas del paciente (12 meses). Con la cédula (la de la ficha del caso) los créditos se buscan por el
    /// índice (farmacia, documento); sin ella, por número de persona. Guardados 30 min; null si la base no respondió (el chip
    /// ofrece «Reintentar»).
    /// </summary>
    public async Task<(List<CompraCredito> Compras, int SinDespachar, DateTime Leido)?> DelPacienteAsync(int numeroPersona, string? cedula, CancellationToken ct, bool forzar = false,
        bool soloVentas = false)
    {
        var cs = _config.GetConnectionString("SaludsaCreditoFarmacia");
        if (string.IsNullOrWhiteSpace(cs) || numeroPersona <= 0) return null;
        // soloVentas (las otras personas del contrato): sin negativas ni pagos en Armonix. Si ya está lo completo, sirve igual.
        var clave = soloVentas ? $"cf:v4v:{numeroPersona}" : $"cf:v4:{numeroPersona}";
        if (soloVentas && _cache.TryGetValue($"cf:v4:{numeroPersona}", out (List<CompraCredito>, int, DateTime) completo) && completo.Item1 != null) return completo;
        if (!forzar && _cache.TryGetValue(clave, out (List<CompraCredito>, int, DateTime) guardado) && guardado.Item1 != null) return guardado;
        var pedido = DateTime.Now;
        await Turno.WaitAsync(ct);
        try
        {
            // Otro pedido del mismo paciente pudo traerlo mientras se esperaba el turno.
            if (_cache.TryGetValue(clave, out (List<CompraCredito>, int, DateTime) ya) && ya.Item1 != null && (!forzar || ya.Item3 >= pedido)) return ya;
            var desde = DateTime.Today.AddMonths(-Meses);
            await using var cn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString);
            await cn.OpenAsync(ct);
            await using (var iso = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED", cn)) await iso.ExecuteNonQueryAsync(ct);
            var lim = await LimitesAsync(cn, desde, ct);
            var ced = SoloDigitos(cedula) is { Length: 10 } c10 ? c10 : null;
            var sol = ced != null
                ? await FilasAsync(cn, SqlSolicitudesPorCedula, ct, ("@ced", ced), ("@conv", lim.Convenios), ("@p", numeroPersona), ("@desde", desde))
                : await FilasAsync(cn, SqlSolicitudes, ct, ("@p", numeroPersona), ("@desde", desde));
            var rec = soloVentas ? new List<Dictionary<string, object?>>()
                    : await FilasAsync(cn, SqlRechazos, ct, ("@idr", lim.IdRechazoDesde), ("@p", numeroPersona), ("@desde", desde));
            foreach (var f in sol.Concat(rec)) f["Farmacia"] = lim.Farmacias.GetValueOrDefault(Entero(f, "NumeroConvenio"));
            var idsSol = string.Join(",", sol.Select(r => Entero(r, "Id")));
            var idsRec = string.Join(",", rec.Select(r => Entero(r, "Id")));
            var vacio = new List<Dictionary<string, object?>>();
            var meds = idsSol.Length == 0 ? vacio : await FilasAsync(cn, SqlMedicinas, ct, ("@ids", idsSol));
            var dx = idsSol.Length == 0 ? vacio : await FilasAsync(cn, SqlDiagnosticos, ct, ("@ids", idsSol));
            var ded = idsSol.Length == 0 ? vacio : await FilasAsync(cn, SqlDeducible, ct, ("@ids", idsSol));
            var medsRec = idsRec.Length == 0 ? vacio : await FilasAsync(cn, SqlMedicinasNegadas, ct, ("@ids", idsRec));
            var dxRec = idsRec.Length == 0 ? vacio : await FilasAsync(cn, SqlDiagnosticosNegativa, ct, ("@dxd", lim.IdDxRechazoDesde), ("@ids", idsRec));
            // El nombre y el código Saludsa de los productos que la cadena manda solo con su código (Fybeca y SANA SANA: vacío;
            // Veris: «Prestación NNNN»), del vademécum y del catálogo de la farmacia. Unas 3 páginas por código (clave primaria).
            var codigos = CodigosParaCatalogo(sol, meds, medsRec);
            var cat = codigos.Length == 0 ? vacio : await FilasAsync(cn, SqlCatalogo, ct, ("@cod", codigos));
            var r = Armar(sol, meds, rec, medsRec, dx, dxRec, ded, cat);
            if (!soloVentas) await PagosAsync(cn, r.Compras, ct);
            var res = (r.Compras, r.SinDespachar, DateTime.Now);
            _cache.Set(clave, res, Vigencia);
            _log.LogInformation("Crédito de farmacia de la persona {Persona}: {Compras} compras en {Ms} ms (incluye la espera del turno).",
                numeroPersona, r.Compras.Count, (int)(DateTime.Now - pedido).TotalMilliseconds);
            return res;
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            _log.LogWarning(e, "No se pudo leer el crédito de farmacia de la persona {Persona}.", numeroPersona);
            return null;
        }
        finally { Turno.Release(); }
    }

    /// <summary>
    /// Lo que sirve para todos los pacientes del día, leído una vez cada 6 h: el nombre de cada farmacia (CFPrestador), sus
    /// convenios, y desde qué Id empiezan los últimos 12 meses en las dos tablas de negativas, que no tienen índice por paciente
    /// ni por fecha. El Id crece con la fecha: se encuentra con unas 20 búsquedas por la clave primaria (unas 650 páginas, en una sola ida a la base), y así
    /// cada paciente lee solo el tramo de 12 meses y no la tabla entera desde 2023.
    /// </summary>
    private async Task<Limites> LimitesAsync(SqlConnection cn, DateTime desde, CancellationToken ct)
    {
        var clave = $"cf:limites:{desde:yyyyMMdd}";
        if (_cache.TryGetValue(clave, out Limites? l) && l != null) return l;
        var farmacias = (await FilasAsync(cn, SqlFarmacias, ct)).GroupBy(f => Entero(f, "NumeroConvenio"))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(f => Entero(f, "Veces")).Select(f => Texto(f, "Nombre")).First() ?? "");
        // Margen de 2 días y de 5.000 Ids: las negativas se graban en segundo plano y pueden llegar un poco desordenadas.
        var idr = await PrimerIdAsync(cn, "CreditoFarmacia.CFSolicitudRechazo", "FechaCreacion", "datetime", desde.AddDays(-2), ct);
        var dxd = await PrimerIdAsync(cn, "CreditoFarmacia.CFDiagnosticoRechazo", "IdSolicitud", "int", Math.Max(0, idr - 5000), ct);
        l = new Limites(idr, Math.Max(0, dxd - 5000), string.Join(",", farmacias.Keys), farmacias);
        _cache.Set(clave, l, VigenciaLimites);
        return l;
    }

    private sealed record Limites(int IdRechazoDesde, int IdDxRechazoDesde, string Convenios, Dictionary<int, string> Farmacias);

    /// <summary>
    /// TODAS las personas del contrato (por su CodigoContrato, nunca por otro número) que usaron el crédito en 12 meses, con su
    /// documento: por el índice (CodigoContrato, NumeroPersona), unas pocas filas. Quien llama verifica que el contrato sea el del
    /// caso antes de usar a los demás. Dentro del turno que cuida a salud34 (2 lecturas a la vez). Guardado 30 min. Vacío si la base
    /// no respondió.
    /// </summary>
    public async Task<List<(int Persona, string? Documento)>> PersonasDelContratoAsync(long codigoContrato, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludsaCreditoFarmacia");
        if (string.IsNullOrWhiteSpace(cs) || codigoContrato <= 0) return new();
        var clave = $"cf:contrato:{codigoContrato}";
        if (_cache.TryGetValue(clave, out List<(int, string?)>? todas) && todas != null) return todas;
        await Turno.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(clave, out todas) && todas != null) return todas;
            await using var cn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString);
            await cn.OpenAsync(ct);
            todas = (await FilasAsync(cn, SqlPersonasDelContrato, ct, ("@cc", codigoContrato), ("@desde", DateTime.Today.AddMonths(-Meses))))
                .Select(f => (Entero(f, "NumeroPersona"), Texto(f, "NumeroDocumento"))).Where(x => x.Item1 > 0).ToList();
            _cache.Set(clave, todas, Vigencia);
            return todas;
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        { _log.LogWarning(e, "No se pudieron leer las personas del contrato en el crédito."); return new(); }
        finally { Turno.Release(); }
    }

    private const string SqlPersonasDelContrato = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT s.NumeroPersona, MAX(s.NumeroDocumento) AS NumeroDocumento
FROM CreditoFarmacia.CFSolicitud s
WHERE s.CodigoContrato = @cc AND s.FechaCreacion >= @desde
GROUP BY s.NumeroPersona";

    /// <summary>
    /// Marca → principio activo, del catálogo del crédito: los nombres de Saludsa (CFMedicina) y los de cada farmacia
    /// (CFPrestador, por su vademécum). Sirve para saber el principio activo de una línea de la factura del sobre que solo trae la
    /// marca («CONCOR TAB» → BISOPROLOL). Unas 36 mil filas, leídas una vez cada 12 h. Vacío si la base no respondió.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> PrincipioPorMarcaAsync(CancellationToken ct)
    {
        const string clave = "cf:principio-por-marca";
        if (_cache.TryGetValue(clave, out Dictionary<string, string>? d) && d != null) return d;
        var cs = _config.GetConnectionString("SaludsaCreditoFarmacia");
        d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cs)) return d;
        try
        {
            await using var cn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString);
            await cn.OpenAsync(ct);
            foreach (var f in await FilasAsync(cn, SqlPrincipioPorMarca, ct))
                if (Marca(Texto(f, "Descripcion")) is string m && Texto(f, "PrincipioActivo") is { Length: > 0 } pa) d.TryAdd(m, pa);
            _cache.Set(clave, d, TimeSpan.FromHours(12));
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        { _log.LogWarning(e, "No se pudo leer el catálogo marca → principio activo del crédito."); }
        return d;
    }

    // Todo el catálogo (6.711 medicinas de Saludsa y unas 29 mil de las farmacias): una lectura cada 12 h, sin filtros por paciente.
    private const string SqlPrincipioPorMarca = @"
SELECT m.Descripcion, m.PrincipioActivo FROM CreditoFarmacia.CFMedicina m
WHERE m.PrincipioActivo IS NOT NULL AND m.PrincipioActivo <> ''
UNION
SELECT p.Descripcion, m.PrincipioActivo
FROM CreditoFarmacia.CFPrestador p
JOIN CreditoFarmacia.CFMedicinaPrestadorVademecum v ON v.NumeroConvenio = p.NumeroConvenio AND v.CodigoMedicinaPrestador = p.CodigoMedicinaPrestador
JOIN CreditoFarmacia.CFMedicina m ON m.CodigoMedicinaSaludsa = v.CodigoMedicinaSaludsa
WHERE p.Descripcion IS NOT NULL AND p.Descripcion <> '' AND m.PrincipioActivo IS NOT NULL AND m.PrincipioActivo <> ''";

    /// <summary>
    /// Cómo le pagó Saludsa cada crédito a la farmacia: la conciliación deja en CFConciliacionDetalle (salud34) la clave de su línea
    /// en Mi07CargaMasiva (Armonix, SQLCORPROD por la cadena «SaludReclamos»), y esa línea dice el reclamo; de ahí, Lr02 (liquidado)
    /// y Lr10 (la orden de pago). Todo por clave primaria o índice: unas 33 páginas por crédito (medido el 6-nov-2026). Si Armonix
    /// no responde, el cajón sale igual, sin el pago.
    /// </summary>
    private async Task PagosAsync(SqlConnection cn, List<CompraCredito> compras, CancellationToken ct)
    {
        var porCredito = compras.Where(c => c.IdCredito is > 0 && c.Conciliacion != null && !c.ConciliacionConProblema)
                                .GroupBy(c => c.IdCredito!.Value).ToDictionary(g => g.Key, g => g.First());
        var cs = _config.GetConnectionString("SaludReclamos");
        if (porCredito.Count == 0 || string.IsNullOrWhiteSpace(cs)) return;
        try
        {
            var llaves = await FilasAsync(cn, SqlLlavesArmonix, ct, ("@ids", string.Join(",", porCredito.Keys.Take(300))));
            if (llaves.Count == 0) return;
            var json = JsonSerializer.Serialize(llaves.Select(l => new object[]
            {
                Entero(l, "IdCredito"), Dinero(l, "CargaMigracionVeris") ?? 0, Entero(l, "SecuencialCargaVeris"),
                Entero(l, "SecuencialRegistroVeris"), Entero(l, "NumeroConvenio"),
            }));
            await using var ar = new SqlConnection(new SqlConnectionStringBuilder(cs) { ApplicationIntent = ApplicationIntent.ReadOnly, ConnectTimeout = 10 }.ConnectionString);
            await ar.OpenAsync(ct);
            foreach (var f in await FilasAsync(ar, SqlPagoFarmacia, ct, ("@k", json)))
            {
                if (!porCredito.TryGetValue(Entero(f, "IdCredito"), out var c) || c.Pago != null) continue;
                c.Pago = new PagoFarmacia(Largo(f, "NumeroReclamo"), Entero(f, "NumeroAlcance"), FechaN(f, "FechaLiquidacionReclamo"),
                    Dinero(f, "MontoPagado"), Largo(f, "NumeroOrdenPago") is > 0 and var op ? op : null, Largo(f, "NumeroSpp") is > 0 and var spp ? spp : null,
                    FechaN(f, "FechaPago"), FechaN(f, "FechaAcreditacion"), FechaN(f, "FechaAnulacion"));
            }
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            _log.LogWarning(e, "No se pudo leer en Armonix el pago a la farmacia de {N} créditos.", porCredito.Count);
        }
    }

    private static long Largo(IReadOnlyDictionary<string, object?> f, string c) =>
        f.TryGetValue(c, out var v) && v != null && decimal.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? (long)d : 0;

    /// <summary>
    /// El primer Id cuya <paramref name="columna"/> llega al <paramref name="umbral"/>, buscando por mitades sobre la clave primaria
    /// (cada paso lee una fila, unas 20 en total). Va en UNA sola ida a la base: el bucle corre en el servidor, solo con variables
    /// (no escribe nada). Supone que la columna crece con el Id (fecha o Id de la cabecera). La tabla, la columna y su tipo son
    /// constantes del código, nunca algo que escribe un usuario.
    /// </summary>
    private static async Task<int> PrimerIdAsync(SqlConnection cn, string tabla, string columna, string tipo, object umbral, CancellationToken ct)
    {
        var sql = $@"
DECLARE @lo int, @hi int, @mid int, @id int, @v {tipo};
SELECT @lo = MIN(Id), @hi = MAX(Id) FROM {tabla};
WHILE @lo < @hi
BEGIN
    SET @mid = @lo + (@hi - @lo) / 2;
    SET @id = NULL;
    SELECT TOP 1 @id = Id, @v = {columna} FROM {tabla} WHERE Id >= @mid ORDER BY Id;
    IF @id IS NULL SET @hi = @mid
    ELSE IF @v >= @umbral SET @hi = @mid
    ELSE SET @lo = @id + 1;
END
SELECT ISNULL(@lo, 0);";
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@umbral", umbral);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // ── Consultas (solo lectura). Medido el 6-nov-2026 (STATISTICS IO, páginas de 8 KB leídas por paciente). Pedir al DBA un
    //    índice por NumeroPersona en CFSolicitudRechazo y por IdSolicitud en CFDiagnosticoRechazo: con ellos, las dos bajan a
    //    unas pocas páginas. ──
    private const string SqlFarmacias = @"
SELECT p.NumeroConvenio, p.Nombre, COUNT(*) AS Veces
FROM CreditoFarmacia.CFPrestador p WHERE p.Nombre IS NOT NULL
GROUP BY p.NumeroConvenio, p.Nombre";

    private const string ColumnasSolicitud = @"
SELECT s.Id, s.FechaCreacion, s.NumeroConvenio, s.NumeroContrato, s.Producto, s.CodigoPlan, s.VersionPlan, s.NombrePaciente, s.NumeroDocumento,
       i.Id AS IdIngreso, i.Estado AS EstadoIngreso, i.FechaConciliacion, i.FechaAnulacion, i.ObservacionAnulacion,
       i.DataSolicitudIngresoCredito AS Json,
       cc.NumeroFactura, cc.ClaveAcceso, cc.FechaFactura, cc.ValorTotalRegistrado, cc.Estado AS EstadoConciliacion
FROM CreditoFarmacia.CFSolicitud s
OUTER APPLY (SELECT TOP 1 x.Id, x.Estado, x.FechaConciliacion, x.FechaAnulacion, x.ObservacionAnulacion, x.DataSolicitudIngresoCredito
             FROM CreditoFarmacia.CFIngreso x WHERE x.IdSolicitud = s.Id ORDER BY x.Id DESC) i
OUTER APPLY (SELECT TOP 1 y.NumeroFactura, y.ClaveAcceso, y.FechaFactura, y.ValorTotalRegistrado, y.Estado
             FROM CreditoFarmacia.CFConciliacionCredito y WHERE y.IdCredito = i.Id ORDER BY y.Id DESC) cc";

    // Por el índice (NumeroConvenio, NumeroDocumento): una búsqueda por farmacia. Comprobado con los 200 pacientes con crédito de
    // los casos de sep-oct 2026: el documento del crédito es siempre la cédula de la ficha. El número de persona, además.
    private const string SqlSolicitudesPorCedula = ColumnasSolicitud + @"
WHERE s.NumeroConvenio IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@conv, ',')) AND s.NumeroDocumento = @ced
  AND s.NumeroPersona = @p AND s.FechaCreacion >= @desde";

    // Sin cédula: el índice (CodigoContrato, NumeroPersona) se recorre entero (unas 14.500 páginas).
    private const string SqlSolicitudes = ColumnasSolicitud + @"
WHERE s.NumeroPersona = @p AND s.FechaCreacion >= @desde";

    // Sin índice por paciente: solo el tramo de los últimos 12 meses de la clave primaria, no la tabla desde 2023.
    private const string SqlRechazos = @"
SELECT r.Id, r.FechaCreacion, r.NumeroConvenio, r.NumeroContrato, r.Producto, r.CodigoPlan, r.VersionPlan, r.IdSolicitud,
       r.RechazoGeneral, r.ReglaAplicada, r.NombrePaciente, r.NumeroDocumento
FROM CreditoFarmacia.CFSolicitudRechazo r
WHERE r.Id >= @idr AND r.NumeroPersona = @p AND r.FechaCreacion >= @desde";

    private const string SqlMedicinas = @"
SELECT m.IdSolicitud, m.CodigoProducto, m.CodigoProductoSalud, m.DescripcionProducto, m.PrincipioActivo, m.Cantidad, m.CantidadEntregada, m.Valor,
       m.Cobertura, m.Aprobado, m.Mensaje, m.DiagnosticosAprobados, c.Descripcion AS NombreCatalogo, c.PrincipioActivo AS PrincipioCatalogo
FROM CreditoFarmacia.CFMedicamento m
LEFT JOIN CreditoFarmacia.CFMedicina c ON m.CodigoProductoSalud > 0 AND c.CodigoMedicinaSaludsa = CAST(m.CodigoProductoSalud AS varchar(20))
WHERE m.IdSolicitud IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','))";

    private const string SqlDiagnosticos = @"
SELECT d.IdSolicitud, d.CodigoDiagnostico, d.DescripcionDiagnostico
FROM CreditoFarmacia.CFDiagnostico d
WHERE d.IdSolicitud IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','))";

    private const string SqlDeducible = @"
SELECT d.IdSolicitud, SUM(x.ValorAplicadoDeducible) AS Abono
FROM CreditoFarmacia.CFDeducible d
JOIN CreditoFarmacia.CFDetalleDeducible x ON x.IdDeducible = d.Id AND x.Estado IN ('AplicadoDeducible', 'Glosado')
WHERE d.IdSolicitud IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','))
GROUP BY d.IdSolicitud";

    private const string SqlMedicinasNegadas = @"
SELECT m.IdSolicitud, m.CodigoProducto, m.DescripcionProducto, m.PrincipioActivo, m.ReglaAplicada, m.Valor, m.Mensaje,
       c.Descripcion AS NombreCatalogo, c.PrincipioActivo AS PrincipioCatalogo
FROM CreditoFarmacia.CFMedicamentoRechazo m
LEFT JOIN CreditoFarmacia.CFMedicina c ON m.CodigoProductoSalud > 0 AND c.CodigoMedicinaSaludsa = CAST(m.CodigoProductoSalud AS varchar(20))
WHERE m.IdSolicitud IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','))";

    private const string SqlDiagnosticosNegativa = @"
SELECT d.IdSolicitud, d.CodigoDiagnostico, d.DescripcionDiagnostico, d.ReglaAplicada
FROM CreditoFarmacia.CFDiagnosticoRechazo d
WHERE d.Id >= @dxd AND d.IdSolicitud IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','))";

    // La clave de la línea de Armonix (Mi07CargaMasiva) de cada crédito conciliado: por el índice IdCredito de CFConciliacionCredito
    // y el IX_IdConcilCred de CFConciliacionDetalle.
    private const string SqlLlavesArmonix = @"
SELECT DISTINCT cc.IdCredito, d.CargaMigracionVeris, d.SecuencialCargaVeris, d.SecuencialRegistroVeris, d.NumeroConvenio
FROM CreditoFarmacia.CFConciliacionCredito cc
JOIN CreditoFarmacia.CFConciliacionDetalle d ON d.IdConciliacionCredito = cc.Id
WHERE cc.IdCredito IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ',')) AND d.CargaMigracionVeris > 0";

    // En Armonix (SQLCORPROD, «SaludReclamos»): la línea por su clave primaria → el reclamo → Lr02 y la orden de pago vigente en Lr10.
    private const string SqlPagoFarmacia = @"
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
WITH k AS (SELECT * FROM OPENJSON(@k) WITH (cr int '$[0]', c decimal(18,2) '$[1]', s int '$[2]', r int '$[3]', n int '$[4]')),
m AS (SELECT DISTINCT k.cr, mi.NumeroReclamo, mi.NumeroAlcance FROM k JOIN dbo.Mi07CargaMasiva mi WITH (NOLOCK)
      ON mi.CargaMigracionVeris = k.c AND mi.SecuencialCargaVeris = k.s AND mi.SecuencialRegistroVeris = k.r AND mi.NumeroConvenio = k.n
      WHERE mi.NumeroReclamo > 0)
SELECT m.cr AS IdCredito, m.NumeroReclamo, m.NumeroAlcance, l2.FechaLiquidacionReclamo, l2.MontoPagado,
       op.NumeroOrdenPago, op.NumeroSpp, op.FechaPago, op.FechaAcreditacion, op.FechaAnulacion
FROM m
LEFT JOIN dbo.Lr02Reclamos l2 WITH (NOLOCK) ON l2.NumeroReclamo = m.NumeroReclamo AND l2.NumeroAlcance = m.NumeroAlcance
OUTER APPLY (SELECT TOP 1 o.NumeroOrdenPago, o.NumeroSpp, o.FechaPago, o.FechaAcreditacion, o.FechaAnulacion FROM dbo.Lr10OrdenesPago o WITH (NOLOCK)
             WHERE o.NumeroReclamo = m.NumeroReclamo AND o.NumeroAlcance = m.NumeroAlcance
             ORDER BY CASE WHEN o.FechaAnulacion IS NULL THEN 0 ELSE 1 END, o.NumeroOrdenPago DESC) op";

    // Por la clave primaria de las dos tablas (empieza por el código de la farmacia), en TODAS las cadenas: el nombre se toma
    // prestado solo dentro de la familia (ver Familias). El CAST a varchar: STRING_SPLIT devuelve nvarchar, que obligaría a
    // convertir la columna. Medido el 6-nov-2026: 60 códigos, 522 páginas.
    private const string SqlCatalogo = @"
WITH c AS (SELECT DISTINCT CAST(value AS varchar(50)) AS Codigo FROM STRING_SPLIT(@cod, ','))
SELECT v.NumeroConvenio, v.CodigoMedicinaPrestador AS Codigo, v.CodigoMedicinaSaludsa AS CodigoSaludsa, v.Activo,
       m.Descripcion, m.PrincipioActivo, CAST(1 AS bit) AS DelVademecum
FROM c JOIN CreditoFarmacia.CFMedicinaPrestadorVademecum v ON v.CodigoMedicinaPrestador = c.Codigo
LEFT JOIN CreditoFarmacia.CFMedicina m ON m.CodigoMedicinaSaludsa = v.CodigoMedicinaSaludsa
UNION ALL
SELECT p.NumeroConvenio, p.CodigoMedicinaPrestador, NULL, p.Activo, p.Descripcion, NULL, CAST(0 AS bit)
FROM c JOIN CreditoFarmacia.CFPrestador p ON p.CodigoMedicinaPrestador = c.Codigo
WHERE p.Descripcion IS NOT NULL AND p.Descripcion <> ''";

    private static async Task<List<Dictionary<string, object?>>> FilasAsync(SqlConnection cn, string sql, CancellationToken ct, params (string, object)[] ps)
    {
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
        // El texto va como varchar: un nvarchar contra una columna varchar (NumeroDocumento) obliga a convertir y anula el índice.
        foreach (var (n, v) in ps)
            if (v is string t) cmd.Parameters.Add(n, System.Data.SqlDbType.VarChar, t.Length <= 8000 ? 8000 : -1).Value = t;
            else cmd.Parameters.AddWithValue(n, v);
        var res = new List<Dictionary<string, object?>>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var f = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rd.FieldCount; i++) f[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            res.Add(f);
        }
        return res;
    }

    /// <summary>
    /// Los códigos de la farmacia que hay que buscar en el vademécum y en su catálogo: los de las negadas (el crédito no guarda
    /// su código Saludsa) y los despachados que llegan sin nombre o sin código Saludsa. Los demás ya traen las dos cosas.
    /// </summary>
    private static string CodigosParaCatalogo(IEnumerable<IReadOnlyDictionary<string, object?>> solicitudes,
        IEnumerable<IReadOnlyDictionary<string, object?>> medicinas, IEnumerable<IReadOnlyDictionary<string, object?>> negadas)
    {
        var completos = medicinas.Where(m => Entero(m, "CodigoProductoSalud") > 0 && !SinNombreUtil(Texto(m, "DescripcionProducto")))
                                 .Select(m => Texto(m, "CodigoProducto")).Where(c => c != null).ToHashSet();
        var cods = new HashSet<string>();
        void Sumar(string? c) { if (c is { Length: > 0 and <= 50 } && !c.Contains(',') && !completos.Contains(c)) cods.Add(c); }
        foreach (var s in solicitudes)
            foreach (var l in LineasJson(Texto(s, "Json"))) Sumar(l.Codigo);
        foreach (var m in medicinas) Sumar(Texto(m, "CodigoProducto"));
        foreach (var m in negadas) Sumar(Texto(m, "CodigoProducto"));
        return string.Join(",", cods.Take(400));
    }

    /// <summary>
    /// El vademécum y el catálogo de cada farmacia, por (convenio, código). El nombre: el del vademécum (CFMedicina) o el del
    /// catálogo de la farmacia (CFPrestador); si esa cadena no lo tiene, el de otra de su familia, que usa los mismos códigos.
    /// El código Saludsa, solo del vademécum de ESA cadena: si no está ahí, el producto no está en su vademécum.
    /// </summary>
    private sealed class Catalogo
    {
        private sealed class Entrada { public string? Nombre, Principio, CodigoSaludsa, NombreFarmacia; public bool Activo; }
        private readonly Dictionary<(int, string), Entrada> _p = new();

        public Catalogo(IEnumerable<IReadOnlyDictionary<string, object?>>? filas)
        {
            foreach (var f in filas ?? Array.Empty<IReadOnlyDictionary<string, object?>>())
            {
                if (Texto(f, "Codigo") is not { } cod) continue;
                var k = (Entero(f, "NumeroConvenio"), cod);
                if (!_p.TryGetValue(k, out var e)) _p[k] = e = new Entrada();
                if (!Bool(f, "DelVademecum")) { e.NombreFarmacia ??= Texto(f, "Descripcion"); continue; }
                // Un código puede tener varias filas en el vademécum: manda la activa.
                if (e.CodigoSaludsa != null && (e.Activo || !Bool(f, "Activo"))) continue;
                (e.Nombre, e.Principio, e.CodigoSaludsa, e.Activo) = (Texto(f, "Descripcion"), Texto(f, "PrincipioActivo"), Texto(f, "CodigoSaludsa"), Bool(f, "Activo"));
            }
        }

        /// <summary>El nombre que la farmacia le puso a su código en una venta (Veris lo manda en lo que va fuera del crédito).</summary>
        public void NombreDeVenta(int convenio, string? codigo, string? nombre)
        {
            if (codigo == null || SinNombreUtil(nombre)) return;
            if (!_p.TryGetValue((convenio, codigo), out var e)) _p[(convenio, codigo)] = e = new Entrada();
            e.NombreFarmacia ??= nombre!.Trim();
        }

        public (string? Nombre, string? Principio, string? CodigoSaludsa) Buscar(int convenio, string? codigo)
        {
            if (codigo == null) return default;
            var propia = _p.GetValueOrDefault((convenio, codigo));
            if ((propia?.Nombre ?? propia?.NombreFarmacia) is { } n) return (n, propia!.Principio, propia.CodigoSaludsa);
            foreach (var otra in Familia(convenio))
                if (otra != convenio && _p.GetValueOrDefault((otra, codigo)) is { } h && (h.Nombre ?? h.NombreFarmacia) is { } hn)
                    return (hn, h.Principio, propia?.CodigoSaludsa);
            return (null, null, propia?.CodigoSaludsa);
        }

        /// <summary>Cómo llama la farmacia a su código, según su catálogo (o el de una cadena de su familia).</summary>
        public string? DescripcionFarmacia(int convenio, string? codigo)
        {
            if (codigo == null) return null;
            if (_p.GetValueOrDefault((convenio, codigo))?.NombreFarmacia is { } n) return n;
            foreach (var otra in Familia(convenio))
                if (otra != convenio && _p.GetValueOrDefault((otra, codigo))?.NombreFarmacia is { } h) return h;
            return null;
        }

        /// <summary>El código y la descripción de Saludsa, del vademécum de ESA cadena (si no está, no está en su vademécum).</summary>
        public (string? Codigo, string? Descripcion) Saludsa(int convenio, string? codigo) =>
            codigo != null && _p.GetValueOrDefault((convenio, codigo)) is { CodigoSaludsa: { } c } e ? (c, e.Nombre) : default;

        private static int[] Familia(int convenio) => Familias.FirstOrDefault(f => f.Contains(convenio)) ?? Array.Empty<int>();
    }

    /// <summary>
    /// Le pone a la medicina sus dos identidades: la de la farmacia (código y cómo la llama) y la de Saludsa (código y cómo la
    /// llama el catálogo). <paramref name="fila"/> es la de CFMedicamento o CFMedicamentoRechazo, si la hay: trae el código
    /// Saludsa del despacho (CodigoProductoSalud) y su descripción (NombreCatalogo).
    /// </summary>
    private static MedicinaCredito Identificar(MedicinaCredito med, IReadOnlyDictionary<string, object?>? fila, string? descripcionLinea, string? codigo,
                                               Catalogo cat, int conv)
    {
        var desc = !SinNombreUtil(descripcionLinea) ? Limpio(descripcionLinea) : cat.DescripcionFarmacia(conv, codigo);
        var cs = CodigoSaludsaDe(fila);
        var ds = fila != null ? Texto(fila, "NombreCatalogo") : null;
        var vad = cat.Saludsa(conv, codigo);
        if (cs == null) (cs, ds) = vad;
        else if (ds == null && vad.Codigo == cs) ds = vad.Descripcion;
        return med with { CodigoFarmacia = codigo, DescripcionFarmacia = desc, CodigoSaludsa = cs, DescripcionSaludsa = ds,
                          DescripcionEnviada = Limpio(descripcionLinea) };
    }

    private static string? CodigoSaludsaDe(IReadOnlyDictionary<string, object?>? m) =>
        m != null && Entero(m, "CodigoProductoSalud") is var c and > 0 ? c.ToString(CultureInfo.InvariantCulture) : null;

    private static bool SinNombreUtil(string? d) => string.IsNullOrWhiteSpace(d) || d.Trim().StartsWith("Prestaci", StringComparison.OrdinalIgnoreCase);

    // ── El valor de una línea, con la fórmula de SU cadena (copia de tools/_formula_credito_farmacia.py → valores_linea) ──

    /// <summary>
    /// (precio de la línea, lo que paga Saludsa) con la fórmula de la cadena; lo del paciente es la resta. Con IVA aplicado = 0:
    /// Veris: Valor (ya viene cubierto) · Farmaenlace: Valor × cantidad × % · Difare: PvpFraccionSalud × cantidad × % ·
    /// Fybeca y SANA SANA: PvpProducto × % (PvpProducto es la línea) · 911 y Farmaciamia: (Valor + ValorPaciente) × %.
    /// </summary>
    public static (decimal Base, decimal Saludsa) ValoresLinea(int convenio, decimal cantidad, decimal coberturaPct, decimal valor, decimal valorPaciente,
                                                               decimal pvpProducto, decimal pvpFraccion, decimal pvpFraccionSalud)
    {
        var cob = coberturaPct / 100m;
        switch (convenio)
        {
            case Difare:
                // PvpFraccion es UNA unidad; PvpProducto el envase entero, que no sirve cuando se despacha fraccionado.
                var bd = pvpFraccionSalud * cantidad;
                return (bd, bd * cob);
            case Veris:
            case Farmacias911:
            case Farmaciamia:
                // La línea es Valor + ValorPaciente. En Veris Valor YA es la parte de Saludsa: multiplicarlo por la cobertura la duplica.
                var bv = valor + valorPaciente;
                return convenio == Veris ? (bv, valor) : (bv, bv * cob);
            case Sinaifarm:
                return (valor, valor);
            case Farmaenlace:
                // Solo manda Valor, unitario y sin IVA.
                var bf = valor * cantidad;
                return (bf, bf * cob);
            default:
                // Fybeca, SANA SANA y por defecto: PvpProducto SÍ es el total de la línea.
                return (pvpProducto, pvpProducto * cob);
        }
    }

    /// <summary>
    /// Lo que cubre Saludsa y lo que pagó el paciente en un crédito (copia de _scratch/cruce-doble-canal/cruce_v2.py → montos).
    /// <paramref name="registrado"/> es CFConciliacionCredito.ValorTotalRegistrado (null si aún no hay cuadre); el resto, del JSON:
    /// TotalFactura, ValorCopago (en Farmaenlace es un PORCENTAJE) y las sumas de Valor y ValorPaciente de todas sus líneas.
    /// </summary>
    public static (decimal Cubierto, decimal Paciente, bool Conciliado) Montos(int convenio, decimal? registrado, decimal total, decimal valorCopago,
                                                                              decimal sumaValor, decimal sumaPaciente)
    {
        var conciliado = registrado != null;
        var reg = registrado ?? convenio switch
        {
            Veris or Farmacias911 or Farmaciamia => sumaValor,
            Farmaenlace => valorCopago <= 100 ? total * (1 - valorCopago / 100m) : 0,
            _ => total - valorCopago,
        };
        var pac = convenio switch
        {
            Veris or Farmacias911 or Farmaciamia => sumaPaciente,
            Farmaenlace => total - reg,
            _ => valorCopago,
        };
        return (Math.Round(reg, 2), Math.Round(Math.Max(pac, 0), 2), conciliado);
    }

    /// <summary>Las tres cadenas que facturan al paciente solo lo que él paga.</summary>
    public static bool FacturaNetaDe(int convenio) => convenio is Veris or Farmacias911 or Farmaciamia;

    /// <summary>Qué significa el valor que manda cada cadena en una negativa (documentado en docs/cerebro/_credito-farmacia.md).</summary>
    public static string? UnidadValorNegativa(int convenio) => convenio is Fybeca or SanaSana or SanaSanaViejo or Farmaciamia ? "c/u" : null;

    // ── El JSON del ingreso ──
    private sealed record LineaJson(string? Codigo, string? Descripcion, string? Principio, decimal Cantidad, decimal Cobertura, decimal Valor,
                                    decimal ValorPaciente, decimal PvpProducto, decimal PvpFraccion, decimal PvpFraccionSalud, bool Credito);

    private static IEnumerable<LineaJson> LineasJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); } catch (JsonException) { yield break; }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("Medicamentos", out var ms) || ms.ValueKind != JsonValueKind.Array) yield break;
            foreach (var m in ms.EnumerateArray())
                yield return new LineaJson(JStr(m, "CodigoProducto"), JStr(m, "DescripcionProducto"), JStr(m, "PrincipioActivo"),
                    JNum(m, "CantidadEntregada") is var ce and > 0 ? ce : JNum(m, "Cantidad"), JNum(m, "CoberturaSalud"), JNum(m, "Valor"),
                    JNum(m, "ValorPaciente"), JNum(m, "PvpProducto"), JNum(m, "PvpFraccion"), JNum(m, "PvpFraccionSalud"), JBool(m, "Credito"));
        }
    }

    private static string? JStr(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText())?.Trim() is { Length: > 0 } s ? s : null : null;

    private static decimal JNum(JsonElement e, string n)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(n, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        return v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    private static bool JBool(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() is "1" or "true" or "True" or "S"));

    // ── Armar las compras (puro: se prueba sin base) ──

    /// <summary>
    /// Cada cobertura despachada (o anulada) es una compra, con lo que dice el JSON del ingreso; cada negativa total, otra (los
    /// reintentos iguales del mismo día, juntos). La medicina negada dentro de una compra despachada sale de su negativa (que
    /// trae el motivo). Una medicina aprobada que no está en ninguna negativa y no se despachó la quitó la farmacia: es una
    /// anulación, no una negativa. Las coberturas que la farmacia no despachó no se listan: el crédito no las pagó.
    /// </summary>
    public static (List<CompraCredito> Compras, int SinDespachar) Armar(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> solicitudes, IReadOnlyList<IReadOnlyDictionary<string, object?>> medicinas,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rechazos, IReadOnlyList<IReadOnlyDictionary<string, object?>> medicinasNegadas,
        IReadOnlyList<IReadOnlyDictionary<string, object?>>? diagnosticos = null, IReadOnlyList<IReadOnlyDictionary<string, object?>>? diagnosticosNegativa = null,
        IReadOnlyList<IReadOnlyDictionary<string, object?>>? deducibles = null, IReadOnlyList<IReadOnlyDictionary<string, object?>>? catalogo = null)
    {
        var medsPorSol = medicinas.GroupBy(m => Entero(m, "IdSolicitud")).ToDictionary(g => g.Key, g => g.ToList());
        var negPorRec = medicinasNegadas.GroupBy(m => Entero(m, "IdSolicitud")).ToDictionary(g => g.Key, g => g.ToList());
        var recPorSol = rechazos.Where(r => Entero(r, "IdSolicitud") > 0).GroupBy(r => Entero(r, "IdSolicitud")).ToDictionary(g => g.Key, g => g.ToList());
        var dxPorSol = (diagnosticos ?? Array.Empty<IReadOnlyDictionary<string, object?>>()).GroupBy(d => Entero(d, "IdSolicitud")).ToDictionary(g => g.Key, g => Dx(g));
        var dxPorRec = (diagnosticosNegativa ?? Array.Empty<IReadOnlyDictionary<string, object?>>()).GroupBy(d => Entero(d, "IdSolicitud")).ToDictionary(g => g.Key, g => Dx(g));
        var abono = (deducibles ?? Array.Empty<IReadOnlyDictionary<string, object?>>()).GroupBy(d => Entero(d, "IdSolicitud")).ToDictionary(g => g.Key, g => g.Sum(x => Dinero(x, "Abono") ?? 0));
        var cat = new Catalogo(catalogo);
        // Veris pide la cobertura como «Prestación 3211» pero en la venta manda el nombre (BOROSAN SOB CA*10) de lo que va fuera del
        // crédito: ese nombre sirve para sus negativas y coberturas del mismo código.
        foreach (var s in solicitudes)
            foreach (var l in LineasJson(Texto(s, "Json"))) cat.NombreDeVenta(Entero(s, "NumeroConvenio"), l.Codigo, l.Descripcion);

        var compras = new List<CompraCredito>();
        var sinDespachar = 0;
        var solConCompra = new HashSet<int>();
        var sinVentaPorClave = new Dictionary<string, CompraCredito>();
        foreach (var s in solicitudes)
        {
            var id = Entero(s, "Id");
            if (Entero(s, "IdIngreso") <= 0)
            {
                // Toda solicitud que no llegó a venta se muestra, entera: lo aprobado (que no se usó) y lo negado con su motivo. El
                // portal del crédito solo lista las de rechazo parcial; aquí también las aprobadas, porque el auditor necesita saber
                // si hubo venta o no. Los reintentos iguales (misma farmacia, mismo día, mismas medicinas y resultado), una vez.
                var sv = SinVenta(s, medsPorSol.GetValueOrDefault(id) ?? new(), recPorSol.GetValueOrDefault(id) ?? new(), negPorRec,
                                  dxPorSol.GetValueOrDefault(id), dxPorRec, cat);
                solConCompra.Add(id);
                if (sv.Medicinas.Count == 0) { sinDespachar++; continue; }
                var claveSv = $"sv|{sv.Convenio}|{sv.Fecha:yyyyMMdd}|" + string.Join(";", sv.Medicinas.Select(x => x.CodigoFarmacia + "#" + x.Producto + "#" + x.Negada + "#" + x.Motivo).OrderBy(x => x));
                if (sinVentaPorClave.TryGetValue(claveSv, out var yaSv)) { yaSv.Intentos++; continue; }
                sinVentaPorClave[claveSv] = sv;
                compras.Add(sv);
                continue;
            }
            solConCompra.Add(id);
            var conv = Entero(s, "NumeroConvenio");
            var meds = medsPorSol.GetValueOrDefault(id) ?? new();
            var cfmPorCodigo = meds.Where(m => Texto(m, "CodigoProducto") != null).GroupBy(m => Texto(m, "CodigoProducto")!).ToDictionary(g => g.Key, g => g.First());
            var json = Texto(s, "Json");
            var cab = CabeceraJson(json);
            var anulada = !string.Equals(Texto(s, "EstadoIngreso"), "Registrado", StringComparison.OrdinalIgnoreCase);

            var lista = new List<MedicinaCredito>();
            var lineas = LineasJson(json).ToList();
            if (lineas.Count > 0)
            {
                foreach (var l in lineas)
                {
                    var cfm = l.Codigo != null ? cfmPorCodigo.GetValueOrDefault(l.Codigo) : null;
                    var (nombre, principio) = Identidad(NombreDeLinea(l, cfm, cat, conv));
                    var (b, sal) = ValoresLinea(conv, l.Cantidad, l.Cobertura, l.Valor, l.ValorPaciente, l.PvpProducto, l.PvpFraccion, l.PvpFraccionSalud);
                    if (!l.Credito) sal = 0;
                    lista.Add(Identificar(new MedicinaCredito(nombre, principio, l.Cantidad > 0 ? (int)l.Cantidad : null, R2(b), true)
                    {
                        Cobertura = l.Credito && l.Cobertura > 0 ? l.Cobertura : null, Saludsa = R2(sal), Paciente = R2(Math.Max(b - sal, 0)),
                        EnCredito = l.Credito, Diagnosticos = cfm != null ? Codigos(Texto(cfm, "DiagnosticosAprobados")) : Array.Empty<string>(),
                    }, cfm, SinNombreUtil(l.Descripcion) && cfm != null ? Texto(cfm, "DescripcionProducto") : l.Descripcion, l.Codigo, cat, conv));
                }
            }
            else
            {
                // Sin JSON (créditos viejos): lo aprobado en la cobertura, sin montos.
                foreach (var m in meds.Where(m => Bool(m, "Aprobado")))
                {
                    var (nombre, principio) = Identidad(ConCatalogo(m, cat, conv));
                    lista.Add(Identificar(new MedicinaCredito(nombre, principio, Entero(m, "CantidadEntregada") is var k and > 0 ? k : Entero(m, "Cantidad") is var q and > 0 ? q : null, null, true)
                    {
                        Cobertura = Dinero(m, "Cobertura") is decimal cb and > 0 ? cb : null, Diagnosticos = Codigos(Texto(m, "DiagnosticosAprobados")),
                    }, m, Texto(m, "DescripcionProducto"), Texto(m, "CodigoProducto"), cat, conv));
                }
            }
            // Lo negado de esta cobertura (rechazo parcial), con su motivo; lo aprobado y no despachado sin negativa, anulado.
            var negadas = (recPorSol.GetValueOrDefault(id) ?? new()).SelectMany(r => negPorRec.GetValueOrDefault(Entero(r, "Id")) ?? new()).ToList();
            // La misma medicina negada en dos intentos de la misma cobertura, una vez (por nombre Y código: dos sin nombre son dos).
            foreach (var m in negadas.GroupBy(m => (Identidad(ConCatalogo(m, cat, conv)).Nombre, Texto(m, "CodigoProducto"))).Select(g => g.First()))
                lista.Add(Negada(m, cat, conv));
            if (negadas.Count == 0)
                foreach (var m in meds.Where(m => !Bool(m, "Aprobado")))
                {
                    var (nombre, principio) = Identidad(ConCatalogo(m, cat, conv));
                    lista.Add(Identificar(new MedicinaCredito(nombre, principio, null, null, false, "Quitada por la farmacia antes del despacho", null) { Anulada = true },
                        m, Texto(m, "DescripcionProducto"), Texto(m, "CodigoProducto"), cat, conv));
                }

            var dxs = dxPorSol.GetValueOrDefault(id) ?? cab.Diagnosticos;
            var (cub, pac, conc) = lineas.Count > 0
                ? Montos(conv, Dinero(s, "ValorTotalRegistrado"), cab.Total, cab.ValorCopago, lineas.Sum(l => l.Valor), lineas.Sum(l => l.ValorPaciente))
                : (Dinero(s, "ValorTotalRegistrado") ?? 0, 0m, Dinero(s, "ValorTotalRegistrado") != null);
            var (concTexto, concMal) = NombreConciliacion(Texto(s, "EstadoConciliacion"), anulada);
            compras.Add(new CompraCredito
            {
                Clave = "s" + id, Fecha = Fecha(s, "FechaCreacion"), Convenio = conv, Farmacia = NombreFarmacia(Texto(s, "Farmacia"), conv),
                Estado = anulada ? CompraCredito.EstadoAnulada : CompraCredito.EstadoDespachada,
                IdCredito = Entero(s, "IdIngreso"), IdCobertura = id,
                Sucursal = Titulo(cab.Sucursal), Ciudad = Titulo(cab.Ciudad),
                Paciente = Titulo(Texto(s, "NombrePaciente")), DocumentoPaciente = Texto(s, "NumeroDocumento"),
                ClienteFarmacia = Titulo(cab.Cliente), DocumentoClienteFarmacia = cab.IdCliente,
                Factura = FormatoFactura(Texto(s, "NumeroFactura") ?? cab.Serie),
                ClaveAcceso = SoloDigitos(Texto(s, "ClaveAcceso")) is { Length: 49 } k1 ? k1 : SoloDigitos(cab.ClaveAcceso) is { Length: 49 } k2 ? k2 : null,
                FechaFactura = FechaN(s, "FechaFactura") ?? cab.FechaFactura,
                FacturaNeta = FacturaNetaDe(conv),
                Plan = Plan(Texto(s, "Producto"), Texto(s, "CodigoPlan")), Contrato = Entero(s, "NumeroContrato") is var nc and > 0 ? nc : null,
                Medico = Titulo(cab.Medico), Especialidad = Bonito(cab.Especialidad), Receta = cab.Receta, TratamientoContinuo = cab.Continuo,
                Diagnosticos = dxs,
                Total = lineas.Count > 0 && cab.Total > 0 ? R2(cab.Total) : null,
                Cubierto = lineas.Count > 0 || conc ? cub : null, CubiertoConciliado = conc,
                Copago = lineas.Count > 0 ? pac : null,
                AbonoDeducible = abono.GetValueOrDefault(id) is var ab and > 0 ? R2(ab) : null,
                Conciliacion = concTexto, ConciliacionConProblema = concMal,
                FechaAnulacion = FechaN(s, "FechaAnulacion"), MotivoAnulacion = Limpio(Texto(s, "ObservacionAnulacion")),
                Medicinas = lista,
            });
        }
        // Negativas totales (o la parte negada de una cobertura que no se despachó): una compra «Negada»; los reintentos iguales, juntos.
        var porClave = new Dictionary<string, CompraCredito>();
        foreach (var r in rechazos.OrderBy(r => Fecha(r, "FechaCreacion")))
        {
            if (solConCompra.Contains(Entero(r, "IdSolicitud"))) continue;
            var conv = Entero(r, "NumeroConvenio");
            var meds = (negPorRec.GetValueOrDefault(Entero(r, "Id")) ?? new()).Select(m => Negada(m, cat, conv)).ToList();
            if (meds.Count == 0)
            {
                var regla = Texto(r, "ReglaAplicada");
                meds.Add(new MedicinaCredito(TodaLaSolicitud, null, null, null, false, NombreMotivo(regla), null, EsDeCobertura(regla)));
            }
            var f = Fecha(r, "FechaCreacion");
            var clave = $"{conv}|{f:yyyyMMdd}|" + string.Join(";", meds.Select(m => m.Producto + "#" + m.CodigoFarmacia + "→" + m.Motivo).OrderBy(x => x));
            if (porClave.TryGetValue(clave, out var ya)) { ya.Intentos++; continue; }
            var c = new CompraCredito
            {
                Clave = "r" + Entero(r, "Id"), Fecha = f, Convenio = conv, Farmacia = NombreFarmacia(Texto(r, "Farmacia"), conv), Estado = CompraCredito.EstadoNegada,
                IdNegativa = Entero(r, "Id"), IdCobertura = Entero(r, "IdSolicitud") is var ids and > 0 ? ids : null, NegativaTotal = Bool(r, "RechazoGeneral"),
                Paciente = Titulo(Texto(r, "NombrePaciente")), DocumentoPaciente = Texto(r, "NumeroDocumento"),
                Plan = Plan(Texto(r, "Producto"), Texto(r, "CodigoPlan")), Contrato = Entero(r, "NumeroContrato") is var nc and > 0 ? nc : null,
                Diagnosticos = dxPorRec.GetValueOrDefault(Entero(r, "Id")) ?? new(), Medicinas = meds,
            };
            porClave[clave] = c;
            compras.Add(c);
        }
        VendidasDespues(compras);
        // Aprobada del todo, no usada y vendida después con otra cobertura: va dentro de esa venta, no como tarjeta.
        var porClaveCompra = compras.ToDictionary(c => c.Clave);
        foreach (var c in compras.Where(c => c.Estado == CompraCredito.EstadoSinVenta && c.Aprobacion == CompraCredito.AprobacionTotal && c.VendidaEnClave != null).ToList())
        {
            var v = porClaveCompra[c.VendidaEnClave!];
            if (c.IdCobertura is int cob) v.CoberturasPrevias.Add(cob);
            v.IntentosPrevios += c.Intentos;
            compras.Remove(c);
        }
        return (compras.OrderByDescending(c => c.Fecha).ToList(), sinDespachar);
    }

    /// <summary>
    /// Para cada solicitud sin venta: ¿la misma farmacia vendió alguna de sus medicinas (mismo código de producto o mismo nombre) con
    /// otro crédito entre esa hora y 3 días después? Es el reintento habitual y explica por qué esta no se vendió.
    /// </summary>
    private static void VendidasDespues(List<CompraCredito> compras)
    {
        var ventas = compras.Where(c => c.ConVenta).OrderBy(c => c.Fecha).ToList();
        static IEnumerable<string> Claves(CompraCredito c) => c.Medicinas.SelectMany(m => new[]
            { m.CodigoFarmacia is { } cf ? "c:" + cf : null, m.SinNombre || m.Producto == TodaLaSolicitud ? null : "n:" + Normalizar(m.Producto) })
            .Where(k => k != null)!;
        foreach (var c in compras.Where(c => !c.ConVenta))
        {
            var mias = Claves(c).ToHashSet();
            if (mias.Count == 0) continue;
            var v = ventas.FirstOrDefault(x => x.Convenio == c.Convenio && x.Fecha >= c.Fecha && x.Fecha <= c.Fecha.AddDays(3)
                                               && Claves(x).Any(mias.Contains));
            if (v == null) continue;
            c.VendidaEnCredito = v.IdCredito;
            c.VendidaEnClave = v.Clave;
        }
    }

    /// <summary>
    /// Una solicitud que la farmacia no vendió: lo aprobado (con su cobertura, sin venta) y lo negado, si hubo (con el motivo de su
    /// negativa). No pagó nada: no entra en lo que Saludsa pagó ni en el cruce de lo despachado.
    /// </summary>
    private static CompraCredito SinVenta(IReadOnlyDictionary<string, object?> s, List<IReadOnlyDictionary<string, object?>> meds,
        List<IReadOnlyDictionary<string, object?>> rechazos, Dictionary<int, List<IReadOnlyDictionary<string, object?>>> negPorRec,
        List<DiagnosticoCredito>? dx, Dictionary<int, List<DiagnosticoCredito>> dxPorRec, Catalogo cat)
    {
        var id = Entero(s, "Id");
        var conv = Entero(s, "NumeroConvenio");
        var lista = new List<MedicinaCredito>();
        foreach (var m in meds.Where(m => Bool(m, "Aprobado")))
        {
            var (nombre, principio) = Identidad(ConCatalogo(m, cat, conv));
            lista.Add(Identificar(new MedicinaCredito(nombre, principio, null, Dinero(m, "Valor") is decimal v and > 0 ? v : null, false)
            {
                AprobadaSinVenta = true, Cobertura = Dinero(m, "Cobertura") is decimal cb and > 0 ? cb : null,
                Diagnosticos = Codigos(Texto(m, "DiagnosticosAprobados")),
            }, m, Texto(m, "DescripcionProducto"), Texto(m, "CodigoProducto"), cat, conv));
        }
        var negadas = rechazos.SelectMany(r => negPorRec.GetValueOrDefault(Entero(r, "Id")) ?? new()).ToList();
        foreach (var m in negadas.GroupBy(m => (Identidad(ConCatalogo(m, cat, conv)).Nombre, Texto(m, "CodigoProducto"))).Select(g => g.First()))
            lista.Add(Negada(m, cat, conv));
        var primera = rechazos.OrderBy(r => Entero(r, "Id")).FirstOrDefault();
        return new CompraCredito
        {
            Clave = "s" + id, Fecha = Fecha(s, "FechaCreacion"), Convenio = conv, Farmacia = NombreFarmacia(Texto(s, "Farmacia"), conv),
            Estado = CompraCredito.EstadoSinVenta, IdCobertura = id, IdNegativa = primera != null ? Entero(primera, "Id") : null,
            Paciente = Titulo(Texto(s, "NombrePaciente")), DocumentoPaciente = Texto(s, "NumeroDocumento"),
            Plan = Plan(Texto(s, "Producto"), Texto(s, "CodigoPlan")), Contrato = Entero(s, "NumeroContrato") is var nc and > 0 ? nc : null,
            Diagnosticos = dx ?? (primera != null ? dxPorRec.GetValueOrDefault(Entero(primera, "Id")) : null) ?? new(), Medicinas = lista,
        };
    }

    private static decimal R2(decimal v) => Math.Round(v, 2);

    private static List<DiagnosticoCredito> Dx(IEnumerable<IReadOnlyDictionary<string, object?>> filas) =>
        filas.Select(d => (Cod: Texto(d, "CodigoDiagnostico")?.ToUpperInvariant(), Nom: Texto(d, "DescripcionDiagnostico")))
             .Where(d => d.Cod != null).GroupBy(d => d.Cod!).Select(g => new DiagnosticoCredito(g.Key, NombreDx(g.Key, g.First().Nom))).ToList();

    /// <summary>«K52 - OTRAS COLITIS…» (911 antepone el código) → «Otras colitis…».</summary>
    private static string? NombreDx(string codigo, string? nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre)) return null;
        var n = nombre.Trim();
        if (n.StartsWith(codigo, StringComparison.OrdinalIgnoreCase)) n = n[codigo.Length..].TrimStart(' ', '-', '–', ':', '.');
        return Bonito(n);
    }

    /// <summary>LO QUE VIENE EN MAYÚSCULAS se muestra en oración («Sinusitis aguda»); lo que ya viene en minúsculas, igual.</summary>
    public static string? Bonito(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = Regex.Replace(s.Trim(), @"\s+", " ");
        if (t.Any(char.IsLower)) return t;
        var low = t.ToLower(CultureInfo.GetCultureInfo("es-EC"));
        return char.ToUpper(low[0], CultureInfo.GetCultureInfo("es-EC")) + low[1..];
    }

    /// <summary>Un nombre propio en MAYÚSCULAS, con cada palabra en mayúscula inicial («PEREZ JUAN» → «Perez Juan»).</summary>
    public static string? Titulo(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = Regex.Replace(s.Trim(), @"\s+", " ");
        return t.Any(char.IsLower) ? t : CultureInfo.GetCultureInfo("es-EC").TextInfo.ToTitleCase(t.ToLower(CultureInfo.GetCultureInfo("es-EC")));
    }

    private static IReadOnlyList<string> Codigos(string? lista) =>
        (lista ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length >= 3).Distinct().ToList();

    private static string? Plan(string? producto, string? plan) =>
        string.Join(" · ", new[] { producto, plan }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())) is { Length: > 0 } p ? p : null;

    /// <summary>15 dígitos → EEE-PPP-SSSSSSSSS; lo demás, como vino.</summary>
    public static string? FormatoFactura(string? f)
    {
        if (string.IsNullOrWhiteSpace(f)) return null;
        var d = SoloDigitos(f)!;
        return d.Length == 15 && d == f.Replace("-", "").Trim() ? $"{d[..3]}-{d[3..6]}-{d[6..]}" : f.Trim();
    }

    private sealed record Cabecera(decimal Total, decimal ValorCopago, string? Serie, string? ClaveAcceso, DateTime? FechaFactura, string? Sucursal,
                                   string? Ciudad, string? Medico, string? Especialidad, string? Receta, bool Continuo, List<DiagnosticoCredito> Diagnosticos,
                                   string? Cliente = null, string? IdCliente = null);

    private static Cabecera CabeceraJson(string? json)
    {
        var vacia = new Cabecera(0, 0, null, null, null, null, null, null, null, null, false, new());
        if (string.IsNullOrWhiteSpace(json)) return vacia;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var f = r.TryGetProperty("Factura", out var fx) ? fx : default;
            var c = r.TryGetProperty("Credito", out var cx) ? cx : default;
            // «S/N», «SIN NOMBRE SIN RECETA MEDICA»: la farmacia no registró al médico.
            static string? Util(string? s) => s is { Length: > 3 } && !s.Equals("S/N", StringComparison.OrdinalIgnoreCase)
                && !Normalizar(s).Contains(" SIN NOMBRE ") && !Normalizar(s).Contains(" SIN RECETA ") ? s : null;
            var dxs = new List<DiagnosticoCredito>();
            if (r.TryGetProperty("Diagnosticos", out var ds) && ds.ValueKind == JsonValueKind.Array)
                foreach (var d in ds.EnumerateArray())
                    if (JStr(d, "CodigoDiagnostico")?.ToUpperInvariant() is { } cod && dxs.All(x => x.Codigo != cod))
                        dxs.Add(new DiagnosticoCredito(cod, NombreDx(cod, JStr(d, "DescripcionDiagnostico"))));
            DateTime? ff = DateTime.TryParse(JStr(f, "FechaFactura"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var x) && x.Year > 2000 ? x : null;
            var receta = JStr(f, "Receta");
            return new Cabecera(JNum(f, "TotalFactura"), JNum(f, "ValorCopago"), JStr(f, "SerieFactura"), JStr(f, "ClaveAcceso"), ff,
                JStr(f, "NombreSucursal"), JStr(c, "Ciudad"), Util(JStr(c, "NombreDoctor")), Util(JStr(c, "EspecialidadDoctor")),
                receta is { Length: > 1 } ? receta : null, string.Equals(JStr(c, "TratamientoContinuo"), "S", StringComparison.OrdinalIgnoreCase), dxs,
                JStr(f, "NombreCliente"), SoloDigitos(JStr(f, "IdCliente")) is { Length: >= 10 } idc ? idc : null);
        }
        catch (JsonException) { return vacia; }
    }

    /// <summary>El estado del cuadre con la farmacia (CFConciliacionCredito.Estado), con nombre de negocio. 01 y 20 están bien.</summary>
    public static (string? Texto, bool ConProblema) NombreConciliacion(string? estado, bool anulada)
    {
        if (anulada) return (null, false);
        return (estado ?? "").Trim() switch
        {
            "" => ("Sin conciliar: la farmacia aún no lo cobra", false),
            "01" => ("Conciliado con la farmacia", false),
            "20" => ("Conciliado e ingresado en Armonix", false),
            "02" => ("Conciliación sin terminar", true),
            "03" => ("En la conciliación la farmacia cobró otro valor", true),
            "04" => ("En la conciliación la farmacia cobró otras medicinas", true),
            "05" => ("La farmacia lo concilió con un número de crédito que no existe", true),
            "06" => ("Ya estaba en otra conciliación de la farmacia", true),
            "07" => ("La farmacia lo concilió fuera de fecha", true),
            "15" => ("La conciliación tiene datos con error", true),
            var e => ($"Conciliación en estado {e}", true),
        };
    }

    private static Dictionary<string, object?> NombreDeLinea(LineaJson l, IReadOnlyDictionary<string, object?>? cfm, Catalogo cat, int conv)
    {
        var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DescripcionProducto"] = !SinNombreUtil(l.Descripcion) ? l.Descripcion : cfm != null ? Texto(cfm, "DescripcionProducto") : l.Descripcion,
            ["PrincipioActivo"] = l.Principio ?? (cfm != null ? Texto(cfm, "PrincipioActivo") : null),
            ["NombreCatalogo"] = cfm != null ? Texto(cfm, "NombreCatalogo") : null,
            ["PrincipioCatalogo"] = cfm != null ? Texto(cfm, "PrincipioCatalogo") : null,
        };
        if (d["NombreCatalogo"] == null && cat.Buscar(conv, l.Codigo) is { Nombre: { } n } v) { d["NombreCatalogo"] = n; d["PrincipioCatalogo"] = v.Principio; }
        return d;
    }

    /// <summary>La fila con el nombre del vademécum o del catálogo de la farmacia, si no lo traía del catálogo de Saludsa.</summary>
    private static IReadOnlyDictionary<string, object?> ConCatalogo(IReadOnlyDictionary<string, object?> m, Catalogo cat, int conv)
    {
        if (Texto(m, "NombreCatalogo") != null || cat.Buscar(conv, Texto(m, "CodigoProducto")) is not { Nombre: { } n } v) return m;
        return new Dictionary<string, object?>(m, StringComparer.OrdinalIgnoreCase) { ["NombreCatalogo"] = n, ["PrincipioCatalogo"] = v.Principio };
    }

    private static MedicinaCredito Negada(IReadOnlyDictionary<string, object?> m, Catalogo? cat = null, int conv = 0)
    {
        cat ??= new Catalogo(null);
        var regla = Texto(m, "ReglaAplicada");
        var (nombre, principio) = Identidad(ConCatalogo(m, cat, conv));
        var valor = Dinero(m, "Valor") is decimal v and > 0 ? v : (decimal?)null;
        var cod = Texto(m, "CodigoProducto");
        return Identificar(new MedicinaCredito(nombre, principio, null, valor, false, NombreMotivo(regla), Mensaje(m), EsDeCobertura(regla))
        { UnidadValor = valor != null ? UnidadValorNegativa(conv) : null }, m, Texto(m, "DescripcionProducto"), cod, cat, conv);
    }

    /// <summary>
    /// El nombre de la medicina y su principio activo. Veris registra «Prestación 28479»: va el nombre del catálogo del crédito
    /// (CFMedicina) cuando lo hay. Algunas negativas por diagnóstico no traen producto, solo el principio activo: ese es el nombre
    /// (y no se repite debajo). «N/A» no es un principio activo, ni el mismo nombre del producto.
    /// </summary>
    public static (string Nombre, string? Principio) Identidad(IReadOnlyDictionary<string, object?> m)
    {
        var d = Texto(m, "DescripcionProducto")?.Trim() ?? "";
        var cat = Texto(m, "NombreCatalogo")?.Trim();
        var pa = Principio(m);
        var nombre = SinNombreUtil(d) && !string.IsNullOrWhiteSpace(cat) ? cat : d;
        if (nombre.Length == 0) return pa != null ? (pa, null) : (SinNombre, null);
        // Difare guarda el nombre del producto también como principio activo: no se repite debajo.
        return (nombre, pa != null && Normalizar(pa).Trim() == Normalizar(nombre).Trim() ? null : pa);
    }

    private static readonly HashSet<string> SinPrincipio = new(StringComparer.OrdinalIgnoreCase) { "N/A", "NA", "-", "0", "NINGUNO" };

    private static string? Principio(IReadOnlyDictionary<string, object?> m)
    {
        static string? Util(string? x) => string.IsNullOrWhiteSpace(x) || SinPrincipio.Contains(x.Trim()) ? null : x.Trim().Replace(";", ", ");
        return Util(Texto(m, "PrincipioActivo")) ?? Util(Texto(m, "PrincipioCatalogo"));
    }

    /// <summary>
    /// El mensaje del crédito, sin el arranque roto de las negativas por diagnóstico («. no tiene relación para [E669]…»: el crédito
    /// deja vacío el nombre del producto antes del punto).
    /// </summary>
    public static string? Mensaje(IReadOnlyDictionary<string, object?> m)
    {
        var s = Limpio(Texto(m, "Mensaje"))?.TrimStart('.', ',', ';', ':', ' ');
        // «Sin mensaje Adicional»: el relleno de la farmacia, no dice nada.
        if (string.IsNullOrEmpty(s) || Normalizar(s).Trim() == "SIN MENSAJE ADICIONAL") return null;
        return char.ToUpper(s[0]) + s[1..];
    }

    private static string NombreFarmacia(string? nombre, int convenio) => string.IsNullOrWhiteSpace(nombre) ? $"Farmacia (convenio {convenio})" : nombre.Trim();

    private static string? Limpio(string? s) => string.IsNullOrWhiteSpace(s) ? null : Regex.Replace(s.Trim(), @"\s+", " ");

    // ── Motivos de la negativa con nombre de negocio (la pantalla no muestra el código de la regla) ──
    private static readonly Dictionary<string, string> Motivos = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NO_SUPERA_DEDUCIBLE"] = "No superaba el deducible",
        ["DEDUCIBLE"] = "Deducible",
        ["MEDICAMENTO_NO_VADEMECUM"] = "No está en el vademécum del crédito",
        ["CORRELACION_DIAGNOSTICO"] = "El diagnóstico no justifica el medicamento",
        ["CONTROL_DESPACHO_MEDICINA_AGUDA_MIXTA"] = "Ya se le había despachado hace poco",
        ["CONTROL_DESPACHO_MEDICINA_CRONICA"] = "Ya se le había despachado hace poco",
        ["CONTROL_DESPACHO_MEDICAMENTO"] = "Ya se le había despachado hace poco",
        ["BENEFICIO_NO_ENCONTRADO"] = "Su plan no tiene ese beneficio",
        ["POSIBLE_PREEXISTENCIA"] = "Posible preexistencia",
        ["POSIBLE_HALLAZGO_PREXISTENCIA"] = "Posible preexistencia",
        ["CARENCIA_POR_PREEXISTENCIA"] = "En carencia por preexistencia",
        ["CARENCIA_AMBULATORIA"] = "En carencia ambulatoria",
        ["CONTRATO_EN_MORA"] = "Contrato en mora",
        ["DIAGNOSTICOS_EXCLUIDOS"] = "Diagnóstico excluido",
        ["DIAGNOSTICO_MATERNIDAD"] = "Diagnóstico de maternidad",
        ["MONTO_MAXIMO_AGOTADO"] = "Monto máximo agotado",
        ["MONTO_MAXIMO_POR_PREEXITENCIA_AGOTADO"] = "Monto máximo de la preexistencia agotado",
        ["NO_EXISTE_BENEFICIARIO"] = "No se encontró al beneficiario",
        ["NO_EXISTE_CONTRATO"] = "No se encontró el contrato",
        ["NO_EXISTE_DIAGNOSTICO"] = "Sin diagnóstico",
        ["CLIENTE_SOSPECHOSO_BLOQUEADO"] = "Cliente bloqueado",
        ["MOTIVOS_DIFERENTES"] = "Varios motivos",
    };

    /// <summary>Motivos de cobertura: si el crédito negó por esto, el reembolso tampoco debería cubrirlo sin revisar.</summary>
    private static readonly HashSet<string> DeCobertura = new(StringComparer.OrdinalIgnoreCase)
    {
        "POSIBLE_PREEXISTENCIA", "POSIBLE_HALLAZGO_PREXISTENCIA", "CARENCIA_POR_PREEXISTENCIA", "CARENCIA_AMBULATORIA", "DIAGNOSTICOS_EXCLUIDOS",
        "MONTO_MAXIMO_AGOTADO", "MONTO_MAXIMO_POR_PREEXITENCIA_AGOTADO", "CONTRATO_EN_MORA",
    };

    public static string NombreMotivo(string? regla)
    {
        var r = (regla ?? "").Trim();
        if (r.Length == 0) return "Negada";
        if (Motivos.TryGetValue(r, out var n)) return n;
        var t = r.Replace('_', ' ').ToLowerInvariant();
        return char.ToUpperInvariant(t[0]) + t[1..];
    }

    public static bool EsDeCobertura(string? regla) => DeCobertura.Contains((regla ?? "").Trim());

    // ── Leer los documentos del sobre ──
    private static readonly Regex RxClave = new(@"(?<!\d)(?:\d[ \-]?){49}(?!\d)", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly Regex RxSri = new(@" \d{3} \d{3} \d{6,9} ", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>Las claves de acceso (con su fecha, RUC y número) y el texto de las hojas; las que son factura, aparte.</summary>
    public static DocumentosSobre LeerDocumentos(IEnumerable<string?> hojas)
    {
        var d = new DocumentosSobre();
        var plano = new StringBuilder();
        var facturas = new StringBuilder(" ");
        foreach (var h in hojas)
        {
            if (string.IsNullOrWhiteSpace(h)) continue;
            plano.Append(Regex.Replace(h, @"\s+", " ")).Append(" | ");
            foreach (Match m in RxClave.Matches(h))
            {
                var c = SoloDigitos(m.Value)!;
                if (c.Length != 49 || !DigitoVerificadorOk(c) || c.Substring(8, 2) != "01") continue;
                if (!d.Claves.Add(c)) continue;
                if (DateTime.TryParseExact(c[..8], "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f))
                    d.Facturas.Add((f, c.Substring(10, 13), $"{c.Substring(24, 3)}-{c.Substring(27, 3)}-{c.Substring(30, 9)}", c));
            }
            var n = Normalizar(h);
            if ((n.Contains(" FACTURA ") && RxSri.IsMatch(n)) || n.Contains(" NOTA DE VENTA ")) facturas.Append(n);
        }
        d.Plano = plano.ToString();
        d.TextoFacturas = facturas.ToString();
        return d;
    }

    /// <summary>Módulo 11 del SRI sobre los 48 primeros dígitos (pesos 2..7 de derecha a izquierda).</summary>
    public static bool DigitoVerificadorOk(string c)
    {
        if (c.Length != 49) return false;
        int suma = 0, peso = 2;
        for (var i = 47; i >= 0; i--) { suma += (c[i] - '0') * peso; peso = peso == 7 ? 2 : peso + 1; }
        var v = 11 - suma % 11;
        v = v == 11 ? 0 : v == 10 ? 1 : v;
        return c[48] - '0' == v;
    }

    /// <summary>El mismo nombre aunque cambien mayúsculas, espacios o signos («DORIXINA GEL 5%x50GR» = «DORIXINA GEL 5%X50GR»).</summary>
    public static bool MismoNombre(string? a, string? b) => Normalizar(a).Replace(" ", "") == Normalizar(b).Replace(" ", "");

    /// <summary>Sin tildes, en mayúsculas, solo letras y números separados por un espacio, con un espacio a cada lado.</summary>
    public static string Normalizar(string? s)
    {
        var sb = new StringBuilder(" ");
        foreach (var ch in (s ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToUpperInvariant(ch);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9' || c == 'Ñ') sb.Append(c);
            else if (sb[^1] != ' ') sb.Append(' ');
        }
        if (sb[^1] != ' ') sb.Append(' ');
        return sb.ToString();
    }

    // Palabras que no identifican un medicamento: sales, formas, y lo que algunas cadenas escriben en vez del nombre.
    private static readonly HashSet<string> Genericas = new(StringComparer.Ordinal)
    {
        "ACIDO", "CLORHIDRATO", "SODICO", "SODICA", "POTASICO", "PRESTACION", "TABLETA", "TABLETAS", "CAPSULA", "CAPSULAS", "COMPRIMIDO",
        "COMPRIMIDOS", "SOLUCION", "SUSPENSION", "JARABE", "CREMA", "GOTAS", "AMPOLLA", "AMPOLLAS", "FORTE", "INYECTABLE", "SOBRES", "POLVO",
        "ORAL", "TOPICO", "NASAL", "OFTALMICO", "OFTALMICA", "UNGUENTO", "PLUS", "COMPUESTO", "VITAMINA", "CONVENIO", "CLIENTE", "SALUDSA",
        "MEDICINA", "MEDICINAS", "NOMBRE", "INFANTIL", "PEDIATRICO", "ADULTO", "FRASCO", "CAJAS",
    };

    public const string SinNombre = "Medicina sin nombre";
    public const string TodaLaSolicitud = "Toda la solicitud";

    /// <summary>Lo que identifica a la medicina en una factura: las palabras del principio activo y la primera de la marca.</summary>
    public static HashSet<string> Palabras(MedicinaCredito m)
    {
        static IEnumerable<string> Utiles(string? s) =>
            Normalizar(s).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 5 && !w.Any(char.IsDigit) && !Genericas.Contains(w));
        var r = new HashSet<string>(Utiles(m.PrincipioActivo));
        if (m.Producto != TodaLaSolicitud && m.Producto != SinNombre) foreach (var w in Utiles(m.Producto).Take(1)) r.Add(w);
        return r;
    }

    // ── El cruce con el sobre (puro: se prueba sin base) ──

    private static string Us(decimal v) => "US$ " + HistorialPacienteService.Dinero(v);

    /// <summary>Máximo de solicitudes de la ventana del sobre que se le pasan al modelo (las más recientes).</summary>
    public const int MaxParaModelo = 15;

    /// <summary>
    /// El crédito de farmacia para el modelo (dictamen y «Pregúntale al caso»): hechos de la base, en pocas líneas. Los avisos de
    /// coincidencia con las facturas del sobre, un resumen de 12 meses y el detalle solo de la ventana del sobre (90 días antes, 15
    /// después). Sin IA para armarlo. Null si no se buscó.
    /// </summary>
    /// <summary>
    /// En pocas palabras, para la pantalla de avance del dictamen: lo que coincide con el sobre, de lo más grave a lo más débil
    /// («1 misma factura ya pagada por crédito · 2 mismo medicamento despachado»), o que nada coincide.
    /// </summary>
    public static string Nota(CreditoFarmaciaCaso m)
    {
        if (m.Compras.Count == 0 && m.Alertas.Count == 0) return m.VentasDeOtros > 0 ? "nada coincide" : $"no usó el crédito en {m.Meses} meses";
        var orden = new[] { ("Misma factura", "misma factura ya pagada por crédito"), ("Misma medicina", "misma medicina y cantidad esa semana"), ("Misma farmacia", "misma farmacia a ±3 días"),
                            ("Mismo medicamento despachado", "mismo medicamento despachado"), ("Mismo medicamento negado", "mismo medicamento negado") };
        var partes = orden.Select(o => (Manera: o.Item1, N: m.Alertas.Count(a => a.Manera == o.Item1), Texto: o.Item2)).Where(x => x.N > 0)
            .Select(x =>
            {
                var de = m.Alertas.Where(a => a.Manera == x.Manera && a.AQuien != null).Select(a => a.AQuien!).Distinct().ToList();
                return $"{x.N} {x.Texto}" + (de.Count > 0 ? $" (crédito {string.Join(" y ", de)})" : "");
            }).ToList();
        return partes.Count > 0 ? string.Join(" · ", partes)
             : $"nada coincide · {m.Compras.Count(c => c.Despachada)} venta{(m.Compras.Count(c => c.Despachada) == 1 ? "" : "s")} en {m.Meses} meses";
    }

    public static string? TextoParaModelo(CreditoFarmaciaCaso? m)
    {
        if (m == null || !m.Buscado) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"## Crédito de farmacia del paciente (últimos {m.Meses} meses; hechos de la base del crédito y de Armonix, no hipótesis)");
        if (m.Compras.Count == 0)
        {
            sb.AppendLine($"- No usó el crédito de farmacia en {m.Meses} meses: ni ventas ni negativas.");
            return sb.ToString().TrimEnd();
        }
        var ventas = m.Compras.Where(c => c.Despachada).ToList();
        sb.AppendLine($"- {ventas.Count} ventas con crédito (Saludsa pagó {Us(ventas.Sum(c => c.Cubierto ?? 0))}), " +
                      $"{m.Compras.Count(c => !c.ConVenta)} solicitudes sin venta y {m.Negativas} con rechazo " +
                      $"({m.Compras.Sum(c => c.Medicinas.Count(x => x.Negada))} medicinas negadas).");
        if (m.VentasDeOtros > 0)
            sb.AppendLine($"- También se revisaron {m.VentasDeOtros} ventas con crédito a nombre de otras personas del mismo contrato (titular u otros beneficiarios): una medicina sacada a nombre de otro y cobrada por reembolso para el paciente es la misma compra cobrada dos veces.");
        foreach (var a in m.Alertas) sb.AppendLine($"- {(a.Tono == "bad" ? "ALERTA" : "AVISO")} ({a.Manera}): {a.Texto}");
        if (m.Alertas.Count == 0) sb.AppendLine("- Nada del crédito coincide con las facturas de este sobre (ni la misma factura, ni la misma farmacia a ±3 días, ni el mismo medicamento).");
        var enVentana = m.Compras.Where(c => c.Fecha.Date >= m.VentanaDesde && c.Fecha.Date <= m.VentanaHasta).OrderByDescending(c => c.Fecha).ToList();
        sb.AppendLine($"### En la ventana del sobre ({m.VentanaDesde:dd/MM/yyyy} a {m.VentanaHasta:dd/MM/yyyy}): {enVentana.Count} solicitudes");
        foreach (var c in enVentana.Take(MaxParaModelo)) sb.AppendLine("- " + LineaParaModelo(c));
        if (enVentana.Count > MaxParaModelo) sb.AppendLine($"- … y {enVentana.Count - MaxParaModelo} más, anteriores.");
        sb.AppendLine("Cómo usarlo: una factura del sobre que ya pagó el crédito (misma factura) no se paga otra vez por reembolso. «Misma " +
                      "medicina» (la misma marca y cantidad que el crédito despachó esa misma semana, en otra factura) es la misma compra " +
                      "cobrada dos veces: repórtalo como alerta y no la pagues sin una receta que justifique las dos. «Mismo medicamento " +
                      "despachado» (el mismo principio activo esa semana) se revisa, sin acusar: puede ser otro tratamiento. Lo que el crédito " +
                      "despachó más de una semana antes es la recompra del tratamiento, no un doble cobro. Una medicina " +
                      "negada «de cobertura» (preexistencia, carencia, exclusión, tope agotado, mora) no debería pagarse por reembolso sin revisar; " +
                      "las demás negativas (no está en el vademécum del crédito, diagnóstico que no lo justifica, deducible, datos) no impiden el " +
                      "reembolso. Que la farmacia no vendiera algo no es un rechazo.");
        return sb.ToString().TrimEnd();
    }

    private static string LineaParaModelo(CompraCredito c)
    {
        var venta = c.Despachada ? $"venta con el crédito N° {c.IdCredito}"
                  : c.Estado == CompraCredito.EstadoAnulada ? $"venta anulada por la farmacia (crédito N° {c.IdCredito})"
                  : c.VendidaEnCredito is int v ? $"no se vendió (la farmacia vendió lo mismo después con el crédito N° {v})"
                  : "no se vendió";
        var partes = new List<string> { $"{c.Fecha:dd/MM/yyyy} · {c.Farmacia}{(c.Ciudad != null ? ", " + c.Ciudad : "")}", venta, c.Aprobacion };
        // Un reintento que no se vendió y cuya venta ya está en la lista: solo lo que negó (lo aprobado está en esa venta).
        if (!c.ConVenta && c.VendidaEnCredito != null)
        {
            var neg = c.Medicinas.Where(x => x.Negada).Select(x => $"{x.Nombre ?? x.DescripcionEnviada ?? "código " + x.CodigoFarmacia} ({x.Motivo}{(x.DeCobertura ? ", de cobertura" : "")})").ToList();
            if (neg.Count > 0) partes.Add("negadas: " + string.Join("; ", neg));
            return string.Join(" · ", partes);
        }
        if (c.Factura != null) partes.Add("factura " + c.Factura);
        if (c.Despachada && c.Cubierto is decimal cub) partes.Add($"Saludsa pagó {Us(cub)}" + (c.Copago is decimal pac ? $", el paciente {Us(pac)}" : ""));
        if (c.Pago is { } pg) partes.Add($"pagado a la farmacia en el reclamo {pg.Reclamo}-{pg.Alcance}");
        if (c.Diagnosticos.Count > 0) partes.Add("dx " + string.Join(", ", c.Diagnosticos.Select(d => d.Codigo)));
        var meds = c.Medicinas.Take(8).Select(m =>
        {
            var nombre = m.Nombre ?? m.DescripcionEnviada ?? (m.CodigoFarmacia != null ? $"código {m.CodigoFarmacia} sin nombre" : "sin nombre");
            var estado = m.Despachada ? (m.EnCredito ? $"despachada{(m.Cantidad is int q ? $" x{q}" : "")}{(m.Saludsa is decimal s ? $", Saludsa {Us(s)}" : "")}" : "fuera del crédito, la pagó el paciente")
                       : m.AprobadaSinVenta ? $"aprobada{(m.Cobertura is decimal cb ? $" al {cb:0.#} %" : "")}, no se vendió"
                       : m.Anulada ? "quitada por la farmacia"
                       : $"negada: {m.Motivo}{(m.DeCobertura ? " (de cobertura)" : "")}";
            return $"{nombre} ({estado})";
        }).ToList();
        if (c.Medicinas.Count > 8) meds.Add($"y {c.Medicinas.Count - 8} más");
        partes.Add("medicinas: " + string.Join("; ", meds));
        return string.Join(" · ", partes);
    }

    /// <summary>
    /// Las cuatro maneras, de la más segura a la más débil. <paramref name="respaldo"/> es la fecha que se usa si el sobre no trae
    /// ninguna clave de acceso con fecha (la de creación del caso).
    /// </summary>
    public static CreditoFarmaciaCaso Cruzar(IReadOnlyList<CompraCredito> compras, int sinDespachar, DocumentosSobre docs, DateTime respaldo, DateTime leido,
                                             IReadOnlyList<LineaSobre>? lineas = null, IReadOnlyDictionary<string, string>? principioPorMarca = null,
                                             IReadOnlyList<(CompraCredito Compra, string Quien)>? deOtros = null)
    {
        // Las ventas de OTRAS personas del contrato también se revisan (NA-2616084, 13-nov-2026: la medicina del hijo se sacó por
        // crédito a nombre del titular y se cobró por reembolso a nombre del hijo). Solo lo despachado: sus negativas no importan aquí.
        var otros = (deOtros ?? Array.Empty<(CompraCredito, string)>()).Where(o => o.Compra.Despachada).ToList();
        var aNombreDe = otros.GroupBy(o => o.Compra.Clave).ToDictionary(g => g.Key, g => g.First().Quien);
        var todas = compras.Concat(otros.Select(o => o.Compra)).ToList();
        var alertas = new List<AlertaCredito>();
        var coinciden = new HashSet<string>();
        var fechas = docs.Facturas.Select(f => f.Fecha.Date).Where(f => f > respaldo.AddYears(-2) && f <= respaldo.AddDays(1)).Distinct().OrderBy(f => f).ToList();
        var desde = (fechas.Count > 0 ? fechas[0] : respaldo.Date).AddDays(-DiasAntes);
        var hasta = (fechas.Count > 0 ? fechas[^1] : respaldo.Date).AddDays(DiasDespues);
        string Cuando(DateTime f)
        {
            if (fechas.Count == 0) return $"el {f:dd/MM/yyyy}";
            var cerca = fechas.OrderBy(x => Math.Abs((f.Date - x).TotalDays)).First();
            var dias = (int)(f.Date - cerca).TotalDays;
            return dias == 0 ? $"el {f:dd/MM/yyyy}, el mismo día de la factura del sobre"
                 : $"el {f:dd/MM/yyyy}, {Math.Abs(dias)} día{(Math.Abs(dias) == 1 ? "" : "s")} {(dias < 0 ? "antes" : "después")} de la factura del sobre";
        }
        string Credito(CompraCredito c) => (c.IdCredito is int n ? $"el crédito N° {n}" : "el crédito")
            + (aNombreDe.TryGetValue(c.Clave, out var q) ? $" (a nombre {q}, no del paciente)" : "");

        var conFacturaExacta = new HashSet<string>();
        foreach (var c in todas.Where(c => c.Despachada))
        {
            // 1. La misma factura: la clave de acceso, o el número EEE-PPP-SSSSSSSSS en cualquier hoja del sobre.
            var porClave = c.ClaveAcceso is { Length: 49 } k && docs.Claves.Contains(k);
            var porNumero = !porClave && c.Factura is { } nf && NumeroEnTexto(nf, docs.Plano);
            if (porClave || porNumero)
            {
                conFacturaExacta.Add(c.Clave);
                coinciden.Add(c.Clave);
                var pagos = c.Cubierto is decimal cub
                    ? $" Saludsa ya le paga {Us(cub)} a la farmacia por esas medicinas" +
                      (c.Copago is decimal pac ? (c.FacturaNeta ? $"; la factura es solo lo que pagó el paciente ({Us(pac)})." : $"; el paciente pagó {Us(pac)} de copago.") : ".")
                    : " Esas medicinas ya las pagó el crédito.";
                alertas.Add(new AlertaCredito("Misma factura", "bad",
                    $"La factura {c.Factura} del sobre es la del {(c.IdCredito is int nc ? $"crédito N° {nc}" : "crédito")} en {c.Farmacia} del {c.Fecha:dd/MM/yyyy} ({(porClave ? "la misma clave de acceso del SRI" : "el mismo número")}).{pagos}",
                    c.Clave));
            }
        }
        foreach (var c in todas.Where(c => c.Despachada && !conFacturaExacta.Contains(c.Clave) && c.ClaveAcceso is { Length: 49 }))
        {
            // 2. Una factura del sobre de la misma farmacia (RUC de la clave) a ±3 días del despacho.
            var ruc = c.ClaveAcceso!.Substring(10, 13);
            var f = docs.Facturas.Where(x => x.Ruc == ruc && x.Clave != c.ClaveAcceso && Math.Abs((x.Fecha.Date - c.Fecha.Date).TotalDays) <= DiasMismaFarmacia)
                                 .OrderBy(x => Math.Abs((x.Fecha.Date - c.Fecha.Date).TotalDays)).FirstOrDefault();
            if (f.Clave == null) continue;
            coinciden.Add(c.Clave);
            var dias = (int)Math.Abs((f.Fecha.Date - c.Fecha.Date).TotalDays);
            alertas.Add(new AlertaCredito("Misma farmacia", "warn",
                $"El sobre trae la factura {f.Numero} de {c.Farmacia} del {f.Fecha:dd/MM/yyyy}; {(dias == 0 ? "ese mismo día" : $"con {dias} día{(dias == 1 ? "" : "s")} de diferencia")} {Credito(c)} le despachó en esa farmacia (factura {c.Factura}). Revisa que no sean las mismas medicinas.",
                c.Clave));
        }
        // 3a. Línea por línea (cuando el XML del SRI trae las líneas de la factura): cada medicina despachada por el crédito contra
        //     cada línea, por su nombre (marca) y cantidad y por su principio activo, solo en la misma compra (de 3 días antes a 7
        //     después del despacho). Lo que casa así no se busca otra vez en el texto.
        var porLinea = new HashSet<string>();
        var despachadasPorLinea = new HashSet<string>();
        if (lineas is { Count: > 0 })
            foreach (var c in todas.Where(c => c.Despachada && !conFacturaExacta.Contains(c.Clave)))
            {
                var iguales = new List<string>(); var parecidas = new List<string>();
                for (var i = 0; i < c.Medicinas.Count; i++)
                {
                    var m = c.Medicinas[i];
                    if (!m.Despachada || !m.EnCredito || m.Anulada) continue;
                    foreach (var l in lineas)
                    {
                        var g = (l.Fecha.Date - c.Fecha.Date).TotalDays;
                        if (g < -DiasCompraAntes || g > DiasCompraDespues) continue;
                        var (nivel, _) = CompararLinea(m, l, principioPorMarca);
                        if (nivel == 0) continue;
                        coinciden.Add(c.Clave); coinciden.Add($"{c.Clave}#{i}"); porLinea.Add(c.Clave); despachadasPorLinea.Add(Normalizar(m.Producto));
                        var dias = (int)g;
                        var cuando = dias == 0 ? "el mismo día" : $"{Math.Abs(dias)} día{(Math.Abs(dias) == 1 ? "" : "s")} {(dias > 0 ? "después" : "antes")}";
                        var txt = $"{m.Producto}{(m.Cantidad is int q ? $" x{q}" : "")} → «{TextoExterno(l.Descripcion)}»{(l.Cantidad is decimal lq ? $" x{lq:0.##}" : "")} en la factura {TextoExterno(l.Factura, 20)} ({cuando})";
                        (nivel == 2 ? iguales : parecidas).Add(txt);
                        break;
                    }
                }
                var pago = c.Medicinas.Where(x => x.Despachada && x.EnCredito).Sum(x => x.Saludsa ?? 0);
                var que = $"{Credito(c)} le despachó en {c.Farmacia} el {c.Fecha:dd/MM/yyyy}{(pago > 0 ? $" (Saludsa pagó {Us(pago)})" : "")}";
                if (iguales.Count > 0)
                    alertas.Add(new AlertaCredito("Misma medicina", "bad",
                        $"{que} la misma medicina y cantidad que el sobre cobra en otra factura: {Algunas(iguales)}. Es la misma compra cobrada dos veces si no hay otra receta que la justifique.", c.Clave));
                if (parecidas.Count > 0)
                    alertas.Add(new AlertaCredito("Mismo medicamento despachado", "warn",
                        $"{que} el mismo principio activo que el sobre cobra en otra factura esa misma semana: {Algunas(parecidas)}. Revisa si es la misma compra o un tratamiento distinto.", c.Clave));
            }

        // La misma compra: la factura del sobre (su fecha, de la clave) de 3 días antes a 7 después del despacho. Sin fechas en el
        // sobre no se puede saber: se usa la ventana larga.
        bool MismaCompra(DateTime f) => fechas.Count == 0 ? f.Date >= desde && f.Date <= hasta
            : fechas.Any(x => (x - f.Date).TotalDays >= -DiasCompraAntes && (x - f.Date).TotalDays <= DiasCompraDespues);
        var vistas = new HashSet<string>();
        var candidatos = new List<(CompraCredito c, MedicinaCredito m)>();
        foreach (var c in todas.Where(c => c.Fecha.Date >= desde && c.Fecha.Date <= hasta && !conFacturaExacta.Contains(c.Clave) && !porLinea.Contains(c.Clave)))
        {
            for (var i = 0; i < c.Medicinas.Count; i++)
            {
                var m = c.Medicinas[i];
                if (m.Anulada || m.AprobadaSinVenta || !m.EnCredito || (c.Estado == CompraCredito.EstadoAnulada && m.Despachada)) continue;
                if (m.Despachada && !MismaCompra(c.Fecha)) continue;   // lo despachado, solo en la misma compra (la recompra no)
                var p = Palabras(m);
                if (p.Count == 0 || !p.Any(w => docs.TextoFacturas.Contains(" " + w + " ", StringComparison.Ordinal))) continue;
                coinciden.Add(c.Clave); coinciden.Add($"{c.Clave}#{i}");
                if (vistas.Add($"{m.Despachada}|{m.Producto}|{c.Fecha:yyyyMMdd}")) candidatos.Add((c, m));
            }
        }
        // Si el crédito ya despachó esa medicina, su negativa (casi siempre «ya se le había despachado hace poco», el reintento de
        // la farmacia) no es otro aviso: la compra negada queda marcada igual en la lista.
        var yaDespachadas = candidatos.Where(x => x.m.Despachada).Select(x => Normalizar(x.m.Producto)).ToHashSet();
        yaDespachadas.UnionWith(despachadasPorLinea);
        // Un aviso por crédito (o negativa), con todas sus medicinas: tres avisos del mismo crédito se leen como tres problemas.
        static string Lista(IReadOnlyList<string> xs) => xs.Count == 1 ? xs[0] : string.Join(", ", xs.Take(xs.Count - 1)) + " y " + xs[^1];
        foreach (var g in candidatos.GroupBy(x => (x.c.Clave, x.m.Despachada)))
        {
            var c = g.First().c;
            if (g.Key.Despachada)   // 3. el mismo medicamento despachado por el crédito
            {
                var ms = g.Select(x => x.m).ToList();
                var pago = ms.Sum(x => x.Saludsa ?? 0);
                var uno = ms.Count == 1;
                alertas.Add(new AlertaCredito("Mismo medicamento despachado", "warn",
                    $"{Lista(ms.Select(x => x.Producto).ToList())}: {Credito(c)} se {(uno ? "lo" : "los")} despachó en {c.Farmacia} {Cuando(c.Fecha)}{(pago > 0 ? $" (Saludsa pagó {Us(pago)})" : "")}, y {(uno ? "está" : "están")} también en una factura del sobre.", c.Clave));
            }
            else                    // 4. el mismo medicamento negado por el crédito, con su motivo
            {
                var ms = g.Select(x => x.m).Where(m => !yaDespachadas.Contains(Normalizar(m.Producto))).ToList();
                if (ms.Count == 0) continue;
                var uno = ms.Count == 1;
                var motivos = ms.Select(x => x.Motivo).Distinct().ToList();
                var quien = motivos.Count == 1 ? Lista(ms.Select(x => x.Producto).ToList()) : Lista(ms.Select(x => $"{x.Producto} ({x.Motivo})").ToList());
                alertas.Add(new AlertaCredito("Mismo medicamento negado", "warn",
                    $"{quien}: el crédito se {(uno ? "lo" : "los")} negó en {c.Farmacia} {Cuando(c.Fecha)}{(motivos.Count == 1 ? $" — {motivos[0]}" : "")}.{(ms.Any(x => x.DeCobertura) ? " Es un motivo de cobertura: revisa si aplica también al reembolso." : "")} {(uno ? "Está" : "Están")} en una factura del sobre.",
                    c.Clave));
            }
        }
        var orden = new[] { "Misma factura", "Misma medicina", "Misma farmacia", "Mismo medicamento despachado", "Mismo medicamento negado" };
        return new CreditoFarmaciaCaso
        {
            Buscado = true, Compras = compras.ToList(), SinDespachar = sinDespachar, Coinciden = coinciden, FechasSobre = fechas, Leido = leido,
            VentasDeOtros = otros.Count,
            DeOtrosQueCoinciden = otros.Where(o => coinciden.Contains(o.Compra.Clave)).GroupBy(o => o.Compra.Clave).Select(g => g.First()).ToList(),
            VentanaDesde = desde, VentanaHasta = hasta,
            Alertas = alertas.Select(a => aNombreDe.TryGetValue(a.CompraClave, out var q) ? a with { AQuien = q } : a)
                             .OrderBy(a => Array.IndexOf(orden, a.Manera)).ToList(),
        };
    }

    /// <summary>
    /// Una medicina del crédito frente a una línea de la factura del sobre: 2 = la misma (misma marca y misma cantidad), 1 = el mismo
    /// principio activo (otra marca, presentación o cantidad; el de la línea sale de su texto o de su marca en el catálogo del
    /// crédito) o la misma marca con otra cantidad, 0 = nada.
    /// </summary>
    public static (int Nivel, string? Por) CompararLinea(MedicinaCredito m, LineaSobre l, IReadOnlyDictionary<string, string>? principioPorMarca)
    {
        var mc = Marca(m.DescripcionFarmacia ?? m.Producto); var ml = Marca(l.Descripcion);
        if (mc != null && mc == ml)
        {
            if (m.Cantidad is int q && l.Cantidad is decimal lq && lq == q) return (2, "marca y cantidad");
            // La misma descripción, o la factura cobra una fracción de la caja (COMBIVENT x0.25 = las 5 ampollas que despachó el crédito).
            if (Normalizar(m.DescripcionFarmacia ?? m.Producto) == Normalizar(l.Descripcion) || l.Cantidad is > 0 and < 1) return (2, "misma descripción");
        }
        HashSet<string> Pa(string? s) => new(Normalizar(s).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                                .Where(w => w.Length >= 5 && !w.Any(char.IsDigit) && !Genericas.Contains(w) && !Formas.Contains(w)));
        var pa = Pa(m.PrincipioActivo ?? (mc != null && principioPorMarca != null && principioPorMarca.TryGetValue(mc, out var x) ? x : null));
        var enLinea = Pa(l.Descripcion);
        if (ml != null && principioPorMarca != null && principioPorMarca.TryGetValue(ml, out var pl)) enLinea.UnionWith(Pa(pl));
        if (pa.Count > 0 && pa.Overlaps(enLinea)) return (1, "principio activo");
        return mc != null && mc == ml ? (1, "marca") : (0, null);
    }

    /// <summary>
    /// Texto de un tercero (la descripción del XML de la factura) para el aviso y el dictamen: sin saltos ni caracteres de control,
    /// sin comillas que cierren la cita, y corto.
    /// </summary>
    public static string TextoExterno(string? s, int max = 80)
    {
        var t = Regex.Replace(s ?? "", @"[\p{C}«»""`]+", " ").Trim();
        t = Regex.Replace(t, @"\s{2,}", " ");
        return t.Length > max ? t[..max] + "…" : t;
    }

    /// <summary>Las primeras 5 y cuántas más.</summary>
    private static string Algunas(List<string> xs) => string.Join("; ", xs.Take(5)) + (xs.Count > 5 ? $"; y {xs.Count - 5} más" : "");

    /// <summary>La marca: la primera palabra que no es una forma, un número ni una palabra genérica («CONCOR TAB 1.25MG» → CONCOR).</summary>
    public static string? Marca(string? descripcion) =>
        Normalizar(descripcion).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(w => w.Length >= 4 && !w.Any(char.IsDigit) && !Formas.Contains(w) && !Genericas.Contains(w));

    /// <summary>Palabras de forma farmacéutica y presentación: no identifican la medicina.</summary>
    private static readonly HashSet<string> Formas = new(StringComparer.Ordinal)
    {
        "TABLETAS", "TABLETA", "CAPSULAS", "CAPSULA", "RECUBIERTAS", "RECUBIERTA", "SOLUCION", "SUSPENSION", "JARABE", "CREMA", "ORAL",
        "GOTAS", "INYECTABLE", "FRASCO", "CAJAS", "CAJA", "COMPRIMIDOS", "COMPRIMIDO", "SOBRES", "UNIDAD", "LIBERACION", "PROLONGADA",
        "BLANDAS", "SUELTAS", "GENERICO", "GENERICA", "TOPICO", "TOPICA", "POLVO", "AMPOLLA", "AMPOLLAS", "VIAL", "MASTICABLES",
        "MASTICABLE", "EFERVESCENTE", "PEDIATRICO", "ADULTO", "FORTE", "PLUS", "RETARD", "ACIDO", "SODICO", "SODIO", "POTASICO",
        "POTASIO", "CLORHIDRATO", "MALEATO", "BESILATO", "PRESTACION", "COMP", "CAPS", "SUSP", "AMPOLLETA",
    };

    /// <summary>«207-005-000135662» en el texto, con guiones o espacios, y con o sin los ceros del secuencial.</summary>
    public static bool NumeroEnTexto(string numero, string texto)
    {
        var p = numero.Split('-');
        if (p.Length != 3 || !p.All(x => x.Length > 0 && x.All(char.IsDigit)) || !long.TryParse(p[2], out var sec)) return false;
        return Regex.IsMatch(texto, $@"(?<!\d){p[0]}\s?[-–]?\s?{p[1]}\s?[-–]?\s?0*{sec}(?!\d)", RegexOptions.None, TimeSpan.FromSeconds(2));
    }

    // ── Lectura de columnas ──
    private static int Entero(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v != null && int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out var n) ? n : 0;
    private static string? Texto(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v != null && Convert.ToString(v, CultureInfo.InvariantCulture) is { } s && s.Trim().Length > 0 ? s.Trim() : null;
    private static decimal? Dinero(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v != null ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : null;
    private static bool Bool(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v is bool b ? b : v != null && Convert.ToString(v) is "1" or "True" or "true";
    private static DateTime Fecha(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v is DateTime d ? d : DateTime.MinValue;
    private static DateTime? FechaN(IReadOnlyDictionary<string, object?> f, string c) => f.TryGetValue(c, out var v) && v is DateTime d && d.Year > 2000 ? d : null;
    private static string? SoloDigitos(string? s) => s == null ? null : new string(s.Where(char.IsDigit).ToArray());
}
