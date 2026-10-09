using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Documents;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>Un convenio activo con lo que hace falta para reconocerlo en un membrete.</summary>
public sealed record ConvenioConNombre(int Numero, string Ruc, string? NombreComercial, string? NombrePrestador, string? Tipo);

/// <summary>Un prestador que aparece en los documentos del sobre sin haber facturado en él, y dónde aparece.</summary>
public sealed class PrestadorQueAtendio
{
    public string Ruc { get; set; } = "";
    public string Nombre { get; set; } = "";
    /// <summary>Cada hoja donde aparece: el documento, la hoja, qué es la hoja (Laboratorio, Receta…) y el nombre a marcar.</summary>
    public List<CitaDocumento> Apariciones { get; set; } = new();
}

/// <summary>
/// Quién ATENDIÓ sin facturar en el sobre (Biodimed en NA-2974560: laboratorio, recetas e informe, y la única factura es
/// de la farmacia). En esas hojas no hay RUC: la pista es el MEMBRETE. Se busca el nombre comercial de los convenios
/// activos en la cabecera de cada hoja y, por el convenio, se llega al RUC. Medido el 8-oct-2026 en 79 casos: aparece
/// alguien en 23, 21 prestadores distintos; las menciones que eran una dirección («frente al Hospital Metropolitano»,
/// «Edif. … Hospital de los Valles, consultorio 428») se descartan. Funciones puras: lo leído entra, lo hallado sale.
/// </summary>
public static class DetectorAtendieron
{
    /// <summary>El membrete está arriba: solo se mira el comienzo de cada hoja.</summary>
    public const int Cabecera = 500;

    // Palabras que no distinguen a nadie: un nombre hecho solo de estas («Centro Médico», «Laboratorio Clínico») no se busca.
    private static readonly HashSet<string> Genericas = new(StringComparer.Ordinal)
    {
        "CLINICA", "CLINICAS", "HOSPITAL", "HOSPITALES", "LABORATORIO", "LABORATORIOS", "FARMACIA", "FARMACIAS", "CENTRO", "CENTROS",
        "MEDICO", "MEDICA", "MEDICOS", "MEDICAS", "ESPECIALIDADES", "ESPECIALIDAD", "SALUD", "SERVICIOS", "SERVICIO", "DIAGNOSTICO",
        "DIAGNOSTICOS", "CONSULTORIO", "CONSULTORIOS", "DENTAL", "DENTALES", "ODONTOLOGIA", "ODONTOLOGICO", "ODONTOLOGICA", "IMAGEN",
        "IMAGENES", "RAYOS", "POLICLINICO", "UNIDAD", "INSTITUTO", "FUNDACION", "GENERAL", "INTEGRAL", "INTEGRALES", "CLINICO",
        "CLINICOS", "ANALISIS", "LAB", "SA", "CIA", "LTDA", "DE", "DEL", "LA", "LAS", "LOS", "Y", "EL", "EN", "SUCURSAL", "MATRIZ",
        "NORTE", "SUR", "QUITO", "GUAYAQUIL", "CUENCA", "FISIOTERAPIA", "REHABILITACION", "OPTICA", "OPTICAS", "ECUADOR",
        "ECUATORIANA", "NACIONAL", "INTERNACIONAL", "SAN", "SANTA", "DR", "DRA",
    };

