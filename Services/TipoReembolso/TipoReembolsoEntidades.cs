namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Clasificador de TIPO DE REEMBOLSO (Ambulatorio, Hospitalario, Hospital del día, HH, Mixto, Onco).
// Tablas del script Data/Migrations/SQL/TipoReembolso01_Tablas.sql, en la base de Identity (DefaultConnection):
// en producción es db-nexus-aud y en local apunta a db-nexus-test (compartida: el script lo corre quien tiene autorización).
// Todo lo que decide el motor (montos, listas, reglas) vive en tablas para que se mantenga sin publicar.
// =============================================================================

/// <summary>
/// Un tipo de reembolso, cómo se llama en el campo «Tipo de Reembolso» de Zendesk y hasta dónde llega su embudo.
/// Los tipos son datos: uno nuevo se crea y se configura entero desde la pantalla (script TipoReembolso02).
/// </summary>
public sealed class TipoReembolsoCategoria
{
    public string Codigo { get; set; } = null!;
    public string Nombre { get; set; } = null!;
    public string ValorZendesk { get; set; } = null!;
    public int Orden { get; set; }
    public bool Activa { get; set; }
    /// <summary>Qué es, para las personas.</summary>
    public string? Descripcion { get; set; }
    /// <summary>Cómo se le explica a la IA (va en la pregunta, junto con los demás tipos que deciden con IA).</summary>
    public string? DefinicionIa { get; set; }
    /// <summary>Puede decidirse con lo leído en los documentos (frases y fechas del OCR).</summary>
    public bool DecideConDocumentos { get; set; }
    /// <summary>La IA puede ponerle este tipo a un sobre.</summary>
    public bool DecideConIa { get; set; }
    public decimal? IaConfianzaMinima { get; set; }
    /// <summary>Una regla aprendida de este tipo decide solo si acertó al menos esto.</summary>
    public decimal? PrecisionMinima { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Monto o umbral del embudo (MONTO_ZONA, PRECISION_MINIMA…).</summary>
public sealed class TipoReembolsoParametro
{
    public string Clave { get; set; } = null!;
    public string Valor { get; set; } = null!;
    public string? Descripcion { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>
/// Un valor de una lista editable. Listas de siempre: DX_HH, DX_PARTO, DX_CANCER (prefijos), PRODUCTO_ONCO.
/// Listas por tipo: DX (diagnóstico o inicio de código), PRODUCTO y FRASE (expresión del OCR). <see cref="Categoria"/> es el
/// tipo al que apunta; con <see cref="Decide"/> el valor solo ya vota por ese tipo (una frase sin «decide» solo sirve en reglas).
/// </summary>
public sealed class TipoReembolsoLista
{
    public int Id { get; set; }
    public string Lista { get; set; } = null!;
    public string Valor { get; set; } = null!;
    public string? Etiqueta { get; set; }
    public bool Activa { get; set; }
    public string? Categoria { get; set; }
    public bool Decide { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Regla del paso 2: si el sobre tiene TODAS las señales de <see cref="Senal"/> (separadas por « &amp; »), vota por <see cref="Categoria"/>.</summary>
public sealed class TipoReembolsoRegla
{
    public int Id { get; set; }
    public string Senal { get; set; } = null!;
    public string Categoria { get; set; } = null!;
    public int? Muestra { get; set; }
    public int? Aciertos { get; set; }
    public decimal? Precision { get; set; }
    public decimal? PrecisionMinima { get; set; }
    public string? Origen { get; set; }
    public bool Activa { get; set; }
    public string? Nota { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Una evaluación de un sobre. Versionada: una sola vigente por sobre; las anteriores quedan como historia.</summary>
public sealed class TipoReembolsoEvaluacion
{
    public long Id { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public Guid? CaseCode { get; set; }
    public long? TicketZendesk { get; set; }
    public int Numero { get; set; }
    public bool Vigente { get; set; }
    /// <summary>Código de categoría; null = el motor no decide y queda para revisión.</summary>
    public string? Categoria { get; set; }
    public string Paso { get; set; } = null!;
    public string? Explicacion { get; set; }
    public string? EvidenciaJson { get; set; }
    public string Huella { get; set; } = null!;
    public int VersionReglas { get; set; }
    public string VersionMotor { get; set; } = null!;
    /// <summary>AL_ABRIR | RECALIFICAR | LOTE | AUTOMATICO.</summary>
    public string Origen { get; set; } = null!;
    public string? CategoriaZendesk { get; set; }
    public string? EvaluadoPor { get; set; }
    public DateTime FechaHora { get; set; }
    /// <summary>Etapas del embudo que se corrieron: R = reglas con datos del sobre, O = OCR, I = IA. «RO» = reglas y OCR.</summary>
    public string Etapas { get; set; } = "R";
    /// <summary>Documentos con texto OCR que se miraron.</summary>
    public int? DocumentosOcr { get; set; }
    public string? IaModelo { get; set; }
    public decimal? IaConfianza { get; set; }
    public int? IaTokensEntrada { get; set; }
    public int? IaTokensSalida { get; set; }
    /// <summary>Versión del prompt con que contestó la IA (TipoReembolsoPrompt.Version).</summary>
    public int? IaPromptVersion { get; set; }
    /// <summary>% de la regla que decidió; si va a revisión, el de la sugerencia. Null = regla sin medir.</summary>
    public decimal? Confianza { get; set; }
    /// <summary>La regla que decidió o que sugiere (AMB_MONTO, OCR_INGRESO_ALTA, REGLA_12, LISTA_HH, IA…).</summary>
    public string? Regla { get; set; }
    /// <summary>Si va a revisión: el tipo que sugiere Nexus (el voto con más confianza).</summary>
    public string? Sugerencia { get; set; }

    // Lo que dijo el cliente en el App frente a lo que muestran los documentos. Solo para estadísticas: no decide.
    // Null en las evaluaciones de antes de 2026.12.4 y cuando los documentos no permiten saberlo.
    /// <summary>El cliente marcó «Atención hospitalaria».</summary>
    public bool? AtencionApp { get; set; }
    /// <summary>Los documentos confirman hospitalario, hospital del día u HH (true) o ambulatorio (false).</summary>
    public bool? AtencionDocumentos { get; set; }
    public decimal? ValorApp { get; set; }
    /// <summary>Suma de los totales de las facturas leídas, cada factura una vez.</summary>
    public decimal? ValorDocumentos { get; set; }
    /// <summary>Diagnósticos que puso el cliente (separados por coma).</summary>
    public string? DxApp { get; set; }
    /// <summary>Diagnósticos escritos en los documentos (separados por coma).</summary>
    public string? DxDocumentos { get; set; }
    public bool? DxCoincide { get; set; }
}

/// <summary>
/// Texto OCR de un documento del sobre que leyó el clasificador (sobres que no están cargados como caso): un adjunto de
/// su ticket en Zendesk. En las corridas cada adjunto se lee una vez; si falla, se reintenta hasta
/// <see cref="PasosError.MaxIntentos"/> veces. Al recalificar se vuelven a leer todos (Néstor, 7-dic-2026).
/// </summary>
public sealed class TipoReembolsoDocumento
{
    public long Id { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public string Nombre { get; set; } = null!;
    /// <summary>Número del adjunto en Zendesk (null en las filas viejas, leídas de M-Files).</summary>
    public long? AdjuntoId { get; set; }
    public string? Url { get; set; }
    public string? Texto { get; set; }
    public string? Error { get; set; }
    /// <summary>Veces que se intentó leer.</summary>
    public int Intentos { get; set; } = 1;
    public string LeidoPor { get; set; } = null!;
    public DateTime FechaHora { get; set; }
}

/// <summary>Un adjunto ya guardado, para decidir si hay que volver a leerlo.</summary>
public sealed record DocumentoGuardado(long AdjuntoId, string? Error, int Intentos);

/// <summary>
/// Un sobre que no se pudo evaluar: en qué paso falló, con qué mensaje, cuántas veces y cuándo. Mientras exista, el sobre
/// no cuenta como evaluado: la corrida siguiente lo reintenta hasta <see cref="PasosError.MaxIntentos"/> veces y después
/// espera a una persona (bandeja «Con error»). Se borra cuando una evaluación con sus documentos termina bien.
/// </summary>
public sealed class TipoReembolsoError
{
    public string NumeroSobre { get; set; } = null!;
    public long? Ticket { get; set; }
    /// <summary><see cref="PasosError"/>.</summary>
    public string Paso { get; set; } = null!;
    public string Mensaje { get; set; } = null!;
    public int Intentos { get; set; }
    public DateTime Primero { get; set; }
    public DateTime Ultimo { get; set; }
    public string Usuario { get; set; } = null!;
}

/// <summary>Los pasos en que puede quedarse un sobre.</summary>
public static class PasosError
{
    public const string Sobre = "SOBRE", Adjuntos = "ADJUNTOS", Documento = "DOCUMENTO", Ia = "IA";
    /// <summary>Intentos automáticos; después el sobre espera a una persona.</summary>
    public const int MaxIntentos = 3;
    public static readonly string[] Todos = { Sobre, Adjuntos, Documento, Ia };

    public static string Nombre(string? paso) => paso switch
    {
        Sobre => "Leer el sobre",
        Adjuntos => "Traer los adjuntos de Zendesk",
        Documento => "Leer un documento",
        Ia => "Preguntar a la IA",
        _ => paso ?? "",
    };
}

/// <summary>Qué hacer con un sobre que llega a una evaluación.</summary>
public enum QueHacerConElSobre
{
    /// <summary>Evaluarlo (o completarlo, o reintentarlo).</summary>
    Evaluar,
    /// <summary>Ya tiene su evaluación: no se toca.</summary>
    YaEvaluado,
    /// <summary>Falló las veces que se reintenta solo: lo relanza una persona.</summary>
    EsperaPersona,
}

/// <summary>Una corrida sobre una bandeja de Zendesk (la vista leída o un CSV exportado de ella).</summary>
public sealed class TipoReembolsoLote
{
    public int Id { get; set; }
    /// <summary>VISTA | CSV | AUTOMATICO.</summary>
    public string Fuente { get; set; } = null!;
    /// <summary>Id de la vista o nombre del archivo.</summary>
    public string? Referencia { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime Creado { get; set; }
    public DateTime? Terminado { get; set; }
    /// <summary>EnCola | Corriendo | Terminado | Detenido | Fallido.</summary>
    public string Estado { get; set; } = null!;
    public int Total { get; set; }
    public int Procesados { get; set; }
    public bool LeerOcr { get; set; }
    public bool UsarIa { get; set; }
    public string? Nota { get; set; }

    // Qué hizo la corrida (se va actualizando mientras corre).
    /// <summary>Ya estaban evaluados con los mismos datos: no se recalcularon.</summary>
    public int SinCambio { get; set; }
    /// <summary>Decididos con los datos del sobre (pasos 0, 1, 1b y 2).</summary>
    public int PorReglas { get; set; }
    /// <summary>Decididos con las fechas del OCR (paso 3).</summary>
    public int PorOcr { get; set; }
    /// <summary>Decididos por la IA (paso 4).</summary>
    public int PorIa { get; set; }
    public int ParaRevision { get; set; }
    /// <summary>Con tipo en Zendesk, y de esos cuántos coinciden con Nexus.</summary>
    public int ConTipoZendesk { get; set; }
    public int Coinciden { get; set; }
    public int Errores { get; set; }
    public int SinSobre { get; set; }
    /// <summary>Documentos leídos con OCR en esta corrida (los ya leídos antes no cuentan).</summary>
    public int OcrDocumentos { get; set; }
    public int IaLlamadas { get; set; }
    public int IaTokensEntrada { get; set; }
    public int IaTokensSalida { get; set; }
}

/// <summary>Un ticket de la bandeja dentro de un lote, con lo que traía Zendesk y la evaluación que le tocó.</summary>
public sealed class TipoReembolsoLoteItem
{
    public long Id { get; set; }
    public int LoteId { get; set; }
    public long Ticket { get; set; }
    public string? NumeroSobre { get; set; }
    public string? EstadoTicket { get; set; }
    public string? Agente { get; set; }
    public string? Beneficiario { get; set; }
    public decimal? ValorZendesk { get; set; }
    /// <summary>Lo que dice el campo «Tipo de Reembolso» del ticket, como código (null = vacío).</summary>
    public string? CategoriaZendesk { get; set; }
    public long? EvaluacionId { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Bitácora: un paso de un sobre o de una corrida, con su hora de inicio y de fin (script TipoReembolso08). Deja ver
/// cuándo llegó el ticket, con qué datos del ticket se evaluó, cuánto tardó cada documento, qué dio cada tipo y qué se le
/// mandó a la IA y qué contestó.
/// </summary>
public sealed class TipoReembolsoPaso
{
    public long Id { get; set; }
    /// <summary>Null en los pasos de la corrida (la lectura de la bandeja).</summary>
    public string? NumeroSobre { get; set; }
    public int? LoteId { get; set; }
    public long? EvaluacionId { get; set; }
    /// <summary>Ver <see cref="PasosBitacora"/>.</summary>
    public string Paso { get; set; } = null!;
    public string? Detalle { get; set; }
    public string? Resultado { get; set; }
    public DateTime Inicio { get; set; }
    /// <summary>Null = no terminó (se cortó en ese paso).</summary>
    public DateTime? Fin { get; set; }
    /// <summary>
    /// Los datos del paso, tal cual: en «Datos del sobre», la foto de los campos del ticket con los que se evaluó (JSON); en
    /// «Pregunta a la IA», lo que se le mandó (instrucciones y mensaje).
    /// </summary>
    public string? Datos { get; set; }
    /// <summary>Lo que contestó la IA, completo.</summary>
    public string? Respuesta { get; set; }
    public string? Usuario { get; set; }
}

public static class PasosBitacora
{
    public const string Ticket = "TICKET", Sobre = "SOBRE", Adjuntos = "ADJUNTOS", Documento = "DOCUMENTO", Tipo = "TIPO", Ia = "IA",
                        Decision = "DECISION", Zendesk = "ZENDESK", Bandeja = "BANDEJA";

    public static string Nombre(string paso) => paso switch
    {
        Ticket => "Ticket creado en Zendesk", Sobre => "Datos del sobre", Adjuntos => "Adjuntos del ticket", Documento => "Lectura del documento",
        Tipo => "Análisis del tipo", Ia => "Pregunta a la IA", Decision => "Decisión", Zendesk => "Tipo en Zendesk",
        Bandeja => "Lectura de la bandeja", _ => paso,
    };
}

/// <summary>
/// Junta los pasos de una evaluación mientras corre y los guarda al final, todos juntos. Admite pasos en paralelo (los
/// documentos se leen 4 a la vez).
/// </summary>
public sealed class Bitacora
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<TipoReembolsoPaso> _pasos = new();
    public string? NumeroSobre { get; init; }
    public int? LoteId { get; init; }
    public string? Usuario { get; init; }
    /// <summary>La evaluación que quedó; se pone en todos los pasos al guardar.</summary>
    public long? EvaluacionId { get; set; }

    public IReadOnlyList<TipoReembolsoPaso> Pasos => _pasos.ToArray();

    /// <summary>Empieza un paso ahora. Se cierra con <see cref="Cerrar"/>; si nunca se cierra, queda sin hora de fin.</summary>
    public TipoReembolsoPaso Abrir(string paso, string? detalle = null)
    {
        var p = new TipoReembolsoPaso
        {
            NumeroSobre = NumeroSobre, LoteId = LoteId, Usuario = Usuario, Paso = paso, Detalle = Cortar(detalle, 300), Inicio = DateTime.UtcNow,
        };
        _pasos.Enqueue(p);
        return p;
    }

    public static void Cerrar(TipoReembolsoPaso p, string? resultado, DateTime? fin = null)
    {
        p.Fin = fin ?? DateTime.UtcNow;
        p.Resultado = Cortar(resultado, 400);
    }

    /// <summary>Un paso que ya pasó, con sus horas.</summary>
    public TipoReembolsoPaso Anotar(string paso, DateTime inicio, DateTime? fin, string? detalle, string? resultado)
    {
        var p = Abrir(paso, detalle);
        p.Inicio = inicio;
        Cerrar(p, resultado, fin);
        return p;
    }

    public static string? Cortar(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}

public static class EstadosLote
{
    public const string EnCola = "EnCola", Corriendo = "Corriendo", Terminado = "Terminado", Interrumpido = "Interrumpido", Fallido = "Fallido", Detenido = "Detenido";
}

/// <summary>Lo que confirma o corrige una persona sobre una evaluación. Es la verdad contra la que se mide el motor (y Zendesk).</summary>
public sealed class TipoReembolsoRevision
{
    public long Id { get; set; }
    public long EvaluacionId { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public string Categoria { get; set; } = null!;
    public string? CategoriaMotor { get; set; }
    public string? CategoriaZendesk { get; set; }
    public string? Motivo { get; set; }
    public string Usuario { get; set; } = null!;
    public string? Nombre { get; set; }
    public DateTime FechaHora { get; set; }
}

/// <summary>Una versión guardada del prompt general de la IA. Solo una vigente; la vigente se copia al agente.</summary>
public sealed class TipoReembolsoPrompt
{
    public int Id { get; set; }
    public int Version { get; set; }
    public string Texto { get; set; } = null!;
    public string? Nota { get; set; }
    public bool Vigente { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime FechaHora { get; set; }
}

/// <summary>Bitácora de los mantenedores.</summary>
public sealed class TipoReembolsoCambio
{
    public long Id { get; set; }
    public string Tabla { get; set; } = null!;
    public string Clave { get; set; } = null!;
    public string? Antes { get; set; }
    public string? Despues { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime FechaHora { get; set; }
}