    // Lo que va justo antes del nombre cuando es una DIRECCIÓN y no quien atendió.
    private static readonly Regex RxDireccion = new(@"\b(FRENTE|JUNTO|DIAGONAL|CERCA|DIRECCION|DIR|REFERENCIA|EDIF|EDIFICIO|TORRE|ATRAS|LADO|DENTRO|INTERIOR)\b",
                                                    RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>Los nombres que se buscan: el comercial y el del prestador de cada convenio, si tienen una palabra propia.</summary>
    public static List<(string Clave, ConvenioConNombre Convenio)> Diccionario(IEnumerable<ConvenioConNombre> convenios)
    {
        var res = new List<(string, ConvenioConNombre)>();
        foreach (var c in convenios)
            foreach (var nombre in new[] { c.NombreComercial, c.NombrePrestador }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())
            {
                var clave = CitasDocumentoService.Norm(nombre).Trim();
                if (clave.Length < 5) continue;
                if (!clave.Split(' ').Any(w => w.Length >= 4 && !Genericas.Contains(w) && !w.All(char.IsDigit))) continue;
                res.Add((clave, c));
            }
        return res;
    }

    /// <summary>Quién aparece en el membrete de las hojas y no está entre los que facturaron (por RUC).</summary>
    public static List<PrestadorQueAtendio> Detectar(IReadOnlyList<PaginaDoc> paginas,
                                                     IReadOnlyList<(string Clave, ConvenioConNombre Convenio)> diccionario,
                                                     ISet<string> rucsQueFacturaron, int maxPorPrestador = 12)
    {
        var porRuc = new Dictionary<string, PrestadorQueAtendio>(StringComparer.Ordinal);
        foreach (var pag in paginas)
        {
            var cab = pag.Norm.Length > Cabecera ? pag.Norm[..Cabecera] + " " : pag.Norm;
            string? tipoHoja = null;
            var yaEnEstaHoja = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (clave, conv) in diccionario)
            {
                if (rucsQueFacturaron.Contains(conv.Ruc) || yaEnEstaHoja.Contains(conv.Ruc)) continue;
                var i = cab.IndexOf(" " + clave + " ", StringComparison.Ordinal);
                if (i < 0) continue;
                bool esDireccion;
                try { esDireccion = RxDireccion.IsMatch(cab[Math.Max(0, i - 45)..i]); }
                catch (RegexMatchTimeoutException) { esDireccion = false; }
                if (esDireccion) continue;
                yaEnEstaHoja.Add(conv.Ruc);
                if (!porRuc.TryGetValue(conv.Ruc, out var p))
                    porRuc[conv.Ruc] = p = new PrestadorQueAtendio
                    {
                        Ruc = conv.Ruc,
                        Nombre = ReglasPrestador.Nombre((string.IsNullOrWhiteSpace(conv.NombreComercial) ? conv.NombrePrestador : conv.NombreComercial)!.Trim()),
                    };
                if (p.Apariciones.Count >= maxPorPrestador) continue;
                // Qué es la hoja (Laboratorio, Receta, Epicrisis…); si el clasificador no la reconoce, «Otra hoja».
                tipoHoja ??= CitasDocumentoService.TipoDeHoja(pag.Norm) is { Clave: not "sin-identificar" } tipo ? tipo.Nombre : "Otra hoja";
                p.Apariciones.Add(new CitaDocumento { DataFileId = pag.DataFileId, Nombre = pag.Nombre, Pagina = pag.Pagina, Etiqueta = tipoHoja, Evidencia = clave });
            }
        }
        // En el orden del sobre: doc. 1, doc. 2, doc. 3… (no en el orden en que se guardaron las hojas).
        foreach (var p in porRuc.Values)
            p.Apariciones = p.Apariciones.OrderBy(a => NumeroDeDoc(a) ?? int.MaxValue).ThenBy(a => a.Nombre, StringComparer.Ordinal).ThenBy(a => a.Pagina).ToList();
        return porRuc.Values.ToList();
    }

    private static int? NumeroDeDoc(CitaDocumento a)
    {
        var m = Regex.Match(a.Nombre ?? "", @"-(\d+)\.[A-Za-z0-9]+$");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    /// <summary>
    /// Dónde aparece, agrupado por qué es la hoja: «Laboratorio (doc. 1, 2, 5) · Receta (doc. 3, 9)». El número de documento
    /// es el secuencial del archivo del sobre (NA-…-9.jpg → doc. 9); si el documento tiene varias hojas, también la hoja.
    /// </summary>
    public static string DondeAparece(IEnumerable<CitaDocumento> apariciones) =>
        string.Join(" · ", apariciones.GroupBy(a => a.Etiqueta).Select(g =>
            $"{g.Key.ToLowerInvariant()} ({string.Join(", ", g.Select(Referencia))})"));

    /// <summary>«doc. 9» o «doc. 3, hoja 2»: cómo se nombra una hoja del sobre en un texto.</summary>
    public static string Referencia(CitaDocumento a)
    {
        var m = Regex.Match(a.Nombre ?? "", @"-(\d+)\.[A-Za-z0-9]+$");
        var doc = m.Success ? "doc. " + m.Groups[1].Value : a.Nombre;
        return a.Pagina > 1 ? $"{doc}, hoja {a.Pagina}" : doc ?? "";
    }
}
